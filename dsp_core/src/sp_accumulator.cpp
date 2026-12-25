#include "sp_accumulator.hpp"

#include <algorithm>
#include <cmath>
#include <cstring>

namespace dsp {

namespace {

constexpr double  kPiSp                 = 3.14159265358979323846;

constexpr double  kCandZThresh          = 5.5;
constexpr double  kCandCosThresh        = 0.72;
constexpr double  kCandCompetitorThresh = 1.25;
constexpr double  kCandMaxFrameShare    = 0.65;

constexpr double  kVerifySingleZThresh  = 3.0;
constexpr double  kVerifySingleCos      = 0.60;
constexpr double  kVerifyCumZThresh     = 3.4;
constexpr double  kVerifyCumCos         = 0.68;
constexpr int32_t kMaxVerifyFrames      = 3;

constexpr double  kTrackSupportZ        = 2.5;
constexpr double  kTrackSupportCos      = 0.55;
constexpr int32_t kTrackMaxMisses       = 3;
constexpr int32_t kRecoveryMaxFrames    = 4;

/* Cautious period fit parameters (SP_SEARCH_SPEC §9) */
constexpr size_t  kMinFitObs            = 5;
constexpr size_t  kMaxFitObs            = 8;
constexpr double  kPeriodAlpha          = 0.25;
constexpr double  kPeriodDeadbandSec    = 0.0005; /* 0.5 ms */
constexpr double  kPeriodMaxStepFrac    = 0.10;   /* <= 10% of DeltaT_max per single update */

/* Gentle slow phase-drift tracking inside confirmed DSP_SP_TRACKING */
constexpr double  kTrackPhaseBlend      = 0.15;
constexpr double  kTrackPhaseMaxStepRad = 25.0 * (kPiSp / 180.0);

/* High-SNR I/Q crest re-centering thresholds (breaks stale-phase flank/sidelobe lock-in) */
constexpr double  kRecenterMinZ         = 5.5;
constexpr double  kRecenterMinCos       = 0.80;
constexpr double  kRecenterGainRatio    = 1.06;
constexpr double  kRecenterStrongPeak   = 0.45;
constexpr double  kRecenterPhaseDiffRad = 18.0 * (kPiSp / 180.0);

double wrap_phase_rad(double phi) {
    while (phi <= -kPiSp) phi += 2.0 * kPiSp;
    while (phi >   kPiSp) phi -= 2.0 * kPiSp;
    return phi;
}

} // namespace

SpAccumulator::SpAccumulator() {
    configure(250.0, 5.0, DSP_FMT_STD_GK, 0, DSP_SRC_LEGACY_SERIAL, false, false);
}

void SpAccumulator::configure(
    double sample_rate_hz,
    double carrier_freq_hz,
    int32_t format_id,
    int32_t ncod,
    int32_t source_type,
    bool pc_lpf_enabled,
    bool pc_hpf_enabled
) {
    sample_rate_hz_  = (sample_rate_hz > 1.0) ? sample_rate_hz : 250.0;
    carrier_freq_hz_ = (carrier_freq_hz > 0.1) ? carrier_freq_hz : 5.0;
    format_id_       = format_id;
    ncod_            = (ncod == 1) ? 1 : 0;
    source_type_     = source_type;
    pc_lpf_enabled_  = pc_lpf_enabled;
    pc_hpf_enabled_  = pc_hpf_enabled;

    spec_ = compute_sp_timing_spec(format_id_, carrier_freq_hz_);
    nominal_step_h_  = compute_nominal_step_h(sample_rate_hz_, carrier_freq_hz_, source_type_);
    dt_virt_nom_sec_ = spec_.t_half_sec / static_cast<double>(DSP_DLPOL_R);
    dt_pt_sec_       = dt_virt_nom_sec_ * static_cast<double>(kEvalStep);
    frame_pts_nom_   = std::max<int32_t>(1, spec_.frame_virtual_samples / kEvalStep);

    correlator_.set_codebook(ncod_);
    nominal_resampler_.reset(nominal_step_h_, spec_.frame_virtual_samples);

    /* Mark reference profile dirty ONLY when its physical/filter signature changed.
     * Format switches keep the exact cached profile and return in < 0.05 ms. */
    if (std::fabs(ref_key_fs_ - sample_rate_hz_) > 0.25 ||
        std::fabs(ref_key_carrier_ - carrier_freq_hz_) > 1e-4 ||
        ref_key_ncod_ != ncod_ ||
        ref_key_source_type_ != source_type_ ||
        ref_key_lpf_ != pc_lpf_enabled_ ||
        ref_key_hpf_ != pc_hpf_enabled_) {
        ref_dirty_ = true;
    }

    clear_runtime_state(true, DSP_SP_REJECT_NONE);
}

void SpAccumulator::ensure_reference_profile() {
    if (!ref_dirty_) return;
    ref_ = build_sp_reference_profile(
        sample_rate_hz_,
        carrier_freq_hz_,
        ncod_,
        pc_lpf_enabled_,
        pc_hpf_enabled_,
        SpReferenceProfile::kDefaultHalfWidth,
        12,
        source_type_
    );
    hw_pts_ = kProfileHalfVirt / kEvalStep;
    ref_sub_.assign(static_cast<size_t>(2 * hw_pts_ + 1), 0.0);
    double norm_sq = 0.0;
    for (int32_t k = -hw_pts_; k <= hw_pts_; ++k) {
        const double v = ref_.mean[static_cast<size_t>(ref_.half_width + k * kEvalStep)];
        ref_sub_[static_cast<size_t>(k + hw_pts_)] = v;
        norm_sq += v * v;
    }
    ref_norm_ = std::max(1e-12, std::sqrt(norm_sq));

    ref_key_fs_          = sample_rate_hz_;
    ref_key_carrier_     = carrier_freq_hz_;
    ref_key_ncod_        = ncod_;
    ref_key_source_type_ = source_type_;
    ref_key_lpf_         = pc_lpf_enabled_;
    ref_key_hpf_         = pc_hpf_enabled_;
    ref_dirty_           = false;
}

void SpAccumulator::set_candidate_phase(double phase_rad) {
    cand_phase_rad_ = wrap_phase_rad(phase_rad);
    cand_phase_cos_ = std::cos(cand_phase_rad_);
    cand_phase_sin_ = std::sin(cand_phase_rad_);
    cand_polarity_  = (cand_phase_cos_ >= -1e-9) ? 1 : -1;
}

void SpAccumulator::clear_runtime_state(bool clear_exclusions, DspSpRejectReason reason) {
    nominal_resampler_.reset(nominal_step_h_, spec_.frame_virtual_samples);
    nom_virt_buf_.clear();
    nom_virt_base_       = 0;
    next_eval_virt_      = 0;
    corr_i_hist_.clear();
    corr_q_hist_.clear();
    mf_i_hist_.clear();
    mf_q_hist_.clear();
    hist_base_pt_        = 0;
    last_sweep_pt_       = 0;
    total_input_samples_ = 0;

    state_              = DSP_SP_SEARCH;
    active_branch_      = DSP_SP_BRANCH_NONE;
    last_reject_reason_ = reason;

    cand_tau_abs_pt_    = 0;
    cand_period_sec_    = spec_.t0_sec;
    cand_polarity_      = 0;
    cand_phase_rad_     = 0.0;
    cand_phase_cos_     = 1.0;
    cand_phase_sin_     = 0.0;
    cand_span_frames_   = 0;
    forecast_center_pt_ = 0;
    last_confirmed_pt_  = -1;

    verify_hits_        = 0;
    verify_misses_      = 0;
    verify_trials_      = 0;
    verify_prof_sum_.clear();
    verify_mf_sum_      = 0.0;

    track_misses_       = 0;
    recovery_frames_    = 0;
    rm_bad_streak_      = 0;

    working_period_sec_ = spec_.t0_sec;
    period_frozen_      = false;
    period_converged_   = false;
    confirmed_obs_.clear();

    last_z_score_          = 0.0;
    last_profile_cos_      = 0.0;
    last_competitor_ratio_ = 0.0;
    last_mean_peak_        = 0.0;
    has_accum_profile_     = false;
    accum_profile_53_.fill(0.0);
    pending_assisted_lock_ = AssistedLockEvent{};

    if (clear_exclusions) {
        exclusions_.clear();
    }
}

void SpAccumulator::reset_history(DspSpRejectReason reason) {
    clear_runtime_state(true, reason);
}

void SpAccumulator::cancel_sync() {
    const int64_t latest_pt = hist_base_pt_ + static_cast<int64_t>(corr_i_hist_.size());
    if (state_ == DSP_SP_CANDIDATE || state_ == DSP_SP_VERIFYING ||
        state_ == DSP_SP_TRACKING  || state_ == DSP_SP_RECOVERY) {
        const double active_period = (state_ == DSP_SP_TRACKING || state_ == DSP_SP_RECOVERY)
                                         ? working_period_sec_
                                         : cand_period_sec_;
        const double T_pts = std::max(1.0, active_period / dt_pt_sec_);
        const int64_t ref_pt = (last_confirmed_pt_ >= 0) ? last_confirmed_pt_ : cand_tau_abs_pt_;
        double tau_mod = std::fmod(static_cast<double>(ref_pt), T_pts);
        if (tau_mod < 0.0) tau_mod += T_pts;

        ExclusionZone ez{};
        ez.tau_mod_pt   = tau_mod;
        ez.period_sec   = active_period;
        ez.expire_at_pt = latest_pt + 2LL * static_cast<int64_t>(frame_pts_nom_);
        exclusions_.push_back(ez);
        if (exclusions_.size() > 8) {
            exclusions_.erase(exclusions_.begin());
        }
    }

    /* Release working lock & reject candidate without deleting unread history (§12) */
    state_                 = DSP_SP_SEARCH;
    active_branch_         = DSP_SP_BRANCH_NONE;
    last_reject_reason_    = DSP_SP_REJECT_MANUAL_CANCEL;
    cand_polarity_         = 0;
    cand_phase_rad_        = 0.0;
    cand_phase_cos_        = 1.0;
    cand_phase_sin_        = 0.0;
    verify_hits_           = 0;
    verify_misses_         = 0;
    verify_trials_         = 0;
    verify_prof_sum_.clear();
    verify_mf_sum_         = 0.0;
    track_misses_          = 0;
    recovery_frames_       = 0;
    rm_bad_streak_         = 0;
    period_frozen_         = false;
    period_converged_      = false;
    confirmed_obs_.clear();
    pending_assisted_lock_ = AssistedLockEvent{};
    last_sweep_pt_         = latest_pt;
}

bool SpAccumulator::is_excluded(int64_t tau_abs_pt, double period_sec, int64_t latest_pt) const {
    const double T_pts = std::max(1.0, period_sec / dt_pt_sec_);
    const double phase_tol = static_cast<double>(std::max<int32_t>(16, hw_pts_ * 2));
    const double period_tol = std::max(0.010, 0.35 * spec_.delta_t_max_sec);

    for (const auto& ez : exclusions_) {
        if (latest_pt >= ez.expire_at_pt) continue;
        if (std::fabs(period_sec - ez.period_sec) > period_tol) continue;
        double tau_mod = std::fmod(static_cast<double>(tau_abs_pt), T_pts);
        if (tau_mod < 0.0) tau_mod += T_pts;
        double diff = std::fabs(tau_mod - ez.tau_mod_pt);
        if (diff > 0.5 * T_pts) diff = T_pts - diff;
        if (diff <= phase_tol) return true;
    }
    return false;
}

void SpAccumulator::advance_correlation_history() {
    const int64_t max_valid_virt =
        nom_virt_base_ + static_cast<int64_t>(nom_virt_buf_.size()) - DSP_SYNC_SAMPLES;

    while (next_eval_virt_ <= max_valid_virt) {
        const size_t offset = static_cast<size_t>(next_eval_virt_ - nom_virt_base_);
        const SyncIqResult iq = correlator_.correlate_sync_iq_at(nom_virt_buf_.data() + offset);
        corr_i_hist_.push_back(iq.i);
        corr_q_hist_.push_back(iq.q);
        mf_i_hist_.push_back(0.0);
        mf_q_hist_.push_back(0.0);

        /* Compute I & Q matched filters for the newly matured center index (idx = back - hw_pts_) */
        const int32_t n = static_cast<int32_t>(corr_i_hist_.size());
        if (n >= 2 * hw_pts_ + 1) {
            const int32_t center = n - 1 - hw_pts_;
            double dot_i = 0.0;
            double dot_q = 0.0;
            for (int32_t k = -hw_pts_; k <= hw_pts_; ++k) {
                const double r = ref_sub_[static_cast<size_t>(k + hw_pts_)];
                const size_t idx = static_cast<size_t>(center + k);
                dot_i += corr_i_hist_[idx] * r;
                dot_q += corr_q_hist_[idx] * r;
            }
            mf_i_hist_[static_cast<size_t>(center)] = dot_i / ref_norm_;
            mf_q_hist_[static_cast<size_t>(center)] = dot_q / ref_norm_;
        }

        next_eval_virt_ += kEvalStep;
    }

    /* Trim consumed nominal virtual buffer aggressively to bound memory */
    const int64_t trim_virt = next_eval_virt_ - nom_virt_base_ - DSP_VEC_SAMPLES;
    if (trim_virt >= 1024) {
        nom_virt_buf_.erase(nom_virt_buf_.begin(), nom_virt_buf_.begin() + static_cast<std::ptrdiff_t>(trim_virt));
        nom_virt_base_ += trim_virt;
    }

    /* Cap rolling I/Q correlation history to kMaxAccumFrames + margin */
    const size_t max_pts = static_cast<size_t>((kMaxAccumFrames + 1) * frame_pts_nom_ + 4 * hw_pts_);
    if (corr_i_hist_.size() > max_pts + 1024) {
        const size_t drop = corr_i_hist_.size() - max_pts;
        const auto d = static_cast<std::ptrdiff_t>(drop);
        corr_i_hist_.erase(corr_i_hist_.begin(), corr_i_hist_.begin() + d);
        corr_q_hist_.erase(corr_q_hist_.begin(), corr_q_hist_.begin() + d);
        mf_i_hist_.erase(mf_i_hist_.begin(), mf_i_hist_.begin() + d);
        mf_q_hist_.erase(mf_q_hist_.begin(), mf_q_hist_.begin() + d);
        hist_base_pt_ += static_cast<int64_t>(drop);
    }
}

double SpAccumulator::local_bg_rms(int64_t exclude_center_pt) const {
    const int64_t n = static_cast<int64_t>(mf_i_hist_.size());
    if (n <= 2 * hw_pts_ + 32) return 1.0;

    /* 1D-equivalent background sigma from isotropic I/Q energy:
     * E[(M_I^2 + M_Q^2) / 2] = sigma_1D^2, halving variance of sigma estimate. */
    const int64_t guard_pts = static_cast<int64_t>(std::max<int32_t>(hw_pts_ * 2, 65 / kEvalStep));
    const int64_t i_end = n - hw_pts_;
    const int64_t i_start = std::max<int64_t>(hw_pts_, i_end - static_cast<int64_t>(2 * frame_pts_nom_));
    double sq = 0.0;
    int64_t cnt = 0;
    for (int64_t i = i_start; i < i_end; ++i) {
        const int64_t abs_pt = hist_base_pt_ + i;
        if (std::llabs(abs_pt - exclude_center_pt) <= guard_pts) continue;
        const double vi = mf_i_hist_[static_cast<size_t>(i)];
        const double vq = mf_q_hist_[static_cast<size_t>(i)];
        sq += vi * vi + vq * vq;
        ++cnt;
    }
    return (cnt > 20) ? std::sqrt(0.5 * sq / static_cast<double>(cnt)) : 1.0;
}

void SpAccumulator::eval_rot_sub_profile(
    size_t local_center,
    double phase_cos,
    double phase_sin,
    std::vector<double>& out_prof
) const {
    out_prof.resize(static_cast<size_t>(2 * hw_pts_ + 1));
    for (int32_t u = -hw_pts_; u <= hw_pts_; ++u) {
        const size_t idx = static_cast<size_t>(static_cast<int64_t>(local_center) + u);
        out_prof[static_cast<size_t>(u + hw_pts_)] =
            phase_cos * corr_i_hist_[idx] + phase_sin * corr_q_hist_[idx];
    }
}

void SpAccumulator::extract_profile_53_at(
    int64_t center_pt,
    double phase_cos,
    double phase_sin,
    int32_t display_polarity,
    std::array<double, kProfilePts53>& out_prof
) const {
    out_prof.fill(0.0);
    const int64_t n = static_cast<int64_t>(corr_i_hist_.size());
    const double pol_sign = (display_polarity < 0) ? -1.0 : 1.0;
    for (int32_t u = -kProfileHalfVirt; u <= kProfileHalfVirt; ++u) {
        /* Map virtual-sample offset u onto kEvalStep=2 grid via linear interpolation */
        const double rel_pt = static_cast<double>(center_pt - hist_base_pt_) +
                              static_cast<double>(u) / static_cast<double>(kEvalStep);
        const int64_t i0 = static_cast<int64_t>(std::floor(rel_pt));
        const double a = rel_pt - static_cast<double>(i0);
        double ci = 0.0;
        double cq = 0.0;
        if (i0 >= 0 && i0 + 1 < n) {
            const size_t s0 = static_cast<size_t>(i0);
            ci = corr_i_hist_[s0] * (1.0 - a) + corr_i_hist_[s0 + 1] * a;
            cq = corr_q_hist_[s0] * (1.0 - a) + corr_q_hist_[s0 + 1] * a;
        } else if (i0 >= 0 && i0 < n) {
            const size_t s0 = static_cast<size_t>(i0);
            ci = corr_i_hist_[s0];
            cq = corr_q_hist_[s0];
        }
        /* De-rotated symmetric profile with signed polarity display convention */
        out_prof[static_cast<size_t>(u + kProfileHalfVirt)] =
            pol_sign * (phase_cos * ci + phase_sin * cq);
    }
}

void SpAccumulator::populate_assisted_lock(
    int64_t sp_pt,
    int32_t polarity,
    double phase_rad,
    double mean_peak_abs
) {
    pending_assisted_lock_ = AssistedLockEvent{};
    pending_assisted_lock_.ready           = true;
    pending_assisted_lock_.sp_input_sample = static_cast<double>(sp_pt * kEvalStep) * nominal_step_h_;
    pending_assisted_lock_.polarity        = (polarity >= 0) ? 1 : -1;
    pending_assisted_lock_.phase_rad       = wrap_phase_rad(phase_rad);
    pending_assisted_lock_.reliability_pct = std::clamp(
        static_cast<int32_t>(std::llround(std::fabs(mean_peak_abs) * 100.0)),
        15,
        100
    );
    pending_assisted_lock_.has_profile = has_accum_profile_;
    if (has_accum_profile_) {
        for (size_t i = 0; i < kProfilePts53; ++i) {
            pending_assisted_lock_.profile_pct[i] = std::clamp(
                static_cast<int32_t>(std::llround(accum_profile_53_[i] * 100.0)),
                -100,
                100
            );
        }
    }
}

void SpAccumulator::run_period_sweep(int64_t latest_mf_pt) {
    const int64_t n_pts = static_cast<int64_t>(mf_i_hist_.size());
    if (n_pts < static_cast<int64_t>(frame_pts_nom_ * (kMinSearchFrames - 1) + 2 * hw_pts_ + 24)) {
        return;
    }

    /* Adaptive span N: use all available complete frames up to kMaxAccumFrames (§1, §6.2) */
    const int32_t max_avail_frames = static_cast<int32_t>(
        (n_pts - 2 * hw_pts_ - 20) / frame_pts_nom_
    ) + 1;
    const int32_t n_frames = std::clamp<int32_t>(max_avail_frames, kMinSearchFrames, kMaxAccumFrames);

    /* Ensure the full span of n_frames fits cleanly within the nominal buffer including +DeltaT_max */
    const double max_T_pts = (spec_.t0_sec + spec_.delta_t_max_sec) / dt_pt_sec_;
    int32_t eff_frames = n_frames;
    while (eff_frames >= kMinSearchFrames) {
        const int64_t need = static_cast<int64_t>(std::ceil(static_cast<double>(eff_frames - 1) * max_T_pts))
                           + 2 * hw_pts_ + 24;
        if (n_pts >= need) break;
        --eff_frames;
    }
    if (eff_frames < kMinSearchFrames) return;

    /* Period grid strictly within |T - T0| < DeltaT_max with step <= 2*eps95/(N-1) (§3, §6.2) */
    const double grid_step_sec = std::max(
        dt_pt_sec_ * 0.5,
        sp_period_grid_step_sec(ref_.epsilon95_sec, eff_frames)
    );
    const int32_t half_grid = static_cast<int32_t>(std::floor(spec_.delta_t_max_sec / grid_step_sec));

    const int64_t guard_pts = static_cast<int64_t>(std::max<int32_t>(hw_pts_ * 2, 65 / kEvalStep));
    const int64_t tau_min = hw_pts_ + 2;
    const int64_t tau_max_cap = std::min<int64_t>(
        static_cast<int64_t>(frame_pts_nom_) + hw_pts_ + 2,
        n_pts - hw_pts_ - 2
    );

    double  best_amp_sum   = -1.0;
    double  best_si        = 0.0;
    double  best_sq        = 0.0;
    int64_t best_tau_local = tau_min;
    double  best_dt_sec    = 0.0;
    double  best_bg_rms    = 1.0;

    /* Track second-best independent hypothesis (separated by > guard_pts) for competitor ratio (§8) */
    std::vector<double> acc_scores(static_cast<size_t>(std::max<int64_t>(1, tau_max_cap - tau_min)), 0.0);
    std::vector<double> best_acc_slice;
    const double inv_n = 1.0 / static_cast<double>(eff_frames);

    for (int32_t g = -half_grid; g <= half_grid; ++g) {
        const double dt_sec = static_cast<double>(g) * grid_step_sec;
        const double cand_period = spec_.t0_sec + dt_sec;
        const double T_pts = cand_period / dt_pt_sec_;
        const int64_t span_pts = static_cast<int64_t>(std::ceil(static_cast<double>(eff_frames - 1) * T_pts));
        const int64_t max_valid_tau = std::min<int64_t>(tau_max_cap, n_pts - hw_pts_ - 2 - span_pts);
        if (max_valid_tau <= tau_min + 20) continue;

        double  local_best_amp = -1.0;
        double  local_best_si  = 0.0;
        double  local_best_sq  = 0.0;
        int64_t local_best_tau = tau_min;

        for (int64_t tau = tau_min; tau < max_valid_tau; ++tau) {
            double si = 0.0;
            double sq = 0.0;
            for (int32_t k = 0; k < eff_frames; ++k) {
                const size_t idx = static_cast<size_t>(
                    tau + static_cast<int64_t>(std::llround(static_cast<double>(k) * T_pts))
                );
                si += mf_i_hist_[idx];
                sq += mf_q_hist_[idx];
            }
            si *= inv_n;
            sq *= inv_n;
            const double amp = std::hypot(si, sq);
            acc_scores[static_cast<size_t>(tau - tau_min)] = amp;
            if (amp > local_best_amp) {
                if (is_excluded(hist_base_pt_ + tau, cand_period, latest_mf_pt)) {
                    continue;
                }
                local_best_amp = amp;
                local_best_si  = si;
                local_best_sq  = sq;
                local_best_tau = tau;
            }
        }

        if (local_best_amp > best_amp_sum) {
            best_amp_sum   = local_best_amp;
            best_si        = local_best_si;
            best_sq        = local_best_sq;
            best_tau_local = local_best_tau;
            best_dt_sec    = dt_sec;

            /* 1D-equivalent background RMS excluding +/- guard_pts around candidate:
             * E[amp^2 / 2] = E[(si^2 + sq^2) / 2] = sigma_1D^2 */
            double bg_sq = 0.0;
            int64_t bg_cnt = 0;
            for (int64_t tau = tau_min; tau < max_valid_tau; ++tau) {
                if (std::llabs(tau - local_best_tau) <= guard_pts) continue;
                const double a = acc_scores[static_cast<size_t>(tau - tau_min)];
                bg_sq += a * a;
                ++bg_cnt;
            }
            best_bg_rms = (bg_cnt > 20) ? std::sqrt(0.5 * bg_sq / static_cast<double>(bg_cnt)) : 1.0;
            best_acc_slice.assign(
                acc_scores.begin(),
                acc_scores.begin() + static_cast<std::ptrdiff_t>(max_valid_tau - tau_min)
            );
        }
    }

    if (best_amp_sum <= 0.0 || best_acc_slice.empty()) return;

    /* Find strongest independent competitor outside guard band around best_tau_local */
    double second_best_amp = 0.0;
    for (size_t i = 0; i < best_acc_slice.size(); ++i) {
        const int64_t tau = tau_min + static_cast<int64_t>(i);
        if (std::llabs(tau - best_tau_local) <= guard_pts) continue;
        second_best_amp = std::max(second_best_amp, best_acc_slice[i]);
    }

    const double cand_period = spec_.t0_sec + best_dt_sec;
    const double T_pts = cand_period / dt_pt_sec_;
    const double phi = std::atan2(best_sq, best_si);
    const double c_phi = std::cos(phi);
    const double s_phi = std::sin(phi);
    const int32_t pol = (c_phi >= -1e-9) ? 1 : -1;

    /* Split-half consistency & single-outlier immunity at fixed coherent phase phi (§8) */
    double sum_pos_m = 0.0;
    double max_m = 0.0;
    double half1_sum = 0.0, half2_sum = 0.0;
    const int32_t mid = eff_frames / 2;
    for (int32_t k = 0; k < eff_frames; ++k) {
        const size_t idx = static_cast<size_t>(
            best_tau_local + static_cast<int64_t>(std::llround(static_cast<double>(k) * T_pts))
        );
        const double m_k = c_phi * mf_i_hist_[idx] + s_phi * mf_q_hist_[idx];
        if (m_k > 0.0) sum_pos_m += m_k;
        if (m_k > max_m) max_m = m_k;
        if (k < mid) half1_sum += m_k;
        else         half2_sum += m_k;
    }
    const double half1_avg = half1_sum / static_cast<double>(std::max<int32_t>(1, mid));
    const double half2_avg = half2_sum / static_cast<double>(std::max<int32_t>(1, eff_frames - mid));
    const double mean_m    = best_amp_sum;
    const double max_share = (sum_pos_m > 1e-12) ? (max_m / sum_pos_m) : 1.0;
    const bool split_half_ok = (half1_avg > 0.15 * mean_m) && (half2_avg > 0.15 * mean_m);
    const bool single_outlier = (max_share > kCandMaxFrameShare);

    /* Reconstruct full de-rotated accumulated profile A_N(u) at winning (tau, T, phi) */
    std::vector<double> acc_prof(static_cast<size_t>(2 * hw_pts_ + 1), 0.0);
    std::array<double, kProfilePts53> acc53{};
    acc53.fill(0.0);
    for (int32_t k = 0; k < eff_frames; ++k) {
        const int64_t center = best_tau_local + static_cast<int64_t>(std::llround(static_cast<double>(k) * T_pts));
        for (int32_t u = -hw_pts_; u <= hw_pts_; ++u) {
            const size_t idx = static_cast<size_t>(center + u);
            acc_prof[static_cast<size_t>(u + hw_pts_)] +=
                c_phi * corr_i_hist_[idx] + s_phi * corr_q_hist_[idx];
        }
        std::array<double, kProfilePts53> p53{};
        extract_profile_53_at(hist_base_pt_ + center, c_phi, s_phi, pol, p53);
        for (size_t i = 0; i < kProfilePts53; ++i) acc53[i] += p53[i];
    }
    for (double& v : acc_prof) v *= inv_n;
    for (double& v : acc53)    v *= inv_n;

    const double cos_sim = std::max(0.0, sp_profile_signed_cosine(
        acc_prof.data() + hw_pts_,
        ref_sub_.data() + hw_pts_,
        hw_pts_
    ));
    const double z_score = (best_bg_rms > 1e-12) ? (best_amp_sum / best_bg_rms) : 0.0;
    const double comp_ratio = (second_best_amp > 1e-12) ? (best_amp_sum / second_best_amp) : 10.0;
    const double mean_peak = std::fabs(acc_prof[static_cast<size_t>(hw_pts_)]);

    /* Update live search diagnostics */
    last_z_score_          = z_score;
    last_profile_cos_      = cos_sim;
    last_competitor_ratio_ = comp_ratio;
    last_mean_peak_        = mean_peak;

    if (z_score >= kCandZThresh && cos_sim >= kCandCosThresh && comp_ratio >= kCandCompetitorThresh) {
        if (single_outlier || !split_half_ok) {
            last_reject_reason_ = DSP_SP_REJECT_OUTLIER;
            return;
        }

        /* Promote to frozen Candidate -> Verifying on strictly UNSEEN future SPs (§7, §8) */
        cand_tau_abs_pt_  = hist_base_pt_ + best_tau_local;
        cand_period_sec_  = cand_period;
        set_candidate_phase(phi);
        cand_span_frames_ = eff_frames;

        /* Ensure forecast is strictly AFTER all observations used for candidate selection */
        int64_t next_k = eff_frames;
        int64_t next_pt = cand_tau_abs_pt_ + static_cast<int64_t>(std::llround(static_cast<double>(next_k) * T_pts));
        while (next_pt <= latest_mf_pt + hw_pts_) {
            ++next_k;
            next_pt = cand_tau_abs_pt_ + static_cast<int64_t>(std::llround(static_cast<double>(next_k) * T_pts));
        }
        forecast_center_pt_ = next_pt;
        verify_hits_        = 0;
        verify_misses_      = 0;
        verify_trials_      = 0;
        verify_prof_sum_.assign(static_cast<size_t>(2 * hw_pts_ + 1), 0.0);
        verify_mf_sum_      = 0.0;
        accum_profile_53_   = acc53;
        has_accum_profile_  = true;

        /* Transition Search -> Verifying (candidate frozen, working H untouched!) */
        state_ = DSP_SP_VERIFYING;
    }
}

void SpAccumulator::step_verifying(
    int64_t latest_mf_pt,
    bool enable_step_track,
    PeriodAdjustment& out_adj
) {
    const int32_t tol_pts = std::max<int32_t>(
        6,
        static_cast<int32_t>(std::ceil(2.5 * ref_.epsilon95_virt / static_cast<double>(kEvalStep)))
    );
    if (latest_mf_pt < forecast_center_pt_ + tol_pts) return;

    const int64_t lo = std::max<int64_t>(hist_base_pt_ + hw_pts_, forecast_center_pt_ - tol_pts);
    const int64_t hi = std::min<int64_t>(latest_mf_pt, forecast_center_pt_ + tol_pts);
    if (lo > hi) {
        state_ = DSP_SP_SEARCH;
        last_reject_reason_ = DSP_SP_REJECT_VERIFY_FAILED;
        return;
    }

    /* Search strictly with frozen channel phase (no free phase/sign flipping allowed, §6.2 & §8) */
    int64_t best_pt = forecast_center_pt_;
    double  best_signed_mf = -1e9;
    for (int64_t p = lo; p <= hi; ++p) {
        const size_t idx = static_cast<size_t>(p - hist_base_pt_);
        const double v = cand_phase_cos_ * mf_i_hist_[idx] + cand_phase_sin_ * mf_q_hist_[idx];
        if (v > best_signed_mf) {
            best_signed_mf = v;
            best_pt = p;
        }
    }

    const double bg_rms = local_bg_rms(best_pt);
    const double z_single = (bg_rms > 1e-12) ? (best_signed_mf / bg_rms) : 0.0;

    const size_t local_center = static_cast<size_t>(best_pt - hist_base_pt_);
    std::vector<double> rot_prof;
    eval_rot_sub_profile(local_center, cand_phase_cos_, cand_phase_sin_, rot_prof);
    const double cos_single = sp_profile_signed_cosine(
        rot_prof.data() + hw_pts_,
        ref_sub_.data() + hw_pts_,
        hw_pts_
    );

    ++verify_trials_;
    verify_mf_sum_ += best_signed_mf;
    for (size_t i = 0; i < rot_prof.size(); ++i) {
        verify_prof_sum_[i] += rot_prof[i];
    }

    if (z_single >= 1.8 && cos_single >= 0.45) {
        ++verify_hits_;
    } else {
        ++verify_misses_;
    }

    /* Cumulative verification stats across strictly unseen SPs (independent of search frames!) */
    const double inv_m = 1.0 / static_cast<double>(verify_trials_);
    std::vector<double> ver_avg(static_cast<size_t>(2 * hw_pts_ + 1), 0.0);
    for (size_t i = 0; i < ver_avg.size(); ++i) ver_avg[i] = verify_prof_sum_[i] * inv_m;
    const double cum_cos = sp_profile_signed_cosine(
        ver_avg.data() + hw_pts_,
        ref_sub_.data() + hw_pts_,
        hw_pts_
    );
    const double cum_z = (bg_rms > 1e-12)
        ? ((verify_mf_sum_ * inv_m) * std::sqrt(static_cast<double>(verify_trials_)) / bg_rms)
        : 0.0;

    const bool confirmed_single = (z_single >= kVerifySingleZThresh && cos_single >= kVerifySingleCos);
    const bool confirmed_multi  = (verify_trials_ >= 2 && verify_hits_ >= 2 &&
                                   cum_z >= kVerifyCumZThresh && cum_cos >= kVerifyCumCos);

    if (confirmed_single || confirmed_multi) {
        /* CONFIRMED! Transition Verifying -> Tracking (branch = ACCUM) */
        state_              = DSP_SP_TRACKING;
        active_branch_      = DSP_SP_BRANCH_ACCUM;
        last_reject_reason_ = DSP_SP_REJECT_NONE;
        period_frozen_      = false;
        track_misses_       = 0;
        rm_bad_streak_      = 0;
        last_confirmed_pt_  = best_pt;

        /* Blend newly verified SP into accumulated signed de-rotated profile */
        std::array<double, kProfilePts53> p53{};
        extract_profile_53_at(best_pt, cand_phase_cos_, cand_phase_sin_, cand_polarity_, p53);
        if (has_accum_profile_) {
            const double w_old = static_cast<double>(cand_span_frames_) / static_cast<double>(cand_span_frames_ + 1);
            const double w_new = 1.0 - w_old;
            for (size_t i = 0; i < kProfilePts53; ++i) {
                accum_profile_53_[i] = w_old * accum_profile_53_[i] + w_new * p53[i];
            }
        } else {
            accum_profile_53_ = p53;
            has_accum_profile_ = true;
        }
        last_mean_peak_ = std::fabs(accum_profile_53_[kProfileHalfVirt]);

        /* Apply confirmed candidate period (clamped strictly inside DeltaT_max, §3 & §9) */
        const double max_dt = spec_.delta_t_max_sec * 0.999;
        working_period_sec_ = std::clamp(cand_period_sec_, spec_.t0_sec - max_dt, spec_.t0_sec + max_dt);
        period_converged_   = true;
        confirmed_obs_.clear();
        confirmed_obs_.push_back({ 0, static_cast<double>(best_pt) * dt_pt_sec_, 1.0 });

        if (enable_step_track && std::fabs(working_period_sec_ - spec_.t0_sec) >= kPeriodDeadbandSec) {
            const double new_h = nominal_step_h_ * (working_period_sec_ / spec_.t0_sec);
            const int32_t drift_virt = static_cast<int32_t>(
                std::llround((working_period_sec_ - spec_.t0_sec) / dt_virt_nom_sec_)
            );
            out_adj.should_apply  = true;
            out_adj.new_step_h    = new_h;
            out_adj.max_rel_delta = spec_.delta_t_max_sec / spec_.t0_sec;
            out_adj.drift_virt_id = drift_virt;
        }

        /* Arm assisted lock for this exact confirmed SP so DspEngine decodes the frame immediately */
        populate_assisted_lock(best_pt, cand_polarity_, cand_phase_rad_, last_mean_peak_);

        // Preserve the frozen search origin, including the trials before confirmation.
        auto& plan = pending_assisted_lock_;
        plan.first_sample = cand_tau_abs_pt_ * kEvalStep * nominal_step_h_;
        plan.period_samples = working_period_sec_ * sample_rate_hz_;
        plan.prior_count = static_cast<int32_t>(std::llround(
            (plan.sp_input_sample - plan.first_sample) / plan.period_samples));

        /* Advance forecast to next SP */
        forecast_center_pt_ = best_pt + static_cast<int64_t>(std::llround(working_period_sec_ / dt_pt_sec_));
        return;
    }

    /* Check refutation conditions (§8): do NOT discard unread data, return to Search */
    if (z_single < -2.0 || verify_misses_ >= 2 || verify_trials_ >= kMaxVerifyFrames) {
        const double T_pts = std::max(1.0, cand_period_sec_ / dt_pt_sec_);
        double tau_mod = std::fmod(static_cast<double>(cand_tau_abs_pt_), T_pts);
        if (tau_mod < 0.0) tau_mod += T_pts;
        exclusions_.push_back({ tau_mod, cand_period_sec_, latest_mf_pt + frame_pts_nom_ });
        if (exclusions_.size() > 8) exclusions_.erase(exclusions_.begin());

        state_              = DSP_SP_SEARCH;
        active_branch_      = DSP_SP_BRANCH_NONE;
        last_reject_reason_ = DSP_SP_REJECT_VERIFY_FAILED;
        cand_polarity_      = 0;
        cand_phase_rad_     = 0.0;
        cand_phase_cos_     = 1.0;
        cand_phase_sin_     = 0.0;
        last_sweep_pt_      = latest_mf_pt;
        return;
    }

    /* Uncertain: advance to next unseen SP */
    forecast_center_pt_ += static_cast<int64_t>(std::llround(cand_period_sec_ / dt_pt_sec_));
}

void SpAccumulator::step_tracking(
    int64_t latest_mf_pt,
    bool fast_branch_decoding,
    bool enable_step_track,
    PeriodAdjustment& out_adj
) {
    const int32_t tol_pts = std::max<int32_t>(
        6,
        static_cast<int32_t>(std::ceil(2.5 * ref_.epsilon95_virt / static_cast<double>(kEvalStep)))
    );
    /* Wide envelope centering window (+/- 24 virtual samples = +/- 1.85 chips) so a
     * sudden phase jump (e.g. air-coupled -> direct wired) or +/-13 sidelobe lock always
     * sees the true central I/Q crest on the very first frame. */
    const int32_t env_tol_pts = std::max<int32_t>(tol_pts, 12);
    if (latest_mf_pt < forecast_center_pt_ + env_tol_pts) return;

    /* If Fast SP already locked onto this exact SP recently, advance forecast without duplicating lock */
    if (last_confirmed_pt_ >= 0 && std::llabs(last_confirmed_pt_ - forecast_center_pt_) <= env_tol_pts * 2) {
        forecast_center_pt_ = last_confirmed_pt_ + static_cast<int64_t>(std::llround(working_period_sec_ / dt_pt_sec_));
        return;
    }

    const int64_t lo = std::max<int64_t>(hist_base_pt_ + hw_pts_, forecast_center_pt_ - tol_pts);
    const int64_t hi = std::min<int64_t>(latest_mf_pt, forecast_center_pt_ + tol_pts);
    if (lo > hi) {
        forecast_center_pt_ += static_cast<int64_t>(std::llround(working_period_sec_ / dt_pt_sec_));
        return;
    }

    int64_t best_pt = forecast_center_pt_;
    double  best_signed_mf = -1e9;
    for (int64_t p = lo; p <= hi; ++p) {
        const size_t idx = static_cast<size_t>(p - hist_base_pt_);
        const double v = cand_phase_cos_ * mf_i_hist_[idx] + cand_phase_sin_ * mf_q_hist_[idx];
        if (v > best_signed_mf) {
            best_signed_mf = v;
            best_pt = p;
        }
    }

    double bg_rms = local_bg_rms(best_pt);
    double z_val  = (bg_rms > 1e-12) ? (best_signed_mf / bg_rms) : 0.0;
    size_t local_center = static_cast<size_t>(best_pt - hist_base_pt_);
    std::vector<double> rot_prof;
    eval_rot_sub_profile(local_center, cand_phase_cos_, cand_phase_sin_, rot_prof);
    double cos_val = sp_profile_signed_cosine(
        rot_prof.data() + hw_pts_,
        ref_sub_.data() + hw_pts_,
        hw_pts_
    );

    /* Phase-invariant I/Q envelope crest check: prevents stale-phase off-center lock-in
     * when channel phase jumps (e.g. -79 deg -> +5 deg) without disturbing weak-signal
     * coherent tracking (gated by env_z >= 5.5 && env_cos >= 0.80). */
    bool recentered_crest = false;
    int64_t lag_shift_pts = 0;
    const int64_t env_lo = std::max<int64_t>(hist_base_pt_ + hw_pts_, forecast_center_pt_ - env_tol_pts);
    const int64_t env_hi = std::min<int64_t>(latest_mf_pt, forecast_center_pt_ + env_tol_pts);
    if (env_lo <= env_hi) {
        int64_t env_pt = best_pt;
        double  env_mf = -1.0;
        for (int64_t p = env_lo; p <= env_hi; ++p) {
            const size_t idx = static_cast<size_t>(p - hist_base_pt_);
            const double m = std::hypot(mf_i_hist_[idx], mf_q_hist_[idx]);
            if (m > env_mf) {
                env_mf = m;
                env_pt = p;
            }
        }
        if (env_mf > 1e-9) {
            const size_t env_local = static_cast<size_t>(env_pt - hist_base_pt_);
            const double env_phi = std::atan2(mf_q_hist_[env_local], mf_i_hist_[env_local]);
            const double env_c = std::cos(env_phi);
            const double env_s = std::sin(env_phi);
            const double env_bg = local_bg_rms(env_pt);
            const double env_z = (env_bg > 1e-12) ? (env_mf / env_bg) : 0.0;
            std::vector<double> env_prof;
            eval_rot_sub_profile(env_local, env_c, env_s, env_prof);
            const double env_cos = sp_profile_signed_cosine(
                env_prof.data() + hw_pts_,
                ref_sub_.data() + hw_pts_,
                hw_pts_
            );
            const double env_peak_abs = std::hypot(corr_i_hist_[env_local], corr_q_hist_[env_local]);
            const double dphi_env = std::fabs(wrap_phase_rad(env_phi - cand_phase_rad_));
            const int64_t shift_pts = std::llabs(env_pt - best_pt);

            const bool clearly_stronger_crest =
                (best_signed_mf <= 0.0) || (env_mf >= best_signed_mf * kRecenterGainRatio);
            const bool strong_phase_or_lag_jump =
                (env_peak_abs >= kRecenterStrongPeak) &&
                (dphi_env >= kRecenterPhaseDiffRad ||
                 (shift_pts >= 2 && env_mf >= best_signed_mf * 1.02));

            if (env_pt > env_lo && env_pt < env_hi &&
                env_z >= kRecenterMinZ && env_cos >= kRecenterMinCos &&
                (clearly_stronger_crest || strong_phase_or_lag_jump)) {
                recentered_crest = true;
                lag_shift_pts    = shift_pts;
                best_pt          = env_pt;
                best_signed_mf   = env_mf;
                bg_rms           = env_bg;
                z_val            = env_z;
                cos_val          = env_cos;
                local_center     = env_local;
                set_candidate_phase(env_phi);
            }
        }
    }

    if (z_val >= kTrackSupportZ && cos_val >= kTrackSupportCos) {
        if (z_val >= 3.5) track_misses_ = 0;
        else if (track_misses_ > 0) --track_misses_;
        last_confirmed_pt_ = best_pt;
        last_z_score_      = z_val;
        last_profile_cos_  = cos_val;

        /* Cautious slow phase-drift update on strong confirmed SP observations */
        const int32_t prev_pol = cand_polarity_;
        if (!recentered_crest && z_val >= 3.5 && cos_val >= 0.70) {
            const double obs_i = mf_i_hist_[local_center];
            const double obs_q = mf_q_hist_[local_center];
            if (std::hypot(obs_i, obs_q) > 1e-9) {
                const double obs_phi = std::atan2(obs_q, obs_i);
                const double dphi = wrap_phase_rad(obs_phi - cand_phase_rad_);
                if (std::fabs(dphi) <= kTrackPhaseMaxStepRad) {
                    set_candidate_phase(cand_phase_rad_ + kTrackPhaseBlend * dphi);
                }
            }
        }

        /* Blend into accumulated profile & emit assisted lock if Fast branch isn't already decoding */
        std::array<double, kProfilePts53> p53{};
        extract_profile_53_at(best_pt, cand_phase_cos_, cand_phase_sin_, cand_polarity_, p53);
        if (has_accum_profile_ && !recentered_crest) {
            if (cand_polarity_ != prev_pol) {
                for (double& v : accum_profile_53_) v = -v;
            }
            for (size_t i = 0; i < kProfilePts53; ++i) {
                accum_profile_53_[i] = 0.80 * accum_profile_53_[i] + 0.20 * p53[i];
            }
        } else {
            accum_profile_53_  = p53;
            has_accum_profile_ = true;
        }
        last_mean_peak_ = std::fabs(accum_profile_53_[kProfileHalfVirt]);

        if (!fast_branch_decoding) {
            active_branch_ = DSP_SP_BRANCH_ACCUM;
            populate_assisted_lock(best_pt, cand_polarity_, cand_phase_rad_, last_mean_peak_);
        }

        if (recentered_crest && lag_shift_pts >= 2) {
            /* A sudden sensor/phase re-centering shifts lag once; re-anchor period fit cleanly */
            confirmed_obs_.clear();
        }

        const double quality_w = std::clamp(cos_val, 0.25, 1.0);
        record_confirmed_sp_and_fit_period(
            static_cast<double>(best_pt) * dt_pt_sec_,
            quality_w,
            enable_step_track,
            out_adj
        );
        forecast_center_pt_ = best_pt + static_cast<int64_t>(std::llround(working_period_sec_ / dt_pt_sec_));
    } else {
        ++track_misses_;
        forecast_center_pt_ += static_cast<int64_t>(std::llround(working_period_sec_ / dt_pt_sec_));
        if (track_misses_ >= kTrackMaxMisses) {
            /* Confidence lost -> Recovery: freeze period adjustment (§7, §9) */
            state_              = DSP_SP_RECOVERY;
            period_frozen_      = true;
            period_converged_   = false;
            recovery_frames_    = 0;
            last_reject_reason_ = DSP_SP_REJECT_SIGNAL_LOST;
            last_sweep_pt_      = latest_mf_pt;
        }
    }
}

void SpAccumulator::step_recovery(
    int64_t latest_mf_pt,
    bool enable_step_track,
    PeriodAdjustment& out_adj
) {
    (void)enable_step_track;
    (void)out_adj;
    /* Period updates remain strictly frozen in Recovery (§7, §9) */
    period_frozen_ = true;

    const int32_t tol_pts = std::max<int32_t>(
        8,
        static_cast<int32_t>(std::ceil(3.0 * ref_.epsilon95_virt / static_cast<double>(kEvalStep)))
    );
    if (latest_mf_pt >= forecast_center_pt_ + tol_pts) {
        const int64_t lo = std::max<int64_t>(hist_base_pt_ + hw_pts_, forecast_center_pt_ - tol_pts);
        const int64_t hi = std::min<int64_t>(latest_mf_pt, forecast_center_pt_ + tol_pts);
        if (lo <= hi) {
            int64_t best_pt = forecast_center_pt_;
            double  best_signed_mf = -1e9;
            for (int64_t p = lo; p <= hi; ++p) {
                const size_t idx = static_cast<size_t>(p - hist_base_pt_);
                const double v = cand_phase_cos_ * mf_i_hist_[idx] + cand_phase_sin_ * mf_q_hist_[idx];
                if (v > best_signed_mf) {
                    best_signed_mf = v;
                    best_pt = p;
                }
            }
            double bg_rms = local_bg_rms(best_pt);
            double z_val  = (bg_rms > 1e-12) ? (best_signed_mf / bg_rms) : 0.0;
            size_t local_center = static_cast<size_t>(best_pt - hist_base_pt_);
            std::vector<double> rot_prof;
            eval_rot_sub_profile(local_center, cand_phase_cos_, cand_phase_sin_, rot_prof);
            double cos_val = sp_profile_signed_cosine(
                rot_prof.data() + hw_pts_,
                ref_sub_.data() + hw_pts_,
                hw_pts_
            );

            /* Also allow strong high-SNR return with a changed channel phase (cable reconnect) */
            bool recentered_rec = false;
            {
                int64_t env_pt = best_pt;
                double  env_mf = -1.0;
                for (int64_t p = lo; p <= hi; ++p) {
                    const size_t idx = static_cast<size_t>(p - hist_base_pt_);
                    const double m = std::hypot(mf_i_hist_[idx], mf_q_hist_[idx]);
                    if (m > env_mf) {
                        env_mf = m;
                        env_pt = p;
                    }
                }
                if (env_mf > 1e-9) {
                    const size_t env_local = static_cast<size_t>(env_pt - hist_base_pt_);
                    const double env_phi = std::atan2(mf_q_hist_[env_local], mf_i_hist_[env_local]);
                    const double env_bg = local_bg_rms(env_pt);
                    const double env_z = (env_bg > 1e-12) ? (env_mf / env_bg) : 0.0;
                    std::vector<double> env_prof;
                    eval_rot_sub_profile(env_local, std::cos(env_phi), std::sin(env_phi), env_prof);
                    const double env_cos = sp_profile_signed_cosine(
                        env_prof.data() + hw_pts_,
                        ref_sub_.data() + hw_pts_,
                        hw_pts_
                    );
                    const double env_peak_abs = std::hypot(corr_i_hist_[env_local], corr_q_hist_[env_local]);
                    if (env_z >= kRecenterMinZ && env_cos >= kRecenterMinCos &&
                        (env_peak_abs >= kRecenterStrongPeak || env_mf >= best_signed_mf * kRecenterGainRatio)) {
                        recentered_rec = true;
                        best_pt = env_pt;
                        local_center = env_local;
                        z_val = env_z;
                        cos_val = env_cos;
                        set_candidate_phase(env_phi);
                    }
                }
            }

            if (z_val >= kVerifySingleZThresh && cos_val >= kVerifySingleCos) {
                /* Signal returned cleanly at frozen forecast -> resume Tracking! */
                state_              = DSP_SP_TRACKING;
                last_reject_reason_ = DSP_SP_REJECT_NONE;
                period_frozen_      = false;
                track_misses_       = 0;
                recovery_frames_    = 0;
                rm_bad_streak_      = 0;
                last_confirmed_pt_  = best_pt;
                if (recentered_rec) {
                    std::array<double, kProfilePts53> p53{};
                    extract_profile_53_at(best_pt, cand_phase_cos_, cand_phase_sin_, cand_polarity_, p53);
                    accum_profile_53_  = p53;
                    has_accum_profile_ = true;
                    confirmed_obs_.clear();
                }
                const double peak_abs = std::fabs(
                    cand_phase_cos_ * corr_i_hist_[local_center] +
                    cand_phase_sin_ * corr_q_hist_[local_center]
                );
                populate_assisted_lock(best_pt, cand_polarity_, cand_phase_rad_, peak_abs);
                forecast_center_pt_ = best_pt + static_cast<int64_t>(std::llround(working_period_sec_ / dt_pt_sec_));
                return;
            }
        }
        ++recovery_frames_;
        forecast_center_pt_ += static_cast<int64_t>(std::llround(working_period_sec_ / dt_pt_sec_));
        if (recovery_frames_ >= kRecoveryMaxFrames) {
            state_          = DSP_SP_SEARCH;
            active_branch_  = DSP_SP_BRANCH_NONE;
            period_frozen_  = false;
            cand_polarity_  = 0;
            cand_phase_rad_ = 0.0;
            cand_phase_cos_ = 1.0;
            cand_phase_sin_ = 0.0;
            confirmed_obs_.clear();
            return;
        }
    }

    /* Continue global accumulative search in parallel during Recovery (§7) */
    const int64_t sweep_cadence = std::max<int64_t>(1, frame_pts_nom_ / 2);
    if (latest_mf_pt - last_sweep_pt_ >= sweep_cadence) {
        last_sweep_pt_ = latest_mf_pt;
        run_period_sweep(latest_mf_pt);
    }
}

void SpAccumulator::record_confirmed_sp_and_fit_period(
    double t_obs_sec,
    double quality_weight,
    bool enable_step_track,
    PeriodAdjustment& out_adj
) {
    if (confirmed_obs_.empty()) {
        confirmed_obs_.push_back({ 0, t_obs_sec, quality_weight });
        return;
    }

    const ConfirmedObs& prev = confirmed_obs_.back();
    const double dt = t_obs_sec - prev.t_sec;
    if (dt <= 0.25 * spec_.t0_sec) return; /* Duplicate observation of same SP */

    const double k_float = dt / working_period_sec_;
    const int64_t dk = static_cast<int64_t>(std::llround(k_float));
    const double frac_err = std::fabs(k_float - static_cast<double>(dk));

    /* Check skipped-frame ambiguity (§9): freeze period update if frame count is ambiguous */
    if (dk < 1 || dk > 6 || frac_err > 0.12) {
        period_frozen_ = true;
        period_converged_ = false;
        confirmed_obs_.clear();
        confirmed_obs_.push_back({ 0, t_obs_sec, quality_weight });
        return;
    }

    confirmed_obs_.push_back({ prev.k_index + dk, t_obs_sec, quality_weight });
    if (confirmed_obs_.size() > kMaxFitObs) {
        confirmed_obs_.erase(confirmed_obs_.begin());
    }

    if (period_frozen_ || !enable_step_track || confirmed_obs_.size() < kMinFitObs) {
        return;
    }

    /* Robust weighted linear fit t_k = a + k * T via 2-step Huber IRLS (§9) */
    const size_t m = confirmed_obs_.size();
    const int64_t k0 = confirmed_obs_.front().k_index;
    const double  t0 = confirmed_obs_.front().t_sec;
    std::vector<double> w(m, 1.0);
    for (size_t i = 0; i < m; ++i) w[i] = std::max(0.1, confirmed_obs_[i].weight);

    double fit_a = 0.0;
    double fit_T = working_period_sec_;
    const double huber_delta = std::max(0.008, 1.5 * ref_.epsilon95_sec);

    for (int iter = 0; iter < 3; ++iter) {
        double sw = 0.0, sk = 0.0, st = 0.0, skk = 0.0, skt = 0.0;
        for (size_t i = 0; i < m; ++i) {
            const double ki = static_cast<double>(confirmed_obs_[i].k_index - k0);
            const double ti = confirmed_obs_[i].t_sec - t0;
            const double wi = w[i];
            sw  += wi;
            sk  += wi * ki;
            st  += wi * ti;
            skk += wi * ki * ki;
            skt += wi * ki * ti;
        }
        const double det = sw * skk - sk * sk;
        if (det <= 1e-12) return;
        fit_a = (skk * st - sk * skt) / det;
        fit_T = (sw * skt - sk * st) / det;

        if (iter < 2) {
            for (size_t i = 0; i < m; ++i) {
                const double ki = static_cast<double>(confirmed_obs_[i].k_index - k0);
                const double ti = confirmed_obs_[i].t_sec - t0;
                const double r  = std::fabs(ti - (fit_a + ki * fit_T));
                const double base_w = std::max(0.1, confirmed_obs_[i].weight);
                w[i] = (r <= huber_delta) ? base_w : (base_w * (huber_delta / r));
            }
        }
    }

    /* Validate residuals and inlier count (single shifted peak cannot hijack T) */
    int32_t inliers = 0;
    double res_sq = 0.0;
    for (size_t i = 0; i < m; ++i) {
        const double ki = static_cast<double>(confirmed_obs_[i].k_index - k0);
        const double ti = confirmed_obs_[i].t_sec - t0;
        const double r  = ti - (fit_a + ki * fit_T);
        if (w[i] >= 0.45 * confirmed_obs_[i].weight) {
            ++inliers;
            res_sq += r * r;
        }
    }
    if (inliers < 4) return;
    const double inlier_rms = std::sqrt(res_sq / static_cast<double>(inliers));
    if (inlier_rms > std::max(0.015, 2.5 * ref_.epsilon95_sec)) return;

    /* Enforce inherited DELTA period bound (§3): |T_est - T0| < DeltaT_max */
    if (std::fabs(fit_T - spec_.t0_sec) >= spec_.delta_t_max_sec) {
        period_converged_ = false;
        return;
    }

    const double err = fit_T - working_period_sec_;
    if (std::fabs(err) < kPeriodDeadbandSec) {
        period_converged_ = true;
        return;
    }

    /* Damped cautious update with single-step clamp (§9) */
    const double max_step = std::max(0.002, kPeriodMaxStepFrac * spec_.delta_t_max_sec);
    const double step = std::clamp(kPeriodAlpha * err, -max_step, max_step);
    const double max_dt = spec_.delta_t_max_sec * 0.999;
    const double new_T = std::clamp(working_period_sec_ + step, spec_.t0_sec - max_dt, spec_.t0_sec + max_dt);
    if (std::fabs(new_T - working_period_sec_) < 1e-6) {
        period_converged_ = (std::fabs(fit_T - working_period_sec_) <= 2.0 * kPeriodDeadbandSec);
        return;
    }

    working_period_sec_ = new_T;
    period_converged_   = (std::fabs(fit_T - working_period_sec_) <= 2.0 * kPeriodDeadbandSec);
    const double new_h = nominal_step_h_ * (working_period_sec_ / spec_.t0_sec);
    const int32_t drift_virt = static_cast<int32_t>(
        std::llround((working_period_sec_ - spec_.t0_sec) / dt_virt_nom_sec_)
    );

    out_adj.should_apply  = true;
    out_adj.new_step_h    = new_h;
    out_adj.max_rel_delta = spec_.delta_t_max_sec / spec_.t0_sec;
    out_adj.drift_virt_id = drift_virt;
}

void SpAccumulator::push_filtered(
    const double* filtered,
    size_t count,
    bool fast_branch_decoding,
    bool enable_step_track,
    PeriodAdjustment& out_period_adj
) {
    out_period_adj = PeriodAdjustment{};
    if (!filtered || count == 0) return;

    ensure_reference_profile();
    nominal_resampler_.push_filtered(filtered, count, nom_virt_buf_);
    total_input_samples_ += static_cast<int64_t>(count);

    advance_correlation_history();

    const int64_t n_pts = static_cast<int64_t>(mf_i_hist_.size());
    if (n_pts <= 2 * hw_pts_ + 4) return;
    const int64_t latest_mf_pt = hist_base_pt_ + n_pts - 1 - hw_pts_;

    if (state_ == DSP_SP_SEARCH) {
        /* Run period-sweep search periodically once >= kMinSearchFrames of history exist */
        const int64_t min_pts = static_cast<int64_t>(frame_pts_nom_ * (kMinSearchFrames - 1) + 2 * hw_pts_ + 24);
        const int64_t cadence = std::max<int64_t>(1, frame_pts_nom_ / 4);
        if (n_pts >= min_pts && (last_sweep_pt_ == 0 || latest_mf_pt - last_sweep_pt_ >= cadence)) {
            last_sweep_pt_ = latest_mf_pt;
            run_period_sweep(latest_mf_pt);
        }
    } else if (state_ == DSP_SP_VERIFYING || state_ == DSP_SP_CANDIDATE) {
        step_verifying(latest_mf_pt, enable_step_track, out_period_adj);
    } else if (state_ == DSP_SP_TRACKING) {
        step_tracking(latest_mf_pt, fast_branch_decoding, enable_step_track, out_period_adj);
    } else if (state_ == DSP_SP_RECOVERY) {
        step_recovery(latest_mf_pt, enable_step_track, out_period_adj);
    }
}

void SpAccumulator::report_fast_lock(
    double sp_input_sample,
    int32_t polarity,
    double phase_rad,
    int32_t reliability_pct,
    bool enable_step_track,
    PeriodAdjustment& out_period_adj,
    DspSpBranch branch
) {
    out_period_adj = PeriodAdjustment{};
    ensure_reference_profile();

    const int64_t sp_pt = static_cast<int64_t>(
        std::llround(sp_input_sample / (nominal_step_h_ * static_cast<double>(kEvalStep)))
    );

    const bool was_tracking = (state_ == DSP_SP_TRACKING);
    state_                 = DSP_SP_TRACKING;
    active_branch_         = branch;
    last_reject_reason_    = DSP_SP_REJECT_NONE;
    set_candidate_phase(phase_rad);
    cand_polarity_         = (polarity >= 0) ? 1 : -1;
    period_frozen_         = false;
    track_misses_          = 0;
    recovery_frames_       = 0;
    if (!was_tracking) rm_bad_streak_ = 0;
    last_confirmed_pt_     = sp_pt;
    last_mean_peak_        = static_cast<double>(std::clamp(reliability_pct, 0, 100)) / 100.0;
    pending_assisted_lock_ = AssistedLockEvent{};

    /* Extract de-rotated profile if still in history for unified diagnostics */
    if (sp_pt >= hist_base_pt_ + hw_pts_ &&
        sp_pt < hist_base_pt_ + static_cast<int64_t>(corr_i_hist_.size()) - hw_pts_) {
        std::array<double, kProfilePts53> p53{};
        extract_profile_53_at(sp_pt, cand_phase_cos_, cand_phase_sin_, cand_polarity_, p53);
        accum_profile_53_  = p53;
        has_accum_profile_ = true;
        const size_t local_c = static_cast<size_t>(sp_pt - hist_base_pt_);
        std::vector<double> rot_prof;
        eval_rot_sub_profile(local_c, cand_phase_cos_, cand_phase_sin_, rot_prof);
        last_profile_cos_ = std::max(0.0, sp_profile_signed_cosine(
            rot_prof.data() + hw_pts_,
            ref_sub_.data() + hw_pts_,
            hw_pts_
        ));
        const double bg = local_bg_rms(sp_pt);
        const double proj_mf = cand_phase_cos_ * mf_i_hist_[local_c] + cand_phase_sin_ * mf_q_hist_[local_c];
        last_z_score_ = (bg > 1e-12) ? (std::fabs(proj_mf) / bg) : 0.0;
    }

    const double t_obs_sec = (sp_input_sample / nominal_step_h_) * dt_virt_nom_sec_;
    record_confirmed_sp_and_fit_period(t_obs_sec, 1.0, enable_step_track, out_period_adj);
    forecast_center_pt_ = sp_pt + static_cast<int64_t>(std::llround(working_period_sec_ / dt_pt_sec_));
}

bool SpAccumulator::report_frame_rm_quality(const FrameRmQuality& q) {
    if (q.vector_count < 12 || state_ != DSP_SP_TRACKING) {
        return false;
    }

    /* Empirical RM(1,4) separation rules (verified on real ADS1282 & noise records):
     * - Strong centered signal (du=0):   SP~93%, RM1~95%, RM2~4%,  mrg~90%, rat~23.6
     * - Off-center stale phase (du=-6):  SP~80%, RM1~71%, RM2~39%, mrg~32%, rat~1.85
     * - Sidelobe lock (du=+/-13):        SP~58%, RM1~48%, RM2~41%, mrg~4-11%, rat~1.10-1.28
     * - Weak true signal (-12.8 dB):     SP~33%, RM1~33%, RM2~24%, mrg~7.4-9.5%, rat~1.34-1.43
     * - Pure noise / false lag:          SP<10%, RM1~19%, RM2~16%, mrg~3.3-5.3%, rat~1.22-1.28
     */
    const bool strong_sp = (q.sp_reliability_pct >= 50);
    const bool severe_sidelobe =
        strong_sp && (q.mean_margin_pct < 16.0 || q.mean_ratio < 1.50);
    const bool strong_offcenter =
        (q.sp_reliability_pct >= 75) &&
        (q.mean_margin_pct < 45.0 ||
         q.mean_ratio < 2.20 ||
         q.mean_best_pct < static_cast<double>(q.sp_reliability_pct) - 14.0);
    const bool weak_noise_like =
        (!strong_sp) && (q.mean_margin_pct < 5.5 && q.mean_ratio < 1.28);

    if (!severe_sidelobe && !strong_offcenter && !weak_noise_like) {
        if (strong_sp || q.mean_margin_pct >= 6.0 || q.mean_ratio >= 1.32) {
            rm_bad_streak_ = 0;
        }
        return false;
    }

    /* Protect working period fit from being polluted by a bad/sidelobe frame */
    if ((severe_sidelobe || strong_offcenter) && !confirmed_obs_.empty()) {
        confirmed_obs_.pop_back();
    }

    /* 1. Try immediate main-lobe re-centering in +/- 28 virtual samples (+/- 2.15 chips)
     * around the just-decoded SP if it is still inside rolling correlation history. */
    const int64_t n_pts = static_cast<int64_t>(mf_i_hist_.size());
    const int64_t max_valid_pt = hist_base_pt_ + n_pts - 1 - hw_pts_;
    if ((severe_sidelobe || strong_offcenter) &&
        last_confirmed_pt_ >= hist_base_pt_ + hw_pts_ &&
        last_confirmed_pt_ <= max_valid_pt) {
        const int64_t search_half_pts = 14; /* +/- 28 virtual samples (> +/- 1 chip = 13) */
        const int64_t lo = std::max<int64_t>(hist_base_pt_ + hw_pts_, last_confirmed_pt_ - search_half_pts);
        const int64_t hi = std::min<int64_t>(max_valid_pt, last_confirmed_pt_ + search_half_pts);
        const size_t lock_idx = static_cast<size_t>(last_confirmed_pt_ - hist_base_pt_);
        const double lock_proj = std::max(
            0.0,
            cand_phase_cos_ * mf_i_hist_[lock_idx] + cand_phase_sin_ * mf_q_hist_[lock_idx]
        );

        int64_t env_pt = last_confirmed_pt_;
        double  env_mf = -1.0;
        for (int64_t p = lo; p <= hi; ++p) {
            const size_t idx = static_cast<size_t>(p - hist_base_pt_);
            const double m = std::hypot(mf_i_hist_[idx], mf_q_hist_[idx]);
            if (m > env_mf) {
                env_mf = m;
                env_pt = p;
            }
        }

        if (env_mf > 1e-9 && std::llabs(env_pt - last_confirmed_pt_) >= 2 &&
            env_mf > lock_proj * 1.05) {
            const size_t env_local = static_cast<size_t>(env_pt - hist_base_pt_);
            const double env_phi = std::atan2(mf_q_hist_[env_local], mf_i_hist_[env_local]);
            const double env_bg = local_bg_rms(env_pt);
            const double env_z = (env_bg > 1e-12) ? (env_mf / env_bg) : 0.0;
            std::vector<double> env_prof;
            eval_rot_sub_profile(env_local, std::cos(env_phi), std::sin(env_phi), env_prof);
            const double env_cos = sp_profile_signed_cosine(
                env_prof.data() + hw_pts_,
                ref_sub_.data() + hw_pts_,
                hw_pts_
            );
            if (env_z >= 4.5 && env_cos >= 0.78) {
                set_candidate_phase(env_phi);
                last_confirmed_pt_ = env_pt;
                last_z_score_      = env_z;
                last_profile_cos_  = env_cos;
                std::array<double, kProfilePts53> p53{};
                extract_profile_53_at(env_pt, cand_phase_cos_, cand_phase_sin_, cand_polarity_, p53);
                accum_profile_53_  = p53;
                has_accum_profile_ = true;
                last_mean_peak_    = std::fabs(accum_profile_53_[kProfileHalfVirt]);
                confirmed_obs_.clear();
                confirmed_obs_.push_back({ 0, static_cast<double>(env_pt) * dt_pt_sec_, 1.0 });
                forecast_center_pt_ = env_pt + static_cast<int64_t>(std::llround(working_period_sec_ / dt_pt_sec_));
                rm_bad_streak_ = 0;
                return true;
            }
        }
    }

    /* 2. No valid main lobe nearby -> count bad RM frames and reject false SP hypothesis */
    ++rm_bad_streak_;
    const bool immediate_false_strong =
        severe_sidelobe && q.mean_margin_pct < 12.0 && q.mean_ratio < 1.38;
    const bool reject_strong = (severe_sidelobe || strong_offcenter) && (rm_bad_streak_ >= 2 || immediate_false_strong);
    const bool reject_weak   = weak_noise_like && (rm_bad_streak_ >= 3);

    if (reject_strong || reject_weak) {
        const int64_t latest_pt = hist_base_pt_ + static_cast<int64_t>(corr_i_hist_.size());
        if (last_confirmed_pt_ >= 0) {
            const double T_pts = std::max(1.0, working_period_sec_ / dt_pt_sec_);
            double tau_mod = std::fmod(static_cast<double>(last_confirmed_pt_), T_pts);
            if (tau_mod < 0.0) tau_mod += T_pts;
            ExclusionZone ez{};
            ez.tau_mod_pt   = tau_mod;
            ez.period_sec   = working_period_sec_;
            ez.expire_at_pt = latest_pt + 2LL * static_cast<int64_t>(frame_pts_nom_);
            exclusions_.push_back(ez);
            if (exclusions_.size() > 8) {
                exclusions_.erase(exclusions_.begin());
            }
        }

        state_                 = DSP_SP_SEARCH;
        active_branch_         = DSP_SP_BRANCH_NONE;
        last_reject_reason_    = DSP_SP_REJECT_VERIFY_FAILED;
        cand_polarity_         = 0;
        cand_phase_rad_        = 0.0;
        cand_phase_cos_        = 1.0;
        cand_phase_sin_        = 0.0;
        track_misses_          = 0;
        recovery_frames_       = 0;
        rm_bad_streak_         = 0;
        period_frozen_         = false;
        period_converged_      = false;
        confirmed_obs_.clear();
        has_accum_profile_     = false;
        accum_profile_53_.fill(0.0);
        pending_assisted_lock_ = AssistedLockEvent{};
        last_sweep_pt_         = latest_pt;
        return true;
    }

    return false;
}

bool SpAccumulator::take_assisted_lock(AssistedLockEvent& out_evt) {
    if (!pending_assisted_lock_.ready) return false;
    out_evt = pending_assisted_lock_;
    pending_assisted_lock_.ready = false;
    return true;
}

bool SpAccumulator::is_forecast_imminent(double current_input_sample) const {
    if (state_ != DSP_SP_VERIFYING && state_ != DSP_SP_TRACKING && state_ != DSP_SP_RECOVERY) {
        return false;
    }
    const double forecast_end_in =
        static_cast<double>(forecast_center_pt_ * kEvalStep + DSP_SYNC_SAMPLES + kProfileHalfVirt + 32)
        * nominal_step_h_;
    const double forecast_start_in =
        static_cast<double>(forecast_center_pt_ * kEvalStep - 64)
        * nominal_step_h_;
    return (current_input_sample >= forecast_start_in) && (current_input_sample <= forecast_end_in + 64.0 * nominal_step_h_);
}

void SpAccumulator::get_status(DspSpSearchStatus& out_status) const {
    std::memset(&out_status, 0, sizeof(out_status));
    const int32_t span = (frame_pts_nom_ > 0)
        ? static_cast<int32_t>(corr_i_hist_.size() / static_cast<size_t>(frame_pts_nom_))
        : 0;
    const double est_T = (state_ == DSP_SP_VERIFYING || state_ == DSP_SP_CANDIDATE)
                             ? cand_period_sec_
                             : working_period_sec_;

    int32_t phase_deg_x10 = 0;
    if (state_ != DSP_SP_SEARCH && cand_polarity_ != 0) {
        phase_deg_x10 = static_cast<int32_t>(std::llround(cand_phase_rad_ * (1800.0 / kPiSp)));
        if (phase_deg_x10 <= -1800) phase_deg_x10 = 1800;
        if (phase_deg_x10 >   1800) phase_deg_x10 = 1800;
    }

    out_status.state                 = static_cast<int32_t>(state_);
    out_status.active_branch         = static_cast<int32_t>(active_branch_);
    out_status.usable_frames         = std::min<int32_t>(span, kMaxAccumFrames);
    out_status.span_frames           = span;
    out_status.polarity              = cand_polarity_;
    out_status.verify_hits           = verify_hits_;
    out_status.verify_misses         = verify_misses_;
    out_status.period_frozen         = period_frozen_ ? 1 : 0;
    out_status.nominal_period_sec    = spec_.t0_sec;
    out_status.estimated_period_sec  = est_T;
    out_status.drift_ppm             = (spec_.t0_sec > 0.0) ? (1e6 * (est_T - spec_.t0_sec) / spec_.t0_sec) : 0.0;
    out_status.delta_t_max_sec       = spec_.delta_t_max_sec;
    out_status.profile_z_score       = last_z_score_;
    out_status.profile_cosine        = last_profile_cos_;
    out_status.competitor_ratio      = last_competitor_ratio_;
    out_status.accum_mean_peak       = last_mean_peak_;
    out_status.last_reject_reason    = static_cast<int32_t>(last_reject_reason_);
    out_status.channel_phase_deg_x10 = phase_deg_x10;
}

int32_t SpAccumulator::get_accum_profile(double* out_profile, int32_t capacity) const {
    if (!out_profile || capacity < kProfilePts53) return DSP_ERR_INVALID_ARG;
    if (!has_accum_profile_) return 0;
    std::copy(accum_profile_53_.begin(), accum_profile_53_.end(), out_profile);
    return kProfilePts53;
}

} // namespace dsp
