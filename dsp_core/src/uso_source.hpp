#ifndef DSP_USO_SOURCE_HPP
#define DSP_USO_SOURCE_HPP

#include <cstdint>
#include <deque>
#include <string>
#include <vector>
#include <atomic>
#include "../include/dsp_core_api.h"
#include "uso_proto_v2.hpp"
#include "uso_v2_receiver.hpp"

namespace dsp {

/**
 * Unified hardware input interface (TZ §3.1 — IUsoSource).
 */
class IUsoSource {
public:
    virtual ~IUsoSource() = default;

    virtual int32_t open(const DspConfig& cfg) = 0;
    virtual void close() = 0;
    virtual bool is_open() const = 0;

    /**
     * Read up to max_samples samples into out_samples (converted to double).
     * Sets *out_overflow = 1 if an ADC overflow marker (0xFE / V2 PGA_OVF) was seen.
     * Returns number of samples read (>= 0), 0 on timeout, or < 0 on fatal error.
     */
    virtual int32_t read_samples(double* out_samples, int32_t max_samples, int32_t* out_overflow) = 0;

    /** Runtime control commands (gain / corrector / live reconfigure). */
    virtual int32_t set_gain(int32_t gain_index) = 0;
    virtual int32_t set_corrector(bool enabled) = 0;
    virtual int32_t reconfigure(const DspConfig&) { return DSP_OK; }

    /** Negotiated actual sample rate (<= 0 means use cfg.sample_rate_hz). */
    virtual double effective_sample_rate_hz() const { return 0.0; }

    /** Live MCU software filter status (true by default for already-filtered legacy streams). */
    virtual bool mcu_lpf_active() const { return true; }
    virtual void batch_clock(DspHistoryBlock&) const {}
    virtual bool mcu_hpf_active() const { return true; }

    /** V2 hardware/DSP extensions (no-op defaults when not supported). */
    virtual void set_v2_options(const DspUsoV2Options&) {}
    virtual void get_runtime_info(DspUsoRuntimeInfo& out) const {
        std::memset(&out, 0, sizeof(out));
    }
    virtual int32_t recalibrate() { return DSP_ERR_NOT_FOUND; }
    virtual int32_t reset_adc() { return DSP_ERR_NOT_FOUND; }
    virtual int32_t refresh_diagnostics() { return DSP_ERR_NOT_FOUND; }
};

/**
 * Streaming legacy 24-bit (5-byte) / 32-bit (6-byte) packet framer with strict
 * discontinuity and overflow block isolation (never stitches samples across resync).
 */
class LegacyStreamFramer {
public:
    void reset(int32_t bit_mode) {
        bit_mode_              = (bit_mode == 24) ? 24 : 32;
        buf_.clear();
        synced_                = false;
        has_ever_synced_       = false;
        discontinuity_pending_ = false;
    }

    void feed(const uint8_t* data, size_t len) {
        if (!data || len == 0) return;
        buf_.insert(buf_.end(), data, data + len);
        constexpr size_t kMaxBuf = 4096u;
        if (buf_.size() > kMaxBuf) {
            buf_.erase(buf_.begin(), buf_.end() - static_cast<ptrdiff_t>(kMaxBuf));
            synced_ = false;
            if (has_ever_synced_) discontinuity_pending_ = true;
        }
    }

    int32_t read(
        double* out_samples,
        int32_t max_samples,
        int32_t* out_overflow,
        uint32_t* out_packets = nullptr
    ) {
        if (!out_samples || max_samples <= 0) return DSP_ERR_INVALID_ARG;
        if (out_overflow) *out_overflow = 0;

        const size_t pkt_len = (bit_mode_ == 32) ? 6u : 5u;
        int32_t count = 0;
        bool block_overflow = false;
        bool block_discontinuity = false;

        while (count < max_samples) {
            if (!synced_) {
                if (!try_resync()) break;
            }
            if (buf_.empty()) break;
            if (buf_[0] != 0x00u) {
                /* Header mismatch detected immediately, even on < pkt_len bytes. */
                buf_.erase(buf_.begin());
                synced_ = false;
                if (has_ever_synced_) discontinuity_pending_ = true;
                if (count > 0) break;
                continue;
            }
            if (buf_.size() < pkt_len) break;

            int32_t sample = 0;
            const int32_t rc = parse_packet_inline(
                buf_.data(), static_cast<int32_t>(pkt_len), bit_mode_, &sample);
            if (rc != DSP_OK && rc != DSP_ERR_OVERFLOW) {
                /* Lost alignment: never stitch post-gap samples into a pre-gap block. */
                buf_.erase(buf_.begin());
                synced_ = false;
                if (has_ever_synced_) discontinuity_pending_ = true;
                if (count > 0) break;
                continue;
            }

            const bool is_ovf = (rc == DSP_ERR_OVERFLOW);
            if (count > 0 && is_ovf != block_overflow) {
                /* Keep overflow samples isolated from clean samples. */
                break;
            }

            if (count == 0) {
                block_overflow = is_ovf;
                if (discontinuity_pending_) {
                    block_discontinuity = true;
                    discontinuity_pending_ = false;
                }
            }

            buf_.erase(buf_.begin(), buf_.begin() + static_cast<ptrdiff_t>(pkt_len));
            out_samples[count++] = static_cast<double>(sample);
            has_ever_synced_ = true;
            if (out_packets) ++(*out_packets);
        }

        if (count > 0 && out_overflow) {
            int32_t flags = 0;
            if (block_overflow)      flags |= usov2::Receiver::Overflow;
            if (block_discontinuity) flags |= usov2::Receiver::Discontinuity;
            *out_overflow = flags;
        }
        return count;
    }

    bool is_synced() const { return synced_; }
    bool discontinuity_pending() const { return discontinuity_pending_; }

private:
    static int32_t parse_packet_inline(const uint8_t* packet, int32_t len, int32_t bit_mode, int32_t* out_sample) {
        const int32_t expected_len = (bit_mode == 32) ? 6 : 5;
        if (!packet || !out_sample || len < expected_len || packet[0] != 0x00u) return DSP_ERR_INVALID_ARG;
        const uint8_t trailer = packet[expected_len - 1];
        if (trailer != 0xFFu && trailer != 0xFEu) return DSP_ERR_INVALID_ARG;
        if (bit_mode == 32) {
            const uint32_t uval =
                (static_cast<uint32_t>(packet[1]) << 24) |
                (static_cast<uint32_t>(packet[2]) << 16) |
                (static_cast<uint32_t>(packet[3]) << 8)  |
                static_cast<uint32_t>(packet[4]);
            *out_sample = static_cast<int32_t>(uval);
        } else {
            const uint32_t shifted =
                (static_cast<uint32_t>(packet[1]) << 24) |
                (static_cast<uint32_t>(packet[2]) << 16) |
                (static_cast<uint32_t>(packet[3]) << 8);
            *out_sample = static_cast<int32_t>(shifted) >> 8;
        }
        return (trailer == 0xFEu) ? DSP_ERR_OVERFLOW : DSP_OK;
    }

    bool try_resync() {
        const size_t pkt_len = (bit_mode_ == 32) ? 6u : 5u;
        auto valid_pkt = [&](size_t offset) -> bool {
            if (offset + pkt_len > buf_.size()) return false;
            int32_t dummy = 0;
            const int32_t rc = parse_packet_inline(
                buf_.data() + offset, static_cast<int32_t>(pkt_len), bit_mode_, &dummy);
            return rc == DSP_OK || rc == DSP_ERR_OVERFLOW;
        };

        if (!has_ever_synced_ && buf_.size() >= 2u * pkt_len && valid_pkt(0) && valid_pkt(pkt_len)) {
            synced_ = true;
            return true;
        }

        if (buf_.size() >= pkt_len + 1u) {
            const size_t limit = buf_.size() - (pkt_len + 1u);
            for (size_t i = 0; i <= limit; ++i) {
                if ((buf_[i] == 0xFFu || buf_[i] == 0xFEu) && valid_pkt(i + 1u)) {
                    buf_.erase(buf_.begin(), buf_.begin() + static_cast<ptrdiff_t>(i + 1u));
                    synced_ = true;
                    return true;
                }
            }
        }

        if (buf_.size() > pkt_len) {
            buf_.erase(buf_.begin(), buf_.end() - static_cast<ptrdiff_t>(pkt_len));
        }
        return false;
    }

    int32_t              bit_mode_{32};
    std::vector<uint8_t> buf_;
    bool                 synced_{false};
    bool                 has_ever_synced_{false};
    bool                 discontinuity_pending_{false};
};

/**
 * 1. Dual-Mode Serial/USB USO32 Source:
 *    - Automatically probes Protocol V2 (0xA5 0x5A CMD_HELLO, CRC-16, 61-byte batches,
 *      adaptive ADS1262 DR/filters/CHOP/INPMUX) first.
 *    - Seamlessly falls back to Legacy USO32 (57600 8N1, 5-byte 24-bit or 6-byte 32-bit uco32)
 *      when an older USO board is connected.
 */
class LegacySerialUsoSource final : public IUsoSource {
public:
    LegacySerialUsoSource();
    ~LegacySerialUsoSource() override;

    int32_t open(const DspConfig& cfg) override;
    void close() override;
    bool is_open() const override;
    int32_t read_samples(double* out_samples, int32_t max_samples, int32_t* out_overflow) override;
    int32_t set_gain(int32_t gain_index) override;
    int32_t set_corrector(bool enabled) override;
    int32_t reconfigure(const DspConfig& cfg) override;
    double effective_sample_rate_hz() const override;
    bool mcu_lpf_active() const override { return mcu_lpf_active_; }
    void batch_clock(DspHistoryBlock& b) const override {
        if (!v2_active_) return;
        b.has_clock = 1;
        b.batch_index = batch_index_;
        b.batch_ms = batch_ms_;
        b.batch_offset = batch_offset_;
    }
    bool mcu_hpf_active() const override { return mcu_hpf_active_; }
    void set_v2_options(const DspUsoV2Options& opts) override;
    void get_runtime_info(DspUsoRuntimeInfo& out) const override;
    int32_t recalibrate() override;
    int32_t reset_adc() override;
    int32_t refresh_diagnostics() override;

    static int32_t probe_port(const char* port_name, int32_t* out_uso_id);
    static int32_t scan_ports(char* out_port_buf, int32_t buf_len, int32_t* out_uso_id);
    static int32_t scan_ports_diag(
        char* out_port_buf,
        int32_t buf_len,
        int32_t* out_uso_id,
        char* out_diag_buf,
        int32_t diag_len
    );
    static int32_t parse_packet(const uint8_t* packet, int32_t len, int32_t bit_mode, int32_t* out_sample);

private:
    bool write_byte(uint8_t b);
    bool write_bytes(const uint8_t* data, int32_t len);
    int32_t read_exact(uint8_t* buf, int32_t len);
    bool resync_stream();

    /* V2 helpers */
    bool send_v2_cmd(uint8_t msg_type, const uint8_t* payload, uint8_t payload_len, uint16_t* out_seq = nullptr);
    bool wait_v2_response(uint8_t expected_msg_type, uint16_t expected_seq, usov2::Frame& out_frame, int32_t timeout_ms);
    bool start_v2_stream(const DspConfig& cfg);
    bool try_open_v2(const DspConfig& cfg);
    int32_t read_samples_v2(double* out_samples, int32_t max_samples, int32_t* out_overflow);

    intptr_t handle_;
    int32_t  bit_mode_;
    int32_t  gain_index_;
    bool     synced_;
    uint8_t  legacy_freq_byte_{2};
    LegacyStreamFramer legacy_framer_;

    /* Dual-mode V2 state */
    bool               v2_active_;
    bool               mcu_lpf_active_{true};
    bool               mcu_hpf_active_{true};
    DspUsoV2Options    v2_opts_;
    DspUsoRuntimeInfo  runtime_info_;
    usov2::Receiver     v2_receiver_;
    uint32_t batch_index_{}, batch_ms_{}, batch_offset_{};
    uint16_t           v2_seq_;
};

/**
 * Streaming assembler for 4-byte little-endian signed int32_t NewAdc32 frames.
 * Retains 1..3 byte partial tails across short serial reads so stream alignment
 * is never broken by OS read fragmentation.
 */
class NewAdc32StreamAssembler {
public:
    void reset() {
        partial_len_ = 0;
    }

    int32_t bytes_needed() const {
        return 4 - partial_len_;
    }

    int32_t buffered_bytes() const {
        return partial_len_;
    }

    int32_t feed(
        const uint8_t* data,
        size_t len,
        double* out_samples,
        int32_t max_samples,
        int32_t* out_overflow
    ) {
        if (out_overflow) *out_overflow = 0;
        if (!data || len == 0 || !out_samples || max_samples <= 0) return 0;

        int32_t emitted = 0;
        for (size_t i = 0; i < len && emitted < max_samples; ++i) {
            partial_buf_[partial_len_++] = data[i];
            if (partial_len_ == 4) {
                const uint32_t u =
                    static_cast<uint32_t>(partial_buf_[0]) |
                    (static_cast<uint32_t>(partial_buf_[1]) << 8) |
                    (static_cast<uint32_t>(partial_buf_[2]) << 16) |
                    (static_cast<uint32_t>(partial_buf_[3]) << 24);
                partial_len_ = 0;
                const int32_t s = static_cast<int32_t>(u);
                if (s == INT32_MAX || s == INT32_MIN) {
                    if (out_overflow) *out_overflow = 1;
                }
                out_samples[emitted++] = static_cast<double>(s);
            }
        }
        return emitted;
    }

private:
    uint8_t partial_buf_[4]{};
    int32_t partial_len_{0};
};

/**
 * 2. New 32-bit ADC USO (8 samples per half-period -> 256 samples/vector).
 */
class NewAdc32UsoSource final : public IUsoSource {
public:
    NewAdc32UsoSource();
    ~NewAdc32UsoSource() override;

    int32_t open(const DspConfig& cfg) override;
    void close() override;
    bool is_open() const override;
    int32_t read_samples(double* out_samples, int32_t max_samples, int32_t* out_overflow) override;
    int32_t set_gain(int32_t gain_index) override;
    int32_t set_corrector(bool enabled) override;

private:
    intptr_t handle_;
    int32_t  gain_index_;
    bool     corrector_;
    NewAdc32StreamAssembler assembler_;
};

} // namespace dsp

#endif /* DSP_USO_SOURCE_HPP */
