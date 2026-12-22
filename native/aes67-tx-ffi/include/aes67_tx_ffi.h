/* C ABI for miruplay-aes67-ffi. Keep in sync with src/lib.rs. */
#ifndef MIRUPLAY_AES67_TX_FFI_H
#define MIRUPLAY_AES67_TX_FFI_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define AES67_TX_ABI_VERSION 3u

/* Error codes. Negative values are failures. */
enum {
    AES67_TX_OK = 0,
    AES67_TX_ERR_ARGUMENT = -1,
    AES67_TX_ERR_CONFIG = -2,
    AES67_TX_ERR_INVALID_STATE = -3,
    AES67_TX_ERR_IO = -4,
    AES67_TX_ERR_LOCK_TIMEOUT = -5,
    AES67_TX_ERR_QUEUE_FULL = -6,
    AES67_TX_ERR_WORKER_FAILED = -7,
    AES67_TX_ERR_JOIN_TIMEOUT = -8,
    AES67_TX_ERR_BUFFER_TOO_SMALL = -9,
    AES67_TX_ERR_TIMESTAMPING_UNAVAILABLE = -10,
    AES67_TX_ERR_PANIC = -11,
    AES67_TX_ERR_OTHER = -12,
};

/* Standard channel layouts; the values are channel counts. Since ABI 3 a
 * caller with any other layout passes channel_count (1..=64) below and may
 * describe the channels with channel_labels instead of using these presets. */
enum {
    AES67_TX_LAYOUT_MONO = 1,
    AES67_TX_LAYOUT_STEREO = 2,
    AES67_TX_LAYOUT_51 = 6,
    AES67_TX_LAYOUT_71 = 8,
};

enum {
    AES67_TX_ENCODING_L24 = 0,
    AES67_TX_ENCODING_L16 = 1,
};

/* poll_event result kinds. */
enum {
    AES67_TX_EVENT_NONE = 0,
    AES67_TX_EVENT_STARTED = 1,
    AES67_TX_EVENT_SENDER_EXITED = 2,
    AES67_TX_EVENT_STOP_COMPLETE = 3,
    AES67_TX_EVENT_PTP_LOST = 4,
};

typedef struct aes67_tx_sender aes67_tx_sender;

/*
 * All strings are NUL-terminated UTF-8. interface_ipv4 is the local unicast
 * IPv4 address used for PTP and RTP and is required. destination_ipv4 may be
 * multicast or unicast. pcm passed to submit is interleaved native f32.
 */
typedef struct aes67_tx_config {
    uint32_t struct_size;       /* sizeof(aes67_tx_config) */
    uint32_t abi_version;       /* AES67_TX_ABI_VERSION */
    const char *name;           /* NULL selects "MiruPlay" */
    uint32_t layout;            /* AES67_TX_LAYOUT_* */
    const char *interface_ipv4; /* required, e.g. "192.168.1.10" */
    const char *destination_ipv4;
    uint32_t port;
    uint32_t ttl;
    uint32_t encoding;          /* AES67_TX_ENCODING_* */
    uint32_t packet_time_us;    /* 1000 or 4000 */
    uint32_t sap;               /* 0 disabled, nonzero enabled */
    uint32_t sap_interval_ms;
    uint32_t lock_timeout_ms;
    uint32_t ptp_domain;
    uint32_t payload_type;     /* RTP dynamic PT, 96..127; MiruPlay default 97 */
    /* ABI 3: channel_count 0 selects the legacy `layout` preset. Otherwise
     * channel_count (1..=64) is authoritative; layout is ignored. When
     * channel_label_count is nonzero, channel_labels must point at that many
     * NUL-terminated UTF-8 labels in output order (up to 48 bytes each, no
     * commas or control characters). With no labels a non-preset count gets
     * the bridge's default CH1..CHn labels. */
    uint32_t channel_count;
    const char *const *channel_labels;
    uint32_t channel_label_count;
} aes67_tx_config;

/* Snapshot of the aes67-tx counters. Fields are additive; check struct_size. */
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

uint32_t aes67_tx_abi_version(void);

/*
 * Blocking: opens sockets and waits up to lock_timeout_ms for PTP lock.
 * Returns NULL in *out on failure and writes a diagnostic to error_buf when
 * provided. The returned handle must be destroyed with aes67_tx_sender_destroy.
 */
int32_t aes67_tx_sender_create(const aes67_tx_config *config,
                               aes67_tx_sender **out,
                               char *error_buf, size_t error_buf_len);

/* Copies frames*input_channels floats synchronously. */
int32_t aes67_tx_sender_submit(aes67_tx_sender *sender, uint64_t first_frame,
                               const float *pcm, size_t frames);

/* Returns 1 and fills *kind when an event was popped, 0 when the queue is empty. */
int32_t aes67_tx_sender_poll_event(aes67_tx_sender *sender, uint32_t *kind,
                                   int32_t *code, int32_t *detail);

/*
 * Copies the current SDP for zero-based flow into buffer. On entry *length is
 * the buffer capacity in bytes. On success *length is the string length without
 * the trailing NUL. On AES67_TX_ERR_BUFFER_TOO_SMALL *length is the required
 * capacity including the trailing NUL. Returns AES67_TX_ERR_INVALID_STATE if
 * no SDP is currently advertised.
 */
int32_t aes67_tx_sender_sdp(aes67_tx_sender *sender, uint32_t flow,
                            char *buffer, size_t *length);

/* Best-effort snapshot; fields unsupported by a sender version are zeroed. */
int32_t aes67_tx_sender_counters(aes67_tx_sender *sender, aes67_tx_counters *out);

/* Stops the worker. On JOIN_TIMEOUT the handle remains alive; retry or destroy. */
int32_t aes67_tx_sender_stop(aes67_tx_sender *sender, uint32_t timeout_ms);
void aes67_tx_sender_destroy(aes67_tx_sender *sender);

#ifdef __cplusplus
}
#endif
#endif
