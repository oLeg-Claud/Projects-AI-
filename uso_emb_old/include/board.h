#ifndef BOARD_H
#define BOARD_H

#include <stdbool.h>
#include <stdint.h>

/* Initialize clocks (EXTOSC0 4.096 MHz -> PLL0 40.96 MHz, or LPOSC0 20 MHz fallback),
 * disable WDT, enable VMON0, configure SysTick (1 ms), XBAR0 (SPI0), XBAR1 (USART1),
 * ADS1282 control GPIOs (held safely in reset/standby initially), and INT0.0 (/DRDY). */
void board_init(void);

/* Active AHB/APB clock frequency in Hz (40960000 when PLL locked, 20000000 on LPOSC0 fallback). */
uint32_t board_clock_hz(void);
bool board_pll_locked(void);

/* 1 ms monotonic tick and busy-wait delays */
uint32_t board_millis(void);
void board_delay_ms(uint32_t ms);
void board_delay_us(uint32_t us);

/* ADS1282 hardware control pins (exact Uso32-2_схема.pdf mapping):
 *   PB1.8 (pin 30) = /PWDN   (active-low: high = powered on, low = power-down)
 *   PB1.6 (pin 32) = /RESET  (active-low: high = normal, low = reset)
 *   PB0.6 (pin 51) = SYNC    (active-high: high = run/sync, low = stop/sync pulse)
 *   PB2.0 (pin 20) = /DRDY   (input, falling-edge INT0.0 -> PBEXT0_IRQn) */
void board_adc_pwdn(bool run);
void board_adc_reset(bool run);
void board_adc_sync(bool high);
bool board_adc_drdy_low(void);
void board_adc_irq(bool enabled);

/* SPI0 full-duplex transfer (Mode 0: CPOL=0, CPHA=0, 1.024 MHz @ 40.96 MHz APB) */
bool board_spi_txrx(const uint8_t *tx, uint8_t *rx, uint32_t len);

/* Read 96-bit device UID from SI32_DEVICEID_0 (12 bytes) */
void board_get_uid(uint8_t uid[12]);

/* True if the last reset was a Cortex-M3 software reset (SYSRESETREQ / CORERF / SWRF) */
bool board_was_soft_reset(void);

/* Optional status LED hook (Uso32-2 has no MCU-driven LED; clean no-op) */
void board_led(bool on);

/* Reset all configured peripherals & SysTick prior to bootloader -> app handoff */
void board_deinit_for_app(void);

/* Callback invoked from PBEXT0_IRQHandler on /DRDY falling edge (implemented in main.c) */
void app_drdy_isr(void);

#endif /* BOARD_H */
