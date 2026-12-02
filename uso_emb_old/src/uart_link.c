#include "uart_link.h"
#include "board.h"
#include "sim3u166.h"
#include <string.h>

/* 512-byte interrupt-driven TX ring buffer (power of 2 for cheap masking).
 * Respects the Silicon Labs Si32 USART TX FIFO erratum (Zephyr uart_si32_usart.c):
 * feed one byte at a time via TCPTI (TX Complete) only when TCNT == 0 && !TBUSYF. */
#define UART_TX_BUF_SIZE 512u
#define UART_TX_BUF_MASK (UART_TX_BUF_SIZE - 1u)

static uint8_t tx_buf[UART_TX_BUF_SIZE];
static volatile uint16_t tx_head = 0u;
static volatile uint16_t tx_tail = 0u;
static volatile bool tx_active = false;

static void uart_kick_tx_locked(void)
{
    if (tx_tail == tx_head) {
        tx_active = false;
        SI32_USART_1->CONTROL_CLR = SI32_USART_A_CONTROL_TCPTIEN_ENABLED_U32;
        return;
    }
    if (SI32_USART_1->FIFOCN.TCNT == 0u && SI32_USART_1->CONTROL.TBUSYF == 0u) {
        uint8_t b = tx_buf[tx_tail];
        tx_tail = (uint16_t)((tx_tail + 1u) & UART_TX_BUF_MASK);
        tx_active = true;
        SI32_USART_1->CONTROL_CLR = SI32_USART_A_CONTROL_TCPTI_MASK;
        SI32_USART_1->DATA.U8 = b;
        SI32_USART_1->CONTROL_SET = SI32_USART_A_CONTROL_TCPTIEN_ENABLED_U32;
    }
}

void USART1_IRQHandler(void)
{
    /* Drain RX FIFO completely */
    uint8_t rx_chunk[8];
    uint32_t rx_n = 0u;

    /* Clear any framing/parity/overrun errors so receiver never stalls */
    if (SI32_USART_1->CONTROL.U32 & (SI32_USART_A_CONTROL_RFRMERI_MASK |
                                     SI32_USART_A_CONTROL_RPARERI_MASK |
                                     SI32_USART_A_CONTROL_ROREI_MASK)) {
        SI32_USART_1->CONTROL_CLR = SI32_USART_A_CONTROL_RFRMERI_MASK |
                                    SI32_USART_A_CONTROL_RPARERI_MASK |
                                    SI32_USART_A_CONTROL_ROREI_MASK;
    }

    while (SI32_USART_1->FIFOCN.RCNT > 0u && rx_n < sizeof(rx_chunk)) {
        rx_chunk[rx_n++] = SI32_USART_1->DATA.U8;
    }
    if (rx_n > 0u) {
        app_receive(rx_chunk, rx_n);
    }

    /* Handle TX complete -> shift next byte from ring buffer */
    if (SI32_USART_1->CONTROL.TCPTI != 0u) {
        SI32_USART_1->CONTROL_CLR = SI32_USART_A_CONTROL_TCPTI_MASK;
        uart_kick_tx_locked();
    }
}

void uart_link_init(uint32_t baud)
{
    if (baud == 0u) baud = 57600u;

    NVIC_DisableIRQ(USART1_IRQn);
    SI32_USART_1->CONTROL.U32 = 0u;

    tx_head = 0u;
    tx_tail = 0u;
    tx_active = false;

    /* SiM3U1xx USART baud formula (verified against Zephyr uart_si32_usart.c):
     *   BAUD = round(fAPB / (2 * baud)) - 1
     *   At fAPB = 40.960 MHz, baud = 57600 -> BAUD = 355 (57528 baud, -0.12% error)
     *   At fAPB = 20.000 MHz, baud = 57600 -> BAUD = 173 (57471 baud, -0.22% error) */
    uint32_t apb_hz = board_clock_hz();
    uint32_t baud_div = (apb_hz + baud) / (2u * baud);
    if (baud_div > 0u) --baud_div;
    if (baud_div > 0xFFFFu) baud_div = 0xFFFFu;

    SI32_USART_1->BAUDRATE.RBAUD = (uint16_t)baud_div;
    SI32_USART_1->BAUDRATE.TBAUD = (uint16_t)baud_div;

    /* 8N1 async full-duplex, no hardware flow control */
    SI32_USART_1->MODE.U32   = SI32_USART_A_MODE_DUPLEXMD_FULL_DUPLEX_U32;
    SI32_USART_1->FLOWCN.U32 = 0u;
    SI32_USART_1->CONFIG.U32 = SI32_USART_A_CONFIG_RSTRTEN_ENABLED_U32 |
                               SI32_USART_A_CONFIG_RSTPEN_ENABLED_U32 |
                               SI32_USART_A_CONFIG_RSTPMD_1_STOP_U32 |
                               SI32_USART_A_CONFIG_RDATLN_8_BITS_U32 |
                               SI32_USART_A_CONFIG_TSTRTEN_ENABLED_U32 |
                               SI32_USART_A_CONFIG_TSTPEN_ENABLED_U32 |
                               SI32_USART_A_CONFIG_TSTPMD_1_STOP_U32 |
                               SI32_USART_A_CONFIG_TDATLN_8_BITS_U32;

    /* Flush FIFOs and trigger RX IRQ on >= 1 byte */
    SI32_USART_1->FIFOCN.U32 = SI32_USART_A_FIFOCN_RFTH_ONE_U32 |
                               SI32_USART_A_FIFOCN_TFTH_ONE_U32 |
                               SI32_USART_A_FIFOCN_RFIFOFL_SET_U32 |
                               SI32_USART_A_FIFOCN_TFIFOFL_SET_U32;

    /* Enable RX + TX and RX data request interrupt */
    SI32_USART_1->CONTROL.U32 = SI32_USART_A_CONTROL_REN_ENABLED_U32 |
                                SI32_USART_A_CONTROL_TEN_ENABLED_U32 |
                                SI32_USART_A_CONTROL_RDREQIEN_ENABLED_U32;

    NVIC_SetPriority(USART1_IRQn, 2u);
    NVIC_ClearPendingIRQ(USART1_IRQn);
    NVIC_EnableIRQ(USART1_IRQn);
}

void uart_link_stop(void)
{
    NVIC_DisableIRQ(USART1_IRQn);
    SI32_USART_1->CONTROL.U32 = 0u;
    NVIC_ClearPendingIRQ(USART1_IRQn);
    tx_head = tx_tail = 0u;
    tx_active = false;
}

bool uart_link_send(const uint8_t *data, uint16_t len)
{
    if (!data || len == 0u) return true;
    if (len >= UART_TX_BUF_SIZE) return false;

    uint32_t mask = __get_PRIMASK();
    __disable_irq();

    uint16_t used = (uint16_t)((tx_head - tx_tail) & UART_TX_BUF_MASK);
    uint16_t free_space = (uint16_t)((UART_TX_BUF_SIZE - 1u) - used);
    if (len > free_space) {
        __set_PRIMASK(mask);
        return false;
    }

    for (uint16_t i = 0; i < len; ++i) {
        tx_buf[tx_head] = data[i];
        tx_head = (uint16_t)((tx_head + 1u) & UART_TX_BUF_MASK);
    }

    if (!tx_active) {
        uart_kick_tx_locked();
    }

    __set_PRIMASK(mask);
    return true;
}

bool uart_link_idle(void)
{
    return (tx_tail == tx_head) &&
           !tx_active &&
           (SI32_USART_1->FIFOCN.TCNT == 0u) &&
           (SI32_USART_1->CONTROL.TBUSYF == 0u);
}
