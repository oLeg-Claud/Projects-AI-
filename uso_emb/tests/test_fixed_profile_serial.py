"""Hardware check of fixed raw AUTO on either USO32; no flash writes.

Close applications using the port. Always stops acquisition on exit.
Example: python tests/test_fixed_profile_serial.py --port COM10 --rate 400
"""
import argparse
import binascii
import json
import struct
import time

import serial


class Link:
    def __init__(self, port):
        self.port = port
        self.buffer = bytearray()

    def send(self, command, payload=b""):
        frame = struct.pack("<BBBBHB", 0xA5, 0x5A, 0x20, command, command, len(payload)) + payload
        self.port.write(frame + struct.pack("<H", binascii.crc_hqx(frame, 0xFFFF)))

    def receive(self, seconds):
        end = time.monotonic() + seconds
        frames = []
        while time.monotonic() < end:
            self.buffer.extend(self.port.read(4096))
            while len(self.buffer) >= 9:
                if self.buffer[:2] != b"\x5a\xa5":
                    del self.buffer[0]
                    continue
                size = 9 + self.buffer[6]
                if len(self.buffer) < size:
                    break
                frame = bytes(self.buffer[:size])
                del self.buffer[:size]
                assert binascii.crc_hqx(frame[:-2], 0xFFFF) == int.from_bytes(frame[-2:], "little"), "CRC"
                frames.append((frame[3], frame[7:-2]))
        return frames


def check_batches(frames, rate, gain=0):
    batches = [p for k, p in frames if k == 0x90]
    assert len(batches) >= 10, "No sustained stream"
    samples = 0
    prev = None
    flags = 0
    for p in batches:
        idx = int.from_bytes(p[4:8], "little")
        count = p[11] & 15
        assert len(p) == 12 + 4 * count
        assert int.from_bytes(p[8:10], "little") == rate * 10
        assert p[11] >> 4 == gain
        assert p[10] & 0x18 == 0, "MCU HPF/LPF still enabled"
        if prev is not None:
            assert idx == prev, (idx, prev)
            assert p[10] & 4 == 0, "Transport gap inside stream"
        prev = (idx + count) & 0xFFFFFFFF
        samples += count
        flags |= p[10]
    dt = (int.from_bytes(batches[-1][:4], "little") - int.from_bytes(batches[0][:4], "little")) & 0xFFFFFFFF
    di = (int.from_bytes(batches[-1][4:8], "little") - int.from_bytes(batches[0][4:8], "little")) & 0xFFFFFFFF
    measured = di * 1000 / dt if dt else 0
    assert abs(measured / rate - 1) < .03, measured
    return {"samples": samples, "batches": len(batches), "device_timestamp_rate": round(measured, 3), "flags_or": flags}


def run(name, rate):
    report = {"port": name, "expected_rate": rate, "cycles": []}
    for cycle, carrier in enumerate([1800, 2500, 3600, 5000, 7000, 10000, 16000, 16000, 1800, 5000], 1):
        with serial.Serial(name, 57600, timeout=.02, write_timeout=3) as p:
            link = Link(p)
            try:
                link.send(4)
                link.receive(.15)
                link.send(1)
                hello = [v for k, v in link.receive(.2) if k == 0x81][0]
                assert hello[6:8] == b"\x01\x00", hello.hex()
                report["device_id"] = hello[1]
                report["firmware"] = list(hello[2:5])
                report["adc_clock_hz"] = int.from_bytes(hello[12:16], "little")
                # Deliberately request saved old LPF/HPF/decimation in AUTO.
                config = struct.pack("<H8BHHBB", carrier, 255, 4, 0, 2, 2, 137, 2, 10, 200, 100, 1, 0)
                link.send(2, config)
                assert (0x80, b"\x02\x00") in link.receive(.15)
                link.send(3)
                frames = link.receive(1.6)
                start = [v for k, v in frames if k == 0x83][0]
                assert start[0] == 0 and start[2] == 1 and start[5] == 3, start.hex()
                assert int.from_bytes(start[8:10], "little") == rate * 10
                assert int.from_bytes(start[10:12], "little") == rate * 10
                result = check_batches(frames, rate)
                result.update(cycle=cycle, carrier_mhz=carrier)
                report["cycles"].append(result)
                print(f"PASS {name} cycle={cycle} carrier={carrier/1000:g} rate={rate} {result}", flush=True)
                if cycle == 10:
                    link.send(5, struct.pack("<BBBBHH", 7, 1, 1, 10, 200, 100))
                    frames = link.receive(2)
                    assert (0x80, b"\x05\x00") in frames
                    # Discard queued old-gain batches before the command ACK.
                    ack = frames.index((0x80, b"\x05\x00"))
                    report["live_gain"] = check_batches(frames[ack + 1:], rate, 1)
                    report["long_stream"] = check_batches(link.receive(12), rate, 1)
                    link.send(6)
                    diag = [v for k, v in link.receive(.2) if k == 0x86][0]
                    names = ["uptime_ms", "samples", "dropped", "missed_drdy", "checksum_errors", "adc_errors", "stale", "tx_overflows", "rx_overflows", "v2_crc_errors"]
                    report["diag"] = dict(zip(names, struct.unpack_from("<10I", diag)))
                    assert all(report["diag"][key] == 0 for key in names[2:]), report["diag"]
            finally:
                link.send(4)
                link.receive(.15)
    print(json.dumps(report, indent=2))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--port", required=True)
    parser.add_argument("--rate", required=True, type=int)
    args = parser.parse_args()
    run(args.port, args.rate)
