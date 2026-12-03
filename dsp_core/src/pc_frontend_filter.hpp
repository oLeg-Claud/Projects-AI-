#ifndef DSP_PC_FRONTEND_FILTER_HPP
#define DSP_PC_FRONTEND_FILTER_HPP

#include "fir_resampler.hpp"
#include "dsp_internal.hpp"

#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <vector>

namespace dsp {

/**
 * PC-side software front-end filter for raw USO32 V2 streams (SP_SEARCH_SPEC.md §1.1):
 *   1. Double-precision 2nd-order Butterworth DC-blocking HPF (fc = 0.1 Hz by default)
 *      with steady-state initial DC lock (zero turn-on step transient).
 *   2. Symmetric odd-length (Type-I linear-phase) Kaiser-windowed sinc FIR carrier LPF
 *      designed dynamically for the exact negotiated Fs (250 / 400 / 500 Hz or arbitrary)
 *      and carrier frequency (16 / 10 / 7 / 5 / 3.6 / 2.5 / 1.8 Hz).
 *      Provides >= 60 dB rejection at 50 / 100 / 150 Hz mains interference while preserving
 *      symmetric BPSK Manchester pulse shape (zero phase distortion, constant group delay).
 */
class PcFrontendFilter {
public:
    static constexpr double kDefaultHpfCutoffHz = 0.1;
    static constexpr double kTargetStopbandDb   = 65.0;
    static constexpr size_t kMinOddTaps         = 15;
    static constexpr size_t kMaxOddTaps         = 1025;

    struct CarrierBandSpec {
        double passband_hz;
        double stopband_hz;
    };

    static CarrierBandSpec carrier_band_for(double carrier_freq_hz) {
        if (carrier_freq_hz >= 13.0) return { 21.0, 41.0 }; /* 16 Hz  (exact 16.276 Hz) */
        if (carrier_freq_hz >= 8.5)  return { 16.0, 32.0 }; /* 10 Hz  (exact 10.173 Hz) */
        if (carrier_freq_hz >= 6.0)  return { 12.0, 24.0 }; /* 7 Hz   (exact  7.193 Hz) */
        if (carrier_freq_hz >= 4.2)  return {  8.5, 17.5 }; /* 5 Hz   (exact  5.086 Hz) */
        if (carrier_freq_hz >= 3.0)  return {  6.0, 12.5 }; /* 3.6 Hz (exact  3.597 Hz) */
        if (carrier_freq_hz >= 2.1)  return {  4.3,  9.3 }; /* 2.5 Hz (exact  2.543 Hz) */
        return                              {  3.1,  6.6 }; /* 1.8 Hz (exact  1.798 Hz) */
    }

    /** Modified Bessel function of the first kind, order 0: I0(x). */
    static double bessel_i0(double x) {
        const double half_x = 0.5 * x;
        double sum = 1.0;
        double term = 1.0;
        for (int k = 1; k <= 64; ++k) {
            const double r = half_x / static_cast<double>(k);
            term *= r * r;
            sum += term;
            if (term <= 1e-15 * sum) break;
        }
        return sum;
    }

    /**
     * Design symmetric Type-I linear-phase Kaiser-windowed sinc FIR low-pass filter.
     * Normalized to exact unity DC gain (sum(taps) == 1.0).
     */
    static std::vector<double> design_carrier_lpf_taps(
        double sample_rate_hz,
        double carrier_freq_hz,
        double stopband_db = kTargetStopbandDb
    ) {
        if (sample_rate_hz <= 10.0) return {};

        const CarrierBandSpec band = carrier_band_for(carrier_freq_hz);
        const double nyquist = 0.5 * sample_rate_hz;

        /* Clamp pass/stop safely below Nyquist if an unusually low manual Fs is used */
        double f_pass = std::min(band.passband_hz, nyquist * 0.72);
        double f_stop = std::min(band.stopband_hz, nyquist * 0.92);
        if (f_stop <= f_pass + 0.5) {
            f_pass = nyquist * 0.45;
            f_stop = nyquist * 0.85;
        }

        const double f_cut = 0.5 * (f_pass + f_stop);
        const double df_hz = std::max(0.5, f_stop - f_pass);
        const double A = std::clamp(stopband_db, 21.0, 90.0);

        /* Kaiser shape parameter beta */
        double beta = 0.0;
        if (A > 50.0) {
            beta = 0.1102 * (A - 8.7);
        } else if (A >= 21.0) {
            beta = 0.5842 * std::pow(A - 21.0, 0.4) + 0.07886 * (A - 21.0);
        }

        /* Required order M (even so N = M + 1 is odd -> integer sample group delay M/2) */
        constexpr double kPi = 3.14159265358979323846;
        const double delta_omega = 2.0 * kPi * df_hz / sample_rate_hz;
        size_t order = static_cast<size_t>(std::ceil((A - 8.0) / (2.285 * delta_omega)));
        if ((order & 1u) != 0u) ++order;
        size_t n = order + 1;
        n = std::clamp(n, kMinOddTaps, kMaxOddTaps);
        if ((n & 1u) == 0u) ++n;

        const double half = 0.5 * static_cast<double>(n - 1);
        const double inv_i0_beta = 1.0 / bessel_i0(beta);
        const double fc_norm = f_cut / sample_rate_hz;

        std::vector<double> taps(n, 0.0);
        double sum = 0.0;
        for (size_t i = 0; i < n; ++i) {
            const double m = static_cast<double>(i) - half;
            double sinc = 0.0;
            if (std::fabs(m) < 1e-12) {
                sinc = 2.0 * fc_norm;
            } else {
                sinc = std::sin(2.0 * kPi * fc_norm * m) / (kPi * m);
            }
            const double ratio = m / half;
            const double arg = std::max(0.0, 1.0 - ratio * ratio);
            const double win = bessel_i0(beta * std::sqrt(arg)) * inv_i0_beta;
            taps[i] = sinc * win;
            sum += taps[i];
        }

        if (std::fabs(sum) > 1e-15) {
            const double inv_sum = 1.0 / sum;
            for (double& t : taps) t *= inv_sum;
        }
        return taps;
    }

    PcFrontendFilter() = default;

    /**
     * Configure filter parameters for the current (Fs, carrier, enable_lpf, enable_hpf).
     * Rebuilds taps/coefficients and resets internal state only when configuration actually changes.
     */
    void configure(
        double sample_rate_hz,
        double carrier_freq_hz,
        bool enable_lpf,
        bool enable_hpf,
        double hpf_cutoff_hz = kDefaultHpfCutoffHz
    ) {
        const double safe_fs = (sample_rate_hz > 10.0) ? sample_rate_hz : 250.0;
        const double safe_hpf = (hpf_cutoff_hz > 1e-4) ? hpf_cutoff_hz : kDefaultHpfCutoffHz;

        const bool fs_changed = (std::fabs(sample_rate_hz_ - safe_fs) > 1e-3);
        const bool carrier_changed = (std::fabs(carrier_freq_hz_ - carrier_freq_hz) > 1e-3);
        const bool lpf_flag_changed = (lpf_enabled_ != enable_lpf);
        const bool hpf_changed = (hpf_enabled_ != enable_hpf) || (std::fabs(hpf_cutoff_hz_ - safe_hpf) > 1e-5);

        sample_rate_hz_  = safe_fs;
        carrier_freq_hz_ = carrier_freq_hz;
        hpf_cutoff_hz_   = safe_hpf;
        lpf_enabled_     = enable_lpf;
        hpf_enabled_     = enable_hpf;

        if (fs_changed || hpf_changed) {
            rebuild_hpf_coeffs();
            reset_hpf_state();
        }
        if (fs_changed || carrier_changed || lpf_flag_changed) {
            if (lpf_enabled_) {
                lpf_taps_ = design_carrier_lpf_taps(sample_rate_hz_, carrier_freq_hz_);
                lpf_.set_coefficients(lpf_taps_);
            } else {
                lpf_taps_.clear();
                lpf_.set_passthrough();
            }
        }
    }

    void set_hpf_enabled(bool enable_hpf) {
        if (hpf_enabled_ == enable_hpf) return;
        hpf_enabled_ = enable_hpf;
        reset_hpf_state();
    }

    void reset() {
        reset_hpf_state();
        lpf_.reset();
    }

    bool lpf_enabled() const { return lpf_enabled_ && !lpf_taps_.empty(); }
    bool hpf_enabled() const { return hpf_enabled_; }
    size_t lpf_tap_count() const { return lpf_.tap_count(); }
    const std::vector<double>& lpf_taps() const { return lpf_taps_; }

    int32_t lpf_group_delay_samples() const {
        const size_t n = lpf_.tap_count();
        return (n > 1) ? static_cast<int32_t>((n - 1) / 2) : 0;
    }

    double lpf_group_delay_sec() const {
        return (sample_rate_hz_ > 1.0)
                   ? (static_cast<double>(lpf_group_delay_samples()) / sample_rate_hz_)
                   : 0.0;
    }

    double process_sample(double x) {
        double v = hpf_enabled_ ? process_hpf_sample(x) : x;
        return lpf_enabled_ ? lpf_.process_sample(v) : v;
    }

    void process_block(const double* in_x, double* out_y, size_t count) {
        if (!in_x || !out_y || count == 0) return;
        if (hpf_enabled_) {
            for (size_t i = 0; i < count; ++i) {
                out_y[i] = process_hpf_sample(in_x[i]);
            }
            if (lpf_enabled_) {
                for (size_t i = 0; i < count; ++i) {
                    out_y[i] = lpf_.process_sample(out_y[i]);
                }
            }
        } else if (lpf_enabled_) {
            lpf_.process_block(in_x, out_y, count);
        } else if (in_x != out_y) {
            std::copy(in_x, in_x + count, out_y);
        }
    }

    /** Process only the DC-blocking HPF stage (used when a custom KIH*.dat FIR replaces the built-in LPF). */
    void process_hpf_only_block(const double* in_x, double* out_y, size_t count) {
        if (!in_x || !out_y || count == 0) return;
        if (hpf_enabled_) {
            for (size_t i = 0; i < count; ++i) {
                out_y[i] = process_hpf_sample(in_x[i]);
            }
        } else if (in_x != out_y) {
            std::copy(in_x, in_x + count, out_y);
        }
    }

private:
    void rebuild_hpf_coeffs() {
        constexpr double kPi = 3.14159265358979323846;
        constexpr double kSqrt2 = 1.41421356237309504880;
        const double fc = std::clamp(hpf_cutoff_hz_, 0.005, sample_rate_hz_ * 0.25);
        const double k = std::tan(kPi * fc / sample_rate_hz_);
        const double k2 = k * k;
        const double norm = 1.0 / (1.0 + kSqrt2 * k + k2);
        hpf_b0_ = norm;
        hpf_b1_ = -2.0 * norm;
        hpf_b2_ = norm;
        hpf_a1_ = 2.0 * (k2 - 1.0) * norm;
        hpf_a2_ = (1.0 - kSqrt2 * k + k2) * norm;
        /* One full 50 Hz mains cycle (5 @ 250 Hz, 8 @ 400 Hz, 10 @ 500 Hz):
         * exact spectral null at 50 / 100 / 150 / 200 Hz so strong mains cannot bias initial DC lock. */
        hpf_prime_len_ = std::max<size_t>(1, static_cast<size_t>(std::llround(sample_rate_hz_ / 50.0)));
    }

    void reset_hpf_state() {
        hpf_s1_ = 0.0;
        hpf_s2_ = 0.0;
        hpf_prime_sum_ = 0.0;
        hpf_prime_count_ = 0;
        hpf_primed_ = false;
    }

    inline double process_hpf_sample(double x) {
        if (!hpf_primed_) {
            hpf_prime_sum_ += x;
            ++hpf_prime_count_;
            if (hpf_prime_count_ < hpf_prime_len_) {
                return 0.0;
            }
            /* Exact steady-state DC fixed point for Direct Form II Transposed (b0 + b1 + b2 == 0)
             * using the 20 ms mains-cancelling mean dc: eliminates initial step transient without
             * locking onto instantaneous 50/100/150 Hz mains phase. */
            const double dc = hpf_prime_sum_ / static_cast<double>(hpf_prime_len_);
            hpf_s1_ = -hpf_b0_ * dc;
            hpf_s2_ =  hpf_b2_ * dc;
            hpf_primed_ = true;
        }
        const double y = hpf_b0_ * x + hpf_s1_;
        hpf_s1_ = hpf_b1_ * x - hpf_a1_ * y + hpf_s2_;
        hpf_s2_ = hpf_b2_ * x - hpf_a2_ * y;
        return y;
    }

    double sample_rate_hz_{0.0};
    double carrier_freq_hz_{0.0};
    double hpf_cutoff_hz_{kDefaultHpfCutoffHz};
    bool   lpf_enabled_{false};
    bool   hpf_enabled_{false};

    /* 2nd-order Butterworth HPF (Direct Form II Transposed, double precision) */
    double hpf_b0_{1.0}, hpf_b1_{0.0}, hpf_b2_{0.0};
    double hpf_a1_{0.0}, hpf_a2_{0.0};
    double hpf_s1_{0.0}, hpf_s2_{0.0};
    double hpf_prime_sum_{0.0};
    size_t hpf_prime_len_{5};
    size_t hpf_prime_count_{0};
    bool   hpf_primed_{false};

    /* Linear-phase Kaiser-windowed FIR LPF */
    std::vector<double> lpf_taps_;
    FirFilter           lpf_;
};

} // namespace dsp

#endif /* DSP_PC_FRONTEND_FILTER_HPP */
