#include "../include/dsp_core_api.h"
#include "../src/dsp_internal.hpp"
#include "../src/correlator.hpp"
#include "../src/fir_resampler.hpp"
#include "../src/pc_frontend_filter.hpp"
#include "../src/sp_timing_model.hpp"

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <random>
#include <string>
#include <vector>

#ifndef DSP_TEST_FIXTURES
#define DSP_TEST_FIXTURES "tests/fixtures"
#endif

namespace {

constexpr double kPi = 3.14159265358979323846;

/* Synthesize clean Format #13 (N=37, 4 single-vector pauses at 1,11,21,30) signal on input Fs grid
 * with exact controllable period error `delta_t_sec` and polarity `phase_sign`. */
struct SynthTrack {
    std::vector<double> signal;
    std::vector<double> sp_true_input_samples; /* Exact start of each SP in input sample index */
    double true_period_sec{0.0};
};

SynthTrack synthesize_format13_track(
    double fs,
    double carrier_hz,
    int32_t ncod,
    int32_t num_frames,
    double delta_t_sec,
    int32_t phase_sign,
    uint32_t seed,
    double lead_sec = 3.0,
    double trail_sec = 2.0
) {
    const auto spec = dsp::compute_sp_timing_spec(DSP_FMT_STD_RETR, carrier_hz);
    const double true_T = spec.t0_sec + delta_t_sec;
    const double scale_t = true_T / spec.t0_sec;
    const double t_half_true = spec.t_half_sec * scale_t;
    const double dt_virt_true = t_half_true / static_cast<double>(DSP_DLPOL_R);
    const double step_h_true = fs * dt_virt_true;

    std::mt19937 rng(seed);
    std::uniform_int_distribution<int> code_dist(0, 31);

    std::vector<double> virt;
    const size_t lead_virt = static_cast<size_t>(std::llround(lead_sec / dt_virt_true));
    const size_t trail_virt = static_cast<size_t>(std::llround(trail_sec / dt_virt_true));
    virt.assign(lead_virt, 0.0);

    const double p = (phase_sign < 0) ? -1.0 : 1.0;
    std::vector<double> sp_virt_starts;

    for (int32_t f = 0; f < num_frames; ++f) {
        sp_virt_starts.push_back(static_cast<double>(virt.size()));
        for (int w = 0; w < 4; ++w) {
            const uint32_t word = dsp::kGsp[static_cast<size_t>(ncod & 1)][static_cast<size_t>(w)];
            for (int b = 0; b < 32; ++b) {
                const double v = (((word >> (31 - b)) & 1u) ? 1.0 : -1.0) * p;
                virt.insert(virt.end(), DSP_DLPOL_R, v);
            }
        }
        for (int vec = 0; vec < 37; ++vec) {
            if (vec == 1 || vec == 11 || vec == 21 || vec == 30) {
                virt.insert(virt.end(), DSP_VEC_SAMPLES, 0.0);
                continue;
            }
            const uint8_t code5 = static_cast<uint8_t>(code_dist(rng));
            const uint32_t word = dsp::kGcodes[static_cast<size_t>(ncod & 1)][code5 & 0x0Fu];
            const double inv = (code5 & 0x10u) ? -1.0 : 1.0;
            for (int b = 0; b < 32; ++b) {
                const double v = (((word >> (31 - b)) & 1u) ? 1.0 : -1.0) * p * inv;
                virt.insert(virt.end(), DSP_DLPOL_R, v);
            }
        }
    }
    virt.insert(virt.end(), trail_virt, 0.0);

    const size_t n_in = static_cast<size_t>(std::floor(static_cast<double>(virt.size() - 1) * step_h_true));
    SynthTrack out{};
    out.true_period_sec = true_T;
    out.signal.resize(n_in, 0.0);
    for (size_t k = 0; k < n_in; ++k) {
        const double tv = static_cast<double>(k) / step_h_true;
        const size_t i0 = static_cast<size_t>(std::floor(tv));
        const double a = tv - static_cast<double>(i0);
        out.signal[k] = virt[i0] + (virt[i0 + 1] - virt[i0]) * a;
    }
    for (double sv : sp_virt_starts) {
        out.sp_true_input_samples.push_back(sv * step_h_true);
    }
    return out;
}

/* Compute dense unrounded correlation trace at step `eval_step` virtual samples */
struct CorrTrace {
    int32_t eval_step{2};
    double  step_h{1.0};
    double  fs{250.0};
    std::vector<double> values; /* values[idx] = corr at virtual sample idx * eval_step */
};

CorrTrace compute_corr_trace(
    const std::vector<double>& input,
    double fs,
    double carrier_hz,
    int32_t ncod,
    bool use_pc_filter,
    bool use_hpf,
    int32_t eval_step = 2
) {
    std::vector<double> filtered(input.size(), 0.0);
    if (use_pc_filter) {
        dsp::PcFrontendFilter fe;
        fe.configure(fs, carrier_hz, true, use_hpf);
        fe.process_block(input.data(), filtered.data(), input.size());
    } else {
        filtered = input;
    }

    const auto spec = dsp::compute_sp_timing_spec(DSP_FMT_STD_RETR, carrier_hz);
    const double step_h = dsp::compute_nominal_step_h(fs, carrier_hz, DSP_SRC_LEGACY_SERIAL);

    dsp::VirtualGridResampler res;
    res.reset(step_h, spec.frame_virtual_samples);
    std::vector<double> virt;
    virt.reserve(static_cast<size_t>(static_cast<double>(filtered.size()) / step_h) + 64);
    res.push_filtered(filtered.data(), filtered.size(), virt);

    dsp::SoftCorrelator corr;
    corr.set_codebook(ncod);

    CorrTrace tr{};
    tr.eval_step = eval_step;
    tr.step_h = step_h;
    tr.fs = fs;
    if (virt.size() <= static_cast<size_t>(DSP_SYNC_SAMPLES)) return tr;

    const size_t max_lag = virt.size() - static_cast<size_t>(DSP_SYNC_SAMPLES);
    const size_t n_pts = max_lag / static_cast<size_t>(eval_step);
    tr.values.resize(n_pts, 0.0);
    for (size_t i = 0; i < n_pts; ++i) {
        tr.values[i] = corr.correlate_sync_raw_at(virt.data() + i * static_cast<size_t>(eval_step));
    }
    return tr;
}

/* Prototype accumulative signed-profile period-sweep evaluator (for Stage 2 benchmark calibration) */
struct AccumSearchResult {
    bool   found{false};
    double tau_virt{0.0};
    double period_sec{0.0};
    double z_score{0.0};
    double profile_cos{0.0};
    double mean_peak{0.0};
    int32_t polarity{1};
};

AccumSearchResult run_accum_period_sweep(
    const CorrTrace& tr,
    const dsp::SpTimingSpec& spec,
    const dsp::SpReferenceProfile& ref,
    int32_t n_frames,
    int32_t profile_half_w_virt = 26
) {
    AccumSearchResult best{};
    const int32_t step = tr.eval_step;
    const int32_t hw_pts = profile_half_w_virt / step;
    const int32_t frame_pts_nom = spec.frame_virtual_samples / step;

    if (static_cast<int32_t>(tr.values.size()) < frame_pts_nom * (n_frames - 1) + 2 * hw_pts + 24) {
        return best;
    }

    /* Subsample reference profile onto `eval_step` grid */
    std::vector<double> ref_sub(static_cast<size_t>(2 * hw_pts + 1), 0.0);
    double ref_norm_sq = 0.0;
    for (int32_t k = -hw_pts; k <= hw_pts; ++k) {
        const double v = ref.mean[static_cast<size_t>(ref.half_width + k * step)];
        ref_sub[static_cast<size_t>(k + hw_pts)] = v;
        ref_norm_sq += v * v;
    }
    const double ref_norm = std::sqrt(ref_norm_sq);
    if (ref_norm < 1e-12) return best;

    /* Precompute 1D matched-filter response m[i] = dot(C[i-hw..i+hw], ref_sub) / ref_norm
     * Since linear accumulation commutes with the linear matched filter:
     *   dot( (1/N) * sum_k C(tau + k*T + u), ref(u) ) == (1/N) * sum_k m(tau + k*T) !
     * This makes exact period-sweep search O(N_frames * N_periods * N_tau) with 1 add per lag! */
    const int32_t n_pts = static_cast<int32_t>(tr.values.size());
    std::vector<double> mf(static_cast<size_t>(n_pts), 0.0);
    for (int32_t i = hw_pts; i < n_pts - hw_pts; ++i) {
        double dot = 0.0;
        for (int32_t k = -hw_pts; k <= hw_pts; ++k) {
            dot += tr.values[static_cast<size_t>(i + k)] * ref_sub[static_cast<size_t>(k + hw_pts)];
        }
        mf[static_cast<size_t>(i)] = dot / ref_norm;
    }

    /* Period grid per SP_SEARCH_SPEC §3 & §6.2: abs(T - T0) < DeltaT_max, step <= 2*eps95/(N-1) */
    const double dt_pt_sec = (static_cast<double>(step) * tr.step_h) / tr.fs;
    const double grid_step_sec = std::max(dt_pt_sec * 0.5, dsp::sp_period_grid_step_sec(ref.epsilon95_sec, n_frames));
    const int32_t half_grid = static_cast<int32_t>(std::floor(spec.delta_t_max_sec / grid_step_sec));

    const int32_t tau_min = hw_pts + 2;
    const int32_t tau_max = std::min(frame_pts_nom + hw_pts + 2, n_pts - hw_pts - 2);

    double best_abs_sum = -1.0;
    double best_signed_sum = 0.0;
    int32_t best_tau_pt = tau_min;
    double best_dt_sec = 0.0;

    std::vector<double> acc_scores(static_cast<size_t>(tau_max - tau_min), 0.0);
    double best_bg_rms = 1.0;

    for (int32_t g = -half_grid; g <= half_grid; ++g) {
        const double dt_sec = static_cast<double>(g) * grid_step_sec;
        const double T_pts = (spec.t0_sec + dt_sec) / dt_pt_sec;
        const int32_t max_valid_tau = std::min(
            tau_max,
            n_pts - hw_pts - 2 - static_cast<int32_t>(std::ceil(static_cast<double>(n_frames - 1) * T_pts))
        );
        if (max_valid_tau <= tau_min + 20) continue;

        double local_best_abs = -1.0;
        double local_best_signed = 0.0;
        int32_t local_best_tau = tau_min;

        for (int32_t tau = tau_min; tau < max_valid_tau; ++tau) {
            double s = 0.0;
            for (int32_t k = 0; k < n_frames; ++k) {
                const int32_t idx = tau + static_cast<int32_t>(std::llround(static_cast<double>(k) * T_pts));
                s += mf[static_cast<size_t>(idx)];
            }
            s /= static_cast<double>(n_frames);
            acc_scores[static_cast<size_t>(tau - tau_min)] = s;
            const double a = std::fabs(s);
            if (a > local_best_abs) {
                local_best_abs = a;
                local_best_signed = s;
                local_best_tau = tau;
            }
        }

        if (local_best_abs > best_abs_sum) {
            best_abs_sum = local_best_abs;
            best_signed_sum = local_best_signed;
            best_tau_pt = local_best_tau;
            best_dt_sec = dt_sec;

            /* Compute background RMS excluding guard band +/- 65 virtual samples around candidate */
            const int32_t guard_pts = std::max<int32_t>(hw_pts * 2, 65 / step);
            double bg_sq = 0.0;
            int32_t bg_cnt = 0;
            for (int32_t tau = tau_min; tau < max_valid_tau; ++tau) {
                if (std::abs(tau - local_best_tau) <= guard_pts) continue;
                const double v = acc_scores[static_cast<size_t>(tau - tau_min)];
                bg_sq += v * v;
                ++bg_cnt;
            }
            best_bg_rms = (bg_cnt > 10) ? std::sqrt(bg_sq / static_cast<double>(bg_cnt)) : 1.0;
        }
    }

    if (best_abs_sum <= 0.0) return best;

    /* Reconstruct full accumulated signed profile A_N(u) at the winning (tau, T) to verify shape cosine */
    const double T_pts = (spec.t0_sec + best_dt_sec) / dt_pt_sec;
    std::vector<double> acc_prof(static_cast<size_t>(2 * hw_pts + 1), 0.0);
    for (int32_t k = 0; k < n_frames; ++k) {
        const int32_t center = best_tau_pt + static_cast<int32_t>(std::llround(static_cast<double>(k) * T_pts));
        for (int32_t u = -hw_pts; u <= hw_pts; ++u) {
            acc_prof[static_cast<size_t>(u + hw_pts)] += tr.values[static_cast<size_t>(center + u)];
        }
    }
    for (double& v : acc_prof) v /= static_cast<double>(n_frames);

    const double cos_sim = dsp::sp_profile_signed_cosine(
        acc_prof.data() + hw_pts,
        ref_sub.data() + hw_pts,
        hw_pts
    );

    best.found       = true;
    best.tau_virt    = static_cast<double>(best_tau_pt * step);
    best.period_sec  = spec.t0_sec + best_dt_sec;
    best.z_score     = (best_bg_rms > 1e-12) ? (best_abs_sum / best_bg_rms) : 0.0;
    best.profile_cos = std::fabs(cos_sim);
    best.mean_peak   = std::fabs(acc_prof[static_cast<size_t>(hw_pts)]);
    best.polarity    = (best_signed_sum >= 0.0) ? 1 : -1;
    return best;
}

int cmd_profiles() {
    std::puts("=== Stage 2: Calculated SP Reference Profiles (Format #13, N=37) ===");
    std::printf("%-5s %-6s %-4s %-10s %-14s %-6s %-6s %-6s %-5s %-11s %-11s %-13s\n",
                "Fs", "Carr", "Ncod", "T0(s)", "dT_max(s/ppm)", "Taps", "Peak", "MaxSL",
                "Stab", "Eps95(v/ms)", "Eps90(v/ms)", "Grid(4/8/16)");
    const double rates[]    = { 250.0, 400.0, 500.0 };
    const double carriers[] = { 16.0, 10.0, 7.0, 5.0, 3.6, 2.5, 1.8 };

    for (double fs : rates) {
        for (double c : carriers) {
            const auto spec = dsp::compute_sp_timing_spec(DSP_FMT_STD_RETR, c);
            for (int ncod = 0; ncod <= 1; ++ncod) {
                const auto prof = dsp::build_sp_reference_profile(fs, c, ncod, true, true, 52, 12);
                const int g4  = dsp::sp_period_grid_count(spec.delta_t_max_sec, dsp::sp_period_grid_step_sec(prof.epsilon95_sec, 4));
                const int g8  = dsp::sp_period_grid_count(spec.delta_t_max_sec, dsp::sp_period_grid_step_sec(prof.epsilon95_sec, 8));
                const int g16 = dsp::sp_period_grid_count(spec.delta_t_max_sec, dsp::sp_period_grid_step_sec(prof.epsilon95_sec, 16));
                std::printf("%-5.0f %-6.1f %-4d %-10.4f %5.3f/%4.0fppm  %-6zu %-6.3f %-6.3f +/-%-2d %4.1f/%5.1f  %4.1f/%5.1f  %3d/%3d/%3d\n",
                            fs, c, ncod, spec.t0_sec, spec.delta_t_max_sec, spec.delta_t_max_ppm,
                            prof.lpf_taps, prof.peak_value, prof.max_side_lobe_abs,
                            prof.stable_half_width,
                            prof.epsilon95_virt, prof.epsilon95_sec * 1000.0,
                            prof.epsilon90_virt, prof.epsilon90_sec * 1000.0,
                            g4, g8, g16);
            }
        }
    }

    /* Cross-check calculated 16 Hz / 400 Hz / ncod=0 profile against live fixture format13_16hz.i32 */
    const std::string fix_path = std::string(DSP_TEST_FIXTURES) + "/format13_16hz.i32";
    std::ifstream in(fix_path, std::ios::binary);
    if (in.good()) {
        std::vector<double> sig;
        int32_t s = 0;
        while (in.read(reinterpret_cast<char*>(&s), sizeof(s))) sig.push_back(static_cast<double>(s));
        const auto spec = dsp::compute_sp_timing_spec(DSP_FMT_STD_RETR, 16.0);
        /* Fixture was recorded on v3.1.0 with MCU LPF already active -> compare with both raw & PC-filtered models */
        const auto ref_pc  = dsp::build_sp_reference_profile(400.0, 16.0, 0, true,  true, 52, 16);
        const auto ref_raw = dsp::build_sp_reference_profile(400.0, 16.0, 0, false, false, 52, 16);
        const auto tr = compute_corr_trace(sig, 400.0, 16.0, 0, false, false, 1);

        std::vector<int32_t> peaks;
        const int32_t n = static_cast<int32_t>(tr.values.size());
        for (int32_t i = 52; i < n - 52; ++i) {
            const double v = std::fabs(tr.values[static_cast<size_t>(i)]);
            if (v >= 0.80) {
                bool is_max = true;
                for (int32_t d = -40; d <= 40; ++d) {
                    if (std::fabs(tr.values[static_cast<size_t>(i + d)]) > v) { is_max = false; break; }
                }
                if (is_max && (peaks.empty() || i - peaks.back() > 4000)) {
                    peaks.push_back(i);
                }
            }
        }

        std::printf("\n=== Fixture Cross-Check: %s (%zu samples @ 400 Hz, Format #13, 16 Hz) ===\n",
                    fix_path.c_str(), sig.size());
        std::printf("Nominal T0 = %.6f s (%d virt samples), DeltaT_max = +/-%.3f s (+/-%.0f ppm)\n",
                    spec.t0_sec, spec.frame_virtual_samples, spec.delta_t_max_sec, spec.delta_t_max_ppm);
        const double dt_virt_sec = tr.step_h / 400.0;
        for (size_t i = 0; i < peaks.size(); ++i) {
            const int32_t p = peaks[i];
            const double val = tr.values[static_cast<size_t>(p)];
            const double cos_pc  = std::fabs(dsp::sp_profile_signed_cosine(
                tr.values.data() + p, ref_pc.mean.data() + ref_pc.half_width, 26));
            const double cos_raw = std::fabs(dsp::sp_profile_signed_cosine(
                tr.values.data() + p, ref_raw.mean.data() + ref_raw.half_width, 26));
            std::printf("  SP #%zu: virt=%d (t=%.4f s), peak=%.4f, cos_vs_PC_model=%.4f, cos_vs_raw_model=%.4f",
                        i + 1, p, static_cast<double>(p) * dt_virt_sec, val, cos_pc, cos_raw);
            if (i > 0) {
                const int32_t dv = p - peaks[i - 1];
                const double T_meas = static_cast<double>(dv) * dt_virt_sec;
                const double err_s = T_meas - spec.t0_sec;
                const double err_ppm = 1e6 * err_s / spec.t0_sec;
                std::printf(" | T_meas=%.6f s (err=%+.4f s / %+.1f ppm)", T_meas, err_s, err_ppm);
            }
            std::puts("");
        }
    }
    return 0;
}

int cmd_snr_sweep() {
    std::puts("=== Stage 2: Honest In-Band SNR Sweep (Format #13, Fast SP vs Signed-Profile Accumulation) ===");
    std::puts("Mixture: x(t) = a*s(t) + b*n(t) + 50Hz_mains (10x noise RMS). SNR measured AFTER identical PC LPF+HPF over SP window.\n");

    struct Scenario {
        const char* name;
        double fs;
        double carrier;
        int32_t ncod;
        double drift_frac; /* fraction of DeltaT_max */
        int32_t polarity;
    };
    const Scenario scenarios[] = {
        { "STM32-Prod 250Hz / 16Hz / drift=0",       250.0, 16.0, 0,  0.00, +1 },
        { "STM32-Proto 400Hz / 16Hz / drift=+0.75dT",400.0, 16.0, 0, +0.75, -1 },
        { "ADS1282 500Hz / 5Hz / drift=-0.75dT",     500.0,  5.0, 1, -0.75, +1 }
    };

    const double snr_grid_db[] = { 3.0, 0.0, -3.0, -6.0, -9.0, -12.0, -15.0 };
    const int32_t n_frames = 16;
    const int32_t trials_per_snr = 4;

    for (const auto& sc : scenarios) {
        const auto spec = dsp::compute_sp_timing_spec(DSP_FMT_STD_RETR, sc.carrier);
        const auto ref  = dsp::build_sp_reference_profile(sc.fs, sc.carrier, sc.ncod, true, true, 52, 12);
        const double delta_t_sec = sc.drift_frac * spec.delta_t_max_sec;

        std::printf("--- Scenario: %s (T0=%.3fs, dT=%+.4fs, pol=%+d) ---\n",
                    sc.name, spec.t0_sec, delta_t_sec, sc.polarity);

        /* First: pure noise baseline (0 signal) to calibrate Z-score & cosine floor */
        double max_noise_fast = 0.0;
        double max_noise_z4 = 0.0, max_noise_z8 = 0.0, max_noise_z16 = 0.0;
        {
            const size_t total_in = static_cast<size_t>(std::ceil((spec.t0_sec * n_frames + spec.t_sp_sec + 6.0) * sc.fs));
            std::vector<double> noise(total_in, 0.0);
            std::mt19937 rng(0xBAD0F00Du);
            std::normal_distribution<double> nd(0.0, 1.0);
            for (size_t i = 0; i < total_in; ++i) {
                const double t = static_cast<double>(i) / sc.fs;
                noise[i] = nd(rng) + 10.0 * std::sin(2.0 * kPi * 50.0 * t);
            }
            const auto tr = compute_corr_trace(noise, sc.fs, sc.carrier, sc.ncod, true, true, 2);
            for (double v : tr.values) max_noise_fast = std::max(max_noise_fast, std::fabs(v));
            max_noise_z4  = run_accum_period_sweep(tr, spec, ref, 4).z_score;
            max_noise_z8  = run_accum_period_sweep(tr, spec, ref, 8).z_score;
            max_noise_z16 = run_accum_period_sweep(tr, spec, ref, 16).z_score;
        }
        std::printf("  Pure-noise max: Fast|C|=%.3f | Accum Z(4)=%.2f, Z(8)=%.2f, Z(16)=%.2f\n",
                    max_noise_fast, max_noise_z4, max_noise_z8, max_noise_z16);

        /* Calibrated detection threshold above pure noise floor (exploratory benchmark threshold) */
        const double z_thresh = 5.5;
        const double cos_thresh = 0.72;

        std::printf("  %-7s | %-10s | %-16s | %-16s | %-16s\n",
                    "SNR(dB)", "Fast(>=55)", "Accum N=4 (Z/ms)", "Accum N=8 (Z/ms)", "Accum N=16 (Z/ms)");

        /* Pre-measure unit signal & unit noise in-band powers after identical PC filter */
        const auto base_track = synthesize_format13_track(
            sc.fs, sc.carrier, sc.ncod, n_frames, delta_t_sec, sc.polarity, 42u, 3.0, spec.t_sp_sec + 4.0);
        std::vector<double> filt_sig(base_track.signal.size(), 0.0);
        {
            dsp::PcFrontendFilter fe;
            fe.configure(sc.fs, sc.carrier, true, true);
            fe.process_block(base_track.signal.data(), filt_sig.data(), base_track.signal.size());
        }
        /* Measure signal power strictly over the 1st settled SP window (frame #1) */
        const size_t sp_i0 = static_cast<size_t>(std::llround(base_track.sp_true_input_samples[1]));
        const size_t sp_len = static_cast<size_t>(std::llround(spec.t_sp_sec * sc.fs));
        double p_sig = 0.0;
        for (size_t i = sp_i0; i < sp_i0 + sp_len && i < filt_sig.size(); ++i) {
            p_sig += filt_sig[i] * filt_sig[i];
        }
        p_sig /= static_cast<double>(sp_len);

        double p_noise_unit = 0.0;
        {
            std::vector<double> unit_n(sp_i0 + sp_len + 200, 0.0);
            std::mt19937 rng(12345u);
            std::normal_distribution<double> nd(0.0, 1.0);
            for (size_t i = 0; i < unit_n.size(); ++i) {
                const double t = static_cast<double>(i) / sc.fs;
                unit_n[i] = nd(rng) + 10.0 * std::sin(2.0 * kPi * 50.0 * t);
            }
            std::vector<double> filt_n(unit_n.size(), 0.0);
            dsp::PcFrontendFilter fe;
            fe.configure(sc.fs, sc.carrier, true, true);
            fe.process_block(unit_n.data(), filt_n.data(), unit_n.size());
            for (size_t i = sp_i0; i < sp_i0 + sp_len; ++i) {
                p_noise_unit += filt_n[i] * filt_n[i];
            }
            p_noise_unit /= static_cast<double>(sp_len);
        }

        const double gd_in = static_cast<double>(ref.lpf_taps > 1 ? (ref.lpf_taps - 1) / 2 : 0);
        const double step_h = dsp::compute_nominal_step_h(sc.fs, sc.carrier, DSP_SRC_LEGACY_SERIAL);
        const double true_tau0_virt = (base_track.sp_true_input_samples[0] + gd_in) / step_h;

        for (double snr_db : snr_grid_db) {
            const double target_ratio = std::pow(10.0, snr_db / 10.0);
            const double b_scale = std::sqrt(p_sig / (p_noise_unit * target_ratio));

            int fast_ok = 0;
            int acc_ok[3] = {0, 0, 0};
            double sum_z[3] = {0.0, 0.0, 0.0};
            double sum_terr_ms[3] = {0.0, 0.0, 0.0};
            const int32_t ns[3] = {4, 8, 16};

            for (int tr_i = 0; tr_i < trials_per_snr; ++tr_i) {
                std::vector<double> mix(base_track.signal.size(), 0.0);
                std::mt19937 rng(1000u + static_cast<uint32_t>(tr_i * 7919) + static_cast<uint32_t>((snr_db + 30.0) * 17));
                std::normal_distribution<double> nd(0.0, 1.0);
                for (size_t i = 0; i < mix.size(); ++i) {
                    const double t = static_cast<double>(i) / sc.fs;
                    mix[i] = base_track.signal[i]
                           + b_scale * (nd(rng) + 10.0 * std::sin(2.0 * kPi * 50.0 * t + 0.5 * tr_i));
                }

                const auto tr = compute_corr_trace(mix, sc.fs, sc.carrier, sc.ncod, true, true, 2);

                /* Check Fast SP on frame #0 (single-frame peak >= 0.55 near ground-truth SP #0) */
                const int32_t c0 = static_cast<int32_t>(std::llround(true_tau0_virt / 2.0));
                double peak0 = 0.0;
                for (int32_t d = -6; d <= 6; ++d) {
                    const int32_t idx = c0 + d;
                    if (idx >= 0 && idx < static_cast<int32_t>(tr.values.size())) {
                        peak0 = std::max(peak0, std::fabs(tr.values[static_cast<size_t>(idx)]));
                    }
                }
                if (peak0 >= 0.55) ++fast_ok;

                /* Check Accumulative Signed-Profile Search for N = 4, 8, 16 */
                for (int m = 0; m < 3; ++m) {
                    const auto res = run_accum_period_sweep(tr, spec, ref, ns[m], 26);
                    const double pos_err_virt = std::fabs(res.tau_virt - true_tau0_virt);
                    const double t_err_ms = std::fabs(res.period_sec - base_track.true_period_sec) * 1000.0;
                    if (res.found && res.z_score >= z_thresh && res.profile_cos >= cos_thresh &&
                        pos_err_virt <= 8.0 && res.polarity == sc.polarity) {
                        ++acc_ok[m];
                        sum_z[m] += res.z_score;
                        sum_terr_ms[m] += t_err_ms;
                    }
                }
            }

            std::printf("  %+6.1f  | %2d/%-2d      |", snr_db, fast_ok, trials_per_snr);
            for (int m = 0; m < 3; ++m) {
                if (acc_ok[m] > 0) {
                    std::printf(" %d/%d (%4.1f/%4.1fms) |",
                                acc_ok[m], trials_per_snr,
                                sum_z[m] / acc_ok[m], sum_terr_ms[m] / acc_ok[m]);
                } else {
                    std::printf(" 0/%d (   — /  —  ) |", trials_per_snr);
                }
            }
            std::puts("");
        }
        std::puts("");
    }
    return 0;
}

int cmd_replay(const char* path, double fs, double carrier_hz, int32_t ncod, bool pc_filter) {
    std::ifstream in(path, std::ios::binary);
    if (!in.good()) {
        std::fprintf(stderr, "Failed to open .i32 file: %s\n", path);
        return 1;
    }
    std::vector<double> raw;
    int32_t s = 0;
    while (in.read(reinterpret_cast<char*>(&s), sizeof(s))) raw.push_back(static_cast<double>(s));
    if (raw.empty()) {
        std::fprintf(stderr, "Empty .i32 file: %s\n", path);
        return 1;
    }

    const auto spec = dsp::compute_sp_timing_spec(DSP_FMT_STD_RETR, carrier_hz);
    const auto ref  = dsp::build_sp_reference_profile(fs, carrier_hz, ncod, pc_filter, pc_filter, 52, 16);
    const auto tr   = compute_corr_trace(raw, fs, carrier_hz, ncod, pc_filter, pc_filter, 1);

    /* Basic raw stream stats: mean, RMS, peak, 50 Hz DFT tone amplitude */
    double mean = 0.0, peak_abs = 0.0;
    for (double v : raw) { mean += v; peak_abs = std::max(peak_abs, std::fabs(v)); }
    mean /= static_cast<double>(raw.size());
    double var = 0.0, re50 = 0.0, im50 = 0.0;
    const double w50 = 2.0 * kPi * 50.0 / fs;
    for (size_t i = 0; i < raw.size(); ++i) {
        const double d = raw[i] - mean;
        var += d * d;
        re50 += d * std::cos(w50 * static_cast<double>(i));
        im50 -= d * std::sin(w50 * static_cast<double>(i));
    }
    const double rms = std::sqrt(var / static_cast<double>(raw.size()));
    const double amp50 = 2.0 * std::hypot(re50, im50) / static_cast<double>(raw.size());

    std::printf("=== Replay: %s ===\n", path);
    std::printf("Samples: %zu (%.2f s @ %.1f Hz), Carrier=%.1f Hz, Ncod=%d, PC-Filter=%s\n",
                raw.size(), static_cast<double>(raw.size()) / fs, fs, carrier_hz, ncod,
                pc_filter ? "ON" : "OFF");
    std::printf("Raw stats: DC=%.1f, AC_RMS=%.1f, PeakAbs=%.1f, 50Hz_amp=%.1f\n", mean, rms, peak_abs, amp50);
    std::printf("Format #13 nominal T0 = %.6f s, DeltaT_max = +/-%.3f s (+/-%.0f ppm)\n",
                spec.t0_sec, spec.delta_t_max_sec, spec.delta_t_max_ppm);

    const double dt_virt_sec = tr.step_h / fs;
    std::vector<int32_t> peaks;
    const int32_t n = static_cast<int32_t>(tr.values.size());
    for (int32_t i = 52; i < n - 52; ++i) {
        const double v = std::fabs(tr.values[static_cast<size_t>(i)]);
        if (v >= 0.55) {
            bool is_max = true;
            for (int32_t d = -40; d <= 40; ++d) {
                if (std::fabs(tr.values[static_cast<size_t>(i + d)]) > v) { is_max = false; break; }
            }
            if (is_max && (peaks.empty() || i - peaks.back() > 4000)) {
                peaks.push_back(i);
            }
        }
    }

    std::printf("Detected SP peaks (|C| >= 0.55): %zu\n", peaks.size());
    for (size_t i = 0; i < peaks.size(); ++i) {
        const int32_t p = peaks[i];
        const double cos_sim = std::fabs(dsp::sp_profile_signed_cosine(
            tr.values.data() + p, ref.mean.data() + ref.half_width, 26));
        std::printf("  SP #%zu: t=%.4f s (virt=%d), corr=%+.4f, cos_vs_ref=%.4f",
                    i + 1, static_cast<double>(p) * dt_virt_sec, p,
                    tr.values[static_cast<size_t>(p)], cos_sim);
        if (i > 0) {
            const double T_meas = static_cast<double>(p - peaks[i - 1]) * dt_virt_sec;
            const double err_s = T_meas - spec.t0_sec;
            std::printf(" | T=%.6f s (err=%+.4f s / %+.1f ppm)", T_meas, err_s, 1e6 * err_s / spec.t0_sec);
        }
        std::puts("");
    }
    return 0;
}

double dft_tone_amp(const std::vector<double>& x, double fs, double f_hz, size_t start_idx = 0) {
    if (start_idx >= x.size()) return 0.0;
    const size_t n = x.size() - start_idx;
    double mean = 0.0;
    for (size_t i = start_idx; i < x.size(); ++i) mean += x[i];
    mean /= static_cast<double>(n);
    const double w = 2.0 * kPi * f_hz / fs;
    double re = 0.0, im = 0.0;
    for (size_t i = 0; i < n; ++i) {
        const double d = x[start_idx + i] - mean;
        const double ang = w * static_cast<double>(i);
        re += d * std::cos(ang);
        im -= d * std::sin(ang);
    }
    return 2.0 * std::hypot(re, im) / static_cast<double>(n);
}

double ac_rms(const std::vector<double>& x, size_t start_idx = 0) {
    if (start_idx >= x.size()) return 0.0;
    const size_t n = x.size() - start_idx;
    double mean = 0.0;
    for (size_t i = start_idx; i < x.size(); ++i) mean += x[i];
    mean /= static_cast<double>(n);
    double var = 0.0;
    for (size_t i = start_idx; i < x.size(); ++i) {
        const double d = x[i] - mean;
        var += d * d;
    }
    return std::sqrt(var / static_cast<double>(n));
}

bool load_i32_file(const char* path, std::vector<double>& out) {
    std::ifstream in(path, std::ios::binary);
    if (!in.good()) return false;
    out.clear();
    int32_t s = 0;
    while (in.read(reinterpret_cast<char*>(&s), sizeof(s))) {
        out.push_back(static_cast<double>(s));
    }
    return !out.empty();
}

int cmd_real_mix(const char* sig_path, const char* noise_path, double fs, double carrier_hz, int32_t ncod) {
    std::vector<double> sig_raw, noise_raw;
    if (!load_i32_file(sig_path, sig_raw)) {
        std::fprintf(stderr, "Failed to load signal .i32: %s\n", sig_path);
        return 1;
    }
    if (!load_i32_file(noise_path, noise_raw)) {
        std::fprintf(stderr, "Failed to load noise .i32: %s\n", noise_path);
        return 1;
    }

    const auto spec = dsp::compute_sp_timing_spec(DSP_FMT_STD_RETR, carrier_hz);
    const auto ref  = dsp::build_sp_reference_profile(fs, carrier_hz, ncod, true, true, 52, 16);

    /* 1. Measure real channel noise spectrum before & after PC Frontend Filter */
    std::vector<double> noise_filt(noise_raw.size(), 0.0);
    {
        dsp::PcFrontendFilter fe;
        fe.configure(fs, carrier_hz, true, true);
        fe.process_block(noise_raw.data(), noise_filt.data(), noise_raw.size());
    }
    const size_t settle = std::min<size_t>(noise_raw.size() / 10, static_cast<size_t>(std::llround(2.0 * fs)));
    const double n_rms_raw  = ac_rms(noise_raw, settle);
    const double n_rms_flt  = ac_rms(noise_filt, settle);
    const double n_50_raw   = dft_tone_amp(noise_raw, fs, 50.0, settle);
    const double n_50_flt   = dft_tone_amp(noise_filt, fs, 50.0, settle);
    const double n_100_raw  = dft_tone_amp(noise_raw, fs, 100.0, settle);
    const double n_100_flt  = dft_tone_amp(noise_filt, fs, 100.0, settle);
    const double n_150_raw  = dft_tone_amp(noise_raw, fs, 150.0, settle);
    const double n_150_flt  = dft_tone_amp(noise_filt, fs, 150.0, settle);

    auto att_db = [](double a_flt, double a_raw) -> double {
        if (a_raw <= 1e-12) return 0.0;
        return 20.0 * std::log10(std::max(1e-12, a_flt) / a_raw);
    };

    std::printf("=== Stage 2 Real Hardware Mix Benchmark (ADS1282 %.0f Hz, Carrier %.1f Hz, Ncod=%d) ===\n",
                fs, carrier_hz, ncod);
    std::printf("Signal: %s (%zu samples = %.2f s)\n", sig_path, sig_raw.size(), static_cast<double>(sig_raw.size()) / fs);
    std::printf("Noise : %s (%zu samples = %.2f s)\n", noise_path, noise_raw.size(), static_cast<double>(noise_raw.size()) / fs);
    std::printf("PC-Filter on REAL noise:\n");
    std::printf("  AC RMS : %10.1f -> %10.1f (%+.1f dB)\n", n_rms_raw, n_rms_flt, att_db(n_rms_flt, n_rms_raw));
    std::printf("  50 Hz  : %10.1f -> %10.1f (%+.1f dB)\n", n_50_raw,  n_50_flt,  att_db(n_50_flt,  n_50_raw));
    std::printf("  100 Hz : %10.1f -> %10.1f (%+.1f dB)\n", n_100_raw, n_100_flt, att_db(n_100_flt, n_100_raw));
    std::printf("  150 Hz : %10.1f -> %10.1f (%+.1f dB)\n", n_150_raw, n_150_flt, att_db(n_150_flt, n_150_raw));

    /* 2. Pure real-noise false-positive floor (0 signal) */
    {
        const auto tr_n = compute_corr_trace(noise_raw, fs, carrier_hz, ncod, true, true, 2);
        double max_fast_n = 0.0;
        for (double v : tr_n.values) max_fast_n = std::max(max_fast_n, std::fabs(v));
        const auto res_n4 = run_accum_period_sweep(tr_n, spec, ref, 4, 26);
        std::printf("Pure REAL noise floor: Fast|C|=%.3f | Accum N=4: Z=%.2f, cos=%.3f, mean_peak=%.3f (FP=%s)\n",
                    max_fast_n, res_n4.z_score, res_n4.profile_cos, res_n4.mean_peak,
                    (res_n4.found && res_n4.z_score >= 5.5 && res_n4.profile_cos >= 0.72) ? "YES!" : "0 (clean)");
    }

    /* 3. Extract ground-truth SP positions & measured period from clean real signal */
    const auto tr_clean = compute_corr_trace(sig_raw, fs, carrier_hz, ncod, true, true, 1);
    const double dt_virt_sec = tr_clean.step_h / fs;
    std::vector<int32_t> gt_peaks;
    const int32_t n_cl = static_cast<int32_t>(tr_clean.values.size());
    for (int32_t i = 52; i < n_cl - 52; ++i) {
        const double v = std::fabs(tr_clean.values[static_cast<size_t>(i)]);
        if (v >= 0.70) {
            bool is_max = true;
            for (int32_t d = -40; d <= 40; ++d) {
                if (std::fabs(tr_clean.values[static_cast<size_t>(i + d)]) > v) { is_max = false; break; }
            }
            if (is_max && (gt_peaks.empty() || i - gt_peaks.back() > 4000)) {
                gt_peaks.push_back(i);
            }
        }
    }
    if (gt_peaks.size() < 4) {
        std::fprintf(stderr, "Expected >= 4 ground-truth SPs in signal file, found %zu\n", gt_peaks.size());
        return 1;
    }
    const int32_t gt_pol = (tr_clean.values[static_cast<size_t>(gt_peaks[0])] >= 0.0) ? 1 : -1;
    const double gt_tau0_virt = static_cast<double>(gt_peaks[0]);
    const double gt_period_sec =
        static_cast<double>(gt_peaks.back() - gt_peaks.front()) * dt_virt_sec / static_cast<double>(gt_peaks.size() - 1);

    std::printf("Clean ground-truth: %zu SPs, SP#1 virt=%d, pol=%+d, T_meas=%.6f s (%+.1f ppm vs T0=%.6f s)\n",
                gt_peaks.size(), gt_peaks[0], gt_pol, gt_period_sec,
                1e6 * (gt_period_sec - spec.t0_sec) / spec.t0_sec, spec.t0_sec);

    /* 4. Measure in-band filtered signal power strictly over the ground-truth SP windows */
    std::vector<double> sig_filt(sig_raw.size(), 0.0);
    {
        dsp::PcFrontendFilter fe;
        fe.configure(fs, carrier_hz, true, true);
        fe.process_block(sig_raw.data(), sig_filt.data(), sig_raw.size());
    }
    const size_t sp_len_in = static_cast<size_t>(std::llround(spec.t_sp_sec * fs));
    double p_sig = 0.0;
    size_t p_sig_cnt = 0;
    for (int32_t pv : gt_peaks) {
        const size_t i0 = static_cast<size_t>(std::llround(static_cast<double>(pv) * tr_clean.step_h));
        for (size_t k = 0; k < sp_len_in && (i0 + k) < sig_filt.size(); ++k) {
            p_sig += sig_filt[i0 + k] * sig_filt[i0 + k];
            ++p_sig_cnt;
        }
    }
    p_sig /= static_cast<double>(std::max<size_t>(1, p_sig_cnt));

    /* Trim initial 5 s ADC/cable turn-on transient from noise mixing pool so in-band SNR is stationary */
    const size_t trim_n = std::min<size_t>(noise_raw.size() / 5, static_cast<size_t>(std::llround(5.0 * fs)));
    std::vector<double> noise_pool(noise_raw.begin() + static_cast<std::ptrdiff_t>(trim_n), noise_raw.end());
    double noise_mean = 0.0;
    for (double v : noise_pool) noise_mean += v;
    noise_mean /= static_cast<double>(noise_pool.size());
    for (double& v : noise_pool) v -= noise_mean;

    std::vector<double> pool_filt(noise_pool.size(), 0.0);
    {
        dsp::PcFrontendFilter fe;
        fe.configure(fs, carrier_hz, true, true);
        fe.process_block(noise_pool.data(), pool_filt.data(), noise_pool.size());
    }
    const double pool_rms_flt = ac_rms(pool_filt, settle);
    const double p_noise_inband = pool_rms_flt * pool_rms_flt;
    std::printf("Stationary real-noise pool (t >= 5s): in-band RMS = %.1f (raw RMS = %.1f, ratio %.1f dB)\n",
                pool_rms_flt, ac_rms(noise_pool, settle), att_db(pool_rms_flt, ac_rms(noise_pool, settle)));

    const size_t Nn = noise_pool.size();
    const size_t period_mirror = (Nn > 1) ? (2 * Nn - 2) : 1;
    auto sample_noise_mirror = [&](size_t idx) -> double {
        const size_t m = idx % period_mirror;
        return noise_pool[(m < Nn) ? m : (period_mirror - m)];
    };

    /* 5. Real-signal + real-noise SNR sweep across 6 distinct noise offsets per SNR */
    const double snr_grid_db[] = { 3.0, 0.0, -3.0, -6.0, -9.0, -12.0, -15.0, -18.0, -21.0 };
    const int32_t n_trials = 6;
    const double z_thresh = 5.5;
    const double cos_thresh = 0.72;
    const bool has_n5 = (gt_peaks.size() >= 5);

    std::printf("\nReal-signal + Real-noise In-Band SNR Sweep (%d noise shifts/SNR, Z>=%.1f, cos>=%.2f):\n",
                n_trials, z_thresh, cos_thresh);
    std::printf("  %-7s | %-11s | %-23s | %-23s\n",
                "SNR(dB)", "Fast(>=55)", "Accum N=4 (Z/cos/ms)", has_n5 ? "Accum N=5 (Z/cos/ms)" : "Accum N=5 (n/a)");

    for (double snr_db : snr_grid_db) {
        const double target_ratio = std::pow(10.0, snr_db / 10.0);
        const double b_scale = std::sqrt(p_sig / (p_noise_inband * target_ratio));

        int fast_ok = 0;
        int acc4_ok = 0, acc5_ok = 0;
        double sum_z4 = 0.0, sum_cos4 = 0.0, sum_terr4 = 0.0;
        double sum_z5 = 0.0, sum_cos5 = 0.0, sum_terr5 = 0.0;

        for (int tr_i = 0; tr_i < n_trials; ++tr_i) {
            const size_t offset = (static_cast<size_t>(tr_i) * Nn) / static_cast<size_t>(n_trials);
            std::vector<double> mix(sig_raw.size(), 0.0);
            for (size_t i = 0; i < sig_raw.size(); ++i) {
                mix[i] = sig_raw[i] + b_scale * sample_noise_mirror(i + offset);
            }

            const auto tr = compute_corr_trace(mix, fs, carrier_hz, ncod, true, true, 2);

            /* Fast SP check around SP #1 */
            const int32_t c0 = static_cast<int32_t>(std::llround(gt_tau0_virt / 2.0));
            double peak0 = 0.0;
            for (int32_t d = -6; d <= 6; ++d) {
                const int32_t idx = c0 + d;
                if (idx >= 0 && idx < static_cast<int32_t>(tr.values.size())) {
                    peak0 = std::max(peak0, std::fabs(tr.values[static_cast<size_t>(idx)]));
                }
            }
            if (peak0 >= 0.55) ++fast_ok;

            /* Accumulative Signed-Profile N=4 */
            {
                const auto res = run_accum_period_sweep(tr, spec, ref, 4, 26);
                const double pos_err = std::fabs(res.tau_virt - gt_tau0_virt);
                const double t_err_ms = std::fabs(res.period_sec - gt_period_sec) * 1000.0;
                if (res.found && res.z_score >= z_thresh && res.profile_cos >= cos_thresh &&
                    pos_err <= 8.0 && res.polarity == gt_pol) {
                    ++acc4_ok;
                    sum_z4 += res.z_score;
                    sum_cos4 += res.profile_cos;
                    sum_terr4 += t_err_ms;
                }
            }

            /* Accumulative Signed-Profile N=5 */
            if (has_n5) {
                const auto res = run_accum_period_sweep(tr, spec, ref, 5, 26);
                const double pos_err = std::fabs(res.tau_virt - gt_tau0_virt);
                const double t_err_ms = std::fabs(res.period_sec - gt_period_sec) * 1000.0;
                if (res.found && res.z_score >= z_thresh && res.profile_cos >= cos_thresh &&
                    pos_err <= 8.0 && res.polarity == gt_pol) {
                    ++acc5_ok;
                    sum_z5 += res.z_score;
                    sum_cos5 += res.profile_cos;
                    sum_terr5 += t_err_ms;
                }
            }
        }

        std::printf("  %+6.1f  | %2d/%-2d       |", snr_db, fast_ok, n_trials);
        if (acc4_ok > 0) {
            std::printf(" %d/%d (%4.1f/%.2f/%4.1fms) |",
                        acc4_ok, n_trials, sum_z4 / acc4_ok, sum_cos4 / acc4_ok, sum_terr4 / acc4_ok);
        } else {
            std::printf(" 0/%d (  — /  — /  —  ) |", n_trials);
        }
        if (has_n5 && acc5_ok > 0) {
            std::printf(" %d/%d (%4.1f/%.2f/%4.1fms)\n",
                        acc5_ok, n_trials, sum_z5 / acc5_ok, sum_cos5 / acc5_ok, sum_terr5 / acc5_ok);
        } else {
            std::printf(" 0/%d (  — /  — /  —  )\n", n_trials);
        }
    }
    return 0;
}

} // namespace

int main(int argc, char** argv) {
    const std::string mode = (argc >= 2) ? argv[1] : "all";
    if (mode == "profiles") {
        return cmd_profiles();
    }
    if (mode == "snr_sweep") {
        return cmd_snr_sweep();
    }
    if (mode == "replay") {
        if (argc < 6) {
            std::fprintf(stderr, "Usage: sp_experiment_bench replay <file.i32> <fs_hz> <carrier_hz> <ncod> [pc_filter=0|1]\n");
            return 2;
        }
        const double fs = std::atof(argv[3]);
        const double carr = std::atof(argv[4]);
        const int32_t ncod = std::atoi(argv[5]);
        const bool pc_flt = (argc >= 7) ? (std::atoi(argv[6]) != 0) : true;
        return cmd_replay(argv[2], fs, carr, ncod, pc_flt);
    }
    if (mode == "real_mix") {
        if (argc < 7) {
            std::fprintf(stderr, "Usage: sp_experiment_bench real_mix <signal.i32> <noise.i32> <fs_hz> <carrier_hz> <ncod>\n");
            return 2;
        }
        const double fs = std::atof(argv[4]);
        const double carr = std::atof(argv[5]);
        const int32_t ncod = std::atoi(argv[6]);
        return cmd_real_mix(argv[2], argv[3], fs, carr, ncod);
    }
    if (mode == "all") {
        int rc = cmd_profiles();
        if (rc != 0) return rc;
        std::puts("");
        return cmd_snr_sweep();
    }
    std::fprintf(stderr, "Usage: sp_experiment_bench [all|profiles|snr_sweep|replay|real_mix]\n");
    return 2;
}
