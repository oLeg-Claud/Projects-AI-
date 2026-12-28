#include "../include/dsp_core_api.h"
#include "../src/correlator.hpp"
#include "../src/dsp_internal.hpp"
#include "../src/frame_decoder.hpp"
#include "../src/rm_context_decoder.hpp"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <limits>
#include <vector>

namespace {

int g_failures = 0;

#define CHECK(cond)                                                                         \
    do {                                                                                    \
        if (!(cond)) {                                                                      \
            std::fprintf(stderr, "[FAIL] %s:%d: %s\n", __FILE__, __LINE__, #cond);          \
            ++g_failures;                                                                   \
        }                                                                                   \
    } while (0)

DspRmWordCandidates make_strong_word(int32_t kod, uint8_t code5, double b1 = 0.94, double b2 = 0.12) {
    DspRmWordCandidates w{};
    w.logical_kod        = kod;
    w.present            = 1;
    w.std_code_5bit      = code5 & 0x1F;
    w.signal_leader_code = code5 & 0x1F;
    w.eff_ig             = 0;
    w.candidate_count    = 2;
    w.energy             = 1e6;
    w.b1                 = b1;
    w.b2                 = b2;
    const double sgn     = (code5 & 0x10) ? -1.0 : 1.0;
    w.std_refined_corr   = sgn * b1;
    w.candidates[0]      = { code5 & 0x0F, code5 & 0x1F, 0, 0, sgn * b1, sgn * b1, b1, 0.0 };
    const int32_t alt_t  = ((code5 & 0x0F) + 1) & 0x0F;
    w.candidates[1]      = { alt_t, alt_t, 0, 1, b2, b2, b2, b1 - b2 };
    return w;
}

DspRmContextConfig make_spec_test_config() {
    DspRmContextConfig cfg{};
    dsp_rm_context_config_default_v1(&cfg);
    cfg.mode              = DSP_RM_CTX_MODE_MONITOR;
    cfg.sigma_r           = 0.05;
    cfg.sigma_z_min_deg   = 0.20;
    cfg.sigma_z_init_deg  = 0.20;
    cfg.w_hist            = 1.0;
    cfg.history_cap       = 9.0;
    cfg.min_gap           = 1.0;
    cfg.max_residual      = 3.0;
    return cfg;
}

DspRmContextObservation make_clean_zu_obs(
    int32_t frame_num,
    int32_t format_id,
    double zu_deg,
    double md_m,
    int64_t ts_us,
    int32_t qual_stat = 0,
    int32_t seg_id = 1
) {
    const int32_t raw_zu = std::clamp<int32_t>(static_cast<int32_t>(std::lround(zu_deg / 0.025)), 0, 4095);
    const uint8_t c_zuh  = static_cast<uint8_t>((raw_zu >> 7) & 0x1F);
    const uint8_t c_zul  = static_cast<uint8_t>((raw_zu >> 2) & 0x1F);
    const uint8_t c_vib  = static_cast<uint8_t>(((raw_zu & 0x03) << 3) | 0x02); /* low 3 bits = 010 */
    const uint8_t c_hxh  = static_cast<uint8_t>((qual_stat ? 0x02 : 0x00));

    const bool r12 = (format_id == DSP_FMT_STD);
    DspRmContextObservation obs{};
    obs.frame_number     = frame_num;
    obs.format_id        = format_id;
    obs.segment_id       = seg_id;
    obs.is_static_mode   = 1;
    obs.sync_corr_pct    = 92;
    obs.md_valid         = std::isfinite(md_m) ? 1 : 0;
    obs.measured_depth_m = md_m;
    obs.timestamp_us     = ts_us;
    obs.words[0]         = make_strong_word(r12 ? 3 : 4,  c_zuh);
    obs.words[1]         = make_strong_word(r12 ? 4 : 5,  c_zul);
    obs.words[2]         = make_strong_word(r12 ? 29 : 33, c_vib);
    obs.words[3]         = make_strong_word(r12 ? 13 : 15, c_hxh);
    return obs;
}

/* ============================================================================
 * 1. Correlator Candidate Collection (§3.2, §8.1 RM & Grid rows)
 * ============================================================================ */
void test_correlator_candidate_collection() {
    dsp::SoftCorrelator cor;
    cor.set_codebook(0);

    /* A) All 16 templates of both signs (0..31) at eff_ig = 0 and eff_ig = 6 */
    for (int32_t code = 0; code < 32; ++code) {
        const auto& tpl = cor.vec_template(code & 0x0F);
        const double sgn = (code & 0x10) ? -1.0 : 1.0;
        std::vector<double> buf(DSP_VEC_SAMPLES + 12, 0.0);
        for (int i = 0; i < DSP_VEC_SAMPLES; ++i) {
            buf[static_cast<size_t>(i + 6)] = 5000.0 * sgn * tpl[static_cast<size_t>(i)];
        }
        const auto vres = cor.decode_vector_iq(buf.data(), 6, 1.0, 0.0);
        CHECK(vres.code_5bit == static_cast<uint8_t>(code));

        DspRmWordCandidates wc{};
        cor.collect_vector_candidates_iq(buf.data(), 6, 1.0, 0.0, 3, 4, vres.code_5bit, vres.peak_corr, wc);
        CHECK(wc.present == 1);
        CHECK(wc.candidate_count == 4);
        CHECK(wc.signal_leader_code == code);
        CHECK(wc.candidates[0].code_5bit == code);
        CHECK(wc.candidates[0].shift_virt == 0);
        CHECK(wc.b1 > 0.999);
        CHECK(wc.candidates[0].gap_from_leader < 1e-9);
    }

    /* B) Zero energy and NaN window -> present == 0, no synthetic signal */
    std::vector<double> zeros(DSP_VEC_SAMPLES, 0.0);
    DspRmWordCandidates wc_zero{};
    cor.collect_vector_candidates_iq(zeros.data(), 0, 1.0, 0.0, 3, 4, 0, 0.0, wc_zero);
    CHECK(wc_zero.present == 0);
    CHECK(wc_zero.candidate_count == 0);

    std::vector<double> with_nan(DSP_VEC_SAMPLES, 100.0);
    with_nan[100] = std::numeric_limits<double>::quiet_NaN();
    DspRmWordCandidates wc_nan{};
    cor.collect_vector_candidates_iq(with_nan.data(), 0, 1.0, 0.0, 3, 4, 0, 0.0, wc_nan);
    CHECK(wc_nan.present == 0);

    /* C) Exact tie between template 3 and template 7 -> deterministic tie-break (smaller template_id = 3 first) */
    std::vector<double> tie_buf(DSP_VEC_SAMPLES, 0.0);
    const auto& t3 = cor.vec_template(3);
    const auto& t7 = cor.vec_template(7);
    for (int i = 0; i < DSP_VEC_SAMPLES; ++i) {
        tie_buf[static_cast<size_t>(i)] = 1000.0 * (t3[static_cast<size_t>(i)] + t7[static_cast<size_t>(i)]);
    }
    DspRmWordCandidates wc_tie{};
    cor.collect_vector_candidates_iq(tie_buf.data(), 0, 1.0, 0.0, 3, 4, 3, 0.7071, wc_tie);
    CHECK(wc_tie.present == 1);
    CHECK(wc_tie.candidates[0].template_id == 3);
    CHECK(wc_tie.candidates[1].template_id == 7);
    CHECK(std::fabs(wc_tie.b1 - wc_tie.b2) < 1e-6);

    /* D) Different peak positions for two templates: template 5 shifted by +4 virtual samples beats template 2 at 0 after uniform refinement */
    const int32_t ig = 8;
    std::vector<double> shift_buf(static_cast<size_t>(DSP_VEC_SAMPLES + 2 * ig), 0.0);
    const auto& t2 = cor.vec_template(2);
    const auto& t5 = cor.vec_template(5);
    for (int i = 0; i < DSP_VEC_SAMPLES; ++i) {
        shift_buf[static_cast<size_t>(i + ig)] += 600.0 * t2[static_cast<size_t>(i)];
        if (i + ig + 4 < static_cast<int>(shift_buf.size())) {
            shift_buf[static_cast<size_t>(i + ig + 4)] += 900.0 * (-t5[static_cast<size_t>(i)]); /* negative sign -> code 21 */
        }
    }
    const auto vres_s = cor.decode_vector_iq(shift_buf.data(), ig, 1.0, 0.0);
    DspRmWordCandidates wc_s{};
    cor.collect_vector_candidates_iq(shift_buf.data(), ig, 1.0, 0.0, 3, 4, vres_s.code_5bit, vres_s.peak_corr, wc_s);
    CHECK(wc_s.present == 1);
    bool found_t5_neg = false;
    for (int k = 0; k < wc_s.candidate_count; ++k) {
        if (wc_s.candidates[k].template_id == 5) {
            CHECK(wc_s.candidates[k].code_5bit == 21); /* 5 | 16 */
            CHECK(wc_s.candidates[k].shift_virt >= 2);
            found_t5_neg = true;
        }
    }
    CHECK(found_t5_neg);
}

/* ============================================================================
 * 2. Exact Spec Control Example §5.3 (Formats #12 and #13, No History, QUAL_STAT=1, Order-Independence)
 * ============================================================================ */
void test_spec_5_3_control_example() {
    DspRmContextConfig cfg = make_spec_test_config();
    DspRmContextEvaluator* eval = dsp_rm_context_eval_create_v1(&cfg);
    CHECK(eval != nullptr);

    auto run_format_case = [&](int32_t fmt) {
        const bool r12 = (fmt == DSP_FMT_STD);
        dsp_rm_context_eval_reset_v1(eval);

        /* Build §5.3 word ZU_H candidates:
         * 12 (|R|=0.72 -> 39.45 deg, J=9.0), 27 (R=-0.69 -> 87.45 deg, J=0.36),
         * 22 (0.43 -> 71.45 deg, rejected delta=0.29 > 0.15), 5 (0.31 -> 17.05 deg, rejected < 0.35) */
        DspRmWordCandidates w_zuh{};
        w_zuh.logical_kod        = r12 ? 3 : 4;
        w_zuh.present            = 1;
        w_zuh.std_code_5bit      = 12;
        w_zuh.signal_leader_code = 12;
        w_zuh.eff_ig             = 0;
        w_zuh.candidate_count    = 4;
        w_zuh.energy             = 1e6;
        w_zuh.b1                 = 0.72;
        w_zuh.b2                 = 0.69;
        w_zuh.std_refined_corr   = 0.72;
        w_zuh.candidates[0]      = { 12, 12, 0, 0,  0.72,  0.72, 0.72, 0.00 };
        w_zuh.candidates[1]      = { 11, 27, 0, 1, -0.69, -0.69, 0.69, 0.03 };
        w_zuh.candidates[2]      = {  6, 22, 0, 2, -0.43, -0.43, 0.43, 0.29 };
        w_zuh.candidates[3]      = {  5,  5, 0, 3,  0.31,  0.31, 0.31, 0.41 };

        DspRmContextObservation obs{};
        obs.frame_number        = 10;
        obs.format_id           = fmt;
        obs.segment_id          = 1;
        obs.is_static_mode      = 1;
        obs.sync_corr_pct       = 88;
        obs.md_valid            = 1;
        obs.measured_depth_m    = 2500.0;
        obs.timestamp_us        = 1700000000000000LL;
        obs.has_override_pred   = 1;
        obs.override_z_pred_deg = 87.45;
        obs.override_sigma_z_deg= 0.20;
        obs.words[0]            = w_zuh;
        obs.words[1]            = make_strong_word(r12 ? 4 : 5, 10);   /* C[ZU_L] = 10 */
        obs.words[2]            = make_strong_word(r12 ? 29 : 33, 16); /* C[VIBR_H] = 16 -> top 2 bits = 2 */
        obs.words[3]            = make_strong_word(r12 ? 13 : 15, 0);  /* QUAL_STAT = 0 */

        DspRmContextResult res{};
        CHECK(dsp_rm_context_eval_process_v1(eval, &obs, &res) == DSP_OK);
        CHECK(res.status == DSP_RM_CTX_STATUS_RECOVERED);
        CHECK(res.proposed == 1);
        CHECK(res.applied == 0); /* Strictly 0 in MONITOR! */
        CHECK(res.std_codes[0] == 12);
        CHECK(res.context_codes[0] == 27);
        CHECK(std::fabs(res.std_zu_deg - 39.45) < 1e-6);
        CHECK(std::fabs(res.context_zu_deg - 87.45) < 1e-6);
        CHECK(std::fabs(res.j_std - 9.0) < 1e-6);
        CHECK(std::fabs(res.j_best - 0.36) < 1e-6);
        CHECK(std::fabs(res.j_second - 9.0) < 1e-6);
        CHECK(std::fabs(res.gap - 8.64) < 1e-6);
        CHECK(res.valid_hypotheses_count == 2);

        /* Permuted candidate order MUST yield identical result (§8.1 Isolation) */
        dsp_rm_context_eval_reset_v1(eval);
        DspRmContextObservation obs_perm = obs;
        std::swap(obs_perm.words[0].candidates[0], obs_perm.words[0].candidates[1]);
        std::swap(obs_perm.words[0].candidates[2], obs_perm.words[0].candidates[3]);
        DspRmContextResult res_perm{};
        CHECK(dsp_rm_context_eval_process_v1(eval, &obs_perm, &res_perm) == DSP_OK);
        CHECK(res_perm.status == DSP_RM_CTX_STATUS_RECOVERED);
        CHECK(res_perm.context_codes[0] == 27);
        CHECK(std::fabs(res_perm.gap - 8.64) < 1e-6);

        /* Without history -> AMBIGUOUS + NO_HISTORY */
        dsp_rm_context_eval_reset_v1(eval);
        DspRmContextObservation obs_no_hist = obs;
        obs_no_hist.has_override_pred = 0;
        DspRmContextResult res_nh{};
        CHECK(dsp_rm_context_eval_process_v1(eval, &obs_no_hist, &res_nh) == DSP_OK);
        CHECK(res_nh.status == DSP_RM_CTX_STATUS_AMBIGUOUS);
        CHECK(res_nh.proposed == 0);
        CHECK((res_nh.reason_flags & DSP_RM_CTX_REASON_NO_HISTORY) != 0ULL);

        /* With QUAL_STAT = 1 -> REJECTED + BAD_QUAL_STAT */
        dsp_rm_context_eval_reset_v1(eval);
        DspRmContextObservation obs_bad_q = obs;
        obs_bad_q.words[3] = make_strong_word(r12 ? 13 : 15, 0x02); /* bit 1 = 1 -> QUAL_STAT = 1 */
        DspRmContextResult res_bq{};
        CHECK(dsp_rm_context_eval_process_v1(eval, &obs_bad_q, &res_bq) == DSP_OK);
        CHECK(res_bq.status == DSP_RM_CTX_STATUS_REJECTED);
        CHECK(res_bq.proposed == 0);
        CHECK((res_bq.reason_flags & DSP_RM_CTX_REASON_BAD_QUAL_STAT) != 0ULL);
    };

    run_format_case(DSP_FMT_STD);
    run_format_case(DSP_FMT_STD_RETR);
    dsp_rm_context_eval_destroy_v1(eval);
}

/* ============================================================================
 * 3. Shared VIBR_H Bits Protection & ZBT-AMK Error Sentinels (102.20 / 102.30)
 * ============================================================================ */
void test_shared_bits_and_sentinels() {
    DspRmContextConfig cfg = make_spec_test_config();
    DspRmContextEvaluator* eval = dsp_rm_context_eval_create_v1(&cfg);

    /* VIBR_H std = 0b01010 (10 -> top2 = 1, low3 = 010).
     * Candidate 1: 0b10011 (19 -> top2 = 2, low3 = 011 != 010) -> MUST BE EXCLUDED (SHARED_BITS)!
     * Candidate 2: 0b10010 (18 -> top2 = 2, low3 = 010 == 010) -> ALLOWED! */
    DspRmContextObservation obs = make_clean_zu_obs(1, DSP_FMT_STD, 50.0, 1500.0, 1700000000000000LL);
    obs.has_override_pred    = 1;
    obs.override_z_pred_deg  = 50.05;
    obs.override_sigma_z_deg = 0.20;
    DspRmWordCandidates w_vib{};
    w_vib.logical_kod        = 29;
    w_vib.present            = 1;
    w_vib.std_code_5bit      = 10; /* low3 = 010 */
    w_vib.signal_leader_code = 10;
    w_vib.candidate_count    = 3;
    w_vib.energy             = 1e6;
    w_vib.b1                 = 0.70;
    w_vib.b2                 = 0.68;
    w_vib.std_refined_corr   = 0.70;
    w_vib.candidates[0]      = { 10, 10, 0, 0,  0.70,  0.70, 0.70, 0.00 };
    w_vib.candidates[1]      = {  3, 19, 0, 1, -0.68, -0.68, 0.68, 0.02 }; /* low3 = 011 -> forbidden! */
    w_vib.candidates[2]      = {  2, 18, 0, 2, -0.66, -0.66, 0.66, 0.04 }; /* low3 = 010 -> allowed */
    obs.words[2] = w_vib;

    DspRmContextResult res{};
    CHECK(dsp_rm_context_eval_process_v1(eval, &obs, &res) == DSP_OK);
    CHECK(res.excluded_shared_bits_count == 1);
    CHECK((res.reason_flags & DSP_RM_CTX_REASON_SHARED_BITS) != 0ULL);

    /* ZU = 102.20 deg (GKI CRC sentinel) MUST NOT enter reference history */
    dsp_rm_context_eval_reset_v1(eval);
    DspRmContextObservation obs_sent = make_clean_zu_obs(2, DSP_FMT_STD, 102.20, 1500.0, 1700000000000000LL);
    CHECK(dsp_rm_context_eval_process_v1(eval, &obs_sent, &res) == DSP_OK);
    CHECK((res.reason_flags & DSP_RM_CTX_REASON_ZU_SENTINEL) != 0ULL);
    CHECK(res.history_count == 0);

    dsp_rm_context_eval_destroy_v1(eval);
}

/* ============================================================================
 * 4. History Lifecycle: 3 Consecutive Proposals, Trend/Tripping, Genuine Shift Re-Init
 * ============================================================================ */
void test_history_consecutive_limit_trend_and_shift() {
    DspRmContextConfig cfg = make_spec_test_config();
    cfg.confirm_shift_frames      = 3;
    cfg.max_consecutive_proposals = 3;
    DspRmContextEvaluator* eval = dsp_rm_context_eval_create_v1(&cfg);

    /* Feed 5 strong frames around 87.40 deg (with duplicate frame 5 ignored) */
    int64_t ts = 1700000000000000LL;
    DspRmContextResult res{};
    for (int f = 1; f <= 5; ++f) {
        auto o = make_clean_zu_obs(f, DSP_FMT_STD, 87.20 + 0.05 * f, 2000.0 + f * 2.0, ts + f * 30000000LL);
        CHECK(dsp_rm_context_eval_process_v1(eval, &o, &res) == DSP_OK);
        CHECK(res.status == DSP_RM_CTX_STATUS_DIRECT);
    }
    CHECK(res.history_count == 5);
    /* Duplicate frame 5 MUST NOT increase history_count */
    auto dup5 = make_clean_zu_obs(5, DSP_FMT_STD, 87.45, 2010.0, ts + 5 * 30000000LL);
    CHECK(dsp_rm_context_eval_process_v1(eval, &dup5, &res) == DSP_OK);
    CHECK(res.history_count == 5);

    /* Helper to construct ambiguous §5.3 frame (code 12=39.45 vs code 27=87.45) */
    auto make_amb = [&](int32_t fnum, double md, int64_t t) {
        DspRmContextObservation o = make_clean_zu_obs(fnum, DSP_FMT_STD, 87.45, md, t);
        DspRmWordCandidates w{};
        w.logical_kod = 3; w.present = 1; w.std_code_5bit = 12; w.signal_leader_code = 12;
        w.candidate_count = 2; w.energy = 1e6; w.b1 = 0.72; w.b2 = 0.69; w.std_refined_corr = 0.72;
        w.candidates[0] = { 12, 12, 0, 0,  0.72,  0.72, 0.72, 0.00 };
        w.candidates[1] = { 11, 27, 0, 1, -0.69, -0.69, 0.69, 0.03 };
        o.words[0] = w;
        return o;
    };

    /* Proposal #1 -> RECOVERED, W_hist=1.0, history_count stays 5 (recovered NOT added to ref ring!) */
    auto p1 = make_amb(6, 2011.0, ts + 6 * 30000000LL);
    CHECK(dsp_rm_context_eval_process_v1(eval, &p1, &res) == DSP_OK);
    CHECK(res.status == DSP_RM_CTX_STATUS_RECOVERED);
    CHECK(res.consecutive_proposals == 1);
    CHECK(res.history_count == 5);
    CHECK(std::fabs(res.effective_w_hist - 1.0) < 1e-6);

    /* Rejection in between (QUAL_STAT = 1) MUST NOT reset consecutive_proposals (§4.2) */
    auto rej = make_clean_zu_obs(7, DSP_FMT_STD, 87.45, 2012.0, ts + 7 * 30000000LL, /*qual_stat=*/1);
    CHECK(dsp_rm_context_eval_process_v1(eval, &rej, &res) == DSP_OK);
    CHECK(res.status == DSP_RM_CTX_STATUS_REJECTED);
    CHECK(res.consecutive_proposals == 1);

    /* Proposal #2 -> RECOVERED, consecutive_proposals = 2 */
    auto p2 = make_amb(8, 2013.0, ts + 8 * 30000000LL);
    CHECK(dsp_rm_context_eval_process_v1(eval, &p2, &res) == DSP_OK);
    CHECK(res.status == DSP_RM_CTX_STATUS_RECOVERED);
    CHECK(res.consecutive_proposals == 2);

    /* Proposal #3 -> W_hist halved to 0.5, RECOVERED, consecutive_proposals = 3 */
    auto p3 = make_amb(9, 2014.0, ts + 9 * 30000000LL);
    CHECK(dsp_rm_context_eval_process_v1(eval, &p3, &res) == DSP_OK);
    CHECK(std::fabs(res.effective_w_hist - 0.5) < 1e-6);
    CHECK(res.status == DSP_RM_CTX_STATUS_RECOVERED);
    CHECK(res.consecutive_proposals == 3);

    /* Proposal #4 -> PAUSED (AMBIGUOUS + CONSECUTIVE_LIMIT) until direct confirmation! */
    auto p4 = make_amb(10, 2015.0, ts + 10 * 30000000LL);
    CHECK(dsp_rm_context_eval_process_v1(eval, &p4, &res) == DSP_OK);
    CHECK(res.status == DSP_RM_CTX_STATUS_AMBIGUOUS);
    CHECK(res.proposed == 0);
    CHECK((res.reason_flags & DSP_RM_CTX_REASON_CONSECUTIVE_LIMIT) != 0ULL);

    /* Genuine sharp turn: 3 consecutive strong frames at 62.0 deg -> MUST NOT pull back to 87.4 deg;
     * 3rd strong frame triggers SHIFT_REINIT and resets consecutive_proposals to 0! (§4.2) */
    for (int k = 0; k < 3; ++k) {
        auto turn = make_clean_zu_obs(11 + k, DSP_FMT_STD, 62.0, 2016.0 + k, ts + (11 + k) * 30000000LL);
        CHECK(dsp_rm_context_eval_process_v1(eval, &turn, &res) == DSP_OK);
        CHECK(res.status == DSP_RM_CTX_STATUS_DIRECT);
        CHECK(std::fabs(res.context_zu_deg - 62.0) < 1e-6);
        if (k == 2) {
            CHECK((res.reason_flags & DSP_RM_CTX_REASON_SHIFT_REINIT) != 0ULL);
            CHECK(res.consecutive_proposals == 0);
            CHECK(res.history_count == 3);
        }
    }

    /* Trend mode & tripping-up check (§4.1) */
    cfg.use_trend = 1;
    CHECK(dsp_rm_context_eval_configure_v1(eval, &cfg) == DSP_OK);
    dsp_rm_context_eval_reset_v1(eval);
    for (int f = 1; f <= 4; ++f) {
        /* 0.5 deg/m linear build: 20, 25, 30, 35 at MD = 1000, 1010, 1020, 1030 */
        auto o = make_clean_zu_obs(f, DSP_FMT_STD, 15.0 + 5.0 * f, 990.0 + 10.0 * f, ts + f * 30000000LL);
        CHECK(dsp_rm_context_eval_process_v1(eval, &o, &res) == DSP_OK);
    }
    /* Next forward point at MD = 1040 -> trend predicts 40.0 deg */
    auto fwd = make_clean_zu_obs(5, DSP_FMT_STD, 40.0, 1040.0, ts + 5 * 30000000LL);
    CHECK(dsp_rm_context_eval_process_v1(eval, &fwd, &res) == DSP_OK);
    CHECK(std::fabs(res.z_pred_deg - 40.0) < 0.05);

    /* Tripping up (MD drops to 1020 < 1040) -> trend disabled, falls back to Z_ref = 40.0 (not 30.0) */
    auto up = make_clean_zu_obs(6, DSP_FMT_STD, 40.0, 1020.0, ts + 6 * 30000000LL);
    CHECK(dsp_rm_context_eval_process_v1(eval, &up, &res) == DSP_OK);
    CHECK(std::fabs(res.z_pred_deg - 40.0) < 0.05);

    dsp_rm_context_eval_destroy_v1(eval);
}

/* ============================================================================
 * 5. Live DspEngine Compatibility (OFF vs MONITOR Bit-Exact) & Multi-Frame Queue (§6, §8.1)
 * ============================================================================ */
std::vector<double> synth_fmt12_frame(const DspConfig& cfg, double zu_deg, double amp = 10000.0) {
    dsp::FrameDecoder dec;
    dec.configure(cfg);
    dsp::SoftCorrelator cor;
    cor.set_codebook(cfg.ncod);
    const int32_t total_phys = dec.total_physical_vectors();
    const double step_h = dsp::compute_nominal_step_h(cfg.sample_rate_hz, cfg.carrier_freq_hz, cfg.source_type);

    const int32_t raw_zu = std::clamp<int32_t>(static_cast<int32_t>(std::lround(zu_deg / 0.025)), 0, 4095);
    std::vector<uint8_t> cod(static_cast<size_t>(dsp::get_format_geometry(cfg.format_id).base_vectors), 0u);
    cod[0] = 0x11;
    const bool r12 = (cfg.format_id == DSP_FMT_STD);
    cod[r12 ? 3 : 4]   = static_cast<uint8_t>((raw_zu >> 7) & 0x1F);
    cod[r12 ? 4 : 5]   = static_cast<uint8_t>((raw_zu >> 2) & 0x1F);
    cod[r12 ? 29 : 33] = static_cast<uint8_t>((raw_zu & 0x03) << 3);
    cod[r12 ? 13 : 15] = 0x00; /* QUAL_STAT = 0 */

    std::vector<double> virt;
    virt.reserve(static_cast<size_t>(DSP_SYNC_SAMPLES + total_phys * DSP_VEC_SAMPLES));
    for (int i = 0; i < DSP_SYNC_SAMPLES; ++i) virt.push_back(amp * cor.sync_template()[static_cast<size_t>(i)]);
    for (int slot = 0; slot < total_phys; ++slot) {
        const int32_t kod = dec.physical_to_logical_kod(slot);
        if (kod < 0) {
            for (int i = 0; i < DSP_VEC_SAMPLES; ++i) virt.push_back(0.0);
        } else {
            const uint8_t c = cod[static_cast<size_t>(kod)];
            const auto& tmpl = cor.vec_template(c & 0x0F);
            const double sgn = (c & 0x10) ? -1.0 : 1.0;
            for (int i = 0; i < DSP_VEC_SAMPLES; ++i) virt.push_back(amp * sgn * tmpl[static_cast<size_t>(i)]);
        }
    }
    const size_t n_in = static_cast<size_t>(std::ceil(static_cast<double>(virt.size()) * step_h));
    std::vector<double> out(n_in, 0.0);
    for (size_t k = 0; k < n_in; ++k) {
        const double vp = static_cast<double>(k) / step_h;
        const size_t i0 = std::min(static_cast<size_t>(vp), virt.size() - 1);
        const size_t i1 = std::min(i0 + 1, virt.size() - 1);
        out[k] = virt[i0] + (vp - static_cast<double>(i0)) * (virt[i1] - virt[i0]);
    }
    return out;
}

void test_live_engine_off_vs_monitor_and_multiframe_queue() {
    DspConfig dcfg{};
    dsp_config_default(&dcfg);
    dcfg.format_id         = DSP_FMT_STD;
    dcfg.carrier_freq_hz   = 5.0;
    dcfg.sample_rate_hz    = 250.0;
    dcfg.corrector_enabled = 0;
    dcfg.enable_step_track = 0;

    std::vector<DspFrameData> frames_off, frames_mon;
    DspCallbacks cb_off{}, cb_mon{};
    cb_off.user_data = &frames_off;
    cb_off.on_frame = [](const DspFrameData* f, void* ud) { static_cast<std::vector<DspFrameData>*>(ud)->push_back(*f); };
    cb_mon.user_data = &frames_mon;
    cb_mon.on_frame = [](const DspFrameData* f, void* ud) { static_cast<std::vector<DspFrameData>*>(ud)->push_back(*f); };

    DspEngine* eng_off = dsp_create(&dcfg, &cb_off);
    DspEngine* eng_mon = dsp_create(&dcfg, &cb_mon);
    CHECK(eng_off != nullptr && eng_mon != nullptr);
    CHECK(dsp_set_pc_filter_mode(eng_off, -1) == DSP_OK);
    CHECK(dsp_set_pc_filter_mode(eng_mon, -1) == DSP_OK);

    DspRmContextConfig rm_cfg{};
    dsp_rm_context_config_default_v1(&rm_cfg);
    rm_cfg.mode = DSP_RM_CTX_MODE_MONITOR;
    CHECK(dsp_set_rm_context_config_v1(eng_mon, &rm_cfg) == DSP_OK);
    CHECK(dsp_set_rm_context_frame_context_v1(eng_mon, 2100.0, 1, 1700000000000000LL) == DSP_OK);

    /* Push TWO complete Format #12 frames in a SINGLE dsp_push_samples call! (§6 multi-frame burst) */
    std::vector<double> burst(400, 0.0);
    auto f1 = synth_fmt12_frame(dcfg, 45.25);
    auto f2 = synth_fmt12_frame(dcfg, 45.30);
    burst.insert(burst.end(), f1.begin(), f1.end());
    burst.insert(burst.end(), 300, 0.0);
    burst.insert(burst.end(), f2.begin(), f2.end());
    burst.insert(burst.end(), 400, 0.0);

    CHECK(dsp_push_samples(eng_off, burst.data(), static_cast<int32_t>(burst.size()), 0) == DSP_OK);
    CHECK(dsp_push_samples(eng_mon, burst.data(), static_cast<int32_t>(burst.size()), 0) == DSP_OK);

    /* Standard outputs in OFF vs MONITOR MUST match bit-for-bit! (§8.1 Compatibility) */
    CHECK(frames_off.size() == 2);
    CHECK(frames_mon.size() == 2);
    for (size_t i = 0; i < 2; ++i) {
        CHECK(std::memcmp(&frames_off[i], &frames_mon[i], sizeof(DspFrameData)) == 0);
    }

    /* Per-frame queue MUST deliver BOTH results in order without losing frame 1! */
    DspRmContextResult r1{}, r2{}, r3{};
    CHECK(dsp_rm_context_take_result_v1(eng_mon, &r1) == DSP_OK);
    CHECK(dsp_rm_context_take_result_v1(eng_mon, &r2) == DSP_OK);
    CHECK(dsp_rm_context_take_result_v1(eng_mon, &r3) == DSP_ERR_NOT_FOUND);
    CHECK(r1.frame_number == 1);
    CHECK(r2.frame_number == 2);
    CHECK(r1.status == DSP_RM_CTX_STATUS_DIRECT);
    CHECK(r2.status == DSP_RM_CTX_STATUS_DIRECT);
    CHECK(std::fabs(r1.std_zu_deg - 45.25) < 0.05);
    CHECK(std::fabs(r2.std_zu_deg - 45.30) < 0.05);
    CHECK(r1.applied == 0 && r2.applied == 0);

    /* OFF engine produces NO RM context results */
    CHECK(dsp_rm_context_take_result_v1(eng_off, &r3) == DSP_ERR_NOT_FOUND);

    /* Converged SP-anchored grid (search_window_ig = 0, eff_ig = 0):
     * Orthogonal RM(1,4) templates have b1 ~ 0.99, b2 ~ 0.00 -> Strong -> populates reference history */
    dcfg.search_window_ig = 0;
    CHECK(dsp_configure(eng_off, &dcfg) == DSP_OK);
    CHECK(dsp_configure(eng_mon, &dcfg) == DSP_OK);
    CHECK(dsp_rm_context_reset_v1(eng_mon) == DSP_OK);
    frames_off.clear();
    frames_mon.clear();

    CHECK(dsp_push_samples(eng_off, burst.data(), static_cast<int32_t>(burst.size()), 0) == DSP_OK);
    CHECK(dsp_push_samples(eng_mon, burst.data(), static_cast<int32_t>(burst.size()), 0) == DSP_OK);
    CHECK(frames_off.size() == 2 && frames_mon.size() == 2);
    for (size_t i = 0; i < 2; ++i) {
        CHECK(std::memcmp(&frames_off[i], &frames_mon[i], sizeof(DspFrameData)) == 0);
    }
    CHECK(dsp_rm_context_take_result_v1(eng_mon, &r1) == DSP_OK);
    CHECK(dsp_rm_context_take_result_v1(eng_mon, &r2) == DSP_OK);
    CHECK(dsp_rm_context_take_result_v1(eng_mon, &r3) == DSP_ERR_NOT_FOUND);
    CHECK(r1.status == DSP_RM_CTX_STATUS_DIRECT);
    CHECK(r2.status == DSP_RM_CTX_STATUS_DIRECT);
    CHECK(r1.history_count == 1);
    CHECK(r2.history_count == 2);
    CHECK(std::fabs(r2.z_pred_deg - 45.25) < 0.05);
    CHECK((r1.reason_flags & DSP_RM_CTX_REASON_DISCONTINUITY) == 0ULL);
    CHECK(r1.applied == 0 && r2.applied == 0);

    /* Unsupported format (#1) in MONITOR -> REJECTED + UNSUPPORTED_FORMAT, standard path unchanged */
    dcfg.format_id = DSP_FMT_STD_GK;
    CHECK(dsp_configure(eng_mon, &dcfg) == DSP_OK);
    DspRmContextObservation unsup{};
    unsup.format_id = DSP_FMT_STD_GK;
    DspRmContextEvaluator* ev = dsp_rm_context_eval_create_v1(&rm_cfg);
    CHECK(dsp_rm_context_eval_process_v1(ev, &unsup, &r3) == DSP_OK);
    CHECK(r3.status == DSP_RM_CTX_STATUS_REJECTED);
    CHECK((r3.reason_flags & DSP_RM_CTX_REASON_UNSUPPORTED_FORMAT) != 0ULL);
    dsp_rm_context_eval_destroy_v1(ev);

    dsp_destroy(eng_off);
    dsp_destroy(eng_mon);
}

} // namespace

int main() {
    test_correlator_candidate_collection();
    test_spec_5_3_control_example();
    test_shared_bits_and_sentinels();
    test_history_consecutive_limit_trend_and_shift();
    test_live_engine_off_vs_monitor_and_multiframe_queue();

    if (g_failures == 0) {
        std::printf("[PASS] All RmContextDecodingTests passed!\n");
        return 0;
    }
    std::fprintf(stderr, "[FAIL] RmContextDecodingTests had %d failures.\n", g_failures);
    return 1;
}
