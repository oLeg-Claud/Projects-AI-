#ifndef DSP_SP_TIMING_MODEL_HPP
#define DSP_SP_TIMING_MODEL_HPP

#include "dsp_internal.hpp"
#include "correlator.hpp"
#include "fir_resampler.hpp"
#include "pc_frontend_filter.hpp"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <random>
#include <vector>

namespace dsp {

/**
 * Exact nominal SP/frame timing model and legacy DELTA period tolerances
 * per SP_SEARCH_SPEC.md §2, §3, and §6.2.
 */
struct SpTimingSpec {
    double  carrier_nominal_hz;
    double  pw;
    double  exact_carrier_hz;
    double  t_half_sec;
    double  t_sp_sec;
    double  t_vec_sec;
    int32_t frame_vectors_n;          /* N = info vectors + pause slots (excluding SP); 37 for Format #13 */
    double  t0_sec;                   /* Nominal SP-to-SP frame period: (128 + 32*N) * t_half */
    int32_t frame_virtual_samples;    /* 1664 + 416*N (17056 for Format #13) */
    int32_t legacy_delta_samples;     /* Legacy DELTA table at 250 Hz (0.004 s/sample) */
    double  delta_t_max_sec;          /* Inherited period bound: abs(T - T0) < delta_t_max_sec */
    double  delta_t_max_virt;         /* Same bound expressed in virtual samples (DLPOLr=13) */
    double  delta_t_max_ppm;          /* Equivalent relative bound in ppm for this format/carrier */
};

inline int32_t sp_legacy_delta_samples(double carrier_freq_hz) {
    if (carrier_freq_hz >= 13.0) return 16;  /* 16 Hz  -> 0.064 s */
    if (carrier_freq_hz >= 8.5)  return 25;  /* 10 Hz  -> 0.100 s */
    if (carrier_freq_hz >= 6.0)  return 35;  /* 7 Hz   -> 0.140 s */
    if (carrier_freq_hz >= 4.2)  return 50;  /* 5 Hz   -> 0.200 s */
    if (carrier_freq_hz >= 3.0)  return 71;  /* 3.6 Hz -> 0.284 s */
    if (carrier_freq_hz >= 2.1)  return 100; /* 2.5 Hz -> 0.400 s */
    return 142;                              /* 1.8 Hz -> 0.568 s */
}

/**
 * Total physical vector intervals N (data + pause slots, excluding SP).
 * Format #13 (DSP_FMT_STD_RETR) is fixed at N = 37 (33 data + 4 single-vector pauses) across all carriers.
 */
inline int32_t sp_format_total_vectors(int32_t format_id, double carrier_freq_hz) {
    const FormatGeometry g = get_format_geometry(format_id);
    if (format_id == DSP_FMT_STD_RETR) {
        return g.base_vectors; /* 37: 4 single-vector pauses */
    }
    const int32_t p = (g.pause_slots > 0) ? get_pause_vectors_per_slot(carrier_freq_hz) : 0;
    const int32_t extra = (g.pause_slots > 0) ? (g.pause_slots * (p - 1)) : 0;
    return g.base_vectors + extra;
}

inline SpTimingSpec compute_sp_timing_spec(int32_t format_id, double carrier_freq_hz) {
    constexpr double kHalfPeriodAtPw1Sec = 201.326592 / 512.0; /* 0.393216 s */
    constexpr double kLegacyDtSec = 0.004;

    SpTimingSpec s{};
    s.carrier_nominal_hz    = carrier_freq_hz;
    s.pw                    = exact_downhole_pw(carrier_freq_hz);
    s.t_half_sec            = kHalfPeriodAtPw1Sec / s.pw;
    s.exact_carrier_hz      = 1.0 / (2.0 * s.t_half_sec);
    s.t_sp_sec              = 128.0 * s.t_half_sec;
    s.t_vec_sec             = 32.0 * s.t_half_sec;
    s.frame_vectors_n       = sp_format_total_vectors(format_id, carrier_freq_hz);
    s.t0_sec                = (128.0 + 32.0 * static_cast<double>(s.frame_vectors_n)) * s.t_half_sec;
    s.frame_virtual_samples = DSP_SYNC_SAMPLES + s.frame_vectors_n * DSP_VEC_SAMPLES;
    s.legacy_delta_samples  = sp_legacy_delta_samples(carrier_freq_hz);
    s.delta_t_max_sec       = static_cast<double>(s.legacy_delta_samples) * kLegacyDtSec;
    const double dt_virt    = s.t_half_sec / static_cast<double>(DSP_DLPOL_R);
    s.delta_t_max_virt      = s.delta_t_max_sec / dt_virt;
    s.delta_t_max_ppm       = (s.t0_sec > 0.0) ? (1e6 * s.delta_t_max_sec / s.t0_sec) : 0.0;
    return s;
}

/**
 * Period grid step guideline from SP_SEARCH_SPEC.md §6.2:
 *   deltaT_grid <= 2 * epsilon / (span_frames - 1)
 */
inline double sp_period_grid_step_sec(double epsilon_sec, int32_t span_frames) {
    const int32_t denom = std::max<int32_t>(1, span_frames - 1);
    return (2.0 * epsilon_sec) / static_cast<double>(denom);
}

inline int32_t sp_period_grid_count(double delta_t_max_sec, double grid_step_sec) {
    if (grid_step_sec <= 1e-12 || delta_t_max_sec <= 0.0) return 1;
    const int32_t half_steps = static_cast<int32_t>(std::ceil(delta_t_max_sec / grid_step_sec));
    return 2 * half_steps + 1;
}

/**
 * Signed normalized cosine similarity between two centered profiles a and b over [-half_w .. +half_w].
 * Preserves sign (polarity +1 or -1) per SP_SEARCH_SPEC.md §5 & §6.2.
 */
inline double sp_profile_signed_cosine(
    const double* a_center,
    const double* b_center,
    int32_t half_w
) {
    double dot = 0.0, ea = 0.0, eb = 0.0;
    for (int32_t u = -half_w; u <= half_w; ++u) {
        const double av = a_center[u];
        const double bv = b_center[u];
        dot += av * bv;
        ea  += av * av;
        eb  += bv * bv;
    }
    const double denom = std::sqrt(ea * eb);
    return (denom > 1e-18) ? (dot / denom) : 0.0;
}

/**
 * Calculated signed Sync Preamble correlation profile (SP_SEARCH_SPEC.md §5).
 * Generated by passing synthetic SP surrounded by diverse adjacent RM(1,4) words
 * and fractional input-sample phases through the actual PC front-end filter +
 * VirtualGridResampler + unrounded SoftCorrelator.
 */
struct SpReferenceProfile {
    static constexpr int32_t kDefaultHalfWidth = 52; /* +/- 4 chips (+/- 2 full carrier cycles) */

    double  sample_rate_hz{250.0};
    double  carrier_freq_hz{16.0};
    int32_t ncod{0};
    bool    pc_filter_enabled{true};
    bool    hpf_enabled{true};
    int32_t half_width{kDefaultHalfWidth};
    size_t  lpf_taps{0};
    double  lpf_group_delay_sec{0.0};

    std::vector<double> mean;    /* length = 2*half_width + 1, centered at index half_width */
    std::vector<double> stddev;  /* spread across adjacent codewords & fractional phases */

    double  peak_value{0.0};
    double  max_side_lobe_abs{0.0};
    int32_t stable_half_width{0};      /* contiguous radius where adjacent-word std <= 0.04 */
    double  epsilon95_virt{0.0};       /* max shift (virt samples) keeping >= 0.95 cosine similarity */
    double  epsilon90_virt{0.0};       /* max shift (virt samples) keeping >= 0.90 cosine similarity */
    double  epsilon95_sec{0.0};
    double  epsilon90_sec{0.0};
};

/**
 * Build calculated SP reference profile for a given (Fs, carrier, ncod, filter mode).
 * Runs purely in memory using exact downhole chip timing and diverse surrounding words.
 */
inline SpReferenceProfile build_sp_reference_profile(
    double sample_rate_hz,
    double carrier_freq_hz,
    int32_t ncod,
    bool pc_filter_enabled = true,
    bool hpf_enabled = true,
    int32_t half_width = SpReferenceProfile::kDefaultHalfWidth,
    int32_t trials = 16
) {
    SpReferenceProfile prof{};
    prof.sample_rate_hz    = sample_rate_hz;
    prof.carrier_freq_hz   = carrier_freq_hz;
    prof.ncod              = (ncod == 1) ? 1 : 0;
    prof.pc_filter_enabled = pc_filter_enabled;
    prof.hpf_enabled       = hpf_enabled;
    prof.half_width        = half_width;

    const int32_t prof_len = 2 * half_width + 1;
    prof.mean.assign(static_cast<size_t>(prof_len), 0.0);
    prof.stddev.assign(static_cast<size_t>(prof_len), 0.0);

    const double step_h = compute_nominal_step_h(sample_rate_hz, carrier_freq_hz, DSP_SRC_LEGACY_SERIAL);
    const double t_half = 0.393216 / exact_downhole_pw(carrier_freq_hz);
    const double dt_virt = t_half / static_cast<double>(DSP_DLPOL_R);

    SoftCorrelator corr;
    corr.set_codebook(prof.ncod);

    PcFrontendFilter fe;
    fe.configure(sample_rate_hz, carrier_freq_hz, pc_filter_enabled, pc_filter_enabled && hpf_enabled);
    prof.lpf_taps = fe.lpf_tap_count();
    prof.lpf_group_delay_sec = fe.lpf_group_delay_sec();

    /* Compute pure template (zero-filter) correlation reference to locate exact center lag cleanly */
    std::vector<double> sum(static_cast<size_t>(prof_len), 0.0);
    std::vector<double> sum_sq(static_cast<size_t>(prof_len), 0.0);

    std::mt19937 rng(0x5A17C0DEu ^ static_cast<uint32_t>(prof.ncod * 131 + static_cast<int>(carrier_freq_hz * 10)));
    std::uniform_int_distribution<int> code_dist(0, 31);

    /* Ensure lead-in settles LPF + HPF completely before SP starts */
    const int32_t lead_vecs = 6;
    const int32_t trail_vecs = 3;
    const int32_t total_virt_src = (lead_vecs + trail_vecs) * DSP_VEC_SAMPLES + DSP_SYNC_SAMPLES;

    auto append_word = [&](std::vector<double>& v, uint8_t code5) {
        const uint32_t word = kGcodes[static_cast<size_t>(prof.ncod)][code5 & 0x0Fu];
        const double inv = (code5 & 0x10u) ? -1.0 : 1.0;
        for (int b = 0; b < 32; ++b) {
            const double val = (((word >> (31 - b)) & 1u) ? 1.0 : -1.0) * inv;
            v.insert(v.end(), DSP_DLPOL_R, val);
        }
    };

    const int32_t num_trials = std::max<int32_t>(4, trials);
    for (int32_t tr = 0; tr < num_trials; ++tr) {
        std::vector<double> virt_src;
        virt_src.reserve(static_cast<size_t>(total_virt_src));
        for (int i = 0; i < lead_vecs; ++i) append_word(virt_src, static_cast<uint8_t>(code_dist(rng)));
        const int32_t sp_virt_start = static_cast<int32_t>(virt_src.size());
        for (int w = 0; w < 4; ++w) {
            const uint32_t word = kGsp[static_cast<size_t>(prof.ncod)][static_cast<size_t>(w)];
            for (int b = 0; b < 32; ++b) {
                const double val = ((word >> (31 - b)) & 1u) ? 1.0 : -1.0;
                virt_src.insert(virt_src.end(), DSP_DLPOL_R, val);
            }
        }
        for (int i = 0; i < trail_vecs; ++i) append_word(virt_src, static_cast<uint8_t>(code_dist(rng)));

        /* Fractional input-sample phase sweep across [0, 1) */
        const double frac_phase = static_cast<double>(tr % 8) / 8.0;
        const size_t n_in = static_cast<size_t>(std::floor((static_cast<double>(virt_src.size() - 2) * step_h) - frac_phase));
        std::vector<double> raw_in(n_in, 0.0);
        for (size_t k = 0; k < n_in; ++k) {
            const double tv = (static_cast<double>(k) + frac_phase) / step_h;
            const size_t i0 = static_cast<size_t>(std::floor(tv));
            const double a = tv - static_cast<double>(i0);
            raw_in[k] = virt_src[i0] + (virt_src[i0 + 1] - virt_src[i0]) * a;
        }

        std::vector<double> filt(n_in, 0.0);
        fe.reset();
        fe.process_block(raw_in.data(), filt.data(), n_in);

        VirtualGridResampler res;
        res.reset(step_h, DSP_SYNC_SAMPLES + 37 * DSP_VEC_SAMPLES);
        std::vector<double> v_out;
        v_out.reserve(virt_src.size() + 64);
        res.push_filtered(filt.data(), filt.size(), v_out);

        /* Locate exact central peak near expected position (accounting for LPF group delay) */
        const int32_t gd_virt = static_cast<int32_t>(std::llround(static_cast<double>(fe.lpf_group_delay_samples()) / step_h));
        const int32_t expected_center = sp_virt_start + gd_virt;
        const int32_t search_lo = std::max<int32_t>(half_width, expected_center - 40);
        const int32_t search_hi = std::min<int32_t>(
            static_cast<int32_t>(v_out.size()) - DSP_SYNC_SAMPLES - half_width - 1,
            expected_center + 40
        );

        int32_t best_lag = expected_center;
        double best_val = -2.0;
        for (int32_t lag = search_lo; lag <= search_hi; ++lag) {
            const double c = corr.correlate_sync_raw_at(v_out.data() + lag);
            if (c > best_val) {
                best_val = c;
                best_lag = lag;
            }
        }

        /* Parabolic sub-sample peak centering avoids +/-0.5 virtual-sample lag jitter on steep flanks */
        double sub_offset = 0.0;
        if (best_lag > search_lo && best_lag < search_hi) {
            const double cm = corr.correlate_sync_raw_at(v_out.data() + best_lag - 1);
            const double c0 = best_val;
            const double cp = corr.correlate_sync_raw_at(v_out.data() + best_lag + 1);
            const double denom = (cm - 2.0 * c0 + cp);
            if (std::fabs(denom) > 1e-12) {
                sub_offset = std::clamp(0.5 * (cm - cp) / denom, -0.5, 0.5);
            }
        }

        const int32_t ext_hw = half_width + 2;
        std::vector<double> local_c(static_cast<size_t>(2 * ext_hw + 1), 0.0);
        for (int32_t u = -ext_hw; u <= ext_hw; ++u) {
            const int32_t lag = best_lag + u;
            if (lag >= 0 && lag + DSP_SYNC_SAMPLES <= static_cast<int32_t>(v_out.size())) {
                local_c[static_cast<size_t>(u + ext_hw)] = corr.correlate_sync_raw_at(v_out.data() + lag);
            }
        }
        for (int32_t u = -half_width; u <= half_width; ++u) {
            const double pos = static_cast<double>(u + ext_hw) + sub_offset;
            const int32_t i0 = static_cast<int32_t>(std::floor(pos));
            const double a = pos - static_cast<double>(i0);
            const double c = local_c[static_cast<size_t>(i0)] * (1.0 - a)
                           + local_c[static_cast<size_t>(i0 + 1)] * a;
            const size_t idx = static_cast<size_t>(u + half_width);
            sum[idx]    += c;
            sum_sq[idx] += c * c;
        }
    }

    const double inv_n = 1.0 / static_cast<double>(num_trials);
    for (int32_t i = 0; i < prof_len; ++i) {
        const double m = sum[static_cast<size_t>(i)] * inv_n;
        const double var = std::max(0.0, sum_sq[static_cast<size_t>(i)] * inv_n - m * m);
        prof.mean[static_cast<size_t>(i)] = m;
        prof.stddev[static_cast<size_t>(i)] = std::sqrt(var);
    }

    prof.peak_value = prof.mean[static_cast<size_t>(half_width)];

    /* Find max sidelobe outside central main lobe (|u| >= DSP_DLPOL_R = 13) */
    double max_sl = 0.0;
    for (int32_t u = -half_width; u <= half_width; ++u) {
        if (std::abs(u) >= DSP_DLPOL_R) {
            max_sl = std::max(max_sl, std::fabs(prof.mean[static_cast<size_t>(u + half_width)]));
        }
    }
    prof.max_side_lobe_abs = max_sl;

    /* Determine stable radius where spread from adjacent words & phase stays <= 0.04 */
    int32_t stable = 0;
    for (int32_t r = 1; r <= half_width; ++r) {
        if (prof.stddev[static_cast<size_t>(half_width - r)] <= 0.04 &&
            prof.stddev[static_cast<size_t>(half_width + r)] <= 0.04) {
            stable = r;
        } else {
            break;
        }
    }
    prof.stable_half_width = stable;

    /* Measure shift tolerance epsilon (in virtual samples) for 0.95 and 0.90 cosine similarity
     * over the standard +/-26 virtual-sample core window (or half_width if smaller). */
    const int32_t eval_hw = std::min<int32_t>(26, half_width - 10);
    auto sim_at_shift = [&](double shift_virt) -> double {
        double dot = 0.0, ea = 0.0, eb = 0.0;
        for (int32_t u = -eval_hw; u <= eval_hw; ++u) {
            const double pos = static_cast<double>(u + half_width) + shift_virt;
            const int32_t i0 = static_cast<int32_t>(std::floor(pos));
            const double frac = pos - static_cast<double>(i0);
            if (i0 < 0 || i0 + 1 >= prof_len) continue;
            const double ref = prof.mean[static_cast<size_t>(u + half_width)];
            const double shifted = prof.mean[static_cast<size_t>(i0)] * (1.0 - frac)
                                 + prof.mean[static_cast<size_t>(i0 + 1)] * frac;
            dot += ref * shifted;
            ea  += ref * ref;
            eb  += shifted * shifted;
        }
        return (ea > 1e-18 && eb > 1e-18) ? (dot / std::sqrt(ea * eb)) : 0.0;
    };

    double eps95 = 0.0, eps90 = 0.0;
    for (int step = 1; step <= 100; ++step) {
        const double d = static_cast<double>(step) * 0.1;
        const double s = sim_at_shift(d);
        if (s >= 0.95) eps95 = d;
        if (s >= 0.90) eps90 = d;
    }
    prof.epsilon95_virt = eps95;
    prof.epsilon90_virt = eps90;
    prof.epsilon95_sec  = eps95 * dt_virt;
    prof.epsilon90_sec  = eps90 * dt_virt;
    return prof;
}

} // namespace dsp

#endif /* DSP_SP_TIMING_MODEL_HPP */
