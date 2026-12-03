#ifndef USO_CONFIG_H
#define USO_CONFIG_H

/* Classic Provodka treats zero as an unidentified device. Override per unit via -DUSO_DEVICE_NUMBER=N. */
#ifndef USO_DEVICE_NUMBER
#define USO_DEVICE_NUMBER 1u
#endif
#if USO_DEVICE_NUMBER < 1 || USO_DEVICE_NUMBER > 255
#error "USO_DEVICE_NUMBER must be in the range 1..255"
#endif

/* Firmware version reported in V2 RSP_HELLO */
#define USO_FW_MAJOR 2u
#define USO_FW_MINOR 1u
#define USO_FW_PATCH 0u

/* External CMOS oscillator BQ1 (C3391) = 4.096 MHz feeding both SiM3U166 XTAL2 and ADS1282 CLK. */
#ifndef USO_ADC_CLOCK_HZ
#define USO_ADC_CLOCK_HZ 4096000u
#endif

/* Legacy PROWODKA sample rate for ADS1282 (DR=000 @ fCLK=4.096 MHz -> 250.0 SPS). */
#define USO_SAMPLE_RATE_HZ 250u

/* CP2102 UART bridge baud rate (100% legacy PROWODKA compatible: 57600 8N1). */
#define USO_UART_BAUD 57600u

/* Maximum safe UART payload throughput at 57600 8N1 (5760 B/s wire ceiling -> 4800 B/s budget ~83%). */
#define USO_UART_MAX_WIRE_BPS 4800u

/* Protocol & acquisition timeouts */
#define USO_COMMAND_TIMEOUT_MS 100u
#define USO_V2_TIMEOUT_MS      250u
#define USO_ADC_TIMEOUT_MS     250u
/* ADS1282 FIR settling after SYNC: 62.98046875 / fDATA + 468 / fCLK.
 * At the slowest hardware rate (250 SPS), first DRDY takes ~252.04 ms.
 * Allow startup margin; restore the normal watchdog after the first sample. */
#define USO_ADC_STARTUP_TIMEOUT_MS 400u

/* Legacy first-order DC blocker cutoff (0.1 Hz @ 250 Hz) */
#define USO_HP_CUTOFF_HZ 0.1

/* Ring buffer capacities (sized cleanly for 32 KB SiM3U166 SRAM) */
#define USO_RX_CAPACITY 256u
#define USO_TX_FRAMES   64u

#endif /* USO_CONFIG_H */
