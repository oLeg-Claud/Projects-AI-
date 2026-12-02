#include "boot_wire.h"
#include <string.h>

bool bl_feed(bl_parser_t *p, uint8_t byte, uint32_t now)
{
    static const uint8_t magic[] = { 'U', 'B', 'L', '1' };
    if (p->used && (uint32_t)(now - p->since) >= 1000u) p->used = 0u;
    if (!p->used) {
        p->needed = 0u;
        p->since = now;
    }
    if (p->used < 4u && byte != magic[p->used]) {
        p->used = (byte == magic[0]) ? 1u : 0u;
        p->data[0] = byte;
        p->since = now;
        return false;
    }
    p->data[p->used++] = byte;
    if (p->used == 9u) {
        uint16_t len = (uint16_t)((uint16_t)p->data[7] | ((uint16_t)p->data[8] << 8));
        if (len > BL_PAYLOAD_MAX) {
            p->used = 0u;
            return false;
        }
        p->needed = (uint16_t)(9u + len + 4u);
    }
    if (p->needed && p->used == p->needed) {
        uint16_t size = p->used;
        p->used = 0u;
        return bl_crc32(p->data, size - 4u) == bl_get32(p->data + size - 4u);
    }
    return false;
}

uint16_t bl_frame(uint8_t *out, uint8_t cmd, uint16_t seq, const uint8_t *data, uint16_t n)
{
    if (n > BL_PAYLOAD_MAX) return 0u;
    memcpy(out, "UBR1", 4u);
    out[4] = (uint8_t)(cmd | 0x80u);
    out[5] = (uint8_t)(seq & 0xFFu);
    out[6] = (uint8_t)((seq >> 8) & 0xFFu);
    out[7] = (uint8_t)(n & 0xFFu);
    out[8] = (uint8_t)((n >> 8) & 0xFFu);
    if (n > 0u && data) memcpy(out + 9, data, n);
    bl_put32(out + 9 + n, bl_crc32(out, (size_t)(9u + n)));
    return (uint16_t)(13u + n);
}

uint16_t bl_dispatch(bl_state_t *s, bl_replay_t *cache, const uint8_t *f, uint8_t *out)
{
    uint16_t n = (uint16_t)((uint16_t)f[7] | ((uint16_t)f[8] << 8));
    uint16_t size = (uint16_t)(13u + n);
    uint16_t seq = (uint16_t)((uint16_t)f[5] | ((uint16_t)f[6] << 8));
    if (n > BL_PAYLOAD_MAX) return 0u;
    if (cache->valid && size == cache->request_size && memcmp(cache->request, f, size) == 0) {
        memcpy(out, cache->response, cache->response_size);
        return cache->response_size;
    }
    uint8_t payload[32];
    if (cache->valid && seq == (uint16_t)((uint16_t)cache->request[5] | ((uint16_t)cache->request[6] << 8))) {
        payload[0] = BL_BAD_REQUEST;
        return bl_frame(out, f[4], seq, payload, 1u);
    }
    uint16_t count = bl_handle(s, f[4], f + 9, n, payload);
    uint16_t total = bl_frame(out, f[4], seq, payload, count);
    memcpy(cache->request, f, size);
    cache->request_size = size;
    memcpy(cache->response, out, total);
    cache->response_size = total;
    cache->valid = true;
    return total;
}
