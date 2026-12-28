#ifndef DSP_MEASUREMENT_HISTORY_HPP
#define DSP_MEASUREMENT_HISTORY_HPP

#include "../include/dsp_core_api.h"
#include <deque>
#include <vector>

namespace dsp {

/**
 * Isolated per-instance confirmed reference history and inclination forecast model
 * (RM_CONTEXT_DECODING_SPEC v0.1 §4).
 *
 * Strictly separates:
 * - Reference history (confirmed direct measurements only, ring up to capacity),
 * - Shift confirmation buffer (prevents permanent rejection of genuine dogleg/turn),
 * - Consecutive proposal counter (decays history weight after 2nd proposal, pauses after 3rd).
 */
class MeasurementHistory {
public:
    struct Record {
        int32_t frame_number{-1};
        int32_t segment_id{0};
        int64_t timestamp_us{0};
        double  md_m{0.0};
        bool    md_valid{false};
        double  zu_deg{0.0};
    };

    struct Forecast {
        bool     available{false};
        bool     stale{false};
        bool     no_md{false};
        bool     discontinuity_blocked{false};
        int32_t  ref_frame_number{-1};
        int32_t  history_count{0};
        double   z_pred_deg{0.0};
        double   sigma_z_deg{0.0};
        double   ref_md_m{0.0};
        double   ref_age_sec{0.0};
        double   effective_w_hist{0.0};
    };

    MeasurementHistory() = default;

    void configure(const DspRmContextConfig& cfg);
    void reset();
    void on_discontinuity();

    /** Compute forecast snapshot strictly BEFORE evaluating the current frame (§4). */
    Forecast forecast_for(
        int32_t frame_number,
        int32_t segment_id,
        double measured_depth_m,
        bool md_valid,
        int64_t timestamp_us
    ) const;

    /**
     * Record a confirmed direct strong measurement after frame evaluation (§4, §4.2).
     * Returns true if a sustained shift caused the reference buffer to re-initialize.
     */
    bool record_confirmed_direct(
        int32_t frame_number,
        int32_t segment_id,
        double measured_depth_m,
        bool md_valid,
        int64_t timestamp_us,
        double zu_deg,
        const Forecast& prior_forecast
    );

    /** Record that a contextual recovery proposal occurred without direct confirmation (§4.2). */
    void record_proposal();

    /** Rejections/ambiguities between proposals do NOT reset consecutive proposal counter (§4.2). */
    int32_t consecutive_proposals() const { return consecutive_proposals_; }
    int32_t count() const { return static_cast<int32_t>(ref_ring_.size()); }
    bool    proposals_paused() const {
        return cfg_.max_consecutive_proposals > 0 &&
               consecutive_proposals_ >= cfg_.max_consecutive_proposals;
    }

private:
    DspRmContextConfig cfg_{};
    std::deque<Record> ref_ring_;
    std::vector<Record> shift_pending_;
    int32_t consecutive_proposals_{0};
    bool    suspended_by_discontinuity_{false};
    int32_t last_seen_frame_{-1};
    int32_t last_seen_segment_{0};

    double compute_mad_sigma() const;
    bool   try_compute_median_slope(double& out_slope_deg_per_m) const;
};

} // namespace dsp

#endif /* DSP_MEASUREMENT_HISTORY_HPP */
