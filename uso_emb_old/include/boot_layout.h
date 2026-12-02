#ifndef BOOT_LAYOUT_H
#define BOOT_LAYOUT_H

#include <stdint.h>

/* ============================================================================
 * SiM3U166 Flash & RAM Memory Map (256 KB Flash, 32 KB RAM, 1 KB Flash page)
 *
 * CRITICAL HARDWARE RULE (SiM3U166 Reference Manual):
 *   Bytes 0x0003FFFC..0x0003FFFF (top of page 0x0003FC00..0x0003FFFF) hold the
 *   MCU Flash Lock Word. Erasing or writing non-0xFFFFFFFF to this page can
 *   permanently lock Flash/SWD! Therefore:
 *     - Page 0x0003FC00..0x0003FFFF (1 KB) is STRICTLY RESERVED & UNTOUCHED.
 *     - Bootloader metadata is placed one page below at 0x0003F800 (1 KB).
 *
 * Flash Map:
 *   0x00000000 .. 0x00003FFF : Bootloader (16 KB, 16 pages)
 *   0x00004000 .. 0x0003F7FF : Application (238 KB, 238 pages)
 *   0x0003F800 .. 0x0003FBFF : Bootloader metadata page (1 KB)
 *   0x0003FC00 .. 0x0003FFFF : RESERVED Flash Lock Word page (DO NOT TOUCH!)
 *
 * RAM Map (32 KB: 0x20000000 .. 0x20007FFF):
 *   0x20000000 .. 0x20007FF7 : Boot/App SRAM + Stack (32760 bytes)
 *   0x20007FF8 .. 0x20007FFF : 8-byte RAM Mailbox (reserved in BOTH .ld scripts)
 * ============================================================================ */

#define BL_FLASH_BASE      0x00000000u
#define BL_BOOT_SIZE       0x00004000u /* 16 KB */
#define BL_APP_BASE        0x00004000u
#define BL_META_BASE       0x0003F800u /* 1 KB page below lock page */
#define BL_LOCK_PAGE_BASE  0x0003FC00u /* NEVER erase or program! */
#define BL_APP_MAX         (BL_META_BASE - BL_APP_BASE) /* 243712 bytes (238 KB) */
#define BL_PAGE_SIZE       1024u       /* SiM3U1xx 1 KB Flash page */

#define BL_RAM_BASE        0x20000000u
#define BL_RAM_SIZE        0x00008000u /* 32 KB */
/* Last 8 bytes reserved by BOTH linker scripts, outside startup zeroing/stack. */
#define BL_MAILBOX_ADDR    0x20007FF8u

#define BL_REQUEST_MAGIC   0x55424F54u /* 'UBOT' */
#define BL_META_MAGIC      0x32534F55u /* 'UOS2' */
#define BL_META_VERSION    1u
#define BL_CHUNK_MAX       256u

#endif /* BOOT_LAYOUT_H */
