#!/usr/bin/env python3
"""Export USO32-2 (SiM3U166) bootloader, application, and combined factory image.

CRITICAL SAFETY RULE:
  SiM3U166 Flash bytes 0x0003FC00..0x0003FFFF (top 1 KB page) contain the MCU
  Flash Lock Word at 0x0003FFFC..0x0003FFFF. Therefore the combined factory
  image spans ONLY 0x00000000..0x0003FBFF (255 KB = 261120 bytes):
    - 0x00000000..0x00003FFF : Bootloader (16 KB)
    - 0x00004000..0x0003F7FF : Application (238 KB max)
    - 0x0003F800..0x0003FBFF : Bootloader metadata page (1 KB)
  The Lock Word page (0x0003FC00..0x0003FFFF) is NEVER included or modified!
"""
import argparse
import hashlib
import json
import shutil
import struct
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "tools"))
from uso_bootloader import (  # noqa: E402
    APP_BASE,
    APP_MAX,
    BOOT_MAX,
    LOCK_PAGE_BASE,
    META_BASE,
    META_MAGIC,
    META_VERSION,
    RAM_TOP,
    crc32,
    validate_image,
)


def write_intel_hex(data: bytes, base_addr: int, out_path: Path) -> None:
    """Write standard Intel HEX (zero dependency on external objcopy)."""
    lines = []
    upper = -1
    for off in range(0, len(data), 16):
        chunk = data[off : off + 16]
        # Skip all-0xFF erased lines to keep factory.hex fast & compact
        if all(b == 0xFF for b in chunk):
            continue
        addr = base_addr + off
        hi = (addr >> 16) & 0xFFFF
        if hi != upper:
            upper = hi
            rec = bytes([2, 0, 0, 4, (hi >> 8) & 0xFF, hi & 0xFF])
            csum = (-sum(rec)) & 0xFF
            lines.append(":" + rec.hex().upper() + f"{csum:02X}")
        lo = addr & 0xFFFF
        rec = bytes([len(chunk), (lo >> 8) & 0xFF, lo & 0xFF, 0]) + chunk
        csum = (-sum(rec)) & 0xFF
        lines.append(":" + rec.hex().upper() + f"{csum:02X}")
    lines.append(":00000001FF")
    out_path.write_text("\n".join(lines) + "\n", encoding="utf-8")


def build_factory_image(boot_bin: bytes, app_bin: bytes) -> bytes:
    if len(boot_bin) < 8 or len(boot_bin) > BOOT_MAX:
        raise ValueError(f"Bootloader size {len(boot_bin)} out of range 8..{BOOT_MAX}")
    boot_sp, boot_pc = struct.unpack_from("<II", boot_bin)
    if not (0x20000000 < boot_sp <= RAM_TOP and boot_sp % 8 == 0):
        raise ValueError(f"Invalid bootloader initial SP 0x{boot_sp:08X}")
    if not ((boot_pc & 1) and (boot_pc & ~1) < len(boot_bin)):
        raise ValueError(f"Invalid bootloader reset vector 0x{boot_pc:08X}")

    validate_image(app_bin, base=APP_BASE, maximum=APP_MAX)

    # Strictly 255 KB (0x00000..0x3FBFF) — stops BEFORE Lock Word page 0x3FC00!
    factory = bytearray(b"\xff" * LOCK_PAGE_BASE)
    factory[0 : len(boot_bin)] = boot_bin
    factory[APP_BASE : APP_BASE + len(app_bin)] = app_bin
    struct.pack_into("<IIII", factory, META_BASE, len(app_bin), crc32(app_bin), META_MAGIC, META_VERSION)
    assert len(factory) == LOCK_PAGE_BASE
    return bytes(factory)


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--build-dir", type=Path, default=ROOT / "build")
    parser.add_argument("--dist-dir", type=Path, default=ROOT / "dist")
    args = parser.parse_args(argv)

    args.dist_dir.mkdir(parents=True, exist_ok=True)
    boot_src = args.build_dir / "uso32_old_boot.bin"
    app_src = args.build_dir / "uso32_old_app.bin"
    if not boot_src.exists() or not app_src.exists():
        raise FileNotFoundError(f"Build artifacts missing in {args.build_dir}; run 'make' first.")

    boot = boot_src.read_bytes()
    app = app_src.read_bytes()
    factory = build_factory_image(boot, app)

    for stem in ("uso32_old_boot", "uso32_old_app"):
        for ext in ("bin", "elf", "hex"):
            src = args.build_dir / f"{stem}.{ext}"
            if src.exists():
                shutil.copy2(src, args.dist_dir / src.name)

    factory_bin = args.dist_dir / "uso32_old_factory.bin"
    factory_hex = args.dist_dir / "uso32_old_factory.hex"
    factory_bin.write_bytes(factory)
    write_intel_hex(factory, 0x00000000, factory_hex)

    hashes = {
        p.name: hashlib.sha256(p.read_bytes()).hexdigest()
        for p in sorted(args.dist_dir.glob("uso32_old_*"))
        if p.is_file()
    }
    manifest = {
        "target": "SiM3U166",
        "adc": "ADS1282IPW",
        "oscillator_hz": 4096000,
        "uart_baud": 57600,
        "legacy_sample_rate_hz": 250,
        "boot_address": "0x00000000",
        "app_address": f"0x{APP_BASE:08X}",
        "metadata_address": f"0x{META_BASE:08X}",
        "lock_page_untouched": f"0x{LOCK_PAGE_BASE:08X}..0x0003FFFF",
        "boot_size": len(boot),
        "app_size": len(app),
        "app_max_bytes": APP_MAX,
        "app_crc32": f"{crc32(app):08X}",
        "factory_size": len(factory),
        "sha256": hashes,
    }
    (args.dist_dir / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    print(
        f"Exported USO32-2: boot={len(boot)} B, app={len(app)} B @ 0x{APP_BASE:08X}, "
        f"factory={len(factory)} B (lock page 0x{LOCK_PAGE_BASE:08X} untouched), CRC32={crc32(app):08X}"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
