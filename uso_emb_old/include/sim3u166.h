#ifndef SIM3U166_H
#define SIM3U166_H

/* ============================================================================
 * Self-contained Silicon Labs SiM3U166 (ARM Cortex-M3) MCU & CMSIS Core Header
 *
 * Wraps the official zlib-licensed Silicon Labs SI32_*_Registers.h headers
 * vendored in vendor/si32/si32Hal/ plus standard Cortex-M3 NVIC/SCB/SysTick
 * registers and GCC intrinsics. Zero external SDK dependencies.
 * ============================================================================ */

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define __NVIC_PRIO_BITS 4u

typedef enum IRQn {
    /* Cortex-M3 Processor Exceptions */
    NonMaskableInt_IRQn   = -14,
    MemoryManagement_IRQn = -12,
    BusFault_IRQn         = -11,
    UsageFault_IRQn       = -10,
    SVCall_IRQn           = -5,
    DebugMonitor_IRQn     = -4,
    PendSV_IRQn           = -2,
    SysTick_IRQn          = -1,

    /* SiM3U1xx Peripheral Interrupts (0..53) */
    WDTIMER0_IRQn         = 0,
    PBEXT0_IRQn           = 1,
    PBEXT1_IRQn           = 2,
    RTC0ALRM_IRQn         = 3,
    DMACH0_IRQn           = 4,
    DMACH1_IRQn           = 5,
    DMACH2_IRQn           = 6,
    DMACH3_IRQn           = 7,
    DMACH4_IRQn           = 8,
    DMACH5_IRQn           = 9,
    DMACH6_IRQn           = 10,
    DMACH7_IRQn           = 11,
    DMACH8_IRQn           = 12,
    DMACH9_IRQn           = 13,
    DMACH10_IRQn          = 14,
    DMACH11_IRQn          = 15,
    DMACH12_IRQn          = 16,
    DMACH13_IRQn          = 17,
    DMACH14_IRQn          = 18,
    DMACH15_IRQn          = 19,
    TIMER0L_IRQn          = 20,
    TIMER0H_IRQn          = 21,
    TIMER1L_IRQn          = 22,
    TIMER1H_IRQn          = 23,
    EPCA0_IRQn            = 24,
    PCA0_IRQn             = 25,
    PCA1_IRQn             = 26,
    USART0_IRQn           = 27,
    USART1_IRQn           = 28,
    SPI0_IRQn             = 29,
    SPI1_IRQn             = 30,
    SPI2_IRQn             = 31,
    I2C0_IRQn             = 32,
    I2C1_IRQn             = 33,
    USB0_IRQn             = 34,
    SARADC0_IRQn          = 35,
    SARADC1_IRQn          = 36,
    CMP0_IRQn             = 37,
    CMP1_IRQn             = 38,
    CAPSENSE0_IRQn        = 39,
    I2S0RX_IRQn           = 40,
    I2S0TX_IRQn           = 41,
    AES0_IRQn             = 42,
    VDDLOW_IRQn           = 43,
    RTC0FAIL_IRQn         = 44,
    PMATCH_IRQn           = 45,
    UART0_IRQn            = 46,
    UART1_IRQn            = 47,
    IDAC0_IRQn            = 48,
    IDAC1_IRQn            = 49,
    LPTIMER0_IRQn         = 50,
    PLL0_IRQn             = 51,
    VBUSINVALID_IRQn      = 52,
    VREG0LOW_IRQn         = 53
} IRQn_Type;

/* ----------------------------------------------------------------------------
 * Standard ARM Cortex-M3 Core Registers (SCB, SysTick, NVIC)
 * ---------------------------------------------------------------------------- */
typedef struct {
    volatile uint32_t CPUID;
    volatile uint32_t ICSR;
    volatile uint32_t VTOR;
    volatile uint32_t AIRCR;
    volatile uint32_t SCR;
    volatile uint32_t CCR;
    volatile uint8_t  SHP[12];
    volatile uint32_t SHCSR;
    volatile uint32_t CFSR;
    volatile uint32_t HFSR;
    volatile uint32_t DFSR;
    volatile uint32_t MMFAR;
    volatile uint32_t BFAR;
    volatile uint32_t AFSR;
} CM3_SCB_Type;

typedef struct {
    volatile uint32_t CTRL;
    volatile uint32_t LOAD;
    volatile uint32_t VAL;
    volatile uint32_t CALIB;
} CM3_SysTick_Type;

typedef struct {
    volatile uint32_t ISER[8];
    uint32_t          RESERVED0[24];
    volatile uint32_t ICER[8];
    uint32_t          RESERVED1[24];
    volatile uint32_t ISPR[8];
    uint32_t          RESERVED2[24];
    volatile uint32_t ICPR[8];
    uint32_t          RESERVED3[24];
    volatile uint32_t IABR[8];
    uint32_t          RESERVED4[56];
    volatile uint8_t  IP[240];
} CM3_NVIC_Type;

#define SCS_BASE       0xE000E000u
#define SysTick_BASE   (SCS_BASE + 0x0010u)
#define NVIC_BASE      (SCS_BASE + 0x0100u)
#define SCB_BASE       (SCS_BASE + 0x0D00u)

#define SCB            ((CM3_SCB_Type *)SCB_BASE)
#define SysTick        ((CM3_SysTick_Type *)SysTick_BASE)
#define NVIC           ((CM3_NVIC_Type *)NVIC_BASE)

#define SCB_ICSR_PENDSTCLR_Msk  (1u << 25)
#define SCB_ICSR_PENDSVCLR_Msk  (1u << 27)
#define SCB_AIRCR_VECTKEY_Pos   16u
#define SCB_AIRCR_PRIGROUP_Msk  (7u << 8)
#define SCB_AIRCR_SYSRESETREQ_Msk (1u << 2)

#define SysTick_CTRL_CLKSOURCE_Msk (1u << 2)
#define SysTick_CTRL_TICKINT_Msk   (1u << 1)
#define SysTick_CTRL_ENABLE_Msk    (1u << 0)

#if defined(__arm__) || defined(__thumb__)
static inline void __disable_irq(void) { __asm volatile("cpsid i" ::: "memory"); }
static inline void __enable_irq(void)  { __asm volatile("cpsie i" ::: "memory"); }
static inline void __DSB(void)         { __asm volatile("dsb 0xF" ::: "memory"); }
static inline void __ISB(void)         { __asm volatile("isb 0xF" ::: "memory"); }
static inline void __DMB(void)         { __asm volatile("dmb 0xF" ::: "memory"); }
static inline void __NOP(void)         { __asm volatile("nop"); }

static inline uint32_t __get_PRIMASK(void)
{
    uint32_t result;
    __asm volatile("mrs %0, primask" : "=r"(result));
    return result;
}

static inline void __set_PRIMASK(uint32_t priMask)
{
    __asm volatile("msr primask, %0" :: "r"(priMask) : "memory");
}

static inline void NVIC_EnableIRQ(IRQn_Type irqn)
{
    if ((int32_t)irqn >= 0) {
        NVIC->ISER[((uint32_t)irqn) >> 5] = (1u << (((uint32_t)irqn) & 0x1Fu));
    }
}

static inline void NVIC_DisableIRQ(IRQn_Type irqn)
{
    if ((int32_t)irqn >= 0) {
        NVIC->ICER[((uint32_t)irqn) >> 5] = (1u << (((uint32_t)irqn) & 0x1Fu));
        __DSB();
        __ISB();
    }
}

static inline void NVIC_ClearPendingIRQ(IRQn_Type irqn)
{
    if ((int32_t)irqn >= 0) {
        NVIC->ICPR[((uint32_t)irqn) >> 5] = (1u << (((uint32_t)irqn) & 0x1Fu));
    }
}

static inline void NVIC_SetPriority(IRQn_Type irqn, uint32_t priority)
{
    if ((int32_t)irqn < 0) {
        SCB->SHP[(((uint32_t)irqn) & 0xFu) - 4u] = (uint8_t)((priority << (8u - __NVIC_PRIO_BITS)) & 0xFFu);
    } else {
        NVIC->IP[(uint32_t)irqn] = (uint8_t)((priority << (8u - __NVIC_PRIO_BITS)) & 0xFFu);
    }
}

__attribute__((noreturn)) static inline void NVIC_SystemReset(void)
{
    __DSB();
    SCB->AIRCR = (0x5FAu << SCB_AIRCR_VECTKEY_Pos) |
                 (SCB->AIRCR & SCB_AIRCR_PRIGROUP_Msk) |
                 SCB_AIRCR_SYSRESETREQ_Msk;
    __DSB();
    for (;;) { __NOP(); }
}
#else
/* Host syntax-check / unit-test stubs */
static inline void __disable_irq(void) {}
static inline void __enable_irq(void) {}
static inline void __DSB(void) {}
static inline void __ISB(void) {}
static inline void __DMB(void) {}
static inline void __NOP(void) {}
static inline uint32_t __get_PRIMASK(void) { return 0u; }
static inline void __set_PRIMASK(uint32_t priMask) { (void)priMask; }
static inline void NVIC_EnableIRQ(IRQn_Type irqn) { (void)irqn; }
static inline void NVIC_DisableIRQ(IRQn_Type irqn) { (void)irqn; }
static inline void NVIC_ClearPendingIRQ(IRQn_Type irqn) { (void)irqn; }
static inline void NVIC_SetPriority(IRQn_Type irqn, uint32_t priority) { (void)irqn; (void)priority; }
static inline void NVIC_SystemReset(void) { for (;;) {} }
#endif

/* ----------------------------------------------------------------------------
 * Official Silicon Labs SiM3U1xx Peripheral Register Definitions
 * ---------------------------------------------------------------------------- */
#include "SI32_EXTOSC_A_Registers.h"
#include "SI32_FLASHCTRL_A_Registers.h"
#include "SI32_PLL_A_Registers.h"
#include "SI32_SPI_A_Registers.h"
#include "SI32_USART_A_Registers.h"
#include "SI32_VMON_A_Registers.h"
#include "SI32_WDTIMER_A_Registers.h"

#include "SI32_SIM3U1XX_CLKCTRL_A_Registers.h"
#include "SI32_SIM3U1XX_DEVICEID_A_Registers.h"
#include "SI32_SIM3U1XX_PBCFG_A_Registers.h"
#include "SI32_SIM3U1XX_PBSTD_A_Registers.h"
#include "SI32_SIM3U1XX_RSTSRC_A_Registers.h"

/* Verified SiM3U166 peripheral instance base addresses (from official sim3u1xx.h) */
#define SI32_USART_0      ((SI32_USART_A_Type *)     0x40000000u)
#define SI32_USART_1      ((SI32_USART_A_Type *)     0x40001000u)
#define SI32_SPI_0        ((SI32_SPI_A_Type *)       0x40004000u)
#define SI32_PBCFG_0      ((SI32_PBCFG_A_Type *)     0x4002A000u)
#define SI32_PBSTD_0      ((SI32_PBSTD_A_Type *)     0x4002A0A0u)
#define SI32_PBSTD_1      ((SI32_PBSTD_A_Type *)     0x4002A140u)
#define SI32_PBSTD_2      ((SI32_PBSTD_A_Type *)     0x4002A1E0u)
#define SI32_PBSTD_3      ((SI32_PBSTD_A_Type *)     0x4002A320u)
#define SI32_CLKCTRL_0    ((SI32_CLKCTRL_A_Type *)   0x4002D000u)
#define SI32_RSTSRC_0     ((SI32_RSTSRC_A_Type *)    0x4002D060u)
#define SI32_FLASHCTRL_0  ((SI32_FLASHCTRL_A_Type *) 0x4002E000u)
#define SI32_VMON_0       ((SI32_VMON_A_Type *)      0x4002F000u)
#define SI32_WDTIMER_0    ((SI32_WDTIMER_A_Type *)   0x40030000u)
#define SI32_PLL_0        ((SI32_PLL_A_Type *)       0x4003B000u)
#define SI32_EXTOSC_0     ((SI32_EXTOSC_A_Type *)    0x4003C000u)
#define SI32_DEVICEID_0   ((SI32_DEVICEID_A_Type *)  0x400490C0u)

#ifdef __cplusplus
}
#endif

#endif /* SIM3U166_H */
