#ifndef DSP_RM_CONTEXT_DECODER_HPP
#define DSP_RM_CONTEXT_DECODER_HPP

#include "../include/dsp_core_api.h"
#include "measurement_history.hpp"

namespace dsp {

void rm_context_config_default(DspRmContextConfig* cfg);

/**
 * Context-aware RM(1,4) decoding analyzer for ZTS inclination in Formats #12 and #13
 * (RM_CONTEXT_DECODING_SPEC v0.1, OFF / MONITOR modes only; applied is ALWAYS 0).
 */
class RmContextDecoder {
public:
    RmContextDecoder();

    void configure(const DspRmContextConfig& cfg);
    const DspRmContextConfig& config() const { return cfg_; }
    int32_t config_version() const { return config_version_; }

    void reset();
    void on_discontinuity();

    /**
     * Returns slot index 0..3 ([0]=ZU_H, [1]=ZU_L, [2]=VIBR_H, [3]=HX_H)
     * for supported formats (#12, #13), or -1 if logical_kod is not part of ZU/QUAL_STAT.
     */
    static int32_t word_slot_index(int32_t format_id, int32_t logical_kod);
    static bool    is_supported_format(int32_t format_id);

    /** Decode ZU (deg) from 5-bit codes of [ZU_H, ZU_L, VIBR_H] per §3.1. */
    static double  decode_zu_deg(uint8_t c_zu_h, uint8_t c_zu_l, uint8_t c_vibr_h);

    /** Decode QUAL_STAT (0 = OK, 1 = error) from 5-bit code of HX_H per §3.1. */
    static int32_t decode_qual_stat(uint8_t c_hx_h);

    /** Check ZBT-AMK error sentinel values 102.20 deg (CRC err) / 102.30 deg (timeout/ceiling). */
    static bool    is_zu_error_sentinel(double zu_deg);

    /** Evaluate one completed frame observation strictly without mutating standard outputs. */
    void process(const DspRmContextObservation& obs, DspRmContextResult& out);

private:
    DspRmContextConfig cfg_{};
    MeasurementHistory history_;
    int32_t            config_version_{1};
};

} // namespace dsp

#endif /* DSP_RM_CONTEXT_DECODER_HPP */
