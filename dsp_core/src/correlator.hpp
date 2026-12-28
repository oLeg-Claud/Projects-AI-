#ifndef DSP_CORRELATOR_HPP
#define DSP_CORRELATOR_HPP

#include <array>
#include <cstdint>
#include <vector>
#include "../include/dsp_core_api.h"

namespace dsp {

struct SyncIqResult {
    double i; /* In-phase normalized correlation (-1.0 .. +1.0) */
    double q; /* Quadrature (+90 deg Hilbert) normalized correlation (-1.0 .. +1.0) */
};

struct SyncSearchResult {
    bool    found;
    int32_t peak_index;      /* Offset into search window where Sync Preamble starts */
    int32_t phase_polarity;  /* +1 or -1 (sign of real projection cos(phase_rad)) */
    int32_t reliability_pct; /* 0..100 (I/Q envelope magnitude %) */
    double  peak_corr;       /* Signed I/Q correlation magnitude (-1.0 .. +1.0) */
    double  phase_rad;       /* Estimated channel phase atan2(Q, I) in (-pi, +pi] */
};

struct VectorDecodeResult {
    uint8_t code_5bit;       /* 0..31 (bits 0..3 = RM(1,4) index, bit 4 = phase inversion) */
    int32_t reliability_pct; /* 0..100 */
    int32_t peak_offset_ig;  /* Fine timing adjustment in [-iG, +iG] */
    double  peak_corr;       /* Signed normalized correlation */
    int32_t code_scores_pct[DSP_RM14_CODES]; /* Signed normalized correlation % (-100..+100) for all 16 codes */
};

/**
 * Soft-Decision Double-Precision I/Q Correlator (TZ §3.2):
 * - Never collapses ADC samples to hard bits before correlation.
 * - Uses full 1664-sample Sync Preamble I/Q templates & 16 orthogonal 416-sample RM(1,4) I/Q templates.
 * - All inner products use SIMD AVX2/SSE2 with double accumulators (no 32-bit ADC precision loss).
 * - Quadrature (Q) templates are precomputed offline once per codebook via exact Hilbert transform,
 *   orthogonalized against I and energy-matched, enabling phase-invariant SP search and coherent
 *   phase-rotated RM(1,4) decoding with zero added real-time latency.
 */
class SoftCorrelator {
public:
    SoftCorrelator();

    /** Switch codebook Ncod (0 or 1) and rebuild expanded double I/Q templates. */
    void set_codebook(int32_t ncod);
    int32_t codebook() const { return ncod_; }

    /**
     * Search for the 128-chip (1664-sample) Sync Preamble across `buffer[0 .. len-1]`.
     * Evaluates lags from 0 up to `len - DSP_SYNC_SAMPLES` using I/Q envelope magnitude
     * and estimates exact channel phase atan2(Q, I).
     */
    SyncSearchResult search_sync_preamble(
        const double* buffer,
        size_t len,
        int32_t dcp_threshold
    ) const;

    /**
     * Decode one 5-bit RM(1,4) vector using discrete polarity (+1 / -1) for backward compatibility.
     */
    VectorDecodeResult decode_vector(
        const double* window_ptr,
        int32_t search_ig,
        int32_t frame_phase
    ) const;

    /**
     * Decode one 5-bit RM(1,4) vector coherently rotated by channel phase unit vector (phase_cos, phase_sin).
     * `window_ptr` must point to at least `DSP_VEC_SAMPLES + 2 * search_ig` valid double samples,
     * where the nominal vector start is at `window_ptr + search_ig`.
     */
    VectorDecodeResult decode_vector_iq(
        const double* window_ptr,
        int32_t search_ig,
        double phase_cos,
        double phase_sin
    ) const;

    /**
     * Collect exact unrounded RM(1,4) top-K candidates uniformly refined across [0 .. 2*search_ig]
     * without altering any standard decoding state (RM_CONTEXT_DECODING_SPEC §3.2).
     */
    void collect_vector_candidates_iq(
        const double* window_ptr,
        int32_t search_ig,
        double phase_cos,
        double phase_sin,
        int32_t logical_kod,
        int32_t top_k,
        uint8_t std_code_5bit,
        double std_peak_corr,
        DspRmWordCandidates& out
    ) const;

    /**
     * Evaluate unrounded I & Q normalized Sync Preamble correlations at a single lag.
     * `seg` must point to at least `DSP_SYNC_SAMPLES` valid double samples.
     */
    SyncIqResult correlate_sync_iq_at(const double* seg) const;

    /**
     * Evaluate unrounded Sync Preamble correlation projected onto phase unit vector (phase_cos, phase_sin).
     */
    double correlate_sync_phase_at(const double* seg, double phase_cos, double phase_sin) const;

    /**
     * Evaluate unrounded signed normalized in-phase (I) Sync Preamble correlation (-1.0..+1.0) at a single lag.
     * `seg` must point to at least `DSP_SYNC_SAMPLES` valid double samples (SP_SEARCH_SPEC.md §4).
     */
    double correlate_sync_raw_at(const double* seg) const;

    /**
     * Evaluate signed normalized in-phase (I) Sync Preamble correlation (-100..+100%) at a single lag.
     */
    int32_t correlate_sync_at(const double* seg) const;

    /**
     * Evaluate signed I/Q envelope Sync Preamble correlation (-100..+100%) at a single lag
     * for live phase-invariant correlation trace visualization.
     */
    int32_t correlate_sync_iq_signed_pct_at(const double* seg) const;

    /** Helpers for unit tests: access expanded I & Q sync & RM(1,4) templates. */
    const std::array<double, DSP_SYNC_SAMPLES>& sync_template() const { return sync_tpl_; }
    const std::array<double, DSP_SYNC_SAMPLES>& sync_template_q() const { return sync_tpl_q_; }
    const std::array<double, DSP_VEC_SAMPLES>& vec_template(int32_t idx) const { return vec_tpls_[idx & 0x0F]; }
    const std::array<double, DSP_VEC_SAMPLES>& vec_template_q(int32_t idx) const { return vec_tpls_q_[idx & 0x0F]; }

private:
    void rebuild_templates();

    int32_t ncod_;
    std::array<double, DSP_SYNC_SAMPLES> sync_tpl_;
    std::array<double, DSP_SYNC_SAMPLES> sync_tpl_q_;
    double sync_energy_;
    double sync_q_energy_;
    double sync_tpl_sum_;
    std::array<std::array<double, DSP_VEC_SAMPLES>, DSP_RM14_CODES> vec_tpls_;
    std::array<std::array<double, DSP_VEC_SAMPLES>, DSP_RM14_CODES> vec_tpls_q_;
    std::array<double, DSP_RM14_CODES> vec_energies_;
};

} // namespace dsp

#endif /* DSP_CORRELATOR_HPP */
