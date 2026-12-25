#include "../include/dsp_core_api.h"
#ifndef DSP_TEST_FIXTURES
#define DSP_TEST_FIXTURES "tests/fixtures"
#endif
#include "../src/dsp_internal.hpp"
#include "../src/uso_proto_v2.hpp"
#include "../src/uso_source.hpp"
#include "../src/pc_frontend_filter.hpp"
#include "../src/sp_timing_model.hpp"
#include "../src/sp_accumulator.hpp"
#include "../src/frame_decoder.hpp"

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <random>
#include <fstream>
#include <thread>
#include <vector>

namespace {

static int g_tests_passed = 0;

#define CHECK(cond)                                                              \
    do {                                                                         \
        if (!(cond)) {                                                           \
            std::fprintf(stderr, "FAIL [%s:%d]: %s\n", __FILE__, __LINE__, #cond); \
            std::exit(1);                                                        \
        }                                                                        \
    } while (0)

/* Synthesize one or more modulated baseband frames on virtual grid (DLPOLr = 13)
 * and resample onto input grid spacing `input_step_h`. */
std::vector<double> synthesize_frames(
    int32_t ncod,
    int32_t frame_phase,
    const std::vector<std::vector<uint8_t>>& frames,
    double input_step_h,
    double amplitude,
    double noise_std,
    uint32_t seed,
    int32_t extra_virt_drift_per_frame = 0
) {
    std::vector<double> virt;
    const size_t lead_guard  = 160;
    const size_t trail_guard = 240;

    for (size_t i = 0; i < lead_guard; ++i) virt.push_back(0.0);

    const double p_sign = (frame_phase < 0) ? -1.0 : 1.0;

    for (size_t f = 0; f < frames.size(); ++f) {
        if (f > 0 && extra_virt_drift_per_frame > 0) {
            for (int d = 0; d < extra_virt_drift_per_frame; ++d) virt.push_back(0.0);
        }

        /* 128-chip Sync Preamble */
        for (int w = 0; w < 4; ++w) {
            uint32_t word = dsp::kGsp[static_cast<size_t>(ncod)][static_cast<size_t>(w)];
            for (int b = 0; b < 32; ++b) {
                double v = (((word >> (31 - b)) & 1u) ? 1.0 : -1.0) * p_sign * amplitude;
                for (int s = 0; s < DSP_DLPOL_R; ++s) virt.push_back(v);
            }
        }

        /* Data vectors (RM(1,4) + 5th bit phase inversion) */
        for (uint8_t code5 : frames[f]) {
            if (code5 == 255) { // Silent repeater slot, exactly one vector long.
                virt.insert(virt.end(), DSP_VEC_SAMPLES, 0.0);
                continue;
            }
            const uint32_t word = dsp::kGcodes[static_cast<size_t>(ncod)][code5 & 0x0Fu];
            const double inv = (code5 & 0x10u) ? -1.0 : 1.0;
            for (int b = 0; b < 32; ++b) {
                double v = (((word >> (31 - b)) & 1u) ? 1.0 : -1.0) * p_sign * inv * amplitude;
                for (int s = 0; s < DSP_DLPOL_R; ++s) virt.push_back(v);
            }
        }
    }

    for (size_t i = 0; i < trail_guard; ++i) virt.push_back(0.0);

    std::mt19937 rng(seed);
    std::normal_distribution<double> nd(0.0, noise_std);

    const size_t out_len = static_cast<size_t>(std::floor(static_cast<double>(virt.size() - 1) * input_step_h));
    std::vector<double> input(out_len, 0.0);
    for (size_t k = 0; k < out_len; ++k) {
        const double tv = static_cast<double>(k) / input_step_h;
        const size_t i0 = static_cast<size_t>(std::floor(tv));
        const double a  = tv - static_cast<double>(i0);
        double val = virt[i0] + (virt[i0 + 1] - virt[i0]) * a;
        if (noise_std > 0.0) val += nd(rng);
        input[k] = val;
    }
    return input;
}

/* Test 1: Legacy 24-bit (5-byte) & 32-bit (6-byte uco32) packet parser + 0xFE overflow */
void test_legacy_packet_parser() {
    int32_t sample = 0;

    const uint8_t pkt32_pos[6] = { 0x00, 0x01, 0x02, 0x03, 0x04, 0xFF };
    CHECK(dsp_parse_legacy_packet(pkt32_pos, 6, 32, &sample) == DSP_OK);
    CHECK(sample == 0x01020304);

    const uint8_t pkt32_ovf[6] = { 0x00, 0xFF, 0xFF, 0xFF, 0xFE, 0xFE };
    CHECK(dsp_parse_legacy_packet(pkt32_ovf, 6, 32, &sample) == DSP_ERR_OVERFLOW);
    CHECK(sample == -2);

    const uint8_t pkt24_neg[5] = { 0x00, 0xFF, 0xFF, 0xFF, 0xFF };
    CHECK(dsp_parse_legacy_packet(pkt24_neg, 5, 24, &sample) == DSP_OK);
    CHECK(sample == -1);

    const uint8_t pkt_bad[6] = { 0x00, 0x01, 0x02, 0x03, 0x04, 0xAA };
    CHECK(dsp_parse_legacy_packet(pkt_bad, 6, 32, &sample) == DSP_ERR_INVALID_ARG);

    g_tests_passed++;
    std::printf("[PASS] test_legacy_packet_parser\n");
}

/* Test 2: Full-scale 32-bit ADC double-precision correlation (New USO 8 sps/bit, Ncod=1, inverted phase) */
void test_double_precision_32bit_adc_correlation() {
    DspConfig cfg{};
    dsp_config_default(&cfg);
    cfg.source_type     = DSP_SRC_NEW_ADC32; /* 8 sps/bit -> step H = 8/13 */
    cfg.carrier_freq_hz = 5.0;
    cfg.format_id       = DSP_FMT_STD_GK;
    cfg.ncod            = 1;
    cfg.dcp_threshold   = 70;

    struct Capture {
        int frames = 0;
        DspFrameData last{};
    } cap;

    DspCallbacks cbs{};
    cbs.user_data = &cap;
    cbs.on_frame = [](const DspFrameData* f, void* ud) {
        auto* c = static_cast<Capture*>(ud);
        c->frames++;
        c->last = *f;
    };

    DspEngine* eng = dsp_create(&cfg, &cbs);
    CHECK(eng != nullptr);

    std::vector<uint8_t> tx_vecs(39);
    for (size_t i = 0; i < 39; ++i) tx_vecs[i] = static_cast<uint8_t>(i % 32);

    const double step_h = dsp::compute_nominal_step_h(cfg.sample_rate_hz, cfg.carrier_freq_hz, cfg.source_type);
    auto sig = synthesize_frames(1, -1, {tx_vecs}, step_h, 1.2e9, 2.5e8, 42);

    CHECK(dsp_push_samples(eng, sig.data(), static_cast<int32_t>(sig.size()), 0) == DSP_OK);
    CHECK(cap.frames == 1);
    CHECK(cap.last.phase_polarity == -1);
    CHECK(cap.last.sync_corr_pct >= 85);

    for (size_t i = 0; i < 39; ++i) {
        CHECK(cap.last.vectors_5bit[i] == tx_vecs[i]);
        CHECK(cap.last.reliabilities[i] >= 80);
    }

    dsp_destroy(eng);
    g_tests_passed++;
    std::printf("[PASS] test_double_precision_32bit_adc_correlation (ISA=%s, Sync=%d%%)\n",
                dsp_get_simd_isa(), cap.last.sync_corr_pct);
}

// Two moderate preambles with deliberately different payloads. A third SP
// is never supplied. Chunking exercises history retention and replay.
void test_two_sp_historical_frame() {
    DspConfig cfg{};
    dsp_config_default(&cfg);
    cfg.source_type = DSP_SRC_NEW_ADC32;
    cfg.format_id = DSP_FMT_STD_GK;
    cfg.carrier_freq_hz = 5.0;
    cfg.dcp_threshold = 90;
    const auto timing = dsp::compute_sp_timing_spec(cfg.format_id, cfg.carrier_freq_hz);
    const double step = dsp::compute_nominal_step_h(cfg.sample_rate_hz, cfg.carrier_freq_hz, cfg.source_type);
    const int outside = static_cast<int>(std::ceil(timing.delta_t_max_virt)) + 4;
    // At outside, the +/-13-sample sidelobe fits the gate, the main peak does not.
    for (int separation : {0, outside, outside + 100, 40}) {
        std::vector<uint8_t> first(39), second(39);
        for (int k = 0; k < 39; ++k) {
            first[k] = static_cast<uint8_t>(k % 32);
            second[k] = static_cast<uint8_t>(31 - k % 32);
        }
        const bool echo = separation == 40;
        cfg.dcp_threshold = echo ? 99 : 90;
        auto signal = synthesize_frames(cfg.ncod, 1, {first, second}, step, 1.0, echo ? 0.35 : 0.95, 91, separation);
        if (echo) {
            // Place a weaker copy of SP at exactly T0; the true main crest
            // is 40 virtual samples later, outside the period tolerance.
            const auto clean = synthesize_frames(cfg.ncod, 1, {first, second}, step, 1.0, 0.0, 91, separation);
            const int start = static_cast<int>((160 + timing.frame_virtual_samples) * step);
            const int shift = static_cast<int>(std::lround(separation * step));
            for (int k = start; k < start + static_cast<int>(DSP_SYNC_SAMPLES * step); ++k)
                signal[k] += 0.82 * clean[k + shift];
            dsp::VirtualGridResampler grid;
            grid.reset(step, timing.frame_virtual_samples);
            std::vector<double> v;
            grid.push_filtered(signal.data(), signal.size(), v);
            dsp::SoftCorrelator corr;
            corr.set_codebook(cfg.ncod);
            const int expected = 160 + timing.frame_virtual_samples;
            const auto lobe = corr.search_sync_preamble(v.data()+expected-5, DSP_SYNC_SAMPLES+10, 45);
            const auto main = corr.search_sync_preamble(v.data()+expected+separation-5, DSP_SYNC_SAMPLES+10, 45);
            CHECK(lobe.found && lobe.peak_index > 0 && lobe.peak_index < 10);
            CHECK(main.reliability_pct > lobe.reliability_pct);
            CHECK(main.reliability_pct < cfg.dcp_threshold);
            CHECK(separation - 5 > timing.delta_t_max_virt);
        }
        struct Capture {
            std::vector<DspFrameData> frames;
            int vectors{};
        } capture;
        auto& frames = capture.frames;
        DspCallbacks cb{};
        cb.user_data = &capture;
        cb.on_vector = [](const DspVectorEvent*, void* ctx) { ++static_cast<Capture*>(ctx)->vectors; };
        cb.on_frame = [](const DspFrameData* f, void* ctx) {
            static_cast<Capture*>(ctx)->frames.push_back(*f);
        };
        auto* eng = dsp_create(&cfg, &cb);
        CHECK(eng);
        for (size_t n = 0; n < signal.size();) {
            const int count = static_cast<int>(std::min<size_t>(173, signal.size() - n));
            CHECK(dsp_push_samples(eng, signal.data()+n, count, 0) == DSP_OK);
            n += count;
            if (n < (160 + timing.frame_virtual_samples + DSP_SYNC_SAMPLES) * step)
                CHECK(capture.vectors == 0 && frames.empty());
        }
        if (separation == 0) {
            CHECK(frames.size() == 2 && capture.vectors == 78);
            for (int k = 0; k < 39; ++k) {
                CHECK(frames[0].vectors_5bit[k] == first[k]);
                CHECK(frames[1].vectors_5bit[k] == second[k]);
            }
            CHECK(frames[0].sync_corr_pct < cfg.dcp_threshold);
            CHECK(frames[1].sync_corr_pct < cfg.dcp_threshold);
            DspSpSearchStatus status{};
            CHECK(dsp_get_sp_search_status(eng, &status) == DSP_OK);
            CHECK(status.active_branch == DSP_SP_BRANCH_PAIR);
        } else {
            CHECK(capture.vectors == 0 && frames.empty());
        }
        dsp_destroy(eng);
    }
    ++g_tests_passed;
    std::puts("[PASS] two SP: historical first payload, second payload, interval and sidelobe rejection");
}

void test_frame_max_history_and_cancellation() {
    DspConfig cfg{};
    dsp_config_default(&cfg);
    cfg.source_type = DSP_SRC_NEW_ADC32;
    cfg.format_id = DSP_FMT_STD_GK;
    cfg.dcp_threshold = 55;
    const double step = dsp::compute_nominal_step_h(cfg.sample_rate_hz, cfg.carrier_freq_hz, cfg.source_type);
    const int frame = DSP_SYNC_SAMPLES + 39 * DSP_VEC_SAMPLES;
    std::vector<uint8_t> weak(39, 2), data(39);
    for (int k = 0; k < 39; ++k) data[k] = k % 32;
    enum Scenario { Best, Manual, Bad, Last };
    for (auto scenario : {Best, Manual, Bad, Last}) {
        auto prefix = synthesize_frames(cfg.ncod, 1, {weak}, step, 1.0, 0.65, 421);
        // The early SP exceeds the Fast threshold. A stronger, inverted SP
        // arrives later in the very same window and carries a different payload.
        dsp::VirtualGridResampler grid;
        grid.reset(step, frame);
        std::vector<double> early_sp;
        grid.push_filtered(prefix.data(), static_cast<size_t>(step * (DSP_SYNC_SAMPLES + 200)), early_sp);
        dsp::SoftCorrelator corr;
        corr.set_codebook(cfg.ncod);
        const auto early = corr.search_sync_preamble(early_sp.data(), early_sp.size(), cfg.dcp_threshold);
        CHECK(early.found && early.phase_polarity == 1);
        prefix.resize(static_cast<size_t>(step * frame * 0.65));
        auto payload = synthesize_frames(cfg.ncod, -1, {data, data}, step, 1.0, 0.02, 215);
        if (scenario == Bad || scenario == Last) {
            // Inject ambiguous vectors, interleaved with clean vectors.
            auto other = data;
            const std::vector<int> invalid = scenario == Bad ? std::vector<int>{1,4,7} : std::vector<int>{1,4,38};
            for (int k : invalid) other[k] ^= 7;
            auto competing = synthesize_frames(cfg.ncod, -1, {other, data}, step, 1.0, 0.02, 215);
            for (size_t n = 0; n < payload.size(); ++n) payload[n] += competing[n];
        }
        prefix.insert(prefix.end(), payload.begin(), payload.end());
        struct Capture { int vectors{}; std::vector<DspFrameData> frames; } cap;
        DspCallbacks cb{};
        cb.user_data = &cap;
        cb.on_frame = [](const DspFrameData* f, void* p) { static_cast<Capture*>(p)->frames.push_back(*f); };
        cb.on_vector = [](const DspVectorEvent*, void* p) { ++static_cast<Capture*>(p)->vectors; };
        auto* eng = dsp_create(&cfg, &cb);
        CHECK(eng && dsp_set_frame_max_mode(eng, 1, 50, 2) == DSP_OK);
        size_t offset = 0;
        auto push_to = [&](size_t end) {
            while (offset < end) {
                const auto count = std::min<size_t>(137, end - offset);
                CHECK(dsp_push_samples(eng, prefix.data() + offset, static_cast<int>(count), 0) == DSP_OK);
                offset += count;
            }
        };
        push_to(static_cast<size_t>((frame + DSP_SYNC_SAMPLES - 4) * step));
        CHECK(cap.vectors == 0 && cap.frames.empty());
        push_to(offset + 20);
        DspSpSearchStatus st{};
        CHECK(dsp_get_sp_search_status(eng, &st) == DSP_OK);
        if (scenario == Bad) {
            CHECK(cap.vectors == 8 && cap.frames.empty());
            CHECK(st.state == DSP_SP_SEARCH && st.last_reject_reason == DSP_SP_REJECT_BAD_CODES);
        } else {
            CHECK(st.active_branch == DSP_SP_BRANCH_FRAME_MAX && cap.vectors > 0);
            if (scenario == Manual) {
                CHECK(dsp_cancel_sync(eng) == DSP_OK);
                const int old = cap.vectors;
                push_to(offset + 300);
                CHECK(cap.vectors == old && cap.frames.empty());
                CHECK(dsp_get_sp_search_status(eng, &st) == DSP_OK);
                CHECK(st.state == DSP_SP_SEARCH && st.last_reject_reason == DSP_SP_REJECT_MANUAL_CANCEL);
            } else {
                push_to(prefix.size());
                CHECK(cap.frames.size() == 2 && cap.vectors == 78);
                CHECK(cap.frames[0].phase_polarity == -1);
                CHECK(cap.frames[0].sync_corr_pct > early.reliability_pct);
                for (int k = 0; k < 39; ++k) {
                    if (scenario == Best) CHECK(cap.frames[0].vectors_5bit[k] == data[k]);
                    CHECK(cap.frames[1].vectors_5bit[k] == data[k]);
                }
            }
        }
        dsp_destroy(eng);
    }
    ++g_tests_passed;
    std::puts("[PASS] frame maximum: delayed winner, historical payload, manual cancel and cumulative bad codes");
}

/* Test 3: Zero-Latency OnToolfaceCallback fires BEFORE end of frame (TZ §3.4) */
void test_zero_latency_toolface_callback() {
    DspConfig cfg{};
    dsp_config_default(&cfg);
    cfg.source_type     = DSP_SRC_LEGACY_SERIAL;
    cfg.sample_rate_hz  = 250.0;
    cfg.carrier_freq_hz = 5.0;
    cfg.format_id       = DSP_FMT_STD_GK;
    cfg.ncod            = 0;

    struct EventLog {
        bool frame_finished = false;
        int  otk_events_before_frame_end = 0;
        double first_otk_grav = -1.0;
        double first_otk_mag  = -1.0;
        double first_otk_stat = -1.0;
    } log;

    DspCallbacks cbs{};
    cbs.user_data = &log;
    cbs.on_toolface = [](const DspToolfaceEvent* evt, void* ud) {
        auto* l = static_cast<EventLog*>(ud);
        if (!l->frame_finished) l->otk_events_before_frame_end++;
        if (evt->channel == DSP_TF_GRAV && l->first_otk_grav < 0.0) l->first_otk_grav = evt->angle_deg;
        if (evt->channel == DSP_TF_MAG  && l->first_otk_mag  < 0.0) l->first_otk_mag  = evt->angle_deg;
        if (evt->channel == DSP_TF_STAT && l->first_otk_stat < 0.0) l->first_otk_stat = evt->angle_deg;
    };
    cbs.on_frame = [](const DspFrameData*, void* ud) {
        static_cast<EventLog*>(ud)->frame_finished = true;
    };

    DspEngine* eng = dsp_create(&cfg, &cbs);
    CHECK(eng != nullptr);

    std::vector<uint8_t> vecs(39, 0);
    vecs[0]  = 0x00;
    vecs[1]  = 3;  vecs[2]  = 31; /* OTK1 = 127 * 360/254 = 180.0 deg */
    vecs[8]  = 1;  vecs[9]  = 31; /* AZ_OTK1 = 63 * 360/254 = 89.29 deg */
    vecs[10] = 9;  vecs[11] = 12; /* OTKu = 300 * 0.4 = 120.0 deg */
    vecs[3]  = 4;  vecs[4]  = 10; /* GK1 = 138 -> logarithmic GK */
    vecs[14] = 4;  vecs[15] = 10; /* GK2 */
    vecs[25] = 4;  vecs[26] = 10; /* GK3 */
    vecs[35] = 4;  vecs[36] = 10; /* GK4 */

    const double step_h = dsp::compute_nominal_step_h(250.0, 5.0, DSP_SRC_LEGACY_SERIAL);
    auto sig = synthesize_frames(0, 1, {vecs}, step_h, 50000.0, 2000.0, 7);

    /* Push incrementally in 64-sample chunks */
    for (size_t pos = 0; pos < sig.size(); pos += 64) {
        int32_t n = static_cast<int32_t>(std::min<size_t>(64, sig.size() - pos));
        CHECK(dsp_push_samples(eng, sig.data() + pos, n, 0) == DSP_OK);
    }

    DspFrameData final_frame{};
    CHECK(dsp_get_last_frame(eng, &final_frame) == DSP_OK);

    CHECK(log.frame_finished);
    CHECK(log.otk_events_before_frame_end == 9);
    CHECK(std::fabs(log.first_otk_grav - 180.0) < 0.1);
    CHECK(std::fabs(log.first_otk_mag  - (63.0 * 360.0 / 254.0)) < 0.1);
    CHECK(std::fabs(log.first_otk_stat - 120.0) < 0.1);
    CHECK(final_frame.gk_zts > 0.0);

    dsp_destroy(eng);
    g_tests_passed++;
    std::printf("[PASS] test_zero_latency_toolface_callback (9 OTK events before frame end; OTK1=%.1f°)\n",
                log.first_otk_grav);
}

/* Test 4: Real legacy FIR filter ../KIH5_4F.dat (3888 taps) loaded via C ABI */
void test_real_legacy_kih_fir_file() {
    DspConfig cfg{};
    dsp_config_default(&cfg);

    double first_filtered = 0.0;
    DspCallbacks cbs{};
    cbs.user_data = &first_filtered;
    cbs.on_signal = [](const DspSignalBlock* blk, void* ud) {
        if (blk->sample_count > 0) {
            *static_cast<double*>(ud) = blk->filtered_samples[0];
        }
    };

    DspEngine* eng = dsp_create(&cfg, &cbs);
    CHECK(eng != nullptr);
    const int32_t taps = dsp_load_fir_file(eng, DSP_TEST_FIXTURES "/KIH5_4F.dat");
    CHECK(taps == 3887);

    std::vector<double> impulse(32, 0.0);
    impulse[0] = 1.0;
    CHECK(dsp_push_samples(eng, impulse.data(), 32, 0) == DSP_OK);
    CHECK(std::fabs(first_filtered - 8.07174957428991e-09) < 1e-18);

    dsp_destroy(eng);
    g_tests_passed++;
    std::printf("[PASS] test_real_legacy_kih_fir_file (%d taps verified from ../KIH5_4F.dat)\n", taps);
}

/* Test 5: Dynamic step H quartz drift tracking (PIK5 / ID) across 7 frames via C ABI */
void test_pik5_dynamic_step_h_tracking() {
    DspConfig cfg{};
    dsp_config_default(&cfg);
    cfg.source_type       = DSP_SRC_LEGACY_SERIAL;
    cfg.sample_rate_hz    = 250.0;
    cfg.carrier_freq_hz   = 5.0;
    cfg.format_id         = DSP_FMT_STD; /* 33 vectors */
    cfg.enable_step_track = 1;
    cfg.dcp_threshold     = 65;

    int frame_cnt = 0;
    DspCallbacks cbs{};
    cbs.user_data = &frame_cnt;
    cbs.on_frame = [](const DspFrameData*, void* ud) {
        (*static_cast<int*>(ud))++;
    };

    DspEngine* eng = dsp_create(&cfg, &cbs);
    CHECK(eng != nullptr);
    const double initial_h = dsp_get_step_h(eng);

    /* Transmit 7 consecutive frames with +10 virtual samples extra spacing per frame (crystal drift) */
    std::vector<std::vector<uint8_t>> frames(7, std::vector<uint8_t>(33, 5));
    auto sig = synthesize_frames(0, 1, frames, initial_h, 40000.0, 500.0, 99, 10);

    CHECK(dsp_push_samples(eng, sig.data(), static_cast<int32_t>(sig.size()), 0) == DSP_OK);
    const double tracked_h = dsp_get_step_h(eng);

    CHECK(frame_cnt >= 6);
    CHECK(tracked_h > initial_h);

    dsp_destroy(eng);
    g_tests_passed++;
    std::printf("[PASS] test_pik5_dynamic_step_h_tracking (%d frames; H: %.6f -> %.6f)\n",
                frame_cnt, initial_h, tracked_h);
}

/* ZBT-AMK golden layout (indices copied from firmware headers, not decoder helpers). */
struct GeomashLayout {
    int format, slots, subframes, service, vibration;
    int starts[4];
    std::vector<int> pauses;
};
const GeomashLayout geomash_layouts[] = {
    {28,59,4,16,31,{3,18,33,46},{}},
    {29,63,4,17,33,{4,20,36,50},{3,19,35,49}},
    {30,33,2,16,31,{3,18,0,0},{}},
    {31,35,2,17,33,{4,20,0,0},{3,19}}
};
std::vector<uint8_t> geomash_vectors(const GeomashLayout& l, int mode, int value) {
    std::vector<uint8_t> v(l.slots, 0);
    v[0] = static_cast<uint8_t>(mode);
    v[1] = static_cast<uint8_t>(l.format);
    v[2] = 27;
    for (int block = 0; block < l.subframes; ++block) {
        // Bit-by-bit golden encoder: eight arbitrary bytes, then one quality bit.
        // Includes bytes that old code misinterpreted as little-endian CRC32.
        for (int bit = 0; bit < 64; ++bit) {
            const uint8_t byte = static_cast<uint8_t>(0x81 + block * 43 + (bit / 8) * 29);
            v[l.starts[block] + bit / 5] |= ((byte >> (7 - bit % 8)) & 1) << (4 - bit % 5);
        }
        v[l.starts[block]+12] |= block & 1;
    }
    v[l.service] = static_cast<uint8_t>(value >> 5);
    v[l.service+1] = static_cast<uint8_t>(value & 31);
    v[l.vibration] = 0x19; // repeater role, acquisition error, high vibration bit
    v[l.vibration+1] = 13; // vibration = 45
    for (int pause : l.pauses) v[pause] = 255;
    return v;
}
void check_geomash_payload(const GeomashLayout& l, const DspFrameData& f) {
    CHECK(f.crc_valid == -1);
    CHECK(f.vector_count == l.slots);
    DspGeomashData data{};
    CHECK(dsp_decode_geomash_frame_v1(&f, &data) == DSP_OK);
    CHECK(data.subframe_count == l.subframes);
    CHECK(data.counter == 27);
    CHECK(data.is_repeater == 1);
    for (int block = 0; block < l.subframes; ++block) {
        CHECK(data.quality[block] == (block & 1));
        for (int byte = 0; byte < 8; ++byte)
            CHECK(data.payload[block][byte] == static_cast<uint8_t>(0x81 + block * 43 + byte * 29));
    }
}
void test_geomash_zbt_amk() {
    for (const auto& l : geomash_layouts) {
        for (double carrier : {16.0,10.0,7.0,5.0,3.6,2.5,1.8}) {
            DspConfig cfg{}; dsp_config_default(&cfg);
            cfg.format_id = l.format; cfg.carrier_freq_hz = carrier;
            dsp::FrameDecoder d; d.configure(cfg);
            CHECK(d.total_physical_vectors() == l.slots);
            CHECK(dsp::compute_sp_timing_spec(l.format, carrier).frame_vectors_n == l.slots);
            for (int slot=0; slot<l.slots; ++slot) {
                const bool pause = std::find(l.pauses.begin(),l.pauses.end(),slot) != l.pauses.end();
                CHECK(d.physical_to_logical_kod(slot) == (pause ? -1 : slot));
            }
        }
        DspConfig cfg{}; dsp_config_default(&cfg); cfg.format_id=l.format;
        dsp::FrameDecoder d; d.configure(cfg);
        int number=0;
        auto feed = [&](int mode, int raw, bool weak=false) {
            d.begin_frame(++number,1,95,1,0);
            auto v=geomash_vectors(l,mode,raw);
            for (int i=0;i<l.slots;++i) if (v[i]!=255)
                d.process_logical_vector(i,v[i],weak && (i==l.service || i==l.vibration) ? 10 : 98,0,
                    [](const DspToolfaceEvent&) { CHECK(false); });
            d.finish_frame();
            return d.current_frame();
        };
        auto f=feed(2,247);
        check_geomash_payload(l,f);
        CHECK(std::abs(f.volt_zts-24.7)<1e-9);
        CHECK(f.vibr_zts==45 && f.qual_stat==1);
        f=feed(9,81); CHECK(f.battery_pct==81 && std::abs(f.volt_zts-24.7)<1e-9);
        f=feed(8,123); CHECK(std::abs(f.kks_signal_mv-12.3)<1e-9 && f.battery_pct==81);
        f=feed(4,37); // current is exposed as raw/10 A without repurposing the NDM current field
        DspGeomashData data{};
        CHECK(dsp_decode_geomash_frame_v1(&f,&data)==DSP_OK);
        CHECK(data.service_raw==37 && data.service_reliability==98);
        CHECK(std::abs(f.volt_zts-24.7)<1e-9 && f.battery_pct==81 && f.tok_ndm==0);
        f=feed(2,999,true); CHECK(std::abs(f.volt_zts-24.7)<1e-9 && f.vibr_zts==45);
        CHECK(dsp_decode_geomash_frame_v1(&f,&data)==DSP_OK); // raw data remains available
        CHECK(data.service_reliability==10);
        f=feed(2,0); CHECK(f.volt_zts==0); // zero is a valid measurement
        f=feed(2,1023); CHECK(std::abs(f.volt_zts-102.3)<1e-9);
        // CRC status is metadata only, never a payload admission check.
        for (int crc : {-1,0,1}) { f.crc_valid=crc; CHECK(dsp_decode_geomash_frame_v1(&f,&data)==DSP_OK); }
        f.vector_count=5; CHECK(dsp_decode_geomash_frame_v1(&f,&data)==DSP_ERR_NOT_FOUND);
        CHECK(dsp_decode_geomash_frame_v1(nullptr,&data)==DSP_ERR_INVALID_ARG);
        f.format_id=DSP_FMT_STD; CHECK(dsp_decode_geomash_frame_v1(&f,&data)==DSP_ERR_INVALID_ARG);

        // Exercise actual correlation and callbacks, both codebooks and polarities.
        for (int ncod : {0,1}) for (int phase : {-1,1}) {
            cfg.source_type=DSP_SRC_NEW_ADC32; cfg.ncod=ncod;
            std::vector<DspFrameData> received;
            DspCallbacks callbacks{}; callbacks.user_data=&received;
            callbacks.on_frame=[](const DspFrameData* frame,void* user) {
                static_cast<std::vector<DspFrameData>*>(user)->push_back(*frame);
            };
            DspEngine* engine=dsp_create(&cfg,&callbacks); CHECK(engine);
            auto v=geomash_vectors(l,2,247);
            double h=dsp::compute_nominal_step_h(cfg.sample_rate_hz,cfg.carrier_freq_hz,cfg.source_type);
            auto signal=synthesize_frames(ncod,phase,{v,v},h,100000,1000,123);
            CHECK(dsp_push_samples(engine,signal.data(),static_cast<int32_t>(signal.size()),0)==DSP_OK);
            CHECK(received.size()==2);
            for (const auto& frame : received) {
                check_geomash_payload(l,frame);
                CHECK(std::abs(frame.volt_zts-24.7)<1e-9 && frame.vibr_zts==45);
                for (int pause : l.pauses) CHECK(frame.reliabilities[pause]==0);
            }
            dsp_destroy(engine);
        }
    }
    ++g_tests_passed;
    std::printf("[PASS] test_geomash_zbt_amk (28/29/30/31, subframes, service, pauses, both codebooks/polarities)\n");
}

/* Retired config value must not open a file or fall back to a hardware source. */
void test_retired_source_is_rejected_and_manual_push_works() {
    static_assert(DSP_SRC_FILE_PLAYER == 2);
    static_assert(sizeof(DspConfig) == 624 && offsetof(DspConfig, playback_speed) == 312);
    DspConfig cfg{};
    dsp_config_default(&cfg);
    DspConfig retired = cfg;
    retired.source_type = 2;
    retired.format_id = DSP_FMT_GEOMASH;
    std::snprintf(retired.port_or_path, sizeof(retired.port_or_path), "COM9999");
    CHECK(dsp_create(&retired, nullptr) == nullptr);
    DspConfig unknown = cfg;
    unknown.source_type = 123;
    CHECK(dsp_create(&unknown, nullptr) == nullptr);

    struct Capture { int samples; int flags; int source; int format; } cap{};
    DspCallbacks callbacks{};
    callbacks.user_data = &cap;
    callbacks.on_signal = [](const DspSignalBlock* signal, void* caller) {
        auto* received = static_cast<Capture*>(caller);
        const auto* history = dsp_history_block_v1();
        CHECK(history != nullptr);
        received->samples = signal->sample_count;
        received->flags = signal->overflow_flag;
        received->source = history->config.source_type;
        received->format = history->config.format_id;
        CHECK(signal->raw_samples && signal->raw_samples[0] == 42.5);
    };
    for (int32_t source : {DSP_SRC_LEGACY_SERIAL, DSP_SRC_NEW_ADC32}) {
        cfg.source_type = source;
        DspEngine* eng = dsp_create(&cfg, &callbacks);
        CHECK(eng != nullptr && dsp_is_running(eng) == 0);
        CHECK(dsp_configure(eng, &retired) == DSP_ERR_INVALID_ARG);
        CHECK(dsp_configure(eng, &unknown) == DSP_ERR_INVALID_ARG);
        const double raw[] = {42.5, -15.5};
        CHECK(dsp_push_samples(eng, raw, 2, 2) == DSP_OK);
        CHECK(cap.samples == 2 && cap.flags == 2);
        CHECK(cap.source == source && cap.format == cfg.format_id);
        CHECK(dsp_is_running(eng) == 0);
        dsp_destroy(eng);
    }
    ++g_tests_passed;
    std::puts("[PASS] test_retired_source_is_rejected_and_manual_push_works");
}

/* Test 8: USO-32 Dual-Mode Protocol V2 framing, CRC-16, batching & C ABI parity */
void test_uso_v2_protocol_and_abi() {
    /* Exact C ABI sizes matching ProvodkaNG.Core DspNativeTypes.cs */
    static_assert(sizeof(DspUsoV2Options) == 56, "DspUsoV2Options ABI size mismatch");
    static_assert(sizeof(DspUsoRuntimeInfo) == 96, "DspUsoRuntimeInfo ABI size mismatch");

    /* Batch encode + incremental parse round-trip */
    dsp::usov2::DataBatch tx{};
    tx.timestamp_ms     = 55123u;
    tx.first_sample_idx = 4096u;
    tx.effective_fs_dhz = 2000u; /* 200.0 Hz */
    tx.flags            = dsp::usov2::kBatchPgaOvf | dsp::usov2::kBatchHpfActive;
    tx.pga_gain         = 4u;
    tx.sample_count     = 8u;
    for (uint8_t i = 0; i < tx.sample_count; ++i) {
        tx.samples[i] = (i % 2 == 0) ? (250000 * static_cast<int32_t>(i + 1)) : (-125000 * static_cast<int32_t>(i + 1));
    }

    uint8_t wire[dsp::usov2::kMaxFrame]{};
    unsigned wlen = dsp::usov2::encode_batch_for_test(77u, tx, wire);
    CHECK(wlen == 9u + 12u + 32u); /* 53 bytes < 64 USB FS MPS */

    dsp::usov2::StreamParser parser;
    dsp::usov2::Frame f{};
    int r = 0;
    /* Feed leading garbage followed by valid V2 batch frame */
    CHECK(parser.feed(0x00, f) == 0);
    CHECK(parser.feed(0xFF, f) == 0);
    for (unsigned i = 0; i < wlen; ++i) {
        r = parser.feed(wire[i], f);
        if (i + 1 < wlen) CHECK(r == 0);
    }
    CHECK(r == 1);
    CHECK(f.msg_type == dsp::usov2::MSG_DATA_BATCH);
    CHECK(f.seq == 77u);

    dsp::usov2::DataBatch rx{};
    CHECK(dsp::usov2::unpack_batch(f.payload, f.payload_len, rx));
    CHECK(rx.timestamp_ms == tx.timestamp_ms);
    CHECK(rx.first_sample_idx == tx.first_sample_idx);
    CHECK(rx.effective_fs_dhz == 2000u);
    CHECK(rx.flags == tx.flags);
    CHECK(rx.pga_gain == 4u);
    CHECK(rx.sample_count == 8u);
    for (uint8_t i = 0; i < 8u; ++i) CHECK(rx.samples[i] == tx.samples[i]);

    /* Verify corrupted CRC is rejected */
    wire[12] ^= 0x80u;
    for (unsigned i = 0; i < wlen; ++i) r = parser.feed(wire[i], f);
    CHECK(r == -1);
    CHECK(parser.crc_errors() == 1u);

    /* Verify C ABI options & runtime info calls */
    DspUsoV2Options opts{};
    dsp_uso_v2_options_default(&opts);
    CHECK(opts.adaptive_rate == 1);
    CHECK(opts.adc_filter == dsp::usov2::FLT_SINC4);
    CHECK(opts.mcu_lpf_mode == dsp::usov2::LPF_BYPASS);
    CHECK(opts.mcu_hpf_cutoff_hz == 0.0);

    DspConfig cfg{};
    dsp_config_default(&cfg);
    DspEngine* eng = dsp_create(&cfg, nullptr);
    CHECK(eng != nullptr);
    CHECK(dsp_set_uso_v2_options(eng, &opts) == DSP_OK);
    DspUsoRuntimeInfo info{};
    CHECK(dsp_get_uso_info(eng, &info) == DSP_OK);
    CHECK(info.protocol_version == 0);
    CHECK(std::fabs(info.active_sample_rate_hz - 250.0) < 1e-6);
    dsp_destroy(eng);

    g_tests_passed++;
    std::printf("[PASS] test_uso_v2_protocol_and_abi (V2Options=56B, RuntimeInfo=96B, CRC16 batch OK)\n");
}

/* Real recorded ADC signal, user-controlled configuration without hardware, and DC bias immunity. */
void test_recorded_adc_sp_and_offline_configure() {
    /* 9a. DC-offset immunity: add +5e7 DC bias to 1e5-amplitude signal -> still locks SP >= 90% */
    {
        DspConfig cfg{};
        dsp_config_default(&cfg);
        cfg.source_type     = DSP_SRC_LEGACY_SERIAL;
        cfg.sample_rate_hz  = 400.0;
        cfg.carrier_freq_hz = 5.0;
        cfg.format_id       = DSP_FMT_STD_GK;
        cfg.dcp_threshold   = 70;

        int frames = 0;
        int sync_pct = 0;
        DspCallbacks cbs{};
        struct Cap { int* f; int* s; } cap{ &frames, &sync_pct };
        cbs.user_data = &cap;
        cbs.on_frame = [](const DspFrameData* fr, void* ud) {
            auto* c = static_cast<Cap*>(ud);
            (*c->f)++;
            *c->s = fr->sync_corr_pct;
        };

        DspEngine* eng = dsp_create(&cfg, &cbs);
        CHECK(eng != nullptr);
        std::vector<uint8_t> vecs(39, 5);
        const double step_h = dsp::compute_nominal_step_h(400.0, 5.0, DSP_SRC_LEGACY_SERIAL);
        auto sig = synthesize_frames(0, 1, {vecs}, step_h, 1e5, 5e3, 123);
        for (double& s : sig) s += 5.0e7; /* huge DC bias */
        CHECK(dsp_push_samples(eng, sig.data(), static_cast<int32_t>(sig.size()), 0) == DSP_OK);
        CHECK(frames == 1);
        CHECK(sync_pct >= 90);
        dsp_destroy(eng);
    }

    /* Captured 400 Hz USO32 input, format 13 @ 16 Hz, no serial or KIH required. */
    {
        DspConfig cfg{};
        dsp_config_default(&cfg);
        cfg.source_type     = DSP_SRC_LEGACY_SERIAL;
        cfg.sample_rate_hz  = 400.0;
        cfg.carrier_freq_hz = 16.0;
        cfg.format_id       = DSP_FMT_STD_RETR;
        cfg.ncod            = 0;
        cfg.dcp_threshold   = 55;
        std::ifstream input(DSP_TEST_FIXTURES "/format13_16hz.i32", std::ios::binary);
        CHECK(input.good());
        std::vector<double> samples;
        int32_t sample = 0;
        while (input.read(reinterpret_cast<char*>(&sample), sizeof(sample))) samples.push_back(sample);
        CHECK(samples.size() == 56100);

        struct RealCap {
            int frames = 0;
            int best_sync = 0;
        } rcap;

        DspCallbacks cbs{};
        cbs.user_data = &rcap;
        cbs.on_frame = [](const DspFrameData* fr, void* ud) {
            auto* c = static_cast<RealCap*>(ud);
            c->frames++;
            if (fr->sync_corr_pct > c->best_sync) c->best_sync = fr->sync_corr_pct;
        };

        DspEngine* eng = dsp_create(&cfg, &cbs);
        CHECK(eng != nullptr);
        for (size_t i = 0; i < samples.size(); i += 100) {
            CHECK(dsp_push_samples(eng, samples.data() + i,
                static_cast<int32_t>(std::min<size_t>(100, samples.size() - i)), 0) == DSP_OK);
        }
        CHECK(dsp_is_running(eng) == 0);
        CHECK(rcap.frames == 3);
        CHECK(rcap.best_sync >= 90);

        int32_t trace[1024]{};
        int32_t live_pct = 0, locked_pct = 0, lock_count = 0;
        int32_t trace_n = dsp_get_sync_corr_trace(eng, trace, 1024, &live_pct, &locked_pct, &lock_count);
        CHECK(trace_n > 64);
        CHECK(lock_count >= 1);
        CHECK(locked_pct >= 75);
        int32_t trace_peak = 0;
        for (int32_t i = 0; i < trace_n; ++i) {
            if (std::abs(trace[i]) > trace_peak) trace_peak = std::abs(trace[i]);
        }
        CHECK(trace_peak >= 80);

        /* Reconfigure the manual DSP and replay the capture without a foreground receiver. */
        for (int32_t fmt : {DSP_FMT_NDM_GK_RETR, DSP_FMT_GK_RETR, DSP_FMT_STD, DSP_FMT_GEOMASH, DSP_FMT_STD_RETR}) {
            cfg.format_id = fmt;
            CHECK(dsp_configure(eng, &cfg) == DSP_OK && dsp_is_running(eng) == 0);
        }
        rcap.frames = 0;
        for (size_t i = 0; i < samples.size(); i += 100) {
            CHECK(dsp_push_samples(eng, samples.data() + i,
                static_cast<int32_t>(std::min<size_t>(100, samples.size() - i)), 0) == DSP_OK);
        }
        CHECK(rcap.frames == 3);
        dsp_destroy(eng);

        g_tests_passed++;
        std::printf("[PASS] test_recorded_adc_sp_and_offline_configure (real SP=%d%%, %d frames after reconfigure)\n",
                    rcap.best_sync, rcap.frames);
    }
}


void test_recorded_format13_16hz() {
    std::ifstream input(DSP_TEST_FIXTURES "/format13_16hz.i32", std::ios::binary);
    CHECK(input.good());
    std::vector<double> signal;
    int32_t sample;
    while (input.read(reinterpret_cast<char*>(&sample), sizeof(sample))) signal.push_back(sample);
    CHECK(signal.size() == 56100);
    const uint8_t expected[3][37] = {
        {8,0,7,31,31,31,16,7,31,31,8,0,7,31,0,2,0,7,31,0,0,0,7,31,0,0,15,31,0,0,0,23,31,0,0,15,31},
        {9,0,7,31,31,31,16,31,31,31,8,0,31,31,0,2,0,31,31,0,0,0,31,31,0,0,15,31,0,0,0,23,31,0,0,15,31},
        {1,0,7,31,31,31,16,31,31,31,8,0,31,31,0,2,0,31,31,0,0,0,31,31,0,0,15,31,0,0,0,23,31,0,0,15,31}
    };
    std::vector<DspFrameData> frames;
    DspCallbacks cb{};
    cb.user_data = &frames;
    cb.on_frame = [](const DspFrameData* f, void* u) {
        static_cast<std::vector<DspFrameData>*>(u)->push_back(*f);
    };
    DspConfig cfg{};
    dsp_config_default(&cfg);
    cfg.format_id = DSP_FMT_STD_RETR;
    cfg.carrier_freq_hz = 16;
    cfg.sample_rate_hz = 400;
    auto* engine = dsp_create(&cfg, &cb);
    CHECK(engine != nullptr);
    for (size_t i = 0; i < signal.size(); i += 100) {
        CHECK(dsp_push_samples(engine, signal.data() + i,
            static_cast<int>(std::min<size_t>(100, signal.size() - i)), 0) == DSP_OK);
    }
    int32_t overview[4096]{}, profile[53]{};
    int n = dsp_get_sync_corr_trace(engine, overview, 4096, nullptr, nullptr, nullptr);
    CHECK(n == 1066 && n == dsp_sync_window_points(engine)); // two format-13 frames, 32 virtual samples per bin
    int peaks = 0, previous = -100;
    for (int k = 0; k < n; ++k) {
        if (std::abs(overview[k]) >= 80 && k - previous > 10) { ++peaks; previous = k; }
    }
    CHECK(peaks == 2);
    CHECK(dsp_get_locked_profile(engine, profile, 53) == 53);
    CHECK(profile[26] < -85);
    dsp_destroy(engine);
    CHECK(frames.size() == 3);
    for (size_t f = 0; f < frames.size(); ++f) {
        CHECK(frames[f].vector_count == 37);
        CHECK(frames[f].sync_corr_pct >= 90);
        for (int i = 0; i < 37; ++i) {
            CHECK(frames[f].vectors_5bit[i] == expected[f][i]);
            if (i == 1 || i == 11 || i == 21 || i == 30) CHECK(frames[f].reliabilities[i] == 0);
            else CHECK(frames[f].reliabilities[i] >= 90);
        }
    }
    ++g_tests_passed;
    std::puts("[PASS] test_recorded_format13_16hz (3 complete live frames, all 99 data vectors matched)");
}

void test_format13_single_vector_pauses() {
    for (double hz : {16.0, 5.0}) {
        DspConfig cfg{};
        dsp_config_default(&cfg);
        cfg.format_id = DSP_FMT_STD_RETR;
        cfg.carrier_freq_hz = hz;
        cfg.sample_rate_hz = 400;
        cfg.enable_step_track = 0;
        std::vector<uint8_t> codes(37);
        for (int i = 0; i < 37; ++i) codes[i] = static_cast<uint8_t>((i * 7 + 3) % 32);
        for (int pause : {1, 11, 21, 30}) codes[pause] = 255;
        struct Capture { std::vector<DspFrameData> frames; int vectors = 0; } cap;
        DspCallbacks cb{};
        cb.user_data = &cap;
        cb.on_frame = [](const DspFrameData* f, void* u) {
            static_cast<Capture*>(u)->frames.push_back(*f);
        };
        cb.on_vector = [](const DspVectorEvent* v, void* u) {
            CHECK(v->total_vectors == 37);
            CHECK(v->vector_index != 1 && v->vector_index != 11 &&
                  v->vector_index != 21 && v->vector_index != 30);
            ++static_cast<Capture*>(u)->vectors;
        };
        const auto signal = synthesize_frames(0, -1, {codes, codes, codes},
            dsp::compute_nominal_step_h(400, hz, cfg.source_type), 1e7, 1000, 13);
        auto* engine = dsp_create(&cfg, &cb);
        CHECK(engine != nullptr);
        for (size_t i = 0; i < signal.size(); i += 100) {
            CHECK(dsp_push_samples(engine, signal.data() + i,
                static_cast<int>(std::min<size_t>(100, signal.size() - i)), 0) == DSP_OK);
        }
        dsp_destroy(engine);
        CHECK(cap.frames.size() == 3);
        CHECK(cap.vectors == 99);
        for (const auto& frame : cap.frames) {
            CHECK(frame.vector_count == 37);
            for (int i = 0; i < 37; ++i) {
                if (codes[i] == 255) { CHECK(frame.reliabilities[i] == 0); continue; }
                CHECK(frame.vectors_5bit[i] == codes[i]);
                CHECK(frame.reliabilities[i] >= 90);
            }
        }
    }
    ++g_tests_passed;
    std::puts("[PASS] test_format13_single_vector_pauses (3 frames, 33 data vectors, 4 pauses; 16/5 Hz)");
}

void test_manual_gain_only() {
    DspConfig cfg{};
    dsp_config_default(&cfg);
    CHECK(cfg.gain_index == 0);
    cfg.gain_index = -1; // Migrate persisted obsolete selection to x1.
    DspEngine* eng = dsp_create(&cfg, nullptr);
    CHECK(eng != nullptr);
    DspUsoRuntimeInfo info{};
    CHECK(dsp_get_uso_info(eng, &info) == DSP_OK && info.active_gain_index == 0);
    std::vector<double> quiet(250, 1.0), clipping(250, 2147483647.0);
    for (int i=0; i<20; ++i) CHECK(dsp_push_samples(eng, quiet.data(), 250, 0) == DSP_OK);
    CHECK(dsp_push_samples(eng, clipping.data(), 250, 1) == DSP_OK);
    CHECK(dsp_get_uso_info(eng, &info) == DSP_OK && info.active_gain_index == 0);
    for (int i=0; i<30; ++i) CHECK(dsp_push_samples(eng, quiet.data(), 250, 0) == DSP_OK);
    int32_t trace[256]{}, live=0, locked=0, locks=0;
    CHECK(dsp_get_sync_corr_trace(eng, trace, 256, &live, &locked, &locks) > 0);
    cfg.gain_index = 3;
    CHECK(dsp_configure(eng, &cfg) == DSP_OK);
    CHECK(dsp_get_sync_corr_trace(eng, trace, 256, &live, &locked, &locks) == 0);

    CHECK(dsp_get_uso_info(eng, &info) == DSP_OK && info.active_gain_index == 3);
    for (int i=0; i<20; ++i) CHECK(dsp_push_samples(eng, clipping.data(), 250, 1) == DSP_OK);
    CHECK(dsp_get_uso_info(eng, &info) == DSP_OK && info.active_gain_index == 3);
    dsp_destroy(eng);
    ++g_tests_passed;
    std::puts("[PASS] manual gain stays fixed on quiet input and overload");
}

/* Test 13: PC-side linear-phase FIR carrier LPF design across all 3 hardware rates (250/400/500 Hz) x 7 carriers */
void test_pc_frontend_filter_all_rates_and_carriers() {
    constexpr double kPi = 3.14159265358979323846;
    const double rates[]    = { 250.0, 400.0, 500.0 };
    const double carriers[] = { 16.0, 10.0, 7.0, 5.0, 3.6, 2.5, 1.8 };

    auto mag_at_hz = [&](const std::vector<double>& taps, double fs, double f_hz) -> double {
        double re = 0.0, im = 0.0;
        const double w = 2.0 * kPi * f_hz / fs;
        for (size_t k = 0; k < taps.size(); ++k) {
            const double angle = w * static_cast<double>(k);
            re += taps[k] * std::cos(angle);
            im -= taps[k] * std::sin(angle);
        }
        return std::hypot(re, im);
    };

    double worst_50hz_db = -200.0;
    for (double fs : rates) {
        for (double carrier : carriers) {
            const auto taps = dsp::PcFrontendFilter::design_carrier_lpf_taps(fs, carrier);
            CHECK(!taps.empty());
            CHECK((taps.size() & 1u) == 1u); /* Odd Type-I linear phase -> integer group delay */

            /* Exact symmetry and unity DC gain */
            double sum = 0.0;
            for (size_t i = 0; i < taps.size(); ++i) {
                sum += taps[i];
                CHECK(std::fabs(taps[i] - taps[taps.size() - 1 - i]) < 1e-14);
            }
            CHECK(std::fabs(sum - 1.0) < 1e-12);

            /* Exact downhole carrier fundamental must be flat in passband */
            const double exact_fc = 1.0 / (2.0 * (0.393216 / dsp::exact_downhole_pw(carrier)));
            const double pass_mag = mag_at_hz(taps, fs, exact_fc);
            CHECK(pass_mag >= 0.98 && pass_mag <= 1.02);

            /* 50 Hz and 100 Hz mains harmonics must be attenuated by >= 60 dB */
            const double m50 = mag_at_hz(taps, fs, 50.0);
            const double m100 = mag_at_hz(taps, fs, 100.0);
            const double db50 = 20.0 * std::log10(std::max(1e-12, m50));
            const double db100 = 20.0 * std::log10(std::max(1e-12, m100));
            if (db50 > worst_50hz_db) worst_50hz_db = db50;
            CHECK(db50 <= -60.0);
            CHECK(db100 <= -60.0);
            if (fs >= 400.0) {
                const double db150 = 20.0 * std::log10(std::max(1e-12, mag_at_hz(taps, fs, 150.0)));
                CHECK(db150 <= -60.0);
            }
        }
    }

    /* Verify DspEngine PC DC-blocking HPF: zero turn-on transient on +5e7 DC, passthrough when corrector=0 */
    {
        DspConfig cfg{};
        dsp_config_default(&cfg);
        cfg.sample_rate_hz    = 400.0;
        cfg.carrier_freq_hz   = 10.0;
        cfg.corrector_enabled = 1;

        std::vector<double> captured_filt;
        DspCallbacks cb{};
        cb.user_data = &captured_filt;
        cb.on_signal = [](const DspSignalBlock* blk, void* ud) {
            auto* out = static_cast<std::vector<double>*>(ud);
            out->insert(out->end(), blk->filtered_samples, blk->filtered_samples + blk->sample_count);
        };

        DspEngine* eng = dsp_create(&cfg, &cb);
        CHECK(eng != nullptr);
        CHECK(dsp_set_pc_filter_mode(eng, 1) == DSP_OK);
        std::vector<double> dc_in(400, 50000000.0);
        CHECK(dsp_push_samples(eng, dc_in.data(), static_cast<int32_t>(dc_in.size()), 0) == DSP_OK);
        CHECK(captured_filt.size() == 400);
        for (double v : captured_filt) {
            CHECK(std::fabs(v) < 1e-4);
        }

        /* Toggle corrector OFF live -> constant DC must pass through LPF at unity */
        captured_filt.clear();
        cfg.corrector_enabled = 0;
        CHECK(dsp_configure(eng, &cfg) == DSP_OK);
        std::vector<double> dc_in2(800, 123456.0);
        CHECK(dsp_push_samples(eng, dc_in2.data(), static_cast<int32_t>(dc_in2.size()), 0) == DSP_OK);
        CHECK(std::fabs(captured_filt.back() - 123456.0) < 1.0);
        dsp_destroy(eng);
    }

    ++g_tests_passed;
    std::printf("[PASS] test_pc_frontend_filter_all_rates_and_carriers (21 profiles, worst 50Hz=%.1f dB, 0-transient HPF OK)\n",
                worst_50hz_db);
}

/* Test 14: End-to-end PC front-end filter decoding at 250 / 400 / 500 Hz under -34 dB 50Hz+100Hz mains & giant DC */
void test_pc_frontend_end_to_end_50hz_mains_and_dc_rejection() {
    constexpr double kPi = 3.14159265358979323846;
    struct Case { double fs; double carrier; };
    const Case cases[] = {
        { 250.0, 16.0 },
        { 400.0, 10.0 },
        { 500.0,  5.0 }
    };

    std::vector<uint8_t> codes(37);
    for (int i = 0; i < 37; ++i) codes[i] = static_cast<uint8_t>((i * 5 + 1) % 32);
    for (int pause : {1, 11, 21, 30}) codes[pause] = 255;

    for (const auto& tc : cases) {
        DspConfig cfg{};
        dsp_config_default(&cfg);
        cfg.format_id         = DSP_FMT_STD_RETR;
        cfg.sample_rate_hz    = tc.fs;
        cfg.carrier_freq_hz   = tc.carrier;
        cfg.corrector_enabled = 1;
        cfg.enable_step_track = 0;
        cfg.dcp_threshold     = 70;

        const double step_h = dsp::compute_nominal_step_h(tc.fs, tc.carrier, cfg.source_type);
        auto signal = synthesize_frames(0, +1, {codes, codes}, step_h, 10000.0, 600, 13);

        /* Bury 10k telemetry under 50x (500k) 50 Hz mains + 20x (200k) 100 Hz harmonic + +25M DC bias */
        for (size_t i = 0; i < signal.size(); ++i) {
            const double t = static_cast<double>(i) / tc.fs;
            signal[i] += 25000000.0
                       + 500000.0 * std::sin(2.0 * kPi * 50.0 * t + 0.3)
                       + 200000.0 * std::cos(2.0 * kPi * 100.0 * t - 0.7);
        }

        /* 1. Confirm unfiltered raw stream CANNOT decode under 50x mains interference */
        {
            std::vector<DspFrameData> raw_frames;
            DspCallbacks cb{};
            cb.user_data = &raw_frames;
            cb.on_frame = [](const DspFrameData* f, void* u) {
                static_cast<std::vector<DspFrameData>*>(u)->push_back(*f);
            };
            DspEngine* eng = dsp_create(&cfg, &cb);
            CHECK(eng != nullptr);
            CHECK(dsp_set_pc_filter_mode(eng, -1) == DSP_OK);
            for (size_t i = 0; i < signal.size(); i += 100) {
                CHECK(dsp_push_samples(eng, signal.data() + i,
                    static_cast<int32_t>(std::min<size_t>(100, signal.size() - i)), 0) == DSP_OK);
            }
            dsp_destroy(eng);
            CHECK(raw_frames.empty());
        }

        /* 2. With PC front-end filter ON, 50 Hz + 100 Hz + DC are stripped and all vectors decode cleanly */
        {
            std::vector<DspFrameData> filt_frames;
            DspCallbacks cb{};
            cb.user_data = &filt_frames;
            cb.on_frame = [](const DspFrameData* f, void* u) {
                static_cast<std::vector<DspFrameData>*>(u)->push_back(*f);
            };
            DspEngine* eng = dsp_create(&cfg, &cb);
            CHECK(eng != nullptr);
            CHECK(dsp_set_pc_filter_mode(eng, 1) == DSP_OK);
            for (size_t i = 0; i < signal.size(); i += 100) {
                CHECK(dsp_push_samples(eng, signal.data() + i,
                    static_cast<int32_t>(std::min<size_t>(100, signal.size() - i)), 0) == DSP_OK);
            }
            dsp_destroy(eng);
            CHECK(filt_frames.size() == 2);
            for (const auto& fr : filt_frames) {
                CHECK(fr.sync_corr_pct >= 88);
                CHECK(fr.vector_count == 37);
                for (int i = 0; i < 37; ++i) {
                    if (codes[i] == 255) { CHECK(fr.reliabilities[i] == 0); continue; }
                    CHECK(fr.vectors_5bit[i] == codes[i]);
                    CHECK(fr.reliabilities[i] >= 85);
                }
            }
        }
    }

    ++g_tests_passed;
    std::puts("[PASS] test_pc_frontend_end_to_end_50hz_mains_and_dc_rejection (250/400/500 Hz under -34 dB 50Hz+DC -> 100% decode)");
}

// Reference periods in microseconds from ZTS_GKI tools/zts/protocol.py
// frame_timing(), for 16 / 10 / 7.2 / 5 / 3.6 Hz. Marker indices are
// independently taken from ZBT-2k-UNI and (Geomash) ZBT-AMK/Inc/format*_2k.h.
void test_zts_frame_geometry() {
    struct Reference {
        int format;
        int data;
        std::vector<int> markers;
        int period_us[5];
    };
    const Reference cases[] = {
        {  1, 39, {  }, { 42270720, 67633152, 95643008, 135266304, 191286016 } },
        {  2, 97, { 1, 17, 33, 48, 63, 78, 93 }, { 119930880, 180879360, 255789440, 339738624, 480439296 } },
        { 11, 39, { 1, 13, 25, 36 }, { 46202880, 73924608, 104540032, 147849216, 209080064 } },
        { 12, 33, {  }, { 36372480, 58195968, 82297472, 116391936, 164594944 } },
        { 13, 33, { 1, 11, 21, 30 }, { 40304640, 64487424, 91194496, 128974848, 182388992 } },
        { 30, 33, {  }, { 36372480, 58195968, 82297472, 116391936, 164594944 } },
        { 31, 33, { 3, 19 }, { 38338560, 61341696, 86745984, 122683392, 173491968 } },
    };
    const double hz[] = {16, 10, 7.2, 5, 3.6, 2.5, 1.8};
    const int r2_span[] = {3, 2, 2, 1, 1, 1, 1};
    for (const auto& ref : cases) {
        for (int c = 0; c < 7; ++c) {
            for (int code = 0; code < 2; ++code) {
                DspConfig cfg{};
                cfg.format_id = ref.format;
                cfg.ncod = code;
                cfg.carrier_freq_hz = hz[c];
                dsp::FrameDecoder decoder;
                decoder.configure(cfg);
                const auto timing = dsp::compute_sp_timing_spec(cfg.format_id, hz[c]);
                int phys = 0;
                const int logical_count = ref.data + static_cast<int>(ref.markers.size());
                for (int k = 0; k < logical_count; ++k) {
                    const bool pause = std::find(ref.markers.begin(), ref.markers.end(), k) != ref.markers.end();
                    const int span = pause && ref.format == 2 ? r2_span[c] : 1;
                    for (int j = 0; j < span; ++j, ++phys) {
                        CHECK(decoder.is_pause_slot(phys) == pause);
                        CHECK(decoder.physical_to_logical_kod(phys) == (pause ? -1 : k));
                    }
                }
                CHECK(decoder.total_physical_vectors() == phys);
                CHECK(timing.frame_vectors_n == phys);
                CHECK(timing.frame_virtual_samples == (128 + 32 * phys) * DSP_DLPOL_R);
                // 2.5 / 1.8 Hz are legacy-only, absent from protocol 0x3B.
                const double expected_us = c < 5 ? ref.period_us[c] :
                    (128 + 32 * logical_count) * 393216.0 / (c == 5 ? 2.0 : 1.41421356237);
                CHECK(std::fabs(timing.t0_sec * 1e6 - expected_us) < 1e-5);
                if (c == 2) {
                    CHECK(dsp::compute_sp_timing_spec(ref.format, 7.0).t0_sec == timing.t0_sec);
                }
            }
        }
    }
    ++g_tests_passed;
    std::puts("[PASS] test_zts_frame_geometry (70 simulator + 28 legacy cases, all slots)");
}

/* Test 15: Exact SP timing model, Format #13 geometry, and legacy DELTA period tolerances (SP_SEARCH_SPEC §2 & §3) */
void test_sp_timing_model_and_delta_bounds() {
    const auto s16 = dsp::compute_sp_timing_spec(DSP_FMT_STD_RETR, 16.0);
    CHECK(s16.frame_vectors_n == 37);
    CHECK(s16.frame_virtual_samples == 17056);
    CHECK(std::fabs(s16.t0_sec - 40.304640) < 1e-6);
    CHECK(s16.legacy_delta_samples == 16);
    CHECK(std::fabs(s16.delta_t_max_sec - 0.064) < 1e-9);

    const auto s5 = dsp::compute_sp_timing_spec(DSP_FMT_STD_RETR, 5.0);
    CHECK(s5.frame_vectors_n == 37);
    CHECK(std::fabs(s5.t0_sec - 128.974848) < 1e-6);
    CHECK(s5.legacy_delta_samples == 50);
    CHECK(std::fabs(s5.delta_t_max_sec - 0.200) < 1e-9);

    struct DeltaCase { double hz; int32_t delta; double sec; };
    const DeltaCase table[] = {
        { 16.0,  16, 0.064 },
        { 10.0,  25, 0.100 },
        {  7.0,  35, 0.140 },
        {  5.0,  50, 0.200 },
        {  3.6,  71, 0.284 },
        {  2.5, 100, 0.400 },
        {  1.8, 142, 0.568 }
    };
    for (const auto& tc : table) {
        const auto s = dsp::compute_sp_timing_spec(DSP_FMT_STD_RETR, tc.hz);
        CHECK(s.frame_vectors_n == 37);
        CHECK(s.legacy_delta_samples == tc.delta);
        CHECK(std::fabs(s.delta_t_max_sec - tc.sec) < 1e-9);
        /* For Format #13, relative bound is ~1535..1588 ppm per SP_SEARCH_SPEC §3 */
        CHECK(s.delta_t_max_ppm >= 1530.0 && s.delta_t_max_ppm <= 1595.0);
    }

    /* Period grid step formula check (§6.2): deltaT_grid = 2 * epsilon / (N - 1) */
    CHECK(std::fabs(dsp::sp_period_grid_step_sec(0.005, 11) - 0.001) < 1e-12);
    CHECK(dsp::sp_period_grid_count(0.064, 0.004) == 33);

    ++g_tests_passed;
    std::puts("[PASS] test_sp_timing_model_and_delta_bounds (Format #13 T0=40.304640s/128.974848s, DELTA 0.064..0.568s OK)");
}

/* Test 16: Real serial ADS1282 500 Hz raw stream (v2.1.4, Format #13, 16 Hz, MCU filter OFF -> PC filter ON) */
void test_recorded_ads1282_500hz_format13_16hz() {
    std::ifstream input(DSP_TEST_FIXTURES "/ads1282_500hz_f13_16hz.i32", std::ios::binary);
    CHECK(input.good());
    std::vector<double> signal;
    int32_t sample = 0;
    while (input.read(reinterpret_cast<char*>(&sample), sizeof(sample))) {
        signal.push_back(static_cast<double>(sample));
    }
    CHECK(signal.size() == 104950);

    std::vector<DspFrameData> frames;
    DspCallbacks cb{};
    cb.user_data = &frames;
    cb.on_frame = [](const DspFrameData* f, void* u) {
        static_cast<std::vector<DspFrameData>*>(u)->push_back(*f);
    };

    DspConfig cfg{};
    dsp_config_default(&cfg);
    cfg.format_id         = DSP_FMT_STD_RETR;
    cfg.carrier_freq_hz   = 16.0;
    cfg.sample_rate_hz    = 500.0;
    cfg.ncod              = 0;
    cfg.corrector_enabled = 1;

    DspEngine* engine = dsp_create(&cfg, &cb);
    CHECK(engine != nullptr);
    CHECK(dsp_set_pc_filter_mode(engine, 1) == DSP_OK); /* Raw ADS1282 V2 stream -> PC LPF+HPF ON */

    for (size_t i = 0; i < signal.size(); i += 100) {
        CHECK(dsp_push_samples(
                  engine,
                  signal.data() + i,
                  static_cast<int32_t>(std::min<size_t>(100, signal.size() - i)),
                  0) == DSP_OK);
    }

    int32_t profile[53]{};
    CHECK(dsp_get_locked_profile(engine, profile, 53) == 53);
    CHECK(profile[26] <= -88);
    dsp_destroy(engine);

    /* 209.9 s capture contains 5 SPs -> 4 complete Format #13 frames (33 data vectors + 4 pauses each) */
    CHECK(frames.size() == 4);
    int min_data_rel = 100;
    int min_sync_pct = 100;
    for (const auto& fr : frames) {
        CHECK(fr.vector_count == 37);
        CHECK(fr.phase_polarity == -1);
        CHECK(fr.sync_corr_pct >= 90);
        if (fr.sync_corr_pct < min_sync_pct) min_sync_pct = fr.sync_corr_pct;
        for (int i = 0; i < 37; ++i) {
            if (i == 1 || i == 11 || i == 21 || i == 30) {
                CHECK(fr.reliabilities[i] == 0);
            } else {
                CHECK(fr.reliabilities[i] >= 85);
                if (fr.reliabilities[i] < min_data_rel) min_data_rel = fr.reliabilities[i];
            }
        }
    }

    ++g_tests_passed;
    std::printf("[PASS] test_recorded_ads1282_500hz_format13_16hz (4 complete frames @ 500Hz raw, min_sync=%d%%, min_vec_rel=%d%%)\n",
                min_sync_pct, min_data_rel);
}

/* Test 17: Stage 3 real ADS1282 pure-noise 0 FP + weak -9 dB real-signal+real-noise accumulative lock & ABI check */
void test_sp_accum_weak_real_ads1282_lock_and_zero_noise_fp() {
    static_assert(sizeof(DspSpSearchStatus) == 104, "DspSpSearchStatus ABI size mismatch");
    static_assert(offsetof(DspSpSearchStatus, nominal_period_sec) == 32, "DspSpSearchStatus offset mismatch");
    static_assert(offsetof(DspSpSearchStatus, last_reject_reason) == 96, "DspSpSearchStatus offset mismatch");
    static_assert(offsetof(DspSpSearchStatus, channel_phase_deg_x10) == 100, "DspSpSearchStatus offset mismatch");

    auto load_i32 = [](const char* path) {
        std::ifstream in(path, std::ios::binary);
        CHECK(in.good());
        std::vector<double> out;
        int32_t s = 0;
        while (in.read(reinterpret_cast<char*>(&s), sizeof(s))) out.push_back(static_cast<double>(s));
        CHECK(!out.empty());
        return out;
    };

    const auto sig_raw   = load_i32(DSP_TEST_FIXTURES "/ads1282_500hz_f13_16hz.i32");
    const auto noise_raw = load_i32(DSP_TEST_FIXTURES "/ads1282_500hz_noise.i32");

    /* 17a. Pure REAL ADS1282 noise (179.9 s @ 500 Hz) -> MUST produce 0 frames, 0 FP, untouched step_h */
    {
        int frames = 0;
        DspCallbacks cb{};
        cb.user_data = &frames;
        cb.on_frame = [](const DspFrameData*, void* u) { ++(*static_cast<int*>(u)); };

        DspConfig cfg{};
        dsp_config_default(&cfg);
        cfg.format_id         = DSP_FMT_STD_RETR;
        cfg.carrier_freq_hz   = 16.0;
        cfg.sample_rate_hz    = 500.0;
        cfg.ncod              = 0;
        cfg.corrector_enabled = 1;
        cfg.enable_step_track = 1;

        DspEngine* eng = dsp_create(&cfg, &cb);
        CHECK(eng != nullptr);
        CHECK(dsp_set_pc_filter_mode(eng, 1) == DSP_OK);
        const double init_h = dsp_get_step_h(eng);

        for (size_t i = 0; i < noise_raw.size(); i += 250) {
            CHECK(dsp_push_samples(
                      eng,
                      noise_raw.data() + i,
                      static_cast<int32_t>(std::min<size_t>(250, noise_raw.size() - i)),
                      0) == DSP_OK);
        }

        DspSpSearchStatus st{};
        CHECK(dsp_get_sp_search_status(eng, &st) == DSP_OK);
        CHECK(frames == 0);
        CHECK(st.state == DSP_SP_SEARCH);
        CHECK(st.active_branch == DSP_SP_BRANCH_NONE);
        CHECK(std::fabs(dsp_get_step_h(eng) - init_h) < 1e-12);
        dsp_destroy(eng);
    }

    /* 17b. Real ADS1282 signal + scaled stationary real ADS1282 noise at -9 dB in-band SNR:
     * Fast SP (|C| >= 55%) CANNOT lock, while Accumulative Signed-Profile Search MUST verify on unseen SP & lock! */
    {
        /* Calibrate exact in-band power after identical PC filter */
        std::vector<double> sig_f(sig_raw.size(), 0.0);
        {
            dsp::PcFrontendFilter fe;
            fe.configure(500.0, 16.0, true, true);
            fe.process_block(sig_raw.data(), sig_f.data(), sig_raw.size());
        }
        std::vector<double> pool(noise_raw.begin() + 2500, noise_raw.end()); /* Skip 5 s turn-on transient */
        double n_mean = 0.0;
        for (double v : pool) n_mean += v;
        n_mean /= static_cast<double>(pool.size());
        for (double& v : pool) v -= n_mean;

        std::vector<double> pool_f(pool.size(), 0.0);
        {
            dsp::PcFrontendFilter fe;
            fe.configure(500.0, 16.0, true, true);
            fe.process_block(pool.data(), pool_f.data(), pool.size());
        }
        double p_noise = 0.0;
        for (size_t i = 1000; i < pool_f.size(); ++i) p_noise += pool_f[i] * pool_f[i];
        p_noise /= static_cast<double>(pool_f.size() - 1000);

        double p_sig = 0.0;
        for (size_t i = 1000; i < sig_f.size(); ++i) p_sig += sig_f[i] * sig_f[i];
        p_sig /= static_cast<double>(sig_f.size() - 1000);

        const double target_snr_lin = std::pow(10.0, -9.0 / 10.0);
        const double b_scale = std::sqrt(p_sig / (p_noise * target_snr_lin));

        const size_t Nn = pool.size();
        const size_t p_mir = 2 * Nn - 2;
        std::vector<double> mix(sig_raw.size(), 0.0);
        for (size_t i = 0; i < sig_raw.size(); ++i) {
            const size_t m = i % p_mir;
            const double nv = pool[(m < Nn) ? m : (p_mir - m)];
            mix[i] = sig_raw[i] + b_scale * nv;
        }

        DspConfig cfg{};
        dsp_config_default(&cfg);
        cfg.format_id         = DSP_FMT_STD_RETR;
        cfg.carrier_freq_hz   = 16.0;
        cfg.sample_rate_hz    = 500.0;
        cfg.ncod              = 0;
        cfg.dcp_threshold     = 55;
        cfg.corrector_enabled = 1;
        cfg.enable_step_track = 1;

        DspEngine* eng = dsp_create(&cfg, nullptr);
        CHECK(eng != nullptr);
        CHECK(dsp_set_pc_filter_mode(eng, 1) == DSP_OK);
        const double init_h = dsp_get_step_h(eng);

        bool saw_verifying = false;
        bool h_unchanged_during_verify = true;
        for (size_t i = 0; i < mix.size(); i += 250) {
            CHECK(dsp_push_samples(
                      eng,
                      mix.data() + i,
                      static_cast<int32_t>(std::min<size_t>(250, mix.size() - i)),
                      0) == DSP_OK);
            DspSpSearchStatus cur{};
            CHECK(dsp_get_sp_search_status(eng, &cur) == DSP_OK);
            if (cur.state == DSP_SP_VERIFYING) {
                saw_verifying = true;
                if (std::fabs(dsp_get_step_h(eng) - init_h) > 1e-12) {
                    h_unchanged_during_verify = false;
                }
            }
        }

        DspSpSearchStatus st{};
        CHECK(dsp_get_sp_search_status(eng, &st) == DSP_OK);
        CHECK(saw_verifying);
        CHECK(h_unchanged_during_verify); /* SP_SEARCH_SPEC §9: unconfirmed candidate NEVER modifies H */
        CHECK(st.state == DSP_SP_TRACKING);
        CHECK(st.active_branch == DSP_SP_BRANCH_ACCUM);
        CHECK(st.polarity == -1);
        CHECK(std::fabs(st.estimated_period_sec - 40.306412) < 0.015);
        CHECK(st.profile_cosine >= 0.80);

        double acc_prof[53]{};
        CHECK(dsp_get_accum_profile(eng, acc_prof, 53) == 53);
        CHECK(acc_prof[26] < -0.15);

        int32_t live_pct = 0, locked_pct = 0, locks = 0;
        dsp_get_sync_corr_trace(eng, nullptr, 0, &live_pct, &locked_pct, &locks);
        CHECK(locks >= 1);

        dsp_destroy(eng);
        ++g_tests_passed;
        std::printf("[PASS] test_sp_accum_weak_real_ads1282_lock_and_zero_noise_fp (0 noise FP; -9dB real lock T=%.4fs, cos=%.3f, locks=%d)\n",
                    st.estimated_period_sec, st.profile_cosine, locks);
    }
}

/* Test 18: Stage 3 weak drifted signal accumulative decode, manual cancel exclusion (§12), reset, and recovery freeze (§7, §9) */
void test_sp_accum_weak_synthetic_drift_cancel_and_recovery() {
    constexpr double kPi = 3.14159265358979323846;
    const double fs = 250.0;
    const double carrier = 16.0;
    const auto spec = dsp::compute_sp_timing_spec(DSP_FMT_STD_RETR, carrier);
    const double drift_sec = +0.032; /* +0.5 * DeltaT_max (inside +/-0.064 s bound) */
    const double true_T = spec.t0_sec + drift_sec;
    const double step_h_nom = dsp::compute_nominal_step_h(fs, carrier, DSP_SRC_LEGACY_SERIAL);
    const double step_h_true = step_h_nom * (true_T / spec.t0_sec);

    /* Synthesize 9 frames of Format #13 with polarity +1 and +0.032 s period drift */
    std::vector<uint8_t> codes(37);
    for (int i = 0; i < 37; ++i) codes[i] = static_cast<uint8_t>((i * 3 + 5) % 32);
    for (int p : {1, 11, 21, 30}) codes[p] = 255;
    std::vector<std::vector<uint8_t>> tx_frames(9, codes);
    auto clean = synthesize_frames(0, +1, tx_frames, step_h_true, 1.0, 0.0, 777);

    /* Calibrate -7 dB in-band white noise + 10x 50 Hz mains */
    std::vector<double> filt_clean(clean.size(), 0.0);
    {
        dsp::PcFrontendFilter fe;
        fe.configure(fs, carrier, true, true);
        fe.process_block(clean.data(), filt_clean.data(), clean.size());
    }
    double p_sig = 0.0;
    for (size_t i = 500; i < filt_clean.size(); ++i) p_sig += filt_clean[i] * filt_clean[i];
    p_sig /= static_cast<double>(filt_clean.size() - 500);

    std::mt19937 rng(0xC0FFEEu);
    std::normal_distribution<double> nd(0.0, 1.0);
    std::vector<double> unit_n(clean.size(), 0.0);
    for (size_t i = 0; i < unit_n.size(); ++i) {
        unit_n[i] = nd(rng) + 10.0 * std::sin(2.0 * kPi * 50.0 * (static_cast<double>(i) / fs));
    }
    std::vector<double> filt_n(unit_n.size(), 0.0);
    {
        dsp::PcFrontendFilter fe;
        fe.configure(fs, carrier, true, true);
        fe.process_block(unit_n.data(), filt_n.data(), unit_n.size());
    }
    double p_n = 0.0;
    for (size_t i = 500; i < filt_n.size(); ++i) p_n += filt_n[i] * filt_n[i];
    p_n /= static_cast<double>(filt_n.size() - 500);

    const double b_scale = std::sqrt(p_sig / (p_n * std::pow(10.0, -7.0 / 10.0)));
    std::vector<double> weak_sig(clean.size(), 0.0);
    for (size_t i = 0; i < clean.size(); ++i) weak_sig[i] = clean[i] + b_scale * unit_n[i];

    int decoded_frames = 0;
    DspCallbacks cb{};
    cb.user_data = &decoded_frames;
    cb.on_frame = [](const DspFrameData*, void* u) { ++(*static_cast<int*>(u)); };

    DspConfig cfg{};
    dsp_config_default(&cfg);
    cfg.format_id         = DSP_FMT_STD_RETR;
    cfg.carrier_freq_hz   = carrier;
    cfg.sample_rate_hz    = fs;
    cfg.ncod              = 0;
    cfg.dcp_threshold     = 55;
    cfg.corrector_enabled = 1;
    cfg.enable_step_track = 1;

    DspEngine* eng = dsp_create(&cfg, &cb);
    CHECK(eng != nullptr);
    CHECK(dsp_set_pc_filter_mode(eng, 1) == DSP_OK);
    const double init_h = dsp_get_step_h(eng);

    /* Stream first 7 frames -> verify accumulative confirmation, frame decode, and cautious H tracking */
    const size_t cut_7frames = (weak_sig.size() * 7) / 9;
    for (size_t i = 0; i < cut_7frames; i += 250) {
        CHECK(dsp_push_samples(
                  eng,
                  weak_sig.data() + i,
                  static_cast<int32_t>(std::min<size_t>(250, cut_7frames - i)),
                  0) == DSP_OK);
    }

    DspSpSearchStatus st{};
    CHECK(dsp_get_sp_search_status(eng, &st) == DSP_OK);
    CHECK(st.state == DSP_SP_TRACKING);
    CHECK(st.active_branch == DSP_SP_BRANCH_ACCUM);
    CHECK(st.polarity == +1);
    CHECK(decoded_frames >= 2);
    CHECK(std::fabs(st.estimated_period_sec - true_T) < 0.015);
    CHECK(dsp_get_step_h(eng) > init_h); /* Cautious H moved in positive drift direction */
    CHECK(std::fabs(st.estimated_period_sec - spec.t0_sec) < spec.delta_t_max_sec);

    /* Feed 4 frames of pure noise -> verify Tracking -> Recovery with period_frozen == 1 (§7, §9) */
    const size_t noise_len = static_cast<size_t>(std::ceil(spec.t0_sec * 4.2 * fs));
    std::vector<double> pure_noise(noise_len, 0.0);
    for (size_t i = 0; i < noise_len; ++i) {
        pure_noise[i] = b_scale * (nd(rng) + 10.0 * std::sin(2.0 * kPi * 50.0 * (static_cast<double>(i) / fs)));
    }
    bool entered_recovery = false;
    double h_before_recovery = dsp_get_step_h(eng);
    for (size_t i = 0; i < pure_noise.size(); i += 250) {
        CHECK(dsp_push_samples(
                  eng,
                  pure_noise.data() + i,
                  static_cast<int32_t>(std::min<size_t>(250, pure_noise.size() - i)),
                  0) == DSP_OK);
        CHECK(dsp_get_sp_search_status(eng, &st) == DSP_OK);
        if (st.state == DSP_SP_RECOVERY) {
            if (!entered_recovery) {
                entered_recovery = true;
                h_before_recovery = dsp_get_step_h(eng);
            }
            CHECK(st.period_frozen == 1);
            CHECK(std::fabs(dsp_get_step_h(eng) - h_before_recovery) < 1e-12);
        }
    }
    CHECK(entered_recovery);

    /* Test manual sync cancel exclusion & explicit full history reset (§12) */
    CHECK(dsp_reset_sp_history(eng) == DSP_OK);
    CHECK(dsp_get_sp_search_status(eng, &st) == DSP_OK);
    CHECK(st.state == DSP_SP_SEARCH);
    CHECK(st.usable_frames == 0);

    for (size_t i = 0; i < cut_7frames; i += 250) {
        CHECK(dsp_push_samples(
                  eng,
                  weak_sig.data() + i,
                  static_cast<int32_t>(std::min<size_t>(250, cut_7frames - i)),
                  0) == DSP_OK);
    }
    CHECK(dsp_get_sp_search_status(eng, &st) == DSP_OK);
    CHECK(st.state == DSP_SP_TRACKING);
    CHECK(st.last_reject_reason == DSP_SP_REJECT_NONE);

    CHECK(dsp_cancel_sync(eng) == DSP_OK);
    CHECK(dsp_get_sp_search_status(eng, &st) == DSP_OK);
    CHECK(st.state == DSP_SP_SEARCH);
    CHECK(st.active_branch == DSP_SP_BRANCH_NONE);
    CHECK(st.last_reject_reason == DSP_SP_REJECT_MANUAL_CANCEL);

    /* Push another 0.5 frame of the same signal -> excluded hypothesis must NOT immediately re-lock! */
    const size_t half_frame = static_cast<size_t>(std::llround(0.5 * spec.t0_sec * fs));
    for (size_t i = cut_7frames; i < std::min(weak_sig.size(), cut_7frames + half_frame); i += 250) {
        CHECK(dsp_push_samples(
                  eng,
                  weak_sig.data() + i,
                  static_cast<int32_t>(std::min<size_t>(250, weak_sig.size() - i)),
                  0) == DSP_OK);
    }
    CHECK(dsp_get_sp_search_status(eng, &st) == DSP_OK);
    CHECK(st.state == DSP_SP_SEARCH);

    dsp_destroy(eng);
    ++g_tests_passed;
    std::printf("[PASS] test_sp_accum_weak_synthetic_drift_cancel_and_recovery (decoded=%d weak frames, +32ms drift tracked, Recovery frozen, Cancel excluded)\n",
                decoded_frames);
}

/* Helper: apply exact constant phase shift +phi_rad across all positive frequencies via radix-2 FFT */
std::vector<double> apply_constant_phase_shift_fft(const std::vector<double>& x, double phi_rad) {
    constexpr double kPi = 3.14159265358979323846;
    size_t nfft = 1;
    while (nfft < x.size() * 2) nfft <<= 1;

    std::vector<double> re(nfft, 0.0);
    std::vector<double> im(nfft, 0.0);
    std::copy(x.begin(), x.end(), re.begin());

    auto fft = [&](bool inv) {
        for (size_t i = 1, j = 0; i < nfft; ++i) {
            size_t bit = nfft >> 1;
            for (; j & bit; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) {
                std::swap(re[i], re[j]);
                std::swap(im[i], im[j]);
            }
        }
        for (size_t len = 2; len <= nfft; len <<= 1) {
            const double ang = (inv ? 2.0 : -2.0) * kPi / static_cast<double>(len);
            const double wr0 = std::cos(ang);
            const double wi0 = std::sin(ang);
            const size_t half = len >> 1;
            for (size_t i = 0; i < nfft; i += len) {
                double wr = 1.0, wi = 0.0;
                for (size_t j = 0; j < half; ++j) {
                    const size_t u = i + j, v = u + half;
                    const double vr = re[v] * wr - im[v] * wi;
                    const double vi = re[v] * wi + im[v] * wr;
                    re[v] = re[u] - vr;
                    im[v] = im[u] - vi;
                    re[u] += vr;
                    im[u] += vi;
                    const double nwr = wr * wr0 - wi * wi0;
                    const double nwi = wr * wi0 + wi * wr0;
                    wr = nwr;
                    wi = nwi;
                }
            }
        }
        if (inv) {
            const double inv_n = 1.0 / static_cast<double>(nfft);
            for (size_t i = 0; i < nfft; ++i) {
                re[i] *= inv_n;
                im[i] *= inv_n;
            }
        }
    };

    fft(false);
    const double c = std::cos(phi_rad);
    const double s = std::sin(phi_rad);
    const size_t half = nfft >> 1;
    for (size_t k = 1; k < half; ++k) {
        const double r = re[k], m = im[k];
        re[k] = r * c - m * s;
        im[k] = r * s + m * c;
    }
    for (size_t k = half + 1; k < nfft; ++k) {
        const double r = re[k], m = im[k];
        re[k] = r * c + m * s;
        im[k] = -r * s + m * c;
    }
    fft(true);
    return std::vector<double>(re.begin(), re.begin() + static_cast<std::ptrdiff_t>(x.size()));
}

/* Test 19: Quadrature I/Q template orthogonality, arbitrary channel phase (+90/-90/+45/-135 deg) SP lock & 100% RM(1,4) decode */
void test_iq_correlator_arbitrary_phase_and_decoding() {
    constexpr double kPi = 3.14159265358979323846;

    /* 19a. Verify exact orthogonality, zero-mean Q, and energy matching for both codebooks */
    dsp::SoftCorrelator corr;
    for (int ncod = 0; ncod <= 1; ++ncod) {
        corr.set_codebook(ncod);
        const auto& si = corr.sync_template();
        const auto& sq = corr.sync_template_q();
        double mean_i = 0.0, mean_q = 0.0, en_i = 0.0, en_q = 0.0, dot = 0.0;
        for (size_t i = 0; i < si.size(); ++i) {
            mean_i += si[i];
            mean_q += sq[i];
            en_i   += si[i] * si[i];
            en_q   += sq[i] * sq[i];
        }
        mean_i /= static_cast<double>(si.size());
        mean_q /= static_cast<double>(sq.size());
        for (size_t i = 0; i < si.size(); ++i) dot += (si[i] - mean_i) * sq[i];
        CHECK(std::fabs(mean_q) < 1e-10);
        CHECK(std::fabs(dot) < 1e-7);
        CHECK(std::fabs(en_q - en_i) < 1e-6);

        for (int c = 0; c < DSP_RM14_CODES; ++c) {
            const auto& vi = corr.vec_template(c);
            const auto& vq = corr.vec_template_q(c);
            double mvq = 0.0, evi = 0.0, evq = 0.0, vdot = 0.0;
            for (size_t i = 0; i < vi.size(); ++i) {
                mvq  += vq[i];
                evi  += vi[i] * vi[i];
                evq  += vq[i] * vq[i];
                vdot += vi[i] * vq[i];
            }
            CHECK(std::fabs(mvq) < 1e-10);
            CHECK(std::fabs(vdot) < 1e-7);
            CHECK(std::fabs(evq - evi) < 1e-6);
        }
    }

    /* 19b. End-to-end Format #13 decoding under arbitrary channel phase shifts including +/-90 deg */
    const double fs = 400.0;
    const double carrier = 16.0;
    const double step_h = dsp::compute_nominal_step_h(fs, carrier, DSP_SRC_LEGACY_SERIAL);

    std::vector<uint8_t> phys_codes(37);
    std::vector<uint8_t> expected_logical;
    for (int i = 0; i < 37; ++i) {
        if (i == 1 || i == 11 || i == 21 || i == 30) {
            phys_codes[i] = 255; /* Repeater pause slots */
        } else {
            const uint8_t code5 = static_cast<uint8_t>(expected_logical.size() % 32);
            phys_codes[i] = code5;
            expected_logical.push_back(code5);
        }
    }
    CHECK(expected_logical.size() == 33);

    const std::vector<std::vector<uint8_t>> tx_frames(1, phys_codes);
    const auto base_sig = synthesize_frames(0, +1, tx_frames, step_h, 1000.0, 0.0, 400);

    const double test_angles_deg[] = { 90.0, -90.0, 45.0, -135.0 };
    for (double deg : test_angles_deg) {
        const auto rotated = apply_constant_phase_shift_fft(base_sig, deg * (kPi / 180.0));

        std::vector<DspFrameData> frames;
        DspCallbacks cb{};
        cb.user_data = &frames;
        cb.on_frame = [](const DspFrameData* f, void* u) {
            static_cast<std::vector<DspFrameData>*>(u)->push_back(*f);
        };

        DspConfig cfg{};
        dsp_config_default(&cfg);
        cfg.format_id         = DSP_FMT_STD_RETR;
        cfg.carrier_freq_hz   = carrier;
        cfg.sample_rate_hz    = fs;
        cfg.ncod              = 0;
        cfg.dcp_threshold     = 55;
        cfg.corrector_enabled = 0;
        cfg.enable_step_track = 0;

        DspEngine* eng = dsp_create(&cfg, &cb);
        CHECK(eng != nullptr);
        CHECK(dsp_set_pc_filter_mode(eng, -1) == DSP_OK);

        for (size_t i = 0; i < rotated.size(); i += 200) {
            CHECK(dsp_push_samples(
                      eng,
                      rotated.data() + i,
                      static_cast<int32_t>(std::min<size_t>(200, rotated.size() - i)),
                      0) == DSP_OK);
        }

        CHECK(frames.size() == 1);
        CHECK(frames[0].sync_corr_pct >= 88);
        CHECK(frames[0].vector_count == 37);
        for (int v = 0; v < 37; ++v) {
            if (phys_codes[v] == 255) continue;
            CHECK(frames[0].vectors_5bit[v] == phys_codes[v]);
            CHECK(frames[0].reliabilities[v] >= 80);
        }

        DspSpSearchStatus st{};
        CHECK(dsp_get_sp_search_status(eng, &st) == DSP_OK);
        const double est_deg = static_cast<double>(st.channel_phase_deg_x10) / 10.0;
        double err_deg = est_deg - deg;
        while (err_deg >  180.0) err_deg -= 360.0;
        while (err_deg < -180.0) err_deg += 360.0;
        CHECK(std::fabs(err_deg) <= 8.0);

        int32_t prof[53]{};
        CHECK(dsp_get_locked_profile(eng, prof, 53) == 53);
        CHECK(std::abs(prof[26]) >= 88);
        CHECK(std::abs(prof[22] - prof[30]) <= 12);

        dsp_destroy(eng);
    }

    ++g_tests_passed;
    std::printf("[PASS] test_iq_correlator_arbitrary_phase_and_decoding (+90/-90/+45/-135 deg: 33/33 RM(1,4) exact + phase within 8 deg)\n");
}

/* Test 20: Real ADS1282 500 Hz low-power air-coupled recording (~-87 deg phase shift) coherent I/Q lock */
void test_recorded_ads1282_500hz_lowpwr_iq_lock() {
    std::ifstream in(DSP_TEST_FIXTURES "/ads1282_500hz_f13_16hz_lowpwr.i32", std::ios::binary);
    CHECK(in.good());
    std::vector<double> raw;
    int32_t s = 0;
    while (in.read(reinterpret_cast<char*>(&s), sizeof(s))) {
        raw.push_back(static_cast<double>(s));
    }
    CHECK(raw.size() > 80000);

    DspConfig cfg{};
    dsp_config_default(&cfg);
    cfg.format_id         = DSP_FMT_STD_RETR;
    cfg.carrier_freq_hz   = 16.0;
    cfg.sample_rate_hz    = 500.0;
    cfg.ncod              = 0;
    cfg.dcp_threshold     = 55;
    cfg.corrector_enabled = 1;
    cfg.enable_step_track = 1;

    DspEngine* eng = dsp_create(&cfg, nullptr);
    CHECK(eng != nullptr);
    CHECK(dsp_set_pc_filter_mode(eng, 1) == DSP_OK);

    for (size_t i = 0; i < raw.size(); i += 250) {
        CHECK(dsp_push_samples(
                  eng,
                  raw.data() + i,
                  static_cast<int32_t>(std::min<size_t>(250, raw.size() - i)),
                  0) == DSP_OK);
    }

    DspSpSearchStatus st{};
    CHECK(dsp_get_sp_search_status(eng, &st) == DSP_OK);
    CHECK(st.state == DSP_SP_TRACKING);
    CHECK(st.active_branch == DSP_SP_BRANCH_ACCUM);
    CHECK(st.profile_cosine >= 0.92);
    CHECK(std::fabs(st.estimated_period_sec - 40.3064) < 0.015);
    const double phi_deg = static_cast<double>(st.channel_phase_deg_x10) / 10.0;
    CHECK(phi_deg >= -105.0 && phi_deg <= -70.0);

    double acc_prof[53]{};
    CHECK(dsp_get_accum_profile(eng, acc_prof, 53) == 53);
    CHECK(std::fabs(acc_prof[26]) >= 0.30);

    int32_t live_pct = 0, locked_pct = 0, locks = 0;
    dsp_get_sync_corr_trace(eng, nullptr, 0, &live_pct, &locked_pct, &locks);
    CHECK(locks >= 1);

    dsp_destroy(eng);
    ++g_tests_passed;
    std::printf("[PASS] test_recorded_ads1282_500hz_lowpwr_iq_lock (T=%.4fs, phi=%.1f deg, cos=%.3f, Z=%.2f, peak=%.3f, locks=%d)\n",
                st.estimated_period_sec, phi_deg, st.profile_cosine, st.profile_z_score, std::fabs(acc_prof[26]), locks);
}

/* Test 21: Real ADS1282 500 Hz x1 weak phase-shifted recording (badph.i32):
 * verifies coherent I/Q lock (+pol, phi ~ -40..-70 deg) and confidence-gated sdvig
 * preventing low-SNR timing random walk so RM(1,4) codes & ZU stay coherent. */
void test_recorded_ads1282_500hz_badph_iq_lock_and_gated_sdvig() {
    std::ifstream in(DSP_TEST_FIXTURES "/ads1282_500hz_f13_16hz_badph.i32", std::ios::binary);
    CHECK(in.good());
    std::vector<double> raw;
    int32_t s = 0;
    while (in.read(reinterpret_cast<char*>(&s), sizeof(s))) {
        raw.push_back(static_cast<double>(s));
    }
    CHECK(raw.size() > 80000);

    struct Capture {
        std::vector<DspFrameData> frames;
        int32_t max_abs_ig{0};
    } cap;
    DspCallbacks cb{};
    cb.user_data = &cap;
    cb.on_frame = [](const DspFrameData* f, void* u) {
        static_cast<Capture*>(u)->frames.push_back(*f);
    };
    cb.on_vector = [](const DspVectorEvent* v, void* u) {
        auto* c = static_cast<Capture*>(u);
        c->max_abs_ig = std::max(c->max_abs_ig, std::abs(v->peak_offset_ig));
    };

    DspConfig cfg{};
    dsp_config_default(&cfg);
    cfg.format_id         = DSP_FMT_STD_RETR;
    cfg.carrier_freq_hz   = 16.0;
    cfg.sample_rate_hz    = 500.0;
    cfg.ncod              = 0;
    cfg.dcp_threshold     = 55;
    cfg.corrector_enabled = 1;
    cfg.enable_step_track = 1;

    DspEngine* eng = dsp_create(&cfg, &cb);
    CHECK(eng != nullptr);
    CHECK(dsp_set_pc_filter_mode(eng, 1) == DSP_OK);

    for (size_t i = 0; i < raw.size(); i += 250) {
        CHECK(dsp_push_samples(
                  eng,
                  raw.data() + i,
                  static_cast<int32_t>(std::min<size_t>(250, raw.size() - i)),
                  0) == DSP_OK);
    }

    DspSpSearchStatus st{};
    CHECK(dsp_get_sp_search_status(eng, &st) == DSP_OK);
    CHECK(st.state == DSP_SP_TRACKING);
    CHECK(st.active_branch == DSP_SP_BRANCH_ACCUM);
    CHECK(st.profile_cosine >= 0.90);
    CHECK(std::fabs(st.estimated_period_sec - 40.3064) < 0.015);
    const double phi_deg = static_cast<double>(st.channel_phase_deg_x10) / 10.0;
    CHECK(phi_deg >= -85.0 && phi_deg <= -20.0);
    CHECK(cap.frames.size() >= 2);
    CHECK(cap.max_abs_ig == 0); /* Assisted/accumulated frames stay strictly on SP-anchored grid */

    /* Known static RM(1,4) vector slots from the same bench transmitter (ads1282_500hz_f13_16hz.i32) */
    const std::pair<int, int> static_ref[] = {
        {2,7},{3,31},{4,31},{5,31},{6,16},{8,31},{9,31},{10,8},{13,31},{14,0},{15,2},
        {16,0},{18,31},{19,0},{20,0},{23,31},{24,0},{25,0},{26,15},{27,31},{28,0},
        {29,0},{31,23},{32,31},{33,0},{34,0},{35,15},{36,31}
    };
    int best_matches = 0;
    for (const auto& f : cap.frames) {
        int matches = 0;
        for (const auto& kv : static_ref) {
            if (kv.first < f.vector_count && f.vectors_5bit[kv.first] == kv.second) {
                ++matches;
            }
        }
        best_matches = std::max(best_matches, matches);
        /* Without SP-anchored grid, noisy sdvig random-walk corrupted ZU to 18..37 deg instead of ~102.3 deg */
        CHECK(std::fabs(f.zu_deg - 102.3) < 6.0);
    }
    CHECK(best_matches >= 20);

    dsp_destroy(eng);
    ++g_tests_passed;
    std::printf("[PASS] test_recorded_ads1282_500hz_badph_iq_lock_and_gated_sdvig (T=%.4fs, phi=%.1f deg, frames=%zu, best_match=%d/28, max|ig|=%d, zu=%.2f/%.2f)\n",
                st.estimated_period_sec, phi_deg, cap.frames.size(), best_matches, cap.max_abs_ig, cap.frames[0].zu_deg, cap.frames[1].zu_deg);
}

/* Test 22: Air-coupled weak phase-shifted lock (phi ~ -85 deg) -> direct wired strong signal
 * (phi ~ +12 deg, +pol) WITHOUT resetting SP history.
 * Reproduces the exact stale-phase flank/sidelobe trap (-79 deg -> -46 deg, RM 70-77%):
 * verifies immediate re-centering to the true main-lobe crest (+12 deg) with >= 90% RM quality. */
void test_phase_jump_air_to_direct_recenter_without_reset() {
    auto load_i32_vec = [](const char* path) {
        std::ifstream in(path, std::ios::binary);
        CHECK(in.good());
        std::vector<double> out;
        int32_t s = 0;
        while (in.read(reinterpret_cast<char*>(&s), sizeof(s))) {
            out.push_back(static_cast<double>(s));
        }
        return out;
    };

    const auto lowpwr = load_i32_vec(DSP_TEST_FIXTURES "/ads1282_500hz_f13_16hz_lowpwr.i32");
    const auto normal = load_i32_vec(DSP_TEST_FIXTURES "/ads1282_500hz_f13_16hz.i32");
    CHECK(lowpwr.size() > 90000);
    CHECK(normal.size() > 60000);

    /* Find exact SP start sample in `normal` and `lowpwr` (500 Hz, f=16 Hz, fmt=13) so we can
     * splice the strong direct-wired frames right onto the predicted forecast instant of `lowpwr`
     * with a ~97 deg phase jump (-85 deg -> +12 deg, inverting `normal` from -168 deg to +12 deg). */
    const double nom_h = dsp::compute_nominal_step_h(500.0, 16.0, DSP_SRC_LEGACY_SERIAL);
    const auto spec = dsp::compute_sp_timing_spec(DSP_FMT_STD_RETR, 16.0);
    const int64_t frame_in_samples = static_cast<int64_t>(std::llround(spec.t0_sec * 500.0)); /* ~20153 */

    struct Capture {
        std::vector<DspFrameData> frames;
        std::vector<double> frame_mean_rm_pct;
        double cur_rm_sum{0.0};
        int32_t cur_rm_cnt{0};
    } cap;
    DspCallbacks cb{};
    cb.user_data = &cap;
    cb.on_vector = [](const DspVectorEvent* v, void* u) {
        auto* c = static_cast<Capture*>(u);
        c->cur_rm_sum += static_cast<double>(v->reliability_pct);
        c->cur_rm_cnt += 1;
    };
    cb.on_frame = [](const DspFrameData* f, void* u) {
        auto* c = static_cast<Capture*>(u);
        c->frames.push_back(*f);
        const double avg = (c->cur_rm_cnt > 0) ? (c->cur_rm_sum / static_cast<double>(c->cur_rm_cnt)) : 0.0;
        c->frame_mean_rm_pct.push_back(avg);
        c->cur_rm_sum = 0.0;
        c->cur_rm_cnt = 0;
    };

    DspConfig cfg{};
    dsp_config_default(&cfg);
    cfg.format_id         = DSP_FMT_STD_RETR;
    cfg.carrier_freq_hz   = 16.0;
    cfg.sample_rate_hz    = 500.0;
    cfg.ncod              = 0;
    cfg.dcp_threshold     = 55;
    cfg.corrector_enabled = 1;
    cfg.enable_step_track = 1;

    DspEngine* eng = dsp_create(&cfg, &cb);
    CHECK(eng != nullptr);
    CHECK(dsp_set_pc_filter_mode(eng, 1) == DSP_OK);

    /* Phase 1: Stream full weak air-coupled recording until SpAccumulator locks at phi ~ -85 deg */
    for (size_t i = 0; i < lowpwr.size(); i += 250) {
        CHECK(dsp_push_samples(
                  eng,
                  lowpwr.data() + i,
                  static_cast<int32_t>(std::min<size_t>(250, lowpwr.size() - i)),
                  0) == DSP_OK);
    }
    DspSpSearchStatus st_weak{};
    CHECK(dsp_get_sp_search_status(eng, &st_weak) == DSP_OK);
    CHECK(st_weak.state == DSP_SP_TRACKING);
    const double phi_weak_deg = static_cast<double>(st_weak.channel_phase_deg_x10) / 10.0;
    CHECK(phi_weak_deg >= -105.0 && phi_weak_deg <= -70.0);
    /* If a weak frame was already mid-decode when lowpwr ended, the first direct-wired SP
     * produces the frame right after that in-progress boundary frame completes. */
    const size_t first_direct_idx = cap.frames.size() + ((cap.cur_rm_cnt > 0) ? 1u : 0u);

    /* Locate first SP sample in `normal` and last SP modulo in `lowpwr` so the spliced strong
     * SP lands directly inside `SpAccumulator::step_tracking`'s forecast window (worst-case trap). */
    dsp::SoftCorrelator corr;
    corr.set_codebook(0);
    auto find_first_sp_input = [&](const std::vector<double>& sig, size_t max_n, int n_stack) -> int64_t {
        dsp::PcFrontendFilter flt;
        flt.configure(500.0, 16.0, true, true);
        const size_t n = std::min(sig.size(), max_n);
        std::vector<double> fbuf(n);
        flt.process_block(sig.data(), fbuf.data(), n);
        dsp::VirtualGridResampler res;
        res.reset(nom_h, spec.frame_virtual_samples);
        std::vector<double> vbuf;
        res.push_filtered(fbuf.data(), fbuf.size(), vbuf);
        int64_t best_v = 200;
        double best_m = 0.0;
        const int64_t fv = spec.frame_virtual_samples;
        for (int64_t v = 200; v < fv; v += 2) {
            if (static_cast<size_t>(v + (n_stack - 1) * fv + DSP_SYNC_SAMPLES) >= vbuf.size()) break;
            double si = 0.0, sq = 0.0;
            for (int f = 0; f < n_stack; ++f) {
                const auto iq = corr.correlate_sync_iq_at(vbuf.data() + v + f * fv);
                si += iq.i;
                sq += iq.q;
            }
            const double m = std::hypot(si, sq) / static_cast<double>(n_stack);
            if (m > best_m) {
                best_m = m;
                best_v = v;
            }
        }
        return static_cast<int64_t>(std::llround(static_cast<double>(best_v) * nom_h));
    };

    const int64_t lowpwr_sp0 = find_first_sp_input(lowpwr, 90000, 3);
    const int64_t normal_sp0 = find_first_sp_input(normal, 45000, 1);
    const int64_t next_forecast_in =
        lowpwr_sp0 + ((static_cast<int64_t>(lowpwr.size()) - lowpwr_sp0) / frame_in_samples + 1) * frame_in_samples;
    const int64_t wait_to_forecast = next_forecast_in - static_cast<int64_t>(lowpwr.size());
    /* Choose start index in `normal` so `normal_sp0` (or `normal_sp0 + frame_in_samples`) lands right at `next_forecast_in` */
    int64_t normal_start = normal_sp0 - wait_to_forecast;
    while (normal_start < 0) normal_start += frame_in_samples;

    /* Negate `normal` so its wired phase is +11.8 deg (pol = +1), matching the user's -79 deg -> +5 deg jump */
    std::vector<double> direct_wired;
    const size_t splice_len = std::min<size_t>(55000, normal.size() - static_cast<size_t>(normal_start));
    direct_wired.reserve(splice_len);
    for (size_t i = 0; i < splice_len; ++i) {
        direct_wired.push_back(-normal[static_cast<size_t>(normal_start) + i]);
    }

    /* Phase 2: Stream direct wired signal WITHOUT calling dsp_reset_sp_history() */
    for (size_t i = 0; i < direct_wired.size(); i += 250) {
        CHECK(dsp_push_samples(
                  eng,
                  direct_wired.data() + i,
                  static_cast<int32_t>(std::min<size_t>(250, direct_wired.size() - i)),
                  0) == DSP_OK);
    }

    DspSpSearchStatus st_direct{};
    CHECK(dsp_get_sp_search_status(eng, &st_direct) == DSP_OK);
    CHECK(st_direct.state == DSP_SP_TRACKING);
    const double phi_direct_deg = static_cast<double>(st_direct.channel_phase_deg_x10) / 10.0;
    /* Must immediately re-center to true wired main lobe (+11.8 deg), NOT stay trapped at -46..-79 deg */
    CHECK(phi_direct_deg >= 0.0 && phi_direct_deg <= 25.0);
    CHECK(st_direct.polarity == 1);

    CHECK(cap.frames.size() >= first_direct_idx + 2);
    const double first_direct_rm_avg = cap.frame_mean_rm_pct[first_direct_idx];
    const double last_direct_rm_avg  = cap.frame_mean_rm_pct.back();
    CHECK(cap.frames[first_direct_idx].sync_corr_pct >= 90);
    CHECK(first_direct_rm_avg >= 90.0);
    CHECK(last_direct_rm_avg >= 92.0);
    CHECK(std::fabs(cap.frames.back().zu_deg - 102.30) < 0.5);

    dsp_destroy(eng);
    ++g_tests_passed;
    std::printf("[PASS] test_phase_jump_air_to_direct_recenter_without_reset (phi: %.1f -> %.1f deg, direct RM=%.1f%%/%.1f%%, ZU=%.2f)\n",
                phi_weak_deg, phi_direct_deg, first_direct_rm_avg, last_direct_rm_avg, cap.frames.back().zu_deg);
}

/* Test 23: RM(1,4) code-quality verification of SP hypotheses:
 * 1) Strong SP locked on +13 sidelobe with poor RM quality snaps back to true main lobe in history;
 * 2) False strong SP on noise with poor RM quality is immediately rejected (DSP_SP_REJECT_VERIFY_FAILED);
 * 3) Genuine weak signal (-12.8 dB RM margin ~8.5%) is never falsely rejected;
 * 4) Weak false lock with 3 consecutive pure-noise RM frames is cleanly rejected. */
void test_rm_quality_verifies_sp_hypothesis_and_rejects_sidelobe() {
    auto load_i32_vec = [](const char* path, size_t max_n) {
        std::ifstream in(path, std::ios::binary);
        CHECK(in.good());
        std::vector<double> out;
        int32_t s = 0;
        while (out.size() < max_n && in.read(reinterpret_cast<char*>(&s), sizeof(s))) {
            out.push_back(static_cast<double>(s));
        }
        return out;
    };

    const double nom_h = dsp::compute_nominal_step_h(500.0, 16.0, DSP_SRC_LEGACY_SERIAL);
    const auto spec = dsp::compute_sp_timing_spec(DSP_FMT_STD_RETR, 16.0);

    /* Case 1: Strong signal in history, erroneously locked on +13 sidelobe -> RM check snaps to main lobe */
    {
        const auto normal = load_i32_vec(DSP_TEST_FIXTURES "/ads1282_500hz_f13_16hz.i32", 30000);
        dsp::PcFrontendFilter flt;
        flt.configure(500.0, 16.0, true, true);
        std::vector<double> fbuf(normal.size());
        flt.process_block(normal.data(), fbuf.data(), normal.size());

        /* Find exact main-lobe SP coordinate */
        dsp::VirtualGridResampler res;
        res.reset(nom_h, spec.frame_virtual_samples);
        std::vector<double> vbuf;
        res.push_filtered(fbuf.data(), fbuf.size(), vbuf);
        dsp::SoftCorrelator corr;
        corr.set_codebook(0);
        int64_t best_v = 200;
        double best_m = 0.0;
        double true_phi_deg = 0.0;
        for (int64_t v = 200; v < spec.frame_virtual_samples; ++v) {
            if (static_cast<size_t>(v + DSP_SYNC_SAMPLES) > vbuf.size()) break;
            const auto iq = corr.correlate_sync_iq_at(vbuf.data() + v);
            const double m = std::hypot(iq.i, iq.q);
            if (m > best_m) {
                best_m = m;
                best_v = v;
                true_phi_deg = std::atan2(iq.q, iq.i) * (180.0 / 3.14159265358979323846);
            }
        }
        const auto sl_iq = corr.correlate_sync_iq_at(vbuf.data() + best_v + 13);
        const double sl_phi = std::atan2(sl_iq.q, sl_iq.i);

        dsp::SpAccumulator accum;
        accum.configure(500.0, 16.0, DSP_FMT_STD_RETR, 0, DSP_SRC_LEGACY_SERIAL, true, true);
        dsp::SpAccumulator::PeriodAdjustment adj{};
        for (size_t i = 0; i < fbuf.size(); i += 250) {
            accum.push_filtered(fbuf.data() + i, std::min<size_t>(250, fbuf.size() - i), true, true, adj);
        }

        /* Simulate erroneous lock on +13 chip sidelobe (57%, wrong phase ~ -33 deg) */
        const double sl_in = static_cast<double>(best_v + 13) * nom_h;
        accum.report_fast_lock(sl_in, (sl_iq.i >= 0.0) ? 1 : -1, sl_phi, 57, true, adj);

        /* Report measured +13 sidelobe RM(1,4) quality -> must re-center onto true main lobe */
        dsp::SpAccumulator::FrameRmQuality bad_sl{};
        bad_sl.vector_count       = 33;
        bad_sl.sp_reliability_pct = 57;
        bad_sl.mean_best_pct      = 46.0;
        bad_sl.mean_second_pct    = 41.9;
        bad_sl.mean_margin_pct    = 4.1;
        bad_sl.mean_ratio         = 1.10;
        bad_sl.was_fast_branch    = true;
        CHECK(accum.report_frame_rm_quality(bad_sl) == true);

        DspSpSearchStatus st{};
        accum.get_status(st);
        CHECK(st.state == DSP_SP_TRACKING);
        const double snapped_phi_deg = static_cast<double>(st.channel_phase_deg_x10) / 10.0;
        double dphi = std::fabs(snapped_phi_deg - true_phi_deg);
        if (dphi > 180.0) dphi = 360.0 - dphi;
        CHECK(dphi < 15.0);
        CHECK(st.accum_mean_peak >= 0.85);
    }

    /* Case 2, 3, 4: Pure noise in history -> false strong SP rejected immediately; weak real RM accepted;
     * 3 consecutive pure-noise weak frames rejected. */
    {
        const auto noise = load_i32_vec(DSP_TEST_FIXTURES "/ads1282_500hz_noise.i32", 25000);
        dsp::PcFrontendFilter flt;
        flt.configure(500.0, 16.0, true, true);
        std::vector<double> fbuf(noise.size());
        flt.process_block(noise.data(), fbuf.data(), noise.size());

        dsp::SpAccumulator accum;
        accum.configure(500.0, 16.0, DSP_FMT_STD_RETR, 0, DSP_SRC_LEGACY_SERIAL, true, true);
        dsp::SpAccumulator::PeriodAdjustment adj{};
        for (size_t i = 0; i < fbuf.size(); i += 250) {
            accum.push_filtered(fbuf.data() + i, std::min<size_t>(250, fbuf.size() - i), true, true, adj);
        }

        /* Case 2: False strong SP (58%) with sidelobe/noise RM quality -> immediate rejection */
        accum.report_fast_lock(5000.0, 1, 0.2, 58, true, adj);
        dsp::SpAccumulator::FrameRmQuality false_strong{};
        false_strong.vector_count       = 33;
        false_strong.sp_reliability_pct = 58;
        false_strong.mean_best_pct      = 45.0;
        false_strong.mean_second_pct    = 40.5;
        false_strong.mean_margin_pct    = 4.5;
        false_strong.mean_ratio         = 1.11;
        false_strong.was_fast_branch    = true;
        CHECK(accum.report_frame_rm_quality(false_strong) == true);
        DspSpSearchStatus st{};
        accum.get_status(st);
        CHECK(st.state == DSP_SP_SEARCH);
        CHECK(st.last_reject_reason == DSP_SP_REJECT_VERIFY_FAILED);

        /* Case 3: Genuine weak -12.8 dB RM quality (margin 8.5%, ratio 1.38) -> NEVER rejected */
        accum.report_fast_lock(5000.0, 1, -1.1, 33, true, adj);
        dsp::SpAccumulator::FrameRmQuality true_weak{};
        true_weak.vector_count       = 33;
        true_weak.sp_reliability_pct = 33;
        true_weak.mean_best_pct      = 33.0;
        true_weak.mean_second_pct    = 24.5;
        true_weak.mean_margin_pct    = 8.5;
        true_weak.mean_ratio         = 1.38;
        for (int f = 0; f < 5; ++f) {
            CHECK(accum.report_frame_rm_quality(true_weak) == false);
        }
        accum.get_status(st);
        CHECK(st.state == DSP_SP_TRACKING);

        /* Case 4: Weak false lock with 3 consecutive pure-noise RM frames -> rejected on 3rd frame */
        dsp::SpAccumulator::FrameRmQuality weak_noise{};
        weak_noise.vector_count       = 33;
        weak_noise.sp_reliability_pct = 28;
        weak_noise.mean_best_pct      = 19.3;
        weak_noise.mean_second_pct    = 15.6;
        weak_noise.mean_margin_pct    = 3.7;
        weak_noise.mean_ratio         = 1.24;
        CHECK(accum.report_frame_rm_quality(weak_noise) == false);
        CHECK(accum.report_frame_rm_quality(weak_noise) == false);
        CHECK(accum.report_frame_rm_quality(weak_noise) == true);
        accum.get_status(st);
        CHECK(st.state == DSP_SP_SEARCH);
        CHECK(st.last_reject_reason == DSP_SP_REJECT_VERIFY_FAILED);
    }

    ++g_tests_passed;
    std::printf("[PASS] test_rm_quality_verifies_sp_hypothesis_and_rejects_sidelobe\n");
}

// ============================================================================
// Test 24: Toolface event reports min(rel[HI], rel[LO]) across all OTK formats
// ============================================================================
void test_toolface_reports_min_pair_reliability() {
    auto run_pair = [](DspFrameFormat fmt, int32_t hi, int32_t lo, int32_t rel_hi, int32_t rel_lo) -> DspToolfaceEvent {
        dsp::FrameDecoder dec;
        DspConfig cfg{};
        dsp_config_default(&cfg);
        cfg.format_id = fmt;
        dec.configure(cfg);
        dec.begin_frame(1, 1, 90, 1.923, 0);

        DspToolfaceEvent captured{};
        bool fired = false;
        auto sink = [&](const DspToolfaceEvent& evt) {
            captured = evt;
            fired = true;
        };

        dec.process_logical_vector(hi, 0x05u, rel_hi, 0.2, sink);
        CHECK(!fired);
        dec.process_logical_vector(lo, 0x10u, rel_lo, 0.2, sink);
        CHECK(fired);
        return captured;
    };

    // Format 1 (StdGk): OTK1=(1,2), AZ1=(8,9), OTKu=(10,11)
    CHECK(run_pair(DSP_FMT_STD_GK, 1, 2, 32, 92).reliability_pct == 32);
    CHECK(run_pair(DSP_FMT_STD_GK, 8, 9, 95, 41).reliability_pct == 41);
    CHECK(run_pair(DSP_FMT_STD_GK, 10, 11, 28, 88).reliability_pct == 28);

    // Format 13 (StdRetr): OTK1=(2,3), AZ2=(17,18), OTKu=(9,10)
    CHECK(run_pair(DSP_FMT_STD_RETR, 2, 3, 44, 96).reliability_pct == 44);
    CHECK(run_pair(DSP_FMT_STD_RETR, 17, 18, 87, 39).reliability_pct == 39);
    CHECK(run_pair(DSP_FMT_STD_RETR, 9, 10, 50, 91).reliability_pct == 50);

    // Format 2 (NdmGkRetr): OTK1=(2,3), AZ1=(8,9), OTKu=(15,16)
    CHECK(run_pair(DSP_FMT_NDM_GK_RETR, 2, 3, 25, 90).reliability_pct == 25);
    CHECK(run_pair(DSP_FMT_NDM_GK_RETR, 8, 9, 91, 47).reliability_pct == 47);
    CHECK(run_pair(DSP_FMT_NDM_GK_RETR, 15, 16, 33, 85).reliability_pct == 33);

    // ZTS sentinel codes (raw8=255 -> 361.4 deg, OTKu=1000 -> 400.0 deg) emit angle_deg = -1.0 (N/A)
    {
        dsp::FrameDecoder dec;
        DspConfig cfg{};
        dsp_config_default(&cfg);
        cfg.format_id = DSP_FMT_STD_RETR;
        dec.configure(cfg);
        dec.begin_frame(1, 1, 95, 1.923, 0);

        std::vector<DspToolfaceEvent> evts;
        auto sink = [&](const DspToolfaceEvent& e) { evts.push_back(e); };
        dec.process_logical_vector(2, 7u, 94, 0.1, sink);
        dec.process_logical_vector(3, 31u, 42, 0.1, sink);   // OTK1 = 255 -> sentinel
        dec.process_logical_vector(9, 31u, 96, 0.1, sink);
        dec.process_logical_vector(10, 8u, 95, 0.1, sink);   // OTKu = 1000 -> sentinel
        CHECK(evts.size() == 2);
        CHECK(evts[0].angle_deg < 0.0 && evts[0].reliability_pct == 42);
        CHECK(evts[1].angle_deg < 0.0 && evts[1].reliability_pct == 95);
    }

    ++g_tests_passed;
    std::printf("[PASS] test_toolface_reports_min_pair_reliability\n");
}

// ============================================================================
// Test 25 (DSP-05): Full Format #2 (NDM+GK+Retr) & Format #12/#13 OBOR decode
// ============================================================================
void test_format2_and_format12_13_full_decode() {
    /* Helper matching ZBT-AMK pars_16to5(src, beg_src, end_src, dst, beg_dst, end_dst) */
    auto pack_bits = [](uint16_t src, int beg_src, int end_src, uint8_t& dst, int beg_dst, int end_dst) {
        const int len = beg_src - end_src + 1;
        CHECK(len == (beg_dst - end_dst + 1));
        const uint16_t mask = static_cast<uint16_t>((1u << len) - 1u);
        const uint8_t bits = static_cast<uint8_t>((src >> end_src) & mask);
        dst = static_cast<uint8_t>((dst & ~(mask << end_dst)) | (bits << end_dst));
    };

    auto encode_format2 = [&](int32_t hx_in, int32_t hy_in, int32_t hz_in, int qual_stat,
                              uint8_t srv_mode, uint16_t srv_val, uint8_t vibr,
                              uint16_t zu_ndm_x10, uint16_t rpm_ndm, uint16_t tok_ndm,
                              int16_t wob_x10, uint16_t peak_x100, int16_t torque_x10,
                              uint16_t press_atm, uint8_t temp_ndm_c, uint16_t du_mv) {
        std::array<uint8_t, 104> cod{};
        cod[0] = static_cast<uint8_t>(0x10u | (srv_mode & 0x0Fu)); /* static=1 + service_mode */

        /* ZU = 67.25 deg -> raw12 = round(6725 / (10240/4096)) = 2690 */
        const uint16_t zu_raw = 2690u;
        cod[12] = static_cast<uint8_t>((zu_raw >> 7) & 0x1Fu);
        cod[13] = static_cast<uint8_t>((zu_raw >> 2) & 0x1Fu);
        pack_bits(zu_raw, 1, 0, cod[100], 4, 3);

        /* OTKu = 123.6 deg -> raw = 309 */
        const uint16_t otku_raw = 309u;
        cod[15] = static_cast<uint8_t>((otku_raw >> 5) & 0x1Fu);
        cod[16] = static_cast<uint8_t>(otku_raw & 0x1Fu);

        /* GMOD = 1.0 + 49/4096 */
        const uint16_t gmod_raw = 49u;
        cod[14] = static_cast<uint8_t>((gmod_raw >> 5) & 0x1Fu);
        cod[28] = static_cast<uint8_t>(gmod_raw & 0x1Fu);

        /* OBOR service word (grand_zap2.c set_OBOR for Format 2) */
        pack_bits(srv_val, 9, 8, cod[2],  4, 3);
        pack_bits(srv_val, 7, 6, cod[4],  4, 3);
        pack_bits(srv_val, 5, 4, cod[6],  4, 3);
        pack_bits(srv_val, 3, 2, cod[8],  4, 3);
        pack_bits(srv_val, 1, 0, cod[10], 4, 3);

        /* VIBR ZTS (grand_zap2.c set_mode2) */
        pack_bits(vibr, 5, 4, cod[24], 4, 3);
        pack_bits(vibr, 3, 2, cod[26], 4, 3);
        pack_bits(vibr, 1, 0, cod[34], 4, 3);

        /* Hx, Hy, Hz + doubling flags in ZUndm_H_R2 (cod[46] bits 4,3,2) */
        int32_t hx = hx_in, hy = hy_in, hz = hz_in;
        if (hx > 2047 || hx < -2048) { hx >>= 1; pack_bits(1, 0, 0, cod[46], 4, 4); }
        pack_bits(static_cast<uint16_t>(hx), 11, 7, cod[29], 4, 0);
        pack_bits(static_cast<uint16_t>(hx), 6,  2, cod[30], 4, 0);
        pack_bits(static_cast<uint16_t>(hx), 1,  0, cod[31], 4, 3);

        if (hy > 2047 || hy < -2048) { hy >>= 1; pack_bits(1, 0, 0, cod[46], 3, 3); }
        pack_bits(static_cast<uint16_t>(hy), 11, 9, cod[31], 2, 0);
        pack_bits(static_cast<uint16_t>(hy), 8,  4, cod[32], 4, 0);
        pack_bits(static_cast<uint16_t>(hy), 3,  2, cod[36], 4, 3);
        pack_bits(static_cast<uint16_t>(hy), 1,  0, cod[38], 4, 3);

        if (hz > 2047 || hz < -2048) { hz >>= 1; pack_bits(1, 0, 0, cod[46], 2, 2); }
        pack_bits(static_cast<uint16_t>(hz), 11, 10, cod[40], 4, 3);
        pack_bits(static_cast<uint16_t>(hz), 9,  8,  cod[42], 4, 3);
        pack_bits(static_cast<uint16_t>(hz), 7,  3,  cod[44], 4, 0);
        pack_bits(static_cast<uint16_t>(hz), 2,  0,  cod[45], 4, 2);
        pack_bits(static_cast<uint16_t>(qual_stat ? 1 : 0), 0, 0, cod[45], 1, 1);

        /* NDM parameters (format2_handler.c set_ndm) */
        pack_bits(zu_ndm_x10, 10, 9, cod[46], 1, 0);
        pack_bits(zu_ndm_x10, 8,  4, cod[47], 4, 0);
        pack_bits(zu_ndm_x10, 3,  2, cod[49], 4, 3);
        pack_bits(zu_ndm_x10, 1,  0, cod[51], 4, 3);

        pack_bits(rpm_ndm, 8, 7, cod[53], 4, 3);
        pack_bits(rpm_ndm, 6, 5, cod[55], 4, 3);
        pack_bits(rpm_ndm, 4, 3, cod[57], 4, 3);
        pack_bits(rpm_ndm, 2, 0, cod[59], 4, 2);

        pack_bits(peak_x100, 14, 10, cod[75], 4, 0);
        pack_bits(peak_x100, 9,  5,  cod[76], 4, 0);
        pack_bits(peak_x100, 4,  0,  cod[77], 4, 0);

        /* Set IND[0] = 1 in TOK_H_R2 bit 4 to verify TOK_NDM does NOT leak IND bit! */
        pack_bits(1, 0, 0, cod[61], 4, 4);
        pack_bits(tok_ndm, 10, 7, cod[61], 3, 0);
        pack_bits(tok_ndm, 6,  2, cod[62], 4, 0);
        pack_bits(tok_ndm, 1,  0, cod[64], 4, 3);

        const uint16_t wob_u = static_cast<uint16_t>(wob_x10) & 0x01FFu;
        pack_bits(wob_u, 8, 7, cod[66], 4, 3);
        pack_bits(wob_u, 6, 5, cod[68], 4, 3);
        pack_bits(wob_u, 4, 3, cod[70], 4, 3);
        pack_bits(wob_u, 2, 1, cod[72], 4, 3);
        pack_bits(wob_u, 0, 0, cod[74], 4, 4);

        const uint16_t torq_u = static_cast<uint16_t>(torque_x10) & 0x01FFu;
        pack_bits(torq_u, 8, 5, cod[74], 3, 0);
        pack_bits(torq_u, 4, 3, cod[79], 4, 3);
        pack_bits(torq_u, 2, 1, cod[81], 4, 3);
        pack_bits(torq_u, 0, 0, cod[83], 4, 4);

        pack_bits(press_atm, 8, 8, cod[83], 3, 3);
        pack_bits(press_atm, 7, 6, cod[85], 4, 3);
        pack_bits(press_atm, 5, 4, cod[87], 4, 3);
        pack_bits(press_atm, 3, 0, cod[89], 4, 1);

        pack_bits(temp_ndm_c, 7, 7, cod[89], 0, 0);
        pack_bits(temp_ndm_c, 6, 2, cod[90], 4, 0);
        pack_bits(temp_ndm_c, 1, 0, cod[91], 4, 3);
        /* Set QUAL_NDM = 1 in TEMPndm_L_R2 bit 2 to verify no bit leakage! */
        pack_bits(1, 0, 0, cod[91], 2, 2);

        pack_bits(du_mv, 12, 11, cod[91], 1, 0);
        pack_bits(du_mv, 10, 6,  cod[92], 4, 0);
        pack_bits(du_mv, 5,  4,  cod[94], 4, 3);
        pack_bits(du_mv, 3,  2,  cod[96], 4, 3);
        pack_bits(du_mv, 1,  0,  cod[98], 4, 3);
        return cod;
    };

    dsp::FrameDecoder dec;
    DspConfig cfg{};
    dsp_config_default(&cfg);
    cfg.format_id = DSP_FMT_NDM_GK_RETR;
    dec.configure(cfg);

    auto run_f2 = [&](const std::array<uint8_t, 104>& cod, int frame_no) {
        dec.begin_frame(frame_no, 1, 95, 1.923, 0);
        auto sink = [](const DspToolfaceEvent&) {};
        for (int k = 0; k < 104; ++k) {
            if (k == 1 || k == 17 || k == 33 || k == 48 || k == 63 || k == 78 || k == 93) continue;
            dec.process_logical_vector(k, cod[static_cast<size_t>(k)], 95, 0.1, sink);
        }
        dec.finish_frame();
        return dec.current_frame();
    };

    /* Frame 1: Hx=-2600 (doubled), Hy=+1450, Hz=+3100 (doubled), Volt=14.8V, NDM full set */
    const auto cod1 = encode_format2(-2600, 1450, 3100, 1, 2, 148, 45,
                                     900, 311, 1789, -101, 8432, -255, 250, 135, 4567);
    const DspFrameData f1 = run_f2(cod1, 1);
    CHECK(f1.hx == -2600 * 40);
    CHECK(f1.hy ==  1450 * 40);
    CHECK(f1.hz ==  3100 * 40);
    CHECK(f1.h_total > 100000.0);
    CHECK(f1.qual_stat == 1);
    CHECK(std::fabs(f1.zu_deg - 67.25) < 0.05);
    CHECK(std::fabs(f1.volt_zts - 14.8) < 1e-6);
    CHECK(f1.vibr_zts == 45);
    CHECK(std::fabs(f1.zu_ndm_deg - 90.0) < 1e-6);
    CHECK(f1.rpm_ndm == 311);
    CHECK(f1.tok_ndm == 1789);
    CHECK(std::fabs(f1.wob_ndm - (-10.1)) < 1e-6);
    CHECK(std::fabs(f1.peak_ndm - 84.32) < 1e-6);
    CHECK(std::fabs(f1.torque_ndm - (-25.5)) < 1e-6);
    CHECK(std::fabs(f1.press_ndm * 9.869232667160128 - 250.0) < 1e-6);
    CHECK(std::fabs(f1.temp_ndm - 135.0) < 1e-6);
    CHECK(std::fabs(f1.du_ndm - 4.567) < 1e-6);

    /* Frame 2: different Hx/Hy/Hz without doubling + Battery=77% -> no bleed from Frame 1 */
    const auto cod2 = encode_format2(300, -400, 900, 0, 9, 77, 12,
                                     455, 120, 512, 84, 1205, 63, 180, 42, 3300);
    const DspFrameData f2 = run_f2(cod2, 2);
    CHECK(f2.hx == 300 * 40);
    CHECK(f2.hy == -400 * 40);
    CHECK(f2.hz == 900 * 40);
    CHECK(f2.qual_stat == 0);
    CHECK(f2.battery_pct == 77);
    CHECK(f2.vibr_zts == 12);
    CHECK(std::fabs(f2.zu_ndm_deg - 45.5) < 1e-6);
    CHECK(f2.rpm_ndm == 120);
    CHECK(f2.tok_ndm == 512);
    CHECK(std::fabs(f2.wob_ndm - 8.4) < 1e-6);
    CHECK(std::fabs(f2.torque_ndm - 6.3) < 1e-6);
    CHECK(std::fabs(f2.temp_ndm - 42.0) < 1e-6);
    CHECK(std::fabs(f2.du_ndm - 3.300) < 1e-6);

    /* Formats 12 & 13: verify OBOR service word decoding (temp, volt, battery) */
    for (int fmt : { static_cast<int>(DSP_FMT_STD), static_cast<int>(DSP_FMT_STD_RETR) }) {
        cfg.format_id = fmt;
        dec.configure(cfg);
        const bool r12 = (fmt == DSP_FMT_STD);
        const int idx[5] = { r12 ? 1 : 2, r12 ? 6 : 7, r12 ? 10 : 12, r12 ? 15 : 17, r12 ? 19 : 22 };
        auto send_obor = [&](uint8_t mode, uint16_t val) {
            std::array<uint8_t, 37> v{};
            v[0] = mode & 0x0Fu;
            pack_bits(val, 9, 8, v[static_cast<size_t>(idx[0])], 4, 3);
            pack_bits(val, 7, 6, v[static_cast<size_t>(idx[1])], 4, 3);
            pack_bits(val, 5, 4, v[static_cast<size_t>(idx[2])], 4, 3);
            pack_bits(val, 3, 2, v[static_cast<size_t>(idx[3])], 4, 3);
            pack_bits(val, 1, 0, v[static_cast<size_t>(idx[4])], 4, 3);
            dec.begin_frame(1, 1, 95, 1.923, 0);
            auto sink = [](const DspToolfaceEvent&) {};
            const int total = r12 ? 33 : 37;
            for (int k = 0; k < total; ++k) {
                if (!r12 && (k == 1 || k == 11 || k == 21 || k == 30)) continue;
                dec.process_logical_vector(k, v[static_cast<size_t>(k)], 95, 0.1, sink);
            }
            return dec.current_frame();
        };
        const DspFrameData ft = send_obor(1, 62);
        CHECK(std::fabs(ft.temp_zts - 62.0) < 1e-6);
        const DspFrameData fv = send_obor(2, 124);
        CHECK(std::fabs(fv.volt_zts - 12.4) < 1e-6);
        const DspFrameData fb = send_obor(9, 88);
        CHECK(fb.battery_pct == 88);
    }

    /* Generator RPM: service option 0 must use each format's real OBOR layout.
       In formats 1/11 the positions GK1_H / GK2_H are essential, unlike 12/13.
       Test actual zero after a nonzero, plus multiplexed temperature retaining RPM. */
    struct RpmFormat { int fmt; int total; std::array<int, 5> slots; };
    const RpmFormat rpm_formats[] = {
        { DSP_FMT_STD_GK,      39, { 1, 3, 8, 12, 14 } },
        { DSP_FMT_GK_RETR,     43, { 2, 4, 9, 14, 16 } },
        { DSP_FMT_NDM_GK_RETR,104, { 2, 4, 6, 8, 10 } },
        { DSP_FMT_STD,         33, { 1, 6, 10, 15, 19 } },
        { DSP_FMT_STD_RETR,    37, { 2, 7, 12, 17, 22 } }
    };
    for (const auto& fmt : rpm_formats) {
        cfg.format_id = fmt.fmt;
        dec.configure(cfg);
        auto send_service = [&](uint8_t mode, uint16_t val) {
            std::array<uint8_t, 104> v{};
            v[0] = mode;
            for (int j = 0; j < 5; ++j) {
                pack_bits(val, 9 - 2*j, 8 - 2*j, v[static_cast<size_t>(fmt.slots[j])], 4, 3);
            }
            // Unrelated azimuth/toolface fragments would corrupt the former
            // duplicate #12/#13 branch in #1/#11, but must be ignored.
            if (fmt.fmt == DSP_FMT_STD_GK) { v[19] = 24u; v[23] = 24u; }
            if (fmt.fmt == DSP_FMT_GK_RETR) { v[21] = 24u; v[26] = 24u; }
            dec.begin_frame(1, 1, 95, 1.923, 0);
            auto sink = [](const DspToolfaceEvent&) {};
            for (int k = 0; k < fmt.total; ++k)
                dec.process_logical_vector(k, v[static_cast<size_t>(k)], 95, 0.1, sink);
            return dec.current_frame();
        };
        CHECK(send_service(0, 0x2BB).rpm_zts == 699 * 20);
        const auto temperature = send_service(1, 63);
        CHECK(std::fabs(temperature.temp_zts - 63.0) < 1e-6);
        CHECK(temperature.rpm_zts == 699 * 20);
        CHECK(send_service(0, 0).rpm_zts == 0);
        CHECK(send_service(0, 1).rpm_zts == 20);
    }


    ++g_tests_passed;
    std::printf("[PASS] test_format2_and_format12_13_full_decode\n");
}

// ============================================================================
// Test 26 (DSP-04): LegacyStreamFramer splits pre/post-gap blocks & carries discontinuity
// ============================================================================
void test_legacy_stream_framer_discontinuity_and_block_split() {
    auto make_pkt32 = [](int32_t s, uint8_t trailer = 0xFFu) -> std::array<uint8_t, 6> {
        const uint32_t u = static_cast<uint32_t>(s);
        return {
            0x00u,
            static_cast<uint8_t>((u >> 24) & 0xFFu),
            static_cast<uint8_t>((u >> 16) & 0xFFu),
            static_cast<uint8_t>((u >> 8)  & 0xFFu),
            static_cast<uint8_t>(u & 0xFFu),
            trailer
        };
    };

    dsp::LegacyStreamFramer framer;
    framer.reset(32);

    /* Case A: 2 clean packets + 3 garbage bytes + 2 valid post-gap packets in ONE feed */
    std::vector<uint8_t> stream;
    for (int32_t v : { 1000, -2000 }) {
        auto p = make_pkt32(v);
        stream.insert(stream.end(), p.begin(), p.end());
    }
    stream.push_back(0xAAu);
    stream.push_back(0x55u);
    stream.push_back(0xFFu); /* trailer preceding valid post-gap packet */
    for (int32_t v : { 3000, 4000 }) {
        auto p = make_pkt32(v);
        stream.insert(stream.end(), p.begin(), p.end());
    }
    framer.feed(stream.data(), stream.size());

    double out[16]{};
    int32_t ovf = 0;
    uint32_t pkts = 0;
    /* Block 1 MUST return ONLY pre-gap samples with overflow == 0 */
    int32_t n1 = framer.read(out, 16, &ovf, &pkts);
    CHECK(n1 == 2);
    CHECK(ovf == 0);
    CHECK(out[0] == 1000.0 && out[1] == -2000.0);
    CHECK(framer.discontinuity_pending());

    /* Block 2 MUST return post-gap samples with Discontinuity (bit 1) set */
    int32_t n2 = framer.read(out, 16, &ovf, &pkts);
    CHECK(n2 == 2);
    CHECK((ovf & dsp::usov2::Receiver::Discontinuity) != 0);
    CHECK((ovf & dsp::usov2::Receiver::Overflow) == 0);
    CHECK(out[0] == 3000.0 && out[1] == 4000.0);
    CHECK(!framer.discontinuity_pending());

    /* Case B: Corruption with 0 post-gap packets carries pending discontinuity to next valid feed */
    const uint8_t garbage[] = { 0x11u, 0x22u, 0x33u, 0xFFu };
    framer.feed(garbage, sizeof(garbage));
    int32_t n3 = framer.read(out, 16, &ovf, &pkts);
    CHECK(n3 == 0);
    CHECK(framer.discontinuity_pending());

    auto p5 = make_pkt32(5555);
    framer.feed(p5.data(), p5.size());
    int32_t n4 = framer.read(out, 16, &ovf, &pkts);
    CHECK(n4 == 1);
    CHECK(out[0] == 5555.0);
    CHECK((ovf & dsp::usov2::Receiver::Discontinuity) != 0);

    /* Case C: Normal packet followed by 0xFE overflow packet splits cleanly */
    auto pn = make_pkt32(777, 0xFFu);
    auto po = make_pkt32(0x7FFFFFFF, 0xFEu);
    std::vector<uint8_t> mixed;
    mixed.insert(mixed.end(), pn.begin(), pn.end());
    mixed.insert(mixed.end(), po.begin(), po.end());
    framer.feed(mixed.data(), mixed.size());
    int32_t n5 = framer.read(out, 16, &ovf, &pkts);
    CHECK(n5 == 1 && out[0] == 777.0 && ovf == 0);
    int32_t n6 = framer.read(out, 16, &ovf, &pkts);
    CHECK(n6 == 1 && (ovf & dsp::usov2::Receiver::Overflow) != 0);

    ++g_tests_passed;
    std::printf("[PASS] test_legacy_stream_framer_discontinuity_and_block_split\n");
}

// ============================================================================
// Test 27 (DSP-06 & DSP-07): Overflow segment isolation & unified virtual locked_profile axis
// ============================================================================
void test_overflow_segment_isolation_and_profile_axis() {
    /* 27a. Verify overflow block is isolated in its own segment between clean pre/post segments */
    struct SegCapture {
        std::vector<int64_t> segments;
        std::vector<int32_t> flags;
    } cap;
    DspCallbacks cb{};
    cb.user_data = &cap;
    cb.on_signal = [](const DspSignalBlock* blk, void* u) {
        auto* c = static_cast<SegCapture*>(u);
        const DspHistoryBlock* hb = dsp_history_block_v1();
        CHECK(hb != nullptr);
        c->segments.push_back(hb->segment);
        c->flags.push_back(blk->overflow_flag);
    };
    DspConfig cfg{};
    dsp_config_default(&cfg);
    DspEngine* eng = dsp_create(&cfg, &cb);
    CHECK(eng != nullptr);
    double block[16]{};
    CHECK(dsp_push_samples(eng, block, 16, 0) == DSP_OK);
    CHECK(dsp_push_samples(eng, block, 16, dsp::usov2::Receiver::Overflow) == DSP_OK);
    CHECK(dsp_push_samples(eng, block, 16, 0) == DSP_OK);
    CHECK(cap.segments.size() == 3);
    CHECK(cap.segments[0] < cap.segments[1]);
    CHECK(cap.segments[1] < cap.segments[2]);
    CHECK(cap.flags[0] == 0 && (cap.flags[1] & 1) != 0 && cap.flags[2] == 0);
    dsp_destroy(eng);

    /* 27b. Verify locked_profile[53] uses unified virtual-sample axis across large step_h ratios */
    auto measure_half_width = [](double fs, double carrier) -> int {
        const double step_h = dsp::compute_nominal_step_h(fs, carrier, DSP_SRC_LEGACY_SERIAL);
        std::vector<uint8_t> codes(37, 5u);
        codes[1] = codes[11] = codes[21] = codes[30] = 255u;
        const auto sig = synthesize_frames(0, +1, {codes}, step_h, 1000.0, 0.0, 200);
        DspConfig c{};
        dsp_config_default(&c);
        c.format_id         = DSP_FMT_STD_RETR;
        c.carrier_freq_hz   = carrier;
        c.sample_rate_hz    = fs;
        c.corrector_enabled = 0;
        c.enable_step_track = 0;
        DspEngine* e = dsp_create(&c, nullptr);
        CHECK(e != nullptr);
        CHECK(dsp_set_pc_filter_mode(e, -1) == DSP_OK);
        for (size_t i = 0; i < sig.size(); i += 250) {
            CHECK(dsp_push_samples(e, sig.data() + i, static_cast<int32_t>(std::min<size_t>(250, sig.size() - i)), 0) == DSP_OK);
        }
        int32_t prof[53]{};
        CHECK(dsp_get_locked_profile(e, prof, 53) == 53);
        CHECK(prof[26] >= 90);
        int width = 0;
        for (int i = 0; i < 53; ++i) {
            if (prof[i] >= 50) ++width;
        }
        dsp_destroy(e);
        return width;
    };
    const int w_fast = measure_half_width(400.0, 16.0); /* step_h ~ 0.945 */
    const int w_slow = measure_half_width(250.0, 1.8);  /* step_h ~ 5.347 */
    CHECK(w_fast >= 9 && w_fast <= 17);
    CHECK(std::abs(w_fast - w_slow) <= 2);

    /* 27c. Verify build_sp_reference_profile respects source_type and independent hpf_enabled */
    const auto p_new = dsp::build_sp_reference_profile(256.0, 16.0, 0, false, true, 26, 4, DSP_SRC_NEW_ADC32);
    CHECK(p_new.mean.size() == 53);
    CHECK(p_new.mean[26] > 0.85);
    CHECK(p_new.hpf_enabled && !p_new.pc_filter_enabled);

    ++g_tests_passed;
    std::printf("[PASS] test_overflow_segment_isolation_and_profile_axis (w_16Hz=%d, w_1.8Hz=%d)\n", w_fast, w_slow);
}

// ============================================================================
// Test 28 (DSP-01 & DSP-02): Safe repeated start/stop on same handle & thread-safe step_h
// ============================================================================
void test_engine_lifecycle_restart_and_sync_op_guards() {
    DspConfig cfg{};
    dsp_config_default(&cfg);
    std::snprintf(cfg.port_or_path, sizeof(cfg.port_or_path), "NONEXISTENT_COM_9999");

    DspEngine* eng = dsp_create(&cfg, nullptr);
    CHECK(eng != nullptr);

    /* Repeated failed starts & stops on the same handle must never terminate or leave running==1 */
    CHECK(dsp_start(eng) == DSP_ERR_PORT_OPEN);
    CHECK(dsp_is_running(eng) == 0);
    CHECK(dsp_start(eng) == DSP_ERR_PORT_OPEN);
    CHECK(dsp_is_running(eng) == 0);
    dsp_stop(eng);
    CHECK(dsp_is_running(eng) == 0);

    /* Sync V2 commands on a stopped engine cleanly return NOT_FOUND */
    CHECK(dsp_uso_recalibrate(eng) == DSP_ERR_NOT_FOUND);
    CHECK(dsp_uso_reset_adc(eng) == DSP_ERR_NOT_FOUND);

    /* Concurrent dsp_get_step_h() + dsp_configure() stress test */
    std::atomic<bool> done{false};
    std::thread reader([&]() {
        while (!done.load()) {
            const double h = dsp_get_step_h(eng);
            CHECK(std::isfinite(h) && h > 0.0);
        }
    });
    for (int i = 0; i < 60; ++i) {
        cfg.carrier_freq_hz = (i % 2 == 0) ? 16.0 : 5.0;
        CHECK(dsp_configure(eng, &cfg) == DSP_OK);
    }
    done.store(true);
    reader.join();

    dsp_destroy(eng);
    ++g_tests_passed;
    std::printf("[PASS] test_engine_lifecycle_restart_and_sync_op_guards\n");
}

} // namespace

int main() {
    std::printf("=== DspCore Native C++17 Verification Suite (ISA: %s) ===\n", dsp_get_simd_isa());
    test_recorded_format13_16hz();
    test_format13_single_vector_pauses();
    test_legacy_packet_parser();
    test_double_precision_32bit_adc_correlation();
    test_two_sp_historical_frame();
    test_frame_max_history_and_cancellation();
    test_zero_latency_toolface_callback();
    test_real_legacy_kih_fir_file();
    test_pik5_dynamic_step_h_tracking();
    test_geomash_zbt_amk();
    test_retired_source_is_rejected_and_manual_push_works();
    test_uso_v2_protocol_and_abi();
    test_recorded_adc_sp_and_offline_configure();
    test_manual_gain_only();
    test_pc_frontend_filter_all_rates_and_carriers();
    test_pc_frontend_end_to_end_50hz_mains_and_dc_rejection();
    test_zts_frame_geometry();
    test_sp_timing_model_and_delta_bounds();
    test_recorded_ads1282_500hz_format13_16hz();
    test_sp_accum_weak_real_ads1282_lock_and_zero_noise_fp();
    test_sp_accum_weak_synthetic_drift_cancel_and_recovery();
    test_iq_correlator_arbitrary_phase_and_decoding();
    test_recorded_ads1282_500hz_lowpwr_iq_lock();
    test_recorded_ads1282_500hz_badph_iq_lock_and_gated_sdvig();
    test_phase_jump_air_to_direct_recenter_without_reset();
    test_rm_quality_verifies_sp_hypothesis_and_rejects_sidelobe();
    test_toolface_reports_min_pair_reliability();
    test_format2_and_format12_13_full_decode();
    test_legacy_stream_framer_discontinuity_and_block_split();
    test_overflow_segment_isolation_and_profile_axis();
    test_engine_lifecycle_restart_and_sync_op_guards();
    std::printf("=== ALL %d TESTS PASSED ===\n", g_tests_passed);
    return 0;
}
