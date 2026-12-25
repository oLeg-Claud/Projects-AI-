/* Comprehensive Host Unit Tests for USO32-2 (SiM3U166 + ADS1282IPW + CP2102 57600) */
#include "ads1282.h"
#include "boot_core.h"
#include "boot_wire.h"
#include "dsp.h"
#include "protocol.h"
#include "uso_config.h"
#include "uso_proto_v2.h"

#include <assert.h>
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#ifndef M_PI
#define M_PI 3.14159265358979323846
#endif

/* ----------------------------------------------------------------------------
 * Simulated SiM3U166 256 KB Flash for UBL1 Bootloader Tests
 * Includes explicit guard asserting the Lock Word page (0x0003FC00..0x0003FFFF)
 * is NEVER erased or written!
 * ---------------------------------------------------------------------------- */
static uint8_t sim_flash[256u * 1024u];
static bool    lock_page_touched = false;

static void sim_flash_reset(void)
{
    memset(sim_flash, 0xFF, sizeof(sim_flash));
    lock_page_touched = false;
}

bool bl_port_read(uint32_t addr, uint8_t *data, uint32_t n)
{
    if (!data || n == 0u || addr >= BL_LOCK_PAGE_BASE || n > (BL_LOCK_PAGE_BASE - addr)) return false;
    memcpy(data, sim_flash + addr, n);
    return true;
}

bool bl_port_erase(uint32_t addr, uint32_t n)
{
    if (addr + n > BL_LOCK_PAGE_BASE) {
        lock_page_touched = true;
        return false;
    }
    if (addr < BL_APP_BASE || (addr % BL_PAGE_SIZE) != 0u || (n % BL_PAGE_SIZE) != 0u) return false;
    memset(sim_flash + addr, 0xFF, n);
    return true;
}

bool bl_port_write(uint32_t addr, const uint8_t *data, uint32_t n)
{
    if (addr + n > BL_LOCK_PAGE_BASE) {
        lock_page_touched = true;
        return false;
    }
    if (!data || n == 0u || addr < BL_APP_BASE || (addr & 1u) != 0u) return false;
    /* Simulate NOR Flash: can only clear bits (1 -> 0) */
    for (uint32_t i = 0; i < n; ++i) {
        if ((sim_flash[addr + i] & data[i]) != data[i]) return false;
        sim_flash[addr + i] &= data[i];
    }
    return true;
}

/* ----------------------------------------------------------------------------
 * 1. Legacy PROWODKA Protocol Tests
 * ---------------------------------------------------------------------------- */
static void test_legacy_protocol(void)
{
    uso_parser_t p;
    memset(&p, 0, sizeof(p));

    assert(uso_parse(&p, 0xAAu, 10u).kind == USO_READY);
    assert(uso_parse(&p, 0x66u, 11u).kind == USO_NUMBER);
    assert(uso_parse(&p, 0xA1u, 12u).kind == USO_INFO);
    assert(uso_parse(&p, 0x71u, 13u).kind == USO_HP_ON);
    assert(uso_parse(&p, 0x72u, 14u).kind == USO_HP_OFF);
    assert(uso_parse(&p, 0x10u, 15u).kind == USO_STOP);

    /* 32-bit start: gain=3 (0x93), freq=0x10 (must NOT be interpreted as STOP!) */
    assert(uso_parse(&p, 0x93u, 20u).kind == USO_NONE);
    uso_event_t e = uso_parse(&p, 0x10u, 25u);
    assert(e.kind == USO_START && e.bits32 && e.gain == 3u && e.freq == 0x10u);

    /* 24-bit start: gain=5 (0x25), freq=0x06 */
    assert(uso_parse(&p, 0x25u, 30u).kind == USO_NONE);
    e = uso_parse(&p, 0x06u, 35u);
    assert(e.kind == USO_START && !e.bits32 && e.gain == 5u && e.freq == 0x06u);

    /* Bootloader magic sequence 08 12 34 56 78 */
    assert(uso_parse(&p, 0x08u, 100u).kind == USO_NONE);
    assert(uso_parse(&p, 0x12u, 110u).kind == USO_NONE);
    assert(uso_parse(&p, 0x34u, 120u).kind == USO_NONE);
    assert(uso_parse(&p, 0x56u, 130u).kind == USO_NONE);
    assert(uso_parse(&p, 0x78u, 140u).kind == USO_BOOT);

    /* Expired pending pair must not corrupt next single-byte command */
    assert(uso_parse(&p, 0x90u, 200u).kind == USO_NONE);
    assert(uso_parse(&p, 0xAAu, 350u).kind == USO_READY);

    /* Device number frame */
    uint8_t num[5];
    assert(uso_pack_number(num) == 5u);
    assert(num[0] == 0x01u && num[1] == 7u && num[2] == 0u && num[3] == 0u && num[4] == 0xFFu);

    /* Sample packing (24-bit, 32-bit, overflow trailer 0xFE) */
    uint8_t s6[6];
    assert(uso_pack_sample_ex(0x12345678, true, false, s6) == 6u);
    assert(s6[0] == 0u && s6[1] == 0x12u && s6[2] == 0x34u && s6[3] == 0x56u && s6[4] == 0x78u && s6[5] == 0xFFu);
    assert(uso_pack_sample_ex(0x12345678, true, true, s6) == 6u);
    assert(s6[5] == 0xFEu);
    assert(uso_pack_sample_ex(0x12345678, false, true, s6) == 5u);
    assert(s6[4] == 0xFEu);

    printf("[PASS] Legacy PROWODKA protocol\n");
}

/* ----------------------------------------------------------------------------
 * 2. TI ADS1282 31-bit Output Decode & Register Encoding Tests (SBAS418)
 * ---------------------------------------------------------------------------- */
static void test_ads1282_decode_and_regs(void)
{
    int32_t sample = 0;
    bool ovf = false;

    /* Zero: 0x00000000 -> normal */
    const uint8_t z[4] = { 0x00u, 0x00u, 0x00u, 0x00u };
    ads1282_decode_word(z, &sample, &ovf);
    assert(sample == 0 && !ovf);

    /* +Full-Scale: 0x7FFFFFFE (bit31=0, bit0=0) -> normal */
    const uint8_t pfs[4] = { 0x7Fu, 0xFFu, 0xFFu, 0xFEu };
    ads1282_decode_word(pfs, &sample, &ovf);
    assert(sample == 0x7FFFFFFE && !ovf);

    /* +Overrange: 0x7FFFFFFF (bit31=0, bit0=1) -> OVERRANGE */
    const uint8_t povf[4] = { 0x7Fu, 0xFFu, 0xFFu, 0xFFu };
    ads1282_decode_word(povf, &sample, &ovf);
    assert(sample == 0x7FFFFFFF && ovf);

    /* -1 LSB: 0xFFFFFFFF (bit31=1, bit0=1) -> normal */
    const uint8_t m1[4] = { 0xFFu, 0xFFu, 0xFFu, 0xFFu };
    ads1282_decode_word(m1, &sample, &ovf);
    assert(sample == -1 && !ovf);

    /* -Full-Scale: 0x80000001 (bit31=1, bit0=1) -> normal */
    const uint8_t nfs[4] = { 0x80u, 0x00u, 0x00u, 0x01u };
    ads1282_decode_word(nfs, &sample, &ovf);
    assert(sample == (int32_t)0x80000001u && !ovf);

    /* -Overrange: 0x80000000 (bit31=1, bit0=0) -> OVERRANGE */
    const uint8_t novf[4] = { 0x80u, 0x00u, 0x00u, 0x00u };
    ads1282_decode_word(novf, &sample, &ovf);
    assert(sample == (int32_t)0x80000000u && ovf);

    /* CONFIG0: 250 SPS (DR=0), High-Res (0x40), Sinc+FIR linear (PHASE=0, FILTR=10) -> 0x42 */
    assert(ads1282_encode_config0(ADS1282_DR_250, USO_V2_FLT_SINC4, false) == 0x42u);
    /* CONFIG0: 500 SPS (DR=1), High-Res (0x40), Sinc+FIR min-phase (PHASE=1, FILTR=10) -> 0x4E */
    assert(ads1282_encode_config0(ADS1282_DR_500, USO_V2_FLT_SINC3, false) == 0x4Eu);
    /* CONFIG1: AIN1 (000), CHOP=1 (0x08), PGA=x8 (3) -> 0x0B */
    assert(ads1282_encode_config1(USO_V2_MUX_AIN8_AIN9, true, 3u) == 0x0Bu);
    /* CONFIG1: SHORT_400R (010 -> 0x20), CHOP=0, PGA=x32 (5) -> 0x25 */
    assert(ads1282_encode_config1(USO_V2_MUX_SHORT, false, 5u) == 0x25u);

    printf("[PASS] TI ADS1282 31-bit decode & register encoding\n");
}

/* ----------------------------------------------------------------------------
 * 3. Protocol V2 Framing, ADS1282 Rate Mapping & 57600 UART Budget Guard
 * ---------------------------------------------------------------------------- */
static void test_v2_protocol_and_uart_budget(void)
{
    uso_v2_config_t cfg;
    uso_v2_start_rsp_t rsp;
    uso_v2_default_config(&cfg);

    /* Default 5.0 Hz carrier -> fixed 500.0 SPS, decim=1, fits 57600 baud */
    assert(uso_v2_resolve_config(&cfg, 4096000u, &rsp));
    assert(rsp.hw_fs_dhz == 5000u && rsp.effective_fs_dhz == 5000u && rsp.decimation == 1u);
    assert(uso_v2_estimate_wire_bps(rsp.effective_fs_dhz, rsp.batch_size) <= USO_UART_MAX_WIRE_BPS);

    /* Low carrier 1.5 Hz -> same fixed 500 SPS */
    cfg.carrier_freq_mhz = 1500u;
    assert(uso_v2_resolve_config(&cfg, 4096000u, &rsp));
    assert(rsp.hw_fs_dhz == 5000u && rsp.effective_fs_dhz == 5000u && rsp.decimation == 1u);

    /* High carrier 12.0 Hz -> 500.0 SPS, batch=10 (~3050 B/s <= 4800 B/s) */
    cfg.carrier_freq_mhz = 12000u;
    assert(uso_v2_resolve_config(&cfg, 4096000u, &rsp));
    assert(rsp.hw_fs_dhz == 5000u && rsp.effective_fs_dhz == 5000u && rsp.batch_size == 10u);
    assert(uso_v2_estimate_wire_bps(rsp.effective_fs_dhz, rsp.batch_size) <= 3100u);

    /* ADS1282 CHOP enabled must be accepted and keep exact Fs! */
    cfg.adc_flags = USO_V2_ADC_FLAG_CHOP | USO_V2_ADC_FLAG_VBIAS;
    assert(uso_v2_resolve_config(&cfg, 4096000u, &rsp));
    assert(rsp.effective_fs_dhz == 5000u);

    /* Explicit 1000 SPS with decim=1 MUST be rejected by 57600 baud UART budget! */
    uso_v2_default_config(&cfg);
    cfg.dr_code = USO_V2_DR_2400; /* 1000 SPS on ADS1282 */
    cfg.decimation = 1u;
    cfg.batch_size = 10u;
    assert(!uso_v2_resolve_config(&cfg, 4096000u, &rsp));

    /* Explicit 1000 SPS with decim=2 (-> 500 SPS) MUST succeed! */
    cfg.decimation = 2u;
    assert(uso_v2_resolve_config(&cfg, 4096000u, &rsp));
    assert(rsp.hw_fs_dhz == 10000u && rsp.effective_fs_dhz == 5000u);

    /* Unsupported ADS1262-only diag mux (TEMP) rejected; SHORT accepted */
    uso_v2_default_config(&cfg);
    cfg.inpmux = USO_V2_MUX_TEMP;
    assert(!uso_v2_resolve_config(&cfg, 4096000u, &rsp));
    cfg.inpmux = USO_V2_MUX_SHORT;
    assert(uso_v2_resolve_config(&cfg, 4096000u, &rsp));

    /* Manual SINC1 (Sinc-only >= 8000 SPS) MUST be rejected; AUTO normalizes SINC1 -> SINC4 */
    uso_v2_default_config(&cfg);
    cfg.dr_code = USO_V2_DR_400;
    cfg.adc_filter = USO_V2_FLT_SINC1;
    assert(!uso_v2_resolve_config(&cfg, 4096000u, &rsp));
    cfg.dr_code = USO_V2_DR_AUTO;
    assert(uso_v2_resolve_config(&cfg, 4096000u, &rsp));
    assert(rsp.adc_filter == USO_V2_FLT_SINC4 && rsp.effective_fs_dhz == 5000u);

    /* LEGACY10 LPF allowed at 250 Hz, rejected at 500 Hz */
    uso_v2_default_config(&cfg);
    cfg.dr_code = USO_V2_DR_400; /* 250 Hz */
    cfg.dsp_lpf_mode = USO_V2_LPF_LEGACY10;
    assert(uso_v2_resolve_config(&cfg, 4096000u, &rsp));
    cfg.dr_code = USO_V2_DR_1200; /* 500 Hz */
    assert(!uso_v2_resolve_config(&cfg, 4096000u, &rsp));

    /* Round-trip wire frame + CRC-16 + MSG_DATA_BATCH + parser */
    uso_v2_batch_t b;
    memset(&b, 0, sizeof(b));
    b.timestamp_ms = 123456u;
    b.first_sample_idx = 42u;
    b.effective_fs_dhz = 2500u;
    b.flags = USO_V2_BATCH_CHOP_ACTIVE | USO_V2_BATCH_HPF_ACTIVE;
    b.pga_gain = 3u;
    b.sample_count = 4u;
    b.samples[0] = 100000;
    b.samples[1] = -200000;
    b.samples[2] = 0x7FFFFFFE;
    b.samples[3] = (int32_t)0x80000001u;

    uint8_t wire[USO_V2_MAX_FRAME];
    unsigned wlen = uso_v2_encode_batch(99u, &b, wire);
    assert(wlen == 9u + 12u + 16u);

    uso_v2_parser_t vp;
    uso_v2_parser_init(&vp, USO_V2_MAGIC_TX0, USO_V2_MAGIC_TX1);
    uso_v2_frame_t frame;
    uso_v2_parse_res_t res = USO_V2_PARSE_NONE;
    for (unsigned i = 0; i < wlen; ++i) {
        res = uso_v2_parser_feed(&vp, wire[i], 100u + i, 250u, &frame);
    }
    assert(res == USO_V2_PARSE_FRAME && frame.msg_type == USO_V2_MSG_DATA_BATCH && frame.seq == 99u);

    uso_v2_batch_t b2;
    assert(uso_v2_unpack_batch(frame.payload, frame.payload_len, &b2));
    assert(b2.timestamp_ms == b.timestamp_ms && b2.first_sample_idx == 42u);
    assert(b2.sample_count == 4u && b2.samples[1] == -200000 && b2.samples[3] == (int32_t)0x80000001u);

    /* Corrupt 1 byte -> BAD_CRC */
    wire[10] ^= 0x55u;
    for (unsigned i = 0; i < wlen; ++i) {
        res = uso_v2_parser_feed(&vp, wire[i], 200u + i, 250u, &frame);
    }
    assert(res == USO_V2_PARSE_BAD_CRC && vp.crc_errors == 1u);

    /* Saved ProvodkaNG AUTO + Legacy10 settings must start at every carrier.
     * Explicit incompatible rates must still be rejected. */
    uso_v2_default_config(&cfg);
    cfg.dsp_lpf_mode = USO_V2_LPF_LEGACY10;
    const uint16_t carriers[] = {1800u, 2500u, 3600u, 5000u, 7000u, 10000u, 16000u};
    for (unsigned i = 0; i < sizeof(carriers) / sizeof(carriers[0]); ++i) {
        uso_v2_start_rsp_t resolved;
        cfg.carrier_freq_mhz = carriers[i];
        assert(uso_v2_resolve_config(&cfg, 4096000u, &resolved));
        assert(resolved.hw_fs_dhz == 5000u && resolved.effective_fs_dhz == 5000u);
        assert(resolved.decimation == 1u);
    }
    uso_v2_start_rsp_t resolved;
    cfg.dr_code = USO_V2_DR_1200;
    assert(!uso_v2_resolve_config(&cfg, 4096000u, &resolved));
    cfg.dr_code = USO_V2_DR_AUTO;
    cfg.dsp_lpf_mode = USO_V2_LPF_BUTTER4;
    assert(uso_v2_resolve_config(&cfg, 4096000u, &resolved));
    assert(resolved.hw_fs_dhz == 5000u);

    printf("[PASS] Protocol V2 framing, ADS1282 rate map & 57600 UART guard\n");
}

/* ----------------------------------------------------------------------------
 * 4. 250 Hz Butterworth-10 + Dynamic Butter4 + HPF + Decimation DSP Tests
 * ---------------------------------------------------------------------------- */
static double measure_filter_gain(uso_filter_t *f, double freq_hz, double fs_hz)
{
    double amp = 10000000.0;
    double peak = 0.0;
    int total = (int)(fs_hz * 4.0);
    int settle = (int)(fs_hz * 2.0);
    for (int n = 0; n < total; ++n) {
        int32_t x = (int32_t)llround(amp * sin(2.0 * M_PI * freq_hz * (double)n / fs_hz));
        int32_t y = uso_filter_step(f, x);
        if (n >= settle) {
            double ay = fabs((double)y);
            if (ay > peak) peak = ay;
        }
    }
    return peak / amp;
}

static void test_dsp_250hz(void)
{
    uso_filter_t f;
    /* Code 0x00 -> 20.0 Hz Butter10 @ Fs = 250 Hz */
    assert(uso_filter_init(&f, 0x00u, false));
    double pass_gain = measure_filter_gain(&f, 5.0, 250.0);
    assert(pass_gain > 0.99 && pass_gain < 1.01);

    assert(uso_filter_init(&f, 0x00u, false));
    double fc_gain = measure_filter_gain(&f, 20.0, 250.0);
    assert(fabs(fc_gain - 0.7071) < 0.015); /* -3 dB at 20.0 Hz */

    assert(uso_filter_init(&f, 0x00u, false));
    double stop_gain = measure_filter_gain(&f, 45.0, 250.0);
    assert(stop_gain < 0.001); /* > 60 dB attenuation */

    /* Code 0x16 -> 2.0 Hz Butter10 @ Fs = 250 Hz */
    assert(uso_filter_init(&f, 0x16u, false));
    double fc2 = measure_filter_gain(&f, 2.0, 250.0);
    assert(fabs(fc2 - 0.7071) < 0.02);

    /* HPF 0.1 Hz (tau = 1.59 s = 398 samples @ 250 Hz) blocks DC by > 86 dB after 10*tau */
    assert(uso_filter_init(&f, 0x00u, true));
    int32_t last = 0;
    for (int i = 0; i < 4000; ++i) last = uso_filter_step(&f, 100000000);
    assert(abs(last) < 10000);

    /* V2 dynamic Butter4 + decimation by 4 */
    assert(uso_filter_init_ex(&f, 250.0, USO_V2_LPF_BUTTER4, 10.0, 0.0, 4u));
    int emitted = 0;
    int32_t out = 0;
    bool clipped = false;
    for (int i = 0; i < 400; ++i) {
        if (uso_filter_step_ex(&f, 1000000, &out, &clipped)) {
            ++emitted;
        }
    }
    assert(emitted == 100 && !clipped && abs(out - 1000000) < 1000);

    printf("[PASS] 250 Hz Butterworth-10, HPF, Butter4 & decimation DSP\n");
}

/* ----------------------------------------------------------------------------
 * 5. UBL1/UBR1 Bootloader End-to-End Test + Lock Word Page Protection Test
 * ---------------------------------------------------------------------------- */
static uint16_t send_bl(bl_state_t *st, bl_replay_t *rep, uint8_t cmd, uint16_t seq,
                        const uint8_t *payload, uint16_t plen, uint8_t *rsp_out)
{
    uint8_t req[BL_FRAME_MAX];
    memcpy(req, "UBL1", 4u);
    req[4] = cmd;
    req[5] = (uint8_t)(seq & 0xFFu);
    req[6] = (uint8_t)(seq >> 8);
    req[7] = (uint8_t)(plen & 0xFFu);
    req[8] = (uint8_t)(plen >> 8);
    if (plen > 0u) memcpy(req + 9, payload, plen);
    bl_put32(req + 9 + plen, bl_crc32(req, (size_t)(9u + plen)));
    uint16_t total = (uint16_t)(13u + plen);

    bl_parser_t p;
    memset(&p, 0, sizeof(p));
    bool got = false;
    for (uint16_t i = 0; i < total; ++i) {
        got = bl_feed(&p, req[i], 10u);
    }
    assert(got);
    return bl_dispatch(st, rep, p.data, rsp_out);
}

static void test_bootloader_end_to_end(void)
{
    sim_flash_reset();
    bl_state_t st;
    bl_replay_t rep;
    memset(&st, 0, sizeof(st));
    memset(&rep, 0, sizeof(rep));

    uint8_t rsp[64];
    /* 1. HELLO reports SiM3U166 layout (0x00004000, 238 KB, 1024 B page, valid=0) */
    uint16_t rlen = send_bl(&st, &rep, BL_HELLO, 1u, NULL, 0u, rsp);
    assert(rlen == 13u + 19u);
    assert(rsp[9] == BL_OK && rsp[10] == 1u);
    assert(bl_get32(rsp + 11) == BL_APP_BASE);
    assert(bl_get32(rsp + 15) == BL_APP_MAX);
    assert(bl_get32(rsp + 19) == BL_PAGE_SIZE);
    assert(bl_get32(rsp + 23) == BL_CHUNK_MAX);
    assert(rsp[27] == 0u); /* No valid app yet */

    /* 2. Build a synthetic valid app image (517 bytes — odd length to test odd final halfword!) */
    uint8_t app[517];
    memset(app, 0xA5, sizeof(app));
    bl_put32(app + 0, BL_MAILBOX_ADDR);        /* Valid initial SP = 0x20007FF8 */
    bl_put32(app + 4, (BL_APP_BASE + 0x100u) | 1u); /* Valid Thumb Reset_Handler */
    uint32_t app_crc = bl_crc32(app, sizeof(app));

    /* 3. BEGIN */
    uint8_t beg[8];
    bl_put32(beg + 0, sizeof(app));
    bl_put32(beg + 4, app_crc);
    rlen = send_bl(&st, &rep, BL_BEGIN, 2u, beg, 8u, rsp);
    assert(rlen == 14u && rsp[9] == BL_OK);

    /* 4. WRITE chunks (including replay test of chunk 0!) */
    uint16_t seq = 3u;
    for (uint32_t off = 0u; off < sizeof(app); off += BL_CHUNK_MAX) {
        uint32_t chunk = sizeof(app) - off;
        if (chunk > BL_CHUNK_MAX) chunk = BL_CHUNK_MAX;
        uint8_t wbuf[BL_PAYLOAD_MAX];
        bl_put32(wbuf, off);
        memcpy(wbuf + 4, app + off, chunk);
        rlen = send_bl(&st, &rep, BL_WRITE, seq, wbuf, (uint16_t)(4u + chunk), rsp);
        assert(rlen == 18u && rsp[9] == BL_OK && bl_get32(rsp + 10) == off + chunk);
        if (off == 0u) {
            /* Exact retry with same seq must return cached OK without failing NOR write! */
            rlen = send_bl(&st, &rep, BL_WRITE, seq, wbuf, (uint16_t)(4u + chunk), rsp);
            assert(rlen == 18u && rsp[9] == BL_OK && bl_get32(rsp + 10) == chunk);
        }
        ++seq;
    }

    /* 5. FINISH commits metadata at 0x0003F800 */
    rlen = send_bl(&st, &rep, BL_FINISH, seq++, NULL, 0u, rsp);
    assert(rlen == 14u && rsp[9] == BL_OK);
    assert(bl_image_valid());

    /* 6. RUN succeeds */
    rlen = send_bl(&st, &rep, BL_RUN, seq++, NULL, 0u, rsp);
    assert(rlen == 14u && rsp[9] == BL_OK && st.run);

    /* 7. CRITICAL: Verify Lock Word page 0x0003FC00..0x0003FFFF was NEVER touched! */
    assert(!lock_page_touched);
    for (uint32_t a = BL_LOCK_PAGE_BASE; a < sizeof(sim_flash); ++a) {
        assert(sim_flash[a] == 0xFFu);
    }
    /* Explicit guard check: direct write/erase to Lock Page must fail */
    assert(!bl_port_erase(BL_LOCK_PAGE_BASE, BL_PAGE_SIZE));
    assert(lock_page_touched);

    printf("[PASS] UBL1/UBR1 bootloader + Lock Word page protection\n");
}

static void test_fixed_working_profile(void)
{
    const uint16_t carriers[] = {1800,2500,3600,5000,7000,10000,16000};
    const uint32_t clocks[] = {4096000u};
    const uint16_t rates[] = {5000u};
    for (unsigned c=0; c<sizeof(clocks)/sizeof(clocks[0]); ++c) {
        for (unsigned i=0; i<sizeof(carriers)/sizeof(carriers[0]); ++i) {
            uso_v2_config_t cfg;
            uso_v2_start_rsp_t rsp;
            uso_v2_default_config(&cfg);
            assert(cfg.pga_gain == 0);
            cfg.carrier_freq_mhz = carriers[i];
            cfg.decimation = 4;
            cfg.adc_filter = USO_V2_FLT_SINC3;
            cfg.dsp_lpf_mode = USO_V2_LPF_LEGACY10;
            cfg.dsp_hpf_cutoff_mhz = 100;
            assert(uso_v2_resolve_config(&cfg, clocks[c], &rsp));
            assert(rsp.hw_fs_dhz == rates[c] && rsp.effective_fs_dhz == rates[c]);
            assert(rsp.decimation == 1 && rsp.adc_filter == USO_V2_FLT_SINC4);
            uso_v2_apply_working_profile(&cfg);
            assert(cfg.dr_code == USO_V2_DR_AUTO && cfg.decimation == 1);
            assert(cfg.dsp_lpf_mode == USO_V2_LPF_BYPASS && cfg.dsp_hpf_cutoff_mhz == 0);
            uso_filter_t filter;
            int32_t output;
            bool clipped;
            assert(uso_filter_init_ex(&filter, rates[c]/10.0, cfg.dsp_lpf_mode, 0, 0, 1));
            assert(uso_filter_step_ex(&filter, 123456789, &output, &clipped));
            assert(output == 123456789 && !clipped);
        }
    }
    printf("[PASS] fixed raw working profile, all carriers and supported clocks\n");
}

int main(void)
{
    test_fixed_working_profile();
    test_legacy_protocol();
    test_ads1282_decode_and_regs();
    test_v2_protocol_and_uart_budget();
    test_dsp_250hz();
    test_bootloader_end_to_end();
    printf("ALL USO32-2 TESTS PASSED!\n");
    return 0;
}
