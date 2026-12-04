#include "ads1282.h"
#include "board.h"
#include "uso_config.h"
#include "uso_proto_v2.h"
#include <string.h>

/* Cached factory / calibrated offset registers OFC[0..2] for PGA gains 0..5 (x1..x32) */
static uint8_t g_ofc_cache[6][3];
static bool    g_ofc_valid[6];
static uint8_t g_chip_id = 0u;
static bool    g_rdatac_active = false;

/* TI SBAS418 timing: minimum 24 * tCLK (~6 us @ 4.096 MHz) between SPI command/register bytes */
static void ads_cmd_gap(void)
{
    board_delay_us(12u);
}

static bool ads_send_cmd(uint8_t cmd)
{
    bool ok = board_spi_txrx(&cmd, NULL, 1u);
    ads_cmd_gap();
    return ok;
}

static bool ads_write_regs(uint8_t start_reg, const uint8_t *vals, uint8_t count)
{
    if (count == 0u || count > 11u) return false;
    uint8_t hdr[2] = { (uint8_t)(ADS1282_CMD_WREG | (start_reg & 0x1Fu)), (uint8_t)(count - 1u) };
    if (!board_spi_txrx(&hdr[0], NULL, 1u)) return false;
    ads_cmd_gap();
    if (!board_spi_txrx(&hdr[1], NULL, 1u)) return false;
    ads_cmd_gap();
    for (uint8_t i = 0; i < count; ++i) {
        if (!board_spi_txrx(&vals[i], NULL, 1u)) return false;
        ads_cmd_gap();
    }
    return true;
}

static bool ads_read_regs(uint8_t start_reg, uint8_t *vals, uint8_t count)
{
    if (count == 0u || count > 11u) return false;
    uint8_t hdr[2] = { (uint8_t)(ADS1282_CMD_RREG | (start_reg & 0x1Fu)), (uint8_t)(count - 1u) };
    if (!board_spi_txrx(&hdr[0], NULL, 1u)) return false;
    ads_cmd_gap();
    if (!board_spi_txrx(&hdr[1], NULL, 1u)) return false;
    ads_cmd_gap();
    uint8_t zero = 0x00u;
    for (uint8_t i = 0; i < count; ++i) {
        if (!board_spi_txrx(&zero, &vals[i], 1u)) return false;
        ads_cmd_gap();
    }
    return true;
}

static bool ads_wait_drdy(uint32_t timeout_ms)
{
    uint32_t start = board_millis();
    /* First wait if /DRDY is already low to catch a fresh falling edge */
    while (board_adc_drdy_low()) {
        if ((uint32_t)(board_millis() - start) >= timeout_ms) return false;
    }
    while (!board_adc_drdy_low()) {
        if ((uint32_t)(board_millis() - start) >= timeout_ms) return false;
    }
    return true;
}

static bool ads_sdatac(void)
{
    g_rdatac_active = false;
    return ads_send_cmd(ADS1282_CMD_SDATAC);
}

static bool ads_apply_ofc(uint8_t gain)
{
    if (gain > 5u || !g_ofc_valid[gain]) return true;
    return ads_write_regs(ADS1282_REG_OFC0, g_ofc_cache[gain], 3u);
}

bool ads_init(void)
{
    memset(g_ofc_cache, 0, sizeof(g_ofc_cache));
    memset(g_ofc_valid, 0, sizeof(g_ofc_valid));
    g_chip_id = 0u;
    g_rdatac_active = false;

    /* Hardware power-up & reset sequence (SBAS418):
     *   1. Hold /RESET LOW, SYNC LOW, bring /PWDN HIGH.
     *   2. Wait 20 ms for analog supplies and 4.096 MHz clock to stabilize.
     *   3. Release /RESET HIGH and wait 10 ms (> 2^16 * tCLK = 16 ms? Wait: 2^16 / 4.096MHz = 16 ms -> wait 25 ms!). */
    board_adc_sync(false);
    board_adc_reset(false);
    board_adc_pwdn(true);
    board_delay_ms(20u);
    board_adc_reset(true);
    board_delay_ms(25u);

    /* Exit default RDATAC mode so register reads/writes are accepted */
    if (!ads_sdatac()) return false;

    /* Software RESET command for deterministic register state */
    if (!ads_send_cmd(ADS1282_CMD_RESET)) return false;
    board_delay_ms(20u);
    if (!ads_sdatac()) return false;

    /* Read ID register (0x00): bits [7:4] = silicon revision, bits [3:0] = 0x0 on ADS1282.
     * Reject 0x00 (all-low shorted bus) or 0xFF (floating/disconnected MISO). */
    uint8_t id = 0u;
    if (!ads_read_regs(ADS1282_REG_ID, &id, 1u)) return false;
    if (id == 0x00u || id == 0xFFu) return false;
    g_chip_id = id;

    /* Verify SPI write/readback on CONFIG0 & CONFIG1 (250 SPS, High-Res, Sinc+FIR linear, AIN1, PGA x1) */
    uint8_t cfg[2];
    cfg[0] = ads1282_encode_config0(ADS1282_DR_250, USO_V2_FLT_SINC4, false);
    cfg[1] = ads1282_encode_config1(USO_V2_MUX_AIN8_AIN9, false, 0u);
    if (!ads_write_regs(ADS1282_REG_CONFIG0, cfg, 2u)) return false;

    uint8_t verify[2] = { 0u, 0u };
    if (!ads_read_regs(ADS1282_REG_CONFIG0, verify, 2u)) return false;
    if (verify[0] != cfg[0] || verify[1] != cfg[1]) return false;

    /* Run initial internal-short offset calibration across all 6 PGA gains (x1..x32) */
    if (!ads_recalibrate(USO_V2_DR_1200, USO_V2_FLT_FIR, false, NULL)) return false;

    /* Enter STANDBY until host starts acquisition */
    (void)ads_send_cmd(ADS1282_CMD_STANDBY);
    return true;
}

bool ads_recalibrate(uint8_t v2_dr_code, uint8_t v2_filter, bool chop, int32_t out_offsets[6])
{
    int hw_dr = ads1282_v2_dr_to_hw(v2_dr_code);
    if (hw_dr < 0) hw_dr = ADS1282_DR_250;

    if (!ads_send_cmd(ADS1282_CMD_WAKEUP)) return false;
    board_delay_ms(5u);
    if (!ads_sdatac()) return false;

    uint8_t cfg0 = ads1282_encode_config0((uint8_t)hw_dr, v2_filter, false);

    for (uint8_t g = 0; g < 6u; ++g) {
        /* Select internal 400-ohm input short for exact zero-input offset calibration */
        uint8_t cfg[2];
        cfg[0] = cfg0;
        cfg[1] = ads1282_encode_config1(USO_V2_MUX_SHORT, chop, g);
        if (!ads_write_regs(ADS1282_REG_CONFIG0, cfg, 2u)) return false;

        /* TI SBAS418, Figure 60: wait for settled data, then wait for the
         * calibration result. DRDY signals both events in RDATAC mode. */
        board_adc_sync(true);
        if (!ads_send_cmd(ADS1282_CMD_SYNC) ||
            !ads_send_cmd(ADS1282_CMD_RDATAC) || !ads_wait_drdy(500u) ||
            !ads_sdatac() || !ads_send_cmd(ADS1282_CMD_OFSCAL) ||
            !ads_send_cmd(ADS1282_CMD_RDATAC) || !ads_wait_drdy(500u) ||
            !ads_sdatac()) {
            board_adc_sync(false);
            return false;
        }
        board_adc_sync(false);

        /* Read calibrated 24-bit OFC[0..2] register */
        uint8_t ofc[3] = { 0u, 0u, 0u };
        if (!ads_read_regs(ADS1282_REG_OFC0, ofc, 3u)) return false;
        memcpy(g_ofc_cache[g], ofc, 3u);
        g_ofc_valid[g] = true;

        if (out_offsets) {
            /* Sign-extend 24-bit two's complement OFC to int32 */
            uint32_t raw24 = (uint32_t)ofc[0] | ((uint32_t)ofc[1] << 8) | ((uint32_t)ofc[2] << 16);
            if (raw24 & 0x800000u) raw24 |= 0xFF000000u;
            int32_t s;
            memcpy(&s, &raw24, sizeof(s));
            out_offsets[g] = s;
        }
    }

    return true;
}

bool ads_start_ex(const ads_config_t *cfg)
{
    if (!cfg || cfg->gain > 5u) return false;
    int hw_dr = ads1282_v2_dr_to_hw(cfg->dr_code);
    if (hw_dr < 0) return false;

    board_adc_sync(false);
    if (!ads_send_cmd(ADS1282_CMD_WAKEUP)) return false;
    board_delay_ms(2u);
    if (!ads_sdatac()) return false;

    uint8_t regs[2];
    regs[0] = ads1282_encode_config0((uint8_t)hw_dr, cfg->filter, false);
    regs[1] = ads1282_encode_config1(cfg->inpmux, cfg->chop, cfg->gain);
    if (!ads_write_regs(ADS1282_REG_CONFIG0, regs, 2u)) return false;

    uint8_t verify[2] = { 0u, 0u };
    if (!ads_read_regs(ADS1282_REG_CONFIG0, verify, 2u)) return false;
    if (verify[0] != regs[0] || verify[1] != regs[1]) return false;

    /* Restore cached offset calibration for this PGA gain */
    if (!ads_apply_ofc(cfg->gain)) return false;

    /* Enter RDATAC continuous read mode and pulse SYNC high to begin deterministic sampling */
    if (!ads_send_cmd(ADS1282_CMD_RDATAC)) return false;
    g_rdatac_active = true;
    board_adc_sync(true);
    return true;
}

bool ads_start(uint8_t gain)
{
    ads_config_t cfg;
    memset(&cfg, 0, sizeof(cfg));
    cfg.gain       = gain;
    cfg.dr_code    = USO_V2_DR_400;       /* ADS1282 DR=000 -> 250.0 SPS */
    cfg.filter     = USO_V2_FLT_SINC4;    /* Sinc + Linear-Phase FIR */
    cfg.chop       = false;
    cfg.inpmux     = USO_V2_MUX_AIN8_AIN9; /* AINP1/AINN1 */
    return ads_start_ex(&cfg);
}

bool ads_stop(void)
{
    board_adc_sync(false);
    bool ok = ads_sdatac();
    (void)ads_send_cmd(ADS1282_CMD_STANDBY);
    return ok;
}

ads_result_t ads_read_ex(int32_t *sample, uint8_t *status_out, bool *pga_ovf)
{
    uint8_t raw[4] = { 0u, 0u, 0u, 0u };
    if (g_rdatac_active) {
        if (!board_spi_txrx(NULL, raw, 4u)) {
            return ADS_SPI_ERROR;
        }
    } else {
        uint8_t cmd = ADS1282_CMD_RDATA;
        if (!board_spi_txrx(&cmd, NULL, 1u)) return ADS_SPI_ERROR;
        ads_cmd_gap();
        if (!board_spi_txrx(NULL, raw, 4u)) return ADS_SPI_ERROR;
    }

    bool ovf = false;
    ads1282_decode_word(raw, sample, &ovf);
    if (pga_ovf) *pga_ovf = ovf;
    if (status_out) {
        /* Synthesize status byte compatible with USO_V2_RSP_DIAG.adc_status:
         * bit 0 = overrange, bit 4 = RDATAC active */
        *status_out = (uint8_t)((ovf ? 0x01u : 0x00u) | (g_rdatac_active ? 0x10u : 0x00u));
    }
    return ADS_OK;
}

uint8_t ads_get_chip_id(void)
{
    return g_chip_id;
}

uint32_t ads_get_clock_hz(void)
{
    return USO_ADC_CLOCK_HZ;
}
