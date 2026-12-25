#ifndef DSP_SP_ACCUMULATOR_HPP
#define DSP_SP_ACCUMULATOR_HPP

#include "../include/dsp_core_api.h"
#include "sp_timing_model.hpp"
#include "correlator.hpp"
#include "fir_resampler.hpp"

#include <array>
#include <cstdint>
#include <cstddef>
#include <vector>

namespace dsp {

/**
 * Production Accumulative Signed-Profile SP Search, Independent Unseen Verification,
 * and Cautious Period Tracking State Machine (SP_SEARCH_SPEC.md §3–§9, §12).
 *
 * Key invariants:
 * - Maintains an independent, fixed-nominal-step_h time scale so dynamic working H
 *   adjustments NEVER contaminate or mix coordinates in accumulative history (§4).
 * - Stores unrounded double correlation history C(t) and precomputed matched-filter
 *   responses against the calculated signed reference profile (§4, §5, §6.2).
 * - Freezes candidate (tau, T, polarity) before independent unseen verification (§8).
 * - Never updates working step_h from unconfirmed hypotheses or during Recovery (§9).
 * - Respects inherited legacy DELTA period bounds |T - T0| < DeltaT_max (§3).
 * - Supports manual sync cancellation with temporary hypothesis exclusion (§12).
 */
class SpAccumulator {
public:
    static constexpr int32_t kEvalStep        = 2;  /* Evaluate every 2 nominal virtual samples */
    static constexpr int32_t kProfileHalfVirt = 26; /* +/- 26 virtual samples (+/- 2 chips) */
    static constexpr int32_t kProfilePts53    = 53; /* 2 * 26 + 1 */
    static constexpr int32_t kMaxAccumFrames  = 16; /* Adaptive window cap */
    static constexpr int32_t kMinSearchFrames = 3;  /* Minimum frames before first candidate sweep */

    struct AssistedLockEvent {
        double first_sample{0.0};
        double period_samples{0.0};
        int32_t prior_count{0};
        bool    ready{false};
        double  sp_input_sample{0.0}; /* Exact SP start in engine input-sample coordinates */
        int32_t polarity{1};          /* Confirmed polarity (+1 or -1) */
        double  phase_rad{0.0};       /* Confirmed channel phase atan2(Q, I) in (-pi, +pi] */
        int32_t reliability_pct{0};   /* Accumulated peak % (for telemetry/display) */
        bool    has_profile{false};
        std::array<int32_t, kProfilePts53> profile_pct{};
    };

    struct PeriodAdjustment {
        bool    should_apply{false};
        double  new_step_h{1.0};
        double  max_rel_delta{0.0};
        int32_t drift_virt_id{0};
    };

    struct FrameRmQuality {
        int32_t vector_count{0};
        int32_t sp_reliability_pct{0};
        double  mean_best_pct{0.0};
        double  mean_second_pct{0.0};
        double  mean_margin_pct{0.0};
        double  mean_ratio{1.0};
        bool    was_fast_branch{false};
    };

    SpAccumulator();

    /**
     * Configure timing model & filter parameters.
     * Lightweight O(1) — caches calculated reference profile by (fs, carrier, ncod, lpf, hpf)
     * and builds it lazily on first stream push so dsp_configure() stays non-blocking (< 0.1 ms).
     */
    void configure(
        double sample_rate_hz,
        double carrier_freq_hz,
        int32_t format_id,
        int32_t ncod,
        int32_t source_type,
        bool pc_lpf_enabled,
        bool pc_hpf_enabled
    );

    /** Full reset of history, exclusions, and search state (SP_SEARCH_SPEC §12, §14). */
    void reset_history(DspSpRejectReason reason = DSP_SP_REJECT_NONE);

    /**
     * Manual sync cancel (§12): releases active lock/candidate and excludes its (tau, T)
     * temporarily so old history does not immediately re-lock.
     */
    void cancel_sync();

    /**
     * Feed a block of filtered input samples (already passed through PC/custom FIR filter).
     * Advances the fixed-nominal-scale I/Q correlation history and runs search / verification / tracking.
     * `enable_step_track`: whether confirmed period updates may suggest step_h adjustments.
     */
    void push_filtered(
        const double* filtered,
        size_t count,
        bool fast_branch_decoding,
        bool enable_step_track,
        PeriodAdjustment& out_period_adj
    );

    /**
     * Notify SpAccumulator that the Fast SP branch locked onto a strong SP (>= dcp_threshold)
     * at exact input-sample coordinate `sp_input_sample` with channel phase `phase_rad`.
     */
    void report_fast_lock(
        double sp_input_sample,
        int32_t polarity,
        double phase_rad,
        int32_t reliability_pct,
        bool enable_step_track,
        PeriodAdjustment& out_period_adj,
        DspSpBranch branch = DSP_SP_BRANCH_FAST
    );

    /**
     * Validate active SP hypothesis against decoded RM(1,4) vector quality for the
     * just-completed frame. Detects sidelobe / off-center / wrong-phase or pure-noise
     * false locks, re-centering onto a nearby true main-lobe crest when available or
     * rejecting & excluding the bad hypothesis cleanly.
     * Returns true if the hypothesis was re-centered or rejected.
     */
    bool report_frame_rm_quality(const FrameRmQuality& quality);

    /** Returns true if a confirmed assisted weak-SP lock is ready to hand off to DspEngine. */
    bool take_assisted_lock(AssistedLockEvent& out_evt);

    /**
     * Returns true when a frozen forecast window is imminent or active within `current_input_sample`,
     * instructing DspEngine to retain a small guard margin in virtual_buf so the SP is not discarded
     * before verification/tracking finishes evaluating its trailing sidelobes.
     */
    bool is_forecast_imminent(double current_input_sample) const;

    /** Populate public C ABI diagnostics snapshot (SP_SEARCH_SPEC §12). */
    void get_status(DspSpSearchStatus& out_status) const;

    /** Copy latest accumulated signed de-rotated profile A_N(u) over [-26..+26] (53 doubles). Returns 0 or 53. */
    int32_t get_accum_profile(double* out_profile, int32_t capacity) const;

    const SpTimingSpec& timing_spec() const { return spec_; }
    DspSpSearchState state() const { return state_; }
    DspSpBranch active_branch() const { return active_branch_; }
    bool is_period_converged() const {
        return period_converged_ && state_ == DSP_SP_TRACKING && !period_frozen_;
    }

private:
    struct ExclusionZone {
        double  tau_mod_pt{0.0};
        double  period_sec{0.0};
        int64_t expire_at_pt{0};
    };

    struct ConfirmedObs {
        int64_t k_index{0};
        double  t_sec{0.0};
        double  weight{1.0};
    };

    void ensure_reference_profile();
    void clear_runtime_state(bool clear_exclusions, DspSpRejectReason reason);
    void set_candidate_phase(double phase_rad);
    void advance_correlation_history();
    void run_period_sweep(int64_t latest_mf_pt);
    void step_verifying(int64_t latest_mf_pt, bool enable_step_track, PeriodAdjustment& out_adj);
    void step_tracking(int64_t latest_mf_pt, bool fast_branch_decoding, bool enable_step_track, PeriodAdjustment& out_adj);
    void step_recovery(int64_t latest_mf_pt, bool enable_step_track, PeriodAdjustment& out_adj);
    void record_confirmed_sp_and_fit_period(
        double t_obs_sec,
        double quality_weight,
        bool enable_step_track,
        PeriodAdjustment& out_adj
    );
    bool is_excluded(int64_t tau_abs_pt, double period_sec, int64_t latest_pt) const;
    double local_bg_rms(int64_t exclude_center_pt) const;
    void eval_rot_sub_profile(
        size_t local_center,
        double phase_cos,
        double phase_sin,
        std::vector<double>& out_prof
    ) const;
    void extract_profile_53_at(
        int64_t center_pt,
        double phase_cos,
        double phase_sin,
        int32_t display_polarity,
        std::array<double, kProfilePts53>& out_prof
    ) const;
    void populate_assisted_lock(int64_t sp_pt, int32_t polarity, double phase_rad, double mean_peak_abs);

    /* Configuration & cached reference profile key */
    double  sample_rate_hz_{250.0};
    double  carrier_freq_hz_{5.0};
    int32_t format_id_{DSP_FMT_STD_GK};
    int32_t ncod_{0};
    int32_t source_type_{DSP_SRC_LEGACY_SERIAL};
    bool    pc_lpf_enabled_{false};
    bool    pc_hpf_enabled_{false};

    bool    ref_dirty_{true};
    double  ref_key_fs_{-1.0};
    double  ref_key_carrier_{-1.0};
    int32_t ref_key_ncod_{-1};
    int32_t ref_key_source_type_{-1};
    bool    ref_key_lpf_{false};
    bool    ref_key_hpf_{false};

    SpTimingSpec       spec_{};
    SpReferenceProfile ref_{};
    std::vector<double> ref_sub_; /* Subsampled reference on kEvalStep grid, length 2*hw_pts_+1 */
    double  ref_norm_{1.0};
    int32_t hw_pts_{kProfileHalfVirt / kEvalStep}; /* 13 */

    double  nominal_step_h_{1.0};
    double  dt_virt_nom_sec_{0.0};
    double  dt_pt_sec_{0.0};
    int32_t frame_pts_nom_{0};

    /* Fixed-nominal-scale frontend resampler & unrounded I/Q correlation history */
    VirtualGridResampler nominal_resampler_;
    SoftCorrelator       correlator_;
    std::vector<double>  nom_virt_buf_;
    int64_t              nom_virt_base_{0};
    int64_t              next_eval_virt_{0};

    std::vector<double>  corr_i_hist_; /* Unrounded C_I[pt] at kEvalStep nominal virtual samples */
    std::vector<double>  corr_q_hist_; /* Unrounded C_Q[pt] (+90 deg Hilbert) at kEvalStep nominal virtual samples */
    std::vector<double>  mf_i_hist_;   /* Matched filter on C_I against ref_sub / ref_norm */
    std::vector<double>  mf_q_hist_;   /* Matched filter on C_Q against ref_sub / ref_norm */
    int64_t              hist_base_pt_{0};
    int64_t              last_sweep_pt_{0};
    int64_t              total_input_samples_{0};

    /* State machine & frozen candidate/forecast */
    DspSpSearchState  state_{DSP_SP_SEARCH};
    DspSpBranch       active_branch_{DSP_SP_BRANCH_NONE};
    DspSpRejectReason last_reject_reason_{DSP_SP_REJECT_NONE};

    int64_t cand_tau_abs_pt_{0};
    double  cand_period_sec_{0.0};
    int32_t cand_polarity_{0};
    double  cand_phase_rad_{0.0};
    double  cand_phase_cos_{1.0};
    double  cand_phase_sin_{0.0};
    int32_t cand_span_frames_{0};
    int64_t forecast_center_pt_{0};
    int64_t last_confirmed_pt_{-1};

    int32_t verify_hits_{0};
    int32_t verify_misses_{0};
    int32_t verify_trials_{0};
    std::vector<double> verify_prof_sum_;
    double  verify_mf_sum_{0.0};

    int32_t track_misses_{0};
    int32_t recovery_frames_{0};
    int32_t rm_bad_streak_{0};

    /* Working period & cautious robust linear fit (SP_SEARCH_SPEC §9) */
    double  working_period_sec_{0.0};
    bool    period_frozen_{false};
    bool    period_converged_{false};
    std::vector<ConfirmedObs> confirmed_obs_;

    /* Diagnostics metrics & latest accumulated profile */
    double  last_z_score_{0.0};
    double  last_profile_cos_{0.0};
    double  last_competitor_ratio_{0.0};
    double  last_mean_peak_{0.0};
    bool    has_accum_profile_{false};
    std::array<double, kProfilePts53> accum_profile_53_{};

    /* Pending handoff to DspEngine */
    AssistedLockEvent pending_assisted_lock_{};

    /* Temporary exclusion list for manually cancelled or refuted hypotheses (§12) */
    std::vector<ExclusionZone> exclusions_;
};

} // namespace dsp

#endif /* DSP_SP_ACCUMULATOR_HPP */
