#include "measurement_history.hpp"

#include <algorithm>
#include <cmath>
#include <limits>
#include <vector>

namespace dsp {

namespace {
constexpr double kNaN = std::numeric_limits<double>::quiet_NaN();

inline bool is_fin(double x) { return std::isfinite(x); }

double compute_median(std::vector<double>& vals) {
    if (vals.empty()) return 0.0;
    std::sort(vals.begin(), vals.end());
    const size_t n = vals.size();
    if ((n & 1u) != 0u) return vals[n / 2];
    return 0.5 * (vals[n / 2 - 1] + vals[n / 2]);
}
} // namespace

void MeasurementHistory::configure(const DspRmContextConfig& cfg) {
    cfg_ = cfg;
    const size_t cap = static_cast<size_t>(std::max<int32_t>(1, cfg_.history_capacity));
    while (ref_ring_.size() > cap) {
        ref_ring_.pop_front();
    }
}

void MeasurementHistory::reset() {
    ref_ring_.clear();
    shift_pending_.clear();
    consecutive_proposals_      = 0;
    suspended_by_discontinuity_ = false;
    last_seen_frame_            = -1;
    last_seen_segment_          = 0;
}

void MeasurementHistory::on_discontinuity() {
    /* §4.2: Suspend history until a new direct strong reference arrives.
     * On a brand-new engine with no prior frames seen yet, keep NO_HISTORY semantics. */
    const bool had_prior_stream = !ref_ring_.empty() || !shift_pending_.empty() || last_seen_frame_ >= 0;
    ref_ring_.clear();
    shift_pending_.clear();
    if (had_prior_stream) {
        suspended_by_discontinuity_ = true;
    }
}

double MeasurementHistory::compute_mad_sigma() const {
    const double floor_s = (is_fin(cfg_.sigma_z_min_deg) && cfg_.sigma_z_min_deg > 0.0)
                               ? cfg_.sigma_z_min_deg
                               : 0.20;
    const double init_s  = (is_fin(cfg_.sigma_z_init_deg) && cfg_.sigma_z_init_deg > 0.0)
                               ? cfg_.sigma_z_init_deg
                               : 0.50;
    if (ref_ring_.size() < 3) {
        return std::max(floor_s, init_s);
    }
    std::vector<double> zs;
    zs.reserve(ref_ring_.size());
    for (const auto& r : ref_ring_) zs.push_back(r.zu_deg);
    const double med = compute_median(zs);
    std::vector<double> abs_dev;
    abs_dev.reserve(zs.size());
    for (double z : zs) abs_dev.push_back(std::fabs(z - med));
    const double mad = compute_median(abs_dev);
    const double mad_sigma = 1.4826 * mad;
    return std::max(floor_s, mad_sigma);
}

bool MeasurementHistory::try_compute_median_slope(double& out_slope_deg_per_m) const {
    out_slope_deg_per_m = 0.0;
    if (cfg_.use_trend == 0 || ref_ring_.size() < 3) return false;

    const double min_dmd = (is_fin(cfg_.min_trend_dmd_m) && cfg_.min_trend_dmd_m > 0.0)
                               ? cfg_.min_trend_dmd_m
                               : 2.0;
    /* Collect recent tail with monotonically increasing valid MD */
    std::vector<const Record*> pts;
    pts.reserve(ref_ring_.size());
    for (const auto& r : ref_ring_) {
        if (!r.md_valid || !is_fin(r.md_m)) continue;
        if (!pts.empty() && r.md_m < pts.back()->md_m - 0.1) {
            /* Tripping up / non-monotonic MD disables trend continuation (§4.1) */
            return false;
        }
        pts.push_back(&r);
    }
    if (pts.size() < 3) return false;

    std::vector<double> slopes;
    for (size_t i = 0; i < pts.size(); ++i) {
        for (size_t j = i + 1; j < pts.size(); ++j) {
            const double dmd = pts[j]->md_m - pts[i]->md_m;
            if (dmd >= min_dmd) {
                slopes.push_back((pts[j]->zu_deg - pts[i]->zu_deg) / dmd);
            }
        }
    }
    if (slopes.empty()) return false;
    out_slope_deg_per_m = compute_median(slopes);
    return is_fin(out_slope_deg_per_m);
}

MeasurementHistory::Forecast MeasurementHistory::forecast_for(
    int32_t frame_number,
    int32_t segment_id,
    double measured_depth_m,
    bool md_valid,
    int64_t timestamp_us
) const {
    Forecast f{};
    f.z_pred_deg       = kNaN;
    f.sigma_z_deg      = kNaN;
    f.ref_md_m         = kNaN;
    f.ref_age_sec      = kNaN;
    f.history_count    = static_cast<int32_t>(ref_ring_.size());
    f.no_md            = !(md_valid && is_fin(measured_depth_m));
    f.discontinuity_blocked = suspended_by_discontinuity_;

    if (suspended_by_discontinuity_ || ref_ring_.empty()) {
        return f;
    }

    const Record& ref = ref_ring_.back();
    /* Segment discontinuity check (§4.2) */
    if (segment_id != ref.segment_id) {
        f.discontinuity_blocked = true;
        return f;
    }

    f.ref_frame_number = ref.frame_number;
    f.ref_md_m         = ref.md_valid ? ref.md_m : kNaN;

    /* Check elapsed time & staleness (§4.1) */
    double age_sec = kNaN;
    if (timestamp_us > 0 && ref.timestamp_us > 0) {
        if (timestamp_us < ref.timestamp_us) {
            /* Backward time jump -> treat as discontinuity (§4.2) */
            f.discontinuity_blocked = true;
            return f;
        }
        age_sec = static_cast<double>(timestamp_us - ref.timestamp_us) * 1e-6;
        f.ref_age_sec = age_sec;
        if (cfg_.ref_max_age_sec > 0.0 && age_sec > cfg_.ref_max_age_sec) {
            f.stale = true;
            return f;
        }
    } else if (cfg_.ref_max_age_sec <= 0.0) {
        /* §4.1: If no staleness age bound is set, do not carry reference across skipped frames */
        if (frame_number > ref.frame_number + 1) {
            f.stale = true;
            return f;
        }
    }

    /* Check MD separation & tripping up (§4.1) */
    double dmd = kNaN;
    bool tripping_up = false;
    if (md_valid && is_fin(measured_depth_m) && ref.md_valid && is_fin(ref.md_m)) {
        dmd = measured_depth_m - ref.md_m;
        if (dmd < -0.5) {
            tripping_up = true;
        }
        if (cfg_.ref_max_delta_md_m > 0.0 && std::fabs(dmd) > cfg_.ref_max_delta_md_m) {
            f.stale = true;
            return f;
        }
    }

    /* Compute forecast Z_pred */
    double z_pred = ref.zu_deg;
    double slope = 0.0;
    if (!tripping_up && is_fin(dmd) && dmd > 0.0 && try_compute_median_slope(slope)) {
        z_pred = std::clamp(ref.zu_deg + slope * dmd, 0.0, 102.375);
    }

    /* Grow uncertainty with MD distance and elapsed time (§4.1) */
    double sigma_z = compute_mad_sigma();
    if (is_fin(dmd) && cfg_.sigma_z_growth_deg_per_30m > 0.0) {
        const double md_growth = (std::fabs(dmd) / 30.0) * cfg_.sigma_z_growth_deg_per_30m;
        sigma_z = std::hypot(sigma_z, md_growth);
    }
    if (is_fin(age_sec) && cfg_.sigma_z_growth_deg_per_min > 0.0) {
        const double t_growth = (age_sec / 60.0) * cfg_.sigma_z_growth_deg_per_min;
        sigma_z = std::hypot(sigma_z, t_growth);
    }

    /* Effective history weight with consecutive-proposal decay (§4.2) */
    double eff_w = std::max(0.0, cfg_.w_hist);
    if (proposals_paused()) {
        eff_w = 0.0;
    } else if (consecutive_proposals_ >= 2) {
        eff_w *= 0.5;
    }

    f.available        = true;
    f.z_pred_deg       = z_pred;
    f.sigma_z_deg      = sigma_z;
    f.effective_w_hist = eff_w;
    return f;
}

bool MeasurementHistory::record_confirmed_direct(
    int32_t frame_number,
    int32_t segment_id,
    double measured_depth_m,
    bool md_valid,
    int64_t timestamp_us,
    double zu_deg,
    const Forecast& prior_forecast
) {
    if (!is_fin(zu_deg)) return false;

    /* Never double-count the same frame into reference history (§4) */
    if (!cfg_.allow_same_frame_reprocess &&
        frame_number == last_seen_frame_ &&
        segment_id == last_seen_segment_ &&
        !ref_ring_.empty()) {
        return false;
    }

    const Record rec{
        frame_number,
        segment_id,
        timestamp_us,
        (md_valid && is_fin(measured_depth_m)) ? measured_depth_m : kNaN,
        md_valid && is_fin(measured_depth_m),
        zu_deg
    };

    const size_t cap = static_cast<size_t>(std::max<int32_t>(1, cfg_.history_capacity));

    /* Clear discontinuity suspension on a clean confirmed direct measurement */
    if (suspended_by_discontinuity_ || ref_ring_.empty() || segment_id != ref_ring_.back().segment_id) {
        ref_ring_.clear();
        shift_pending_.clear();
        suspended_by_discontinuity_ = false;
        consecutive_proposals_      = 0;
        ref_ring_.push_back(rec);
        last_seen_frame_   = frame_number;
        last_seen_segment_ = segment_id;
        return false;
    }

    /* Check for sudden large jump vs prior reference (§4, §4.2):
     * Temporarily stage suspicious jumps; once confirm_shift_frames distinct strong frames
     * confirm the new level, re-initialize the reference ring on the new section! */
    const double sigma_ref = (prior_forecast.available && is_fin(prior_forecast.sigma_z_deg) && prior_forecast.sigma_z_deg > 0.0)
                                 ? prior_forecast.sigma_z_deg
                                 : compute_mad_sigma();
    const double pred_ref  = (prior_forecast.available && is_fin(prior_forecast.z_pred_deg))
                                 ? prior_forecast.z_pred_deg
                                 : ref_ring_.back().zu_deg;
    const double max_res   = (is_fin(cfg_.max_residual) && cfg_.max_residual > 0.0) ? cfg_.max_residual : 3.0;
    const double jump_tol  = std::max(1.5, max_res * sigma_ref);

    if (std::fabs(zu_deg - pred_ref) > jump_tol) {
        /* Keep coherent pending shift cluster or monotonic directional build ramp */
        if (!shift_pending_.empty()) {
            const Record& prev = shift_pending_.back();
            double step_tol = jump_tol;
            if (rec.md_valid && prev.md_valid) {
                const double step_dmd = std::fabs(rec.md_m - prev.md_m);
                /* Allow coherent monotonic kickoff ramps up to ~18 deg/30m (0.6 deg/m) */
                step_tol = std::max(step_tol, 0.6 * step_dmd);
            }
            if (std::fabs(zu_deg - prev.zu_deg) > step_tol) {
                shift_pending_.clear();
            }
        }
        shift_pending_.push_back(rec);
        last_seen_frame_   = frame_number;
        last_seen_segment_ = segment_id;

        const int32_t req = std::max<int32_t>(2, cfg_.confirm_shift_frames);
        if (static_cast<int32_t>(shift_pending_.size()) >= req) {
            ref_ring_.clear();
            for (const auto& s : shift_pending_) {
                ref_ring_.push_back(s);
                while (ref_ring_.size() > cap) ref_ring_.pop_front();
            }
            shift_pending_.clear();
            consecutive_proposals_ = 0;
            return true; /* Genuine trajectory shift re-initialized */
        }
        return false;
    }

    /* Normal consistent confirmed direct measurement */
    shift_pending_.clear();
    consecutive_proposals_ = 0;
    ref_ring_.push_back(rec);
    while (ref_ring_.size() > cap) ref_ring_.pop_front();
    last_seen_frame_   = frame_number;
    last_seen_segment_ = segment_id;
    return false;
}

void MeasurementHistory::record_proposal() {
    ++consecutive_proposals_;
}

} // namespace dsp
