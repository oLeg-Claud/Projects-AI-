/* Silicon Labs SiM3U166 (Cortex-M3) Startup & Full 70-Entry Vector Table */
#include "sim3u166.h"
#include <stdint.h>

extern uint32_t _estack;
extern uint32_t _sidata;
extern uint32_t _sdata;
extern uint32_t _edata;
extern uint32_t _sbss;
extern uint32_t _ebss;

extern int main(void);

void Reset_Handler(void);
void Default_Handler(void);

#define WEAK_ALIAS __attribute__((weak, alias("Default_Handler")))

void NMI_Handler(void)         WEAK_ALIAS;
void HardFault_Handler(void)   WEAK_ALIAS;
void MemManage_Handler(void)   WEAK_ALIAS;
void BusFault_Handler(void)    WEAK_ALIAS;
void UsageFault_Handler(void)  WEAK_ALIAS;
void SVC_Handler(void)         WEAK_ALIAS;
void DebugMon_Handler(void)    WEAK_ALIAS;
void PendSV_Handler(void)      WEAK_ALIAS;
void SysTick_Handler(void)     WEAK_ALIAS;

void WDTIMER0_IRQHandler(void)    WEAK_ALIAS;
void PBEXT0_IRQHandler(void)      WEAK_ALIAS;
void PBEXT1_IRQHandler(void)      WEAK_ALIAS;
void RTC0ALRM_IRQHandler(void)    WEAK_ALIAS;
void DMACH0_IRQHandler(void)      WEAK_ALIAS;
void DMACH1_IRQHandler(void)      WEAK_ALIAS;
void DMACH2_IRQHandler(void)      WEAK_ALIAS;
void DMACH3_IRQHandler(void)      WEAK_ALIAS;
void DMACH4_IRQHandler(void)      WEAK_ALIAS;
void DMACH5_IRQHandler(void)      WEAK_ALIAS;
void DMACH6_IRQHandler(void)      WEAK_ALIAS;
void DMACH7_IRQHandler(void)      WEAK_ALIAS;
void DMACH8_IRQHandler(void)      WEAK_ALIAS;
void DMACH9_IRQHandler(void)      WEAK_ALIAS;
void DMACH10_IRQHandler(void)     WEAK_ALIAS;
void DMACH11_IRQHandler(void)     WEAK_ALIAS;
void DMACH12_IRQHandler(void)     WEAK_ALIAS;
void DMACH13_IRQHandler(void)     WEAK_ALIAS;
void DMACH14_IRQHandler(void)     WEAK_ALIAS;
void DMACH15_IRQHandler(void)     WEAK_ALIAS;
void TIMER0L_IRQHandler(void)     WEAK_ALIAS;
void TIMER0H_IRQHandler(void)     WEAK_ALIAS;
void TIMER1L_IRQHandler(void)     WEAK_ALIAS;
void TIMER1H_IRQHandler(void)     WEAK_ALIAS;
void EPCA0_IRQHandler(void)       WEAK_ALIAS;
void PCA0_IRQHandler(void)        WEAK_ALIAS;
void PCA1_IRQHandler(void)        WEAK_ALIAS;
void USART0_IRQHandler(void)      WEAK_ALIAS;
void USART1_IRQHandler(void)      WEAK_ALIAS;
void SPI0_IRQHandler(void)        WEAK_ALIAS;
void SPI1_IRQHandler(void)        WEAK_ALIAS;
void SPI2_IRQHandler(void)        WEAK_ALIAS;
void I2C0_IRQHandler(void)        WEAK_ALIAS;
void I2C1_IRQHandler(void)        WEAK_ALIAS;
void USB0_IRQHandler(void)        WEAK_ALIAS;
void SARADC0_IRQHandler(void)     WEAK_ALIAS;
void SARADC1_IRQHandler(void)     WEAK_ALIAS;
void CMP0_IRQHandler(void)        WEAK_ALIAS;
void CMP1_IRQHandler(void)        WEAK_ALIAS;
void CAPSENSE0_IRQHandler(void)   WEAK_ALIAS;
void I2S0RX_IRQHandler(void)      WEAK_ALIAS;
void I2S0TX_IRQHandler(void)      WEAK_ALIAS;
void AES0_IRQHandler(void)        WEAK_ALIAS;
void VDDLOW_IRQHandler(void)      WEAK_ALIAS;
void RTC0FAIL_IRQHandler(void)    WEAK_ALIAS;
void PMATCH_IRQHandler(void)      WEAK_ALIAS;
void UART0_IRQHandler(void)       WEAK_ALIAS;
void UART1_IRQHandler(void)       WEAK_ALIAS;
void IDAC0_IRQHandler(void)       WEAK_ALIAS;
void IDAC1_IRQHandler(void)       WEAK_ALIAS;
void LPTIMER0_IRQHandler(void)    WEAK_ALIAS;
void PLL0_IRQHandler(void)        WEAK_ALIAS;
void VBUSINVALID_IRQHandler(void) WEAK_ALIAS;
void VREG0LOW_IRQHandler(void)    WEAK_ALIAS;

typedef void (*isr_fn_t)(void);

__attribute__((section(".isr_vector"), used))
const isr_fn_t g_pfnVectors[70] = {
    (isr_fn_t)(uintptr_t)&_estack,
    Reset_Handler,
    NMI_Handler,
    HardFault_Handler,
    MemManage_Handler,
    BusFault_Handler,
    UsageFault_Handler,
    0, 0, 0, 0,
    SVC_Handler,
    DebugMon_Handler,
    0,
    PendSV_Handler,
    SysTick_Handler,

    /* 54 SiM3U1xx IRQs (0..53) matching sim3u1xx.h */
    WDTIMER0_IRQHandler,
    PBEXT0_IRQHandler,
    PBEXT1_IRQHandler,
    RTC0ALRM_IRQHandler,
    DMACH0_IRQHandler,
    DMACH1_IRQHandler,
    DMACH2_IRQHandler,
    DMACH3_IRQHandler,
    DMACH4_IRQHandler,
    DMACH5_IRQHandler,
    DMACH6_IRQHandler,
    DMACH7_IRQHandler,
    DMACH8_IRQHandler,
    DMACH9_IRQHandler,
    DMACH10_IRQHandler,
    DMACH11_IRQHandler,
    DMACH12_IRQHandler,
    DMACH13_IRQHandler,
    DMACH14_IRQHandler,
    DMACH15_IRQHandler,
    TIMER0L_IRQHandler,
    TIMER0H_IRQHandler,
    TIMER1L_IRQHandler,
    TIMER1H_IRQHandler,
    EPCA0_IRQHandler,
    PCA0_IRQHandler,
    PCA1_IRQHandler,
    USART0_IRQHandler,
    USART1_IRQHandler,
    SPI0_IRQHandler,
    SPI1_IRQHandler,
    SPI2_IRQHandler,
    I2C0_IRQHandler,
    I2C1_IRQHandler,
    USB0_IRQHandler,
    SARADC0_IRQHandler,
    SARADC1_IRQHandler,
    CMP0_IRQHandler,
    CMP1_IRQHandler,
    CAPSENSE0_IRQHandler,
    I2S0RX_IRQHandler,
    I2S0TX_IRQHandler,
    AES0_IRQHandler,
    VDDLOW_IRQHandler,
    RTC0FAIL_IRQHandler,
    PMATCH_IRQHandler,
    UART0_IRQHandler,
    UART1_IRQHandler,
    IDAC0_IRQHandler,
    IDAC1_IRQHandler,
    LPTIMER0_IRQHandler,
    PLL0_IRQHandler,
    VBUSINVALID_IRQHandler,
    VREG0LOW_IRQHandler
};

void Reset_Handler(void)
{
    /* Disable Watchdog IMMEDIATELY before RAM init so a slow startup never trips WDT! */
    SI32_CLKCTRL_0->APBCLKG1_SET = SI32_CLKCTRL_A_APBCLKG1_MISC0CEN_ENABLED_U32 |
                                   SI32_CLKCTRL_A_APBCLKG1_MISC1CEN_ENABLED_U32;
    SI32_WDTIMER_0->WDTKEY.U32 = 0xA5u;
    SI32_WDTIMER_0->WDTKEY.U32 = 0xCCu; /* reset */
    SI32_WDTIMER_0->WDTKEY.U32 = 0xA5u;
    SI32_WDTIMER_0->WDTKEY.U32 = 0xDDu; /* disable */
    SI32_RSTSRC_0->RESETEN_CLR = SI32_RSTSRC_A_RESETEN_WDTREN_ENABLED_U32;

    /* Copy .data + .ramfunc from Flash to SRAM */
    uint32_t *src = &_sidata;
    uint32_t *dst = &_sdata;
    while (dst < &_edata) {
        *dst++ = *src++;
    }

    /* Zero .bss */
    dst = &_sbss;
    while (dst < &_ebss) {
        *dst++ = 0u;
    }

    /* Point SCB->VTOR to this image's vector table (0x00000000 in boot, 0x00004000 in app) */
    SCB->VTOR = (uint32_t)(uintptr_t)g_pfnVectors;
    __DSB();
    __ISB();

    (void)main();
    for (;;) {
        __NOP();
    }
}

void Default_Handler(void)
{
    for (;;) {
        __NOP();
    }
}
