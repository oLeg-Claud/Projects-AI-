#ifndef ADS1282_H
#define ADS1282_H

#include <stdbool.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* TI ADS1282IPW hardware register map (SBAS418) */
#define ADS1282_REG_ID      0x00u
#define ADS1282_REG_CONFIG0 0x01u
#define ADS1282_REG_CONFIG1 0x02u
#define ADS1282_REG_HPF0    0x03u
#define ADS1282_REG_HPF1    0x04u
#define ADS1282_REG_OFC0    0x05u
#define ADS1282_REG_OFC1    0x06u
#define ADS1282_REG_OFC2    0x07u
#define ADS1282_REG_FSC0    0x08u
#define ADS1282_REG_FSC1    0x09u
#define ADS1282_REG_FSC2    0x0Au

/* TI ADS1282IPW SPI commands (Mode 0: CPOL=0, CPHA=0) */
#define ADS1282_CMD_WAKEUP  0x00u
#define ADS1282_CMD_STANDBY 0x02u
#define ADS1282_CMD_SYNC    0x04u
#define ADS1282_CMD_RESET   0x06u
#define ADS1282_CMD_RDATAC  0x10u
#define ADS1282_CMD_SDATAC  0x11u
#define ADS1282_CMD_RDATA   0x12u
#define ADS1282_CMD_RREG    0x20u
#define ADS1282_CMD_WREG    0x40u
#define ADS1282_CMD_OFSCAL  0x60u
#define ADS1282_CMD_GANCAL  0x61u

/* ADS1282 CONFIG0.DR[2:0] native data-rate codes at fCLK = 4.096 MHz */
enum {
    ADS1282_DR_250  = 0u,
    ADS1282_DR_500  = 1u,
    ADS1282_DR_1000 = 2u,
    ADS1282_DR_2000 = 3u,
    ADS1282_DR_4000 = 4u
};

/* ADS1282 CONFIG0.FILTR[1:0] digital filter selection */
enum {
    ADS1282_FILTR_BYPASS       = 0u,
    ADS1282_FILTR_SINC         = 1u,
    ADS1282_FILTR_SINC_FIR     = 2u, /* Full-scale +/-VREF/(2*PGA), linear or min phase */
    ADS1282_FILTR_SINC_FIR_HPF = 3u
};

/* ADS1282 CONFIG1.MUX[2:0] */
enum {
    ADS1282_MUX_AIN1       = 0u, /* AINP1/AINN1 (Uso32-2 pins 17/18 seismic input) */
    ADS1282_MUX_AIN2       = 1u,
    ADS1282_MUX_SHORT_400R = 2u, /* Internal 400-ohm short for offset/noise calibration */
    ADS1282_MUX_AIN1_AIN2  = 3u
};

typedef enum {
    ADS_OK = 0,
    ADS_SPI_ERROR,
    ADS_STALE,
    ADS_ALARM
} ads_result_t;

typedef struct {
    uint8_t gain;       /* 0..5 = x1..x32 */
    bool    pga_bypass; /* accepted when gain==0 */
    uint8_t dr_code;    /* uso_v2_dr_code_t (mapped internally to ADS1282_DR_*) */
    uint8_t filter;     /* uso_v2_adc_filter_t (mapped internally to FILTR + PHASE) */
    bool    chop;       /* CONFIG1.CHOP (does NOT halve DR on ADS1282!) */
    bool    vbias;      /* no-op on split +/-2.5V ADS1282 front-end */
    uint8_t inpmux;     /* USO_V2_MUX_AIN8_AIN9 (0x89 -> AIN1) or USO_V2_MUX_SHORT (0xFF -> 400R short) */
} ads_config_t;

/* Pure portable ADS1282 helpers (unit-tested on host!) */
void    ads1282_decode_word(const uint8_t raw[4], int32_t *out_sample, bool *out_overrange);
uint8_t ads1282_encode_config0(uint8_t hw_dr, uint8_t v2_filter, bool sync_continuous);
uint8_t ads1282_encode_config1(uint8_t v2_inpmux, bool chop, uint8_t gain);
int     ads1282_v2_dr_to_hw(uint8_t v2_dr_code);

/* Hardware driver API */
bool         ads_init(void);
bool         ads_start(uint8_t gain); /* Legacy 250 SPS, Sinc+FIR linear phase, AIN1, CHOP=0 */
bool         ads_start_ex(const ads_config_t *cfg);
bool         ads_stop(void);
ads_result_t ads_read_ex(int32_t *sample, uint8_t *status_out, bool *pga_ovf);
bool         ads_recalibrate(uint8_t v2_dr_code, uint8_t v2_filter, bool chop, int32_t out_offsets[6]);

uint8_t      ads_get_chip_id(void);
uint32_t     ads_get_clock_hz(void);

#ifdef __cplusplus
}
#endif

#endif /* ADS1282_H */
