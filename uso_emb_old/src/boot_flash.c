#include "boot_core.h"
#include "sim3u166.h"
#include <string.h>

/* ============================================================================
 * Silicon Labs SiM3U166 Internal Flash Driver (1 KB pages, 16-bit half-word writes)
 *
 * Verified against OpenOCD src/flash/nor/sim3x.c and Silicon Labs SI32_FLASHCTRL_A:
 *   - VMON0 MUST be enabled prior to any Flash erase or write.
 *   - Page size = 1024 bytes (0x400).
 *   - Erase: CONFIG.ERASEEN = 1, WRADDR = page_addr, KEY = 0xA5, KEY = 0xF1, WRDATA = 0.
 *   - Write: CONFIG.ERASEEN = 0, 16-bit half-word writes (WRADDR += 2),
 *            KEY = 0xA5, KEY = 0xF1, WRDATA = halfword.
 *   - CRITICAL PROTECTION:
 *       NEVER allows erase/write below BL_APP_BASE (0x00004000, bootloader)
 *       or at/above BL_LOCK_PAGE_BASE (0x0003FC00, Flash Lock Word page!).
 *   - Erase & write loops execute from SRAM (.ramfunc) with IRQs masked.
 * ============================================================================ */

static bool range_writable(uint32_t addr, uint32_t n)
{
    if (n == 0u) return false;
    if (addr < BL_APP_BASE) return false;
    if (addr >= BL_LOCK_PAGE_BASE) return false;
    if (n > (BL_LOCK_PAGE_BASE - addr)) return false;
    return true;
}

static bool range_readable(uint32_t addr, uint32_t n)
{
    if (n == 0u) return false;
    if (addr >= BL_LOCK_PAGE_BASE) return false;
    if (n > (BL_LOCK_PAGE_BASE - addr)) return false;
    return true;
}

__attribute__((section(".ramfunc"), noinline))
static void flash_erase_page_ram(uint32_t page_addr)
{
    while (SI32_FLASHCTRL_0->CONFIG.BUSYF != 0u) {}

    SI32_FLASHCTRL_0->CONFIG_SET = SI32_FLASHCTRL_A_CONFIG_ERASEEN_ENABLED_U32;
    SI32_FLASHCTRL_0->WRADDR.U32 = page_addr;
    SI32_FLASHCTRL_0->KEY.U32    = 0xA5u;
    SI32_FLASHCTRL_0->KEY.U32    = 0xF1u;
    SI32_FLASHCTRL_0->WRDATA.U32 = 0u;

    while (SI32_FLASHCTRL_0->CONFIG.BUSYF != 0u) {}
    SI32_FLASHCTRL_0->CONFIG_CLR = SI32_FLASHCTRL_A_CONFIG_ERASEEN_ENABLED_U32;
    __DSB();
    __ISB();
}

__attribute__((section(".ramfunc"), noinline))
static void flash_write_halfword_ram(uint32_t addr, uint16_t hw)
{
    while (SI32_FLASHCTRL_0->CONFIG.BUSYF != 0u) {}

    SI32_FLASHCTRL_0->CONFIG_CLR = SI32_FLASHCTRL_A_CONFIG_ERASEEN_ENABLED_U32 |
                                   SI32_FLASHCTRL_A_CONFIG_SQWEN_ENABLED_U32;
    SI32_FLASHCTRL_0->WRADDR.U32 = addr;
    SI32_FLASHCTRL_0->KEY.U32    = 0xA5u;
    SI32_FLASHCTRL_0->KEY.U32    = 0xF1u;
    SI32_FLASHCTRL_0->WRDATA.U32 = (uint32_t)hw;

    while (SI32_FLASHCTRL_0->CONFIG.BUSYF != 0u) {}
    __DSB();
    __ISB();
}

bool bl_port_read(uint32_t addr, uint8_t *data, uint32_t n)
{
    if (!data || !range_readable(addr, n)) return false;
    memcpy(data, (const void *)(uintptr_t)addr, n);
    return true;
}

bool bl_port_erase(uint32_t addr, uint32_t n)
{
    if (!range_writable(addr, n)) return false;
    if ((addr % BL_PAGE_SIZE) != 0u || (n % BL_PAGE_SIZE) != 0u) return false;

    /* Ensure VDD supply monitor is enabled before erasing Flash */
    SI32_VMON_0->CONTROL_SET = SI32_VMON_A_CONTROL_VMONEN_ENABLED_U32;

    uint32_t mask = __get_PRIMASK();
    __disable_irq();
    for (uint32_t off = 0u; off < n; off += BL_PAGE_SIZE) {
        flash_erase_page_ram(addr + off);
    }
    __set_PRIMASK(mask);

    /* Verify erased bytes read as 0xFF */
    const volatile uint32_t *p = (const volatile uint32_t *)(uintptr_t)addr;
    for (uint32_t i = 0u; i < (n / 4u); ++i) {
        if (p[i] != 0xFFFFFFFFu) return false;
    }
    return true;
}

bool bl_port_write(uint32_t addr, const uint8_t *data, uint32_t n)
{
    if (!data || !range_writable(addr, n) || (addr & 1u) != 0u) return false;

    /* Ensure VDD supply monitor is enabled before programming Flash */
    SI32_VMON_0->CONTROL_SET = SI32_VMON_A_CONTROL_VMONEN_ENABLED_U32;

    uint32_t mask = __get_PRIMASK();
    __disable_irq();
    for (uint32_t off = 0u; off < n; off += 2u) {
        uint8_t lo = data[off];
        uint8_t hi = (off + 1u < n) ? data[off + 1u] : 0xFFu;
        uint16_t hw = (uint16_t)((uint16_t)lo | ((uint16_t)hi << 8));
        flash_write_halfword_ram(addr + off, hw);
    }
    __set_PRIMASK(mask);

    /* Byte-for-byte readback verification */
    return memcmp((const void *)(uintptr_t)addr, data, n) == 0;
}
