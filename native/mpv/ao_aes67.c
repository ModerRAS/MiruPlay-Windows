/*
 * AES67 / ST 2110-30 audio output for MiruPlay's libmpv.
 *
 * This file is part of mpv's Windows audio output drivers and is distributed
 * under GPL-3.0-or-later. It contains no DSP: ao_read_data() returns PCM after
 * mpv's existing filter chain. Network timing, RTP, SAP/SDP and the sample
 * clock servo are provided by the Apache-2.0 aes67-tx crate through
 * aes67_tx_ffi.dll, which must be deployed next to libmpv-2.dll.
 */

#include <windows.h>
#include <stdatomic.h>
#include <stdint.h>
#include <string.h>
#include <wchar.h>

#include "audio/format.h"
#include "audio/out/ao.h"
#include "audio/out/internal.h"
#include "common/common.h"
#include "common/msg.h"
#include "options/m_option.h"
#include "osdep/threads.h"
#include "osdep/timer.h"

#define AES67_ABI_VERSION 3u
#define AES67_BLOCK_FRAMES 480
#define AES67_MAX_CHANNELS 64
#define AES67_OK 0
#define AES67_ERR_QUEUE_FULL -6
#define AES67_ERR_JOIN_TIMEOUT -8

typedef struct aes67_tx_sender aes67_tx_sender;

typedef struct aes67_tx_config {
    uint32_t struct_size;
    uint32_t abi_version;
    const char *name;
    uint32_t layout;
    const char *interface_ipv4;
    const char *destination_ipv4;
    uint32_t port;
    uint32_t ttl;
    uint32_t encoding;
    uint32_t packet_time_us;
    uint32_t sap;
    uint32_t sap_interval_ms;
    uint32_t lock_timeout_ms;
    uint32_t ptp_domain;
    uint32_t payload_type;
    uint32_t channel_count;
    const char *const *channel_labels;
    uint32_t channel_label_count;
} aes67_tx_config;

typedef struct aes67_tx_counters {
    uint32_t struct_size;
    uint32_t locked;
    uint32_t timestamping;
    uint64_t packets;
    uint64_t silent;
    uint64_t dropped;
    uint64_t late;
    uint64_t errors;
    uint64_t bytes;
    double offset_ns;
    double rate_ppm;
    double fit_rms_ns;
    uint64_t resyncs;
    uint64_t queued_frames;
    uint64_t capacity_frames;
} aes67_tx_counters;

typedef struct aes67_api {
    uint32_t (*abi_version)(void);
    int32_t (*create)(const aes67_tx_config *, aes67_tx_sender **, char *, size_t);
    int32_t (*submit)(aes67_tx_sender *, uint64_t, const float *, size_t);
    int32_t (*poll_event)(aes67_tx_sender *, uint32_t *, int32_t *, int32_t *);
    int32_t (*sdp)(aes67_tx_sender *, uint32_t, char *, size_t *);
    int32_t (*counters)(aes67_tx_sender *, aes67_tx_counters *);
    int32_t (*stop)(aes67_tx_sender *, uint32_t);
    void (*destroy)(aes67_tx_sender *);
} aes67_api;

struct priv {
    char *library;
    char *iface;
    char *destination;
    int port;
    int ttl;
    int encoding;
    int packet_time_us;
    bool sap;
    int sap_interval_ms;
    int lock_timeout_ms;
    int output_delay_ms;
    int ptp_domain;
    int payload_type;

    HMODULE module;
    aes67_api api;
    aes67_tx_sender *sender;
    mp_thread thread;
    bool thread_started;
    mp_mutex lock;
    mp_cond wakeup;
    atomic_bool active;
    atomic_bool stop;
    atomic_bool reload_requested;
    float pcm[AES67_BLOCK_FRAMES * AES67_MAX_CHANNELS];
};

static const struct priv aes67_defaults = {
    .destination = "239.69.0.1",
    .port = 5004,
    .ttl = 32,
    .encoding = 0,
    .packet_time_us = 1000,
    .sap = false,
    .sap_interval_ms = 30000,
    .lock_timeout_ms = 8000,
    .output_delay_ms = 20,
    .ptp_domain = 0,
    .payload_type = 97,
};

static bool load_symbol(struct ao *ao, struct priv *p, const char *name, void *target, size_t target_size)
{
    FARPROC symbol = GetProcAddress(p->module, name);
    if (!symbol || target_size != sizeof(symbol)) {
        MP_ERR(ao, "aes67_tx_ffi.dll does not export %s\n", name);
        return false;
    }
    memcpy(target, &symbol, sizeof(symbol));
    return true;
}

#define LOAD_SYMBOL(field, symbol) \
    do { \
        if (!load_symbol(ao, p, symbol, &p->api.field, sizeof(p->api.field))) \
            goto fail; \
    } while (0)

static bool load_api(struct ao *ao, struct priv *p)
{
    wchar_t path[32768];
    if (p->library && p->library[0]) {
        p->module = LoadLibraryA(p->library);
        if (!p->module)
            MP_ERR(ao, "could not load configured AES67 bridge '%s' (Windows error %lu)\n",
                   p->library, GetLastError());
    } else {
        HMODULE mpv_module = NULL;
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                                GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                                (LPCWSTR)(const void *)&load_api, &mpv_module)) {
            MP_ERR(ao, "could not locate libmpv module (Windows error %lu)\n", GetLastError());
            return false;
        }
        DWORD length = GetModuleFileNameW(mpv_module, path, (DWORD)(sizeof(path) / sizeof(path[0])));
        if (length == 0 || length >= sizeof(path) / sizeof(path[0]) - 24) {
            MP_ERR(ao, "could not resolve the directory containing libmpv\n");
            return false;
        }
        wchar_t *slash = wcsrchr(path, L'\\');
        if (!slash) {
            MP_ERR(ao, "could not resolve the directory containing libmpv\n");
            return false;
        }
        const wchar_t bridge[] = L"aes67_tx_ffi.dll";
        if ((size_t)(slash + 1 - path) + sizeof(bridge) / sizeof(bridge[0]) > sizeof(path) / sizeof(path[0])) {
            MP_ERR(ao, "libmpv path is too long to locate the AES67 bridge\n");
            return false;
        }
        wcscpy(slash + 1, bridge);
        p->module = LoadLibraryExW(path, NULL, LOAD_WITH_ALTERED_SEARCH_PATH);
        if (!p->module)
            MP_ERR(ao, "could not load aes67_tx_ffi.dll next to libmpv (Windows error %lu); install a MiruPlay AES67-enabled libmpv build\n",
                   GetLastError());
    }
    if (!p->module)
        return false;
    LOAD_SYMBOL(abi_version, "aes67_tx_abi_version");
    LOAD_SYMBOL(create, "aes67_tx_sender_create");
    LOAD_SYMBOL(submit, "aes67_tx_sender_submit");
    LOAD_SYMBOL(poll_event, "aes67_tx_sender_poll_event");
    LOAD_SYMBOL(sdp, "aes67_tx_sender_sdp");
    LOAD_SYMBOL(counters, "aes67_tx_sender_counters");
    LOAD_SYMBOL(stop, "aes67_tx_sender_stop");
    LOAD_SYMBOL(destroy, "aes67_tx_sender_destroy");
    if (p->api.abi_version() != AES67_ABI_VERSION) {
        MP_ERR(ao, "aes67_tx_ffi.dll ABI mismatch (need %u, got %u)\n",
               AES67_ABI_VERSION, p->api.abi_version());
        goto fail;
    }
    return true;
fail:
    FreeLibrary(p->module);
    p->module = NULL;
    return false;
}

#undef LOAD_SYMBOL

/* Returns the legacy preset id (1/2/6/8) when the negotiated map is one of
 * the standard layouts whose SDP labels and 7.1 reorder are defined, or 0 for
 * any other layout. ABI 3 carries those as an explicit channel count. */
static int select_layout(struct ao *ao)
{
    const struct mp_chmap mono = MP_CHMAP_INIT_MONO;
    const struct mp_chmap stereo = MP_CHMAP_INIT_STEREO;
    const struct mp_chmap surround51 = MP_CHMAP6(FL, FR, FC, LFE, BL, BR);
    const struct mp_chmap surround71 = MP_CHMAP8(FL, FR, FC, LFE, BL, BR, SL, SR);
    if (ao->channels.num < 1 || ao->channels.num > AES67_MAX_CHANNELS) {
        MP_ERR(ao, "AES67 output supports 1..%d channels; got %s\n", AES67_MAX_CHANNELS,
               mp_chmap_to_str(&ao->channels));
        return 0;
    }
    if (mp_chmap_equals(&ao->channels, &mono))
        return 1;
    if (mp_chmap_equals(&ao->channels, &stereo))
        return 2;
    if (mp_chmap_equals(&ao->channels, &surround51))
        return 6;
    if (mp_chmap_equals(&ao->channels, &surround71))
        return 8;
    return 0;
}

static void request_reload_once(struct ao *ao, struct priv *p, const char *reason, int code)
{
    MP_ERR(ao, "AES67 output failed: %s (code %d)\n", reason, code);
    if (!atomic_exchange(&p->reload_requested, true))
        ao_request_reload(ao);
}

static void poll_events(struct ao *ao, struct priv *p)
{
    uint32_t kind = 0;
    int32_t code = 0, detail = 0;
    while (p->api.poll_event(p->sender, &kind, &code, &detail) == 1) {
        switch (kind) {
        case 1:
            MP_INFO(ao, "AES67 transmitter started (PTP locked, %d ch, 48 kHz, %d us ptime, PT %d)\n",
                    ao->channels.num, p->packet_time_us, p->payload_type);
            break;
        case 4:
            request_reload_once(ao, p, "PTP lock lost", code);
            break;
        case 2:
            request_reload_once(ao, p, "transmitter worker exited", code);
            break;
        default:
            break;
        }
    }
}

static void wait_until(struct ao *ao, struct priv *p, int64_t deadline)
{
    mp_mutex_lock(&p->lock);
    while (!atomic_load(&p->stop)) {
        int64_t remaining = deadline - mp_time_ns();
        if (remaining <= 0)
            break;
        mp_cond_timedwait(&p->wakeup, &p->lock, remaining);
    }
    mp_mutex_unlock(&p->lock);
}

static MP_THREAD_VOID feeder_thread(void *data)
{
    struct ao *ao = data;
    struct priv *p = ao->priv;
    mp_mutex_lock(&p->lock);
    while (!atomic_load(&p->stop) && !atomic_load(&p->active))
        mp_cond_wait(&p->wakeup, &p->lock);
    mp_mutex_unlock(&p->lock);
    if (atomic_load(&p->stop))
        MP_THREAD_RETURN();

    const int64_t block_ns = MP_TIME_MS_TO_NS(10);
    const int64_t downstream_ns = MP_TIME_MS_TO_NS(p->output_delay_ms);
    uint64_t first_frame = 0;
    int64_t deadline = mp_time_ns();
    bool eof_reported = false;

    while (!atomic_load(&p->stop)) {
        wait_until(ao, p, deadline);
        if (atomic_load(&p->stop))
            break;
        int64_t now = mp_time_ns();
        int64_t block_start = MPMAX(now, deadline);
        int64_t out_time_ns = block_start + block_ns + downstream_ns;
        void *planes[1] = { p->pcm };
        bool eof = false;
        ao_read_data(ao, planes, AES67_BLOCK_FRAMES, out_time_ns, &eof, true, true);
        if (eof && !eof_reported) {
            ao_stop_streaming(ao);
            eof_reported = true;
        } else if (!eof) {
            eof_reported = false;
        }

        int32_t rc = p->api.submit(p->sender, first_frame, p->pcm, AES67_BLOCK_FRAMES);
        if (rc == AES67_ERR_QUEUE_FULL) {
            /* Keep the same block and frame index: never turn a late wakeup
             * into skipped samples or a forward jump of the RTP timeline. */
            int64_t retry_deadline = mp_time_ns() + MP_TIME_MS_TO_NS(500);
            while (rc == AES67_ERR_QUEUE_FULL && !atomic_load(&p->stop) && mp_time_ns() < retry_deadline) {
                mp_sleep_ns(MP_TIME_MS_TO_NS(1));
                rc = p->api.submit(p->sender, first_frame, p->pcm, AES67_BLOCK_FRAMES);
            }
        }
        if (rc != AES67_OK) {
            if (!atomic_load(&p->stop)) {
                request_reload_once(ao, p, "PCM submission failed", rc);
            }
            break;
        }
        first_frame += AES67_BLOCK_FRAMES;
        deadline += block_ns;
        if (deadline < now - MP_TIME_MS_TO_NS(50))
            deadline = now + block_ns;
        poll_events(ao, p);
    }
    MP_THREAD_RETURN();
}

static int audio_init(struct ao *ao)
{
    struct priv *p = ao->priv;
    if (!p->iface || !p->iface[0]) {
        MP_ERR(ao, "AES67 output requires --ao-aes67-interface=<local IPv4 address>\n");
        return -1;
    }
    if (!p->destination || !p->destination[0]) {
        MP_ERR(ao, "AES67 output requires a non-empty RTP destination\n");
        return -1;
    }
    ao->samplerate = 48000;
    ao->format = AF_FORMAT_FLOAT;
    if (ao->channels.num < 1 || ao->channels.num > AES67_MAX_CHANNELS) {
        MP_ERR(ao, "AES67 output supports 1..%d channels; got %d\n",
               AES67_MAX_CHANNELS, ao->channels.num);
        return -1;
    }
    int layout = select_layout(ao);
    if (layout < 0)
        return -1;
    if (!load_api(ao, p))
        return -1;

    aes67_tx_config config = {
        .struct_size = sizeof(config),
        .abi_version = AES67_ABI_VERSION,
        .name = "MiruPlay",
        .layout = (uint32_t)layout,
        .interface_ipv4 = p->iface,
        .destination_ipv4 = p->destination,
        .port = (uint32_t)p->port,
        .ttl = (uint32_t)p->ttl,
        .encoding = (uint32_t)p->encoding,
        .packet_time_us = (uint32_t)p->packet_time_us,
        .sap = (uint32_t)p->sap,
        .sap_interval_ms = (uint32_t)p->sap_interval_ms,
        .lock_timeout_ms = (uint32_t)p->lock_timeout_ms,
        .ptp_domain = (uint32_t)p->ptp_domain,
        .payload_type = (uint32_t)p->payload_type,
        /* Standard maps keep the preset (SDP labels + 7.1 reorder); anything
         * else is an explicit count so a spatial layout reaches the wire. */
        .channel_count = layout ? 0u : (uint32_t)ao->channels.num,
        .channel_labels = NULL,
        .channel_label_count = 0,
    };
    char error[512] = { 0 };
    MP_INFO(ao, "waiting up to %d ms for PTP lock on %s for AES67 RTP %s:%d (%s, %d ch)\n",
            p->lock_timeout_ms, p->iface, p->destination, p->port,
            p->encoding == 1 ? "L16" : "L24", ao->channels.num);
    int32_t rc = p->api.create(&config, &p->sender, error, sizeof(error));
    if (rc != AES67_OK || !p->sender) {
        MP_ERR(ao, "could not start AES67 transmitter: %s (code %d). Check the local interface, PTP grandmaster/domain, and multicast routing; no local audio fallback is attempted.\n",
               error[0] ? error : "unknown error", rc);
        p->sender = NULL;
        FreeLibrary(p->module);
        p->module = NULL;
        return -1;
    }
    char sdp[4096];
    size_t sdp_len = sizeof(sdp);
    if (p->api.sdp(p->sender, 0, sdp, &sdp_len) == AES67_OK)
        MP_VERBOSE(ao, "AES67 SDP:\n%s\n", sdp);
    atomic_store(&p->active, false);
    atomic_store(&p->stop, false);
    atomic_store(&p->reload_requested, false);
    mp_mutex_init(&p->lock);
    mp_cond_init(&p->wakeup);
    if (mp_thread_create(&p->thread, feeder_thread, ao)) {
        MP_ERR(ao, "could not create AES67 feeder thread\n");
        p->api.stop(p->sender, 2000);
        p->api.destroy(p->sender);
        p->sender = NULL;
        FreeLibrary(p->module);
        p->module = NULL;
        return -1;
    }
    p->thread_started = true;
    return 0;
}

static void audio_start(struct ao *ao)
{
    struct priv *p = ao->priv;
    mp_mutex_lock(&p->lock);
    atomic_store(&p->active, true);
    mp_cond_broadcast(&p->wakeup);
    mp_mutex_unlock(&p->lock);
}

static void audio_uninit(struct ao *ao)
{
    struct priv *p = ao->priv;
    if (p->thread_started) {
        mp_mutex_lock(&p->lock);
        atomic_store(&p->stop, true);
        mp_cond_broadcast(&p->wakeup);
        mp_mutex_unlock(&p->lock);
        mp_thread_join(p->thread);
        p->thread_started = false;
    }
    bool can_unload = true;
    if (p->sender) {
        int32_t rc = p->api.stop(p->sender, 3000);
        if (rc == AES67_ERR_JOIN_TIMEOUT) {
            MP_ERR(ao, "AES67 sender did not stop within 3 s; keeping bridge loaded until its worker exits\n");
            can_unload = false;
        }
        p->api.destroy(p->sender);
        p->sender = NULL;
    }
    if (p->module && can_unload) {
        FreeLibrary(p->module);
        p->module = NULL;
    }
}

#define OPT_BASE_STRUCT struct priv

const struct ao_driver audio_out_aes67 = {
    .description = "AES67 / ST 2110-30 network audio (aes67-tx)",
    .name = "aes67",
    .init = audio_init,
    .uninit = audio_uninit,
    .start = audio_start,
    .priv_size = sizeof(struct priv),
    .priv_defaults = &aes67_defaults,
    .options_prefix = "ao-aes67",
    .options = (const struct m_option[]) {
        {"library", OPT_STRING(library)}, // optional diagnostic override
        {"interface", OPT_STRING(iface)},
        {"destination", OPT_STRING(destination)},
        {"port", OPT_INT(port), M_RANGE(1024, 65534)},
        {"ttl", OPT_INT(ttl), M_RANGE(1, 255)},
        {"encoding", OPT_CHOICE(encoding, {"l24", 0}, {"l16", 1})},
        {"packet-time-us", OPT_CHOICE(packet_time_us, {"1000", 1000}, {"4000", 4000})},
        {"sap", OPT_BOOL(sap)},
        {"sap-interval-ms", OPT_INT(sap_interval_ms), M_RANGE(1000, 300000)},
        {"lock-timeout-ms", OPT_INT(lock_timeout_ms), M_RANGE(100, 120000)},
        // Estimated time from the end of the returned PCM block to the
        // receiver's audible output beyond this AO's own 10 ms block. Start
        // with a conservative value and calibrate against the real receiver.
        {"output-delay-ms", OPT_INT(output_delay_ms), M_RANGE(0, 5000)},
        {"ptp-domain", OPT_INT(ptp_domain), M_RANGE(0, 127)},
        {"payload-type", OPT_INT(payload_type), M_RANGE(96, 127)},
        {0}
    },
};
