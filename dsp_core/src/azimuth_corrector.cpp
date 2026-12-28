#include "azimuth_corrector.hpp"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <limits>

namespace dsp {

namespace {
constexpr double kPi      = 3.14159265358979323846;
constexpr double kDeg2Rad = kPi / 180.0;
constexpr double kRad2Deg = 180.0 / kPi;
constexpr double kNaN     = std::numeric_limits<double>::quiet_NaN();

inline bool is_fin(double x) {
    return std::isfinite(x);
}

inline double rotor_deg_local(double up, double down) {
    return azimuth_wrap360(std::atan2(up, down) * kRad2Deg);
}

inline double resolve_az_deg_local(double hx, double hy, double hz, double rzu, double rotk) {
    const double up   = -hx * std::sin(rotk) - hy * std::cos(rotk);
    const double down = hz * std::sin(rzu) + std::cos(rzu) * (hx * std::cos(rotk) - hy * std::sin(rotk));
    return rotor_deg_local(up, down);
}

inline bool is_zts_inclinometry_format(int32_t format_id) {
    return format_id == DSP_FMT_STD_GK ||
           format_id == DSP_FMT_NDM_GK_RETR ||
           format_id == DSP_FMT_GK_RETR ||
           format_id == DSP_FMT_STD ||
           format_id == DSP_FMT_STD_RETR;
}

struct StdEval {
    bool   ok{false};
    double az_deg{kNaN};
    double denom_abs{0.0};
};

StdEval eval_standard_formula(
    double hx,
    double hy,
    double zu_deg,
    double otk_deg,
    double hop_nt,
    double dip_deg,
    double denom_eps
) {
    StdEval out{};
    const double rzu  = zu_deg * kDeg2Rad;
    const double rotk = otk_deg * kDeg2Rad;
    const double mnr  = (90.0 - dip_deg) * kDeg2Rad;
    const double sin_mnr = std::sin(mnr);
    if (std::fabs(sin_mnr) <= denom_eps) {
        return out;
    }

    const double cos_mnr = std::cos(mnr);
    const double n1 = (hx + std::sin(rzu) * std::cos(rotk) * cos_mnr * hop_nt) / sin_mnr;
    const double n2 = (hy - std::sin(rzu) * std::sin(rotk) * cos_mnr * hop_nt) / sin_mnr;
    const double k1 = std::cos(rzu) * std::cos(rotk);
    const double k2 = std::sin(rotk);
    const double k3 = std::cos(rzu) * std::sin(rotk);
    const double k4 = std::cos(rotk);
    const double denom = k1 * k4 + k2 * k3; /* algebraically cos(rzu) */
    out.denom_abs = std::fabs(denom);
    if (out.denom_abs <= denom_eps) {
        return out;
    }

    const double up1   = (n1 * k3 + n2 * k1) / -denom;
    const double down1 = (n1 * k4 - n2 * k2) / denom;
    const double horiz_mag = std::hypot(up1, down1);
    if (!is_fin(horiz_mag) || horiz_mag <= denom_eps * std::max(1.0, hop_nt)) {
        return out;
    }

    out.az_deg = rotor_deg_local(up1, down1);
    out.ok     = is_fin(out.az_deg);
    return out;
}

double propagate_standard_uncertainty(
    double base_az,
    double hx,
    double hy,
    double zu_deg,
    double otk_deg,
    double hop_nt,
    double dip_deg,
    const DspAzimuthConfig& cfg
) {
    auto perturb_delta = [&](auto&& fn, double step) -> double {
        if (!(step > 0.0)) return 0.0;
        const StdEval p = fn(+step);
        const StdEval m = fn(-step);
        if (p.ok && m.ok) {
            const double dp = azimuth_circ_dist(p.az_deg, base_az);
            const double dm = azimuth_circ_dist(m.az_deg, base_az);
            return std::max(0.5 * (dp + dm), std::max(dp, dm) * 0.75);
        }
        if (p.ok) return std::max(azimuth_circ_dist(p.az_deg, base_az), cfg.hard_uncertainty_deg * 2.0);
        if (m.ok) return std::max(azimuth_circ_dist(m.az_deg, base_az), cfg.hard_uncertainty_deg * 2.0);
        return cfg.hard_uncertainty_deg * 4.0;
    };

    const double d_hx  = perturb_delta([&](double d) { return eval_standard_formula(hx + d, hy, zu_deg, otk_deg, hop_nt, dip_deg, cfg.num_denom_eps); }, cfg.sigma_h_nt);
    const double d_hy  = perturb_delta([&](double d) { return eval_standard_formula(hx, hy + d, zu_deg, otk_deg, hop_nt, dip_deg, cfg.num_denom_eps); }, cfg.sigma_h_nt);
    const double d_zu  = perturb_delta([&](double d) { return eval_standard_formula(hx, hy, zu_deg + d, otk_deg, hop_nt, dip_deg, cfg.num_denom_eps); }, cfg.sigma_zu_deg);
    const double d_otk = perturb_delta([&](double d) { return eval_standard_formula(hx, hy, zu_deg, otk_deg + d, hop_nt, dip_deg, cfg.num_denom_eps); }, cfg.sigma_otk_deg);
    const double d_hop = perturb_delta([&](double d) { return eval_standard_formula(hx, hy, zu_deg, otk_deg, hop_nt + d, dip_deg, cfg.num_denom_eps); }, cfg.sigma_hop_nt);
    const double d_dip = perturb_delta([&](double d) { return eval_standard_formula(hx, hy, zu_deg, otk_deg, hop_nt, dip_deg + d, cfg.num_denom_eps); }, cfg.sigma_dip_deg);

    const double rss = std::sqrt(
        d_hx * d_hx + d_hy * d_hy + d_zu * d_zu +
        d_otk * d_otk + d_hop * d_hop + d_dip * d_dip
    );
    const double corr = std::max(1.0, cfg.input_corr_factor);
    return rss * corr;
}

struct NubtBranchEval {
    bool   ok{false};
    bool   hit_q_boundary{false};
    double az_deg{kNaN};
};

NubtBranchEval eval_nubt_branch(
    double hx,
    double hy,
    double zu_deg,
    double otk_deg,
    double hop_nt,
    double sign_hz,
    double q_eps
) {
    NubtBranchEval out{};
    const double q = hop_nt * hop_nt - (hx * hx + hy * hy);
    if (q < -q_eps) {
        out.hit_q_boundary = true;
        /* Evaluate fold azimuth at hz = 0 for bounded sensitivity assessment only; ok remains false! */
        out.az_deg = resolve_az_deg_local(hx, hy, 0.0, zu_deg * kDeg2Rad, otk_deg * kDeg2Rad);
        return out;
    }
    const double hz = (q > 0.0) ? (sign_hz * std::sqrt(q)) : 0.0;
    out.az_deg = resolve_az_deg_local(hx, hy, hz, zu_deg * kDeg2Rad, otk_deg * kDeg2Rad);
    out.ok     = is_fin(out.az_deg);
    return out;
}

double propagate_nubt_branch_uncertainty(
    double base_az,
    double hx,
    double hy,
    double zu_deg,
    double otk_deg,
    double hop_nt,
    double sign_hz,
    const DspAzimuthConfig& cfg,
    bool& out_low_q_sensitivity
) {
    out_low_q_sensitivity = false;

    auto perturb_delta = [&](auto&& fn, double step) -> double {
        if (!(step > 0.0)) return 0.0;
        const NubtBranchEval p = fn(+step);
        const NubtBranchEval m = fn(-step);
        if (p.hit_q_boundary || m.hit_q_boundary) {
            out_low_q_sensitivity = true;
        }
        double dp = is_fin(p.az_deg) ? azimuth_circ_dist(p.az_deg, base_az) : cfg.hard_uncertainty_deg * 2.0;
        double dm = is_fin(m.az_deg) ? azimuth_circ_dist(m.az_deg, base_az) : cfg.hard_uncertainty_deg * 2.0;
        if (p.hit_q_boundary && is_fin(p.az_deg)) {
            /* If 1-sigma perturbation pushes Q < 0, the opposite branch fold is within 1 sigma */
            dp = std::max(dp, 2.0 * dp);
        }
        if (m.hit_q_boundary && is_fin(m.az_deg)) {
            dm = std::max(dm, 2.0 * dm);
        }
        return std::max(0.5 * (dp + dm), std::max(dp, dm) * 0.85);
    };

    const double d_hx  = perturb_delta([&](double d) { return eval_nubt_branch(hx + d, hy, zu_deg, otk_deg, hop_nt, sign_hz, cfg.num_q_eps_nt2); }, cfg.sigma_h_nt);
    const double d_hy  = perturb_delta([&](double d) { return eval_nubt_branch(hx, hy + d, zu_deg, otk_deg, hop_nt, sign_hz, cfg.num_q_eps_nt2); }, cfg.sigma_h_nt);
    const double d_hop = perturb_delta([&](double d) { return eval_nubt_branch(hx, hy, zu_deg, otk_deg, hop_nt + d, sign_hz, cfg.num_q_eps_nt2); }, cfg.sigma_hop_nt);
    const double d_zu  = perturb_delta([&](double d) { return eval_nubt_branch(hx, hy, zu_deg + d, otk_deg, hop_nt, sign_hz, cfg.num_q_eps_nt2); }, cfg.sigma_zu_deg);
    const double d_otk = perturb_delta([&](double d) { return eval_nubt_branch(hx, hy, zu_deg, otk_deg + d, hop_nt, sign_hz, cfg.num_q_eps_nt2); }, cfg.sigma_otk_deg);

    const double rss = std::sqrt(
        d_hx * d_hx + d_hy * d_hy + d_hop * d_hop +
        d_zu * d_zu + d_otk * d_otk
    );
    const double corr = std::max(1.0, cfg.input_corr_factor);
    return rss * corr;
}

void init_nan_result(DspAzimuthResult& res) {
    std::memset(&res, 0, sizeof(res));
    res.status                        = DSP_AZ_STATUS_UNAVAILABLE;
    res.active_method                 = DSP_AZ_METHOD_NONE;
    res.requested_mode                = DSP_AZ_MODE_AUTO;
    res.measured_depth_m              = kNaN;
    res.raw_mag_az_deg                = kNaN;
    res.corr_mag_az_deg               = kNaN;
    res.true_az_deg                   = kNaN;
    res.grid_az_deg                   = kNaN;
    res.uncertainty_deg               = kNaN;
    res.std_mag_az_deg                = kNaN;
    res.std_uncertainty_deg           = kNaN;
    res.std_denom_abs                 = kNaN;
    res.nubt_q_nt2                    = kNaN;
    res.nubt_branch_pos_mag_deg       = kNaN;
    res.nubt_branch_neg_mag_deg       = kNaN;
    res.nubt_branch_pos_true_deg      = kNaN;
    res.nubt_branch_neg_true_deg      = kNaN;
    res.nubt_branch_pos_grid_deg      = kNaN;
    res.nubt_branch_neg_grid_deg      = kNaN;
    res.nubt_branch_pos_uncert_deg    = kNaN;
    res.nubt_branch_neg_uncert_deg    = kNaN;
    res.nubt_branch_separation_deg    = kNaN;
    res.nubt_uncertainty_deg          = kNaN;
    res.ref_az_used_mag_deg           = kNaN;
    res.ref_effective_uncertainty_deg = kNaN;
    res.ref_delta_md_m                = kNaN;
    res.ref_age_sec                   = kNaN;
    res.ref_dist_pos_deg              = kNaN;
    res.ref_dist_neg_deg              = kNaN;
    res.last_good_md_m                = kNaN;
    res.last_good_mag_az_deg          = kNaN;
    res.last_good_true_az_deg         = kNaN;
    res.last_good_grid_az_deg         = kNaN;
    res.last_good_uncertainty_deg     = kNaN;
}
} // namespace

double azimuth_wrap360(double deg) {
    if (!is_fin(deg)) return kNaN;
    double x = std::fmod(deg, 360.0);
    if (x < 0.0) x += 360.0;
    if (x >= 360.0 || x == 0.0) x = 0.0; /* eliminate -0.0 and 360.0 */
    return x;
}

double azimuth_wrap180(double deg) {
    if (!is_fin(deg)) return kNaN;
    double x = std::fmod(deg + 180.0, 360.0);
    if (x < 0.0) x += 360.0;
    x -= 180.0;
    if (x <= -180.0) x = 180.0;
    return x;
}

double azimuth_circ_dist(double a_deg, double b_deg) {
    if (!is_fin(a_deg) || !is_fin(b_deg)) return kNaN;
    return std::fabs(azimuth_wrap180(a_deg - b_deg));
}

void azimuth_config_default(DspAzimuthConfig* cfg) {
    if (!cfg) return;
    std::memset(cfg, 0, sizeof(*cfg));
    cfg->struct_version                   = DSP_AZIMUTH_ABI_VERSION;
    cfg->method_mode                      = DSP_AZ_MODE_AUTO;
    cfg->require_static_mode              = 0;
    cfg->require_confirmed_well_params    = 0;
    cfg->well_params_confirmed            = 0;
    cfg->grid_convergence_sign            = -1; /* WITSML/ISCWSA: Grid = True - Convergence */
    cfg->uncertainty_calibrated           = 0;  /* Pre-trial engineering estimate */
    cfg->min_rel_pct                      = 55;

    cfg->ref_hop_nt                       = 46500.0;
    cfg->ref_dip_deg                      = 71.0;
    cfg->ref_dec_deg                      = 0.0;
    cfg->meridian_convergence_deg         = 0.0;
    cfg->ref_g_total                      = 1.0;

    cfg->operator_ref_valid               = 0;
    cfg->operator_ref_frame               = DSP_AZ_FRAME_TRUE;
    cfg->operator_ref_az_deg              = 0.0;
    cfg->operator_ref_uncertainty_deg     = 5.0;
    cfg->operator_ref_md_m                = kNaN;
    cfg->operator_ref_time_us             = 0;

    /* Pre-trial engineering input uncertainties (§4, §7) */
    cfg->sigma_h_nt                       = 60.0;
    cfg->sigma_zu_deg                     = 0.10;
    cfg->sigma_otk_deg                    = 0.30;
    cfg->sigma_hop_nt                     = 100.0;
    cfg->sigma_dip_deg                    = 0.15;
    cfg->sigma_dec_deg                    = 0.20;
    cfg->sigma_conv_deg                   = 0.05;
    cfg->input_corr_factor                = 1.15;

    /* Numerical rounding guards (strictly separate from physical tolerances) */
    cfg->num_denom_eps                    = 1e-9;
    cfg->num_q_eps_nt2                    = 1e-3;

    /* Experimental physical, switching & branch thresholds (§2, §3, §4, §7) */
    cfg->min_inclination_deg              = 2.0;
    cfg->std_warn_inclination_deg         = 70.0;
    cfg->working_uncertainty_deg          = 2.0;
    cfg->hard_uncertainty_deg             = 5.0;
    cfg->switch_hysteresis_deg            = 0.35;
    cfg->switch_confirm_frames            = 2;
    cfg->nubt_branch_resolve_deg          = 1.5;
    cfg->nubt_max_ref_distance_deg        = 35.0;
    cfg->nubt_branch_margin_sigma         = 2.0;
    cfg->ref_max_age_sec                  = 3600.0;
    cfg->ref_max_delta_md_m               = 150.0;
    cfg->ref_uncertainty_growth_deg_per_30m = 3.0;
    cfg->g_warn_tol_g                     = 0.015;
    cfg->g_hard_tol_g                     = 0.050;
    cfg->max_dls_az_deg_per_30m           = 15.0;
    cfg->axial_h_warn_nt                  = 1500.0;
    cfg->axial_dip_warn_deg               = 2.0;
}

AzimuthCorrector::AzimuthCorrector() {
    azimuth_config_default(&cfg_);
    init_nan_result(last_result_);
}

void AzimuthCorrector::configure(const DspAzimuthConfig& cfg) {
    const bool mode_changed = (cfg_.method_mode != cfg.method_mode);
    const bool ref_params_changed =
        (std::fabs(cfg_.ref_hop_nt - cfg.ref_hop_nt) > 1e-6) ||
        (std::fabs(cfg_.ref_dip_deg - cfg.ref_dip_deg) > 1e-6) ||
        (std::fabs(cfg_.ref_dec_deg - cfg.ref_dec_deg) > 1e-6) ||
        (std::fabs(cfg_.meridian_convergence_deg - cfg.meridian_convergence_deg) > 1e-6) ||
        (cfg_.grid_convergence_sign != cfg.grid_convergence_sign);

    cfg_ = cfg;
    if (cfg_.struct_version == 0u) cfg_.struct_version = DSP_AZIMUTH_ABI_VERSION;
    if (cfg_.grid_convergence_sign != 1 && cfg_.grid_convergence_sign != -1) cfg_.grid_convergence_sign = -1;
    if (cfg_.switch_confirm_frames < 1) cfg_.switch_confirm_frames = 1;
    if (cfg_.input_corr_factor < 1.0 || !is_fin(cfg_.input_corr_factor)) cfg_.input_corr_factor = 1.0;
    if (cfg_.num_denom_eps <= 0.0 || !is_fin(cfg_.num_denom_eps)) cfg_.num_denom_eps = 1e-9;
    if (cfg_.num_q_eps_nt2 < 0.0 || !is_fin(cfg_.num_q_eps_nt2)) cfg_.num_q_eps_nt2 = 1e-3;
    ++config_version_;

    if (mode_changed || ref_params_changed) {
        pending_switch_method_ = DSP_AZ_METHOD_NONE;
        pending_switch_count_  = 0;
        if (cfg_.method_mode == DSP_AZ_MODE_MANUAL_STANDARD) {
            active_method_state_ = DSP_AZ_METHOD_STANDARD;
        } else if (cfg_.method_mode == DSP_AZ_MODE_MANUAL_NUBT) {
            active_method_state_ = DSP_AZ_METHOD_NUBT;
        }
    }
}

void AzimuthCorrector::on_pga_change() {
    /* §6: Preserve last_good with its original time/MD, but discard pending transition confirmations */
    pending_switch_method_ = DSP_AZ_METHOD_NONE;
    pending_switch_count_  = 0;
}

void AzimuthCorrector::reset(bool clear_last_good) {
    active_method_state_   = DSP_AZ_METHOD_NONE;
    pending_switch_method_ = DSP_AZ_METHOD_NONE;
    pending_switch_count_  = 0;
    last_frame_number_     = -1;
    last_timestamp_us_     = 0;
    prev_ref_              = CarriedReference{};
    if (clear_last_good) {
        last_good_ = LastGoodSnapshot{};
    }
    init_nan_result(last_result_);
    populate_last_good(last_result_);
    has_result_ = false;
}

void AzimuthCorrector::populate_last_good(DspAzimuthResult& res) const {
    res.has_last_good               = last_good_.valid ? 1 : 0;
    res.last_good_method            = last_good_.method;
    res.last_good_status            = last_good_.status;
    res.last_good_frame_number      = last_good_.frame_number;
    res.last_good_timestamp_us      = last_good_.timestamp_us;
    res.last_good_md_m              = last_good_.valid ? last_good_.md_m : kNaN;
    res.last_good_mag_az_deg        = last_good_.valid ? last_good_.mag_az_deg : kNaN;
    res.last_good_true_az_deg       = last_good_.valid ? last_good_.true_az_deg : kNaN;
    res.last_good_grid_az_deg       = last_good_.valid ? last_good_.grid_az_deg : kNaN;
    res.last_good_uncertainty_deg   = last_good_.valid ? last_good_.uncertainty_deg : kNaN;
}

double AzimuthCorrector::to_true(double mag_deg) const {
    if (!is_fin(mag_deg) || !is_fin(cfg_.ref_dec_deg)) return kNaN;
    return azimuth_wrap360(mag_deg + cfg_.ref_dec_deg);
}

double AzimuthCorrector::to_grid(double true_deg) const {
    if (!is_fin(true_deg) || !is_fin(cfg_.meridian_convergence_deg)) return kNaN;
    const double sgn = (cfg_.grid_convergence_sign >= 0) ? 1.0 : -1.0;
    return azimuth_wrap360(true_deg + sgn * cfg_.meridian_convergence_deg);
}

double AzimuthCorrector::ref_to_mag(double ref_az_deg, int32_t frame) const {
    if (!is_fin(ref_az_deg)) return kNaN;
    const double sgn = (cfg_.grid_convergence_sign >= 0) ? 1.0 : -1.0;
    switch (frame) {
        case DSP_AZ_FRAME_MAGNETIC:
            return azimuth_wrap360(ref_az_deg);
        case DSP_AZ_FRAME_TRUE:
            return is_fin(cfg_.ref_dec_deg) ? azimuth_wrap360(ref_az_deg - cfg_.ref_dec_deg) : kNaN;
        case DSP_AZ_FRAME_GRID:
            return (is_fin(cfg_.ref_dec_deg) && is_fin(cfg_.meridian_convergence_deg))
                       ? azimuth_wrap360(ref_az_deg - sgn * cfg_.meridian_convergence_deg - cfg_.ref_dec_deg)
                       : kNaN;
        default:
            return kNaN;
    }
}

void AzimuthCorrector::process(const DspAzimuthObservation& obs, DspAzimuthResult& res) {
    init_nan_result(res);
    res.requested_mode         = cfg_.method_mode;
    res.config_version         = config_version_;
    res.frame_number           = obs.frame_number;
    res.timestamp_us           = obs.timestamp_us;
    res.measured_depth_m       = obs.measured_depth_m;
    res.uncertainty_calibrated = cfg_.uncertainty_calibrated ? 1 : 0;
    populate_last_good(res);

    uint64_t common_hard = DSP_AZ_REASON_NONE;
    uint64_t common_warn = DSP_AZ_REASON_NONE;
    if (!cfg_.uncertainty_calibrated) {
        common_warn |= DSP_AZ_REASON_UNCERTAINTY_UNCALIBRATED;
    }

    /* 1. Format & input completeness / finiteness checks (§4.1) */
    if (!is_zts_inclinometry_format(obs.format_id)) {
        common_hard |= DSP_AZ_REASON_UNSUPPORTED_FORMAT;
    }

    const bool inputs_finite =
        is_fin(obs.zu_deg) && is_fin(obs.otk_stat_deg) && is_fin(obs.g_total) &&
        is_fin(obs.hx_nt) && is_fin(obs.hy_nt) && is_fin(obs.hz_nt);
    const bool inputs_in_range =
        inputs_finite &&
        (obs.zu_deg >= 0.0 && obs.zu_deg <= 180.0) &&
        (obs.otk_stat_deg >= 0.0 && obs.otk_stat_deg <= 360.0) &&
        (obs.g_total > 0.1 && obs.g_total < 5.0);

    const double h_total = inputs_finite
        ? std::sqrt(obs.hx_nt * obs.hx_nt + obs.hy_nt * obs.hy_nt + obs.hz_nt * obs.hz_nt)
        : 0.0;

    if (!obs.fields_complete || !inputs_in_range || h_total <= 1e-6) {
        common_hard |= DSP_AZ_REASON_INCOMPLETE_FRAME;
    }

    /* Compute independent raw magnetic azimuth whenever raw inputs are usable (§2, §5) */
    const double rzu  = inputs_in_range ? (obs.zu_deg * kDeg2Rad) : 0.0;
    const double rotk = inputs_in_range ? (azimuth_wrap360(obs.otk_stat_deg) * kDeg2Rad) : 0.0;
    if (obs.fields_complete && inputs_in_range && h_total > 1e-6 &&
        std::fabs(std::sin(rzu)) > cfg_.num_denom_eps) {
        const double gx_u = -std::sin(rzu) * std::cos(rotk);
        const double gy_u =  std::sin(rzu) * std::sin(rotk);
        const double gz_u =  std::cos(rzu);
        const double up   = -obs.hx_nt * gy_u + obs.hy_nt * gx_u;
        const double down = obs.hz_nt - gz_u * (obs.hx_nt * gx_u + obs.hy_nt * gy_u + obs.hz_nt * gz_u);
        if (std::hypot(up, down) > cfg_.num_denom_eps * h_total) {
            res.raw_mag_az_deg = rotor_deg_local(up, down);
        }
    }

    /* 2. Reception quality & discontinuity checks (§4.2, §6) */
    if (obs.crc_valid == 0 || obs.min_incl_rel_pct < cfg_.min_rel_pct) {
        common_hard |= DSP_AZ_REASON_LOW_RECEPTION_REL;
    }
    if (obs.had_discontinuity != 0) {
        common_hard |= DSP_AZ_REASON_SIGNAL_DISCONTINUITY;
    }

    /* 3. Physical suitability checks (§4.3) */
    if (obs.qual_stat != 0) {
        /* ZBT-AMK convention: QUAL_STAT == 1 means downhole error / poor static quality */
        common_hard |= DSP_AZ_REASON_BAD_QUAL_STAT;
    }
    if (obs.is_static_mode == 0) {
        if (cfg_.require_static_mode != 0) {
            common_hard |= DSP_AZ_REASON_NON_STATIC_MODE;
        } else {
            common_warn |= DSP_AZ_REASON_NON_STATIC_MODE;
        }
    }
    if (obs.h_saturated != 0) {
        common_hard |= DSP_AZ_REASON_SENSOR_RANGE_SAT;
    }

    /* 4. Reference geophysical parameters validation (§1, §4.4) */
    const bool ref_params_valid =
        is_fin(cfg_.ref_hop_nt) && (cfg_.ref_hop_nt >= 5000.0 && cfg_.ref_hop_nt <= 100000.0) &&
        is_fin(cfg_.ref_dip_deg) && (std::fabs(cfg_.ref_dip_deg) < 89.5) &&
        is_fin(cfg_.ref_dec_deg) && (std::fabs(cfg_.ref_dec_deg) <= 180.0) &&
        is_fin(cfg_.meridian_convergence_deg) && (std::fabs(cfg_.meridian_convergence_deg) <= 45.0) &&
        is_fin(cfg_.ref_g_total) && (cfg_.ref_g_total >= 0.8 && cfg_.ref_g_total <= 1.2);

    if (!ref_params_valid) {
        common_hard |= DSP_AZ_REASON_REF_PARAMS_INVALID;
    }
    if (cfg_.well_params_confirmed == 0) {
        if (cfg_.require_confirmed_well_params != 0) {
            common_hard |= DSP_AZ_REASON_REF_PARAMS_UNCONFIRMED;
        } else {
            common_warn |= DSP_AZ_REASON_REF_PARAMS_UNCONFIRMED;
        }
    }

    if (inputs_in_range && ref_params_valid) {
        const double g_err = std::fabs(obs.g_total - cfg_.ref_g_total);
        if (g_err > cfg_.g_hard_tol_g) {
            common_hard |= DSP_AZ_REASON_SENSOR_RANGE_SAT;
        } else if (g_err > cfg_.g_warn_tol_g) {
            common_warn |= DSP_AZ_REASON_G_MODULUS_WARN;
        }
    }

    /* 5. Vertical degeneracy & model-aware magnetic consistency (§4.5, §4.6) */
    if (inputs_in_range) {
        if (obs.zu_deg < cfg_.min_inclination_deg ||
            obs.zu_deg > (180.0 - cfg_.min_inclination_deg)) {
            common_hard |= DSP_AZ_REASON_NEAR_VERTICAL;
        }
    }

    if (inputs_in_range && ref_params_valid && h_total > 1e-6) {
        const double gx_u = -std::sin(rzu) * std::cos(rotk);
        const double gy_u =  std::sin(rzu) * std::sin(rotk);
        const double gz_u =  std::cos(rzu);
        const double dot_gh = std::clamp((obs.hx_nt * gx_u + obs.hy_nt * gy_u + obs.hz_nt * gz_u) / h_total, -1.0, 1.0);
        const double dip_calc = std::asin(dot_gh) * kRad2Deg;
        if (std::fabs(h_total - cfg_.ref_hop_nt) > cfg_.axial_h_warn_nt ||
            std::fabs(dip_calc - cfg_.ref_dip_deg) > cfg_.axial_dip_warn_deg) {
            /* Axial interference along Z changes H_total and Dip_calc, which Standard & NUBT are
             * specifically designed to compensate; flag as diagnostic warning, NOT a hard reject (§4.5). */
            common_warn |= DSP_AZ_REASON_MAG_AXIAL_ANOMALY_WARN;
        }
    }

    /* Track whether this observation is a genuinely NEW frame (never double-count same frame! §2) */
    const bool is_new_frame =
        !has_result_ ||
        (obs.frame_number != last_frame_number_) ||
        (obs.timestamp_us != 0 && obs.timestamp_us != last_timestamp_us_);

    /* ========================================================================
     * Evaluate BOTH candidates independently whenever basic inputs & ref params exist (§2)
     * ======================================================================== */
    bool     std_suitable     = false;
    bool     std_working_ok   = false;
    uint64_t std_hard_flags   = DSP_AZ_REASON_NONE;
    uint64_t std_warn_flags   = DSP_AZ_REASON_NONE;

    bool     nubt_suitable    = false;
    bool     nubt_ambiguous   = false;
    bool     nubt_working_ok  = false;
    double   nubt_selected_mag = kNaN;
    uint64_t nubt_hard_flags  = DSP_AZ_REASON_NONE;
    uint64_t nubt_warn_flags  = DSP_AZ_REASON_NONE;

    const bool can_run_math =
        obs.fields_complete && inputs_in_range && ref_params_valid &&
        ((common_hard & (DSP_AZ_REASON_UNSUPPORTED_FORMAT | DSP_AZ_REASON_INCOMPLETE_FRAME |
                         DSP_AZ_REASON_REF_PARAMS_INVALID | DSP_AZ_REASON_NEAR_VERTICAL)) == 0ULL);

    if (can_run_math) {
        const double otk_norm = azimuth_wrap360(obs.otk_stat_deg);

        /* --- Candidate 1: Standard correction --- */
        const StdEval se = eval_standard_formula(
            obs.hx_nt, obs.hy_nt, obs.zu_deg, otk_norm,
            cfg_.ref_hop_nt, cfg_.ref_dip_deg, cfg_.num_denom_eps);
        res.std_denom_abs = se.denom_abs;
        if (!se.ok) {
            std_hard_flags |= DSP_AZ_REASON_STD_NEAR_90_DENOM;
        } else {
            res.std_available       = 1;
            res.std_mag_az_deg      = se.az_deg;
            res.std_uncertainty_deg = propagate_standard_uncertainty(
                se.az_deg, obs.hx_nt, obs.hy_nt, obs.zu_deg, otk_norm,
                cfg_.ref_hop_nt, cfg_.ref_dip_deg, cfg_);
            if (!is_fin(res.std_uncertainty_deg) || res.std_uncertainty_deg > cfg_.hard_uncertainty_deg) {
                std_hard_flags |= DSP_AZ_REASON_STD_UNCERTAINTY_HIGH;
                if (se.denom_abs < 0.25) {
                    std_hard_flags |= DSP_AZ_REASON_STD_NEAR_90_DENOM;
                }
            } else {
                std_suitable = true;
                if (res.std_uncertainty_deg > cfg_.working_uncertainty_deg) {
                    std_warn_flags |= DSP_AZ_REASON_STD_UNCERTAINTY_HIGH;
                } else {
                    std_working_ok = true;
                }
            }
        }
        res.std_suitable     = (std_suitable && common_hard == 0ULL) ? 1 : 0;
        res.std_reason_flags = std_hard_flags | std_warn_flags;

        /* --- Candidate 2: NUBT short-collar correction (Q = Hop^2 - Hx^2 - Hy^2) --- */
        const double q = cfg_.ref_hop_nt * cfg_.ref_hop_nt -
                         (obs.hx_nt * obs.hx_nt + obs.hy_nt * obs.hy_nt);
        res.nubt_q_nt2 = q;

        if (q < -cfg_.num_q_eps_nt2) {
            /* Substantially negative Q: model invalid for this measurement. NEVER clamp to 0! (§2) */
            nubt_hard_flags |= (DSP_AZ_REASON_NUBT_Q_NEGATIVE | DSP_AZ_REASON_MAG_TRANSVERSE_EXCESS);
            const double h_xy = std::hypot(obs.hx_nt, obs.hy_nt);
            const double trans_margin = std::max(300.0, 2.0 * std::hypot(cfg_.sigma_h_nt, cfg_.sigma_hop_nt));
            if (h_xy > cfg_.ref_hop_nt + trans_margin) {
                /* Uncompensable transverse magnetic excess affects both Standard and NUBT (§4.5) */
                common_warn |= DSP_AZ_REASON_MAG_TRANSVERSE_EXCESS;
            }
        } else {
            const double hz_est = (q > 0.0) ? std::sqrt(q) : 0.0;
            const double az_pos = resolve_az_deg_local(obs.hx_nt, obs.hy_nt,  hz_est, rzu, rotk);
            const double az_neg = resolve_az_deg_local(obs.hx_nt, obs.hy_nt, -hz_est, rzu, rotk);

            res.nubt_available           = 1;
            res.nubt_branch_pos_mag_deg  = az_pos;
            res.nubt_branch_neg_mag_deg  = az_neg;
            res.nubt_branch_pos_true_deg = to_true(az_pos);
            res.nubt_branch_neg_true_deg = to_true(az_neg);
            res.nubt_branch_pos_grid_deg = to_grid(res.nubt_branch_pos_true_deg);
            res.nubt_branch_neg_grid_deg = to_grid(res.nubt_branch_neg_true_deg);
            res.nubt_branch_separation_deg = azimuth_circ_dist(az_pos, az_neg);

            bool low_q_pos = false;
            bool low_q_neg = false;
            res.nubt_branch_pos_uncert_deg = propagate_nubt_branch_uncertainty(
                az_pos, obs.hx_nt, obs.hy_nt, obs.zu_deg, otk_norm, cfg_.ref_hop_nt, +1.0, cfg_, low_q_pos);
            res.nubt_branch_neg_uncert_deg = propagate_nubt_branch_uncertainty(
                az_neg, obs.hx_nt, obs.hy_nt, obs.zu_deg, otk_norm, cfg_.ref_hop_nt, -1.0, cfg_, low_q_neg);

            if (low_q_pos || low_q_neg) {
                nubt_warn_flags |= DSP_AZ_REASON_NUBT_Q_LOW_SENSITIVITY;
            }

            /* Branch selection (§3) */
            if (res.nubt_branch_separation_deg <= cfg_.nubt_branch_resolve_deg) {
                /* Branches coincide within angular resolution: single azimuth without claiming sign(Hz) determined */
                const double half_delta = 0.5 * azimuth_wrap180(az_neg - az_pos);
                nubt_selected_mag           = azimuth_wrap360(az_pos + half_delta);
                res.nubt_selected_sign      = 0;
                res.nubt_hz_sign_determined = 0;
                res.nubt_uncertainty_deg    = std::max(res.nubt_branch_pos_uncert_deg, res.nubt_branch_neg_uncert_deg) +
                                              0.5 * res.nubt_branch_separation_deg;
                nubt_warn_flags |= DSP_AZ_REASON_NUBT_HZ_SIGN_COINCIDENT;

                if (!is_fin(res.nubt_uncertainty_deg) || res.nubt_uncertainty_deg > cfg_.hard_uncertainty_deg) {
                    nubt_hard_flags |= DSP_AZ_REASON_NUBT_UNCERTAINTY_HIGH;
                    if (low_q_pos || low_q_neg) nubt_hard_flags |= DSP_AZ_REASON_NUBT_Q_LOW_SENSITIVITY;
                } else {
                    nubt_suitable = true;
                    if (res.nubt_uncertainty_deg > cfg_.working_uncertainty_deg) {
                        nubt_warn_flags |= DSP_AZ_REASON_NUBT_UNCERTAINTY_HIGH;
                    } else {
                        nubt_working_ok = true;
                    }
                }
            } else {
                /* Two distinct branches: resolve reference azimuth in the SAME coordinate frame (Magnetic) */
                bool    ref_ok          = false;
                bool    ref_saw_stale   = false;
                int32_t ref_origin      = DSP_AZ_REF_NONE;
                int32_t ref_frame       = DSP_AZ_FRAME_MAGNETIC;
                double  ref_mag         = kNaN;
                double  ref_eff_uncert  = kNaN;
                double  ref_dmd         = kNaN;
                double  ref_age         = kNaN;

                auto try_use_ref = [&](int32_t origin, int32_t frame, double raw_ref_az, double base_uncert,
                                       double ref_md, int64_t ref_ts) -> bool {
                    const double mag = ref_to_mag(raw_ref_az, frame);
                    if (!is_fin(mag)) return false;

                    double dmd = kNaN;
                    if (is_fin(obs.measured_depth_m) && is_fin(ref_md)) {
                        dmd = std::fabs(obs.measured_depth_m - ref_md);
                        if (dmd > cfg_.ref_max_delta_md_m) {
                            ref_saw_stale = true;
                            return false;
                        }
                    }

                    double age = kNaN;
                    if (obs.timestamp_us > 0 && ref_ts > 0 && obs.timestamp_us >= ref_ts) {
                        age = static_cast<double>(obs.timestamp_us - ref_ts) * 1e-6;
                        if (age > cfg_.ref_max_age_sec) {
                            ref_saw_stale = true;
                            return false;
                        }
                    }

                    double u = (is_fin(base_uncert) && base_uncert >= 0.0) ? base_uncert : 5.0;
                    if (is_fin(dmd) && cfg_.ref_uncertainty_growth_deg_per_30m > 0.0) {
                        const double transfer = (dmd / 30.0) * cfg_.ref_uncertainty_growth_deg_per_30m;
                        u = std::hypot(u, transfer);
                    }
                    if (frame == DSP_AZ_FRAME_TRUE) {
                        u = std::hypot(u, cfg_.sigma_dec_deg);
                    } else if (frame == DSP_AZ_FRAME_GRID) {
                        u = std::sqrt(u * u + cfg_.sigma_dec_deg * cfg_.sigma_dec_deg +
                                      cfg_.sigma_conv_deg * cfg_.sigma_conv_deg);
                    }

                    ref_ok         = true;
                    ref_origin     = origin;
                    ref_frame      = frame;
                    ref_mag        = mag;
                    ref_eff_uncert = u;
                    ref_dmd        = dmd;
                    ref_age        = age;
                    return true;
                };

                /* Prefer previous confirmed measurement if fresh; fall back to operator reference */
                if (prev_ref_.valid) {
                    (void)try_use_ref(
                        DSP_AZ_REF_PREV_CONFIRMED,
                        DSP_AZ_FRAME_MAGNETIC,
                        prev_ref_.mag_az_deg,
                        prev_ref_.uncertainty_deg,
                        prev_ref_.md_m,
                        prev_ref_.timestamp_us);
                }
                if (!ref_ok && cfg_.operator_ref_valid != 0) {
                    (void)try_use_ref(
                        DSP_AZ_REF_OPERATOR,
                        cfg_.operator_ref_frame,
                        cfg_.operator_ref_az_deg,
                        cfg_.operator_ref_uncertainty_deg,
                        cfg_.operator_ref_md_m,
                        cfg_.operator_ref_time_us);
                }

                res.ref_origin_used               = ref_origin;
                res.ref_frame_used                = ref_frame;
                res.ref_az_used_mag_deg           = ref_mag;
                res.ref_effective_uncertainty_deg = ref_eff_uncert;
                res.ref_delta_md_m                = ref_dmd;
                res.ref_age_sec                   = ref_age;

                if (!ref_ok) {
                    nubt_ambiguous = true;
                    nubt_hard_flags |= ref_saw_stale ? DSP_AZ_REASON_NUBT_REF_STALE : DSP_AZ_REASON_NUBT_NO_REF;
                    nubt_hard_flags |= DSP_AZ_REASON_NUBT_BRANCH_AMBIGUOUS;
                } else {
                    const double d_pos = azimuth_circ_dist(az_pos, ref_mag);
                    const double d_neg = azimuth_circ_dist(az_neg, ref_mag);
                    res.ref_dist_pos_deg = d_pos;
                    res.ref_dist_neg_deg = d_neg;

                    const bool   pos_closer = (d_pos <= d_neg);
                    const double d_best     = pos_closer ? d_pos : d_neg;
                    const double d_other    = pos_closer ? d_neg : d_pos;
                    const double s_best     = pos_closer ? res.nubt_branch_pos_uncert_deg : res.nubt_branch_neg_uncert_deg;
                    const double s_other    = pos_closer ? res.nubt_branch_neg_uncert_deg : res.nubt_branch_pos_uncert_deg;

                    const double allowed_dist = cfg_.nubt_max_ref_distance_deg + ref_eff_uncert;
                    const double sigma_cmp    = std::sqrt(s_best * s_best + s_other * s_other + ref_eff_uncert * ref_eff_uncert);
                    const double req_margin   = std::max(cfg_.nubt_branch_resolve_deg, cfg_.nubt_branch_margin_sigma * sigma_cmp);

                    if (d_best > allowed_dist) {
                        nubt_hard_flags |= DSP_AZ_REASON_NUBT_REF_TOO_FAR;
                    } else if ((d_other - d_best) < req_margin) {
                        /* Two distinct branches without confident advantage -> AMBIGUOUS (§3) */
                        nubt_ambiguous = true;
                        nubt_hard_flags |= DSP_AZ_REASON_NUBT_BRANCH_AMBIGUOUS;
                    } else {
                        nubt_selected_mag           = pos_closer ? az_pos : az_neg;
                        res.nubt_selected_sign      = pos_closer ? +1 : -1;
                        res.nubt_hz_sign_determined = 1;
                        res.nubt_uncertainty_deg    = s_best;

                        if (!is_fin(s_best) || s_best > cfg_.hard_uncertainty_deg) {
                            nubt_hard_flags |= DSP_AZ_REASON_NUBT_UNCERTAINTY_HIGH;
                            if ((pos_closer && low_q_pos) || (!pos_closer && low_q_neg)) {
                                nubt_hard_flags |= DSP_AZ_REASON_NUBT_Q_LOW_SENSITIVITY;
                            }
                        } else {
                            nubt_suitable = true;
                            if (s_best > cfg_.working_uncertainty_deg) {
                                nubt_warn_flags |= DSP_AZ_REASON_NUBT_UNCERTAINTY_HIGH;
                            } else {
                                nubt_working_ok = true;
                            }
                        }
                    }
                }
            }
        }
        res.nubt_suitable     = (nubt_suitable && common_hard == 0ULL) ? 1 : 0;
        res.nubt_reason_flags = nubt_hard_flags | nubt_warn_flags;
    }

    /* ========================================================================
     * Method Selection, Overlap Comparison, Hysteresis & Confirmation (§2)
     * ======================================================================== */
    int32_t  chosen_method   = DSP_AZ_METHOD_NONE;
    int32_t  final_status    = DSP_AZ_STATUS_UNAVAILABLE;
    uint64_t final_reasons   = common_hard | common_warn;
    double   chosen_mag      = kNaN;
    double   chosen_uncert   = kNaN;

    /* Flags that are diagnostic/informational and do not degrade a well-compensated VALID status (§4.5) */
    constexpr uint64_t kInfoOnlyCommonFlags =
        DSP_AZ_REASON_UNCERTAINTY_UNCALIBRATED | DSP_AZ_REASON_MAG_AXIAL_ANOMALY_WARN;

    if (common_hard != 0ULL) {
        /* Common hard failure immediately clears valid status and pauses transition counting */
        pending_switch_method_ = DSP_AZ_METHOD_NONE;
        pending_switch_count_  = 0;
        final_status           = DSP_AZ_STATUS_UNAVAILABLE;
        chosen_method          = DSP_AZ_METHOD_NONE;
        final_reasons         |= res.std_reason_flags | res.nubt_reason_flags;
    } else if (cfg_.method_mode == DSP_AZ_MODE_MANUAL_STANDARD) {
        pending_switch_method_ = DSP_AZ_METHOD_NONE;
        pending_switch_count_  = 0;
        active_method_state_   = DSP_AZ_METHOD_STANDARD;
        final_reasons         |= res.std_reason_flags;
        if (std_suitable) {
            chosen_method = DSP_AZ_METHOD_STANDARD;
            chosen_mag    = res.std_mag_az_deg;
            chosen_uncert = res.std_uncertainty_deg;
            final_status  = (std_working_ok && (common_warn & ~kInfoOnlyCommonFlags) == 0ULL)
                                ? DSP_AZ_STATUS_VALID
                                : DSP_AZ_STATUS_REDUCED;
        } else {
            chosen_method = DSP_AZ_METHOD_NONE;
            final_status  = DSP_AZ_STATUS_UNAVAILABLE;
        }
    } else if (cfg_.method_mode == DSP_AZ_MODE_MANUAL_NUBT) {
        pending_switch_method_ = DSP_AZ_METHOD_NONE;
        pending_switch_count_  = 0;
        active_method_state_   = DSP_AZ_METHOD_NUBT;
        final_reasons         |= res.nubt_reason_flags;
        if (nubt_suitable) {
            chosen_method = DSP_AZ_METHOD_NUBT;
            chosen_mag    = nubt_selected_mag;
            chosen_uncert = res.nubt_uncertainty_deg;
            final_status  = (nubt_working_ok &&
                             (common_warn & ~kInfoOnlyCommonFlags) == 0ULL &&
                             (nubt_warn_flags & ~(DSP_AZ_REASON_NUBT_HZ_SIGN_COINCIDENT)) == 0ULL)
                                ? DSP_AZ_STATUS_VALID
                                : DSP_AZ_STATUS_REDUCED;
        } else if (nubt_ambiguous) {
            chosen_method = DSP_AZ_METHOD_NUBT;
            final_status  = DSP_AZ_STATUS_AMBIGUOUS;
        } else {
            chosen_method = DSP_AZ_METHOD_NONE;
            final_status  = DSP_AZ_STATUS_UNAVAILABLE;
        }
    } else {
        /* AUTO mode (§2): overlap comparison, hysteresis & multi-frame confirmation */
        const double dist_from_90 = std::fabs(obs.zu_deg - 90.0);
        const double overlap_half = std::max(0.0, 90.0 - cfg_.std_warn_inclination_deg);
        const bool   in_overlap   = (dist_from_90 <= overlap_half) || !std_working_ok;

        int32_t desired_method = DSP_AZ_METHOD_NONE;
        if (std_suitable && !nubt_suitable) {
            desired_method = DSP_AZ_METHOD_STANDARD;
        } else if (!std_suitable && nubt_suitable) {
            desired_method = DSP_AZ_METHOD_NUBT;
        } else if (std_suitable && nubt_suitable) {
            if (!in_overlap) {
                desired_method = DSP_AZ_METHOD_STANDARD;
            } else if (active_method_state_ == DSP_AZ_METHOD_STANDARD) {
                desired_method = (res.nubt_uncertainty_deg + cfg_.switch_hysteresis_deg < res.std_uncertainty_deg)
                                     ? DSP_AZ_METHOD_NUBT
                                     : DSP_AZ_METHOD_STANDARD;
            } else if (active_method_state_ == DSP_AZ_METHOD_NUBT) {
                desired_method = (res.std_uncertainty_deg + cfg_.switch_hysteresis_deg < res.nubt_uncertainty_deg)
                                     ? DSP_AZ_METHOD_STANDARD
                                     : DSP_AZ_METHOD_NUBT;
            } else {
                desired_method = (res.std_uncertainty_deg <= res.nubt_uncertainty_deg)
                                     ? DSP_AZ_METHOD_STANDARD
                                     : DSP_AZ_METHOD_NUBT;
            }
        }

        if (active_method_state_ == DSP_AZ_METHOD_NONE) {
            /* Initial acquisition: immediately adopt the valid desired method */
            if (desired_method != DSP_AZ_METHOD_NONE) {
                active_method_state_   = desired_method;
                pending_switch_method_ = DSP_AZ_METHOD_NONE;
                pending_switch_count_  = 0;
            }
        } else if (desired_method != DSP_AZ_METHOD_NONE && desired_method != active_method_state_) {
            /* Transition request: confirm with N distinct NEW valid frames (§2) */
            if (pending_switch_method_ != desired_method) {
                pending_switch_method_ = desired_method;
                pending_switch_count_  = is_new_frame ? 1 : 0;
            } else if (is_new_frame) {
                ++pending_switch_count_;
            }

            if (pending_switch_count_ >= cfg_.switch_confirm_frames) {
                active_method_state_   = desired_method;
                pending_switch_method_ = DSP_AZ_METHOD_NONE;
                pending_switch_count_  = 0;
            }
        } else {
            /* Desired matches current (or no candidate suitable): cancel any pending switch */
            pending_switch_method_ = DSP_AZ_METHOD_NONE;
            pending_switch_count_  = 0;
        }

        const bool current_is_ok =
            (active_method_state_ == DSP_AZ_METHOD_STANDARD && std_suitable) ||
            (active_method_state_ == DSP_AZ_METHOD_NUBT && nubt_suitable);

        if (current_is_ok) {
            chosen_method = active_method_state_;
            if (chosen_method == DSP_AZ_METHOD_STANDARD) {
                chosen_mag     = res.std_mag_az_deg;
                chosen_uncert  = res.std_uncertainty_deg;
                final_reasons |= res.std_reason_flags;
                final_status   = (std_working_ok &&
                                  (common_warn & ~kInfoOnlyCommonFlags) == 0ULL)
                                     ? DSP_AZ_STATUS_VALID
                                     : DSP_AZ_STATUS_REDUCED;
            } else {
                chosen_mag     = nubt_selected_mag;
                chosen_uncert  = res.nubt_uncertainty_deg;
                final_reasons |= res.nubt_reason_flags;
                final_status   = (nubt_working_ok &&
                                  (common_warn & ~kInfoOnlyCommonFlags) == 0ULL &&
                                  (nubt_warn_flags & ~DSP_AZ_REASON_NUBT_HZ_SIGN_COINCIDENT) == 0ULL)
                                     ? DSP_AZ_STATUS_VALID
                                     : DSP_AZ_STATUS_REDUCED;
            }
            if (pending_switch_method_ != DSP_AZ_METHOD_NONE) {
                final_reasons |= DSP_AZ_REASON_SWITCH_CONFIRMING;
            }
        } else if (pending_switch_method_ != DSP_AZ_METHOD_NONE) {
            /* §2: Hard failure of current method IMMEDIATELY removes valid status; waiting for
             * alternative confirmation NEVER permits emitting the old value as a new one! */
            chosen_method  = DSP_AZ_METHOD_NONE;
            final_status   = DSP_AZ_STATUS_UNAVAILABLE;
            final_reasons |= DSP_AZ_REASON_SWITCH_CONFIRMING | res.std_reason_flags | res.nubt_reason_flags;
        } else if (!std_suitable && nubt_ambiguous) {
            chosen_method  = DSP_AZ_METHOD_NUBT;
            final_status   = DSP_AZ_STATUS_AMBIGUOUS;
            final_reasons |= res.std_reason_flags | res.nubt_reason_flags;
        } else {
            chosen_method  = DSP_AZ_METHOD_NONE;
            final_status   = DSP_AZ_STATUS_UNAVAILABLE;
            final_reasons |= res.std_reason_flags | res.nubt_reason_flags;
        }
    }

    /* 7. Continuity / sequence jump check (§4.7 — warn/reduce ONLY, NEVER auto-smooth!) */
    bool seq_jump_warn = false;
    if ((final_status == DSP_AZ_STATUS_VALID || final_status == DSP_AZ_STATUS_REDUCED) &&
        is_fin(chosen_mag) && prev_ref_.valid) {
        const double jump = azimuth_circ_dist(chosen_mag, prev_ref_.mag_az_deg);
        double dmd_scale = 1.0;
        if (is_fin(obs.measured_depth_m) && is_fin(prev_ref_.md_m)) {
            dmd_scale = std::max(0.5, std::fabs(obs.measured_depth_m - prev_ref_.md_m) / 30.0);
        }
        const double allowed_jump =
            cfg_.max_dls_az_deg_per_30m * dmd_scale +
            3.0 * std::hypot(is_fin(chosen_uncert) ? chosen_uncert : 0.0, prev_ref_.uncertainty_deg);
        if (jump > allowed_jump) {
            seq_jump_warn  = true;
            final_reasons |= DSP_AZ_REASON_SEQUENCE_JUMP_WARN;
            if (final_status == DSP_AZ_STATUS_VALID) {
                final_status = DSP_AZ_STATUS_REDUCED;
            }
        }
    }

    /* Populate final outputs (NEVER cross-substituting frames or stale results!) */
    res.status                = final_status;
    res.active_method         = chosen_method;
    res.reason_flags          = final_reasons;
    res.pending_switch_method = pending_switch_method_;
    res.pending_switch_count  = pending_switch_count_;

    if ((final_status == DSP_AZ_STATUS_VALID || final_status == DSP_AZ_STATUS_REDUCED) &&
        is_fin(chosen_mag)) {
        res.corr_mag_az_deg = azimuth_wrap360(chosen_mag);
        res.true_az_deg     = to_true(res.corr_mag_az_deg);
        res.grid_az_deg     = to_grid(res.true_az_deg);
        res.uncertainty_deg = chosen_uncert;

        /* Update last_good snapshot with THIS measurement's timestamp & MD (§5) */
        last_good_.valid           = true;
        last_good_.method          = chosen_method;
        last_good_.status          = final_status;
        last_good_.frame_number    = obs.frame_number;
        last_good_.timestamp_us    = obs.timestamp_us;
        last_good_.md_m            = obs.measured_depth_m;
        last_good_.mag_az_deg      = res.corr_mag_az_deg;
        last_good_.true_az_deg     = res.true_az_deg;
        last_good_.grid_az_deg     = res.grid_az_deg;
        last_good_.uncertainty_deg = chosen_uncert;
        populate_last_good(res);

        /* Update carried NUBT reference ONLY on clean confirmed unique solutions (§3) */
        const bool can_update_ref =
            !seq_jump_warn &&
            ((chosen_method == DSP_AZ_METHOD_STANDARD) ||
             (chosen_method == DSP_AZ_METHOD_NUBT && res.nubt_hz_sign_determined == 1));
        if (can_update_ref && is_new_frame) {
            if (chosen_method == DSP_AZ_METHOD_STANDARD) {
                prev_ref_.valid              = true;
                prev_ref_.mag_az_deg         = res.corr_mag_az_deg;
                prev_ref_.uncertainty_deg    = is_fin(chosen_uncert) ? chosen_uncert : cfg_.working_uncertainty_deg;
                prev_ref_.md_m               = obs.measured_depth_m;
                prev_ref_.timestamp_us       = obs.timestamp_us;
                prev_ref_.frame_number       = obs.frame_number;
                prev_ref_.chained_nubt_steps = 0;
            } else {
                /* §3: Consecutive NUBT results are NOT independent proof of branch correctness;
                 * carry and monotonically grow accumulated uncertainty across chained NUBT steps! */
                double prev_u = prev_ref_.valid
                    ? prev_ref_.uncertainty_deg
                    : (cfg_.operator_ref_valid ? cfg_.operator_ref_uncertainty_deg : cfg_.working_uncertainty_deg);
                if (prev_ref_.valid && is_fin(obs.measured_depth_m) && is_fin(prev_ref_.md_m)) {
                    const double dmd = std::fabs(obs.measured_depth_m - prev_ref_.md_m);
                    prev_u = std::hypot(prev_u, (dmd / 30.0) * cfg_.ref_uncertainty_growth_deg_per_30m);
                }
                prev_ref_.valid              = true;
                prev_ref_.mag_az_deg         = res.corr_mag_az_deg;
                prev_ref_.uncertainty_deg    = std::hypot(prev_u, is_fin(chosen_uncert) ? chosen_uncert : 1.0);
                prev_ref_.md_m               = obs.measured_depth_m;
                prev_ref_.timestamp_us       = obs.timestamp_us;
                prev_ref_.frame_number       = obs.frame_number;
                ++prev_ref_.chained_nubt_steps;
            }
        }
    }

    if (is_new_frame) {
        last_frame_number_ = obs.frame_number;
        last_timestamp_us_ = obs.timestamp_us;
    }
    last_result_ = res;
    has_result_  = true;
}

} // namespace dsp
