#include "rm_context_decoder.hpp"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstring>
#include <limits>
#include <vector>

namespace dsp {

namespace {
constexpr double kNaN = std::numeric_limits<double>::quiet_NaN();

inline bool is_fin(double x) { return std::isfinite(x); }

enum class WordClass {
    Invalid = 0,
    Weak,
    Strong,
    Medium,
    Ambiguous
};

WordClass classify_word(const DspRmWordCandidates& w, const DspRmContextConfig& cfg) {
    if (!w.present || w.candidate_count <= 0 || !is_fin(w.energy) || w.energy <= 1e-18 ||
        !is_fin(w.b1) || !is_fin(w.b2)) {
        return WordClass::Invalid;
    }
    if (w.b1 < cfg.min_signal_b1) {
        return WordClass::Weak;
    }
    const double margin = w.b1 - w.b2;
    if (w.b1 >= cfg.strong_b1 && margin >= cfg.strong_margin) {
        return WordClass::Strong;
    }
    if (w.b1 >= cfg.medium_b1 && margin >= cfg.medium_margin) {
        return WordClass::Medium;
    }
    return WordClass::Ambiguous;
}

void init_result(DspRmContextResult& res, const DspRmContextObservation& obs, const DspRmContextConfig& cfg, int32_t cfg_ver) {
    std::memset(&res, 0, sizeof(res));
    res.status           = DSP_RM_CTX_STATUS_REJECTED;
    res.mode             = cfg.mode;
    res.proposed         = 0;
    res.applied          = 0; /* Always 0 in OFF and MONITOR (§5.2, §6) */
    res.frame_number     = obs.frame_number;
    res.format_id        = obs.format_id;
    res.segment_id       = obs.segment_id;
    res.config_version   = cfg_ver;
    res.timestamp_us     = obs.timestamp_us;
    res.measured_depth_m = obs.md_valid ? obs.measured_depth_m : kNaN;
    res.md_valid         = obs.md_valid ? 1 : 0;
    res.ref_frame_number = -1;
    res.std_zu_deg       = kNaN;
    res.signal_zu_deg    = kNaN;
    res.context_zu_deg   = kNaN;
    res.z_pred_deg       = kNaN;
    res.sigma_z_deg      = kNaN;
    res.ref_md_m         = kNaN;
    res.ref_age_sec      = kNaN;
    res.j_std            = kNaN;
    res.j_best           = kNaN;
    res.j_second         = kNaN;
    res.gap              = kNaN;
    res.j_rm_best        = kNaN;
    res.j_hist_best      = kNaN;
    res.residual_z       = kNaN;
    res.effective_w_hist = 0.0;

    for (int i = 0; i < DSP_RM_CTX_ZU_WORDS; ++i) {
        res.words[i]       = obs.words[i];
        res.std_codes[i]   = static_cast<uint8_t>(obs.words[i].std_code_5bit & 0x1F);
        res.signal_codes[i]= static_cast<uint8_t>(obs.words[i].signal_leader_code & 0x1F);
        res.context_codes[i]= res.std_codes[i];
    }
}

struct WordChoice {
    uint8_t code{0};
    double  abs_r{0.0};
    bool    is_std{false};
};

struct Hypothesis {
    std::array<uint8_t, 3> codes{};
    double zu_deg{0.0};
    double j_rm{0.0};
    double j_hist{0.0};
    double j_total{0.0};
    double e_z{0.0};
    bool   is_std{false};
};

double find_abs_corr_for_code(const DspRmWordCandidates& w, uint8_t code) {
    for (int i = 0; i < w.candidate_count && i < DSP_RM_CTX_MAX_CANDIDATES; ++i) {
        if ((w.candidates[i].code_5bit & 0x1F) == (code & 0x1F)) {
            return w.candidates[i].abs_refined_corr;
        }
    }
    if ((w.std_code_5bit & 0x1F) == (code & 0x1F)) {
        return std::fabs(w.std_refined_corr);
    }
    return 0.0;
}
} // namespace

void rm_context_config_default(DspRmContextConfig* cfg) {
    if (!cfg) return;
    std::memset(cfg, 0, sizeof(*cfg));
    cfg->struct_version              = DSP_RM_CONTEXT_ABI_VERSION;
    cfg->mode                        = DSP_RM_CTX_MODE_OFF; /* Safe default per §6 */
    cfg->top_k                       = DSP_RM_CTX_MAX_CANDIDATES; /* 4 */
    cfg->history_capacity            = 32;
    cfg->use_trend                   = 0;
    cfg->allow_same_frame_reprocess  = 0;
    cfg->confirm_shift_frames        = 3;
    cfg->max_consecutive_proposals   = 3;

    /* §3.3 & §5.1 experimental MONITOR starting profile */
    cfg->min_signal_b1               = 0.35;
    cfg->strong_b1                   = 0.85;
    cfg->strong_margin               = 0.25;
    cfg->medium_b1                   = 0.65;
    cfg->medium_margin               = 0.15;
    cfg->max_delta_from_leader       = 0.15;
    cfg->sigma_r                     = 0.05;
    cfg->sigma_z_min_deg             = 0.20;
    cfg->sigma_z_init_deg            = 0.50;
    cfg->w_hist                      = 1.0;
    cfg->history_cap                 = 9.0;
    cfg->min_gap                     = 1.0;
    cfg->max_residual                = 3.0;
    cfg->ref_max_age_sec             = 1800.0;
    cfg->ref_max_delta_md_m          = 60.0;
    cfg->min_trend_dmd_m             = 2.0;
    cfg->sigma_z_growth_deg_per_30m  = 1.5;
    cfg->sigma_z_growth_deg_per_min  = 0.10;
}

RmContextDecoder::RmContextDecoder() {
    rm_context_config_default(&cfg_);
    history_.configure(cfg_);
}

void RmContextDecoder::configure(const DspRmContextConfig& cfg) {
    cfg_ = cfg;
    if (cfg_.struct_version == 0u) cfg_.struct_version = DSP_RM_CONTEXT_ABI_VERSION;
    if (cfg_.mode != DSP_RM_CTX_MODE_OFF && cfg_.mode != DSP_RM_CTX_MODE_MONITOR) {
        cfg_.mode = DSP_RM_CTX_MODE_OFF;
    }
    cfg_.top_k            = std::clamp<int32_t>(cfg_.top_k, 1, DSP_RM_CTX_MAX_CANDIDATES);
    cfg_.history_capacity = std::clamp<int32_t>(cfg_.history_capacity, 1, 256);
    if (!is_fin(cfg_.sigma_r) || cfg_.sigma_r <= 0.0) cfg_.sigma_r = 0.05;
    if (!is_fin(cfg_.sigma_z_min_deg) || cfg_.sigma_z_min_deg <= 0.0) cfg_.sigma_z_min_deg = 0.20;
    if (!is_fin(cfg_.sigma_z_init_deg) || cfg_.sigma_z_init_deg <= 0.0) cfg_.sigma_z_init_deg = 0.50;
    if (!is_fin(cfg_.w_hist) || cfg_.w_hist < 0.0) cfg_.w_hist = 1.0;
    if (!is_fin(cfg_.history_cap) || cfg_.history_cap <= 0.0) cfg_.history_cap = 9.0;
    if (!is_fin(cfg_.min_gap) || cfg_.min_gap < 0.0) cfg_.min_gap = 1.0;
    if (!is_fin(cfg_.max_residual) || cfg_.max_residual <= 0.0) cfg_.max_residual = 3.0;
    if (!is_fin(cfg_.min_signal_b1) || cfg_.min_signal_b1 <= 0.0) cfg_.min_signal_b1 = 0.35;
    if (!is_fin(cfg_.max_delta_from_leader) || cfg_.max_delta_from_leader < 0.0) cfg_.max_delta_from_leader = 0.15;
    if (cfg_.confirm_shift_frames < 2) cfg_.confirm_shift_frames = 2;
    if (cfg_.max_consecutive_proposals < 1) cfg_.max_consecutive_proposals = 3;

    history_.configure(cfg_);
    ++config_version_;
}

void RmContextDecoder::reset() {
    history_.reset();
}

void RmContextDecoder::on_discontinuity() {
    history_.on_discontinuity();
}

bool RmContextDecoder::is_supported_format(int32_t format_id) {
    return format_id == DSP_FMT_STD || format_id == DSP_FMT_STD_RETR;
}

int32_t RmContextDecoder::word_slot_index(int32_t format_id, int32_t logical_kod) {
    if (format_id == DSP_FMT_STD) {
        switch (logical_kod) {
            case 3:  return 0; /* ZU_H */
            case 4:  return 1; /* ZU_L */
            case 29: return 2; /* VIBR_H */
            case 13: return 3; /* HX_H (QUAL_STAT) */
            default: return -1;
        }
    }
    if (format_id == DSP_FMT_STD_RETR) {
        switch (logical_kod) {
            case 4:  return 0; /* ZU_H */
            case 5:  return 1; /* ZU_L */
            case 33: return 2; /* VIBR_H */
            case 15: return 3; /* HX_H (QUAL_STAT) */
            default: return -1;
        }
    }
    return -1;
}

double RmContextDecoder::decode_zu_deg(uint8_t c_zu_h, uint8_t c_zu_l, uint8_t c_vibr_h) {
    const int32_t raw_zu =
        128 * static_cast<int32_t>(c_zu_h & 0x1Fu) +
          4 * static_cast<int32_t>(c_zu_l & 0x1Fu) +
              static_cast<int32_t>((c_vibr_h & 0x1Fu) >> 3);
    return static_cast<double>(raw_zu) * 0.025;
}

int32_t RmContextDecoder::decode_qual_stat(uint8_t c_hx_h) {
    return ((c_hx_h & 0x1Fu) >> 1) & 0x01;
}

bool RmContextDecoder::is_zu_error_sentinel(double zu_deg) {
    /* ZBT-AMK read_func.c: 102.20 deg = GKI CRC error, 102.30 deg = GKI timeout / upper rail */
    return std::fabs(zu_deg - 102.20) < 0.015 || std::fabs(zu_deg - 102.30) < 0.015;
}

void RmContextDecoder::process(const DspRmContextObservation& obs, DspRmContextResult& res) {
    init_result(res, obs, cfg_, config_version_);

    /* 1. Unsupported format check (§3) */
    if (!is_supported_format(obs.format_id)) {
        res.status       = DSP_RM_CTX_STATUS_REJECTED;
        res.reason_flags = DSP_RM_CTX_REASON_UNSUPPORTED_FORMAT;
        return;
    }

    /* 2. Discontinuity check (§4.2) */
    if (obs.had_discontinuity != 0) {
        history_.on_discontinuity();
        res.status                = DSP_RM_CTX_STATUS_REJECTED;
        res.reason_flags          = DSP_RM_CTX_REASON_DISCONTINUITY;
        res.consecutive_proposals = history_.consecutive_proposals();
        res.history_count         = history_.count();
        return;
    }

    /* 3. Take history snapshot STRICTLY BEFORE evaluating current frame (§4) */
    MeasurementHistory::Forecast forecast{};
    if (obs.has_override_pred != 0 && is_fin(obs.override_z_pred_deg) &&
        is_fin(obs.override_sigma_z_deg) && obs.override_sigma_z_deg > 0.0) {
        forecast.available        = true;
        forecast.z_pred_deg       = obs.override_z_pred_deg;
        forecast.sigma_z_deg      = obs.override_sigma_z_deg;
        forecast.ref_frame_number = obs.frame_number - 1;
        forecast.history_count    = std::max<int32_t>(1, history_.count());
        forecast.no_md            = !(obs.md_valid && is_fin(obs.measured_depth_m));
        forecast.effective_w_hist = history_.proposals_paused()
            ? 0.0
            : (history_.consecutive_proposals() >= 2 ? 0.5 * cfg_.w_hist : cfg_.w_hist);
    } else {
        forecast = history_.forecast_for(
            obs.frame_number,
            obs.segment_id,
            obs.measured_depth_m,
            obs.md_valid != 0,
            obs.timestamp_us);
    }

    res.history_count         = forecast.history_count;
    res.ref_frame_number      = forecast.ref_frame_number;
    res.ref_md_m              = forecast.ref_md_m;
    res.ref_age_sec           = forecast.ref_age_sec;
    res.z_pred_deg            = forecast.z_pred_deg;
    res.sigma_z_deg           = forecast.sigma_z_deg;
    res.effective_w_hist      = forecast.effective_w_hist;
    res.consecutive_proposals = history_.consecutive_proposals();

    if (forecast.no_md)                 res.reason_flags |= DSP_RM_CTX_REASON_NO_MD;
    if (forecast.stale)                 res.reason_flags |= DSP_RM_CTX_REASON_STALE_REFERENCE;
    if (forecast.discontinuity_blocked) res.reason_flags |= DSP_RM_CTX_REASON_DISCONTINUITY;

    /* 4. Check word completeness & decode std / signal ZU + QUAL_STAT (§3.1) */
    const bool all_zu_present = obs.words[0].present && obs.words[1].present && obs.words[2].present;
    const bool qual_present   = obs.words[3].present != 0;

    if (all_zu_present) {
        res.std_zu_deg    = decode_zu_deg(res.std_codes[0], res.std_codes[1], res.std_codes[2]);
        res.signal_zu_deg = decode_zu_deg(res.signal_codes[0], res.signal_codes[1], res.signal_codes[2]);
        if (std::fabs(res.signal_zu_deg - res.std_zu_deg) > 1e-6) {
            res.timing_changed_leader = 1;
            res.reason_flags |= DSP_RM_CTX_REASON_TIMING_ONLY;
        }
    }
    if (qual_present) {
        res.qual_stat = decode_qual_stat(res.std_codes[3]);
    }

    if (!all_zu_present || !qual_present) {
        res.status        = DSP_RM_CTX_STATUS_REJECTED;
        res.reason_flags |= DSP_RM_CTX_REASON_INCOMPLETE_WORDS;
        return;
    }

    /* QUAL_STAT == 1 (ZBT-AMK static error bit): reject, never propose, never update history (§3.1) */
    if (res.qual_stat != 0) {
        res.status        = DSP_RM_CTX_STATUS_REJECTED;
        res.reason_flags |= DSP_RM_CTX_REASON_BAD_QUAL_STAT;
        return;
    }

    /* 5. Classify all 3 ZU words & QUAL_STAT word (§3.3) */
    std::array<WordClass, 3> wc{};
    for (int i = 0; i < 3; ++i) {
        wc[static_cast<size_t>(i)] = classify_word(obs.words[i], cfg_);
    }
    const WordClass qual_wc = classify_word(obs.words[3], cfg_);

    for (int i = 0; i < 3; ++i) {
        if (wc[static_cast<size_t>(i)] == WordClass::Invalid) {
            res.status        = DSP_RM_CTX_STATUS_REJECTED;
            res.reason_flags |= DSP_RM_CTX_REASON_INCOMPLETE_WORDS;
            return;
        }
        if (wc[static_cast<size_t>(i)] == WordClass::Weak) {
            res.status        = DSP_RM_CTX_STATUS_REJECTED;
            res.reason_flags |= DSP_RM_CTX_REASON_WEAK_SIGNAL;
            return;
        }
    }

    /* Check if any word is ambiguous (needs candidate search) */
    const bool any_ambiguous =
        (wc[0] == WordClass::Ambiguous) ||
        (wc[1] == WordClass::Ambiguous) ||
        (wc[2] == WordClass::Ambiguous);
    const bool all_strong =
        (wc[0] == WordClass::Strong) &&
        (wc[1] == WordClass::Strong) &&
        (wc[2] == WordClass::Strong);

    if (!any_ambiguous) {
        /* All words are Strong or Medium: keep leader (no contextual substitution),
         * diagnose history conflict if present, and update reference ring if Strong + clean (§3.3, §4). */
        res.status         = DSP_RM_CTX_STATUS_DIRECT;
        res.context_zu_deg = res.std_zu_deg;
        for (int i = 0; i < 3; ++i) res.context_codes[i] = res.std_codes[i];

        if (is_zu_error_sentinel(res.std_zu_deg)) {
            res.reason_flags |= DSP_RM_CTX_REASON_ZU_SENTINEL;
        }
        if (forecast.available && is_fin(forecast.z_pred_deg) && is_fin(forecast.sigma_z_deg)) {
            const double ez = (res.std_zu_deg - forecast.z_pred_deg) / forecast.sigma_z_deg;
            res.residual_z = ez;
            if (std::fabs(ez) > cfg_.max_residual) {
                res.reason_flags |= DSP_RM_CTX_REASON_HISTORY_CONFLICT;
            }
        }

        const bool std_matches_signal = (res.timing_changed_leader == 0);
        const bool qual_strong = (qual_wc == WordClass::Strong);
        if (all_strong && std_matches_signal && qual_strong && !is_zu_error_sentinel(res.std_zu_deg)) {
            const bool shifted = history_.record_confirmed_direct(
                obs.frame_number,
                obs.segment_id,
                obs.measured_depth_m,
                obs.md_valid != 0,
                obs.timestamp_us,
                res.std_zu_deg,
                forecast);
            if (shifted) {
                res.reason_flags |= DSP_RM_CTX_REASON_SHIFT_REINIT;
            }
            res.history_count         = history_.count();
            res.consecutive_proposals = history_.consecutive_proposals();
        }
        return;
    }

    /* 6. Build allowed candidate sets for each of the 3 ZU words (§3, §3.3) */
    std::array<std::vector<WordChoice>, 3> choices;
    int32_t excluded_shared = 0;

    for (int i = 0; i < 3; ++i) {
        const auto& w = obs.words[i];
        const uint8_t std_c = static_cast<uint8_t>(w.std_code_5bit & 0x1F);
        const uint8_t sig_c = static_cast<uint8_t>(w.signal_leader_code & 0x1F);

        if (wc[static_cast<size_t>(i)] != WordClass::Ambiguous) {
            /* Confident/Medium word: keep leader fixed (respecting VIBR_H low 3 bits if i==2) */
            uint8_t chosen = sig_c;
            if (i == 2 && (chosen & 0x07u) != (std_c & 0x07u)) {
                ++excluded_shared;
                chosen = std_c;
            }
            choices[static_cast<size_t>(i)].push_back({ chosen, find_abs_corr_for_code(w, chosen), chosen == std_c });
        } else {
            const int32_t lim = std::min<int32_t>(w.candidate_count, cfg_.top_k);
            for (int32_t k = 0; k < lim; ++k) {
                const auto& cand = w.candidates[k];
                const uint8_t c5 = static_cast<uint8_t>(cand.code_5bit & 0x1F);
                if (cand.abs_refined_corr < cfg_.min_signal_b1) continue;
                if ((w.b1 - cand.abs_refined_corr) > cfg_.max_delta_from_leader + 1e-12) continue;

                /* §3: For VIBR_H (slot 2), allow alternative ONLY when lower 3 bits match original word */
                if (i == 2 && (c5 & 0x07u) != (std_c & 0x07u)) {
                    ++excluded_shared;
                    continue;
                }
                choices[static_cast<size_t>(i)].push_back({ c5, cand.abs_refined_corr, c5 == std_c });
            }
        }
    }

    res.excluded_shared_bits_count = excluded_shared;
    if (excluded_shared > 0) {
        res.reason_flags |= DSP_RM_CTX_REASON_SHARED_BITS;
    }

    if (choices[0].empty() || choices[1].empty() || choices[2].empty()) {
        res.status        = DSP_RM_CTX_STATUS_REJECTED;
        res.reason_flags |= DSP_RM_CTX_REASON_NO_CANDIDATES;
        return;
    }

    /* Check if history is usable for disambiguation (§5.2) */
    if (!forecast.available) {
        res.status        = DSP_RM_CTX_STATUS_AMBIGUOUS;
        res.reason_flags |= forecast.stale ? DSP_RM_CTX_REASON_STALE_REFERENCE : DSP_RM_CTX_REASON_NO_HISTORY;
        return;
    }

    if (history_.proposals_paused()) {
        res.status        = DSP_RM_CTX_STATUS_AMBIGUOUS;
        res.reason_flags |= DSP_RM_CTX_REASON_CONSECUTIVE_LIMIT;
        return;
    }

    /* 7. Enumerate all <= 64 hypotheses, compute J = J_RM + eff_W_hist * min(e_Z^2, cap),
     *    deduplicate identical physical ZU values keeping best score (§5, §5.2). */
    const double inv_sr = 1.0 / cfg_.sigma_r;
    const double inv_sz = 1.0 / forecast.sigma_z_deg;
    const double eff_w  = forecast.effective_w_hist;

    std::vector<Hypothesis> unique_hyps;
    unique_hyps.reserve(64);

    bool   std_in_eligible = false;
    double j_std_val       = kNaN;

    for (const auto& c0 : choices[0]) {
        for (const auto& c1 : choices[1]) {
            for (const auto& c2 : choices[2]) {
                const double zu = decode_zu_deg(c0.code, c1.code, c2.code);
                /* Exclude ZBT-AMK error sentinels from valid physical recovery candidates when QUAL_STAT=0 */
                if (is_zu_error_sentinel(zu)) {
                    res.reason_flags |= DSP_RM_CTX_REASON_ZU_SENTINEL;
                    continue;
                }

                /* Sum J_RM over each unique ambiguous word ONCE (§5) */
                double j_rm = 0.0;
                if (wc[0] == WordClass::Ambiguous) {
                    const double d = std::max(0.0, obs.words[0].b1 - c0.abs_r) * inv_sr;
                    j_rm += d * d;
                }
                if (wc[1] == WordClass::Ambiguous) {
                    const double d = std::max(0.0, obs.words[1].b1 - c1.abs_r) * inv_sr;
                    j_rm += d * d;
                }
                if (wc[2] == WordClass::Ambiguous) {
                    const double d = std::max(0.0, obs.words[2].b1 - c2.abs_r) * inv_sr;
                    j_rm += d * d;
                }

                const double ez     = (zu - forecast.z_pred_deg) * inv_sz;
                const double j_hist = std::min(ez * ez, cfg_.history_cap);
                const double j_tot  = j_rm + eff_w * j_hist;

                const bool is_std_combo =
                    (c0.code == res.std_codes[0]) &&
                    (c1.code == res.std_codes[1]) &&
                    (c2.code == res.std_codes[2]);

                if (is_std_combo) {
                    std_in_eligible = true;
                    j_std_val       = j_tot;
                }

                Hypothesis h{};
                h.codes   = { c0.code, c1.code, c2.code };
                h.zu_deg  = zu;
                h.j_rm    = j_rm;
                h.j_hist  = j_hist;
                h.j_total = j_tot;
                h.e_z     = ez;
                h.is_std  = is_std_combo;

                /* Merge identical physical ZU values keeping best J (order-independent) */
                bool merged = false;
                for (auto& existing : unique_hyps) {
                    if (std::fabs(existing.zu_deg - h.zu_deg) < 1e-6) {
                        if (h.j_total < existing.j_total - 1e-12 ||
                            (std::fabs(h.j_total - existing.j_total) <= 1e-12 && h.codes < existing.codes)) {
                            const bool keep_std = existing.is_std || h.is_std;
                            existing = h;
                            existing.is_std = keep_std;
                        } else if (h.is_std) {
                            existing.is_std = true;
                        }
                        merged = true;
                        break;
                    }
                }
                if (!merged) {
                    unique_hyps.push_back(h);
                }
            }
        }
    }

    res.valid_hypotheses_count = static_cast<int32_t>(unique_hyps.size());
    res.j_std                  = j_std_val;
    if (!std_in_eligible) {
        res.reason_flags |= DSP_RM_CTX_REASON_STD_INELIGIBLE;
    }

    if (unique_hyps.empty()) {
        res.status        = DSP_RM_CTX_STATUS_REJECTED;
        res.reason_flags |= DSP_RM_CTX_REASON_NO_CANDIDATES;
        return;
    }

    /* Deterministic order-independent sort by ascending J_total, tie-break by codes */
    std::sort(unique_hyps.begin(), unique_hyps.end(), [](const Hypothesis& a, const Hypothesis& b) {
        if (std::fabs(a.j_total - b.j_total) > 1e-12) return a.j_total < b.j_total;
        return a.codes < b.codes;
    });

    const Hypothesis& best = unique_hyps[0];
    res.j_best      = best.j_total;
    res.j_rm_best   = best.j_rm;
    res.j_hist_best = best.j_hist;
    res.residual_z  = best.e_z;

    const bool has_competitor = (unique_hyps.size() >= 2);
    if (has_competitor) {
        res.j_second = unique_hyps[1].j_total;
        res.gap      = res.j_second - res.j_best;
    } else {
        res.reason_flags |= DSP_RM_CTX_REASON_NO_COMPETITOR;
    }

    /* 8. Final Decision Rules (§5.2) */
    const bool best_is_std = best.is_std || (std::fabs(best.zu_deg - res.std_zu_deg) < 1e-6);

    if (best_is_std) {
        if (has_competitor && res.gap < cfg_.min_gap - 1e-12) {
            res.status        = DSP_RM_CTX_STATUS_AMBIGUOUS;
            res.reason_flags |= DSP_RM_CTX_REASON_LOW_GAP;
        } else {
            res.status         = DSP_RM_CTX_STATUS_DIRECT;
            res.context_zu_deg = best.zu_deg;
            for (int i = 0; i < 3; ++i) res.context_codes[i] = best.codes[static_cast<size_t>(i)];
        }
        return;
    }

    /* Best hypothesis differs from standard decoded result -> evaluate recovery proposal criteria */
    if (!std_in_eligible) {
        /* §5.2.4: Without a comparable eligible standard combination, remain AMBIGUOUS */
        res.status        = DSP_RM_CTX_STATUS_AMBIGUOUS;
        res.reason_flags |= DSP_RM_CTX_REASON_STD_INELIGIBLE;
        return;
    }

    if (!has_competitor) {
        /* §5.2.3: Lack of competitor alone does NOT prove replacement */
        res.status = DSP_RM_CTX_STATUS_AMBIGUOUS;
        return;
    }

    if (std::fabs(best.e_z) > cfg_.max_residual + 1e-12) {
        res.status        = DSP_RM_CTX_STATUS_AMBIGUOUS;
        res.reason_flags |= DSP_RM_CTX_REASON_HIGH_RESIDUAL;
        return;
    }

    const double gain_over_std = j_std_val - best.j_total;
    if (res.gap < cfg_.min_gap - 1e-12 || gain_over_std < cfg_.min_gap - 1e-12) {
        res.status        = DSP_RM_CTX_STATUS_AMBIGUOUS;
        res.reason_flags |= DSP_RM_CTX_REASON_LOW_GAP;
        return;
    }

    /* All recovery criteria satisfied -> propose alternative (applied ALWAYS stays 0 in MONITOR!) */
    res.status         = DSP_RM_CTX_STATUS_RECOVERED;
    res.proposed       = 1;
    res.applied        = 0;
    res.context_zu_deg = best.zu_deg;
    for (int i = 0; i < 3; ++i) res.context_codes[i] = best.codes[static_cast<size_t>(i)];

    /* §4.2: Do NOT add recovered value to reference ring; advance consecutive proposals counter */
    history_.record_proposal();
    res.consecutive_proposals = history_.consecutive_proposals();
}

} // namespace dsp
