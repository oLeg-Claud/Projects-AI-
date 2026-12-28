#include "../include/dsp_core_api.h"
#include "dsp_internal.hpp"
#include "uso_source.hpp"
#include "fir_resampler.hpp"
#include "pc_frontend_filter.hpp"
#include "correlator.hpp"
#include "frame_decoder.hpp"
#include "azimuth_corrector.hpp"
#include "rm_context_decoder.hpp"
#include "sp_accumulator.hpp"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstring>
#include <limits>
#include <memory>
#include <deque>
#include <optional>
#include <mutex>
#include <thread>
#include <vector>

static thread_local const DspHistoryBlock* dispatched_history = nullptr;

struct PendingCallbacks {
    DspHistoryBlock block{};
    std::vector<DspHistoryGrid> grids;
    std::vector<double>           raw_copy;
    std::vector<double>           filtered_copy;
    int32_t                       overflow_flag{0};
    bool                          has_signal{false};
    std::vector<DspVectorEvent>   vectors;
    std::vector<DspToolfaceEvent> toolfaces;
    std::vector<DspFrameData>     frames;
};

#ifdef DSPCORE_TEST_MOCK_SOURCE
#include <functional>
namespace dsp {
std::function<std::unique_ptr<IUsoSource>(const DspConfig&)>& test_source_factory() {
    static std::function<std::unique_ptr<IUsoSource>(const DspConfig&)> fn;
    return fn;
}
std::atomic<int32_t>& test_sync_op_timeout_ms() {
    static std::atomic<int32_t> ms{0};
    return ms;
}
} // namespace dsp
#endif

struct DspEngine {
    enum class State {
        SearchingSync = 0,
        DecodingVectors = 1
    };

    DspConfig       cfg{};
    DspUsoV2Options v2_opts{};
    DspUsoRuntimeInfo cached_uso_info{};
    DspCallbacks    callbacks{};
    dsp::FirFilter            fir;
    dsp::PcFrontendFilter     pc_filter;
    dsp::VirtualGridResampler resampler;
    dsp::SoftCorrelator       correlator;
    dsp::FrameDecoder         decoder;
    dsp::SpAccumulator        sp_accum;
    dsp::AzimuthCorrector     azimuth_corrector;
    DspAzimuthConfig          azimuth_cfg{};
    DspAzimuthResult          last_azimuth_result{};
    bool                      custom_azimuth_cfg_set{false};
    bool                      frame_had_discontinuity{false};
    double                    current_md_m{std::numeric_limits<double>::quiet_NaN()};
    int64_t                   current_time_us{0};

    /* Context-aware RM(1,4) MONITOR analyzer (strictly isolated from standard path, §6) */
    dsp::RmContextDecoder     rm_context_decoder;
    DspRmContextConfig        rm_context_cfg{};
    DspRmContextObservation   rm_cur_obs{};
    DspRmContextResult        last_rm_context_result{};
    bool                      has_rm_context_result{false};
    std::deque<DspRmContextResult> rm_context_queue;
    static constexpr size_t   kRmContextQueueMax = 64;
    bool                      rm_md_valid{false};
    double                    rm_md_m{std::numeric_limits<double>::quiet_NaN()};
    int64_t                   rm_time_us{0};

    bool    custom_fir_loaded{false};
    bool    mcu_lpf_active{true};
    bool    mcu_hpf_active{true};
    int32_t pc_filter_mode{0}; /* 0=Auto (V2 MCU bypass), 1=Force ON, -1=Force OFF */
    int64_t gain_settling_samples{0};
    int64_t total_input_samples{0};
    int64_t segment{0};
    DspHistoryGrid frame_grid{};
    // Keep actual H transitions in the same coordinate system as trace_input.
    struct GridSpan { int64_t pos; double sample, h; };
    std::deque<GridSpan> spans;
    double input_at(int64_t pos) const {
        for (auto it = spans.rbegin(); it != spans.rend(); ++it)
            if (it->pos <= pos) return it->sample + (pos - it->pos) * it->h;
        return -1;
    }

    std::unique_ptr<dsp::IUsoSource> source;
    std::thread       worker;
    std::atomic<bool> running{false};
    std::atomic<bool> stop_requested{false};
    bool              worker_active{false}; /* Protected by mutex: true while worker owns source I/O */
    bool              opening_source{false}; /* Protected by mutex: true while dsp_start() is opening source */
    std::mutex        lifecycle_mutex; /* Serializes dsp_start / dsp_stop / worker join (NEVER held with mutex during I/O) */
    mutable std::mutex mutex;          /* Protects DSP state & pending flags ONLY — NEVER held during I/O or callbacks */
    std::mutex        sync_op_mutex;   /* Serializes blocking recalibrate / reset_adc callers */
    std::condition_variable sync_op_cv;

    /* Pending hardware operations executed exclusively by worker thread (zero UI blocking) */
    bool     pending_gain{false};
    int32_t  pending_gain_val{0};
    bool     pending_corr{false};
    bool     pending_corr_val{true};
    bool     pending_v2_opts{false};
    bool     pending_reconfig{false};
    uint64_t config_generation{0};
    bool     pending_diag{false};
    bool     pending_recal{false};
    uint64_t pending_recal_seq{0};
    bool     pending_reset_adc{false};
    uint64_t pending_reset_adc_seq{0};
    uint64_t sync_op_req_seq{0};
    uint64_t sync_op_done_seq{0};
    int32_t  sync_op_result{DSP_OK};

    /* Streaming DSP buffers */
    std::vector<double> filtered_scratch;
    std::vector<double> virtual_buf;
    State    state{State::SearchingSync};
    bool frame_max_mode{false};
    bool frame_max_tracking{false};
    int32_t frame_max_quality{50};
    int32_t frame_max_limit{-1};
    int32_t logical_count{0};
    int32_t bad_codes{0};
    int64_t expected_sp{0};
    int32_t  frame_number{0};
    int32_t  frame_phase{1};
    double   frame_phase_rad{0.0};
    double   frame_phase_cos{1.0};
    double   frame_phase_sin{0.0};
    bool     frame_allow_sdvig{true};
    int32_t  frame_lock_rel_pct{0};
    bool     frame_lock_was_fast{false};
    int32_t  frame_rm_count{0};
    double   frame_rm_best_sum{0.0};
    double   frame_rm_second_sum{0.0};
    double   frame_rm_margin_sum{0.0};
    double   frame_rm_ratio_sum{0.0};
    int32_t  phys_vec_cursor{0};
    int32_t  total_phys_vecs{39};
    size_t   next_vec_pos{0};
    int64_t  total_virtual_consumed{0};
    int64_t  last_sync_abs_pos{-1};

    void reset_frame_rm_stats_locked(int32_t lock_rel_pct = 0, bool was_fast = false) {
        frame_lock_rel_pct  = lock_rel_pct;
        frame_lock_was_fast = was_fast;
        frame_rm_count      = 0;
        frame_rm_best_sum   = 0.0;
        frame_rm_second_sum = 0.0;
        frame_rm_margin_sum = 0.0;
        frame_rm_ratio_sum  = 0.0;
    }

    /* Continuous live Sync Preamble (СП) correlation trace (-100..+100%):
     * 1024 buckets x 32 virtual samples = 32,768 virtual samples (~1.83 full frames visible on screen).
     * Within each 32-sample bucket we evaluate every 4 samples and keep the signed max-abs peak so
     * narrow 13-sample SP crests are NEVER attenuated or missed. */
    static constexpr size_t  kSyncTraceCapacity   = 4096;
    static constexpr int64_t kSyncTraceEvalStep   = 4;
    static constexpr int32_t kSyncTraceEvalsPerPt = 8; /* 8 * 4 = 32 virtual samples per trace point */
    int32_t  sync_trace_ring[kSyncTraceCapacity]{};
    size_t   sync_trace_head{0};
    size_t   sync_trace_count{0};
    int64_t  sync_trace_next_abs{0};
    int32_t  sync_bucket_evals{0};
    int32_t  sync_bucket_peak{0};
    int32_t  live_sync_corr_pct{0};
    int32_t  last_locked_sync_corr_pct{0};
    int32_t  sync_lock_count{0};

    int32_t sync_window_points() const {
        constexpr int32_t bin_width = kSyncTraceEvalStep * kSyncTraceEvalsPerPt;
        const int32_t frame_samples = DSP_SYNC_SAMPLES + total_phys_vecs * DSP_VEC_SAMPLES;
        return (2 * frame_samples + bin_width - 1) / bin_width;
    }

    void push_sync_trace_point_locked(int32_t signed_pct) {
        if (signed_pct > 100) signed_pct = 100;
        if (signed_pct < -100) signed_pct = -100;
        sync_trace_ring[sync_trace_head] = signed_pct;
        sync_trace_head = (sync_trace_head + 1) % kSyncTraceCapacity;
        if (sync_trace_count < kSyncTraceCapacity) {
            sync_trace_count++;
        }
    }

    std::vector<double> trace_input;
    int64_t trace_base{0}, pending_peak{-1};
    double  pending_peak_cos{1.0};
    double  pending_peak_sin{0.0};
    int32_t pending_peak_pol{1};
    std::vector<int32_t> locked_profile;

    struct PairPeak {
        int64_t pos;
        dsp::SyncSearchResult sync;
        std::array<double, 9> shape;
    };
    std::deque<PairPeak> pair_candidates;
    std::optional<PairPeak> pair_second;
    int64_t pair_cursor{0};
    double pair_period{0.0}, pair_tolerance{0.0};

    void reset_pair_search() {
        pair_candidates.clear();
        pair_second.reset();
        pair_cursor = total_virtual_consumed;
    }

    // Scan once per lag, with both flanks present. Refine the coarse crest
    // before comparing intervals: a sidelobe one chip away must never stand
    // in for the main crest just because it satisfies the timing constraint.
    std::optional<PairPeak> find_pair(int64_t through) {
        constexpr int flank = 52;
        constexpr int stride = 4;
        pair_cursor = std::max(pair_cursor, trace_base);
        const auto iq_at = [&](int64_t pos) {
            return correlator.correlate_sync_iq_at(trace_input.data() + (pos - trace_base));
        };
        for (; pair_cursor + flank + stride <= through; pair_cursor += stride) {
            while (!pair_candidates.empty() &&
                   pair_cursor - pair_candidates.front().pos > pair_period + pair_tolerance + stride)
                pair_candidates.pop_front();
            const auto coarse = iq_at(pair_cursor);
            if (std::hypot(coarse.i, coarse.q) < 0.43) continue;
            const int64_t left = std::max(trace_base, pair_cursor - stride);
            const auto peak = correlator.search_sync_preamble(
                trace_input.data() + (left - trace_base),
                DSP_SYNC_SAMPLES + static_cast<size_t>(pair_cursor + stride - left), 45);
            if (!peak.found || (peak.peak_index == 0 && left > trace_base) || left + peak.peak_index == pair_cursor + stride ||
                peak.reliability_pct >= cfg.dcp_threshold) continue;
            const int64_t pos = left + peak.peak_index;
            if (!pair_candidates.empty() && pos <= pair_candidates.back().pos + stride) continue;
            const double amplitude = std::abs(peak.peak_corr);
            const double c = std::cos(peak.phase_rad), q = std::sin(peak.phase_rad);
            PairPeak current{pos, peak, {}};
            bool dominant = true;
            double background_power = 0.0;
            int background_count = 0;
            for (int d = -flank; d <= flank; d += 2) {
                if (pos + d < trace_base) continue;
                const auto iq = iq_at(pos + d);
                const double mag = std::hypot(iq.i, iq.q);
                if (std::abs(d) >= 6 && mag > amplitude) dominant = false;
                if (std::abs(d) >= 32) {
                    background_power += mag * mag;
                    ++background_count;
                }
                if (d >= -24 && d <= 24 && d % 6 == 0)
                    current.shape[(d + 24) / 6] = c * iq.i + q * iq.q;
            }
            if (!dominant || amplitude * amplitude < 4.0 * background_power / background_count) continue;
            for (const auto& first : pair_candidates) {
                if (std::abs(static_cast<double>(pos - first.pos) - pair_period) >= pair_tolerance) continue;
                if (std::cos(first.sync.phase_rad - peak.phase_rad) < 0.75) continue;
                double dot = 0, aa = 0, bb = 0;
                for (size_t k = 0; k < current.shape.size(); ++k) {
                    dot += first.shape[k] * current.shape[k];
                    aa += first.shape[k] * first.shape[k];
                    bb += current.shape[k] * current.shape[k];
                }
                if (dot < 0.90 * std::sqrt(aa * bb)) continue;
                PairPeak result = first;
                pair_second = current;
                pair_candidates.clear();
                return result;
            }
            pair_candidates.push_back(current);
        }
        return {};
    }

    void update_sync_trace_locked() {
        const auto max_valid_abs = trace_base + static_cast<int64_t>(trace_input.size()) - DSP_SYNC_SAMPLES;
        /* Use unified virtual-sample axis [-26..+26] (±2 chips) matching SpAccumulator::accum_profile_53_. */
        if (pending_peak >= 0 && pending_peak + 26 <= max_valid_abs) {
            locked_profile.resize(53);
            for (int i = -26; i <= 26; ++i) {
                auto offset = pending_peak + i - trace_base;
                if (offset < 0) {
                    locked_profile[i + 26] = 0;
                } else {
                    const double proj = correlator.correlate_sync_phase_at(
                        trace_input.data() + offset,
                        pending_peak_cos,
                        pending_peak_sin
                    );
                    locked_profile[i + 26] = std::clamp<int32_t>(
                        static_cast<int32_t>(std::lround(static_cast<double>(pending_peak_pol) * proj * 100.0)),
                        -100,
                        100
                    );
                }
            }
            pending_peak = -1;
        }
        while (sync_trace_next_abs <= max_valid_abs) {
            const size_t offset = static_cast<size_t>(sync_trace_next_abs - trace_base);
            const int32_t pct = correlator.correlate_sync_iq_signed_pct_at(trace_input.data() + offset);
            live_sync_corr_pct = pct;
            if (std::abs(pct) >= std::abs(sync_bucket_peak)) {
                sync_bucket_peak = pct;
            }
            if (++sync_bucket_evals >= kSyncTraceEvalsPerPt) {
                push_sync_trace_point_locked(sync_bucket_peak);
                sync_bucket_evals = 0;
                sync_bucket_peak  = 0;
            }
            sync_trace_next_abs += kSyncTraceEvalStep;
        }
    }

    void sync_default_azimuth_cfg_locked() {
        if (custom_azimuth_cfg_set) return;
        dsp::azimuth_config_default(&azimuth_cfg);
        azimuth_cfg.ref_hop_nt            = cfg.ref_hop_nt;
        azimuth_cfg.ref_dip_deg           = cfg.ref_dip_deg;
        azimuth_cfg.ref_dec_deg           = cfg.ref_dec_deg;
        azimuth_cfg.min_rel_pct           = cfg.dcp_threshold;
        azimuth_cfg.well_params_confirmed = 0; /* Defaults are never confirmed wellbore params (§1) */
        azimuth_cfg.method_mode           = (cfg.use_nubt != 0) ? DSP_AZ_MODE_MANUAL_NUBT : DSP_AZ_MODE_AUTO;
        if (std::isfinite(cfg.ref_az_op_deg)) {
            azimuth_cfg.operator_ref_valid  = 1;
            azimuth_cfg.operator_ref_frame  = DSP_AZ_FRAME_MAGNETIC;
            azimuth_cfg.operator_ref_az_deg = cfg.ref_az_op_deg;
        }
        azimuth_corrector.configure(azimuth_cfg);
    }

    void sync_pc_filter_locked() {
        bool want_lpf = false;
        bool want_hpf = false;
        if (pc_filter_mode > 0) {
            want_lpf = !custom_fir_loaded;
            want_hpf = (cfg.corrector_enabled != 0);
        } else if (pc_filter_mode == 0) {
            const bool is_v2 = (cached_uso_info.protocol_version == 2);
            want_lpf = is_v2 && !mcu_lpf_active && !custom_fir_loaded;
            want_hpf = is_v2 && !mcu_hpf_active && (cfg.corrector_enabled != 0);
        }
        pc_filter.configure(cfg.sample_rate_hz, cfg.carrier_freq_hz, want_lpf, want_hpf);
    }

    void configure_sp_accum_locked(DspSpRejectReason reason = DSP_SP_REJECT_NONE) {
        sp_accum.configure(
            cfg.sample_rate_hz,
            cfg.carrier_freq_hz,
            cfg.format_id,
            cfg.ncod,
            cfg.source_type,
            pc_filter.lpf_enabled(),
            pc_filter.hpf_enabled()
        );
        if (reason != DSP_SP_REJECT_NONE) {
            sp_accum.reset_history(reason);
        }
    }

    double virtual_buf_end_input_pos_locked() const {
        return static_cast<double>(total_input_samples) + resampler.frac_pos() - resampler.step_h();
    }

    void rebuild_pipeline_locked(DspSpRejectReason reset_reason = DSP_SP_REJECT_NONE) {
        correlator.set_codebook(cfg.ncod);
        decoder.configure(cfg);
        total_phys_vecs = decoder.total_physical_vectors();
        logical_count = 0;
        for (int slot = 0; slot < total_phys_vecs; ++slot)
            if (decoder.physical_to_logical_kod(slot) >= 0) ++logical_count;
        frame_max_tracking = false;
        bad_codes = 0;
        const int32_t frame_virt = DSP_SYNC_SAMPLES + total_phys_vecs * DSP_VEC_SAMPLES;
        const double nom_h = dsp::compute_nominal_step_h(
            cfg.sample_rate_hz,
            cfg.carrier_freq_hz,
            cfg.source_type
        );
        const auto timing = dsp::compute_sp_timing_spec(cfg.format_id, cfg.carrier_freq_hz);
        pair_period = frame_virt;
        pair_tolerance = timing.delta_t_max_virt;
        resampler.reset(nom_h, frame_virt);
        fir.reset();
        sync_pc_filter_locked();
        pc_filter.reset();
        configure_sp_accum_locked(reset_reason);
        virtual_buf.clear();
        state                  = State::SearchingSync;
        frame_phase            = 1;
        frame_phase_rad        = 0.0;
        frame_phase_cos        = 1.0;
        frame_phase_sin        = 0.0;
        frame_allow_sdvig      = true;
        reset_frame_rm_stats_locked();
        phys_vec_cursor        = 0;
        next_vec_pos           = 0;
        total_virtual_consumed = 0;
        total_input_samples    = 0;
        ++segment;
        spans.clear();
        frame_grid = {};
        reset_pair_search();
        rm_context_decoder.on_discontinuity();
        std::memset(&rm_cur_obs, 0, sizeof(rm_cur_obs));
        last_sync_abs_pos      = -1;
        trace_input.clear(); locked_profile.clear(); trace_base = 0; pending_peak = -1;
        pending_peak_cos       = 1.0;
        pending_peak_sin       = 0.0;
        pending_peak_pol       = 1;
        sync_trace_head = sync_trace_count = 0;
        sync_trace_next_abs    = 0;
        sync_bucket_evals      = 0;
        sync_bucket_peak       = 0;
        live_sync_corr_pct     = 0;
    }

    void discard_prefix(size_t n) {
        if (n == 0) return;
        if (n >= virtual_buf.size()) {
            total_virtual_consumed += static_cast<int64_t>(virtual_buf.size());
            virtual_buf.clear();
        } else {
            virtual_buf.erase(virtual_buf.begin(), virtual_buf.begin() + static_cast<std::ptrdiff_t>(n));
            total_virtual_consumed += static_cast<int64_t>(n);
        }
    }

    void release_frame_max(size_t consumed, DspSpRejectReason reason) {
        discard_prefix(consumed);
        frame_max_tracking = false;
        bad_codes = 0;
        next_vec_pos = 0;
        phys_vec_cursor = 0;
        state = State::SearchingSync;
        reset_frame_rm_stats_locked();
        reset_pair_search();
        pending_peak = -1;
        locked_profile.clear();
        sp_accum.reset_history(reason);
    }

    void process_virtual_buffer_locked(PendingCallbacks& out_cb) {
        const int32_t ig = std::max<int32_t>(0, cfg.search_window_ig);
        const int32_t edge_margin = std::max<int32_t>(ig, 20);

        bool progress = true;
        while (progress) {
            progress = false;

            if (state == State::SearchingSync) {
                /* 1. Check if Accumulative Signed-Profile branch confirmed a weak SP ready inside virtual_buf */
                dsp::SpAccumulator::AssistedLockEvent assisted{};
                if (!frame_max_mode && !pair_second && sp_accum.take_assisted_lock(assisted) && virtual_buf.size() >= static_cast<size_t>(DSP_SYNC_SAMPLES)) {
                    const double last_in = virtual_buf_end_input_pos_locked();
                    const int64_t approx_idx =
                        static_cast<int64_t>(virtual_buf.size() - 1) -
                        static_cast<int64_t>(std::llround((last_in - assisted.sp_input_sample) / resampler.step_h()));
                    const int64_t max_idx = static_cast<int64_t>(virtual_buf.size()) - DSP_SYNC_SAMPLES;
                    if (approx_idx >= -16 && approx_idx <= max_idx + 16) {
                        const int64_t r_lo = std::max<int64_t>(0, approx_idx - 10);
                        const int64_t r_hi = std::min<int64_t>(max_idx, approx_idx + 10);
                        const double c_phi = std::cos(assisted.phase_rad);
                        const double s_phi = std::sin(assisted.phase_rad);
                        int64_t best_idx = std::clamp<int64_t>(approx_idx, 0, max_idx);
                        double  best_signed_c = -1e9;
                        for (int64_t idx = r_lo; idx <= r_hi; ++idx) {
                            const double c = correlator.correlate_sync_phase_at(
                                virtual_buf.data() + idx,
                                c_phi,
                                s_phi
                            );
                            if (c > best_signed_c) {
                                best_signed_c = c;
                                best_idx = idx;
                            }
                        }

                        /* Also inspect raw phase-invariant |IQ| crest in +/- 18 virtual samples
                         * (> +/- 1 chip = 13): if a strong direct signal arrived with a jumped
                         * phase or on a neighboring main lobe, snap immediately to argmax |IQ|
                         * so we NEVER decode a strong signal on a stale-phase flank or sidelobe. */
                        const int64_t iq_lo = std::max<int64_t>(0, approx_idx - 18);
                        const int64_t iq_hi = std::min<int64_t>(max_idx, approx_idx + 18);
                        int64_t best_iq_idx = best_idx;
                        double  best_iq_mag = -1.0;
                        double  best_iq_i   = 0.0;
                        double  best_iq_q   = 0.0;
                        for (int64_t idx = iq_lo; idx <= iq_hi; ++idx) {
                            const dsp::SyncIqResult iq = correlator.correlate_sync_iq_at(
                                virtual_buf.data() + idx
                            );
                            const double mag = std::hypot(iq.i, iq.q);
                            if (mag > best_iq_mag) {
                                best_iq_mag = mag;
                                best_iq_i   = iq.i;
                                best_iq_q   = iq.q;
                                best_iq_idx = idx;
                            }
                        }

                        int32_t lock_pol     = assisted.polarity;
                        double  lock_phi     = assisted.phase_rad;
                        double  lock_cos     = c_phi;
                        double  lock_sin     = s_phi;
                        int32_t lock_rel_pct = assisted.reliability_pct;
                        bool    upgraded_to_iq_crest = false;

                        const int32_t best_iq_pct = std::clamp<int32_t>(
                            static_cast<int32_t>(std::lround(std::min(1.0, best_iq_mag) * 100.0)),
                            0,
                            100
                        );
                        if (best_iq_pct >= cfg.dcp_threshold && best_iq_mag > 1e-9) {
                            constexpr double kPiLocal = 3.14159265358979323846;
                            const double iq_phi = std::atan2(best_iq_q, best_iq_i);
                            double dphi = iq_phi - assisted.phase_rad;
                            while (dphi <= -kPiLocal) dphi += 2.0 * kPiLocal;
                            while (dphi >   kPiLocal) dphi -= 2.0 * kPiLocal;
                            const bool stronger_or_shifted =
                                (best_iq_mag > best_signed_c * 1.04) ||
                                (std::llabs(best_iq_idx - best_idx) >= 2) ||
                                (std::fabs(dphi) > 15.0 * (kPiLocal / 180.0));
                            if (stronger_or_shifted) {
                                upgraded_to_iq_crest = true;
                                best_idx     = best_iq_idx;
                                lock_phi     = iq_phi;
                                lock_cos     = std::cos(iq_phi);
                                lock_sin     = std::sin(iq_phi);
                                lock_pol     = (best_iq_i >= -1e-9) ? 1 : -1;
                                lock_rel_pct = best_iq_pct;

                                const double sp_in_sample =
                                    last_in -
                                    static_cast<double>(static_cast<int64_t>(virtual_buf.size() - 1) - best_idx) *
                                    resampler.step_h();
                                dsp::SpAccumulator::PeriodAdjustment fast_adj{};
                                sp_accum.report_fast_lock(
                                    sp_in_sample,
                                    lock_pol,
                                    lock_phi,
                                    lock_rel_pct,
                                    cfg.enable_step_track != 0,
                                    fast_adj
                                );
                                if (fast_adj.should_apply && cfg.enable_step_track != 0) {
                                    resampler.apply_cautious_step_h(
                                        fast_adj.new_step_h,
                                        fast_adj.max_rel_delta,
                                        fast_adj.drift_virt_id
                                    );
                                }
                            }
                        }

                        reset_pair_search();
                        const int64_t abs_sync = total_virtual_consumed + best_idx;
                        frame_grid = {};
                        frame_grid.sp = input_at(abs_sync);
                        frame_grid.step = resampler.step_h();
                        frame_grid.phase = lock_phi;
                        if (assisted.prior_count > 0) {
                            DspHistoryGrid request{};
                            // Preserve the measured confirmation as the endpoint, even after period updates.
                            request.sp = frame_grid.sp - assisted.prior_count * assisted.period_samples;
                            request.phase = assisted.phase_rad;
                            request.period = assisted.period_samples;
                            request.step = assisted.period_samples / pair_period;
                            request.prior_count = assisted.prior_count;
                            out_cb.grids.push_back(request);
                        }
                        last_sync_abs_pos = abs_sync;
                        frame_number++;
                        frame_phase               = lock_pol;
                        frame_phase_rad           = lock_phi;
                        frame_phase_cos           = lock_cos;
                        frame_phase_sin           = lock_sin;
                        /* Assisted/accumulated SP lock already tracks period T & step_h;
                         * if upgraded to a strong |IQ| crest before period convergence,
                         * behave identically to Fast SP so large clock drift stays tracked. */
                        frame_allow_sdvig         = upgraded_to_iq_crest
                            ? !(cfg.enable_step_track != 0 && sp_accum.is_period_converged())
                            : false;
                        reset_frame_rm_stats_locked(lock_rel_pct, upgraded_to_iq_crest);
                        phys_vec_cursor           = 0;
                        last_locked_sync_corr_pct = lock_rel_pct;
                        sync_lock_count++;

                        if (assisted.has_profile && !upgraded_to_iq_crest) {
                            locked_profile.assign(assisted.profile_pct.begin(), assisted.profile_pct.end());
                            pending_peak = -1;
                        } else {
                            pending_peak     = abs_sync;
                            pending_peak_cos = lock_cos;
                            pending_peak_sin = lock_sin;
                            pending_peak_pol = lock_pol;
                        }

                        {
                            const int32_t signed_lock = (frame_phase >= 0)
                                ? lock_rel_pct
                                : -lock_rel_pct;
                            if (std::abs(signed_lock) > std::abs(sync_bucket_peak)) {
                                sync_bucket_peak = signed_lock;
                            }
                        }

                        decoder.begin_frame(
                            frame_number,
                            frame_phase,
                            lock_rel_pct,
                            resampler.step_h(),
                            resampler.last_drift_id()
                        );
                        frame_had_discontinuity = false;
                        std::memset(&rm_cur_obs, 0, sizeof(rm_cur_obs));

                        const size_t vec0_start = static_cast<size_t>(best_idx + DSP_SYNC_SAMPLES);
                        if (vec0_start > static_cast<size_t>(ig)) {
                            discard_prefix(vec0_start - static_cast<size_t>(ig));
                            next_vec_pos = static_cast<size_t>(ig);
                        } else {
                            next_vec_pos = vec0_start;
                        }

                        state    = State::DecodingVectors;
                        progress = true;
                        continue;
                    }
                }

                /* 2. Fast SP branch: zero-latency lock for strong signals (>= dcp_threshold) */
                const double last_in = virtual_buf_end_input_pos_locked();
                const int32_t frame_span = DSP_SYNC_SAMPLES + total_phys_vecs * DSP_VEC_SAMPLES;
                const int32_t drift_guard = static_cast<int32_t>(std::ceil(pair_tolerance)) + 1;
                // Initial acquisition compares every possible start in one frame.
                // Once locked, only refine the predicted next SP inside its timing gate.
                if (frame_max_mode && frame_max_tracking) {
                    const auto before = expected_sp - drift_guard - total_virtual_consumed;
                    if (before > 0) discard_prefix(std::min<size_t>(virtual_buf.size(), static_cast<size_t>(before)));
                }
                const bool hold_forecast_guard = !frame_max_mode && sp_accum.is_forecast_imminent(last_in);
                const size_t forecast_extra = hold_forecast_guard ? 80u : 0u;
                const size_t max_lags = frame_max_tracking
                    ? static_cast<size_t>(std::max<int64_t>(1, expected_sp + drift_guard - total_virtual_consumed + 1))
                    : static_cast<size_t>(frame_span);
                const size_t min_search = frame_max_mode ? DSP_SYNC_SAMPLES + max_lags - 1 : static_cast<size_t>(DSP_SYNC_SAMPLES + 2 * edge_margin) + forecast_extra;
                if (virtual_buf.size() < min_search) break;

                /* Search within first chunk (bounded to keep latency low) */
                const size_t search_cap = frame_max_mode ? min_search : static_cast<size_t>(DSP_SYNC_SAMPLES + DSP_VEC_SAMPLES);
                const size_t avail_for_search = (virtual_buf.size() > forecast_extra)
                                                    ? (virtual_buf.size() - forecast_extra)
                                                    : virtual_buf.size();
                const size_t search_len = std::min<size_t>(avail_for_search, search_cap);
                if (search_len < static_cast<size_t>(DSP_SYNC_SAMPLES)) break;
                const size_t num_lags = search_len - static_cast<size_t>(DSP_SYNC_SAMPLES) + 1;

                auto sync_res = correlator.search_sync_preamble(
                    virtual_buf.data(),
                    search_len,
                    frame_max_mode ? 1 : cfg.dcp_threshold
                );

                std::optional<PairPeak> historical;
                if (pair_second) {
                    historical = pair_second;
                    pair_second.reset();
                } else if (!frame_max_mode && !sync_res.found) {
                    historical = find_pair(total_virtual_consumed + static_cast<int64_t>(num_lags) - 1);
                }
                if (historical) {
                    // Both anchors use the original virtual samples and their own I/Q phases.
                    virtual_buf.assign(trace_input.begin() + (historical->pos - trace_base), trace_input.end());
                    total_virtual_consumed = historical->pos;
                    sync_res = historical->sync;
                    sync_res.peak_index = 0;
                }

                if (sync_res.found) {
                    /* If peak sits right on the trailing edge of search_len, slide past the stale
                     * prefix so we always inspect at least `edge_margin` samples beyond the crest
                     * instead of locking onto the rising shoulder (even when forecast_extra > 0
                     * or search_len is capped at search_cap). */
                    if (!frame_max_mode && !historical && num_lags > static_cast<size_t>(edge_margin) &&
                        sync_res.peak_index >= static_cast<int32_t>(num_lags) - edge_margin) {
                        const size_t safe_drop = (sync_res.peak_index > edge_margin)
                                                     ? static_cast<size_t>(sync_res.peak_index - edge_margin)
                                                     : 0;
                        if (safe_drop > 0) {
                            discard_prefix(safe_drop);
                            if (virtual_buf.size() >= min_search &&
                                avail_for_search >= search_cap + static_cast<size_t>(edge_margin)) {
                                progress = true;
                                continue;
                            }
                        }
                        break;
                    }

                    const int64_t abs_sync = total_virtual_consumed + sync_res.peak_index;
                    const double sp_in_sample =
                        last_in -
                        static_cast<double>(static_cast<int64_t>(virtual_buf.size() - 1) - sync_res.peak_index) *
                        resampler.step_h();

                    pair_candidates.clear();
                    pair_cursor = abs_sync + DSP_SYNC_SAMPLES + total_phys_vecs * DSP_VEC_SAMPLES - static_cast<int64_t>(std::ceil(pair_tolerance));
                    dsp::SpAccumulator::PeriodAdjustment fast_adj{};
                    sp_accum.report_fast_lock(
                        sp_in_sample,
                        sync_res.phase_polarity,
                        sync_res.phase_rad,
                        sync_res.reliability_pct,
                        cfg.enable_step_track != 0,
                        fast_adj, frame_max_mode ? DSP_SP_BRANCH_FRAME_MAX : historical ? DSP_SP_BRANCH_PAIR : DSP_SP_BRANCH_FAST
                    );
                    if (fast_adj.should_apply && cfg.enable_step_track != 0) {
                        resampler.apply_cautious_step_h(
                            fast_adj.new_step_h,
                            fast_adj.max_rel_delta,
                            fast_adj.drift_virt_id
                        );
                    }

                    frame_phase      = sync_res.phase_polarity;
                    frame_phase_rad  = sync_res.phase_rad;
                    frame_phase_cos  = std::cos(sync_res.phase_rad);
                    frame_phase_sin  = std::sin(sync_res.phase_rad);
                    /* Use per-vector peak_offset_ig tracking ONLY on Fast SP before step_h has
                     * converged to the tracked SP period (fast initial toolface delivery); once
                     * step_h is converged, anchor RM(1,4) vectors directly to the SP grid. */
                    frame_allow_sdvig = !frame_max_mode && !historical && !(cfg.enable_step_track != 0 && sp_accum.is_period_converged());
                    reset_frame_rm_stats_locked(sync_res.reliability_pct, !historical);

                    pending_peak     = abs_sync;
                    pending_peak_cos = frame_phase_cos;
                    pending_peak_sin = frame_phase_sin;
                    pending_peak_pol = frame_phase;
                    frame_grid = {};
                    frame_grid.sp = input_at(abs_sync);
                    frame_grid.step = resampler.step_h();
                    frame_grid.phase = frame_phase_rad;
                    last_sync_abs_pos = abs_sync;

                    if (frame_max_mode) {
                        frame_max_tracking = true;
                        expected_sp = abs_sync + frame_span;
                        bad_codes = 0;
                    }
                    frame_number++;
                    phys_vec_cursor = 0;
                    last_locked_sync_corr_pct = sync_res.reliability_pct;
                    sync_lock_count++;
                    {
                        const int32_t signed_lock = (sync_res.phase_polarity >= 0)
                            ? sync_res.reliability_pct
                            : -sync_res.reliability_pct;
                        if (std::abs(signed_lock) > std::abs(sync_bucket_peak)) {
                            sync_bucket_peak = signed_lock;
                        }
                    }

                    decoder.begin_frame(
                        frame_number,
                        frame_phase,
                        sync_res.reliability_pct,
                        resampler.step_h(),
                        resampler.last_drift_id()
                    );
                    frame_had_discontinuity = false;
                    std::memset(&rm_cur_obs, 0, sizeof(rm_cur_obs));

                    /* Position right after Sync Preamble, leaving `ig` guard samples before nominal vector 0 */
                    const size_t vec0_start = static_cast<size_t>(sync_res.peak_index + DSP_SYNC_SAMPLES);
                    if (vec0_start > static_cast<size_t>(ig)) {
                        discard_prefix(vec0_start - static_cast<size_t>(ig));
                        next_vec_pos = static_cast<size_t>(ig);
                    } else {
                        next_vec_pos = vec0_start;
                    }

                    state    = State::DecodingVectors;
                    progress = true;
                } else {
                    /* Advance buffer past evaluated lags */
                    const size_t step_drop = search_len - static_cast<size_t>(DSP_SYNC_SAMPLES) + 1;
                    if (frame_max_mode && frame_max_tracking)
                        release_frame_max(step_drop, DSP_SP_REJECT_SIGNAL_LOST);
                    else
                        discard_prefix(step_drop);
                    progress = (virtual_buf.size() >= min_search);
                }
            }

            if (state == State::DecodingVectors) {
                const int32_t vec_ig = frame_allow_sdvig ? ig : 0;
                while (phys_vec_cursor < total_phys_vecs) {
                    const size_t required_end = next_vec_pos + static_cast<size_t>(DSP_VEC_SAMPLES + vec_ig);
                    if (virtual_buf.size() < required_end) {
                        break;
                    }

                    const int32_t logical_kod = decoder.physical_to_logical_kod(phys_vec_cursor);
                    if (logical_kod >= 0) {
                        if (logical_kod < DSP_MAX_VECTORS)
                            frame_grid.vector_start[logical_kod] = input_at(total_virtual_consumed + next_vec_pos);
                        const auto t0 = std::chrono::steady_clock::now();
                        const size_t win_start = (next_vec_pos >= static_cast<size_t>(vec_ig))
                                                     ? (next_vec_pos - static_cast<size_t>(vec_ig))
                                                     : 0;
                        const int32_t eff_ig = static_cast<int32_t>(next_vec_pos - win_start);

                        const auto vres = correlator.decode_vector_iq(
                            virtual_buf.data() + win_start,
                            eff_ig,
                            frame_phase_cos,
                            frame_phase_sin
                        );
                        const double lat_ms = std::chrono::duration<double, std::milli>(
                            std::chrono::steady_clock::now() - t0
                        ).count();

                        /* Branch off exact RM candidate collection in MONITOR mode without
                         * touching vres, bad_codes, sdvig, or FrameDecoder (§2, §3.2). */
                        if (rm_context_cfg.mode != DSP_RM_CTX_MODE_OFF) {
                            const int32_t rm_slot = dsp::RmContextDecoder::word_slot_index(cfg.format_id, logical_kod);
                            if (rm_slot >= 0 && rm_slot < DSP_RM_CTX_ZU_WORDS) {
                                correlator.collect_vector_candidates_iq(
                                    virtual_buf.data() + win_start,
                                    eff_ig,
                                    frame_phase_cos,
                                    frame_phase_sin,
                                    logical_kod,
                                    rm_context_cfg.top_k,
                                    vres.code_5bit,
                                    vres.peak_corr,
                                    rm_cur_obs.words[rm_slot]
                                );
                            }
                        }

                        /* Accumulate per-frame RM(1,4) code quality (best vs 2nd-best separation)
                         * to verify the active SP hypothesis against sidelobes / wrong phase. */
                        {
                            int32_t b1 = 0;
                            int32_t b2 = 0;
                            for (int32_t m = 0; m < DSP_RM14_CODES; ++m) {
                                const int32_t sc = std::abs(vres.code_scores_pct[m]);
                                if (sc > b1) {
                                    b2 = b1;
                                    b1 = sc;
                                } else if (sc > b2) {
                                    b2 = sc;
                                }
                            }
                            if (frame_max_mode && (b1 == 0 || 100 * (b1 - b2) < frame_max_quality * b1))
                                ++bad_codes;
                            frame_rm_count++;
                            frame_rm_best_sum   += static_cast<double>(b1);
                            frame_rm_second_sum += static_cast<double>(b2);
                            frame_rm_margin_sum += static_cast<double>(b1 - b2);
                            frame_rm_ratio_sum  += (b2 > 0)
                                ? (static_cast<double>(b1) / static_cast<double>(b2))
                                : 10.0;
                        }

                        if (callbacks.on_vector) {
                            DspVectorEvent vevt{};
                            vevt.frame_number    = frame_number;
                            vevt.vector_index    = logical_kod;
                            vevt.total_vectors   = total_phys_vecs;
                            vevt.code_5bit       = vres.code_5bit;
                            vevt.reliability_pct = vres.reliability_pct;
                            vevt.peak_offset_ig  = vres.peak_offset_ig;
                            vevt.phase_polarity  = frame_phase;
                            std::memcpy(vevt.code_scores_pct, vres.code_scores_pct, sizeof(vevt.code_scores_pct));
                            out_cb.vectors.push_back(vevt);
                        }

                        /* Feed logical vector into FrameDecoder -> ZERO-LATENCY OnToolfaceCallback */
                        decoder.process_logical_vector(
                            logical_kod,
                            vres.code_5bit,
                            vres.reliability_pct,
                            lat_ms,
                            [&](const DspToolfaceEvent& tf_evt) {
                                if (callbacks.on_toolface) {
                                    out_cb.toolfaces.push_back(tf_evt);
                                }
                            }
                        );

                        /* Fine per-vector timing shift (sdvig) is only active on pre-convergence
                         * Fast SP frames and requires high code quality (>= 70%) so noise can
                         * never pull RM(1,4) decoding off the SP-anchored virtual grid. */
                        int32_t applied_sdvig = 0;
                        if (frame_allow_sdvig) {
                            const int32_t sdvig_min_rel = std::max<int32_t>(cfg.dcp_threshold, 70);
                            if (vres.reliability_pct >= sdvig_min_rel) {
                                applied_sdvig = vres.peak_offset_ig;
                            }
                        }
                        const int64_t next_pos_signed =
                            static_cast<int64_t>(next_vec_pos) +
                            static_cast<int64_t>(DSP_VEC_SAMPLES) +
                            static_cast<int64_t>(applied_sdvig);
                        next_vec_pos = (next_pos_signed > 0) ? static_cast<size_t>(next_pos_signed) : 0;
                    } else {
                        /* Repeater pause slot: skip exactly one vector duration */
                        next_vec_pos += static_cast<size_t>(DSP_VEC_SAMPLES);
                    }

                    phys_vec_cursor++;
                    if (frame_max_mode && frame_rm_count < logical_count &&
                        bad_codes > (frame_max_limit < 0 ? logical_count / 2 : frame_max_limit)) {
                        release_frame_max(next_vec_pos, DSP_SP_REJECT_BAD_CODES);
                        progress = true;
                        break;
                    }

                    /* Periodically trim consumed prefix to bound memory */
                    const size_t keep_guard = frame_max_mode ? static_cast<size_t>(std::ceil(pair_tolerance)) + 1 : static_cast<size_t>(ig);
                    if (next_vec_pos > keep_guard + DSP_VEC_SAMPLES * 4) {
                        const size_t drop = next_vec_pos - keep_guard;
                        discard_prefix(drop);
                        next_vec_pos -= drop;
                    }
                }

                if (phys_vec_cursor >= total_phys_vecs) {
                    decoder.finish_frame();
                    {
                        DspAzimuthObservation az_obs{};
                        const int64_t ts_us = (current_time_us > 0)
                            ? current_time_us
                            : std::chrono::duration_cast<std::chrono::microseconds>(
                                  std::chrono::system_clock::now().time_since_epoch()
                              ).count();
                        decoder.build_azimuth_observation(az_obs, frame_had_discontinuity, current_md_m, ts_us);
                        azimuth_corrector.process(az_obs, last_azimuth_result);
                        decoder.apply_azimuth_result(last_azimuth_result);

                        if (rm_context_cfg.mode != DSP_RM_CTX_MODE_OFF) {
                            rm_cur_obs.frame_number      = frame_number;
                            rm_cur_obs.format_id         = cfg.format_id;
                            rm_cur_obs.segment_id        = static_cast<int32_t>(segment & 0x7FFFFFFFLL);
                            rm_cur_obs.is_static_mode    = decoder.current_frame().is_static_mode;
                            rm_cur_obs.sync_corr_pct     = decoder.current_frame().sync_corr_pct;
                            rm_cur_obs.had_discontinuity = frame_had_discontinuity ? 1 : 0;
                            rm_cur_obs.md_valid          = (rm_md_valid && std::isfinite(rm_md_m)) ? 1 : 0;
                            rm_cur_obs.measured_depth_m  = rm_cur_obs.md_valid ? rm_md_m : std::numeric_limits<double>::quiet_NaN();
                            rm_cur_obs.timestamp_us      = (rm_time_us > 0) ? rm_time_us : ts_us;
                            rm_cur_obs.has_override_pred = 0;

                            DspRmContextResult rm_res{};
                            rm_context_decoder.process(rm_cur_obs, rm_res);
                            last_rm_context_result = rm_res;
                            has_rm_context_result  = true;
                            if (rm_context_queue.size() >= kRmContextQueueMax) {
                                rm_context_queue.pop_front();
                            }
                            rm_context_queue.push_back(rm_res);
                        }
                    }
                    frame_grid.frame_number = frame_number;
                    frame_grid.sync_pct = decoder.current_frame().sync_corr_pct;
                    frame_grid.drift = decoder.current_frame().last_pik_drift;
                    frame_grid.period = frame_grid.step * pair_period;
                    std::memcpy(frame_grid.codes, decoder.current_frame().vectors_5bit, DSP_MAX_VECTORS);
                    std::memcpy(frame_grid.quality, decoder.current_frame().reliabilities, DSP_MAX_VECTORS);
                    out_cb.grids.push_back(frame_grid);
                    if (!frame_max_mode && frame_rm_count > 0) {
                        const double inv_n = 1.0 / static_cast<double>(frame_rm_count);
                        dsp::SpAccumulator::FrameRmQuality rm_q{};
                        rm_q.vector_count       = frame_rm_count;
                        rm_q.sp_reliability_pct = frame_lock_rel_pct;
                        rm_q.mean_best_pct      = frame_rm_best_sum * inv_n;
                        rm_q.mean_second_pct    = frame_rm_second_sum * inv_n;
                        rm_q.mean_margin_pct    = frame_rm_margin_sum * inv_n;
                        rm_q.mean_ratio         = frame_rm_ratio_sum * inv_n;
                        rm_q.was_fast_branch    = frame_lock_was_fast;
                        sp_accum.report_frame_rm_quality(rm_q);
                    }
                    reset_frame_rm_stats_locked();
                    if (callbacks.on_frame) {
                        out_cb.frames.push_back(decoder.current_frame());
                    }
                    /* Leave a small guard before searching for next Sync Preamble */
                    const size_t keep_guard = frame_max_mode ? static_cast<size_t>(std::ceil(pair_tolerance)) + 1 : static_cast<size_t>(ig);
                    if (next_vec_pos > keep_guard) {
                        const size_t drop = next_vec_pos - keep_guard;
                        discard_prefix(drop);
                    }
                    next_vec_pos = 0;
                    pair_cursor = std::max(pair_cursor, total_virtual_consumed);
                    state        = State::SearchingSync;
                    progress     = (virtual_buf.size() >= static_cast<size_t>(DSP_SYNC_SAMPLES));
                }
            }
        }
    }

    void push_samples_locked(const double* samples, int32_t count, int32_t overflow_flag, PendingCallbacks& out_cb) {
        if (!samples || count <= 0) return;
        // Never correlate across a transport gap or an invalid ADC block.
        if (overflow_flag != 0) rebuild_pipeline_locked(DSP_SP_REJECT_GAP_RESET);

        out_cb.block.config = cfg;
        out_cb.block.segment = segment;
        out_cb.block.first_sample = total_input_samples;
        out_cb.block.filter_delay = custom_fir_loaded ? -1.0 : pc_filter.lpf_group_delay_samples();
        filtered_scratch.resize(static_cast<size_t>(count));
        if (custom_fir_loaded) {
            if (pc_filter.hpf_enabled()) {
                pc_filter.process_hpf_only_block(samples, filtered_scratch.data(), static_cast<size_t>(count));
                fir.process_block(filtered_scratch.data(), filtered_scratch.data(), static_cast<size_t>(count));
            } else {
                fir.process_block(samples, filtered_scratch.data(), static_cast<size_t>(count));
            }
        } else if (pc_filter.lpf_enabled() || pc_filter.hpf_enabled()) {
            pc_filter.process_block(samples, filtered_scratch.data(), static_cast<size_t>(count));
        } else {
            std::copy(samples, samples + count, filtered_scratch.data());
        }

        if (callbacks.on_signal) {
            out_cb.raw_copy.assign(samples, samples + count);
            out_cb.filtered_copy = filtered_scratch;
            out_cb.overflow_flag = overflow_flag;
            out_cb.has_signal    = true;
        }

        if (overflow_flag & dsp::usov2::Receiver::Overflow) {
            /* Keep the overflow block isolated in its own segment: pre-overflow data,
             * this overflow block (emitted via on_signal), and post-overflow clean data
             * occupy three distinct segments (relied upon by TelemetryArchive). */
            rebuild_pipeline_locked(DSP_SP_REJECT_GAP_RESET);
            return;
        }
        const auto old_size = virtual_buf.size();
        const int64_t span_start = total_virtual_consumed + static_cast<int64_t>(old_size);
        if (spans.empty() || spans.back().h != resampler.step_h())
            spans.push_back({span_start, total_input_samples + resampler.frac_pos(), resampler.step_h()});
        resampler.push_filtered(filtered_scratch.data(), static_cast<size_t>(count), virtual_buf);
        total_input_samples += static_cast<int64_t>(count);

        /* Advance parallel fixed-nominal-scale accumulative signed-profile SP search */
        dsp::SpAccumulator::PeriodAdjustment accum_adj{};
        if (!frame_max_mode) sp_accum.push_filtered(
            filtered_scratch.data(),
            static_cast<size_t>(count),
            state == State::DecodingVectors,
            cfg.enable_step_track != 0,
            accum_adj
        );
        if (accum_adj.should_apply && cfg.enable_step_track != 0) {
            resampler.apply_cautious_step_h(
                accum_adj.new_step_h,
                accum_adj.max_rel_delta,
                accum_adj.drift_virt_id
            );
        }

        trace_input.insert(trace_input.end(), virtual_buf.begin() + old_size, virtual_buf.end());
        update_sync_trace_locked();
        process_virtual_buffer_locked(out_cb);
        update_sync_trace_locked();
        const int64_t keep = std::max<int64_t>(0, std::min(total_virtual_consumed, sync_trace_next_abs)
            - 26 - DSP_VEC_SAMPLES
            - static_cast<int64_t>(std::ceil(pair_period + pair_tolerance)) - 128);
        if (keep - trace_base >= 1024) {
            trace_input.erase(trace_input.begin(), trace_input.begin() + (keep - trace_base));
            trace_base = keep;
            while (spans.size() > 1 && spans[1].pos <= keep) spans.pop_front();
        }
    }

    void dispatch_callbacks_unlocked(const PendingCallbacks& cb) const {
        if (cb.has_signal && callbacks.on_signal) {
            DspSignalBlock blk{};
            blk.raw_samples      = cb.raw_copy.data();
            blk.filtered_samples = cb.filtered_copy.data();
            blk.sample_count     = static_cast<int32_t>(cb.raw_copy.size());
            blk.overflow_flag    = cb.overflow_flag;
            auto block = cb.block;
            block.count = static_cast<int32_t>(cb.grids.size());
            block.grids = cb.grids.data();
            const auto* previous = dispatched_history;
            dispatched_history = &block;
            callbacks.on_signal(&blk, callbacks.user_data);
            dispatched_history = previous;
        }
        if (callbacks.on_vector) {
            for (const auto& vevt : cb.vectors) {
                callbacks.on_vector(&vevt, callbacks.user_data);
            }
        }
        if (callbacks.on_toolface) {
            for (const auto& tevt : cb.toolfaces) {
                callbacks.on_toolface(&tevt, callbacks.user_data);
            }
        }
        if (callbacks.on_frame) {
            for (const auto& fr : cb.frames) {
                callbacks.on_frame(&fr, callbacks.user_data);
            }
        }
    }
};

/* ============================================================================
 * Public C ABI Functions
 * ============================================================================ */
extern "C" {

DSPCORE_API const DspHistoryBlock* DSPCORE_CALL dsp_history_block_v1(void) {
    return dispatched_history;
}

// profile carries the signed central and side lobes of the nearest observed SP.
// Start with zeros. Failed trials never modify the caller's reference.
DSPCORE_API int32_t DSPCORE_CALL dsp_history_previous_v1(
    const DspConfig* cfg, DspHistoryGrid* next, int32_t intervals, double profile[13],
    int64_t first, const double* samples, int32_t count) {
    if (!cfg || !next || !profile || !samples || count < 2 || intervals < 1 || intervals > 2 ||
        !std::isfinite(next->sp) || !std::isfinite(next->phase)) return DSP_ERR_INVALID_ARG;
    const auto spec = dsp::compute_sp_timing_spec(cfg->format_id, cfg->carrier_freq_hz);
    const double h = dsp::compute_nominal_step_h(cfg->sample_rate_hz, cfg->carrier_freq_hz, cfg->source_type);
    if (!(h > 0) || !std::isfinite(h)) return DSP_ERR_INVALID_ARG;
    const double span = intervals * spec.frame_virtual_samples;
    const double center = next->sp - span * h;
    const double limit = intervals * spec.delta_t_max_virt;
    const double c = std::cos(next->phase), s = std::sin(next->phase);
    thread_local dsp::SoftCorrelator cor;
    cor.set_codebook(cfg->ncod);
    // Inspect both flanks beyond the admissible interval. A stronger main
    // lobe outside the gate must not be replaced by an in-gate side lobe.
    double best = -1, envelope = 0, lag = 0, phase = 0;
    auto probe = [&](double offset, bool search = true, bool anchor = false) -> double {
        const double pos = anchor ? next->sp + offset * next->step : center + h * offset;
        const double step = anchor ? next->step : (next->sp - pos) / span;
        if (!(step > 0)) return 0;
        const double start = pos - first;
        if (!(start >= 0 && start + (DSP_SYNC_SAMPLES - 1) * step < count - 1)) return 0;
        double segment[DSP_SYNC_SAMPLES];
        for (int j = 0; j < DSP_SYNC_SAMPLES; ++j) {
            const double x = start + j * step;
            const int k = static_cast<int>(x);
            segment[j] = samples[k] + (x-k) * (samples[k+1]-samples[k]);
        }
        const auto iq = cor.correlate_sync_iq_at(segment);
        const double score = c * iq.i + s * iq.q;
        if (!search) return score;
        envelope = std::max(envelope, std::hypot(iq.i, iq.q));
        if (score > best) {
            best = score;
            lag = offset;
            phase = std::atan2(iq.q, iq.i);
        }
        return score;
    };
    const int radius = static_cast<int>(std::ceil(limit)) + 2 * DSP_DLPOL_R;
    for (int i = -radius; i <= radius; ++i) probe(i);
    if (std::abs(first - center) <= radius * h) probe((first - center) / h);
    const double coarse = lag;
    for (int j = -4; j <= 4; ++j) probe(coarse + 0.25 * j);
    if (best < (intervals == 1 ? 0.19 : 0.32) || best < 0.85 * envelope ||
        std::abs(lag) > limit + 0.5) return DSP_ERR_NOT_FOUND;
    const double pos = center + h * lag;
    double shape[13], aa = 0, bb = 0, ab = 0;
    for (int j = 0; j < 13; ++j) {
        shape[j] = probe(lag + (j - 6) * 4, false);
        aa += shape[j] * shape[j];
        // The first step has no previously measured profile. Use the actual
        // confirmed SP at the right boundary when the signal is available.
        const double ref = profile[6] > 0 ? profile[j] : probe((j - 6) * 4, false, true);
        bb += ref * ref;
        ab += shape[j] * ref;
    }
    // A weak extension needs a matching neighbour and a consistent local period.
    if (best < 0.26 && (bb == 0 || ab < 0.90 * std::sqrt(aa * bb) ||
        std::abs(next->sp - pos - next->period) > DSP_DLPOL_R * h)) return DSP_ERR_NOT_FOUND;
    std::copy_n(shape, 13, profile);
    next->period = (next->sp - pos) / intervals;
    next->step = next->period / spec.frame_virtual_samples;
    next->sp = pos;
    next->phase = phase;
    next->sync_pct = std::clamp(static_cast<int>(std::lround(100 * best)), 1, 100);
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_history_decode_v1(
    const DspConfig* cfg, const DspHistoryGrid* grid, int64_t first_sample,
    const double* filtered, int32_t count, DspHistoryResult* result) {
    if (!cfg || !grid || !result || !(grid->step > 0) || !std::isfinite(grid->step)
        || !std::isfinite(grid->sp) || !std::isfinite(grid->phase)) return DSP_ERR_INVALID_ARG;
    *result = {};
    dsp::FrameDecoder dec;
    dec.configure(*cfg);
    dsp::SoftCorrelator cor;
    cor.set_codebook(cfg->ncod);
    const double c = std::cos(grid->phase), s = std::sin(grid->phase);
    double sp = grid->sp;
    const bool replay = grid->prior_count > 0;
    auto interpolate = [&](double start, double* dest, int length) {
        if (!filtered || count < 2) return false;
        for (int j = 0; j < length; ++j) {
            const double x = start - first_sample + j * grid->step;
            if (!(x >= 0 && x < count - 1)) return false;
            const auto idx = static_cast<int>(x);
            dest[j] = filtered[idx] + (x - idx) * (filtered[idx + 1] - filtered[idx]);
        }
        return true;
    };
    int pct = std::max(0, grid->sync_pct);
    if (replay && grid->sync_pct == 0) {
        // Stay inside the central lobe. Weak individual SPs keep the predicted grid.
        double best = -2, segment[DSP_SYNC_SAMPLES];
        for (int shift = -5; shift <= 5; ++shift) {
            double pos = grid->sp + shift * grid->step;
            if (!interpolate(pos, segment, DSP_SYNC_SAMPLES)) continue;
            const double score = cor.correlate_sync_phase_at(segment, c, s);
            if (score > best) { best = score; sp = pos; }
        }
        if (best == -2) return DSP_ERR_NOT_FOUND;
        pct = std::clamp(static_cast<int>(std::lround(100 * best)), 0, 100);
        if (pct < cfg->dcp_threshold) sp = grid->sp;
    }
    dec.begin_frame(grid->frame_number, c >= 0 ? 1 : -1, pct, grid->step, grid->drift);
    std::fill_n(result->positions, DSP_MAX_VECTORS, -1.0);
    for (int slot = 0; slot < dec.total_physical_vectors(); ++slot) {
        int kod = dec.physical_to_logical_kod(slot);
        if (kod < 0) continue;
        if (kod >= DSP_MAX_VECTORS) return DSP_ERR_INVALID_ARG;
        double pos = replay ? sp + (DSP_SYNC_SAMPLES + slot * DSP_VEC_SAMPLES) * grid->step
                            : grid->vector_start[kod];
        result->positions[kod] = pos;
        int rel = grid->quality[kod];
        uint8_t code = grid->codes[kod];
        if (replay) {
            double vec[DSP_VEC_SAMPLES];
            if (!interpolate(pos, vec, DSP_VEC_SAMPLES)) return DSP_ERR_NOT_FOUND;
            auto decoded = cor.decode_vector_iq(vec, 0, c, s);
            rel = decoded.reliability_pct;
            code = decoded.code_5bit;
        }
        dec.process_logical_vector(kod, code, rel, 0, [&](const DspToolfaceEvent& evt) {
            result->kinds[kod] = evt.channel + 1;
            result->values[kod] = evt.angle_deg;
        });
        const auto& fr = dec.current_frame();
        if (cfg->format_id == DSP_FMT_STD_GK || cfg->format_id == DSP_FMT_GK_RETR) {
            const bool r1 = cfg->format_id == DSP_FMT_STD_GK;
            if (kod == (r1 ? 4 : 5) || kod == (r1 ? 15 : 17) ||
                kod == (r1 ? 26 : 29) || kod == (r1 ? 36 : 40)) {
                result->kinds[kod] = 4;
                result->values[kod] = fr.gk_zts;
            }
        } else if (cfg->format_id == DSP_FMT_NDM_GK_RETR) {
            for (int low : {5,21,37,52,67,82,97}) {
                if (kod == low) { result->kinds[kod] = 4; result->values[kod] = fr.gk_zts; }
                if (kod == low+2) { result->kinds[kod] = 5; result->values[kod] = fr.gk_up_ndm; }
                if (kod == low+6) { result->kinds[kod] = 6; result->values[kod] = fr.gk_dn_ndm; }
            }
        }
    }
    dec.finish_frame();
    result->resolved_sp = sp;
    result->frame = dec.current_frame();
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_decode_geomash_frame_v1(
    const DspFrameData* frame, DspGeomashData* output) {
    if (!frame || !output) return DSP_ERR_INVALID_ARG;
    *output = {};
    const auto geometry = dsp::get_format_geometry(frame->format_id);
    if (!geometry.is_geomash) return DSP_ERR_INVALID_ARG;
    if (frame->vector_count < geometry.base_vectors || frame->vector_count > DSP_MAX_VECTORS)
        return DSP_ERR_NOT_FOUND;
    const bool retr = frame->format_id == DSP_FMT_GEOMASH_RETR ||
                      frame->format_id == DSP_FMT_GEOMASH_256_RETR;
    const int starts[4] = { retr ? 4 : 3, retr ? 20 : 18, retr ? 36 : 33, retr ? 50 : 46 };
    const int service = retr ? 17 : 16;
    const int vibr = retr ? 33 : 31;
    output->subframe_count = frame->format_id == DSP_FMT_GEOMASH_256 ||
                            frame->format_id == DSP_FMT_GEOMASH_256_RETR ? 4 : 2;
    output->counter = frame->vectors_5bit[2] & 31;
    output->is_repeater = (frame->vectors_5bit[vibr] >> 4) & 1;
    output->service_raw = ((frame->vectors_5bit[service] & 31) << 5) |
                          (frame->vectors_5bit[service + 1] & 31);
    output->service_reliability = std::min({frame->reliabilities[0],
        frame->reliabilities[service], frame->reliabilities[service + 1]});
    for (int i = 0; i < output->subframe_count; ++i) {
        const int start = starts[i];
        if (dsp::join_5bit_to_bytes(frame->vectors_5bit + start, 13, output->payload[i]) != 8) {
            *output = {};
            return DSP_ERR_NOT_FOUND;
        }
        output->quality[i] = frame->vectors_5bit[start + 12] & 1;
        output->reliability[i] = *std::min_element(frame->reliabilities + start,
                                                  frame->reliabilities + start + 13);
    }
    return DSP_OK;
}

DSPCORE_API void DSPCORE_CALL dsp_config_default(DspConfig* cfg) {
    if (!cfg) return;
    std::memset(cfg, 0, sizeof(DspConfig));
    cfg->source_type       = DSP_SRC_LEGACY_SERIAL;
    cfg->uso_bit_mode      = 32;
    cfg->gain_index        = 0;
    cfg->carrier_freq_hz   = 5.0;
    cfg->sample_rate_hz    = 250.0;
    cfg->corrector_enabled = 1;
    cfg->format_id         = DSP_FMT_STD_GK;
    cfg->ncod              = 0;
    cfg->search_window_ig  = 13;
    cfg->dcp_threshold     = 55;
    cfg->enable_step_track = 1;
    cfg->playback_speed    = 0; /* Reserved; must not be used to select an input. */
    cfg->ref_hop_nt        = 46500.0;
    cfg->ref_dip_deg       = 71.0;
    cfg->ref_dec_deg       = 0.1;
    cfg->ref_az_op_deg     = 224.5;
    cfg->kgk_zts           = 1.0;
    cfg->use_nubt          = 0;
}

namespace {
bool supported_uso_source(int32_t source_type) {
    return source_type == DSP_SRC_LEGACY_SERIAL || source_type == DSP_SRC_NEW_ADC32;
}
} // namespace

DSPCORE_API DspEngine* DSPCORE_CALL dsp_create(const DspConfig* cfg, const DspCallbacks* callbacks) {
    if (cfg && !supported_uso_source(cfg->source_type)) return nullptr;
    auto* eng = new (std::nothrow) DspEngine();
    if (!eng) return nullptr;

    if (cfg) {
        eng->cfg = *cfg;
    } else {
        dsp_config_default(&eng->cfg);
    }
    dsp_uso_v2_options_default(&eng->v2_opts);
    eng->cfg.gain_index = std::clamp(eng->cfg.gain_index, 0, 5);
    eng->cached_uso_info.active_sample_rate_hz = eng->cfg.sample_rate_hz;
    eng->cached_uso_info.active_gain_index = eng->cfg.gain_index;
    eng->sync_default_azimuth_cfg_locked();
    eng->last_azimuth_result = eng->azimuth_corrector.last_result();
    dsp::rm_context_config_default(&eng->rm_context_cfg);
    eng->rm_context_decoder.configure(eng->rm_context_cfg);

    if (callbacks) {
        eng->callbacks = *callbacks;
    }

    if (eng->cfg.fir_file_path[0] != '\0') {
        eng->custom_fir_loaded = (eng->fir.load_from_file(eng->cfg.fir_file_path) > 0);
    }

    eng->rebuild_pipeline_locked();
    return eng;
}

DSPCORE_API void DSPCORE_CALL dsp_destroy(DspEngine* engine) {
    if (!engine) return;
    dsp_stop(engine);
    delete engine;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_configure(DspEngine* engine, const DspConfig* cfg) {
    if (!engine || !cfg || !supported_uso_source(cfg->source_type)) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);

    const bool source_type_changed = (engine->cfg.source_type != cfg->source_type);
    const bool port_changed =
        (std::strncmp(engine->cfg.port_or_path, cfg->port_or_path, sizeof(engine->cfg.port_or_path)) != 0);
    if ((engine->worker_active || engine->opening_source) && (source_type_changed || port_changed)) {
        /* Switching transport type or serial port while starting or running requires dsp_stop() -> dsp_configure() -> dsp_start(). */
        return DSP_ERR_ALREADY_RUNNING;
    }

    const bool is_live_serial = engine->worker_active &&
                                (engine->cfg.source_type == DSP_SRC_LEGACY_SERIAL) &&
                                (cfg->source_type == DSP_SRC_LEGACY_SERIAL);

    /* Never allow a stale caller cfg->sample_rate_hz (e.g. 250.0) to clobber
     * the hardware-negotiated sample rate of a running USO32 stream! */
    const double preserved_fs = is_live_serial ? engine->cfg.sample_rate_hz : cfg->sample_rate_hz;

    const bool freq_changed     = (std::fabs(engine->cfg.carrier_freq_hz - cfg->carrier_freq_hz) > 1e-4);
    const bool gain_changed     = (engine->cfg.gain_index != std::clamp(cfg->gain_index, 0, 5));
    const bool corr_changed     = (engine->cfg.corrector_enabled != cfg->corrector_enabled);
    const bool bit_mode_changed = (engine->cfg.uso_bit_mode != cfg->uso_bit_mode);
    const bool need_reset =
        (engine->cfg.format_id != cfg->format_id) ||
        (engine->cfg.ncod != cfg->ncod) ||
        freq_changed || gain_changed || corr_changed || bit_mode_changed ||
        (std::fabs(engine->cfg.sample_rate_hz - preserved_fs) > 1e-4) ||
        source_type_changed;

    const int32_t target_hw_gain = std::clamp(cfg->gain_index, 0, 5);
    const bool hw_gain_changed = gain_changed;
    engine->cfg = *cfg;
    engine->cfg.gain_index = target_hw_gain;
    engine->cfg.sample_rate_hz = preserved_fs;
    engine->decoder.configure(engine->cfg);
    engine->sync_default_azimuth_cfg_locked();
    if (!is_live_serial) engine->cached_uso_info.active_gain_index = target_hw_gain;

    if (hw_gain_changed) {
        engine->azimuth_corrector.on_pga_change();
        engine->frame_had_discontinuity = true;
    }

    if (need_reset) {
        ++engine->config_generation;
    }

    if (engine->worker_active) {
        /* Queue hardware operations for the worker thread — returns in <50 us, zero UI freeze */
        if ((freq_changed || bit_mode_changed) && engine->cfg.source_type == DSP_SRC_LEGACY_SERIAL) {
            engine->pending_reconfig = true;
        } else {
            if (hw_gain_changed) {
                engine->pending_gain     = true;
                engine->pending_gain_val = target_hw_gain;
            }
            if (corr_changed) {
                engine->pending_corr     = true;
                engine->pending_corr_val = (cfg->corrector_enabled != 0);
            }
        }
    } else if (engine->source && engine->source->is_open()) {
        if (hw_gain_changed) engine->source->set_gain(target_hw_gain);
        if (corr_changed) engine->source->set_corrector(cfg->corrector_enabled != 0);
    }

    if (need_reset) {
        /* Always reset DspEngine and SpAccumulator in lockstep so total_input_samples and
         * SP coordinates never desynchronize and filter changes start a clean segment. */
        engine->rebuild_pipeline_locked(DSP_SP_REJECT_GAP_RESET);
    }
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_load_fir_file(DspEngine* engine, const char* path) {
    if (!engine) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    int32_t rc = engine->fir.load_from_file(path);
    if (rc >= 0) {
        engine->custom_fir_loaded = (rc > 0);
        ++engine->config_generation;
        engine->rebuild_pipeline_locked(DSP_SP_REJECT_GAP_RESET);
    }
    return rc;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_start(DspEngine* engine) {
    if (!engine) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> life_lock(engine->lifecycle_mutex);
    if (engine->running.load()) return DSP_ERR_ALREADY_RUNNING;

    /* Reap any previous worker thread that exited on a hardware error before starting anew. */
    if (engine->worker.joinable()) {
        engine->worker.join();
    }
    {
        std::unique_ptr<dsp::IUsoSource> stale_source;
        {
            std::lock_guard<std::mutex> lock(engine->mutex);
            engine->worker_active = false;
            stale_source = std::move(engine->source);
        }
        if (stale_source) stale_source->close();
    }

    DspConfig local_cfg{};
    DspUsoV2Options local_v2{};
    uint64_t start_gen = 0;
    {
        std::lock_guard<std::mutex> lock(engine->mutex);
        local_cfg = engine->cfg;
        local_v2  = engine->v2_opts;
        start_gen = engine->config_generation;
        engine->opening_source = true;
    }
    struct OpeningGuard {
        DspEngine* eng;
        bool active{true};
        ~OpeningGuard() {
            if (active) {
                std::lock_guard<std::mutex> lk(eng->mutex);
                eng->opening_source = false;
            }
        }
    } opening_guard{engine};

    std::unique_ptr<dsp::IUsoSource> src;
#ifdef DSPCORE_TEST_MOCK_SOURCE
    if (dsp::test_source_factory()) {
        src = dsp::test_source_factory()(local_cfg);
    }
#endif
    if (!src) {
        switch (local_cfg.source_type) {
            case DSP_SRC_LEGACY_SERIAL:
                src = std::make_unique<dsp::LegacySerialUsoSource>();
                break;
            case DSP_SRC_NEW_ADC32:
                src = std::make_unique<dsp::NewAdc32UsoSource>();
                break;
            default:
                return DSP_ERR_INVALID_ARG;
        }
    }

    /* Perform blocking serial open OUTSIDE engine->mutex */
    src->set_v2_options(local_v2);
    int32_t rc = src->open(local_cfg);
    if (rc != DSP_OK) return rc;

    DspUsoRuntimeInfo init_info{};
    src->get_runtime_info(init_info);
    const double neg_fs = src->effective_sample_rate_hz();

    {
        std::lock_guard<std::mutex> lock(engine->mutex);
        const bool changed_during_open = (engine->config_generation != start_gen);
        if (neg_fs > 1.0 && !changed_during_open) {
            engine->cfg.sample_rate_hz = neg_fs;
            init_info.active_sample_rate_hz = neg_fs;
        }
        if (init_info.protocol_version <= 0) init_info.active_gain_index = engine->cfg.gain_index;
        engine->cached_uso_info = init_info;
        engine->mcu_lpf_active  = src->mcu_lpf_active();
        engine->mcu_hpf_active  = src->mcu_hpf_active();
        engine->gain_settling_samples = 0;
        engine->source            = std::move(src);
        engine->pending_gain      = false;
        engine->pending_corr      = false;
        engine->pending_v2_opts   = changed_during_open;
        engine->pending_reconfig  = changed_during_open;
        engine->pending_diag      = false;
        engine->pending_recal     = false;
        engine->pending_reset_adc = false;
        engine->stop_requested.store(false);
        engine->opening_source    = false;
        opening_guard.active      = false;
        engine->worker_active     = true;
        engine->rebuild_pipeline_locked();
    }

    engine->running.store(true);
    engine->worker = std::thread([engine]() {
        struct WorkerExitGuard {
            DspEngine* eng;
            ~WorkerExitGuard() {
                eng->running.store(false);
                std::lock_guard<std::mutex> lock(eng->mutex);
                eng->worker_active = false;
                if (eng->sync_op_done_seq < eng->sync_op_req_seq) {
                    eng->sync_op_result   = DSP_ERR_NOT_FOUND;
                    eng->sync_op_done_seq = eng->sync_op_req_seq;
                }
                eng->sync_op_cv.notify_all();
            }
        } exit_guard{engine};

        /* 16 samples @ 250..400 Hz = 40..64 ms per chunk; serial I/O runs WITHOUT holding engine->mutex! */
        std::vector<double> chunk(16, 0.0);
        while (!engine->stop_requested.load() && engine->running.load()) {
            /* 1. Grab any pending hardware requests under a ~2 us lock */
            bool do_v2_opts = false;
            bool do_reconfig = false;
            bool do_gain = false;
            bool do_corr = false;
            bool do_diag = false;
            bool do_recal = false;
            uint64_t recal_seq = 0;
            bool do_reset_adc = false;
            uint64_t reset_adc_seq = 0;
            int32_t gain_val = 0;
            bool corr_val = true;
            uint64_t read_gen = 0;
            DspConfig reconfig_cfg{};
            DspUsoV2Options new_v2{};
            int32_t src_type = DSP_SRC_LEGACY_SERIAL;
            dsp::IUsoSource* src_ptr = nullptr;

            {
                std::lock_guard<std::mutex> lock(engine->mutex);
                src_ptr  = engine->source.get();
                src_type = engine->cfg.source_type;
                if (!src_ptr) break;

                if (engine->pending_v2_opts) {
                    do_v2_opts = true;
                    new_v2     = engine->v2_opts;
                    engine->pending_v2_opts = false;
                }
                if (engine->pending_reconfig) {
                    do_reconfig  = true;
                    reconfig_cfg = engine->cfg;
                    engine->pending_reconfig = false;
                    engine->pending_gain     = false;
                    engine->pending_corr     = false;
                } else {
                    if (engine->pending_gain) {
                        do_gain  = true;
                        gain_val = engine->pending_gain_val;
                        reconfig_cfg = engine->cfg;
                        reconfig_cfg.gain_index = gain_val;
                        engine->pending_gain = false;
                    }
                    if (engine->pending_corr) {
                        do_corr  = true;
                        corr_val = engine->pending_corr_val;
                        engine->pending_corr = false;
                    }
                }
                if (engine->pending_diag) {
                    do_diag = true;
                    engine->pending_diag = false;
                }
                if (engine->pending_recal) {
                    do_recal  = true;
                    recal_seq = engine->pending_recal_seq;
                    engine->pending_recal = false;
                }
                if (engine->pending_reset_adc) {
                    do_reset_adc  = true;
                    reset_adc_seq = engine->pending_reset_adc_seq;
                    engine->pending_reset_adc = false;
                }
                read_gen = engine->config_generation;
            }

            if (!src_ptr->is_open()) break;

            /* 2. Execute hardware commands OUTSIDE engine->mutex */
            if (do_v2_opts) {
                src_ptr->set_v2_options(new_v2);
            }
            if (do_reconfig) {
                const int32_t reconfig_rc = src_ptr->reconfigure(reconfig_cfg);
                const double new_fs = src_ptr->effective_sample_rate_hz();
                DspUsoRuntimeInfo updated_info{};
                src_ptr->get_runtime_info(updated_info);
                std::lock_guard<std::mutex> lock(engine->mutex);
                if (new_fs > 1.0) {
                    engine->cfg.sample_rate_hz = new_fs;
                    updated_info.active_sample_rate_hz = new_fs;
                }
                if (updated_info.protocol_version <= 0) updated_info.active_gain_index = reconfig_cfg.gain_index;
                engine->cached_uso_info = updated_info;
                engine->mcu_lpf_active  = src_ptr->mcu_lpf_active();
                engine->mcu_hpf_active  = src_ptr->mcu_hpf_active();
                engine->rebuild_pipeline_locked();
                if (reconfig_rc != DSP_OK) { engine->running.store(false); continue; }
                engine->gain_settling_samples = static_cast<int64_t>(std::ceil(engine->cfg.sample_rate_hz * 0.35));
            } else {
                if (do_gain) {
                    // A manual gain change starts a fresh stream, never stitches old history.
                    const int32_t rc = src_type == DSP_SRC_LEGACY_SERIAL
                        ? src_ptr->reconfigure(reconfig_cfg) : src_ptr->set_gain(gain_val);
                    std::lock_guard<std::mutex> lock(engine->mutex);
                    engine->azimuth_corrector.on_pga_change();
                    engine->frame_had_discontinuity = true;
                    engine->rebuild_pipeline_locked();
                    // Conservative post-restart guard; read/discard rather than pausing transport.
                    if (rc != DSP_OK) { engine->running.store(false); continue; }
                    engine->gain_settling_samples = static_cast<int64_t>(std::ceil(engine->cfg.sample_rate_hz * 0.35));
                }
                if (do_corr) (void)src_ptr->set_corrector(corr_val);
            }
            if (do_diag) {
                (void)src_ptr->refresh_diagnostics();
            }
            if (do_recal) {
                int32_t op_rc = src_ptr->recalibrate();
                std::lock_guard<std::mutex> lock(engine->mutex);
                if (recal_seq >= engine->sync_op_done_seq) {
                    engine->sync_op_result   = op_rc;
                    engine->sync_op_done_seq = recal_seq;
                }
                engine->sync_op_cv.notify_all();
            }
            if (do_reset_adc) {
                int32_t op_rc = src_ptr->reset_adc();
                std::lock_guard<std::mutex> lock(engine->mutex);
                if (reset_adc_seq >= engine->sync_op_done_seq) {
                    engine->sync_op_result   = op_rc;
                    engine->sync_op_done_seq = reset_adc_seq;
                }
                engine->sync_op_cv.notify_all();
            }

            /* 3. Blocking read from hardware OUTSIDE engine->mutex */
            int32_t overflow = 0;
            int32_t got = src_ptr->read_samples(
                chunk.data(),
                static_cast<int32_t>(chunk.size()),
                &overflow
            );

            DspUsoRuntimeInfo live_info{};
            src_ptr->get_runtime_info(live_info);
            const bool live_mcu_lpf = src_ptr->mcu_lpf_active();
            const bool live_mcu_hpf = src_ptr->mcu_hpf_active();

            if (got > 0) {
                PendingCallbacks pending_cb;
                {
                    std::lock_guard<std::mutex> lock(engine->mutex);
                    if (live_info.protocol_version <= 0) {
                        live_info.active_gain_index = engine->cfg.gain_index;
                    }
                    engine->cached_uso_info = live_info;
                    const bool mcu_filter_changed =
                        (engine->mcu_lpf_active != live_mcu_lpf) ||
                        (engine->mcu_hpf_active != live_mcu_hpf);
                    engine->mcu_lpf_active = live_mcu_lpf;
                    engine->mcu_hpf_active = live_mcu_hpf;
                    if (live_info.active_sample_rate_hz > 1.0 &&
                        std::fabs(engine->cfg.sample_rate_hz - live_info.active_sample_rate_hz) > 0.25 &&
                        engine->cfg.source_type == DSP_SRC_LEGACY_SERIAL) {
                        engine->cfg.sample_rate_hz = live_info.active_sample_rate_hz;
                        engine->rebuild_pipeline_locked(DSP_SP_REJECT_GAP_RESET);
                    } else if (mcu_filter_changed) {
                        /* Rebuilding both pipeline and SpAccumulator together prevents coordinate desync. */
                        engine->rebuild_pipeline_locked(DSP_SP_REJECT_GAP_RESET);
                    }
                    if (engine->pending_gain || engine->pending_reconfig || engine->config_generation != read_gen) {
                        /* An in-flight read belongs to the previous config; never stitch a gap if samples were already buffered. */
                        if (engine->total_input_samples > 0) {
                            engine->rebuild_pipeline_locked(DSP_SP_REJECT_GAP_RESET);
                        }
                    } else if (engine->gain_settling_samples > 0) {
                        engine->gain_settling_samples = std::max<int64_t>(0, engine->gain_settling_samples - got);
                    } else {
                        engine->push_samples_locked(chunk.data(), got, overflow, pending_cb);
                        src_ptr->batch_clock(pending_cb.block);
                    }
                }
                /* 4. Fire C# callbacks OUTSIDE engine->mutex */
                engine->dispatch_callbacks_unlocked(pending_cb);
            } else {
                {
                    std::lock_guard<std::mutex> lock(engine->mutex);
                    if (live_info.protocol_version <= 0) {
                        live_info.active_gain_index = engine->cfg.gain_index;
                    }
                    engine->cached_uso_info = live_info;
                }
                std::this_thread::sleep_for(std::chrono::milliseconds(5));
            }
        }
    });

    return DSP_OK;
}

DSPCORE_API void DSPCORE_CALL dsp_stop(DspEngine* engine) {
    if (!engine) return;
    std::lock_guard<std::mutex> life_lock(engine->lifecycle_mutex);
    engine->stop_requested.store(true);
    if (engine->worker.joinable()) {
        engine->worker.join();
    }
    engine->running.store(false);
    std::unique_ptr<dsp::IUsoSource> to_close;
    {
        std::lock_guard<std::mutex> lock(engine->mutex);
        engine->worker_active = false;
        to_close = std::move(engine->source);
    }
    if (to_close) {
        to_close->close();
    }
}

DSPCORE_API int32_t DSPCORE_CALL dsp_push_samples(
    DspEngine* engine,
    const double* samples,
    int32_t count,
    int32_t overflow_flag
) {
    if (!engine || !samples || count <= 0) return DSP_ERR_INVALID_ARG;
    PendingCallbacks pending_cb;
    {
        std::lock_guard<std::mutex> lock(engine->mutex);
        engine->push_samples_locked(samples, count, overflow_flag, pending_cb);
    }
    engine->dispatch_callbacks_unlocked(pending_cb);
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_get_last_frame(DspEngine* engine, DspFrameData* out_frame) {
    if (!engine || !out_frame) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    *out_frame = engine->decoder.current_frame();
    return DSP_OK;
}

DSPCORE_API double DSPCORE_CALL dsp_get_step_h(const DspEngine* engine) {
    if (!engine) return 1.0;
    std::lock_guard<std::mutex> lock(engine->mutex);
    return engine->resampler.step_h();
}

DSPCORE_API const char* DSPCORE_CALL dsp_get_simd_isa(void) {
    return dsp::active_simd_isa_name();
}

DSPCORE_API int32_t DSPCORE_CALL dsp_is_running(const DspEngine* engine) {
    if (!engine) return 0;
    return engine->running.load() ? 1 : 0;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_probe_legacy_uso(const char* port_name, int32_t* out_uso_id) {
    return dsp::LegacySerialUsoSource::probe_port(port_name, out_uso_id);
}

DSPCORE_API int32_t DSPCORE_CALL dsp_scan_legacy_uso(
    char* out_port_buf,
    int32_t buf_len,
    int32_t* out_uso_id
) {
    return dsp::LegacySerialUsoSource::scan_ports(out_port_buf, buf_len, out_uso_id);
}

DSPCORE_API int32_t DSPCORE_CALL dsp_scan_legacy_uso_diag(
    char* out_port_buf,
    int32_t buf_len,
    int32_t* out_uso_id,
    char* out_diag_buf,
    int32_t diag_len
) {
    return dsp::LegacySerialUsoSource::scan_ports_diag(out_port_buf, buf_len, out_uso_id, out_diag_buf, diag_len);
}

DSPCORE_API int32_t DSPCORE_CALL dsp_parse_legacy_packet(
    const uint8_t* packet,
    int32_t packet_len,
    int32_t bit_mode,
    int32_t* out_sample
) {
    return dsp::LegacySerialUsoSource::parse_packet(packet, packet_len, bit_mode, out_sample);
}

DSPCORE_API void DSPCORE_CALL dsp_uso_v2_options_default(DspUsoV2Options* opts) {
    if (!opts) return;
    std::memset(opts, 0, sizeof(DspUsoV2Options));
    opts->adaptive_rate     = 1;
    opts->dr_code           = dsp::usov2::DR_400;
    opts->decimation        = 0; /* auto -> firmware resolves to 1 in fixed working profile */
    opts->adc_filter        = dsp::usov2::FLT_SINC4;
    opts->chop_enabled      = 0;
    opts->vbias_enabled     = 1;
    opts->inpmux            = 0x89;
    opts->mcu_lpf_mode      = dsp::usov2::LPF_BYPASS; /* Raw V2 stream; linear-phase FIR runs on PC */
    opts->mcu_lpf_cutoff_hz = 0.0;
    opts->mcu_hpf_cutoff_hz = 0.0; /* DC-blocking HPF runs on PC */
    opts->batch_size        = 0; /* auto */
    opts->auto_recover      = 1;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_set_uso_v2_options(DspEngine* engine, const DspUsoV2Options* opts) {
    if (!engine || !opts) return DSP_ERR_INVALID_ARG;
    if (opts->chop_enabled) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    const bool changed = (std::memcmp(&engine->v2_opts, opts, sizeof(DspUsoV2Options)) != 0);
    engine->v2_opts = *opts;
    if (changed) {
        ++engine->config_generation;
    }
    if (engine->worker_active) {
        if (changed) {
            engine->pending_v2_opts  = true;
            engine->pending_reconfig = true;
        }
    } else if (engine->source) {
        engine->source->set_v2_options(*opts);
    }
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_get_uso_info(DspEngine* engine, DspUsoRuntimeInfo* out_info) {
    if (!engine || !out_info) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    *out_info = engine->cached_uso_info;
    if (out_info->active_sample_rate_hz <= 1.0) {
        out_info->active_sample_rate_hz = engine->cfg.sample_rate_hz;
    }
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_uso_recalibrate(DspEngine* engine) {
    if (!engine) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> op_lock(engine->sync_op_mutex);
    std::unique_lock<std::mutex> lock(engine->mutex);
    if (!engine->worker_active || !engine->running.load() || !engine->source) return DSP_ERR_NOT_FOUND;
    const uint64_t req_seq = ++engine->sync_op_req_seq;
    engine->pending_recal_seq = req_seq;
    engine->pending_recal     = true;
    int32_t wait_ms = 5000;
#ifdef DSPCORE_TEST_MOCK_SOURCE
    if (dsp::test_sync_op_timeout_ms().load() > 0) wait_ms = dsp::test_sync_op_timeout_ms().load();
#endif
    const bool done = engine->sync_op_cv.wait_for(
        lock, std::chrono::milliseconds(wait_ms),
        [&]() { return engine->sync_op_done_seq >= req_seq || !engine->worker_active || !engine->running.load(); }
    );
    if (!done || engine->sync_op_done_seq < req_seq) {
        if (engine->pending_recal && engine->pending_recal_seq == req_seq) {
            engine->pending_recal = false;
        }
        return (engine->worker_active && engine->running.load()) ? DSP_ERR_PORT_OPEN : DSP_ERR_NOT_FOUND;
    }
    return engine->sync_op_result;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_uso_reset_adc(DspEngine* engine) {
    if (!engine) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> op_lock(engine->sync_op_mutex);
    std::unique_lock<std::mutex> lock(engine->mutex);
    if (!engine->worker_active || !engine->running.load() || !engine->source) return DSP_ERR_NOT_FOUND;
    const uint64_t req_seq = ++engine->sync_op_req_seq;
    engine->pending_reset_adc_seq = req_seq;
    engine->pending_reset_adc     = true;
    int32_t wait_ms = 4000;
#ifdef DSPCORE_TEST_MOCK_SOURCE
    if (dsp::test_sync_op_timeout_ms().load() > 0) wait_ms = dsp::test_sync_op_timeout_ms().load();
#endif
    const bool done = engine->sync_op_cv.wait_for(
        lock, std::chrono::milliseconds(wait_ms),
        [&]() { return engine->sync_op_done_seq >= req_seq || !engine->worker_active || !engine->running.load(); }
    );
    if (!done || engine->sync_op_done_seq < req_seq) {
        if (engine->pending_reset_adc && engine->pending_reset_adc_seq == req_seq) {
            engine->pending_reset_adc = false;
        }
        return (engine->worker_active && engine->running.load()) ? DSP_ERR_PORT_OPEN : DSP_ERR_NOT_FOUND;
    }
    return engine->sync_op_result;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_uso_refresh_diag(DspEngine* engine) {
    if (!engine) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    if (!engine->worker_active || !engine->running.load() || !engine->source) return DSP_ERR_NOT_FOUND;
    engine->pending_diag = true;
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_set_pc_filter_mode(DspEngine* engine, int32_t mode) {
    if (!engine || mode < -1 || mode > 1) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    if (engine->pc_filter_mode != mode) {
        engine->pc_filter_mode = mode;
        ++engine->config_generation;
        engine->rebuild_pipeline_locked(DSP_SP_REJECT_GAP_RESET);
    }
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_get_sync_corr_trace(
    DspEngine* engine,
    int32_t* out_trace,
    int32_t max_count,
    int32_t* out_live_pct,
    int32_t* out_locked_pct,
    int32_t* out_lock_count
) {
    if (!engine) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);

    if (out_live_pct)   *out_live_pct   = engine->live_sync_corr_pct;
    if (out_locked_pct) *out_locked_pct = engine->last_locked_sync_corr_pct;
    if (out_lock_count) *out_lock_count = engine->sync_lock_count;

    if (!out_trace || max_count <= 0 || (engine->sync_trace_count == 0 && engine->sync_bucket_evals == 0)) {
        return 0;
    }

    const size_t has_partial = (engine->sync_bucket_evals > 0) ? 1u : 0u;
    const size_t total = engine->sync_trace_count + has_partial;
    const size_t frame_points = engine->sync_window_points();
    const size_t copy_n = std::min({total, frame_points, static_cast<size_t>(max_count)});
    const size_t ring_copy = (has_partial && copy_n > 0) ? (copy_n - 1u) : copy_n;
    const size_t oldest = (engine->sync_trace_head + DspEngine::kSyncTraceCapacity - engine->sync_trace_count)
                          % DspEngine::kSyncTraceCapacity;
    const size_t start = (oldest + (engine->sync_trace_count - ring_copy)) % DspEngine::kSyncTraceCapacity;

    for (size_t i = 0; i < ring_copy; ++i) {
        out_trace[i] = engine->sync_trace_ring[(start + i) % DspEngine::kSyncTraceCapacity];
    }
    if (has_partial && copy_n > 0) {
        out_trace[ring_copy] = engine->sync_bucket_peak;
    }
    return static_cast<int32_t>(copy_n);
}

DSPCORE_API int32_t DSPCORE_CALL dsp_sync_window_points(DspEngine* engine) {
    if (!engine) return 0;
    std::lock_guard<std::mutex> lock(engine->mutex);
    return engine->sync_window_points();
}

DSPCORE_API int32_t DSPCORE_CALL dsp_get_locked_profile(DspEngine* engine, int32_t* out, int32_t capacity) {
    if (!engine || !out || capacity < 53) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    std::copy(engine->locked_profile.begin(), engine->locked_profile.end(), out);
    return static_cast<int32_t>(engine->locked_profile.size());
}

DSPCORE_API int32_t DSPCORE_CALL dsp_get_sp_search_status(
    DspEngine* engine,
    DspSpSearchStatus* out_status
) {
    if (!engine || !out_status) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    engine->sp_accum.get_status(*out_status);
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_get_accum_profile(
    DspEngine* engine,
    double* out_profile,
    int32_t capacity
) {
    if (!engine || !out_profile || capacity < 53) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    return engine->sp_accum.get_accum_profile(out_profile, capacity);
}

DSPCORE_API int32_t DSPCORE_CALL dsp_set_frame_max_mode(
    DspEngine* engine, int32_t enabled, int32_t quality_pct, int32_t bad_limit
) {
    if (!engine || (enabled != 0 && enabled != 1) || quality_pct < 0 || quality_pct > 100 || bad_limit < -1)
        return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    if (engine->frame_max_mode != (enabled != 0)) {
        engine->frame_max_mode = enabled != 0;
        engine->rebuild_pipeline_locked();
    }
    engine->frame_max_quality = quality_pct;
    engine->frame_max_limit = bad_limit;
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_cancel_sync(DspEngine* engine) {
    if (!engine) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    if (engine->frame_max_mode) {
        engine->release_frame_max(engine->state == DspEngine::State::DecodingVectors
            ? engine->next_vec_pos : engine->virtual_buf.size(), DSP_SP_REJECT_MANUAL_CANCEL);
        return DSP_OK;
    }
    engine->reset_pair_search();
    engine->sp_accum.cancel_sync();
    engine->state           = DspEngine::State::SearchingSync;
    engine->phys_vec_cursor = 0;
    engine->next_vec_pos    = 0;
    engine->pending_peak    = -1;
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_reset_sp_history(DspEngine* engine) {
    if (!engine) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    if (engine->frame_max_mode) {
        engine->release_frame_max(engine->virtual_buf.size(), DSP_SP_REJECT_NONE);
        return DSP_OK;
    }
    engine->rebuild_pipeline_locked();
    engine->state           = DspEngine::State::SearchingSync;
    engine->phys_vec_cursor = 0;
    engine->next_vec_pos    = 0;
    engine->pending_peak    = -1;
    engine->locked_profile.clear();
    return DSP_OK;
}

/* ============================================================================
 * Magnetic Azimuth Correction & Reliability C ABI v1 (AZIMUTH_CORRECTION_SPEC)
 * ============================================================================ */
static_assert(sizeof(DspAzimuthConfig) == 328, "DspAzimuthConfig ABI layout mismatch");
static_assert(sizeof(DspAzimuthObservation) == 120, "DspAzimuthObservation ABI layout mismatch");
static_assert(sizeof(DspAzimuthResult) == 368, "DspAzimuthResult ABI layout mismatch");

struct DspAzimuthEvaluator {
    dsp::AzimuthCorrector impl;
};

DSPCORE_API void DSPCORE_CALL dsp_azimuth_config_default_v1(DspAzimuthConfig* cfg) {
    dsp::azimuth_config_default(cfg);
}

DSPCORE_API int32_t DSPCORE_CALL dsp_set_azimuth_config_v1(DspEngine* engine, const DspAzimuthConfig* cfg) {
    if (!engine || !cfg) return DSP_ERR_INVALID_ARG;
    if (cfg->struct_version != 0u && cfg->struct_version != DSP_AZIMUTH_ABI_VERSION) {
        return DSP_ERR_INVALID_ARG;
    }
    std::lock_guard<std::mutex> lock(engine->mutex);
    engine->azimuth_cfg            = *cfg;
    engine->custom_azimuth_cfg_set = true;
    engine->azimuth_corrector.configure(engine->azimuth_cfg);
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_set_azimuth_context_v1(
    DspEngine* engine,
    double measured_depth_m,
    int64_t timestamp_us
) {
    if (!engine) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    engine->current_md_m    = measured_depth_m;
    engine->current_time_us = timestamp_us;
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_get_azimuth_result_v1(
    const DspEngine* engine,
    DspAzimuthResult* out_result
) {
    if (!engine || !out_result) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    *out_result = engine->last_azimuth_result;
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_reset_azimuth_state_v1(DspEngine* engine, int32_t clear_last_good) {
    if (!engine) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    engine->azimuth_corrector.reset(clear_last_good != 0);
    engine->last_azimuth_result = engine->azimuth_corrector.last_result();
    return DSP_OK;
}

DSPCORE_API DspAzimuthEvaluator* DSPCORE_CALL dsp_azimuth_eval_create_v1(const DspAzimuthConfig* cfg) {
    if (cfg && cfg->struct_version != 0u && cfg->struct_version != DSP_AZIMUTH_ABI_VERSION) {
        return nullptr;
    }
    auto* eval = new (std::nothrow) DspAzimuthEvaluator();
    if (!eval) return nullptr;
    if (cfg) {
        eval->impl.configure(*cfg);
    }
    return eval;
}

DSPCORE_API void DSPCORE_CALL dsp_azimuth_eval_destroy_v1(DspAzimuthEvaluator* eval) {
    delete eval;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_azimuth_eval_configure_v1(
    DspAzimuthEvaluator* eval,
    const DspAzimuthConfig* cfg
) {
    if (!eval || !cfg) return DSP_ERR_INVALID_ARG;
    if (cfg->struct_version != 0u && cfg->struct_version != DSP_AZIMUTH_ABI_VERSION) {
        return DSP_ERR_INVALID_ARG;
    }
    eval->impl.configure(*cfg);
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_azimuth_eval_process_v1(
    DspAzimuthEvaluator* eval,
    const DspAzimuthObservation* obs,
    DspAzimuthResult* out_result
) {
    if (!eval || !obs || !out_result) return DSP_ERR_INVALID_ARG;
    eval->impl.process(*obs, *out_result);
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_azimuth_eval_reset_v1(
    DspAzimuthEvaluator* eval,
    int32_t clear_last_good
) {
    if (!eval) return DSP_ERR_INVALID_ARG;
    eval->impl.reset(clear_last_good != 0);
    return DSP_OK;
}

/* ============================================================================
 * Context-Aware RM(1,4) Decoding C ABI v1 (RM_CONTEXT_DECODING_SPEC v0.1)
 * ============================================================================ */
static_assert(sizeof(DspRmContextConfig) == 176, "DspRmContextConfig ABI layout mismatch");
static_assert(sizeof(DspRmCandidate) == 48, "DspRmCandidate ABI layout mismatch");
static_assert(sizeof(DspRmWordCandidates) == 248, "DspRmWordCandidates ABI layout mismatch");
static_assert(sizeof(DspRmContextObservation) == 1056, "DspRmContextObservation ABI layout mismatch");
static_assert(sizeof(DspRmContextResult) == 1216, "DspRmContextResult ABI layout mismatch");

struct DspRmContextEvaluator {
    dsp::RmContextDecoder impl;
};

DSPCORE_API void DSPCORE_CALL dsp_rm_context_config_default_v1(DspRmContextConfig* cfg) {
    dsp::rm_context_config_default(cfg);
}

DSPCORE_API int32_t DSPCORE_CALL dsp_set_rm_context_config_v1(DspEngine* engine, const DspRmContextConfig* cfg) {
    if (!engine || !cfg) return DSP_ERR_INVALID_ARG;
    if (cfg->struct_version != 0u && cfg->struct_version != DSP_RM_CONTEXT_ABI_VERSION) {
        return DSP_ERR_INVALID_ARG;
    }
    if (cfg->mode != DSP_RM_CTX_MODE_OFF && cfg->mode != DSP_RM_CTX_MODE_MONITOR) {
        return DSP_ERR_INVALID_ARG;
    }
    std::lock_guard<std::mutex> lock(engine->mutex);
    engine->rm_context_cfg = *cfg;
    engine->rm_context_decoder.configure(engine->rm_context_cfg);
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_set_rm_context_frame_context_v1(
    DspEngine* engine,
    double measured_depth_m,
    int32_t md_valid,
    int64_t timestamp_us
) {
    if (!engine) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    engine->rm_md_m     = measured_depth_m;
    engine->rm_md_valid = (md_valid != 0 && std::isfinite(measured_depth_m));
    engine->rm_time_us  = timestamp_us;
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_rm_context_take_result_v1(
    DspEngine* engine,
    DspRmContextResult* out_result
) {
    if (!engine || !out_result) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    if (engine->rm_context_queue.empty()) return DSP_ERR_NOT_FOUND;
    *out_result = engine->rm_context_queue.front();
    engine->rm_context_queue.pop_front();
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_rm_context_get_last_result_v1(
    const DspEngine* engine,
    DspRmContextResult* out_result
) {
    if (!engine || !out_result) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    if (!engine->has_rm_context_result) return DSP_ERR_NOT_FOUND;
    *out_result = engine->last_rm_context_result;
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_rm_context_reset_v1(DspEngine* engine) {
    if (!engine) return DSP_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(engine->mutex);
    engine->rm_context_decoder.reset();
    engine->rm_context_queue.clear();
    engine->has_rm_context_result = false;
    std::memset(&engine->last_rm_context_result, 0, sizeof(engine->last_rm_context_result));
    return DSP_OK;
}

DSPCORE_API DspRmContextEvaluator* DSPCORE_CALL dsp_rm_context_eval_create_v1(const DspRmContextConfig* cfg) {
    if (cfg && cfg->struct_version != 0u && cfg->struct_version != DSP_RM_CONTEXT_ABI_VERSION) {
        return nullptr;
    }
    if (cfg && cfg->mode != DSP_RM_CTX_MODE_OFF && cfg->mode != DSP_RM_CTX_MODE_MONITOR) {
        return nullptr;
    }
    auto* eval = new (std::nothrow) DspRmContextEvaluator();
    if (!eval) return nullptr;
    if (cfg) {
        eval->impl.configure(*cfg);
    }
    return eval;
}

DSPCORE_API void DSPCORE_CALL dsp_rm_context_eval_destroy_v1(DspRmContextEvaluator* eval) {
    delete eval;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_rm_context_eval_configure_v1(
    DspRmContextEvaluator* eval,
    const DspRmContextConfig* cfg
) {
    if (!eval || !cfg) return DSP_ERR_INVALID_ARG;
    if (cfg->struct_version != 0u && cfg->struct_version != DSP_RM_CONTEXT_ABI_VERSION) {
        return DSP_ERR_INVALID_ARG;
    }
    if (cfg->mode != DSP_RM_CTX_MODE_OFF && cfg->mode != DSP_RM_CTX_MODE_MONITOR) {
        return DSP_ERR_INVALID_ARG;
    }
    eval->impl.configure(*cfg);
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_rm_context_eval_process_v1(
    DspRmContextEvaluator* eval,
    const DspRmContextObservation* obs,
    DspRmContextResult* out_result
) {
    if (!eval || !obs || !out_result) return DSP_ERR_INVALID_ARG;
    eval->impl.process(*obs, *out_result);
    return DSP_OK;
}

DSPCORE_API int32_t DSPCORE_CALL dsp_rm_context_eval_reset_v1(DspRmContextEvaluator* eval) {
    if (!eval) return DSP_ERR_INVALID_ARG;
    eval->impl.reset();
    return DSP_OK;
}

} /* extern "C" */
