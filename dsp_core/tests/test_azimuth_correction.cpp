#include "../include/dsp_core_api.h"
#include "../src/azimuth_corrector.hpp"
#include "../src/correlator.hpp"
#include "../src/dsp_internal.hpp"
#include "../src/frame_decoder.hpp"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdio>
#include <cstdlib>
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

constexpr double kPi      = 3.14159265358979323846;
constexpr double kDeg2Rad = kPi / 180.0;
constexpr double kNaN     = std::numeric_limits<double>::quiet_NaN();

struct MagVec {
    double hx;
    double hy;
    double hz;
};

/* Independent physical forward model matching the right-handed tool frame of ZBT-AMK / KORDAT2k:
 *   g_u = (-sin(ZU)*cos(OTK), +sin(ZU)*sin(OTK), cos(ZU))
 *   H_tool(A, ZU, OTK, Hop, I) + axial_interference_hz * e_z */
MagVec forward_mag_tool(
    double mag_az_deg,
    double zu_deg,
    double otk_deg,
    double hop_nt,
    double dip_deg,
    double axial_bias_hz_nt = 0.0,
    double trans_bias_hx_nt = 0.0,
    double trans_bias_hy_nt = 0.0
) {
    const double a = mag_az_deg * kDeg2Rad;
    const double z = zu_deg * kDeg2Rad;
    const double o = otk_deg * kDeg2Rad;
    const double I = dip_deg * kDeg2Rad;

    const double cosI = std::cos(I);
    const double sinI = std::sin(I);
    const double cosZ = std::cos(z);
    const double sinZ = std::sin(z);
    const double cosO = std::cos(o);
    const double sinO = std::sin(o);
    const double cosA = std::cos(a);
    const double sinA = std::sin(a);

    MagVec v{};
    v.hx = hop_nt * ((cosZ * cosO * cosA - sinO * sinA) * cosI - sinZ * cosO * sinI) + trans_bias_hx_nt;
    v.hy = hop_nt * ((-cosZ * sinO * cosA - cosO * sinA) * cosI + sinZ * sinO * sinI) + trans_bias_hy_nt;
    v.hz = hop_nt * (sinZ * cosA * cosI + cosZ * sinI) + axial_bias_hz_nt;
    return v;
}

DspAzimuthConfig make_confirmed_config() {
    DspAzimuthConfig cfg{};
    dsp_azimuth_config_default_v1(&cfg);
    cfg.well_params_confirmed    = 1;
    cfg.ref_hop_nt               = 50000.0;
    cfg.ref_dip_deg              = 70.0;
    cfg.ref_dec_deg              = 12.5;
    cfg.meridian_convergence_deg = 2.0;
    cfg.grid_convergence_sign    = -1; /* Grid = True - Convergence */
    cfg.ref_g_total              = 1.0;
    cfg.min_rel_pct              = 55;
    return cfg;
}

DspAzimuthObservation make_obs(
    int32_t frame_num,
    double mag_az_deg,
    double zu_deg,
    double otk_deg,
    const DspAzimuthConfig& cfg,
    double md_m = 1500.0,
    int64_t ts_us = 1700000000000000LL,
    double axial_hz_nt = 0.0,
    double trans_hx_nt = 0.0,
    double trans_hy_nt = 0.0
) {
    const MagVec h = forward_mag_tool(
        mag_az_deg, zu_deg, otk_deg, cfg.ref_hop_nt, cfg.ref_dip_deg,
        axial_hz_nt, trans_hx_nt, trans_hy_nt);
    DspAzimuthObservation obs{};
    obs.frame_number      = frame_num;
    obs.format_id         = DSP_FMT_STD_GK;
    obs.is_static_mode    = 1;
    obs.qual_stat         = 0; /* ZBT-AMK: 0 = OK */
    obs.crc_valid         = -1;
    obs.fields_complete   = 1;
    obs.min_incl_rel_pct  = 92;
    obs.sync_corr_pct     = 90;
    obs.had_discontinuity = 0;
    obs.h_saturated       = 0;
    obs.zu_deg            = zu_deg;
    obs.otk_stat_deg      = otk_deg;
    obs.g_total           = 1.0;
    obs.hx_nt             = h.hx;
    obs.hy_nt             = h.hy;
    obs.hz_nt             = h.hz;
    obs.measured_depth_m  = md_m;
    obs.timestamp_us      = ts_us;
    return obs;
}

/* Pack bits from src[src_hi..src_lo] into dst_5bit[dst_hi..dst_lo] */
void pack_bits_5(uint16_t src, int src_hi, int src_lo, uint8_t& dst, int /*dst_hi*/, int dst_lo) {
    const int width = src_hi - src_lo + 1;
    const uint16_t mask = static_cast<uint16_t>((1u << width) - 1u);
    const uint8_t val = static_cast<uint8_t>((src >> src_lo) & mask);
    dst = static_cast<uint8_t>((dst & ~(mask << dst_lo)) | (val << dst_lo));
}

/* Encode exact ZTS wire vectors for Format #1, #11, #12, #13, or #2 (verified against grand_zap2.c) */
std::vector<uint8_t> encode_zts_format_vectors(
    int32_t format_id,
    double zu_deg,
    double otk_stat_deg,
    double g_total,
    int32_t hx_nt,
    int32_t hy_nt,
    int32_t hz_nt,
    int32_t qual_stat,
    int32_t is_static
) {
    const auto geom = dsp::get_format_geometry(format_id);
    std::vector<uint8_t> cod(static_cast<size_t>(geom.base_vectors), 0u);
    cod[0] = static_cast<uint8_t>((is_static ? 0x10u : 0x00u) | 0x01u);

    auto quant_h = [](int32_t h_nt, int& dbl) -> uint16_t {
        int32_t q = static_cast<int32_t>(std::lround(static_cast<double>(h_nt) / 40.0));
        dbl = 0;
        if (q > 2047 || q < -2048) {
            dbl = 1;
            q = static_cast<int32_t>(std::lround(static_cast<double>(q) / 2.0));
        }
        q = std::clamp<int32_t>(q, -2048, 2047);
        return static_cast<uint16_t>(q & 0x0FFFu);
    };

    int hx_dbl = 0, hy_dbl = 0, hz_dbl = 0;
    const uint16_t hx12 = quant_h(hx_nt, hx_dbl);
    const uint16_t hy12 = quant_h(hy_nt, hy_dbl);
    const uint16_t hz12 = quant_h(hz_nt, hz_dbl);

    const uint16_t zu_raw = static_cast<uint16_t>(
        std::clamp<int32_t>(static_cast<int32_t>(std::lround(zu_deg * 100.0 * 4096.0 / 10240.0)), 0, 4095));
    const uint16_t otk_raw = static_cast<uint16_t>(
        std::clamp<int32_t>(static_cast<int32_t>(std::lround(otk_stat_deg / 0.4)), 0, 900));
    const int32_t g_signed = std::clamp<int32_t>(
        static_cast<int32_t>(std::lround((g_total - 1.0) * 4096.0)), -512, 511);
    const uint16_t g10 = static_cast<uint16_t>(g_signed & 0x03FFu);

    if (format_id == DSP_FMT_STD_GK || format_id == DSP_FMT_GK_RETR) {
        const bool r1 = (format_id == DSP_FMT_STD_GK);
        const int ZU_H = r1 ? 5 : 6, ZU_L = r1 ? 6 : 7, AZ4_H = r1 ? 37 : 41;
        const int GMOD_H = r1 ? 7 : 8, GMOD_L = r1 ? 16 : 18;
        const int OTKu_H = r1 ? 10 : 11, OTKu_L = r1 ? 11 : 12;
        const int HX_H = r1 ? 17 : 19, HX_M = r1 ? 18 : 20, HX_L = r1 ? 21 : 23;
        const int HY_H = r1 ? 22 : 24, HY_M = r1 ? 27 : 30, HY_L = r1 ? 28 : 31;
        const int HZ_H = r1 ? 31 : 34, HZ_L = r1 ? 32 : 35;

        cod[ZU_H]   = static_cast<uint8_t>((zu_raw >> 7) & 0x1Fu);
        cod[ZU_L]   = static_cast<uint8_t>((zu_raw >> 2) & 0x1Fu);
        cod[AZ4_H]  = static_cast<uint8_t>((zu_raw & 0x03u) << 3);
        cod[GMOD_H] = static_cast<uint8_t>((g10 >> 5) & 0x1Fu);
        cod[GMOD_L] = static_cast<uint8_t>(g10 & 0x1Fu);
        cod[OTKu_H] = static_cast<uint8_t>((otk_raw >> 5) & 0x1Fu);
        cod[OTKu_L] = static_cast<uint8_t>(otk_raw & 0x1Fu);

        cod[HX_H] = static_cast<uint8_t>((hx_dbl << 4) | (hy_dbl << 3) | (hz_dbl << 2) | ((qual_stat ? 1 : 0) << 1));
        pack_bits_5(hx12, 11, 11, cod[HX_H], 0, 0);
        pack_bits_5(hx12, 10,  6, cod[HX_M], 4, 0);
        pack_bits_5(hx12,  5,  1, cod[HX_L], 4, 0);
        pack_bits_5(hx12,  0,  0, cod[HY_H], 4, 4);

        pack_bits_5(hy12, 11,  8, cod[HY_H], 3, 0);
        pack_bits_5(hy12,  7,  3, cod[HY_M], 4, 0);
        pack_bits_5(hy12,  2,  0, cod[HY_L], 4, 2);

        pack_bits_5(hz12, 11, 10, cod[HY_L], 1, 0);
        pack_bits_5(hz12,  9,  5, cod[HZ_H], 4, 0);
        pack_bits_5(hz12,  4,  0, cod[HZ_L], 4, 0);
    } else if (format_id == DSP_FMT_STD || format_id == DSP_FMT_STD_RETR) {
        const bool r12 = (format_id == DSP_FMT_STD);
        const int ZU_H = r12 ? 3 : 4, ZU_L = r12 ? 4 : 5, VIBR_H = r12 ? 29 : 33;
        const int GMOD_H = r12 ? 5 : 6, GMOD_L = r12 ? 12 : 14;
        const int OTKu_H = r12 ? 8 : 9, OTKu_L = r12 ? 9 : 10;
        const int HX_H = r12 ? 13 : 15, HX_M = r12 ? 14 : 16, HX_L = r12 ? 17 : 19;
        const int HY_H = r12 ? 18 : 20, HY_M = r12 ? 21 : 24, HY_L = r12 ? 22 : 25;
        const int HZ_H = r12 ? 25 : 28, HZ_L = r12 ? 26 : 29;

        cod[ZU_H]   = static_cast<uint8_t>((zu_raw >> 7) & 0x1Fu);
        cod[ZU_L]   = static_cast<uint8_t>((zu_raw >> 2) & 0x1Fu);
        cod[VIBR_H] = static_cast<uint8_t>((zu_raw & 0x03u) << 3);
        cod[GMOD_H] = static_cast<uint8_t>((g10 >> 5) & 0x1Fu);
        cod[GMOD_L] = static_cast<uint8_t>(g10 & 0x1Fu);
        cod[OTKu_H] = static_cast<uint8_t>((otk_raw >> 5) & 0x1Fu);
        cod[OTKu_L] = static_cast<uint8_t>(otk_raw & 0x1Fu);

        cod[HX_H] = static_cast<uint8_t>((hx_dbl << 4) | (hy_dbl << 3) | (hz_dbl << 2) | ((qual_stat ? 1 : 0) << 1));
        pack_bits_5(hx12, 11, 11, cod[HX_H], 0, 0);
        pack_bits_5(hx12, 10,  6, cod[HX_M], 4, 0);
        pack_bits_5(hx12,  5,  1, cod[HX_L], 4, 0);
        pack_bits_5(hx12,  0,  0, cod[HY_H], 4, 4);

        pack_bits_5(hy12, 11,  8, cod[HY_H], 3, 0);
        pack_bits_5(hy12,  7,  3, cod[HY_M], 4, 0);
        pack_bits_5(hy12,  2,  0, cod[HY_L], 4, 2);

        pack_bits_5(hz12, 11, 10, cod[HY_L], 1, 0);
        pack_bits_5(hz12,  9,  5, cod[HZ_H], 4, 0);
        pack_bits_5(hz12,  4,  0, cod[HZ_L], 4, 0);
    } else if (format_id == DSP_FMT_NDM_GK_RETR) {
        cod[12]  = static_cast<uint8_t>((zu_raw >> 7) & 0x1Fu);
        cod[13]  = static_cast<uint8_t>((zu_raw >> 2) & 0x1Fu);
        cod[100] = static_cast<uint8_t>((zu_raw & 0x03u) << 3);
        cod[14]  = static_cast<uint8_t>((g10 >> 5) & 0x1Fu);
        cod[28]  = static_cast<uint8_t>(g10 & 0x1Fu);
        cod[15]  = static_cast<uint8_t>((otk_raw >> 5) & 0x1Fu);
        cod[16]  = static_cast<uint8_t>(otk_raw & 0x1Fu);

        pack_bits_5(hx12, 11, 7, cod[29], 4, 0);
        pack_bits_5(hx12,  6, 2, cod[30], 4, 0);
        pack_bits_5(hx12,  1, 0, cod[31], 4, 3);

        pack_bits_5(hy12, 11, 9, cod[31], 2, 0);
        pack_bits_5(hy12,  8, 4, cod[32], 4, 0);
        pack_bits_5(hy12,  3, 2, cod[36], 4, 3);
        pack_bits_5(hy12,  1, 0, cod[38], 4, 3);

        pack_bits_5(hz12, 11, 10, cod[40], 4, 3);
        pack_bits_5(hz12,  9,  8, cod[42], 4, 3);
        pack_bits_5(hz12,  7,  3, cod[44], 4, 0);
        pack_bits_5(hz12,  2,  0, cod[45], 4, 2);
        pack_bits_5(static_cast<uint16_t>(qual_stat ? 1 : 0), 0, 0, cod[45], 1, 1);
        cod[46] = static_cast<uint8_t>((hx_dbl << 4) | (hy_dbl << 3) | (hz_dbl << 2));
    }
    return cod;
}

/* Synthesize modulated 250 Hz baseband signal for one complete telemetry frame */
std::vector<double> synthesize_frame_signal(
    const DspConfig& cfg,
    const std::vector<uint8_t>& logical_codes,
    double amplitude = 10000.0
) {
    dsp::FrameDecoder dec;
    dec.configure(cfg);
    dsp::SoftCorrelator cor;
    cor.set_codebook(cfg.ncod);
    const int32_t total_phys = dec.total_physical_vectors();
    const double step_h = dsp::compute_nominal_step_h(cfg.sample_rate_hz, cfg.carrier_freq_hz, cfg.source_type);

    std::vector<double> virt;
    virt.reserve(static_cast<size_t>(DSP_SYNC_SAMPLES + total_phys * DSP_VEC_SAMPLES));
    for (int i = 0; i < DSP_SYNC_SAMPLES; ++i) {
        virt.push_back(amplitude * cor.sync_template()[static_cast<size_t>(i)]);
    }
    for (int slot = 0; slot < total_phys; ++slot) {
        const int32_t kod = dec.physical_to_logical_kod(slot);
        if (kod < 0) {
            for (int i = 0; i < DSP_VEC_SAMPLES; ++i) virt.push_back(0.0);
        } else {
            const uint8_t code = (static_cast<size_t>(kod) < logical_codes.size()) ? logical_codes[static_cast<size_t>(kod)] : 0u;
            const auto& tmpl = cor.vec_template(code & 0x0Fu);
            const double sign = (code & 0x10u) ? -1.0 : 1.0;
            for (int i = 0; i < DSP_VEC_SAMPLES; ++i) {
                virt.push_back(amplitude * sign * tmpl[static_cast<size_t>(i)]);
            }
        }
    }

    const size_t n_in = static_cast<size_t>(std::ceil(static_cast<double>(virt.size()) * step_h));
    std::vector<double> out(n_in, 0.0);
    for (size_t k = 0; k < n_in; ++k) {
        const double vpos = static_cast<double>(k) / step_h;
        const size_t i0 = std::min(static_cast<size_t>(vpos), virt.size() - 1);
        const size_t i1 = std::min(i0 + 1, virt.size() - 1);
        const double frac = vpos - static_cast<double>(i0);
        out[k] = virt[i0] + frac * (virt[i1] - virt[i0]);
    }
    return out;
}

/* ============================================================================
 * 1. Independent Ground-Truth Forward Model Across Angles, Toolfaces & Axial Bias
 * ============================================================================ */
void test_forward_model_and_geodetic_frames() {
    DspAzimuthConfig cfg = make_confirmed_config();
    DspAzimuthEvaluator* eval = dsp_azimuth_eval_create_v1(&cfg);
    CHECK(eval != nullptr);

    const double test_az[]  = { 0.5, 45.0, 123.4, 237.8, 359.3 };
    const double test_zu[]  = { 15.0, 45.0, 68.0, 112.0, 145.0 };
    const double test_otk[] = { 0.0, 72.5, 180.0, 295.0 };

    int32_t fnum = 1;
    for (double az : test_az) {
        for (double zu : test_zu) {
            for (double otk : test_otk) {
                dsp_azimuth_eval_reset_v1(eval, 1);
                const int32_t cur_fnum = fnum++;
                /* Include +7500 nT axial BHA interference: Standard MUST compensate it and remain VALID! */
                DspAzimuthObservation obs = make_obs(cur_fnum, az, zu, otk, cfg, 1500.0, 1700000000000000LL + static_cast<int64_t>(cur_fnum) * 1000000LL, 7500.0);
                DspAzimuthResult res{};
                CHECK(dsp_azimuth_eval_process_v1(eval, &obs, &res) == DSP_OK);
                CHECK(res.status == DSP_AZ_STATUS_VALID);
                CHECK(res.active_method == DSP_AZ_METHOD_STANDARD);
                CHECK(dsp::azimuth_circ_dist(res.corr_mag_az_deg, az) < 1e-4);
                CHECK(dsp::azimuth_circ_dist(res.true_az_deg, dsp::azimuth_wrap360(az + cfg.ref_dec_deg)) < 1e-4);
                CHECK(dsp::azimuth_circ_dist(res.grid_az_deg, dsp::azimuth_wrap360(az + cfg.ref_dec_deg - cfg.meridian_convergence_deg)) < 1e-4);
                CHECK((res.reason_flags & DSP_AZ_REASON_MAG_AXIAL_ANOMALY_WARN) != 0ULL);
                CHECK((res.reason_flags & DSP_AZ_REASON_UNCERTAINTY_UNCALIBRATED) != 0ULL);
                CHECK(res.uncertainty_calibrated == 0);
                CHECK(std::isfinite(res.raw_mag_az_deg));
                /* Off-meridian wells (|sin(A)| > 0.3) exhibit strong raw azimuth bias from axial Hz,
                 * whereas Standard correction compensates it to machine precision. */
                if (std::fabs(std::sin(az * kDeg2Rad)) > 0.3 && std::fabs(std::sin(zu * kDeg2Rad)) > 0.3) {
                    CHECK(dsp::azimuth_circ_dist(res.raw_mag_az_deg, az) > 1.0);
                }
            }
        }
    }

    /* Verify Grid convergence sign = +1 option explicitly */
    cfg.grid_convergence_sign = +1;
    CHECK(dsp_azimuth_eval_configure_v1(eval, &cfg) == DSP_OK);
    dsp_azimuth_eval_reset_v1(eval, 1);
    DspAzimuthObservation obs = make_obs(999, 100.0, 40.0, 30.0, cfg);
    DspAzimuthResult res{};
    CHECK(dsp_azimuth_eval_process_v1(eval, &obs, &res) == DSP_OK);
    CHECK(dsp::azimuth_circ_dist(res.true_az_deg, 112.5) < 1e-4);
    CHECK(dsp::azimuth_circ_dist(res.grid_az_deg, 114.5) < 1e-4);

    dsp_azimuth_eval_destroy_v1(eval);
}

/* ============================================================================
 * 2. Approach to 90 deg From Both Sides, Point 90 deg, Hysteresis & Reverse Transition
 * ============================================================================ */
void test_near_90_transitions_hysteresis_and_hard_drop() {
    DspAzimuthConfig cfg = make_confirmed_config();
    cfg.switch_confirm_frames = 2;
    DspAzimuthEvaluator* eval = dsp_azimuth_eval_create_v1(&cfg);
    CHECK(eval != nullptr);

    const double target_az = 135.0;
    const double otk = 40.0;
    int64_t ts = 1700000000000000LL;
    double md = 2000.0;

    /* 1) Establish Standard at ZU = 55 deg (sets carried ref + last_good) */
    DspAzimuthObservation obs1 = make_obs(1, target_az, 55.0, otk, cfg, md, ts);
    DspAzimuthResult res{};
    CHECK(dsp_azimuth_eval_process_v1(eval, &obs1, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_VALID);
    CHECK(res.active_method == DSP_AZ_METHOD_STANDARD);
    CHECK(res.has_last_good == 1);
    CHECK(res.last_good_frame_number == 1);

    /* 2) Sudden hard failure of Standard at ZU = 90.0 deg -> MUST immediately drop VALID!
     *    First frame at 90.0 deg counts as 1/2 confirmations -> status MUST be UNAVAILABLE
     *    (NOT emitting old Standard value as new!), while last_good preserves frame 1. */
    ts += 10000000LL; md += 5.0;
    DspAzimuthObservation obs2 = make_obs(2, target_az, 90.0, otk, cfg, md, ts);
    CHECK(dsp_azimuth_eval_process_v1(eval, &obs2, &res) == DSP_OK);
    CHECK(res.std_suitable == 0);
    CHECK(res.nubt_suitable == 1);
    CHECK(res.status == DSP_AZ_STATUS_UNAVAILABLE);
    CHECK(std::isnan(res.corr_mag_az_deg));
    CHECK(std::isnan(res.true_az_deg));
    CHECK((res.reason_flags & DSP_AZ_REASON_SWITCH_CONFIRMING) != 0ULL);
    CHECK(res.pending_switch_method == DSP_AZ_METHOD_NUBT);
    CHECK(res.pending_switch_count == 1);
    CHECK(res.has_last_good == 1);
    CHECK(res.last_good_frame_number == 1);

    /* 3) Repeating the SAME frame (same frame_number & timestamp) MUST NOT advance confirmation count! (§2) */
    CHECK(dsp_azimuth_eval_process_v1(eval, &obs2, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_UNAVAILABLE);
    CHECK(res.pending_switch_count == 1);

    /* 4) Second DISTINCT new valid frame at ZU = 90.0 deg completes confirmation -> NUBT VALID! */
    ts += 10000000LL; md += 5.0;
    DspAzimuthObservation obs3 = make_obs(3, target_az, 90.0, otk, cfg, md, ts);
    CHECK(dsp_azimuth_eval_process_v1(eval, &obs3, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_VALID);
    CHECK(res.active_method == DSP_AZ_METHOD_NUBT);
    CHECK(dsp::azimuth_circ_dist(res.corr_mag_az_deg, target_az) < 1e-4);

    /* 5) Crossing 90 deg to ZU = 94 deg stays on NUBT cleanly */
    ts += 10000000LL; md += 5.0;
    DspAzimuthObservation obs4 = make_obs(4, target_az, 94.0, otk, cfg, md, ts);
    CHECK(dsp_azimuth_eval_process_v1(eval, &obs4, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_VALID);
    CHECK(res.active_method == DSP_AZ_METHOD_NUBT);
    CHECK(dsp::azimuth_circ_dist(res.corr_mag_az_deg, target_az) < 1e-4);

    /* 6) Reverse transition: return to ZU = 125 deg (approach from > 90 side) -> 2 frames confirm switch back to Standard */
    ts += 10000000LL; md += 5.0;
    DspAzimuthObservation obs5 = make_obs(5, target_az, 125.0, otk, cfg, md, ts);
    CHECK(dsp_azimuth_eval_process_v1(eval, &obs5, &res) == DSP_OK);
    CHECK(res.active_method == DSP_AZ_METHOD_NUBT); /* Still on NUBT during 1/2 confirmation while NUBT is suitable */
    CHECK(res.pending_switch_method == DSP_AZ_METHOD_STANDARD);
    CHECK(res.pending_switch_count == 1);

    ts += 10000000LL; md += 5.0;
    DspAzimuthObservation obs6 = make_obs(6, target_az, 125.0, otk, cfg, md, ts);
    CHECK(dsp_azimuth_eval_process_v1(eval, &obs6, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_VALID);
    CHECK(res.active_method == DSP_AZ_METHOD_STANDARD);
    CHECK(dsp::azimuth_circ_dist(res.corr_mag_az_deg, target_az) < 1e-4);

    dsp_azimuth_eval_destroy_v1(eval);
}

/* ============================================================================
 * 3. Near-Vertical Degeneracy & Q > 0 / Q ≈ 0 / Q < 0 Cases
 * ============================================================================ */
void test_vertical_and_q_regimes() {
    DspAzimuthConfig cfg = make_confirmed_config();
    cfg.operator_ref_valid = 1;
    cfg.operator_ref_frame = DSP_AZ_FRAME_MAGNETIC;
    cfg.operator_ref_az_deg = 90.0;
    DspAzimuthEvaluator* eval = dsp_azimuth_eval_create_v1(&cfg);
    CHECK(eval != nullptr);

    /* Near vertical: 0.0, 0.5, 1.5, 179.5 deg -> UNAVAILABLE + NEAR_VERTICAL */
    for (double zu : { 0.0, 0.5, 1.5, 179.5 }) {
        DspAzimuthObservation obs = make_obs(10, 90.0, zu, 25.0, cfg);
        DspAzimuthResult res{};
        CHECK(dsp_azimuth_eval_process_v1(eval, &obs, &res) == DSP_OK);
        CHECK(res.status == DSP_AZ_STATUS_UNAVAILABLE);
        CHECK((res.reason_flags & DSP_AZ_REASON_NEAR_VERTICAL) != 0ULL);
        CHECK(std::isnan(res.corr_mag_az_deg));
    }

    /* Substantially negative Q (Hx^2 + Hy^2 > Hop^2): NEVER clamp Q to 0! */
    dsp_azimuth_eval_reset_v1(eval, 1);
    cfg.method_mode = DSP_AZ_MODE_MANUAL_NUBT;
    CHECK(dsp_azimuth_eval_configure_v1(eval, &cfg) == DSP_OK);
    DspAzimuthObservation neg_q = make_obs(20, 90.0, 88.0, 15.0, cfg, 1500.0, 1700000000000000LL, 0.0, 15000.0, 0.0);
    /* Force transverse excess cleanly */
    neg_q.hx_nt = 42000.0;
    neg_q.hy_nt = 35000.0; /* sqrt = 54672 > Hop = 50000 -> Q = -4.89e8 */
    neg_q.hz_nt = 10000.0;
    DspAzimuthResult res{};
    CHECK(dsp_azimuth_eval_process_v1(eval, &neg_q, &res) == DSP_OK);
    CHECK(res.nubt_q_nt2 < -1e6);
    CHECK(res.nubt_available == 0);
    CHECK(res.nubt_suitable == 0);
    CHECK(res.status == DSP_AZ_STATUS_UNAVAILABLE);
    CHECK((res.reason_flags & DSP_AZ_REASON_NUBT_Q_NEGATIVE) != 0ULL);
    CHECK((res.reason_flags & DSP_AZ_REASON_MAG_TRANSVERSE_EXCESS) != 0ULL);

    /* Same transverse excess in MANUAL_STANDARD degrades status to REDUCED (never blind VALID) */
    cfg.method_mode = DSP_AZ_MODE_MANUAL_STANDARD;
    CHECK(dsp_azimuth_eval_configure_v1(eval, &cfg) == DSP_OK);
    neg_q.zu_deg = 45.0;
    CHECK(dsp_azimuth_eval_process_v1(eval, &neg_q, &res) == DSP_OK);
    CHECK(res.status != DSP_AZ_STATUS_VALID);
    CHECK((res.reason_flags & DSP_AZ_REASON_MAG_TRANSVERSE_EXCESS) != 0ULL);

    /* Q ≈ 0 (Hz_true = 0): coincident branches -> single azimuth with nubt_hz_sign_determined == 0 + low-Q sensitivity */
    cfg.method_mode = DSP_AZ_MODE_MANUAL_NUBT;
    CHECK(dsp_azimuth_eval_configure_v1(eval, &cfg) == DSP_OK);
    /* At ZU = 90 deg, A = 90 deg (East), cos(A) = 0 and cos(ZU) = 0 -> Hz_true = 0 identically -> Q = 0! */
    DspAzimuthObservation zero_q = make_obs(30, 90.0, 90.0, 30.0, cfg);
    CHECK(dsp_azimuth_eval_process_v1(eval, &zero_q, &res) == DSP_OK);
    CHECK(res.nubt_available == 1);
    CHECK(std::fabs(res.nubt_q_nt2) < 1e-2);
    CHECK(res.nubt_branch_separation_deg <= cfg.nubt_branch_resolve_deg);
    CHECK(res.nubt_hz_sign_determined == 0);
    CHECK((res.nubt_reason_flags & DSP_AZ_REASON_NUBT_HZ_SIGN_COINCIDENT) != 0ULL);
    CHECK((res.nubt_reason_flags & DSP_AZ_REASON_NUBT_Q_LOW_SENSITIVITY) != 0ULL);

    dsp_azimuth_eval_destroy_v1(eval);
}

/* ============================================================================
 * 4. NUBT Branch Selection: 359<->1 Wrap, Frames, Ambiguity, Stale/Missing/Far Ref, Chaining
 * ============================================================================ */
void test_nubt_branch_selection_and_chaining() {
    DspAzimuthConfig cfg = make_confirmed_config();
    cfg.method_mode = DSP_AZ_MODE_MANUAL_NUBT;
    DspAzimuthEvaluator* eval = dsp_azimuth_eval_create_v1(&cfg);
    CHECK(eval != nullptr);

    /* A) 359 <-> 1 deg circular wraparound with operator ref in TRUE frame (Dec = 12.5 deg) */
    cfg.operator_ref_valid = 1;
    cfg.operator_ref_frame = DSP_AZ_FRAME_TRUE;
    cfg.operator_ref_az_deg = dsp::azimuth_wrap360(359.2 + cfg.ref_dec_deg); /* 11.7 deg True -> 359.2 deg Mag */
    cfg.operator_ref_uncertainty_deg = 3.0;
    CHECK(dsp_azimuth_eval_configure_v1(eval, &cfg) == DSP_OK);

    DspAzimuthObservation obs_wrap = make_obs(1, 0.8, 90.0, 20.0, cfg, 2000.0, 1700000000000000LL);
    DspAzimuthResult res{};
    CHECK(dsp_azimuth_eval_process_v1(eval, &obs_wrap, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_VALID);
    CHECK(res.active_method == DSP_AZ_METHOD_NUBT);
    CHECK(res.ref_origin_used == DSP_AZ_REF_OPERATOR);
    CHECK(res.ref_frame_used == DSP_AZ_FRAME_TRUE);
    CHECK(dsp::azimuth_circ_dist(res.corr_mag_az_deg, 0.8) < 1e-4);
    CHECK(res.nubt_hz_sign_determined == 1);

    /* B) Operator ref in GRID frame (Grid = True - 2.0) */
    dsp_azimuth_eval_reset_v1(eval, 1);
    cfg.operator_ref_frame = DSP_AZ_FRAME_GRID;
    cfg.operator_ref_az_deg = dsp::azimuth_wrap360(359.2 + cfg.ref_dec_deg - cfg.meridian_convergence_deg);
    CHECK(dsp_azimuth_eval_configure_v1(eval, &cfg) == DSP_OK);
    CHECK(dsp_azimuth_eval_process_v1(eval, &obs_wrap, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_VALID);
    CHECK(dsp::azimuth_circ_dist(res.corr_mag_az_deg, 0.8) < 1e-4);

    /* C) Missing reference -> AMBIGUOUS returning BOTH branches, corr_mag/true == NaN */
    dsp_azimuth_eval_reset_v1(eval, 1);
    cfg.operator_ref_valid = 0;
    CHECK(dsp_azimuth_eval_configure_v1(eval, &cfg) == DSP_OK);
    DspAzimuthObservation obs_amb = make_obs(2, 35.0, 90.0, 45.0, cfg, 2000.0, 1700000000000000LL);
    CHECK(dsp_azimuth_eval_process_v1(eval, &obs_amb, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_AMBIGUOUS);
    CHECK((res.reason_flags & DSP_AZ_REASON_NUBT_NO_REF) != 0ULL);
    CHECK((res.reason_flags & DSP_AZ_REASON_NUBT_BRANCH_AMBIGUOUS) != 0ULL);
    CHECK(std::isnan(res.corr_mag_az_deg));
    CHECK(std::isnan(res.true_az_deg));
    CHECK(std::isfinite(res.nubt_branch_pos_true_deg));
    CHECK(std::isfinite(res.nubt_branch_neg_true_deg));
    CHECK(res.nubt_branch_separation_deg > 10.0);

    /* D) Equidistant reference within allowed distance between the two branches -> AMBIGUOUS, does NOT pick by order */
    DspAzimuthObservation obs_mid = make_obs(22, 75.0, 90.0, 45.0, cfg, 2000.0, 1700000000000000LL);
    cfg.operator_ref_valid = 0;
    CHECK(dsp_azimuth_eval_configure_v1(eval, &cfg) == DSP_OK);
    CHECK(dsp_azimuth_eval_process_v1(eval, &obs_mid, &res) == DSP_OK);
    cfg.operator_ref_valid = 1;
    cfg.operator_ref_frame = DSP_AZ_FRAME_MAGNETIC;
    const double mid = dsp::azimuth_wrap360(
        res.nubt_branch_pos_mag_deg + 0.5 * dsp::azimuth_wrap180(res.nubt_branch_neg_mag_deg - res.nubt_branch_pos_mag_deg));
    cfg.operator_ref_az_deg = mid;
    cfg.operator_ref_uncertainty_deg = 5.0;
    CHECK(dsp_azimuth_eval_configure_v1(eval, &cfg) == DSP_OK);
    CHECK(dsp_azimuth_eval_process_v1(eval, &obs_mid, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_AMBIGUOUS);
    CHECK((res.reason_flags & DSP_AZ_REASON_NUBT_BRANCH_AMBIGUOUS) != 0ULL);
    CHECK(std::isnan(res.corr_mag_az_deg));

    /* E) Wrong initial branch / ref too far (180 deg away from true branch, also > 35 deg from other) */
    dsp_azimuth_eval_reset_v1(eval, 1);
    cfg.operator_ref_az_deg = 220.0; /* far from both ~35 deg and ~145 deg */
    CHECK(dsp_azimuth_eval_configure_v1(eval, &cfg) == DSP_OK);
    DspAzimuthObservation obs_far = make_obs(3, 35.0, 90.0, 45.0, cfg, 2000.0, 1700000000000000LL);
    CHECK(dsp_azimuth_eval_process_v1(eval, &obs_far, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_UNAVAILABLE);
    CHECK((res.reason_flags & DSP_AZ_REASON_NUBT_REF_TOO_FAR) != 0ULL);

    /* F) Stale operator ref by MD (> ref_max_delta_md_m) and by age (> ref_max_age_sec) */
    dsp_azimuth_eval_reset_v1(eval, 1);
    cfg.operator_ref_az_deg = 35.0;
    cfg.operator_ref_md_m = 1700.0; /* delta = 300 m > 150 m */
    cfg.operator_ref_time_us = 1700000000000000LL;
    CHECK(dsp_azimuth_eval_configure_v1(eval, &cfg) == DSP_OK);
    CHECK(dsp_azimuth_eval_process_v1(eval, &obs_far, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_AMBIGUOUS);
    CHECK((res.reason_flags & DSP_AZ_REASON_NUBT_REF_STALE) != 0ULL);

    /* G) Chained consecutive NUBT steps: ref effective uncertainty MUST grow monotonically (§3) */
    dsp_azimuth_eval_reset_v1(eval, 1);
    cfg.operator_ref_md_m = 2000.0;
    cfg.operator_ref_time_us = 1700000000000000LL;
    cfg.operator_ref_uncertainty_deg = 2.0;
    CHECK(dsp_azimuth_eval_configure_v1(eval, &cfg) == DSP_OK);
    double prev_ref_u = 0.0;
    for (int step = 0; step < 5; ++step) {
        DspAzimuthObservation o = make_obs(
            100 + step, 35.0, 90.0, 45.0, cfg,
            2000.0 + step * 15.0,
            1700000000000000LL + step * 60000000LL);
        CHECK(dsp_azimuth_eval_process_v1(eval, &o, &res) == DSP_OK);
        CHECK(res.status == DSP_AZ_STATUS_VALID);
        if (step > 0) {
            CHECK(res.ref_origin_used == DSP_AZ_REF_PREV_CONFIRMED);
            CHECK(res.ref_effective_uncertainty_deg > prev_ref_u);
        }
        prev_ref_u = res.ref_effective_uncertainty_deg;
    }

    dsp_azimuth_eval_destroy_v1(eval);
}

/* ============================================================================
 * 5. Validity Checks, Manual Mode Guards & Sequence Jump Warning (No Auto-Smoothing)
 * ============================================================================ */
void test_validity_checks_and_manual_guards() {
    DspAzimuthConfig cfg = make_confirmed_config();
    DspAzimuthEvaluator* eval = dsp_azimuth_eval_create_v1(&cfg);
    CHECK(eval != nullptr);
    DspAzimuthResult res{};

    /* Bad QUAL_STAT == 1 (ZBT-AMK error bit) -> UNAVAILABLE even in MANUAL_STANDARD */
    cfg.method_mode = DSP_AZ_MODE_MANUAL_STANDARD;
    CHECK(dsp_azimuth_eval_configure_v1(eval, &cfg) == DSP_OK);
    DspAzimuthObservation bad_q = make_obs(1, 120.0, 45.0, 30.0, cfg);
    bad_q.qual_stat = 1;
    CHECK(dsp_azimuth_eval_process_v1(eval, &bad_q, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_UNAVAILABLE);
    CHECK((res.reason_flags & DSP_AZ_REASON_BAD_QUAL_STAT) != 0ULL);

    /* Incomplete frame -> UNAVAILABLE */
    DspAzimuthObservation inc = make_obs(2, 120.0, 45.0, 30.0, cfg);
    inc.fields_complete = 0;
    CHECK(dsp_azimuth_eval_process_v1(eval, &inc, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_UNAVAILABLE);
    CHECK((res.reason_flags & DSP_AZ_REASON_INCOMPLETE_FRAME) != 0ULL);

    /* Low reception reliability & CRC error -> UNAVAILABLE */
    DspAzimuthObservation low_rel = make_obs(3, 120.0, 45.0, 30.0, cfg);
    low_rel.min_incl_rel_pct = 30;
    CHECK(dsp_azimuth_eval_process_v1(eval, &low_rel, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_UNAVAILABLE);
    CHECK((res.reason_flags & DSP_AZ_REASON_LOW_RECEPTION_REL) != 0ULL);

    /* H saturation -> UNAVAILABLE */
    DspAzimuthObservation sat = make_obs(4, 120.0, 45.0, 30.0, cfg);
    sat.h_saturated = 1;
    CHECK(dsp_azimuth_eval_process_v1(eval, &sat, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_UNAVAILABLE);
    CHECK((res.reason_flags & DSP_AZ_REASON_SENSOR_RANGE_SAT) != 0ULL);

    /* G warn -> REDUCED; G hard -> UNAVAILABLE */
    DspAzimuthObservation gw = make_obs(5, 120.0, 45.0, 30.0, cfg);
    gw.g_total = 1.025;
    CHECK(dsp_azimuth_eval_process_v1(eval, &gw, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_REDUCED);
    CHECK((res.reason_flags & DSP_AZ_REASON_G_MODULUS_WARN) != 0ULL);

    DspAzimuthObservation gh = make_obs(6, 120.0, 45.0, 30.0, cfg);
    gh.g_total = 1.080;
    CHECK(dsp_azimuth_eval_process_v1(eval, &gh, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_UNAVAILABLE);
    CHECK((res.reason_flags & DSP_AZ_REASON_SENSOR_RANGE_SAT) != 0ULL);

    /* Unconfirmed default well params -> REDUCED (NEVER VALID, §1) */
    cfg.well_params_confirmed = 0;
    cfg.method_mode = DSP_AZ_MODE_AUTO;
    CHECK(dsp_azimuth_eval_configure_v1(eval, &cfg) == DSP_OK);
    DspAzimuthObservation unconf = make_obs(7, 120.0, 45.0, 30.0, cfg);
    CHECK(dsp_azimuth_eval_process_v1(eval, &unconf, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_REDUCED);
    CHECK((res.reason_flags & DSP_AZ_REASON_REF_PARAMS_UNCONFIRMED) != 0ULL);

    /* Geomash unsupported format -> UNAVAILABLE */
    cfg.well_params_confirmed = 1;
    CHECK(dsp_azimuth_eval_configure_v1(eval, &cfg) == DSP_OK);
    DspAzimuthObservation geo = make_obs(8, 120.0, 45.0, 30.0, cfg);
    geo.format_id = DSP_FMT_GEOMASH;
    CHECK(dsp_azimuth_eval_process_v1(eval, &geo, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_UNAVAILABLE);
    CHECK((res.reason_flags & DSP_AZ_REASON_UNSUPPORTED_FORMAT) != 0ULL);

    /* Sequence jump warning without auto-smoothing (§4.7) */
    dsp_azimuth_eval_reset_v1(eval, 1);
    DspAzimuthObservation j1 = make_obs(9, 100.0, 45.0, 30.0, cfg, 1500.0, 1700000000000000LL);
    CHECK(dsp_azimuth_eval_process_v1(eval, &j1, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_VALID);
    DspAzimuthObservation j2 = make_obs(10, 155.0, 45.0, 30.0, cfg, 1505.0, 1700000010000000LL);
    CHECK(dsp_azimuth_eval_process_v1(eval, &j2, &res) == DSP_OK);
    CHECK(res.status == DSP_AZ_STATUS_REDUCED);
    CHECK((res.reason_flags & DSP_AZ_REASON_SEQUENCE_JUMP_WARN) != 0ULL);
    /* Exact measured azimuth preserved — NOT smoothed toward 100 deg! */
    CHECK(dsp::azimuth_circ_dist(res.corr_mag_az_deg, 155.0) < 1e-4);

    dsp_azimuth_eval_destroy_v1(eval);
}

/* ============================================================================
 * 6. All 5 ZTS Formats Wire Decode -> AzimuthCorrector (including Format #2 Hx/Hy/Hz!)
 * ============================================================================ */
void test_all_zts_formats_wire_decode() {
    const int32_t formats[] = {
        DSP_FMT_STD_GK, DSP_FMT_GK_RETR, DSP_FMT_STD, DSP_FMT_STD_RETR, DSP_FMT_NDM_GK_RETR
    };
    const double target_az = 214.0;
    const double zu_deg    = 42.0;
    const double otk_deg   = 112.0;
    DspAzimuthConfig az_cfg = make_confirmed_config();
    const MagVec h = forward_mag_tool(target_az, zu_deg, otk_deg, az_cfg.ref_hop_nt, az_cfg.ref_dip_deg, 6000.0);

    for (int32_t fmt : formats) {
        DspConfig dcfg{};
        dsp_config_default(&dcfg);
        dcfg.format_id   = fmt;
        dcfg.ref_hop_nt  = az_cfg.ref_hop_nt;
        dcfg.ref_dip_deg = az_cfg.ref_dip_deg;
        dcfg.ref_dec_deg = az_cfg.ref_dec_deg;

        dsp::FrameDecoder dec;
        dec.configure(dcfg);
        dec.begin_frame(1, 1, 95, 2.0, 0);

        const auto codes = encode_zts_format_vectors(
            fmt, zu_deg, otk_deg, 1.0,
            static_cast<int32_t>(std::lround(h.hx)),
            static_cast<int32_t>(std::lround(h.hy)),
            static_cast<int32_t>(std::lround(h.hz)),
            0, 1);
        for (size_t kod = 0; kod < codes.size(); ++kod) {
            dec.process_logical_vector(static_cast<int32_t>(kod), codes[kod], 94, 0.1, nullptr);
        }
        dec.finish_frame();

        DspAzimuthObservation obs{};
        dec.build_azimuth_observation(obs, false, 1800.0, 1700000000000000LL);
        CHECK(obs.fields_complete == 1);
        CHECK(obs.qual_stat == 0);
        CHECK(obs.min_incl_rel_pct == 94);
        CHECK(std::fabs(obs.hx_nt - h.hx) <= 85.0);
        CHECK(std::fabs(obs.hy_nt - h.hy) <= 85.0);
        CHECK(std::fabs(obs.hz_nt - h.hz) <= 85.0);

        DspAzimuthEvaluator* eval = dsp_azimuth_eval_create_v1(&az_cfg);
        DspAzimuthResult res{};
        CHECK(dsp_azimuth_eval_process_v1(eval, &obs, &res) == DSP_OK);
        CHECK(res.status == DSP_AZ_STATUS_VALID);
        CHECK(res.active_method == DSP_AZ_METHOD_STANDARD);
        /* 40 nT/LSB wire quantization + 0.4 deg OTKu quantization -> < 0.8 deg error against exact ground truth */
        CHECK(dsp::azimuth_circ_dist(res.corr_mag_az_deg, target_az) < 0.8);
        CHECK(dsp::azimuth_circ_dist(res.true_az_deg, dsp::azimuth_wrap360(target_az + az_cfg.ref_dec_deg)) < 0.8);
        dsp_azimuth_eval_destroy_v1(eval);
    }
}

/* ============================================================================
 * 7. Live DspEngine Integration: PGA Change Inside Frame, Gap/Overflow & Recovery (§6, §8)
 * ============================================================================ */
void test_live_engine_pga_change_overflow_and_recovery() {
    DspConfig dcfg{};
    dsp_config_default(&dcfg);
    dcfg.format_id         = DSP_FMT_STD_GK;
    dcfg.carrier_freq_hz   = 5.0;
    dcfg.sample_rate_hz    = 250.0;
    dcfg.corrector_enabled = 0;
    dcfg.enable_step_track = 0;
    dcfg.gain_index        = 0;

    int frames_received = 0;
    DspFrameData last_frame{};
    DspCallbacks cbs{};
    cbs.user_data = &frames_received;
    cbs.on_frame = [](const DspFrameData* fr, void* ud) {
        if (!fr || !ud) return;
        ++(*static_cast<int*>(ud));
    };

    DspEngine* eng = dsp_create(&dcfg, &cbs);
    CHECK(eng != nullptr);
    CHECK(dsp_set_pc_filter_mode(eng, -1) == DSP_OK);

    DspAzimuthConfig az_cfg = make_confirmed_config();
    CHECK(dsp_set_azimuth_config_v1(eng, &az_cfg) == DSP_OK);
    CHECK(dsp_set_azimuth_context_v1(eng, 2100.0, 1700000100000000LL) == DSP_OK);

    const double az1 = 148.0;
    const MagVec h1 = forward_mag_tool(az1, 40.0, 60.0, az_cfg.ref_hop_nt, az_cfg.ref_dip_deg);
    const auto codes1 = encode_zts_format_vectors(
        DSP_FMT_STD_GK, 40.0, 60.0, 1.0,
        static_cast<int32_t>(std::lround(h1.hx)),
        static_cast<int32_t>(std::lround(h1.hy)),
        static_cast<int32_t>(std::lround(h1.hz)),
        0, 1);
    const auto sig1 = synthesize_frame_signal(dcfg, codes1, 10000.0);

    std::vector<double> pad(500, 0.0);
    CHECK(dsp_push_samples(eng, pad.data(), static_cast<int32_t>(pad.size()), 0) == DSP_OK);
    CHECK(dsp_push_samples(eng, sig1.data(), static_cast<int32_t>(sig1.size()), 0) == DSP_OK);
    CHECK(dsp_push_samples(eng, pad.data(), static_cast<int32_t>(pad.size()), 0) == DSP_OK);
    CHECK(frames_received == 1);

    DspAzimuthResult res1{};
    CHECK(dsp_get_azimuth_result_v1(eng, &res1) == DSP_OK);
    CHECK(res1.status == DSP_AZ_STATUS_VALID);
    CHECK(dsp::azimuth_circ_dist(res1.corr_mag_az_deg, az1) < 0.8);
    CHECK(res1.has_last_good == 1);
    CHECK(res1.last_good_frame_number == 1);
    CHECK(std::fabs(res1.last_good_md_m - 2100.0) < 1e-6);
    CHECK(res1.last_good_timestamp_us == 1700000100000000LL);

    CHECK(dsp_get_last_frame(eng, &last_frame) == DSP_OK);
    const int32_t hx_gain0 = last_frame.hx;
    const int32_t hy_gain0 = last_frame.hy;
    const int32_t hz_gain0 = last_frame.hz;

    /* Feed FIRST HALF of a frame, then manually switch PGA gain x1 -> x8 (gain_index = 3) mid-frame (§6) */
    const size_t half = sig1.size() / 2;
    CHECK(dsp_push_samples(eng, sig1.data(), static_cast<int32_t>(half), 0) == DSP_OK);
    dcfg.gain_index = 3; /* Manual PGA x8 */
    CHECK(dsp_configure(eng, &dcfg) == DSP_OK);
    /* Feed second half of aborted frame -> MUST NOT emit a partial/transient frame! */
    CHECK(dsp_push_samples(eng, sig1.data() + half, static_cast<int32_t>(sig1.size() - half), 0) == DSP_OK);
    CHECK(frames_received == 1);

    /* last_good is still preserved with its ORIGINAL timestamp/MD */
    DspAzimuthResult res_mid{};
    CHECK(dsp_get_azimuth_result_v1(eng, &res_mid) == DSP_OK);
    CHECK(res_mid.has_last_good == 1);
    CHECK(res_mid.last_good_frame_number == 1);
    CHECK(res_mid.last_good_timestamp_us == 1700000100000000LL);

    /* Inject overflow gap mid-frame -> aborted, no false frame emitted */
    CHECK(dsp_push_samples(eng, sig1.data(), static_cast<int32_t>(half), 0) == DSP_OK);
    CHECK(dsp_push_samples(eng, pad.data(), 64, 1) == DSP_OK);
    CHECK(dsp_push_samples(eng, sig1.data() + half, static_cast<int32_t>(sig1.size() - half), 0) == DSP_OK);
    CHECK(frames_received == 1);

    /* Return of clean signal at PGA x8 (8x larger analog amplitude, same encoded Hx/Hy/Hz):
     * Decoded Hx/Hy/Hz MUST be identical (NOT scaled by PGA gain x8!) and azimuth MUST recover! (§6) */
    CHECK(dsp_set_azimuth_context_v1(eng, 2110.0, 1700000200000000LL) == DSP_OK);
    const auto sig_gain8 = synthesize_frame_signal(dcfg, codes1, 80000.0);
    CHECK(dsp_push_samples(eng, pad.data(), static_cast<int32_t>(pad.size()), 0) == DSP_OK);
    CHECK(dsp_push_samples(eng, sig_gain8.data(), static_cast<int32_t>(sig_gain8.size()), 0) == DSP_OK);
    CHECK(dsp_push_samples(eng, pad.data(), static_cast<int32_t>(pad.size()), 0) == DSP_OK);
    CHECK(frames_received == 2);

    DspFrameData f_gain8{};
    CHECK(dsp_get_last_frame(eng, &f_gain8) == DSP_OK);
    CHECK(f_gain8.hx == hx_gain0);
    CHECK(f_gain8.hy == hy_gain0);
    CHECK(f_gain8.hz == hz_gain0);

    DspAzimuthResult res2{};
    CHECK(dsp_get_azimuth_result_v1(eng, &res2) == DSP_OK);
    CHECK(res2.status == DSP_AZ_STATUS_VALID);
    CHECK(res2.frame_number > res1.frame_number);
    CHECK(std::fabs(res2.measured_depth_m - 2110.0) < 1e-6);
    CHECK(dsp::azimuth_circ_dist(res2.corr_mag_az_deg, az1) < 0.8);

    dsp_destroy(eng);
}

} // namespace

int main() {
    test_forward_model_and_geodetic_frames();
    test_near_90_transitions_hysteresis_and_hard_drop();
    test_vertical_and_q_regimes();
    test_nubt_branch_selection_and_chaining();
    test_validity_checks_and_manual_guards();
    test_all_zts_formats_wire_decode();
    test_live_engine_pga_change_overflow_and_recovery();

    if (g_failures == 0) {
        std::printf("[PASS] All AzimuthCorrectionTests passed!\n");
        return 0;
    }
    std::fprintf(stderr, "[FAIL] AzimuthCorrectionTests had %d failures.\n", g_failures);
    return 1;
}
