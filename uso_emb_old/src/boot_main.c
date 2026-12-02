#include "board.h"
#include "boot_core.h"
#include "boot_wire.h"
#include "sim3u166.h"
#include "uart_link.h"
#include "uso_config.h"
#include <string.h>

static uint8_t rx[1024];
static volatile uint32_t head, tail;
static volatile bool overflow;
static bl_parser_t parser;
static bl_state_t  state;
static uint8_t     tx[64];
static uint16_t    tx_size;
static bl_replay_t replay;
static bool        hold, run_pending;

void app_receive(const uint8_t *p, uint32_t n)
{
    for (uint32_t i = 0; i < n; ++i) {
        uint32_t next = (head + 1u) % sizeof(rx);
        if (next == tail) {
            overflow = true;
            return;
        }
        rx[head] = p[i];
        __DMB();
        head = next;
    }
}

#if defined(__arm__) || defined(__thumb__)
__attribute__((naked, noreturn))
static void enter_app(uint32_t sp __attribute__((unused)), uint32_t pc __attribute__((unused)))
{
    __asm volatile(
        "movs r2, #0\n"
        "msr control, r2\n"
        "msr basepri, r2\n"
        "msr faultmask, r2\n"
        "msr msp, r0\n"
        "dsb\n"
        "isb\n"
        "cpsie i\n"
        "bx r1\n"
    );
}
#else
static void enter_app(uint32_t sp, uint32_t pc)
{
    (void)sp;
    (void)pc;
    for (;;) {}
}
#endif

static void launch_app(void)
{
    if (!bl_image_valid()) {
        run_pending = false;
        state.run = false;
        hold = true;
        return;
    }

    uint32_t sp = *(volatile uint32_t *)(uintptr_t)BL_APP_BASE;
    uint32_t pc = *(volatile uint32_t *)(uintptr_t)(BL_APP_BASE + 4u);

    /* Wait for CP2102 to flush the UBR1 RUN ACK frame before resetting UART */
    board_delay_ms(50u);
    uart_link_stop();
    board_deinit_for_app();

    SCB->VTOR = BL_APP_BASE;
    __DSB();
    __ISB();
    enter_app(sp, pc);
}

static void request(void)
{
    hold = true;
    tx_size = bl_dispatch(&state, &replay, parser.data, tx);
    if (state.run) run_pending = true;
}

int main(void)
{
    board_init(); /* WDT disabled, VMON0 enabled, ADS1282 held in power-down/reset */

    volatile uint32_t *mail = (volatile uint32_t *)(uintptr_t)BL_MAILBOX_ADDR;
    bool requested = board_was_soft_reset() &&
                     mail[0] == BL_REQUEST_MAGIC &&
                     mail[1] == ~BL_REQUEST_MAGIC;
    mail[0] = 0u;
    mail[1] = 0u;

    bool valid = bl_image_valid();
    hold = requested || !valid;

    uart_link_init(USO_UART_BAUD);
    uint32_t started = board_millis();

    for (;;) {
        if (overflow) {
            uint32_t mask = __get_PRIMASK();
            __disable_irq();
            overflow = false;
            tail = head;
            __set_PRIMASK(mask);
            hold = true;
            state.active = false;
            state.run = false;
            run_pending = false;
            parser.used = 0u;
            tx_size = 0u;
            replay.valid = false;
        }

        if (tx_size && uart_link_send(tx, tx_size)) {
            tx_size = 0u;
        }

        if (!tx_size && !run_pending) {
            for (unsigned budget = 0u; budget < 512u && tail != head && !tx_size; ++budget) {
                uint8_t b = rx[tail];
                __DMB();
                tail = (tail + 1u) % sizeof(rx);
                /* Respond to legacy 0xA1 INFO command inside bootloader too */
                if (!parser.used && b == 0xA1u) {
                    static const uint8_t info[] = "\xA1" __DATE__ " " __TIME__ " USO32_Boot_Old_v1.0";
                    memcpy(tx, info, sizeof(info));
                    tx_size = sizeof(info);
                    hold = true;
                } else if (bl_feed(&parser, b, board_millis())) {
                    request();
                }
            }
        }

        if (run_pending && !tx_size && uart_link_idle()) {
            launch_app();
        }
        /* Auto-boot valid application after 3 seconds if no bootloader command arrives */
        if (!hold && (uint32_t)(board_millis() - started) >= 3000u) {
            launch_app();
        }

        board_led((board_millis() / 200u) & 1u);
    }
}
