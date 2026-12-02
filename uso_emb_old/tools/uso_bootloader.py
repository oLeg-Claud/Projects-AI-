#!/usr/bin/env python3
"""USO32-2 (SiM3U166 + CP2102 @ 57600 8N1) UART Bootloader Console, UBL1/UBR1.

Supports updating application firmware over the same CP2102 COM port used by
PROWODKA / ProvodkaNG without needing ST-Link v2 after initial factory flash.
Dynamically verifies layout from the device HELLO response (supports SiM3U166
at 0x00004000 / 1 KB pages AND STM32G431 at 0x08008000 / 2 KB pages).
"""
import argparse
import secrets
import struct
import sys
import time
import zlib
from pathlib import Path

# Default SiM3U166 (USO32-2) memory layout
BOOT_MAX = 16 * 1024
APP_BASE = 0x00004000
META_BASE = 0x0003F800
LOCK_PAGE_BASE = 0x0003FC00
APP_MAX = META_BASE - APP_BASE  # 238 KB (243712 bytes)
PAGE_SIZE = 1024
RAM_TOP = 0x20007FF8
CHUNK = 256
META_MAGIC = 0x32534F55
META_VERSION = 1

ENTER = bytes.fromhex("08 12 34 56 78")
ERRORS = {
    1: "invalid request",
    2: "invalid state / image not committed",
    3: "address/length/order",
    4: "flash read/write",
    5: "image CRC",
    6: "image vectors",
}


class BootError(Exception):
    pass


def crc32(data: bytes) -> int:
    return zlib.crc32(data) & 0xFFFFFFFF


def request_frame(cmd: int, seq: int, payload: bytes = b"") -> bytes:
    if len(payload) > 260:
        raise BootError("Payload too large")
    header = b"UBL1" + struct.pack("<BHH", cmd, seq, len(payload)) + payload
    return header + struct.pack("<I", crc32(header))


def validate_image(data: bytes, base: int = APP_BASE, maximum: int = APP_MAX) -> None:
    if not 8 <= len(data) <= maximum:
        raise BootError(f"Image must contain 8..{maximum} bytes (got {len(data)})")
    sp, pc = struct.unpack_from("<II", data)
    if not (0x20000000 < sp <= RAM_TOP and sp % 8 == 0):
        raise BootError(f"Invalid initial stack pointer 0x{sp:08X} (wrong image or linker script)")
    if not ((pc & 1) and base <= (pc & ~1) < base + len(data)):
        raise BootError(
            f"Image reset vector 0x{pc:08X} must be linked at 0x{base:08X}; "
            "use uso32_old_app.bin, not factory.bin"
        )


def read_exact(port, n: int, timeout: float = 3.0) -> bytes:
    end = time.monotonic() + timeout
    data = bytearray()
    while len(data) < n:
        chunk = port.read(n - len(data))
        if chunk:
            data.extend(chunk)
        if len(data) < n and time.monotonic() >= end:
            raise BootError(f"Response timeout ({len(data)}/{n} bytes)")
    return bytes(data)


def query_info(port, timeout: float = 3.0) -> str:
    port.write(b"\xA1")
    if read_exact(port, 1, timeout) != b"\xA1":
        raise BootError("INFO unavailable: stop streaming before this command")
    data = bytearray()
    end = time.monotonic() + timeout
    while time.monotonic() < end and len(data) < 127:
        b = port.read(1)
        if b == b"\0":
            try:
                return data.decode("ascii")
            except UnicodeDecodeError as exc:
                raise BootError("Invalid INFO string") from exc
        if b:
            data.extend(b)
    raise BootError("INFO string missing NUL terminator")


class Client:
    def __init__(self, port, timeout: float = 15.0):
        self.port = port
        self.timeout = timeout
        self.seq = secrets.randbelow(65536)
        self.buffer = bytearray()

    def _response(self, cmd: int, seq: int) -> bytes:
        end = time.monotonic() + self.timeout
        while time.monotonic() < end:
            needed = 1
            if self.buffer[:4] == b"UBR1":
                if len(self.buffer) < 9:
                    needed = 9 - len(self.buffer)
                else:
                    size = struct.unpack_from("<H", self.buffer, 7)[0]
                    if size <= 260:
                        needed = max(1, 13 + size - len(self.buffer))
            chunk = self.port.read(needed)
            if chunk:
                self.buffer.extend(chunk)
            while True:
                pos = self.buffer.find(b"UBR1")
                if pos < 0:
                    self.buffer[:] = self.buffer[-3:]
                    break
                if pos:
                    del self.buffer[:pos]
                if len(self.buffer) < 9:
                    break
                got_cmd, got_seq, n = struct.unpack_from("<BHH", self.buffer, 4)
                if n > 260:
                    del self.buffer[0]
                    continue
                total = 13 + n
                if len(self.buffer) < total:
                    break
                frame = bytes(self.buffer[:total])
                del self.buffer[:total]
                if crc32(frame[:-4]) != struct.unpack_from("<I", frame, total - 4)[0]:
                    continue
                if got_cmd != (cmd | 0x80) or got_seq != seq:
                    continue
                payload = frame[9:-4]
                if not payload:
                    raise BootError("Response has no status")
                if payload[0]:
                    raise BootError(f"Loader error {payload[0]}: {ERRORS.get(payload[0], 'unknown')}")
                return payload[1:]
        raise TimeoutError("Bootloader response timed out")

    def transact(self, cmd: int, payload: bytes = b"") -> bytes:
        seq = self.seq
        self.seq = (self.seq + 1) & 65535
        packet = request_frame(cmd, seq, payload)
        for attempt in range(3):
            self.port.write(packet)
            try:
                return self._response(cmd, seq)
            except TimeoutError:
                if attempt == 2:
                    raise BootError("No valid reply after 3 attempts; reconnect and restart update")
        raise AssertionError("unreachable")

    def hello(self) -> dict:
        data = self.transact(1)
        if len(data) != 18:
            raise BootError("Unexpected HELLO length")
        version, base, maximum, page, chunk, valid = struct.unpack("<BIIIIB", data)
        if version != 1 or chunk == 0 or chunk > 256:
            raise BootError(f"Unsupported bootloader protocol v{version} (chunk={chunk})")
        return {
            "version": version,
            "app_base": base,
            "app_max": maximum,
            "page_size": page,
            "chunk_max": chunk,
            "valid": bool(valid),
        }

    def flash(self, data: bytes, progress=None) -> dict:
        info = self.hello()
        validate_image(data, base=info["app_base"], maximum=info["app_max"])
        chunk_max = info["chunk_max"]
        # Erase & begin (238 x 1 KB pages on SiM3U166 takes ~2-5 s -> timeout=15s is plenty)
        self.transact(2, struct.pack("<II", len(data), crc32(data)))
        for offset in range(0, len(data), chunk_max):
            block = data[offset : offset + chunk_max]
            reply = self.transact(3, struct.pack("<I", offset) + block)
            if reply != struct.pack("<I", offset + len(block)):
                raise BootError("Unexpected write offset")
            if progress:
                progress(offset + len(block), len(data))
        self.transact(4)
        after = self.hello()
        if not after["valid"]:
            raise BootError("Image not committed after verification")
        return after


def open_port(name: str, baud: int = 57600):
    import serial

    return serial.Serial(name, baud, timeout=0.05, write_timeout=3)


def list_ports():
    from serial.tools.list_ports import comports

    return list(comports())


def ensure_boot(port, baud: int = 57600, timeout: float = 8.0):
    """Enter bootloader over CP2102 (COM port stays open across MCU reset!)."""
    info = query_info(port)
    if "USO32_Boot_" in info:
        return port, info
    if "USO32_App_" not in info:
        raise BootError(f"Selected port is not a supported USO-32 firmware ({info!r})")

    port.write(ENTER)
    if read_exact(port, 2, timeout=3.0) != b"\x08\xAA":
        raise BootError("Boot entry ACK must be 08 AA")

    # CP2102 stays connected on the exact same COM port while SiM3U166 resets (~60..150 ms)
    time.sleep(0.25)
    if hasattr(port, "reset_input_buffer"):
        port.reset_input_buffer()

    end = time.monotonic() + timeout
    while time.monotonic() < end:
        try:
            boot_info = query_info(port, timeout=0.5)
            if "USO32_Boot_" in boot_info:
                return port, boot_info
        except (OSError, BootError):
            time.sleep(0.15)
    raise BootError("Bootloader did not answer after reset. Verify factory bootloader is flashed via ST-Link v2.")


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description="USO32-2 (SiM3U166 / CP2102) UART Bootloader Console")
    parser.add_argument("--port", help="COM3 or /dev/ttyUSB0")
    parser.add_argument("--baud", type=int, default=57600, help="UART baud rate (default: 57600)")
    sub = parser.add_subparsers(dest="command", required=True)
    sub.add_parser("list", help="List available serial ports")
    sub.add_parser("info", help="Send 0xA1: query build date, time, firmware ID")
    sub.add_parser("enter", help="Send 08 12 34 56 78: enter bootloader mode")
    sub.add_parser("run", help="Boot committed application from bootloader")
    flashing = sub.add_parser("flash", help="Write application .bin, verify CRC32, commit and run")
    flashing.add_argument("image", type=Path)
    flashing.add_argument("--no-run", action="store_true")
    args = parser.parse_args(argv)

    port = None
    try:
        if args.command == "list":
            for p in list_ports():
                print(f"{p.device}: {p.description}; serial={p.serial_number}")
            return 0
        if not args.port:
            parser.error("--port is required")

        image = None
        if args.command == "flash":
            image = args.image.read_bytes()

        port = open_port(args.port, baud=args.baud)
        if args.command == "info":
            print(query_info(port))
            return 0

        port, info = ensure_boot(port, baud=args.baud)
        print(info)
        if args.command == "enter":
            return 0

        client = Client(port)
        layout = client.hello()
        print(
            f"Bootloader v{layout['version']}: app=0x{layout['app_base']:08X} "
            f"max={layout['app_max']} B page={layout['page_size']} B valid={layout['valid']}"
        )
        if image is not None:
            client.flash(
                image,
                lambda done, total: print(
                    f"\rWritten {done}/{total} ({100.0 * done / total:.1f}%)", end="", flush=True
                ),
            )
            print(f"\nVerified and committed. CRC32={crc32(image):08X}")
        if args.command == "run" or (args.command == "flash" and not args.no_run):
            client.transact(5)
            print("RUN acknowledged; MCU is starting the application.")
        return 0
    except (BootError, OSError, ImportError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1
    except KeyboardInterrupt:
        print("\nInterrupted. Repeat flash in bootloader mode to recover.", file=sys.stderr)
        return 130
    finally:
        if port is not None:
            port.close()


if __name__ == "__main__":
    sys.exit(main())
