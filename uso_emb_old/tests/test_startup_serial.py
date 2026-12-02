"""Hardware regression: repeated V2 startup across FIR settling at 250/500 SPS.

Run with ProvodkaNG closed: python tests/test_startup_serial.py --port COM6
Starts acquisition and always sends STOP on exit; does not write flash.
"""
import argparse
import binascii
import struct
import time

import serial


def send(port, command, payload=b""):
    frame = struct.pack("<BBBBHB", 0xA5, 0x5A, 0x20, command, command, len(payload)) + payload
    port.write(frame + struct.pack("<H", binascii.crc_hqx(frame, 0xFFFF)))


def receive(port, duration):
    deadline = time.monotonic() + duration
    buffer = bytearray()
    frames = []
    while time.monotonic() < deadline:
        buffer.extend(port.read(4096))
        while len(buffer) >= 9:
            if buffer[:2] != b"\x5a\xa5":
                del buffer[0]
                continue
            size = 9 + buffer[6]
            if len(buffer) < size:
                break
            frame = bytes(buffer[:size])
            del buffer[:size]
            assert binascii.crc_hqx(frame[:-2], 0xFFFF) == int.from_bytes(frame[-2:], "little"), "CRC error"
            frames.append((frame[3], frame[7:-2]))
    return frames


def run(port_name):
    # Reopen the port each time, as the application's reinitialization does.
    for cycle, carrier in enumerate([2500, 16000, 1800, 5000, 16000, 2500], 1):
        with serial.Serial(port_name, 57600, timeout=0.02) as port:
            try:
                send(port, 4)
                receive(port, 0.1)
                config = struct.pack("<H8BHHBB", carrier, 255, 0, 0, 3, 2, 137, 1, 0, 0, 100, 1, 0)
                send(port, 3, config)
                frames = receive(port, 1.0)
                starts = [p for kind, p in frames if kind == 0x83]
                assert len(starts) == 1 and starts[0][0] == 0, starts
                batches = [p for kind, p in frames if kind == 0x90]
                assert len(batches) >= 5, "No sustained data after START"
                send(port, 1)
                hellos = [p for kind, p in receive(port, 0.1) if kind == 0x81]
                assert len(hellos) == 1 and hellos[0][6:8] == b"\x01\x00", hellos
                hw_rate = int.from_bytes(starts[0][10:12], "little") / 10
                print(f"PASS cycle={cycle} carrier={carrier / 1000:g}Hz hardware={hw_rate:g}SPS batches={len(batches)}")
            finally:
                send(port, 4)
                receive(port, 0.1)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--port", required=True)
    run(parser.parse_args().port)
