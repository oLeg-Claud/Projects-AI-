#include "protocol.h"
#include "dsp.h"
#include "uso_config.h"

unsigned uso_pack_number(uint8_t out[5])
{
    out[0] = 0x01u;
    out[1] = (uint8_t)USO_DEVICE_NUMBER;
    out[2] = 0u;
    out[3] = 0u;
    out[4] = 0xFFu;
    return 5u;
}

bool uso_event_allowed(uso_event_kind_t kind, bool streaming)
{
    return !streaming || (kind != USO_INFO && kind != USO_BOOT);
}

void uso_parse_expire(uso_parser_t *p, uint32_t now)
{
    if (p->pending && (uint32_t)(now - p->since) >= USO_COMMAND_TIMEOUT_MS) {
        p->pending = false;
    }
}

uso_event_t uso_parse(uso_parser_t *p, uint8_t byte, uint32_t now)
{
    uso_event_t e = { .kind = USO_NONE };
    uso_parse_expire(p, now);
    if (p->pending) {
        if (p->command == 0x08u) {
            p->key = (p->key << 8) | byte;
            if (++p->key_count == 4u) {
                p->pending = false;
                e.kind = (p->key == 0x12345678u) ? USO_BOOT : USO_INVALID;
            }
            return e;
        }
        p->pending = false;
        /* 0x10 is a valid frequency code when a frequency byte is expected, not STOP. */
        if (uso_frequency_index(byte) >= 0) {
            e.kind = USO_START;
            e.freq = byte;
            e.bits32 = (p->command >= 0x90u);
            e.gain = (uint8_t)(p->command - (e.bits32 ? 0x90u : 0x20u));
            return e;
        }
        e.kind = USO_INVALID;
        return e;
    }
    if ((byte >= 0x20u && byte <= 0x25u) || (byte >= 0x90u && byte <= 0x95u)) {
        p->command = byte;
        p->since = now;
        p->pending = true;
    } else if (byte == 0x08u) {
        p->command = byte;
        p->since = now;
        p->pending = true;
        p->key = 0u;
        p->key_count = 0u;
    } else {
        switch (byte) {
            case 0xA1u: e.kind = USO_INFO;    break;
            case 0xAAu: e.kind = USO_READY;   break;
            case 0x66u: e.kind = USO_NUMBER;  break;
            case 0x10u: e.kind = USO_STOP;    break;
            case 0x71u: e.kind = USO_HP_ON;   break;
            case 0x72u: e.kind = USO_HP_OFF;  break;
            default:    e.kind = USO_INVALID; break;
        }
    }
    return e;
}
