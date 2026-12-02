#ifndef DSP_AUTO_PGA_HPP
#define DSP_AUTO_PGA_HPP

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <optional>

namespace dsp {

/**
 * Deterministic host-side Auto-PGA controller for USO32 (V2 ADS1262/ADS1282 and Legacy uco32).
 *
 * Design rules:
 *  - Fast step-down (allowed even inside an active telemetry frame):
 *      * Immediate step-down on hardware overflow (bit 0) or peak >= 92% FS.
 *      * Confirmed step-down on peak >= 80% FS sustained for >= 100 ms.
 *  - Safe step-up (ONLY outside an active telemetry frame, i.e. SearchingSync / inter-frame gap):
 *      * Peak stays < 18% FS continuously for >= 4.0 s (after doubling gain, peak < 36% FS).
 *      * Blocked for 12.0 s after any step-down (hold-off cooldown) to prevent hunting.
 *  - Settling blank (350 ms) after session start, gain switch, or stream discontinuity
 *    covers ADS1282 linear-phase FIR (~252 ms at 250 SPS) and ADS1262 Sinc4 settling.
 *  - Paused during .smp playback or diagnostic V2 INPMUX modes (short/temp/AVDD).
 */
class AutoPgaController {
public:
    static constexpr int32_t kMinGain              = 0; /* x1  */
    static constexpr int32_t kMaxGain              = 5; /* x32 */
    static constexpr int32_t kDefaultAutoStartGain = 2; /* x4  */

    static constexpr double kFullScale32        = 2147483648.0; /* 2^31 */
    static constexpr double kFullScale24        = 8388608.0;    /* 2^23 */
    static constexpr double kImmediateDownRatio = 0.92;
    static constexpr double kHighRatio          = 0.80;
    static constexpr double kLowRatio           = 0.18;

    static constexpr double kHighConfirmSec     = 0.10;
    static constexpr double kLowHoldSec         = 4.00;
    static constexpr double kHoldOffAfterDownSec = 12.0;
    static constexpr double kSettlingBlankSec   = 0.35;

    void reset_for_session(bool enabled, int32_t hw_gain, double sample_rate_hz) {
        enabled_        = enabled;
        current_gain_   = std::clamp(hw_gain, kMinGain, kMaxGain);
        sample_clock_   = 0;
        settling_until_ = sec_to_samples(kSettlingBlankSec, sample_rate_hz);
        holdoff_until_  = 0;
        high_samples_   = 0;
        low_samples_    = 0;
    }

    void set_mode(bool enabled, int32_t manual_or_current_gain, double sample_rate_hz) {
        const bool was_enabled = enabled_;
        enabled_ = enabled;
        if (!enabled_) {
            current_gain_ = std::clamp(manual_or_current_gain, kMinGain, kMaxGain);
            high_samples_ = 0;
            low_samples_  = 0;
            return;
        }
        if (!was_enabled) {
            current_gain_   = std::clamp(manual_or_current_gain, kMinGain, kMaxGain);
            settling_until_ = sample_clock_ + sec_to_samples(kSettlingBlankSec, sample_rate_hz);
            holdoff_until_  = sample_clock_;
            high_samples_   = 0;
            low_samples_    = 0;
        }
    }

    void notify_gain_applied(int32_t new_gain, double sample_rate_hz, bool was_step_down) {
        current_gain_   = std::clamp(new_gain, kMinGain, kMaxGain);
        settling_until_ = sample_clock_ + sec_to_samples(kSettlingBlankSec, sample_rate_hz);
        high_samples_   = 0;
        low_samples_    = 0;
        if (was_step_down) {
            holdoff_until_ = sample_clock_ + sec_to_samples(kHoldOffAfterDownSec, sample_rate_hz);
        }
    }

    void notify_discontinuity(double sample_rate_hz) {
        high_samples_   = 0;
        low_samples_    = 0;
        const int64_t blank_end = sample_clock_ + sec_to_samples(kSettlingBlankSec, sample_rate_hz);
        if (blank_end > settling_until_) {
            settling_until_ = blank_end;
        }
    }

    void sync_observed_gain(int32_t hw_gain) {
        if (hw_gain >= kMinGain && hw_gain <= kMaxGain) {
            current_gain_ = hw_gain;
        }
    }

    bool enabled() const { return enabled_; }
    int32_t current_gain() const { return current_gain_; }

    /**
     * Observe a raw ADC sample block and decide if PGA gain should step down or up.
     * Returns target gain index (0..5) when a change is required, or std::nullopt otherwise.
     */
    std::optional<int32_t> observe_block(
        const double* raw_samples,
        int32_t count,
        int32_t overflow_flag,
        int32_t bit_mode,
        double sample_rate_hz,
        bool in_active_frame,
        bool paused
    ) {
        if (!enabled_ || paused || !raw_samples || count <= 0) {
            high_samples_ = 0;
            low_samples_  = 0;
            return std::nullopt;
        }

        sample_clock_ += static_cast<int64_t>(count);

        /* Respect ADC digital filter settling blank (ignore stale samples after gain switch/start). */
        if (sample_clock_ <= settling_until_) {
            high_samples_ = 0;
            low_samples_  = 0;
            return std::nullopt;
        }

        double peak = 0.0;
        for (int32_t i = 0; i < count; ++i) {
            const double a = std::fabs(raw_samples[i]);
            if (std::isfinite(a) && a > peak) {
                peak = a;
            }
        }

        const double fs_counts  = (bit_mode == 24) ? kFullScale24 : kFullScale32;
        const double peak_ratio = peak / fs_counts;
        const bool hw_overflow  = (overflow_flag & 1) != 0;

        /* 1. Fast step-down protection (permitted even during active frame decoding). */
        if (hw_overflow || peak_ratio >= kImmediateDownRatio) {
            low_samples_ = 0;
            if (current_gain_ > kMinGain) {
                return current_gain_ - 1;
            }
            high_samples_ = 0;
            return std::nullopt;
        }

        if (peak_ratio >= kHighRatio) {
            high_samples_ += static_cast<int64_t>(count);
            low_samples_   = 0;
            if (current_gain_ > kMinGain &&
                high_samples_ >= sec_to_samples(kHighConfirmSec, sample_rate_hz)) {
                return current_gain_ - 1;
            }
            return std::nullopt;
        }

        high_samples_ = 0;

        /* 2. Track sustained weak signal; commit step-up ONLY outside active frame & after hold-off. */
        if (peak_ratio < kLowRatio) {
            low_samples_ += static_cast<int64_t>(count);
            if (!in_active_frame &&
                current_gain_ < kMaxGain &&
                sample_clock_ >= holdoff_until_ &&
                low_samples_ >= sec_to_samples(kLowHoldSec, sample_rate_hz)) {
                return current_gain_ + 1;
            }
        } else {
            low_samples_ = 0;
        }

        return std::nullopt;
    }

private:
    static int64_t sec_to_samples(double seconds, double sample_rate_hz) {
        const double fs = (sample_rate_hz > 1.0) ? sample_rate_hz : 250.0;
        return std::max<int64_t>(1, static_cast<int64_t>(std::llround(seconds * fs)));
    }

    bool    enabled_{false};
    int32_t current_gain_{kDefaultAutoStartGain};
    int64_t sample_clock_{0};
    int64_t settling_until_{0};
    int64_t holdoff_until_{0};
    int64_t high_samples_{0};
    int64_t low_samples_{0};
};

} // namespace dsp

#endif /* DSP_AUTO_PGA_HPP */
