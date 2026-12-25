#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>

#include "mock_hal/board.h"
#include "../include/ads1262.h"
#include "../include/uso_config.h"

/* Host mock of STM32 HAL + ADS1262 SPI/DRDY verifying real uso_emb/src/ads1262.c (FW-01). */
SPI_HandleTypeDef hspi3;

typedef struct {
    uint8_t regs[32];
    uint32_t tick_ms;
    bool in_probe_phase;
    bool probe_drdy_ready;
    bool fail_probe_start1;
    bool fail_probe_rdata1;
    bool fail_probe_stop1;
    bool corrupt_probe_checksum;
    uint8_t probe_status_byte;
    int start1_count;
    int stop1_count;
    int rdata1_count;
} mock_ads_t;

static mock_ads_t g_mock;

static void reset_mock(void)
{
    memset(&g_mock, 0, sizeof(g_mock));
    g_mock.regs[0] = 0x01u; /* ADS1262 chip ID (id >> 5 == 0) */
    g_mock.probe_drdy_ready = true;
    g_mock.probe_status_byte = 0x40u; /* NEW=1, internal clock (EXTCLK=0) */
}

void HAL_Delay(uint32_t ms) { g_mock.tick_ms += ms; }

uint32_t HAL_GetTick(void)
{
    /* Advance 1 ms per poll so DRDY timeout loops terminate deterministically. */
    return g_mock.tick_ms++;
}

void board_delay_us(uint32_t us) { (void)us; }
void board_cs(bool high) { (void)high; }
void board_reset(bool high) { (void)high; }

bool board_drdy(void)
{
    if (g_mock.in_probe_phase) return g_mock.probe_drdy_ready;
    return true; /* Calibration DRDY completes immediately */
}

HAL_StatusTypeDef HAL_SPI_TransmitReceive(
    SPI_HandleTypeDef *hspi, uint8_t *tx, uint8_t *rx, uint16_t size, uint32_t timeout)
{
    (void)hspi;
    (void)timeout;
    memset(rx, 0, size);

    /* Single-byte SPI commands */
    if (size == 1u) {
        if (tx[0] == 0x08u /* START1 */) {
            ++g_mock.start1_count;
            /* 6 calibration START1 calls happen before the 7th probe START1 call */
            if (g_mock.start1_count >= 7) {
                g_mock.in_probe_phase = true;
                if (g_mock.fail_probe_start1) return HAL_ERROR;
            }
            return HAL_OK;
        }
        if (tx[0] == 0x0Au /* STOP1 */) {
            ++g_mock.stop1_count;
            if (g_mock.in_probe_phase && g_mock.fail_probe_stop1) return HAL_ERROR;
            return HAL_OK;
        }
        return HAL_OK;
    }

    /* RREG: 0x20 | addr, n-1, ... */
    if ((tx[0] & 0xE0u) == 0x20u && size >= 3u) {
        uint8_t addr = (uint8_t)(tx[0] & 0x1Fu);
        uint8_t n = (uint8_t)(tx[1] + 1u);
        for (uint8_t i = 0; i < n && (addr + i) < 32u; ++i) {
            rx[2u + i] = g_mock.regs[addr + i];
        }
        return HAL_OK;
    }

    /* WREG: 0x40 | addr, n-1, data... */
    if ((tx[0] & 0xE0u) == 0x40u && size >= 3u) {
        uint8_t addr = (uint8_t)(tx[0] & 0x1Fu);
        uint8_t n = (uint8_t)(tx[1] + 1u);
        for (uint8_t i = 0; i < n && (addr + i) < 32u; ++i) {
            g_mock.regs[addr + i] = tx[2u + i];
        }
        return HAL_OK;
    }

    /* RDATA1: 7-byte frame [cmd, status, b3, b2, b1, b0, checksum] */
    if (tx[0] == 0x12u && size == 7u) {
        ++g_mock.rdata1_count;
        if (g_mock.fail_probe_rdata1) return HAL_ERROR;
        rx[1] = g_mock.probe_status_byte;
        rx[2] = 0x00u;
        rx[3] = 0x12u;
        rx[4] = 0x34u;
        rx[5] = 0x56u;
        uint8_t csum = (uint8_t)(0x9Bu + rx[2] + rx[3] + rx[4] + rx[5]);
        if (g_mock.corrupt_probe_checksum) csum ^= 0x5Au;
        rx[6] = csum;
        return HAL_OK;
    }

    return HAL_OK;
}

int main(void)
{
    /* 1. Valid EXTCLK=1 (STATUS[5]) -> true, external 4.608 MHz */
    reset_mock();
    g_mock.probe_status_byte = 0x60u; /* NEW=1 | EXTCLK=1 */
    assert(ads_init() == true);
    assert(ads_get_clock_source() == ADS_CLK_EXTERNAL);
    assert(ads_get_clock_hz() == 4608000u);

    /* 2. Valid internal clock (EXTCLK=0) -> true, internal 7.3728 MHz */
    reset_mock();
    g_mock.probe_status_byte = 0x40u;
    assert(ads_init() == true);
    assert(ads_get_clock_source() == ADS_CLK_INTERNAL);
    assert(ads_get_clock_hz() == (uint32_t)USO_ADC_CLOCK_HZ);

    /* 3. Only bit 7 set (ADC2=1, EXTCLK=0) -> true, internal (must NOT trigger external!) */
    reset_mock();
    g_mock.probe_status_byte = 0xC0u;
    assert(ads_init() == true);
    assert(ads_get_clock_source() == ADS_CLK_INTERNAL);
    assert(ads_get_clock_hz() == (uint32_t)USO_ADC_CLOCK_HZ);

    /* 4. START1 fails during probe -> ads_init() MUST fail and clock stays UNKNOWN (0 Hz) */
    reset_mock();
    g_mock.fail_probe_start1 = true;
    assert(ads_init() == false);
    assert(ads_get_clock_source() == ADS_CLK_UNKNOWN);
    assert(ads_get_clock_hz() == 0u);

    /* 5. DRDY timeout during probe -> ads_init() MUST fail and clock stays UNKNOWN (0 Hz) */
    reset_mock();
    g_mock.probe_drdy_ready = false;
    assert(ads_init() == false);
    assert(ads_get_clock_source() == ADS_CLK_UNKNOWN);
    assert(ads_get_clock_hz() == 0u);

    /* 6. SPI RDATA1 failure during probe -> ads_init() MUST fail and clock stays UNKNOWN (0 Hz) */
    reset_mock();
    g_mock.fail_probe_rdata1 = true;
    assert(ads_init() == false);
    assert(ads_get_clock_source() == ADS_CLK_UNKNOWN);
    assert(ads_get_clock_hz() == 0u);

    /* 7. STOP1 failure after probe -> ads_init() MUST fail and clock stays UNKNOWN (0 Hz) */
    reset_mock();
    g_mock.probe_status_byte = 0x60u;
    g_mock.fail_probe_stop1 = true;
    assert(ads_init() == false);
    assert(ads_get_clock_source() == ADS_CLK_UNKNOWN);
    assert(ads_get_clock_hz() == 0u);

    /* 8. Corrupt checksum in probe packet -> ads_init() MUST fail and NEVER latch EXTCLK */
    reset_mock();
    g_mock.probe_status_byte = 0x60u;
    g_mock.corrupt_probe_checksum = true;
    assert(ads_init() == false);
    assert(ads_get_clock_source() == ADS_CLK_UNKNOWN);
    assert(ads_get_clock_hz() == 0u);

    /* 9. Streaming ads_read_ex() with corrupt checksum must NOT overwrite confirmed internal clock */
    reset_mock();
    g_mock.probe_status_byte = 0x40u;
    assert(ads_init() == true);
    assert(ads_get_clock_source() == ADS_CLK_INTERNAL);
    g_mock.probe_status_byte = 0x60u;
    g_mock.corrupt_probe_checksum = true;
    int32_t sample = 0;
    uint8_t st = 0;
    bool ovf = false;
    assert(ads_read_ex(&sample, &st, &ovf) == ADS_CHECKSUM);
    assert(ads_get_clock_source() == ADS_CLK_INTERNAL);
    assert(ads_get_clock_hz() == (uint32_t)USO_ADC_CLOCK_HZ);

    printf("[PASS] ALL 9 ADS1262 INIT/PROBE/CLOCK MOCK TESTS PASSED!\n");
    return 0;
}
