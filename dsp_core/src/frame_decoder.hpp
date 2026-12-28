#ifndef DSP_FRAME_DECODER_HPP
#define DSP_FRAME_DECODER_HPP

#include <array>
#include <cstdint>
#include <functional>
#include "../include/dsp_core_api.h"

namespace dsp {

/**
 * Vector-by-vector telemetry frame decoder faithfully ported from KORDAT2k.cpp & format*_2k.h.
 * Supports legacy R1/R2/R11/R12/R13 and ZBT-AMK R28/R29/R30/R31, repeater pauses,
 * opaque Geomash subframes and independent ZTS service fields, logarithmic GK scaling,
 * standard + NUBT azimuth solver, and Zero-Latency OnToolfaceCallback firing
 * the instant an OTK*_L / AZ_OTK*_L / OTKu_L vector is decoded.
 */
class FrameDecoder {
public:
    using ToolfaceSink = std::function<void(const DspToolfaceEvent&)>;

    FrameDecoder();

    void configure(const DspConfig& cfg);
    void begin_frame(
        int32_t frame_number,
        int32_t phase_polarity,
        int32_t sync_corr_pct,
        double step_h,
        int32_t last_pik_drift
    );

    /**
     * Returns true if the given physical vector slot (0..total_physical_vectors-1)
     * is a repeater pause slot that should be skipped without decoding data.
     */
    bool is_pause_slot(int32_t phys_slot) const;

    /**
     * Maps a physical vector index (including pause slots) to its logical `kod` index
     * matching format*_2k.h, or returns -1 if `phys_slot` is a pause slot.
     */
    int32_t physical_to_logical_kod(int32_t phys_slot) const;

    /** Total physical vectors in one frame (base data vectors + repeater pause vectors). */
    int32_t total_physical_vectors() const;

    /**
     * Ingest one decoded logical vector `kod` immediately after correlation.
     * Fires `toolface_sink` immediately (< 1 ms) whenever an OTK_L / AZ_OTK_L / OTKu_L vector arrives.
     */
    void process_logical_vector(
        int32_t kod,
        uint8_t code_5bit,
        int32_t reliability_pct,
        double decode_latency_ms,
        const ToolfaceSink& toolface_sink
    );

    /** Finalize end-of-frame computations; no Geomash payload CRC is defined. */
    void finish_frame();

    /** Build a complete per-frame observation for AzimuthCorrector (never leaks stale fields). */
    void build_azimuth_observation(
        DspAzimuthObservation& out,
        bool had_discontinuity,
        double measured_depth_m,
        int64_t timestamp_us
    ) const;

    /** Apply authoritative AzimuthCorrector results onto DspFrameData without cross-substitution. */
    void apply_azimuth_result(const DspAzimuthResult& res);

    const DspFrameData& current_frame() const { return frame_; }

private:
    enum DecodedFieldBit : uint32_t {
        kFldZu      = 1u << 0,
        kFldOtk     = 1u << 1,
        kFldGmod    = 1u << 2,
        kFldHx      = 1u << 3,
        kFldHy      = 1u << 4,
        kFldHz      = 1u << 5,
        kFldQual    = 1u << 6,
        kFldAllIncl = kFldZu | kFldOtk | kFldGmod | kFldHx | kFldHy | kFldHz | kFldQual
    };

    int32_t min_inclinometry_reliability_pct() const;
    void compute_surface_inclinometry(int32_t hx_raw, int32_t hy_raw, int32_t hz_raw);
    void apply_service_param();
    void emit_toolface(
        DspToolfaceChannel ch,
        int32_t vec_idx,
        double angle_deg,
        int32_t rel_pct,
        double latency_ms,
        const ToolfaceSink& sink
    );

    DspConfig cfg_;
    DspFrameData frame_;

    std::array<uint8_t, DSP_MAX_VECTORS> dig_;
    std::array<uint8_t, DSP_MAX_VECTORS> rel_;

    /* Intermediate raw accumulators inside current frame */
    int32_t  hx_raw_;
    int32_t  hy_raw_;
    int32_t  hz_raw_;
    int32_t  servis_raw_;
    int32_t  pause_vecs_per_slot_;
    int32_t  base_vectors_;
    uint32_t decoded_fields_mask_;
    int32_t  hx_doubled_;
    int32_t  hy_doubled_;
    int32_t  hz_doubled_;
    int32_t  h_saturated_;
};

} // namespace dsp

#endif /* DSP_FRAME_DECODER_HPP */
