#include "correlator.hpp"
#include "dsp_internal.hpp"

#include <cmath>
#include <cstring>
#include <algorithm>

#if defined(__AVX2__)
  #include <immintrin.h>
#elif defined(__SSE2__)
  #include <emmintrin.h>
#endif

namespace dsp {

/* ============================================================================
 * SIMD Double-Precision Inner Product & Energy (AVX2 -> SSE2 -> Scalar)
 * Ensures zero precision loss even on full-scale 32-bit ADC samples (~2.1e9).
 * ============================================================================ */
const char* active_simd_isa_name() {
#if defined(__AVX2__)
    return "AVX2";
#elif defined(__SSE2__)
    return "SSE2";
#else
    return "SCALAR";
#endif
}

double simd_dot_double(const double* a, const double* b, size_t len) {
    size_t i = 0;
    double sum = 0.0;

#if defined(__AVX2__)
    const size_t vec_end = len & ~static_cast<size_t>(7);
    __m256d acc0 = _mm256_setzero_pd();
    __m256d acc1 = _mm256_setzero_pd();
    for (; i < vec_end; i += 8) {
        __m256d va0 = _mm256_loadu_pd(a + i);
        __m256d vb0 = _mm256_loadu_pd(b + i);
        __m256d va1 = _mm256_loadu_pd(a + i + 4);
        __m256d vb1 = _mm256_loadu_pd(b + i + 4);
  #if defined(__FMA__)
        acc0 = _mm256_fmadd_pd(va0, vb0, acc0);
        acc1 = _mm256_fmadd_pd(va1, vb1, acc1);
  #else
        acc0 = _mm256_add_pd(acc0, _mm256_mul_pd(va0, vb0));
        acc1 = _mm256_add_pd(acc1, _mm256_mul_pd(va1, vb1));
  #endif
    }
    acc0 = _mm256_add_pd(acc0, acc1);
    alignas(32) double tmp[4];
    _mm256_store_pd(tmp, acc0);
    sum = (tmp[0] + tmp[1]) + (tmp[2] + tmp[3]);
#elif defined(__SSE2__)
    const size_t vec_end = len & ~static_cast<size_t>(3);
    __m128d acc0 = _mm_setzero_pd();
    __m128d acc1 = _mm_setzero_pd();
    for (; i < vec_end; i += 4) {
        __m128d va0 = _mm_loadu_pd(a + i);
        __m128d vb0 = _mm_loadu_pd(b + i);
        __m128d va1 = _mm_loadu_pd(a + i + 2);
        __m128d vb1 = _mm_loadu_pd(b + i + 2);
        acc0 = _mm_add_pd(acc0, _mm_mul_pd(va0, vb0));
        acc1 = _mm_add_pd(acc1, _mm_mul_pd(va1, vb1));
    }
    acc0 = _mm_add_pd(acc0, acc1);
    alignas(16) double tmp[2];
    _mm_store_pd(tmp, acc0);
    sum = tmp[0] + tmp[1];
#endif

    for (; i < len; ++i) {
        sum += a[i] * b[i];
    }
    return sum;
}

double simd_energy_double(const double* a, size_t len) {
    size_t i = 0;
    double sum = 0.0;

#if defined(__AVX2__)
    const size_t vec_end = len & ~static_cast<size_t>(7);
    __m256d acc0 = _mm256_setzero_pd();
    __m256d acc1 = _mm256_setzero_pd();
    for (; i < vec_end; i += 8) {
        __m256d v0 = _mm256_loadu_pd(a + i);
        __m256d v1 = _mm256_loadu_pd(a + i + 4);
  #if defined(__FMA__)
        acc0 = _mm256_fmadd_pd(v0, v0, acc0);
        acc1 = _mm256_fmadd_pd(v1, v1, acc1);
  #else
        acc0 = _mm256_add_pd(acc0, _mm256_mul_pd(v0, v0));
        acc1 = _mm256_add_pd(acc1, _mm256_mul_pd(v1, v1));
  #endif
    }
    acc0 = _mm256_add_pd(acc0, acc1);
    alignas(32) double tmp[4];
    _mm256_store_pd(tmp, acc0);
    sum = (tmp[0] + tmp[1]) + (tmp[2] + tmp[3]);
#elif defined(__SSE2__)
    const size_t vec_end = len & ~static_cast<size_t>(3);
    __m128d acc0 = _mm_setzero_pd();
    __m128d acc1 = _mm_setzero_pd();
    for (; i < vec_end; i += 4) {
        __m128d v0 = _mm_loadu_pd(a + i);
        __m128d v1 = _mm_loadu_pd(a + i + 2);
        acc0 = _mm_add_pd(acc0, _mm_mul_pd(v0, v0));
        acc1 = _mm_add_pd(acc1, _mm_mul_pd(v1, v1));
    }
    acc0 = _mm_add_pd(acc0, acc1);
    alignas(16) double tmp[2];
    _mm_store_pd(tmp, acc0);
    sum = tmp[0] + tmp[1];
#endif

    for (; i < len; ++i) {
        sum += a[i] * a[i];
    }
    return sum;
}

double simd_sum_double(const double* a, size_t len) {
    size_t i = 0;
    double sum = 0.0;

#if defined(__AVX2__)
    const size_t vec_end = len & ~static_cast<size_t>(7);
    __m256d acc0 = _mm256_setzero_pd();
    __m256d acc1 = _mm256_setzero_pd();
    for (; i < vec_end; i += 8) {
        acc0 = _mm256_add_pd(acc0, _mm256_loadu_pd(a + i));
        acc1 = _mm256_add_pd(acc1, _mm256_loadu_pd(a + i + 4));
    }
    acc0 = _mm256_add_pd(acc0, acc1);
    alignas(32) double tmp[4];
    _mm256_store_pd(tmp, acc0);
    sum = (tmp[0] + tmp[1]) + (tmp[2] + tmp[3]);
#elif defined(__SSE2__)
    const size_t vec_end = len & ~static_cast<size_t>(3);
    __m128d acc0 = _mm_setzero_pd();
    __m128d acc1 = _mm_setzero_pd();
    for (; i < vec_end; i += 4) {
        acc0 = _mm_add_pd(acc0, _mm_loadu_pd(a + i));
        acc1 = _mm_add_pd(acc1, _mm_loadu_pd(a + i + 2));
    }
    acc0 = _mm_add_pd(acc0, acc1);
    alignas(16) double tmp[2];
    _mm_store_pd(tmp, acc0);
    sum = tmp[0] + tmp[1];
#endif

    for (; i < len; ++i) {
        sum += a[i];
    }
    return sum;
}

double simd_centered_energy_double(const double* a, size_t len, double mean) {
    size_t i = 0;
    double sum = 0.0;

#if defined(__AVX2__)
    const size_t vec_end = len & ~static_cast<size_t>(7);
    const __m256d vmean = _mm256_set1_pd(mean);
    __m256d acc0 = _mm256_setzero_pd();
    __m256d acc1 = _mm256_setzero_pd();
    for (; i < vec_end; i += 8) {
        __m256d d0 = _mm256_sub_pd(_mm256_loadu_pd(a + i), vmean);
        __m256d d1 = _mm256_sub_pd(_mm256_loadu_pd(a + i + 4), vmean);
  #if defined(__FMA__)
        acc0 = _mm256_fmadd_pd(d0, d0, acc0);
        acc1 = _mm256_fmadd_pd(d1, d1, acc1);
  #else
        acc0 = _mm256_add_pd(acc0, _mm256_mul_pd(d0, d0));
        acc1 = _mm256_add_pd(acc1, _mm256_mul_pd(d1, d1));
  #endif
    }
    acc0 = _mm256_add_pd(acc0, acc1);
    alignas(32) double tmp[4];
    _mm256_store_pd(tmp, acc0);
    sum = (tmp[0] + tmp[1]) + (tmp[2] + tmp[3]);
#elif defined(__SSE2__)
    const size_t vec_end = len & ~static_cast<size_t>(3);
    const __m128d vmean = _mm_set1_pd(mean);
    __m128d acc0 = _mm_setzero_pd();
    __m128d acc1 = _mm_setzero_pd();
    for (; i < vec_end; i += 4) {
        __m128d d0 = _mm_sub_pd(_mm_loadu_pd(a + i), vmean);
        __m128d d1 = _mm_sub_pd(_mm_loadu_pd(a + i + 2), vmean);
        acc0 = _mm_add_pd(acc0, _mm_mul_pd(d0, d0));
        acc1 = _mm_add_pd(acc1, _mm_mul_pd(d1, d1));
    }
    acc0 = _mm_add_pd(acc0, acc1);
    alignas(16) double tmp[2];
    _mm_store_pd(tmp, acc0);
    sum = tmp[0] + tmp[1];
#endif

    for (; i < len; ++i) {
        const double d = a[i] - mean;
        sum += d * d;
    }
    return sum;
}

/* ============================================================================
 * Offline Hilbert Quadrature (+90 deg) Template Builder (Radix-2 FFT)
 * Precomputed once per codebook in rebuild_templates(); zero runtime latency.
 * ============================================================================ */
namespace {

constexpr double kPiCorr = 3.14159265358979323846;

void fft_radix2_inplace(std::vector<double>& re, std::vector<double>& im, bool inverse) {
    const size_t n = re.size();
    for (size_t i = 1, j = 0; i < n; ++i) {
        size_t bit = n >> 1;
        for (; j & bit; bit >>= 1) {
            j ^= bit;
        }
        j ^= bit;
        if (i < j) {
            std::swap(re[i], re[j]);
            std::swap(im[i], im[j]);
        }
    }

    for (size_t len = 2; len <= n; len <<= 1) {
        const double ang = (inverse ? 2.0 : -2.0) * kPiCorr / static_cast<double>(len);
        const double wlen_re = std::cos(ang);
        const double wlen_im = std::sin(ang);
        const size_t half = len >> 1;
        for (size_t i = 0; i < n; i += len) {
            double w_re = 1.0;
            double w_im = 0.0;
            for (size_t j = 0; j < half; ++j) {
                const size_t u = i + j;
                const size_t v = u + half;
                const double vr = re[v] * w_re - im[v] * w_im;
                const double vi = re[v] * w_im + im[v] * w_re;
                re[v] = re[u] - vr;
                im[v] = im[u] - vi;
                re[u] += vr;
                im[u] += vi;
                const double next_w_re = w_re * wlen_re - w_im * wlen_im;
                const double next_w_im = w_re * wlen_im + w_im * wlen_re;
                w_re = next_w_re;
                w_im = next_w_im;
            }
        }
    }

    if (inverse) {
        const double inv_n = 1.0 / static_cast<double>(n);
        for (size_t i = 0; i < n; ++i) {
            re[i] *= inv_n;
            im[i] *= inv_n;
        }
    }
}

void build_quadrature_template(
    const double* in_tpl,
    size_t len,
    double target_energy,
    double* out_q
) {
    /* Zero-mean copy of I template */
    double mean_i = 0.0;
    for (size_t i = 0; i < len; ++i) mean_i += in_tpl[i];
    mean_i /= static_cast<double>(len);

    std::vector<double> i0(len, 0.0);
    double en_i0 = 0.0;
    for (size_t i = 0; i < len; ++i) {
        i0[i] = in_tpl[i] - mean_i;
        en_i0 += i0[i] * i0[i];
    }

    /* Zero-padded FFT (>= 2x length) to suppress circular edge wraparound */
    size_t nfft = 1;
    while (nfft < len * 2) nfft <<= 1;

    std::vector<double> re(nfft, 0.0);
    std::vector<double> im(nfft, 0.0);
    for (size_t i = 0; i < len; ++i) re[i] = i0[i];

    fft_radix2_inplace(re, im, false);

    /* Apply +90 deg channel phase-lead operator H(+f) = +j, H(-f) = -j */
    re[0] = 0.0;
    im[0] = 0.0;
    const size_t half = nfft >> 1;
    re[half] = 0.0;
    im[half] = 0.0;
    for (size_t k = 1; k < half; ++k) {
        const double r = re[k];
        const double m = im[k];
        re[k] = -m;
        im[k] =  r;
    }
    for (size_t k = half + 1; k < nfft; ++k) {
        const double r = re[k];
        const double m = im[k];
        re[k] =  m;
        im[k] = -r;
    }

    fft_radix2_inplace(re, im, true);

    /* Zero-mean & Gram-Schmidt orthogonalize Q against I0 */
    double mean_q = 0.0;
    for (size_t i = 0; i < len; ++i) {
        out_q[i] = re[i];
        mean_q += out_q[i];
    }
    mean_q /= static_cast<double>(len);
    for (size_t i = 0; i < len; ++i) out_q[i] -= mean_q;

    if (en_i0 > 1e-18) {
        double dot_qi = 0.0;
        for (size_t i = 0; i < len; ++i) dot_qi += out_q[i] * i0[i];
        const double proj = dot_qi / en_i0;
        double mean_q2 = 0.0;
        for (size_t i = 0; i < len; ++i) {
            out_q[i] -= proj * i0[i];
            mean_q2 += out_q[i];
        }
        mean_q2 /= static_cast<double>(len);
        for (size_t i = 0; i < len; ++i) out_q[i] -= mean_q2;
    }

    /* Match exact energy of I template so cos(phi)*I + sin(phi)*Q has constant norm */
    double en_q = 0.0;
    for (size_t i = 0; i < len; ++i) en_q += out_q[i] * out_q[i];
    if (en_q > 1e-18 && target_energy > 0.0) {
        const double scale = std::sqrt(target_energy / en_q);
        for (size_t i = 0; i < len; ++i) out_q[i] *= scale;
    }
}

} // namespace

/* ============================================================================
 * SoftCorrelator Implementation
 * ============================================================================ */
SoftCorrelator::SoftCorrelator()
    : ncod_(0), sync_energy_(1.0), sync_q_energy_(1.0), sync_tpl_sum_(0.0) {
    rebuild_templates();
}

void SoftCorrelator::set_codebook(int32_t ncod) {
    const int32_t normalized = (ncod == 1) ? 1 : 0;
    if (normalized != ncod_) {
        ncod_ = normalized;
        rebuild_templates();
    }
}

void SoftCorrelator::rebuild_templates() {
    /* Expand 128-chip Sync Preamble (4 x 32-bit words) onto DLPOLr = 13 grid -> 1664 samples */
    for (int w = 0; w < 4; ++w) {
        const uint32_t word = kGsp[static_cast<size_t>(ncod_)][static_cast<size_t>(w)];
        for (int bit = 0; bit < 32; ++bit) {
            const double val = ((word >> (31 - bit)) & 1u) ? 1.0 : -1.0;
            const size_t base = static_cast<size_t>((w * 32 + bit) * DSP_DLPOL_R);
            for (int s = 0; s < DSP_DLPOL_R; ++s) {
                sync_tpl_[base + static_cast<size_t>(s)] = val;
            }
        }
    }
    sync_energy_  = simd_energy_double(sync_tpl_.data(), DSP_SYNC_SAMPLES);
    sync_tpl_sum_ = simd_sum_double(sync_tpl_.data(), DSP_SYNC_SAMPLES);
    build_quadrature_template(sync_tpl_.data(), DSP_SYNC_SAMPLES, sync_energy_, sync_tpl_q_.data());
    sync_q_energy_ = simd_energy_double(sync_tpl_q_.data(), DSP_SYNC_SAMPLES);

    /* Expand 16 RM(1,4) orthogonal codewords (32 half-periods * 13 = 416 samples each) */
    for (int c = 0; c < DSP_RM14_CODES; ++c) {
        const uint32_t word = kGcodes[static_cast<size_t>(ncod_)][static_cast<size_t>(c)];
        auto& tpl = vec_tpls_[static_cast<size_t>(c)];
        for (int bit = 0; bit < 32; ++bit) {
            const double val = ((word >> (31 - bit)) & 1u) ? 1.0 : -1.0;
            const size_t base = static_cast<size_t>(bit * DSP_DLPOL_R);
            for (int s = 0; s < DSP_DLPOL_R; ++s) {
                tpl[base + static_cast<size_t>(s)] = val;
            }
        }
        const double en = simd_energy_double(tpl.data(), DSP_VEC_SAMPLES);
        vec_energies_[static_cast<size_t>(c)] = en;
        build_quadrature_template(
            tpl.data(),
            DSP_VEC_SAMPLES,
            en,
            vec_tpls_q_[static_cast<size_t>(c)].data()
        );
    }
}

SyncIqResult SoftCorrelator::correlate_sync_iq_at(const double* seg) const {
    if (!seg) return {0.0, 0.0};
    constexpr double inv_sync_n = 1.0 / static_cast<double>(DSP_SYNC_SAMPLES);
    const double mean = simd_sum_double(seg, DSP_SYNC_SAMPLES) * inv_sync_n;
    const double xkv  = simd_centered_energy_double(seg, DSP_SYNC_SAMPLES, mean);
    if (xkv <= 1e-18) return {0.0, 0.0};

    const double dot_i = simd_dot_double(seg, sync_tpl_.data(), DSP_SYNC_SAMPLES) - mean * sync_tpl_sum_;
    const double dot_q = simd_dot_double(seg, sync_tpl_q_.data(), DSP_SYNC_SAMPLES);
    double ci = dot_i / std::sqrt(sync_energy_ * xkv);
    double cq = dot_q / std::sqrt(sync_q_energy_ * xkv);
    ci = std::clamp(ci, -1.0, 1.0);
    cq = std::clamp(cq, -1.0, 1.0);
    return {ci, cq};
}

double SoftCorrelator::correlate_sync_phase_at(
    const double* seg,
    double phase_cos,
    double phase_sin
) const {
    if (!seg) return 0.0;
    if (std::fabs(phase_sin) <= 1e-12) {
        const double sgn = (phase_cos >= 0.0) ? 1.0 : -1.0;
        return std::clamp(sgn * correlate_sync_raw_at(seg), -1.0, 1.0);
    }
    const SyncIqResult iq = correlate_sync_iq_at(seg);
    return std::clamp(phase_cos * iq.i + phase_sin * iq.q, -1.0, 1.0);
}

SyncSearchResult SoftCorrelator::search_sync_preamble(
    const double* buffer,
    size_t len,
    int32_t dcp_threshold
) const {
    SyncSearchResult res{false, 0, 1, 0, 0.0, 0.0};
    if (!buffer || len < static_cast<size_t>(DSP_SYNC_SAMPLES)) {
        return res;
    }

    const size_t num_lags = len - static_cast<size_t>(DSP_SYNC_SAMPLES) + 1;
    double best_amp = -1.0;
    double best_i   = 0.0;
    double best_q   = 0.0;
    size_t best_lag = 0;

    /* Zero-mean (DC-immune) SIMD I/Q Pearson correlation over 1664 doubles:
     * immune to both ADC DC bias and arbitrary borehole/coupling channel phase rotation. */
    const double tpl_sum = sync_tpl_sum_;
    constexpr double inv_sync_n = 1.0 / static_cast<double>(DSP_SYNC_SAMPLES);

    for (size_t lag = 0; lag < num_lags; ++lag) {
        const double* seg = buffer + lag;
        const double mean = simd_sum_double(seg, DSP_SYNC_SAMPLES) * inv_sync_n;
        const double xkv  = simd_centered_energy_double(seg, DSP_SYNC_SAMPLES, mean);
        if (xkv <= 1e-18) continue;

        const double inv_den_i = 1.0 / std::sqrt(sync_energy_ * xkv);
        const double inv_den_q = 1.0 / std::sqrt(sync_q_energy_ * xkv);
        const double dot_i = simd_dot_double(seg, sync_tpl_.data(), DSP_SYNC_SAMPLES) - mean * tpl_sum;
        const double dot_q = simd_dot_double(seg, sync_tpl_q_.data(), DSP_SYNC_SAMPLES);
        const double ci = dot_i * inv_den_i;
        const double cq = dot_q * inv_den_q;
        const double amp = std::hypot(ci, cq);
        if (amp > best_amp) {
            best_amp = amp;
            best_i   = ci;
            best_q   = cq;
            best_lag = lag;
        }
    }

    if (best_amp < 0.0) return res;

    const double clamped_amp = std::min(1.0, best_amp);
    int32_t pct = static_cast<int32_t>(std::lround(clamped_amp * 100.0));
    if (pct > 100) pct = 100;

    const double phi = std::atan2(best_q, best_i);
    const int32_t pol = (best_i >= -1e-9) ? 1 : -1;

    res.peak_index      = static_cast<int32_t>(best_lag);
    res.phase_polarity  = pol;
    res.reliability_pct = pct;
    res.peak_corr       = static_cast<double>(pol) * clamped_amp;
    res.phase_rad       = phi;
    res.found           = (pct >= dcp_threshold);
    return res;
}

double SoftCorrelator::correlate_sync_raw_at(const double* seg) const {
    if (!seg) return 0.0;
    constexpr double inv_sync_n = 1.0 / static_cast<double>(DSP_SYNC_SAMPLES);
    const double mean = simd_sum_double(seg, DSP_SYNC_SAMPLES) * inv_sync_n;
    const double xkv  = simd_centered_energy_double(seg, DSP_SYNC_SAMPLES, mean);
    if (xkv <= 1e-18) return 0.0;
    const double dot  = simd_dot_double(seg, sync_tpl_.data(), DSP_SYNC_SAMPLES) - mean * sync_tpl_sum_;
    double corr = dot / std::sqrt(sync_energy_ * xkv);
    if (corr > 1.0) corr = 1.0;
    if (corr < -1.0) corr = -1.0;
    return corr;
}

int32_t SoftCorrelator::correlate_sync_at(const double* seg) const {
    const double corr = correlate_sync_raw_at(seg);
    int32_t pct = static_cast<int32_t>(std::lround(corr * 100.0));
    if (pct > 100) pct = 100;
    if (pct < -100) pct = -100;
    return pct;
}

int32_t SoftCorrelator::correlate_sync_iq_signed_pct_at(const double* seg) const {
    const SyncIqResult iq = correlate_sync_iq_at(seg);
    const double amp = std::min(1.0, std::hypot(iq.i, iq.q));
    const double sgn = (std::fabs(iq.i) >= 1e-9)
                           ? ((iq.i >= 0.0) ? 1.0 : -1.0)
                           : ((iq.q >= 0.0) ? 1.0 : -1.0);
    int32_t pct = static_cast<int32_t>(std::lround(sgn * amp * 100.0));
    if (pct > 100) pct = 100;
    if (pct < -100) pct = -100;
    return pct;
}

VectorDecodeResult SoftCorrelator::decode_vector(
    const double* window_ptr,
    int32_t search_ig,
    int32_t frame_phase
) const {
    const double phase_cos = (frame_phase < 0) ? -1.0 : 1.0;
    return decode_vector_iq(window_ptr, search_ig, phase_cos, 0.0);
}

VectorDecodeResult SoftCorrelator::decode_vector_iq(
    const double* window_ptr,
    int32_t search_ig,
    double phase_cos,
    double phase_sin
) const {
    VectorDecodeResult res{};
    if (!window_ptr) return res;

    const int32_t ig = std::max<int32_t>(0, search_ig);
    const double pnorm = std::hypot(phase_cos, phase_sin);
    double pc = 1.0;
    double ps = 0.0;
    if (pnorm > 1e-12) {
        pc = phase_cos / pnorm;
        ps = phase_sin / pnorm;
    }
    const bool use_q = (std::fabs(ps) > 1e-12);
    constexpr double inv_vec_n = 1.0 / static_cast<double>(DSP_VEC_SAMPLES);

    /* Stage 1 (KORDAT2k.cpp lines 90-115, phase-coherent I/Q extension):
     * Evaluate all 16 RM(1,4) templates rotated by channel phase (pc, ps) at nominal offset `ig`. */
    const double* nominal_seg = window_ptr + ig;
    const double nominal_mean = simd_sum_double(nominal_seg, DSP_VEC_SAMPLES) * inv_vec_n;
    const double nominal_xkv  = simd_centered_energy_double(nominal_seg, DSP_VEC_SAMPLES, nominal_mean);
    if (nominal_xkv <= 1e-18) return res;

    int32_t best_code4 = 0;
    double  best_stage1_abs = -1.0;
    double  best_stage1_val = 0.0;

    for (int32_t c = 0; c < DSP_RM14_CODES; ++c) {
        const size_t idx = static_cast<size_t>(c);
        double dot = pc * simd_dot_double(nominal_seg, vec_tpls_[idx].data(), DSP_VEC_SAMPLES);
        if (use_q) {
            dot += ps * simd_dot_double(nominal_seg, vec_tpls_q_[idx].data(), DSP_VEC_SAMPLES);
        }
        const double corr = std::clamp(dot / std::sqrt(vec_energies_[idx] * nominal_xkv), -1.0, 1.0);
        int32_t score_pct = static_cast<int32_t>(std::lround(corr * 100.0));
        if (score_pct > 100) score_pct = 100;
        if (score_pct < -100) score_pct = -100;
        res.code_scores_pct[c] = score_pct;

        const double a = std::fabs(corr);
        if (a > best_stage1_abs) {
            best_stage1_abs = a;
            best_stage1_val = corr;
            best_code4      = c;
        }
    }

    /* Stage 2 (KORDAT2k.cpp lines 117-138):
     * Fine sliding peak search across [0 .. 2*ig] using the winning rotated RM(1,4) template */
    const size_t win_idx  = static_cast<size_t>(best_code4);
    const auto& win_tpl_i = vec_tpls_[win_idx];
    const auto& win_tpl_q = vec_tpls_q_[win_idx];
    const double win_en   = vec_energies_[win_idx];

    int32_t best_pos = ig;
    double  best_abs = best_stage1_abs;
    double  best_val = best_stage1_val;

    if (ig > 0) {
        const int32_t total_steps = 2 * ig + 1;
        for (int32_t s = 0; s < total_steps; ++s) {
            const double* seg = window_ptr + s;
            const double mean = simd_sum_double(seg, DSP_VEC_SAMPLES) * inv_vec_n;
            const double xkv  = simd_centered_energy_double(seg, DSP_VEC_SAMPLES, mean);
            if (xkv <= 1e-18) continue;
            double dot = pc * simd_dot_double(seg, win_tpl_i.data(), DSP_VEC_SAMPLES);
            if (use_q) {
                dot += ps * simd_dot_double(seg, win_tpl_q.data(), DSP_VEC_SAMPLES);
            }
            const double corr = std::clamp(dot / std::sqrt(win_en * xkv), -1.0, 1.0);
            const double a = std::fabs(corr);
            if (a > best_abs) {
                best_abs = a;
                best_val = corr;
                best_pos = s;
            }
        }
    }

    /* Phase inversion relative to Sync Preamble encodes 5th bit (+16) */
    uint8_t code5 = static_cast<uint8_t>(best_code4);
    if (best_val < 0.0) {
        code5 = static_cast<uint8_t>(code5 | 0x10u);
    }

    int32_t pct = static_cast<int32_t>(std::lround(best_abs * 100.0));
    if (pct > 100) pct = 100;

    res.code_5bit       = code5;
    res.reliability_pct = pct;
    res.peak_offset_ig  = best_pos - ig;
    res.peak_corr       = best_val;
    return res;
}

void SoftCorrelator::collect_vector_candidates_iq(
    const double* window_ptr,
    int32_t search_ig,
    double phase_cos,
    double phase_sin,
    int32_t logical_kod,
    int32_t top_k,
    uint8_t std_code_5bit,
    double std_peak_corr,
    DspRmWordCandidates& out
) const {
    std::memset(&out, 0, sizeof(out));
    out.logical_kod      = logical_kod;
    out.std_code_5bit    = static_cast<int32_t>(std_code_5bit);
    out.std_refined_corr = std::isfinite(std_peak_corr) ? std_peak_corr : 0.0;
    out.eff_ig           = std::max<int32_t>(0, search_ig);
    if (!window_ptr) return;

    const int32_t ig = out.eff_ig;
    const double pnorm = std::hypot(phase_cos, phase_sin);
    double pc = 1.0;
    double ps = 0.0;
    if (pnorm > 1e-12) {
        pc = phase_cos / pnorm;
        ps = phase_sin / pnorm;
    }
    const bool use_q = (std::fabs(ps) > 1e-12);
    constexpr double inv_vec_n = 1.0 / static_cast<double>(DSP_VEC_SAMPLES);

    const double* nominal_seg = window_ptr + ig;
    for (int i = 0; i < DSP_VEC_SAMPLES; ++i) {
        if (!std::isfinite(nominal_seg[i])) return;
    }
    const double nominal_mean = simd_sum_double(nominal_seg, DSP_VEC_SAMPLES) * inv_vec_n;
    const double nominal_xkv  = simd_centered_energy_double(nominal_seg, DSP_VEC_SAMPLES, nominal_mean);
    if (!std::isfinite(nominal_xkv) || nominal_xkv <= 1e-18) return;

    out.energy  = nominal_xkv;
    out.present = 1;

    struct NomEntry {
        int32_t tpl_id;
        double  nom_corr;
        double  abs_nom;
    };
    std::array<NomEntry, DSP_RM14_CODES> nom{};
    for (int32_t c = 0; c < DSP_RM14_CODES; ++c) {
        const size_t idx = static_cast<size_t>(c);
        double dot = pc * simd_dot_double(nominal_seg, vec_tpls_[idx].data(), DSP_VEC_SAMPLES);
        if (use_q) {
            dot += ps * simd_dot_double(nominal_seg, vec_tpls_q_[idx].data(), DSP_VEC_SAMPLES);
        }
        const double corr = std::clamp(dot / std::sqrt(vec_energies_[idx] * nominal_xkv), -1.0, 1.0);
        nom[idx] = { c, corr, std::fabs(corr) };
    }

    /* Deterministic sort by descending |nominal_corr|, tie-break by smaller template_id (§3.2.5) */
    std::sort(nom.begin(), nom.end(), [](const NomEntry& a, const NomEntry& b) {
        if (std::fabs(a.abs_nom - b.abs_nom) > 1e-12) return a.abs_nom > b.abs_nom;
        return a.tpl_id < b.tpl_id;
    });

    const int32_t k_clamped = std::clamp<int32_t>(top_k, 1, DSP_RM_CTX_MAX_CANDIDATES);
    std::array<DspRmCandidate, DSP_RM_CTX_MAX_CANDIDATES> refined{};
    int32_t valid_count = 0;

    /* Precompute valid energies across [0 .. 2*ig] once so all K templates share identical bounds */
    const int32_t total_steps = 2 * ig + 1;
    std::vector<double> step_xkv(static_cast<size_t>(total_steps), 0.0);
    if (ig == 0) {
        step_xkv[0] = nominal_xkv;
    } else {
        for (int32_t s = 0; s < total_steps; ++s) {
            const double* seg = window_ptr + s;
            bool all_fin = true;
            for (int i = 0; i < DSP_VEC_SAMPLES; ++i) {
                if (!std::isfinite(seg[i])) { all_fin = false; break; }
            }
            if (!all_fin) continue;
            const double m = simd_sum_double(seg, DSP_VEC_SAMPLES) * inv_vec_n;
            const double e = simd_centered_energy_double(seg, DSP_VEC_SAMPLES, m);
            if (std::isfinite(e) && e > 1e-18) step_xkv[static_cast<size_t>(s)] = e;
        }
    }

    for (int32_t i = 0; i < k_clamped; ++i) {
        const int32_t tpl_id = nom[static_cast<size_t>(i)].tpl_id;
        const size_t idx = static_cast<size_t>(tpl_id);
        const auto& tpl_i = vec_tpls_[idx];
        const auto& tpl_q = vec_tpls_q_[idx];
        const double tpl_en = vec_energies_[idx];

        /* Deterministic tie-break (§3.2.5): nominal (shift=0) first, then smaller |shift|, then earlier */
        int32_t best_shift = 0;
        double  best_val   = nom[static_cast<size_t>(i)].nom_corr;
        double  best_abs   = std::fabs(best_val);

        if (ig > 0) {
            for (int32_t s = 0; s < total_steps; ++s) {
                const double xkv = step_xkv[static_cast<size_t>(s)];
                if (xkv <= 1e-18) continue;
                const double* seg = window_ptr + s;
                double dot = pc * simd_dot_double(seg, tpl_i.data(), DSP_VEC_SAMPLES);
                if (use_q) {
                    dot += ps * simd_dot_double(seg, tpl_q.data(), DSP_VEC_SAMPLES);
                }
                const double corr = std::clamp(dot / std::sqrt(tpl_en * xkv), -1.0, 1.0);
                const double a = std::fabs(corr);
                const int32_t sh = s - ig;
                const bool strictly_better = (a > best_abs + 1e-12);
                const bool tied_closer =
                    (std::fabs(a - best_abs) <= 1e-12) &&
                    ((sh == 0 && best_shift != 0) ||
                     (std::abs(sh) < std::abs(best_shift)));
                if (strictly_better || tied_closer) {
                    best_abs   = a;
                    best_val   = corr;
                    best_shift = sh;
                }
            }
        }

        const int32_t code5 = tpl_id | ((best_val < 0.0) ? 16 : 0);
        DspRmCandidate cand{};
        cand.template_id      = tpl_id;
        cand.code_5bit        = code5;
        cand.shift_virt       = best_shift;
        cand.nominal_corr     = nom[static_cast<size_t>(i)].nom_corr;
        cand.refined_corr     = best_val;
        cand.abs_refined_corr = best_abs;
        refined[static_cast<size_t>(valid_count++)] = cand;
    }

    /* Sort uniformly refined candidates by descending |refined_corr|, tie-break nominal -> |shift| -> template_id */
    std::sort(refined.begin(), refined.begin() + valid_count, [](const DspRmCandidate& a, const DspRmCandidate& b) {
        if (std::fabs(a.abs_refined_corr - b.abs_refined_corr) > 1e-12)
            return a.abs_refined_corr > b.abs_refined_corr;
        if ((a.shift_virt == 0) != (b.shift_virt == 0))
            return a.shift_virt == 0;
        if (std::abs(a.shift_virt) != std::abs(b.shift_virt))
            return std::abs(a.shift_virt) < std::abs(b.shift_virt);
        return a.template_id < b.template_id;
    });

    const double b1 = (valid_count >= 1) ? refined[0].abs_refined_corr : 0.0;
    const double b2 = (valid_count >= 2) ? refined[1].abs_refined_corr : 0.0;
    out.b1                 = b1;
    out.b2                 = b2;
    out.candidate_count    = valid_count;
    out.signal_leader_code = (valid_count >= 1) ? refined[0].code_5bit : out.std_code_5bit;

    for (int32_t i = 0; i < valid_count; ++i) {
        refined[static_cast<size_t>(i)].rank            = i;
        refined[static_cast<size_t>(i)].gap_from_leader = std::max(0.0, b1 - refined[static_cast<size_t>(i)].abs_refined_corr);
        out.candidates[i] = refined[static_cast<size_t>(i)];
    }
}

} // namespace dsp
