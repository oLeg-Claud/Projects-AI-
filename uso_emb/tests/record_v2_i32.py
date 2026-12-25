"""Record raw int32 (.i32) stream from USO32 V2 (STM32+ADS1262 or SiM3U166+ADS1282).

Uses V2 AUTO fixed raw profile (decimation=1, MCU LPF=BYPASS, HPF=OFF, PGA x1 by default),
verifies CRC-16 and sample continuity, always sends CMD_STOP on exit, and saves sidecar JSON.

Examples:
  python uso_emb/tests/record_v2_i32.py --port COM10 --out dsp_core/tests/fixtures/ads1282_500hz_f13_16hz.i32 --seconds 210 --carrier 16
  python uso_emb/tests/record_v2_i32.py --port COM10 --out dsp_core/tests/fixtures/ads1282_500hz_noise.i32 --seconds 180
"""
import argparse
import binascii
import json
import math
import os
import struct
import sys
import time

import serial


class V2Link:
    def __init__(self, ser: serial.Serial):
        self.ser = ser
        self.buf = bytearray()
        self.seq = 0
        self.crc_errors = 0

    def send(self, msg_type: int, payload: bytes = b"") -> None:
        self.seq = (self.seq + 1) & 0xFFFF
        frame = struct.pack("<BBBBHB", 0xA5, 0x5A, 0x20, msg_type, self.seq, len(payload)) + payload
        crc = binascii.crc_hqx(frame, 0xFFFF)
        self.ser.write(frame + struct.pack("<H", crc))

    def poll_frames(self) -> list[tuple[int, bytes]]:
        chunk = self.ser.read(4096)
        if chunk:
            self.buf.extend(chunk)
        frames: list[tuple[int, bytes]] = []
        while len(self.buf) >= 9:
            if self.buf[0] != 0x5A or self.buf[1] != 0xA5:
                idx = self.buf.find(b"\x5a\xa5", 1)
                if idx < 0:
                    del self.buf[:-1]
                    break
                del self.buf[:idx]
                if len(self.buf) < 9:
                    break
            plen = self.buf[6]
            if plen > 54:
                del self.buf[0]
                continue
            fsize = 9 + plen
            if len(self.buf) < fsize:
                break
            raw = bytes(self.buf[:fsize])
            calc_crc = binascii.crc_hqx(raw[:-2], 0xFFFF)
            wire_crc = int.from_bytes(raw[-2:], "little")
            if calc_crc != wire_crc:
                self.crc_errors += 1
                del self.buf[0]
                continue
            del self.buf[:fsize]
            frames.append((raw[3], raw[7:-2]))
        return frames

    def wait_for(self, msg_type: int, timeout_s: float = 0.5) -> bytes | None:
        deadline = time.monotonic() + timeout_s
        while time.monotonic() < deadline:
            for k, payload in self.poll_frames():
                if k == msg_type:
                    return payload
        return None


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--port", required=True, help="Serial port (e.g. COM10 or /dev/ttyUSB0)")
    ap.add_argument("--out", required=True, help="Output .i32 file path")
    ap.add_argument("--seconds", type=float, default=210.0, help="Recording duration in seconds (default: 210)")
    ap.add_argument("--carrier", type=float, default=16.0, help="Carrier frequency in Hz for metadata/config (default: 16)")
    ap.add_argument("--gain", type=int, default=0, choices=range(6), help="PGA gain index 0..5 => x1..x32 (default: 0 = x1)")
    ap.add_argument("--baud", type=int, default=57600, help="UART baud rate (default: 57600)")
    ap.add_argument("--batch", type=int, default=10, choices=range(1, 11), help="Samples per V2 batch (default: 10)")
    ap.add_argument("--no-vbias", action="store_true", help="Disable ADS1262 VBIAS flag in CMD_CONFIGURE")
    args = ap.parse_args()

    out_dir = os.path.dirname(os.path.abspath(args.out))
    if out_dir:
        os.makedirs(out_dir, exist_ok=True)

    meta: dict = {
        "port": args.port,
        "output_file": os.path.basename(args.out),
        "carrier_hz": args.carrier,
        "gain_index": args.gain,
        "gain_mult": 1 << args.gain,
        "recorded_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
    }

    with serial.Serial(args.port, args.baud, timeout=0.02, write_timeout=2.0) as ser:
        ser.reset_input_buffer()
        link = V2Link(ser)
        try:
            # Ensure clean idle state
            link.send(0x04)  # CMD_STOP
            time.sleep(0.15)
            link.poll_frames()

            # Handshake: CMD_HELLO
            link.send(0x01)
            hello = link.wait_for(0x81, 0.5)
            if hello is None or len(hello) < 16:
                print("ERROR: No V2 RSP_HELLO from device (check port / close ProvodkaNG).", file=sys.stderr)
                return 1
            dev_id = hello[1]
            fw_ver = f"{hello[2]}.{hello[3]}.{hello[4]}"
            adc_clk = int.from_bytes(hello[12:16], "little")
            meta.update(device_id=dev_id, firmware=fw_ver, adc_clock_hz=adc_clk)
            print(f"Connected: USO #{dev_id}, FW v{fw_ver}, ADC_CLK={adc_clk} Hz", flush=True)

            # CMD_CONFIGURE (16 bytes, uso_proto_v2.h):
            # carrier_mhz(u16), dr_code(u8), decimation(u8), pga_gain(u8), adc_filter(u8),
            # adc_flags(u8), inpmux(u8), dsp_lpf_mode(u8), batch_size(u8),
            # dsp_lpf_cutoff_dhz(u16), dsp_hpf_cutoff_mhz(u16), stream_flags(u8), reserved(u8)
            carrier_mhz = int(round(args.carrier * 1000.0))
            adc_flags = 0 if args.no_vbias else 0x02  # USO_V2_ADC_FLAG_VBIAS (required by ADS1262 Rev P; safe on ADS1282)
            cfg = struct.pack(
                "<H8BHHBB",
                carrier_mhz,
                0xFF,        # dr_code = AUTO (fixed raw profile: 250/400/500 Hz)
                1,           # decimation = 1
                args.gain,   # pga_gain (0 = x1)
                3,           # adc_filter = SINC4 / ADS1282 Sinc+FIR linear
                adc_flags,   # adc_flags = VBIAS on (CHOP off)
                0x89,        # inpmux = normal differential input
                0,           # dsp_lpf_mode = BYPASS
                args.batch,  # batch_size = 1..10
                0,           # dsp_lpf_cutoff_dhz = 0 (OFF)
                0,           # dsp_hpf_cutoff_mhz = 0 (OFF; HPF runs in DspCore)
                1,           # stream_flags = AUTO_RECOVER
                0,           # reserved
            )
            link.send(0x02, cfg)
            ack = link.wait_for(0x80, 0.5)
            if ack is None or len(ack) < 2 or ack[0] != 0x02 or ack[1] != 0:
                print(f"ERROR: CMD_CONFIGURE rejected: {ack.hex() if ack else 'timeout'}", file=sys.stderr)
                return 1

            # CMD_START
            link.send(0x03)
            start = link.wait_for(0x83, 0.8)
            if start is None or len(start) < 12 or start[0] != 0:
                print(f"ERROR: CMD_START failed: {start.hex() if start else 'timeout'}", file=sys.stderr)
                return 1
            eff_fs = int.from_bytes(start[8:10], "little") / 10.0
            hw_fs = int.from_bytes(start[10:12], "little") / 10.0
            meta.update(effective_fs_hz=eff_fs, hw_fs_hz=hw_fs)
            print(f"Streaming: Fs={eff_fs:.1f} Hz (HW={hw_fs:.1f} Hz), PGA=x{1 << args.gain}, target={args.seconds:.1f} s", flush=True)
            print("Press Ctrl+C to stop early and save cleanly.", flush=True)

            total_samples = 0
            total_batches = 0
            gap_events = 0
            missing_samples = 0
            pga_ovf_batches = 0
            adc_alarm_batches = 0
            mcu_filter_batches = 0
            expected_idx: int | None = None
            first_ts_ms: int | None = None
            last_ts_ms: int | None = None
            first_sample_idx: int | None = None
            last_sample_idx: int | None = None

            t_start = time.monotonic()
            t_last_log = t_start
            win_sq = 0.0
            win_cnt = 0
            win_peak = 0

            with open(args.out, "wb") as f:
                try:
                    while (time.monotonic() - t_start) < args.seconds:
                        for kind, payload in link.poll_frames():
                            if kind != 0x90 or len(payload) < 12:
                                continue
                            ts_ms, sample_idx, fs_dhz, flags, gc = struct.unpack_from("<IIHBB", payload, 0)
                            count = gc & 0x0F
                            if count == 0 or len(payload) != 12 + 4 * count:
                                continue

                            if expected_idx is not None:
                                diff = (sample_idx - expected_idx) & 0xFFFFFFFF
                                if diff != 0:
                                    gap_events += 1
                                    if diff < 0x80000000:
                                        missing_samples += diff
                            else:
                                first_ts_ms = ts_ms
                                first_sample_idx = sample_idx

                            expected_idx = (sample_idx + count) & 0xFFFFFFFF
                            last_ts_ms = ts_ms
                            last_sample_idx = sample_idx

                            if flags & 0x01:
                                pga_ovf_batches += 1
                            if flags & 0x02:
                                adc_alarm_batches += 1
                            if flags & 0x04 and total_batches > 0:
                                gap_events += 1
                            if flags & 0x18:
                                mcu_filter_batches += 1

                            raw_samples = payload[12:]
                            f.write(raw_samples)
                            vals = struct.unpack(f"<{count}i", raw_samples)
                            for v in vals:
                                av = abs(v)
                                if av > win_peak:
                                    win_peak = av
                                win_sq += float(v) * float(v)
                            win_cnt += count
                            total_samples += count
                            total_batches += 1

                        now = time.monotonic()
                        if now - t_last_log >= 2.0:
                            elapsed = now - t_start
                            rms = math.sqrt(win_sq / win_cnt) if win_cnt else 0.0
                            rate = total_samples / elapsed if elapsed > 0 else 0.0
                            print(
                                f"  t={elapsed:6.1f}/{args.seconds:.0f}s | N={total_samples:7d} ({rate:5.1f} Hz) | "
                                f"RMS={rms:10.0f} Peak={win_peak:10d} | gaps={gap_events} ovf={pga_ovf_batches} crcErr={link.crc_errors}",
                                flush=True,
                            )
                            t_last_log = now
                            win_sq = 0.0
                            win_cnt = 0
                            win_peak = 0
                except KeyboardInterrupt:
                    print("\nInterrupted by user — finalizing...", flush=True)

            # Fetch MCU diagnostics before stopping
            link.send(0x06)  # CMD_GET_DIAG
            diag_raw = link.wait_for(0x86, 0.4)
            if diag_raw is not None and len(diag_raw) >= 40:
                names = [
                    "uptime_ms", "samples", "dropped", "missed_drdy",
                    "checksum_errors", "adc_errors", "stale",
                    "tx_overflows", "rx_overflows", "v2_crc_errors",
                ]
                meta["diag"] = dict(zip(names, struct.unpack_from("<10I", diag_raw, 0)))

            dev_rate = 0.0
            if first_ts_ms is not None and last_ts_ms is not None and first_sample_idx is not None and last_sample_idx is not None:
                dt_ms = (last_ts_ms - first_ts_ms) & 0xFFFFFFFF
                di = (last_sample_idx - first_sample_idx) & 0xFFFFFFFF
                if dt_ms > 0:
                    dev_rate = di * 1000.0 / dt_ms

            meta.update(
                samples=total_samples,
                batches=total_batches,
                duration_sec=round(total_samples / eff_fs, 3) if eff_fs > 0 else 0.0,
                device_timestamp_rate_hz=round(dev_rate, 3),
                gap_events=gap_events,
                missing_samples=missing_samples,
                pga_ovf_batches=pga_ovf_batches,
                adc_alarm_batches=adc_alarm_batches,
                mcu_filter_batches=mcu_filter_batches,
                host_crc_errors=link.crc_errors,
            )

            meta_path = os.path.splitext(args.out)[0] + ".json"
            with open(meta_path, "w", encoding="utf-8") as mf:
                json.dump(meta, mf, indent=2)

            print(f"\nSaved: {args.out} ({total_samples} samples, {meta['duration_sec']} s)", flush=True)
            print(f"Meta : {meta_path}", flush=True)
            if gap_events or link.crc_errors or mcu_filter_batches or adc_alarm_batches:
                print(
                    f"WARN : gaps={gap_events} (missing={missing_samples}), host_crc={link.crc_errors}, "
                    f"mcu_filter_batches={mcu_filter_batches}, adc_alarm={adc_alarm_batches}",
                    file=sys.stderr,
                )
            else:
                print("OK   : 0 gaps, 0 CRC errors, MCU HPF/LPF bypassed.", flush=True)
        finally:
            link.send(0x04)  # CMD_STOP
            time.sleep(0.1)
            link.poll_frames()

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
