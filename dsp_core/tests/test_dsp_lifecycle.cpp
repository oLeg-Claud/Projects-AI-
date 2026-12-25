#include <atomic>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <functional>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include "../include/dsp_core_api.h"
#include "../src/uso_source.hpp"

namespace dsp {
std::function<std::unique_ptr<IUsoSource>(const DspConfig&)>& test_source_factory();
std::atomic<int32_t>& test_sync_op_timeout_ms();
} // namespace dsp

static int g_failures = 0;

#define CHECK(cond)                                                                           \
    do {                                                                                      \
        if (!(cond)) {                                                                        \
            std::fprintf(stderr, "FAIL [%s:%d]: %s\n", __FILE__, __LINE__, #cond);            \
            ++g_failures;                                                                     \
        }                                                                                     \
    } while (0)

struct Latch {
    std::mutex m;
    std::condition_variable cv;
    bool signaled{false};

    void signal() {
        {
            std::lock_guard<std::mutex> lk(m);
            signaled = true;
        }
        cv.notify_all();
    }

    void reset() {
        std::lock_guard<std::mutex> lk(m);
        signaled = false;
    }

    bool wait_ms(int ms) {
        std::unique_lock<std::mutex> lk(m);
        return cv.wait_for(lk, std::chrono::milliseconds(ms), [&]() { return signaled; });
    }
};

struct MockControl {
    std::atomic<bool> opened{false};
    std::atomic<bool> in_read{false};
    std::atomic<int>  concurrent_source_races{0};
    std::atomic<int>  open_calls{0};
    std::atomic<int>  reconfig_calls{0};
    std::atomic<int>  v2_opts_calls{0};
    std::atomic<int>  recal_calls{0};
    std::atomic<int>  reset_adc_calls{0};
    std::atomic<double> last_reconfig_carrier{0.0};
    std::atomic<int32_t> last_v2_batch_size{-1};
    std::mutex meta_mu;
    std::string last_opened_port;
    int32_t last_opened_source{-1};

    std::atomic<int> fail_is_open_after_reads{0};
    std::atomic<int> read_count{0};
    std::atomic<double> sample_value{100.0};

    bool block_open{false};
    Latch open_entered;
    Latch release_open;

    bool block_read{false};
    std::mutex read_mu;
    std::condition_variable read_cv;
    int read_entered_seq{0};
    int read_allowed_seq{0};

    int wait_read_entered(int target_seq, int timeout_ms) {
        std::unique_lock<std::mutex> lk(read_mu);
        bool ok = read_cv.wait_for(lk, std::chrono::milliseconds(timeout_ms),
            [&]() { return read_entered_seq >= target_seq; });
        return ok ? read_entered_seq : -1;
    }

    void allow_reads_up_to(int target_seq) {
        {
            std::lock_guard<std::mutex> lk(read_mu);
            read_allowed_seq = target_seq;
        }
        read_cv.notify_all();
    }

    bool block_recal{false};
    Latch recal_entered;
    Latch release_recal;
    std::atomic<int32_t> recal_return_code{DSP_OK};
    std::atomic<int32_t> reset_adc_return_code{DSP_OK};
};

class MockUsoSource final : public dsp::IUsoSource {
public:
    explicit MockUsoSource(std::shared_ptr<MockControl> ctrl) : ctrl_(std::move(ctrl)) {}

    int32_t open(const DspConfig& cfg) override {
        ++ctrl_->open_calls;
        {
            std::lock_guard<std::mutex> lk(ctrl_->meta_mu);
            ctrl_->last_opened_port   = cfg.port_or_path;
            ctrl_->last_opened_source = cfg.source_type;
        }
        if (ctrl_->block_open) {
            ctrl_->open_entered.signal();
            (void)ctrl_->release_open.wait_ms(2000);
        }
        cfg_ = cfg;
        open_.store(true);
        ctrl_->opened.store(true);
        return DSP_OK;
    }

    void close() override {
        open_.store(false);
        ctrl_->opened.store(false);
    }

    bool is_open() const override {
        int limit = ctrl_->fail_is_open_after_reads.load();
        if (limit > 0 && ctrl_->read_count.load() >= limit) return false;
        return open_.load();
    }

    int32_t read_samples(double* out_samples, int32_t max_samples, int32_t* out_overflow) override {
        if (out_overflow) *out_overflow = 0;
        ctrl_->in_read.store(true);
        if (ctrl_->block_read) {
            std::unique_lock<std::mutex> lk(ctrl_->read_mu);
            const int my_seq = ++ctrl_->read_entered_seq;
            ctrl_->read_cv.notify_all();
            ctrl_->read_cv.wait_for(lk, std::chrono::milliseconds(2000),
                [&]() { return !ctrl_->block_read || ctrl_->read_allowed_seq >= my_seq; });
        }
        const int n = std::min<int32_t>(max_samples, 16);
        const double v = ctrl_->sample_value.load();
        for (int i = 0; i < n; ++i) out_samples[i] = v;
        ++ctrl_->read_count;
        ctrl_->in_read.store(false);
        return n;
    }

    int32_t set_gain(int32_t) override {
        if (ctrl_->in_read.load()) ++ctrl_->concurrent_source_races;
        return DSP_OK;
    }

    int32_t set_corrector(bool) override {
        if (ctrl_->in_read.load()) ++ctrl_->concurrent_source_races;
        return DSP_OK;
    }

    int32_t reconfigure(const DspConfig& cfg) override {
        if (ctrl_->in_read.load()) ++ctrl_->concurrent_source_races;
        ++ctrl_->reconfig_calls;
        ctrl_->last_reconfig_carrier.store(cfg.carrier_freq_hz);
        cfg_ = cfg;
        return DSP_OK;
    }

    double effective_sample_rate_hz() const override { return 400.0; }
    bool mcu_lpf_active() const override { return false; }
    bool mcu_hpf_active() const override { return false; }

    void set_v2_options(const DspUsoV2Options& opts) override {
        if (ctrl_->in_read.load()) ++ctrl_->concurrent_source_races;
        ++ctrl_->v2_opts_calls;
        ctrl_->last_v2_batch_size.store(opts.batch_size);
    }

    void get_runtime_info(DspUsoRuntimeInfo& out) const override {
        std::memset(&out, 0, sizeof(out));
        out.protocol_version = 2;
        out.active_sample_rate_hz = 400.0;
        out.hw_sample_rate_hz = 400.0;
    }

    int32_t recalibrate() override {
        ++ctrl_->recal_calls;
        if (ctrl_->block_recal) {
            ctrl_->recal_entered.signal();
            (void)ctrl_->release_recal.wait_ms(2000);
        }
        return ctrl_->recal_return_code.load();
    }

    int32_t reset_adc() override {
        ++ctrl_->reset_adc_calls;
        return ctrl_->reset_adc_return_code.load();
    }

private:
    std::shared_ptr<MockControl> ctrl_;
    DspConfig cfg_{};
    std::atomic<bool> open_{false};
};

struct SignalCapture {
    std::mutex m;
    std::vector<double> seen_values;
};

static void DSPCORE_CALL capture_on_signal(const DspSignalBlock* blk, void* user_data) {
    auto* cap = static_cast<SignalCapture*>(user_data);
    if (!cap || !blk || !blk->raw_samples || blk->sample_count <= 0) return;
    std::lock_guard<std::mutex> lk(cap->m);
    cap->seen_values.push_back(blk->raw_samples[0]);
}

static bool wait_until(std::function<bool()> pred, int timeout_ms) {
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(timeout_ms);
    while (std::chrono::steady_clock::now() < deadline) {
        if (pred()) return true;
        std::this_thread::sleep_for(std::chrono::milliseconds(5));
    }
    return pred();
}

/* 1. DSP-01: Worker error exit clears running, and restarting same handle without dsp_stop() joins cleanly */
static void test_worker_spontaneous_exit_and_restart_same_handle() {
    auto ctrl1 = std::make_shared<MockControl>();
    ctrl1->fail_is_open_after_reads.store(2);
    auto ctrl2 = std::make_shared<MockControl>();
    int launch = 0;

    dsp::test_source_factory() = [&](const DspConfig&) -> std::unique_ptr<dsp::IUsoSource> {
        return std::make_unique<MockUsoSource>(launch++ == 0 ? ctrl1 : ctrl2);
    };

    DspConfig cfg{};
    dsp_config_default(&cfg);
    cfg.source_type = DSP_SRC_LEGACY_SERIAL;
    DspEngine* eng = dsp_create(&cfg, nullptr);
    CHECK(eng != nullptr);

    CHECK(dsp_start(eng) == DSP_OK);
    CHECK(wait_until([&]() { return dsp_is_running(eng) == 0; }, 1000));
    CHECK(ctrl1->read_count.load() >= 2);

    /* Restart same handle WITHOUT calling dsp_stop(): must NOT std::terminate() */
    CHECK(dsp_start(eng) == DSP_OK);
    CHECK(wait_until([&]() { return ctrl2->read_count.load() >= 2; }, 1000));
    CHECK(dsp_is_running(eng) == 1);

    dsp_stop(eng);
    CHECK(dsp_is_running(eng) == 0);
    dsp_destroy(eng);
    dsp::test_source_factory() = nullptr;
    std::printf("[PASS] test_worker_spontaneous_exit_and_restart_same_handle\n");
}

/* 2. DSP-01: dsp_stop() must not allow concurrent configure/set_v2_options to touch live source while reading */
static void test_stop_vs_configure_no_concurrent_source_access() {
    auto ctrl = std::make_shared<MockControl>();
    ctrl->block_read = true;

    dsp::test_source_factory() = [&](const DspConfig&) -> std::unique_ptr<dsp::IUsoSource> {
        return std::make_unique<MockUsoSource>(ctrl);
    };

    DspConfig cfg{};
    dsp_config_default(&cfg);
    DspEngine* eng = dsp_create(&cfg, nullptr);
    CHECK(dsp_start(eng) == DSP_OK);
    CHECK(ctrl->wait_read_entered(1, 1000) >= 1);

    std::thread stopper([&]() { dsp_stop(eng); });
    std::this_thread::sleep_for(std::chrono::milliseconds(20));

    /* Worker is STILL inside read_samples(); mutating gain/v2_opts must queue, never touch live source */
    DspConfig cfg2 = cfg;
    cfg2.gain_index = 3;
    cfg2.corrector_enabled = 0;
    CHECK(dsp_configure(eng, &cfg2) == DSP_OK);
    DspUsoV2Options v2{};
    dsp_uso_v2_options_default(&v2);
    v2.batch_size = 7;
    CHECK(dsp_set_uso_v2_options(eng, &v2) == DSP_OK);

    ctrl->allow_reads_up_to(10);
    stopper.join();

    CHECK(ctrl->concurrent_source_races.load() == 0);
    CHECK(dsp_is_running(eng) == 0);
    dsp_destroy(eng);
    dsp::test_source_factory() = nullptr;
    std::printf("[PASS] test_stop_vs_configure_no_concurrent_source_access\n");
}

/* 3. DSP-01/04: configure/v2_opts arriving during blocking open() must be reconciled, not wiped */
static void test_configure_during_blocking_open_is_reconciled() {
    auto ctrl = std::make_shared<MockControl>();
    ctrl->block_open = true;

    dsp::test_source_factory() = [&](const DspConfig&) -> std::unique_ptr<dsp::IUsoSource> {
        return std::make_unique<MockUsoSource>(ctrl);
    };

    DspConfig cfg{};
    dsp_config_default(&cfg);
    cfg.carrier_freq_hz = 5.0;
    DspEngine* eng = dsp_create(&cfg, nullptr);

    std::atomic<int32_t> start_rc{-99};
    std::thread starter([&]() { start_rc.store(dsp_start(eng)); });
    CHECK(ctrl->open_entered.wait_ms(1000));

    DspConfig cfg2 = cfg;
    cfg2.carrier_freq_hz = 10.0;
    CHECK(dsp_configure(eng, &cfg2) == DSP_OK);
    DspUsoV2Options v2{};
    dsp_uso_v2_options_default(&v2);
    v2.batch_size = 6;
    CHECK(dsp_set_uso_v2_options(eng, &v2) == DSP_OK);

    ctrl->release_open.signal();
    starter.join();
    CHECK(start_rc.load() == DSP_OK);

    CHECK(wait_until([&]() { return ctrl->reconfig_calls.load() >= 1; }, 1000));
    CHECK(std::fabs(ctrl->last_reconfig_carrier.load() - 10.0) < 1e-6);
    CHECK(ctrl->last_v2_batch_size.load() == 6);

    dsp_stop(eng);
    dsp_destroy(eng);
    dsp::test_source_factory() = nullptr;
    std::printf("[PASS] test_configure_during_blocking_open_is_reconciled\n");
}

/* 4. DSP-02: Late ACK from timed-out recalibrate must never satisfy a subsequent reset_adc call */
static void test_sync_op_late_ack_and_concurrent_step_h() {
    auto ctrl = std::make_shared<MockControl>();
    ctrl->block_recal = true;
    ctrl->recal_return_code.store(DSP_ERR_OVERFLOW); /* Distinct sentinel (-6) */
    ctrl->reset_adc_return_code.store(DSP_OK);

    dsp::test_sync_op_timeout_ms().store(80);
    dsp::test_source_factory() = [&](const DspConfig&) -> std::unique_ptr<dsp::IUsoSource> {
        return std::make_unique<MockUsoSource>(ctrl);
    };

    DspConfig cfg{};
    dsp_config_default(&cfg);
    DspEngine* eng = dsp_create(&cfg, nullptr);
    CHECK(dsp_start(eng) == DSP_OK);

    /* Concurrent dsp_get_step_h readers while worker streams */
    std::atomic<bool> stop_readers{false};
    std::thread reader([&]() {
        while (!stop_readers.load()) {
            double h = dsp_get_step_h(eng);
            CHECK(std::isfinite(h) && h > 0.0);
        }
    });

    /* Op 1: recalibrate times out while worker is still blocked inside recalibrate() */
    int32_t rc1 = dsp_uso_recalibrate(eng);
    CHECK(rc1 == DSP_ERR_PORT_OPEN);
    CHECK(ctrl->recal_entered.wait_ms(1000));

    /* Op 2: launch reset_adc, then release delayed Op 1 -> Op 2 must NOT receive Op 1's sentinel (-6) */
    std::atomic<int32_t> rc2{-99};
    std::thread op2([&]() { rc2.store(dsp_uso_reset_adc(eng)); });
    std::this_thread::sleep_for(std::chrono::milliseconds(25));
    ctrl->release_recal.signal();
    op2.join();

    CHECK(rc2.load() == DSP_OK);
    CHECK(ctrl->recal_calls.load() == 1);
    CHECK(ctrl->reset_adc_calls.load() == 1);

    stop_readers.store(true);
    reader.join();

    dsp_stop(eng);
    dsp_destroy(eng);
    dsp::test_sync_op_timeout_ms().store(0);
    dsp::test_source_factory() = nullptr;
    std::printf("[PASS] test_sync_op_late_ack_and_concurrent_step_h\n");
}

/* 5. DSP-04: In-flight chunk dropped on format, ncod, corrector, and PC-filter changes */
static void test_inflight_chunk_dropped_on_all_config_mutations() {
    auto ctrl = std::make_shared<MockControl>();
    ctrl->block_read = true;
    ctrl->sample_value.store(77777.0);

    dsp::test_source_factory() = [&](const DspConfig&) -> std::unique_ptr<dsp::IUsoSource> {
        return std::make_unique<MockUsoSource>(ctrl);
    };

    SignalCapture cap;
    DspCallbacks cbs{};
    cbs.on_signal = capture_on_signal;
    cbs.user_data = &cap;

    DspConfig cfg{};
    dsp_config_default(&cfg);
    cfg.format_id = DSP_FMT_STD_RETR;
    DspEngine* eng = dsp_create(&cfg, &cbs);
    CHECK(dsp_start(eng) == DSP_OK);

    int seq = 0;
    auto run_mutation_case = [&](std::function<void()> mutate) {
        ++seq;
        CHECK(ctrl->wait_read_entered(seq, 1000) >= seq);
        mutate();
        /* Release ONLY this single in-flight read; worker will pause on seq+1 */
        ctrl->allow_reads_up_to(seq);
        CHECK(ctrl->wait_read_entered(seq + 1, 1000) >= seq + 1);
    };

    /* 1. Format change mid-read */
    run_mutation_case([&]() {
        cfg.format_id = DSP_FMT_STD;
        CHECK(dsp_configure(eng, &cfg) == DSP_OK);
    });
    /* 2. Ncod change mid-read */
    run_mutation_case([&]() {
        cfg.ncod = 1;
        CHECK(dsp_configure(eng, &cfg) == DSP_OK);
    });
    /* 3. Corrector toggle mid-read */
    run_mutation_case([&]() {
        cfg.corrector_enabled = 0;
        CHECK(dsp_configure(eng, &cfg) == DSP_OK);
    });
    /* 4. PC filter mode change mid-read */
    run_mutation_case([&]() {
        CHECK(dsp_set_pc_filter_mode(eng, 1) == DSP_OK);
    });

    /* None of the 4 stale 77777.0 chunks may have reached on_signal */
    {
        std::lock_guard<std::mutex> lk(cap.m);
        for (double v : cap.seen_values) {
            CHECK(std::fabs(v - 77777.0) > 1.0);
        }
    }

    /* Now emit a clean post-reconfig chunk 12345.0 with no mutation -> MUST reach on_signal */
    ctrl->sample_value.store(12345.0);
    {
        std::lock_guard<std::mutex> lk(ctrl->read_mu);
        ctrl->block_read = false;
        ctrl->read_allowed_seq = 100000;
    }
    ctrl->read_cv.notify_all();
    CHECK(wait_until([&]() {
        std::lock_guard<std::mutex> lk(cap.m);
        for (double v : cap.seen_values) {
            if (std::fabs(v - 12345.0) < 1e-6) return true;
        }
        return false;
    }, 1000));

    dsp_stop(eng);
    dsp_destroy(eng);
    dsp::test_source_factory() = nullptr;
    std::printf("[PASS] test_inflight_chunk_dropped_on_all_config_mutations\n");
}

/* 6. DSP-08: NewAdc32StreamAssembler preserves 1..3 byte partial reads and overflow markers */
static void test_new_adc32_stream_assembler_short_reads() {
    dsp::NewAdc32StreamAssembler asm32;
    const int32_t expected[4] = { 0x12345678, -123456, INT32_MAX, INT32_MIN };
    uint8_t wire[16]{};
    for (int i = 0; i < 4; ++i) {
        const uint32_t u = static_cast<uint32_t>(expected[i]);
        wire[i * 4 + 0] = static_cast<uint8_t>(u & 0xFFu);
        wire[i * 4 + 1] = static_cast<uint8_t>((u >> 8) & 0xFFu);
        wire[i * 4 + 2] = static_cast<uint8_t>((u >> 16) & 0xFFu);
        wire[i * 4 + 3] = static_cast<uint8_t>((u >> 24) & 0xFFu);
    }

    /* Fragment into 1, 2, 3, 1, 3, 2, 3, 1 byte chunks (sum = 16) */
    const size_t chunks[] = { 1, 2, 3, 1, 3, 2, 3, 1 };
    std::vector<double> out;
    std::vector<int32_t> ovfs;
    size_t pos = 0;
    for (size_t sz : chunks) {
        double buf[4]{};
        int32_t ovf = 0;
        int32_t got = asm32.feed(wire + pos, sz, buf, 4, &ovf);
        for (int32_t k = 0; k < got; ++k) {
            out.push_back(buf[k]);
            ovfs.push_back(ovf);
        }
        pos += sz;
    }

    CHECK(asm32.buffered_bytes() == 0);
    CHECK(out.size() == 4);
    if (out.size() == 4) {
        CHECK(static_cast<int32_t>(out[0]) == expected[0] && ovfs[0] == 0);
        CHECK(static_cast<int32_t>(out[1]) == expected[1] && ovfs[1] == 0);
        CHECK(static_cast<int32_t>(out[2]) == expected[2] && ovfs[2] == 1);
        CHECK(static_cast<int32_t>(out[3]) == expected[3] && ovfs[3] == 1);
    }
    std::printf("[PASS] test_new_adc32_stream_assembler_short_reads\n");
}

/* 7. DSP-04/07: Mid-session filter transition resets DspEngine and SpAccumulator in lockstep
 * (no coordinate desync on Assisted SP after long pre-transition stream, and clean segment break). */
static void test_filter_switch_mid_long_stream_keeps_sp_coordinates_synced() {
    const std::string path = std::string(DSP_TEST_FIXTURES) + "/ads1282_500hz_f13_16hz_lowpwr.i32";
    std::ifstream ifs(path, std::ios::binary);
    CHECK(ifs.good());
    ifs.seekg(0, std::ios::end);
    const auto bytes = ifs.tellg();
    ifs.seekg(0, std::ios::beg);
    std::vector<int32_t> raw(static_cast<size_t>(bytes) / sizeof(int32_t));
    ifs.read(reinterpret_cast<char*>(raw.data()), static_cast<std::streamsize>(raw.size() * sizeof(int32_t)));
    CHECK(raw.size() > 60000);

    std::vector<double> samples(raw.size());
    for (size_t i = 0; i < raw.size(); ++i) samples[i] = static_cast<double>(raw[i]);

    struct RecCapture {
        std::vector<int64_t> segments;
        std::vector<DspFrameData> frames;
        std::mutex m;
    } cap;

    DspCallbacks cbs{};
    cbs.user_data = &cap;
    cbs.on_signal = [](const DspSignalBlock*, void* ud) {
        auto* c = static_cast<RecCapture*>(ud);
        const DspHistoryBlock* hb = dsp_history_block_v1();
        if (c && hb) {
            std::lock_guard<std::mutex> lk(c->m);
            if (c->segments.empty() || c->segments.back() != hb->segment) {
                c->segments.push_back(hb->segment);
            }
        }
    };
    cbs.on_frame = [](const DspFrameData* fr, void* ud) {
        auto* c = static_cast<RecCapture*>(ud);
        if (c && fr) {
            std::lock_guard<std::mutex> lk(c->m);
            c->frames.push_back(*fr);
        }
    };

    DspConfig cfg{};
    dsp_config_default(&cfg);
    cfg.source_type = DSP_SRC_LEGACY_SERIAL;
    cfg.sample_rate_hz = 500.0;
    cfg.carrier_freq_hz = 16.0;
    cfg.format_id = DSP_FMT_STD_RETR;
    cfg.ncod = 0;
    cfg.corrector_enabled = 0;
    cfg.dcp_threshold = 55;

    DspEngine* eng = dsp_create(&cfg, &cbs);
    CHECK(eng != nullptr);
    CHECK(dsp_set_pc_filter_mode(eng, 1) == DSP_OK);

    /* Push 10,000 samples (20 s @ 500 Hz) BEFORE toggling HPF/corrector so total_input_samples >> 0 */
    for (size_t pos = 0; pos < 10000; pos += 250) {
        CHECK(dsp_push_samples(eng, samples.data() + pos, 250, 0) == DSP_OK);
    }
    int64_t seg_before = 0;
    {
        std::lock_guard<std::mutex> lk(cap.m);
        CHECK(!cap.segments.empty());
        seg_before = cap.segments.back();
    }

    /* Toggle corrector (HPF) mid-session -> MUST increment segment and reset engine + SpAccumulator together */
    cfg.corrector_enabled = 1;
    CHECK(dsp_configure(eng, &cfg) == DSP_OK);

    /* Now stream full weak Assisted-SP recording AFTER the filter transition */
    for (size_t pos = 0; pos < samples.size(); pos += 500) {
        int32_t n = static_cast<int32_t>(std::min<size_t>(500, samples.size() - pos));
        CHECK(dsp_push_samples(eng, samples.data() + pos, n, 0) == DSP_OK);
    }

    DspSpSearchStatus st{};
    CHECK(dsp_get_sp_search_status(eng, &st) == DSP_OK);
    {
        std::lock_guard<std::mutex> lk(cap.m);
        CHECK(cap.segments.size() >= 2);
        CHECK(cap.segments.back() > seg_before);
        /* Assisted SP MUST still acquire and decode frames accurately (no coordinate offset error!) */
        CHECK(cap.frames.size() >= 1);
    }
    CHECK(st.state == DSP_SP_TRACKING);

    dsp_destroy(eng);
    std::printf("[PASS] test_filter_switch_mid_long_stream_keeps_sp_coordinates_synced (frames=%zu)\n", cap.frames.size());
}

/* 8. DSP-04: Reject live source_type / port changes while running, and reconfigure on uso_bit_mode change */
static void test_live_source_port_change_rejected_and_bit_mode_reconfigured() {
    auto ctrl = std::make_shared<MockControl>();
    dsp::test_source_factory() = [&](const DspConfig&) -> std::unique_ptr<dsp::IUsoSource> {
        return std::make_unique<MockUsoSource>(ctrl);
    };

    DspConfig cfg{};
    dsp_config_default(&cfg);
    cfg.source_type = DSP_SRC_LEGACY_SERIAL;
    std::snprintf(cfg.port_or_path, sizeof(cfg.port_or_path), "COM3");
    cfg.uso_bit_mode = 32;

    DspEngine* eng = dsp_create(&cfg, nullptr);
    CHECK(dsp_start(eng) == DSP_OK);
    CHECK(wait_until([&]() { return ctrl->read_count.load() >= 1; }, 1000));

    /* Changing source_type while running must fail cleanly with DSP_ERR_ALREADY_RUNNING */
    DspConfig bad_src = cfg;
    bad_src.source_type = DSP_SRC_NEW_ADC32;
    CHECK(dsp_configure(eng, &bad_src) == DSP_ERR_ALREADY_RUNNING);

    /* Changing port_or_path while running must fail cleanly with DSP_ERR_ALREADY_RUNNING */
    DspConfig bad_port = cfg;
    std::snprintf(bad_port.port_or_path, sizeof(bad_port.port_or_path), "COM9");
    CHECK(dsp_configure(eng, &bad_port) == DSP_ERR_ALREADY_RUNNING);

    /* Changing uso_bit_mode on Legacy Serial must succeed and queue hardware reconfigure */
    DspConfig bit24 = cfg;
    bit24.uso_bit_mode = 24;
    CHECK(dsp_configure(eng, &bit24) == DSP_OK);
    CHECK(wait_until([&]() { return ctrl->reconfig_calls.load() >= 1; }, 1000));

    dsp_stop(eng);
    /* After stop, switching source_type and port succeeds */
    CHECK(dsp_configure(eng, &bad_port) == DSP_OK);
    CHECK(dsp_configure(eng, &bad_src) == DSP_OK);

    dsp_destroy(eng);
    dsp::test_source_factory() = nullptr;
    std::printf("[PASS] test_live_source_port_change_rejected_and_bit_mode_reconfigured\n");
}

/* 9. DSP-04: Reject port_or_path and source_type changes while dsp_start() is blocked inside src->open() */
static void test_opening_transport_change_rejected_without_mutating_cfg() {
    auto ctrl = std::make_shared<MockControl>();
    ctrl->block_open = true;
    dsp::test_source_factory() = [&](const DspConfig&) -> std::unique_ptr<dsp::IUsoSource> {
        return std::make_unique<MockUsoSource>(ctrl);
    };

    DspConfig cfg{};
    dsp_config_default(&cfg);
    cfg.source_type = DSP_SRC_LEGACY_SERIAL;
    std::snprintf(cfg.port_or_path, sizeof(cfg.port_or_path), "MOCK_PORT_A");

    DspEngine* eng = dsp_create(&cfg, nullptr);
    int32_t start_rc = DSP_ERR_INVALID_ARG;
    std::thread starter([&]() { start_rc = dsp_start(eng); });

    CHECK(ctrl->open_entered.wait_ms(1000));

    /* Attempt to switch port_or_path while blocked inside src->open() -> MUST fail without mutating cfg */
    DspConfig port_b = cfg;
    std::snprintf(port_b.port_or_path, sizeof(port_b.port_or_path), "MOCK_PORT_B");
    CHECK(dsp_configure(eng, &port_b) == DSP_ERR_ALREADY_RUNNING);

    /* Attempt to switch source_type while blocked inside src->open() -> MUST fail without mutating cfg */
    DspConfig src_adc32 = cfg;
    src_adc32.source_type = DSP_SRC_NEW_ADC32;
    CHECK(dsp_configure(eng, &src_adc32) == DSP_ERR_ALREADY_RUNNING);

    ctrl->release_open.signal();
    starter.join();
    CHECK(start_rc == DSP_OK);
    CHECK(wait_until([&]() { return ctrl->read_count.load() >= 1; }, 1000));
    CHECK(ctrl->reconfig_calls.load() == 0);
    {
        std::lock_guard<std::mutex> lk(ctrl->meta_mu);
        CHECK(ctrl->last_opened_port == "MOCK_PORT_A");
        CHECK(ctrl->last_opened_source == DSP_SRC_LEGACY_SERIAL);
    }

    /* Stop and restart WITHOUT calling dsp_configure: proves engine->cfg itself was never mutated */
    dsp_stop(eng);
    ctrl->block_open = false;
    {
        std::lock_guard<std::mutex> lk(ctrl->meta_mu);
        ctrl->last_opened_port.clear();
        ctrl->last_opened_source = -1;
    }
    CHECK(dsp_start(eng) == DSP_OK);
    {
        std::lock_guard<std::mutex> lk(ctrl->meta_mu);
        CHECK(ctrl->last_opened_port == "MOCK_PORT_A");
        CHECK(ctrl->last_opened_source == DSP_SRC_LEGACY_SERIAL);
    }

    dsp_stop(eng);
    dsp_destroy(eng);
    dsp::test_source_factory() = nullptr;
    std::printf("[PASS] test_opening_transport_change_rejected_without_mutating_cfg\n");
}

int main() {
    test_worker_spontaneous_exit_and_restart_same_handle();
    test_stop_vs_configure_no_concurrent_source_access();
    test_configure_during_blocking_open_is_reconciled();
    test_sync_op_late_ack_and_concurrent_step_h();
    test_inflight_chunk_dropped_on_all_config_mutations();
    test_new_adc32_stream_assembler_short_reads();
    test_filter_switch_mid_long_stream_keeps_sp_coordinates_synced();
    test_live_source_port_change_rejected_and_bit_mode_reconfigured();
    test_opening_transport_change_rejected_without_mutating_cfg();

    if (g_failures > 0) {
        std::fprintf(stderr, "FAILED: %d check(s)\n", g_failures);
        return 1;
    }
    std::printf("=== ALL 9 LIFECYCLE & MOCK TESTS PASSED ===\n");
    return 0;
}
