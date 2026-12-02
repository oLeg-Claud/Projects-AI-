#ifndef UART_LINK_H
#define UART_LINK_H

#include <stdbool.h>
#include <stdint.h>

/* CP2102 UART link over SiM3U166 USART1 (PB3.0 = MCU TX -> CP2102 RxD, PB3.1 = MCU RX <- CP2102 TxD).
 * Configured for 57600 8N1 for 100% compatibility with legacy PROWODKA and ProvodkaNG. */
void uart_link_init(uint32_t baud);
void uart_link_stop(void);

/* Non-blocking frame enqueue into UART TX buffer. Returns false if insufficient room. */
bool uart_link_send(const uint8_t *data, uint16_t len);

/* True when both software TX ring buffer and USART1 hardware shift register are completely empty. */
bool uart_link_idle(void);

/* Implemented by application (main.c) or bootloader (boot_main.c) — called from USART1 ISR. */
void app_receive(const uint8_t *data, uint32_t len);

#endif /* UART_LINK_H */
