#include "ads1282.h"
#include "uso_proto_v2.h"
#include <string.h>

/* ============================================================================
 * Pure Portable TI ADS1282IPW Encode / Decode Logic (SBAS418)
 *
 * ADS1282 32-bit output word format (SBAS418 Table 5 "Data Format"):
 *   - 31-bit two's complement data in bits [31:1] + redundant sign / clip flag in bit 0:
 *       +Full-Scale (+VREF / (2*PGA)): 0x7FFFFFFE  (bit31=0, bit0=0)
 *       Positive Overrange (> +FS):    0x7FFFFFFF  (bit31=0, bit0=1)
 *       Zero:                          0x00000000  (bit31=0, bit0=0)
 *       -1 LSB:                        0xFFFFFFFF  (bit31=1, bit0=1)
 *       -Full-Scale (-VREF / (2*PGA)): 0x80000001  (bit31=1, bit0=1)
 *       Negative Overrange (< -FS):    0x80000000  (bit31=1, bit0=0)
 *
 *   Therefore:
 *     overrange = ((raw >> 31) != (raw & 1u))
 *   And the 32-bit signed value directly represents full scale +/-2^31 matching
 *   legacy PROWODKA and ProvodkaNG voltage scaling!
 * ============================================================================ */

void ads1282_decode_word(const uint8_t raw[4], int32_t *out_sample, bool *out_overrange)
{
    uint32_t u = ((uint32_t)raw[0] << 24) |
                 ((uint32_t)raw[1] << 16) |
                 ((uint32_t)raw[2] << 8)  |
                 ((uint32_t)raw[3]);

    bool ovf = ((u >> 31) != (u & 1u));

    if (out_overrange) {
        *out_overrange = ovf;
    }
    if (out_sample) {
        int32_t s;
        memcpy(&s, &u, sizeof(s));
        *out_sample = s;
    }
}

int ads1282_v2_dr_to_hw(uint8_t v2_dr_code)
{
    switch (v2_dr_code) {
        case USO_V2_DR_20:
        case USO_V2_DR_50:
        case USO_V2_DR_60:
        case USO_V2_DR_100:
        case USO_V2_DR_400:  return ADS1282_DR_250;
        case USO_V2_DR_1200: return ADS1282_DR_500;
        case USO_V2_DR_2400: return ADS1282_DR_1000;
        case USO_V2_DR_4800: return ADS1282_DR_2000;
        default:             return -1;
    }
}

uint8_t ads1282_encode_config0(uint8_t hw_dr, uint8_t v2_filter, bool sync_continuous)
{
    /* CONFIG0 layout (SBAS418):
     *   bit 7:   SYNC  (0 = pulse-sync, 1 = continuous-sync)
     *   bit 6:   MODE  (1 = High-Resolution mode — mandatory for seismic SNR)
     *   bits 5:3 DR    (0=250, 1=500, 2=1000, 3=2000, 4=4000 SPS @ 4.096 MHz)
     *   bit 2:   PHASE (0 = Linear phase, 1 = Minimum phase)
     *   bits 1:0 FILTR (00=bypass, 01=Sinc, 10=Sinc+FIR, 11=Sinc+FIR+HPF) */
    uint8_t phase = 0u;
    uint8_t filtr = ADS1282_FILTR_SINC_FIR;

    switch (v2_filter) {
        case USO_V2_FLT_SINC1:
            filtr = ADS1282_FILTR_SINC;
            phase = 0u;
            break;
        case USO_V2_FLT_SINC2:
            filtr = ADS1282_FILTR_SINC_FIR_HPF;
            phase = 0u;
            break;
        case USO_V2_FLT_SINC3:
            filtr = ADS1282_FILTR_SINC_FIR;
            phase = 1u; /* Minimum-phase FIR */
            break;
        case USO_V2_FLT_SINC4:
        case USO_V2_FLT_FIR:
        default:
            filtr = ADS1282_FILTR_SINC_FIR;
            phase = 0u; /* Linear-phase FIR (default, exact +/-VREF/(2*PGA) full scale) */
            break;
    }

    uint8_t reg = (sync_continuous ? 0x80u : 0x00u) |
                  0x40u | /* High-Resolution mode = 1 */
                  (uint8_t)((hw_dr & 0x07u) << 3) |
                  (uint8_t)((phase & 0x01u) << 2) |
                  (uint8_t)(filtr & 0x03u);
    return reg;
}

uint8_t ads1282_encode_config1(uint8_t v2_inpmux, bool chop, uint8_t gain)
{
    /* CONFIG1 layout (SBAS418):
     *   bit 7:   0 (reserved)
     *   bits 6:4 MUX[2:0] (000=AIN1, 010=Internal 400R short)
     *   bit 3:   CHOP     (0=off, 1=modulator chop enabled)
     *   bits 2:0 PGA[2:0] (0..5 = x1, x2, x4, x8, x16, x32) */
    uint8_t mux = (v2_inpmux == USO_V2_MUX_SHORT) ? ADS1282_MUX_SHORT_400R : ADS1282_MUX_AIN1;
    uint8_t pga = (gain <= 5u) ? gain : 0u;
    return (uint8_t)(((mux & 0x07u) << 4) | (chop ? 0x08u : 0x00u) | (pga & 0x07u));
}
