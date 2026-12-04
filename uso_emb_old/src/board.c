#include "board.h"
#include "sim3u166.h"
#include "uso_config.h"
#include <string.h>

static volatile uint32_t g_ticks_ms = 0u;
static uint32_t g_sysclk_hz = 20000000u; /* Default reset clock = LPOSC0 20 MHz */
static bool g_pll_locked = false;
static bool g_was_soft_reset = false;

void SysTick_Handler(void)
{
    ++g_ticks_ms;
}

void PBEXT0_IRQHandler(void)
{
    app_drdy_isr();
}

__attribute__((weak)) void app_drdy_isr(void)
{
    /* Overridden in application main.c; unused in bootloader */
}

static void spin_cycles(uint32_t loops)
{
    while (loops--) {
        __NOP();
    }
}

static bool init_clock_pll_40960khz(void)
{
    /* PB0.13 = XTAL2 (external 4.096 MHz CMOS oscillator BQ1): digital CMOS input, skipped in XBAR0 */
    SI32_PBSTD_0->PB_SET       = (1u << 13);
    SI32_PBSTD_0->PBOUTMD_CLR  = (1u << 13);
    SI32_PBSTD_0->PBMDSEL_SET  = (1u << 13);
    SI32_PBSTD_0->PBSKIPEN_SET = (1u << 13);

    /* Enable EXTOSC0 in CMOS external clock input mode (OSCMD = 2) */
    SI32_EXTOSC_0->CONTROL.U32 = SI32_EXTOSC_A_CONTROL_OSCMD_CMOS_U32;
    spin_cycles(2000u);

    /* 4.096 MHz * (399+1)/(39+1) = 40.960 MHz. Start with the
     * documented nominal range. On low CAL saturation the reference
     * manual calls for restarting the DCO in the next higher range. */
    bool locked = false;
    for (unsigned range = SI32_PLL_A_CALCONFIG_RANGE_RANGE1_VALUE;
         range <= SI32_PLL_A_CALCONFIG_RANGE_RANGE2_VALUE; ++range) {
        SI32_PLL_0->CONTROL.U32 = SI32_PLL_A_CONTROL_REFSEL_EXTOSC0_U32;
        SI32_PLL_0->CALCONFIG.CAL = 0xFFFu;
        SI32_PLL_0->CALCONFIG.RANGE = range;
        SI32_PLL_0->DIVIDER.M = 39u;
        SI32_PLL_0->DIVIDER.N = 399u;
        SI32_PLL_0->CONTROL.U32 = SI32_PLL_A_CONTROL_REFSEL_EXTOSC0_U32 |
                                  (1u << SI32_PLL_A_CONTROL_LOCKTH_SHIFT) |
                                  SI32_PLL_A_CONTROL_DITHEN_MASK |
                                  SI32_PLL_A_CONTROL_OUTMD_PLL_U32;
        for (uint32_t tries = 0; tries < 200000u; ++tries) {
            if (SI32_PLL_0->CONTROL.LCKI) {
                locked = true;
                break;
            }
        }
        if (locked || !SI32_PLL_0->CONTROL.LLMTF) break;
    }
    if (!locked) {
        /* Fallback safely to internal 20 MHz LPOSC0 (e.g. missing/damaged BQ1 in bootloader) */
        SI32_PLL_0->CONTROL.U32 = SI32_PLL_A_CONTROL_OUTMD_OFF_U32;
        SI32_EXTOSC_0->CONTROL.U32 = SI32_EXTOSC_A_CONTROL_OSCMD_OFF_U32;
        return false;
    }

    /* Set Flash speed mode to MODE1 (26..53 MHz) BEFORE switching AHB to 40.96 MHz! */
    SI32_FLASHCTRL_0->CONFIG_CLR = SI32_FLASHCTRL_A_CONFIG_SPMD_MASK;
    SI32_FLASHCTRL_0->CONFIG_SET = SI32_FLASHCTRL_A_CONFIG_SPMD_MODE1_U32;
    __DSB();
    __ISB();

    /* Switch AHB = PLL0OSC / 1, APB = AHB / 1 -> 40.960 MHz */
    SI32_CLKCTRL_0->CONTROL.U32 = SI32_CLKCTRL_A_CONTROL_AHBSEL_PLL0OSC_U32 |
                                  SI32_CLKCTRL_A_CONTROL_AHBDIV_DIV1_U32 |
                                  SI32_CLKCTRL_A_CONTROL_APBDIV_DIV1_U32;
    while (SI32_CLKCTRL_0->CONTROL.OBUSYF != 0u) {
        /* Wait for clock switch completion */
    }
    return true;
}

static void init_gpio_and_xbar(void)
{
    /* Exact Uso32-2_схема.pdf pinout:
     *   PB0.0  = SPI0_SCK   (out PP, XBAR0)
     *   PB0.1  = SPI0_MISO  (in,     XBAR0)
     *   PB0.2  = SPI0_MOSI  (out PP, XBAR0)
     *   PB0.6  = ADS_SYNC   (out PP, GPIO, initially LOW)
     *   PB0.13 = XTAL2      (digital input, skipped)
     *   PB1.6  = ADS_/RESET (out PP, GPIO, initially LOW = reset held)
     *   PB1.8  = ADS_/PWDN  (out PP, GPIO, initially LOW = powered down)
     *   PB2.0  = ADS_/DRDY  (in,     GPIO + INT0.0 falling edge)
     *   PB3.0  = USART1_TX  (out PP, XBAR1 -> CP2102 RxD)
     *   PB3.1  = USART1_RX  (in,     XBAR1 <- CP2102 TxD) */

    /* PB0 */
    SI32_PBSTD_0->PBMDSEL.U32  = 0xFFFFu; /* XTAL2 remains a digital input */
    SI32_PBSTD_0->PBOUTMD.U32  = (1u << 0) | (1u << 2) | (1u << 6);
    SI32_PBSTD_0->PB_SET       = (1u << 1);
    SI32_PBSTD_0->PB_CLR       = (1u << 6);
    SI32_PBSTD_0->PBSKIPEN.U32 = 0xFFF8u; /* Only PB0.0..PB0.2 routed to XBAR0 */

    /* PB1 */
    SI32_PBSTD_1->PBMDSEL.U32  = 0xFFFFu;
    SI32_PBSTD_1->PBOUTMD.U32  = (1u << 6) | (1u << 8);
    SI32_PBSTD_1->PB_CLR       = (1u << 6) | (1u << 8);
    SI32_PBSTD_1->PBSKIPEN.U32 = 0xFFFFu; /* Skip all PB1 pins */

    /* PB2 */
    SI32_PBSTD_2->PBMDSEL.U32  = 0xFFFFu;
    SI32_PBSTD_2->PBOUTMD.U32  = 0u;
    SI32_PBSTD_2->PB_SET       = (1u << 0); /* Open-drain high = input */
    SI32_PBSTD_2->PBSKIPEN.U32 = 0xFFFFu;   /* Skip all PB2 pins so XBAR1 starts at PB3.0 */

    /* PB3 */
    SI32_PBSTD_3->PBMDSEL.U32  = 0xFFFFu;
    SI32_PBSTD_3->PBOUTMD.U32  = (1u << 0); /* PB3.0 TX push-pull */
    SI32_PBSTD_3->PB_SET       = (1u << 0) | (1u << 1);
    SI32_PBSTD_3->PBSKIPEN.U32 = 0xFFFCu;   /* Only PB3.0..PB3.1 routed to XBAR1 */

    /* Enable Crossbar 0 (SPI0) and Crossbar 1 (USART1) */
    SI32_PBCFG_0->XBAR0L.U32 = SI32_PBCFG_A_XBAR0L_SPI0EN_ENABLED_U32;
    SI32_PBCFG_0->XBAR0H.U32 = SI32_PBCFG_A_XBAR0H_XBAR0EN_ENABLED_U32;
    SI32_PBCFG_0->XBAR1.U32  = SI32_PBCFG_A_XBAR1_USART1EN_ENABLED_U32 |
                               SI32_PBCFG_A_XBAR1_XBAR1EN_ENABLED_U32;

    /* Configure INT0.0 on PB2.0 (/DRDY): falling-edge triggered, disabled until ads_start */
    SI32_PBCFG_0->CONTROL0_CLR = SI32_PBCFG_A_CONTROL0_INT0SEL_MASK |
                                 SI32_PBCFG_A_CONTROL0_INT0POL_MASK |
                                 SI32_PBCFG_A_CONTROL0_INT0MD_MASK |
                                 SI32_PBCFG_A_CONTROL0_INT0EN_MASK;
    SI32_PBCFG_0->CONTROL0_SET = SI32_PBCFG_A_CONTROL0_INT0MD_EDGE_U32; /* SEL=0 (PB2.0), POL=0 (falling) */
    NVIC_SetPriority(PBEXT0_IRQn, 1u);
    NVIC_DisableIRQ(PBEXT0_IRQn);
    NVIC_ClearPendingIRQ(PBEXT0_IRQn);
}

static void init_spi0(void)
{
    /* Reset and configure SPI0 as 3-wire Master, 8-bit, Mode 0 (CPOL=0, CPHA=0 CENTER).
     * ADS1282 max SCLK <= fCLK/2 = 2.048 MHz. Target ~1.024 MHz:
     *   fSCK = fAPB / (2 * (CLKDIV + 1)) -> CLKDIV = (fAPB / 2048000) - 1. */
    SI32_SPI_0->CONFIG.U32 = 0u;
    SI32_SPI_0->CONFIG_SET = SI32_SPI_A_CONFIG_RFIFOFL_SET_U32 |
                             SI32_SPI_A_CONFIG_TFIFOFL_SET_U32;

    uint32_t clkdiv = (g_sysclk_hz + 1024000u) / 2048000u;
    if (clkdiv > 0u) --clkdiv;
    SI32_SPI_0->CLKRATE.CLKDIV = (uint16_t)clkdiv;

    SI32_SPI_0->CONFIG.U32 = SI32_SPI_A_CONFIG_MSTEN_ENABLED_U32 |
                             SI32_SPI_A_CONFIG_CLKPOL_LOW_U32 |
                             SI32_SPI_A_CONFIG_CLKPHA_CENTER_U32 |
                             SI32_SPI_A_CONFIG_NSSMD_3_WIRE_MASTER_SLAVE_U32 |
                             (7u << SI32_SPI_A_CONFIG_DSIZE_SHIFT) | /* 8-bit frames */
                             SI32_SPI_A_CONFIG_SPIEN_ENABLED_U32;
}

void board_init(void)
{
    /* Enable APB clocks for required peripherals + misc (WDT, VMON, RSTSRC, EXTOSC) */
    SI32_CLKCTRL_0->APBCLKG0_SET = SI32_CLKCTRL_A_APBCLKG0_PLL0CEN_ENABLED_U32 |
                                   SI32_CLKCTRL_A_APBCLKG0_PB0CEN_ENABLED_U32 |
                                   SI32_CLKCTRL_A_APBCLKG0_USART1CEN_ENABLED_U32 |
                                   SI32_CLKCTRL_A_APBCLKG0_SPI0CEN_ENABLED_U32 |
                                   SI32_CLKCTRL_A_APBCLKG0_FLCTRLCEN_ENABLED_U32;
    SI32_CLKCTRL_0->APBCLKG1_SET = SI32_CLKCTRL_A_APBCLKG1_MISC0CEN_ENABLED_U32 |
                                   SI32_CLKCTRL_A_APBCLKG1_MISC1CEN_ENABLED_U32;

    /* Latch reset cause BEFORE any subsequent reset */
    uint32_t rf = SI32_RSTSRC_0->RESETFLAG.U32;
    g_was_soft_reset = ((rf & (SI32_RSTSRC_A_RESETFLAG_CORERF_MASK |
                               SI32_RSTSRC_A_RESETFLAG_SWRF_MASK)) != 0u);

    /* Ensure Watchdog is disabled */
    SI32_WDTIMER_0->WDTKEY.U32 = 0xA5u;
    SI32_WDTIMER_0->WDTKEY.U32 = 0xCCu;
    SI32_WDTIMER_0->WDTKEY.U32 = 0xA5u;
    SI32_WDTIMER_0->WDTKEY.U32 = 0xDDu;
    SI32_RSTSRC_0->RESETEN_CLR = SI32_RSTSRC_A_RESETEN_WDTREN_ENABLED_U32;

    /* Enable VDD supply monitor (MANDATORY on SiM3U1xx before Flash erase/program) */
    SI32_VMON_0->CONTROL_SET = SI32_VMON_A_CONTROL_VMONEN_ENABLED_U32;

    /* Start 4.096 MHz EXTOSC0 -> 40.960 MHz PLL0 (with 20 MHz LPOSC0 fallback) */
    if (init_clock_pll_40960khz()) {
        g_sysclk_hz = 40960000u;
        g_pll_locked = true;
    } else {
        g_sysclk_hz = 20000000u;
        g_pll_locked = false;
    }

    /* Configure SysTick for 1 ms tick */
    g_ticks_ms = 0u;
    SysTick->CTRL = 0u;
    SysTick->LOAD = (g_sysclk_hz / 1000u) - 1u;
    SysTick->VAL  = 0u;
    NVIC_SetPriority(SysTick_IRQn, 0u);
    SysTick->CTRL = SysTick_CTRL_CLKSOURCE_Msk |
                    SysTick_CTRL_TICKINT_Msk |
                    SysTick_CTRL_ENABLE_Msk;

    init_gpio_and_xbar();
    init_spi0();
    __enable_irq();
}

uint32_t board_clock_hz(void)
{
    return g_sysclk_hz;
}

bool board_pll_locked(void)
{
    return g_pll_locked;
}

uint32_t board_millis(void)
{
    return g_ticks_ms;
}

void board_delay_ms(uint32_t ms)
{
    uint32_t start = g_ticks_ms;
    while ((uint32_t)(g_ticks_ms - start) < ms) {
        __NOP();
    }
}

void board_delay_us(uint32_t us)
{
    /* Approximate calibrated busy-wait (~4 cycles/iter on Cortex-M3) */
    uint32_t iters_per_us = g_sysclk_hz / 4000000u;
    if (iters_per_us < 1u) iters_per_us = 1u;
    spin_cycles(us * iters_per_us);
}

void board_adc_pwdn(bool run)
{
    if (run) SI32_PBSTD_1->PB_SET = (1u << 8);
    else     SI32_PBSTD_1->PB_CLR = (1u << 8);
}

void board_adc_reset(bool run)
{
    if (run) SI32_PBSTD_1->PB_SET = (1u << 6);
    else     SI32_PBSTD_1->PB_CLR = (1u << 6);
}

void board_adc_sync(bool high)
{
    if (high) SI32_PBSTD_0->PB_SET = (1u << 6);
    else      SI32_PBSTD_0->PB_CLR = (1u << 6);
}

bool board_adc_drdy_low(void)
{
    return (SI32_PBSTD_2->PBPIN.U32 & (1u << 0)) == 0u;
}

void board_adc_irq(bool enabled)
{
    if (enabled) {
        NVIC_ClearPendingIRQ(PBEXT0_IRQn);
        SI32_PBCFG_0->CONTROL0_SET = SI32_PBCFG_A_CONTROL0_INT0EN_ENABLED_U32;
        NVIC_EnableIRQ(PBEXT0_IRQn);
    } else {
        NVIC_DisableIRQ(PBEXT0_IRQn);
        SI32_PBCFG_0->CONTROL0_CLR = SI32_PBCFG_A_CONTROL0_INT0EN_ENABLED_U32;
        NVIC_ClearPendingIRQ(PBEXT0_IRQn);
    }
}

bool board_spi_txrx(const uint8_t *tx, uint8_t *rx, uint32_t len)
{
    if (len == 0u) return true;

    /* Flush any stale bytes in RX FIFO */
    while (SI32_SPI_0->CONTROL.RFCNT > 0u) {
        (void)SI32_SPI_0->DATA.U8;
    }

    for (uint32_t i = 0; i < len; ++i) {
        uint8_t out_b = tx ? tx[i] : 0x00u;

        /* Wait for TX FIFO space */
        uint32_t timeout = 100000u;
        while (SI32_SPI_0->CONTROL.TFCNT >= 4u) {
            if (--timeout == 0u) return false;
        }
        SI32_SPI_0->DATA.U8 = out_b;

        /* Wait for matching RX byte */
        timeout = 100000u;
        while (SI32_SPI_0->CONTROL.RFCNT == 0u) {
            if (--timeout == 0u) return false;
        }
        uint8_t in_b = SI32_SPI_0->DATA.U8;
        if (rx) rx[i] = in_b;
    }

    /* Wait until shift register finishes final clock edge */
    uint32_t timeout = 100000u;
    while (SI32_SPI_0->CONTROL.BUSYF != 0u) {
        if (--timeout == 0u) return false;
    }
    return true;
}

void board_get_uid(uint8_t uid[12])
{
    uint32_t w[3];
    w[0] = SI32_DEVICEID_0->DEVICEID0.U32;
    w[1] = SI32_DEVICEID_0->DEVICEID1.U32;
    w[2] = SI32_DEVICEID_0->DEVICEID2.U32;
    memcpy(uid, w, 12u);
}

bool board_was_soft_reset(void)
{
    return g_was_soft_reset;
}

void board_led(bool on)
{
    /* Uso32-2_схема.pdf has no MCU-driven LED (LEDs are hardware-wired to +5V and CP2102 SUSPEND). */
    (void)on;
}

void board_deinit_for_app(void)
{
    board_adc_irq(false);
    board_adc_sync(false);
    board_adc_reset(false);
    board_adc_pwdn(false);

    /* Stop SPI0 and USART1 */
    SI32_SPI_0->CONFIG.U32 = 0u;
    SI32_USART_1->CONTROL.U32 = 0u;

    /* Switch back cleanly to internal LPOSC0 (20 MHz) & Flash SPMD=0 before app boots */
    SI32_CLKCTRL_0->CONTROL.U32 = SI32_CLKCTRL_A_CONTROL_AHBSEL_LPOSC0_U32 |
                                  SI32_CLKCTRL_A_CONTROL_AHBDIV_DIV1_U32 |
                                  SI32_CLKCTRL_A_CONTROL_APBDIV_DIV1_U32;
    while (SI32_CLKCTRL_0->CONTROL.OBUSYF != 0u) {}

    SI32_FLASHCTRL_0->CONFIG_CLR = SI32_FLASHCTRL_A_CONFIG_SPMD_MASK;
    SI32_PLL_0->CONTROL.U32 = SI32_PLL_A_CONTROL_OUTMD_OFF_U32;
    SI32_EXTOSC_0->CONTROL.U32 = SI32_EXTOSC_A_CONTROL_OSCMD_OFF_U32;

    /* Disable SysTick and all NVIC IRQs */
    __disable_irq();
    SysTick->CTRL = 0u;
    SysTick->LOAD = 0u;
    SysTick->VAL  = 0u;
    for (unsigned i = 0; i < 8u; ++i) {
        NVIC->ICER[i] = 0xFFFFFFFFu;
        NVIC->ICPR[i] = 0xFFFFFFFFu;
    }
    SCB->ICSR = SCB_ICSR_PENDSTCLR_Msk | SCB_ICSR_PENDSVCLR_Msk;
}
