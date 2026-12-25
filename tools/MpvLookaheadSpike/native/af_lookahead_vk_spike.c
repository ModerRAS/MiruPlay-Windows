/*
 * Experimental full-scale streaming lookahead node for mpv.
 * Sits between mp_output_chain and ao_filter and talks to Aes67GpuStreamWorker
 * over a local named pipe. The worker owns the real Vulkan GPU engine.
 *
 * Wire protocol (little endian):
 *   worker -> node: 24-byte banner (magic "MIMO", version, P, Q, L, D)
 *   node -> worker: cmd u32
 *     1 RUN: gen u64, jobId u64, m0 i32, windowSamples i32,
 *            float32 planar window[16][windowSamples]
 *     2 RESET: gen u64
 *     4 QUIT
 *   worker -> node per RUN: 36-byte header status,gen,jobId,startBlock,
 *            outSamples,gpuMs*100,totalMs*100, then interleaved float32
 *            outSamples x 16; per RESET: 16-byte header status,pad,gen.
 */
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <stdint.h>
#include <stdbool.h>
#include <stdarg.h>
#include <inttypes.h>
#include <stdlib.h>
#include <string.h>
#include <stdio.h>

#include "mpv_talloc.h"
#include "common/common.h"
#include "audio/aframe.h"
#include "audio/format.h"
#include "filters/filter.h"
#include "filters/filter_internal.h"
#include "audio/filter/af_lookahead_vk_spike.h"
#include "osdep/threads.h"
#include "osdep/timer.h"

#define VK_MAX_BLOCKS_OUT 8
#define VK_MAGIC 0x4D494D4FU

struct vk_job {
    uint64_t gen;
    uint64_t id;
    int k;
    int m0;
    int window_samples;
    float *window; // planar [16][window_samples]
    struct vk_job *next;
};

struct vk_result {
    int64_t start_sample;
    int count;
    int offset;
    float *samples; // interleaved [count][16]
    struct vk_result *next;
};

struct vk_ctx {
    struct mp_filter *f;
    mp_mutex lock;
    mp_cond cond;
    mp_thread thread;
    bool thread_started;
    bool stop;
    bool pipe_failed;

    // Environment configuration.
    double horizon_sec;
    int P, Q, L, D, Dq, Dr, K;
    int stride;
    int window_samples;
    int out_block_count;
    char pipe_name[192];
    HANDLE pipe;

    // Stream format.
    int rate, channels, format;
    int slice_samples;
    int slice_ms;
    bool configured;
    struct mp_aframe *cfg;
    double base_pts;
    bool base_pts_set;

    // Stream state, reset on every mp_filter reset / seek.
    uint64_t generation;
    int64_t raw_end;
    int64_t raw_cap;
    float *raw; // interleaved [raw_cap][channels], absolute pos mod raw_cap
    int64_t next_k;
    int64_t prog_blocks_covered;
    int64_t out_submitted_high;
    int64_t out_consumed;
    int64_t total_out;
    bool in_eof;
    bool eof_sent;
    bool cfg_logged_gen;

    struct vk_job *pending_head, *pending_tail;
    int pending_count;
    int inflight;
    uint64_t next_job_id;

    struct vk_result *ready_head, *ready_tail;
    int ready_count;
    int64_t ready_samples;

    // Telemetry / counters.
    uint64_t worker_gen;
    uint64_t reset_count;
    uint64_t total_outputs;
    int64_t total_samples;
    uint64_t stale_discarded;
    uint64_t pending_dropped;
    uint64_t ready_dropped;
    uint64_t gpu_jobs;
    uint64_t worker_resets;
    double gpu_ms_sum, gpu_ms_max, total_ms_sum, total_ms_max;
    int64_t t0_ms;
    bool first_output_logged;
    uint64_t first_output_gen;
    bool horizon_logged;
    uint64_t horizon_gen;
};

static int env_int_vk(const char *name, int def, int lo, int hi)
{
    const char *v = getenv(name);
    if (!v || !*v)
        return def;
    char *end = NULL;
    long x = strtol(v, &end, 10);
    if (!end || *end || x < lo || x > hi)
        return def;
    return (int)x;
}

static double env_double_vk(const char *name, double def, double lo, double hi)
{
    const char *v = getenv(name);
    if (!v || !*v)
        return def;
    char *end = NULL;
    double x = strtod(v, &end);
    if (!end || *end || x < lo || x > hi)
        return def;
    return x;
}

static void vk_log(const char *fmt, ...)
{
    va_list ap;
    va_start(ap, fmt);
    fprintf(stderr, "[lookahead-vk] ");
    vfprintf(stderr, fmt, ap);
    fprintf(stderr, "\n");
    fflush(stderr);
    va_end(ap);
}

static int64_t now_ms(void)
{
    return (int64_t)(mp_time_ns() / 1000000);
}

static void free_job_vk(struct vk_job *j)
{
    if (!j)
        return;
    free(j->window);
    free(j);
}

static void free_result_vk(struct vk_result *r)
{
    if (!r)
        return;
    free(r->samples);
    free(r);
}

static void clear_pending_vk(struct vk_ctx *c)
{
    while (c->pending_head) {
        struct vk_job *j = c->pending_head;
        c->pending_head = j->next;
        free_job_vk(j);
        c->pending_count--;
        c->pending_dropped++;
    }
    c->pending_tail = NULL;
    c->pending_count = 0;
}

static void clear_ready_vk(struct vk_ctx *c)
{
    while (c->ready_head) {
        struct vk_result *r = c->ready_head;
        c->ready_head = r->next;
        free_result_vk(r);
        c->ready_count--;
        c->ready_dropped++;
    }
    c->ready_tail = NULL;
    c->ready_count = 0;
    c->ready_samples = 0;
}

static bool pipe_write_all(HANDLE h, const void *data, size_t len)
{
    const uint8_t *p = data;
    while (len) {
        DWORD chunk = (DWORD)(len > 0x10000000 ? 0x10000000 : len);
        DWORD done = 0;
        if (!WriteFile(h, p, chunk, &done, NULL) || done == 0)
            return false;
        p += done;
        len -= done;
    }
    return true;
}

static bool pipe_read_all(HANDLE h, void *data, size_t len)
{
    uint8_t *p = data;
    while (len) {
        DWORD chunk = (DWORD)(len > 0x10000000 ? 0x10000000 : len);
        DWORD done = 0;
        if (!ReadFile(h, p, chunk, &done, NULL) || done == 0)
            return false;
        p += done;
        len -= done;
    }
    return true;
}

static HANDLE connect_worker_pipe(const char *name)
{
    char path[320];
    snprintf(path, sizeof(path), "\\\\.\\pipe\\%s", name);
    int64_t deadline = now_ms() + 20000;
    while (now_ms() < deadline) {
        HANDLE h = CreateFileA(path, GENERIC_READ | GENERIC_WRITE, 0, NULL,
                               OPEN_EXISTING, 0, NULL);
        if (h != INVALID_HANDLE_VALUE) {
            DWORD mode = PIPE_READMODE_BYTE;
            SetNamedPipeHandleState(h, &mode, NULL, NULL);
            return h;
        }
        Sleep(20);
    }
    return INVALID_HANDLE_VALUE;
}

static bool worker_reset(struct vk_ctx *c, uint64_t gen)
{
    uint8_t cmd[4], ack[16];
    int32_t c2 = 2;
    memcpy(cmd, &c2, 4);
    int64_t t0 = now_ms();
    bool ok = pipe_write_all(c->pipe, cmd, 4) && pipe_write_all(c->pipe, &gen, 8) &&
              pipe_read_all(c->pipe, ack, sizeof(ack));
    int32_t status = -1;
    uint64_t ackgen = 0;
    if (ok) {
        memcpy(&status, ack, 4);
        memcpy(&ackgen, ack + 8, 8);
        ok = status == 0 && ackgen == gen;
    }
    if (ok) {
        c->worker_resets++;
        vk_log("WORKER_RESET gen=%" PRIu64 " ok=1 clear_ms=%" PRId64,
               gen, now_ms() - t0);
    } else {
        vk_log("WORKER_RESET gen=%" PRIu64 " ok=0 status=%d ackgen=%" PRIu64,
               gen, status, ackgen);
    }
    return ok;
}

static MP_THREAD_VOID gpu_io_thread(void *arg)
{
    struct vk_ctx *c = arg;
    for (;;) {
        struct vk_job *job = NULL;
        mp_mutex_lock(&c->lock);
        while (!c->stop && !c->pending_head)
            mp_cond_wait(&c->cond, &c->lock);
        if (!c->pending_head) {
            // stop requested and nothing pending
            mp_mutex_unlock(&c->lock);
            break;
        }
        job = c->pending_head;
        c->pending_head = job->next;
        if (!c->pending_head)
            c->pending_tail = NULL;
        c->pending_count--;
        c->inflight++;
        mp_mutex_unlock(&c->lock);

        // Let mpv's filter thread schedule the next (single) pending job.
        mp_filter_wakeup(c->f);

        if (c->worker_gen != job->gen) {
            if (!worker_reset(c, job->gen)) {
                mp_mutex_lock(&c->lock);
                c->inflight--;
                c->pipe_failed = true;
                c->stop = true;
                mp_mutex_unlock(&c->lock);
                free_job_vk(job);
                mp_filter_wakeup(c->f);
                break;
            }
            c->worker_gen = job->gen;
        }

        int32_t cmd = 1;
        uint8_t body[24];
        memcpy(body, &job->gen, 8);
        memcpy(body + 8, &job->id, 8);
        memcpy(body + 16, &job->m0, 4);
        memcpy(body + 20, &job->window_samples, 4);
        size_t floats = (size_t)job->window_samples * (size_t)c->channels;
        bool ok = pipe_write_all(c->pipe, &cmd, 4) &&
                  pipe_write_all(c->pipe, body, sizeof(body)) &&
                  pipe_write_all(c->pipe, job->window, floats * sizeof(float));
        uint8_t hdr[36];
        int32_t status = -1, start_block = 0, out_samples = 0;
        uint64_t rgen = 0, rjob = 0;
        int32_t gpu_c = 0, total_c = 0;
        if (ok)
            ok = pipe_read_all(c->pipe, hdr, sizeof(hdr));
        if (ok) {
            memcpy(&status, hdr, 4);
            memcpy(&rgen, hdr + 4, 8);
            memcpy(&rjob, hdr + 12, 8);
            memcpy(&start_block, hdr + 20, 4);
            memcpy(&out_samples, hdr + 24, 4);
            memcpy(&gpu_c, hdr + 28, 4);
            memcpy(&total_c, hdr + 32, 4);
            ok = status == 0 && rgen == job->gen && rjob == job->id &&
                 out_samples >= 0 && out_samples <= VK_MAX_BLOCKS_OUT * c->P;
        }
        float *samples = NULL;
        if (ok && out_samples > 0) {
            samples = malloc((size_t)out_samples * (size_t)c->channels * sizeof(float));
            if (!samples) {
                ok = false;
                status = -99;
            } else if (!pipe_read_all(c->pipe, samples, (size_t)out_samples * (size_t)c->channels * sizeof(float))) {
                ok = false;
                status = -98;
            }
        }

        double gpu_ms = gpu_c / 100.0;
        double total_ms = total_c / 100.0;
        uint64_t local_gen = 0;
        bool accepted = false;
        mp_mutex_lock(&c->lock);
        c->inflight--;
        c->gpu_jobs++;
        c->gpu_ms_sum += gpu_ms;
        c->total_ms_sum += total_ms;
        if (gpu_ms > c->gpu_ms_max) c->gpu_ms_max = gpu_ms;
        if (total_ms > c->total_ms_max) c->total_ms_max = total_ms;
        local_gen = c->generation;
        if (!ok) {
            c->pipe_failed = true;
            c->stop = true;
            vk_log("WORKER_ERROR gen=%" PRIu64 " k=%d status=%d pipe_failed=1",
                   job->gen, job->k, status);
        } else if (job->gen != local_gen) {
            if (!c->stop)
                c->stale_discarded++;
            free(samples);
            samples = NULL;
            vk_log("STALE_DISCARD job_gen=%" PRIu64 " current_gen=%" PRIu64
                   " job=%" PRIu64 " k=%d out=%d phase=response",
                   job->gen, local_gen, job->id, job->k, out_samples);
        } else if (out_samples > 0) {
            struct vk_result *r = calloc(1, sizeof(*r));
            if (r) {
                r->start_sample = (int64_t)start_block * c->P;
                r->count = out_samples;
                r->samples = samples;
                if (c->ready_tail)
                    c->ready_tail->next = r;
                else
                    c->ready_head = r;
                c->ready_tail = r;
                c->ready_count++;
                c->ready_samples += out_samples;
                accepted = true;
                samples = NULL;
                int64_t H_samples = (int64_t)(c->horizon_sec * c->rate);
                if (!c->horizon_logged && H_samples > 0 && c->rate > 0 &&
                    c->out_consumed + c->ready_samples >= H_samples) {
                    c->horizon_logged = true;
                    c->horizon_gen = c->generation;
                    vk_log("HORIZON gen=%" PRIu64 " produced=%.3fs ready=%.3fs pending=%d wall_ms=%" PRId64,
                           c->generation,
                           (c->out_consumed + c->ready_samples) / (double)c->rate,
                           c->ready_samples / (double)c->rate,
                           c->pending_count, now_ms() - c->t0_ms);
                }
            } else {
                free(samples);
                samples = NULL;
            }
        }
        free(samples);
        vk_log("GPU_JOB gen=%" PRIu64 " k=%d m0=%d startBlock=%d outSamples=%d"
               " gpuMs=%.2f totalMs=%.2f accepted=%d stale=%" PRIu64,
               job->gen, job->k, job->m0, start_block, out_samples,
               gpu_ms, total_ms, accepted ? 1 : 0, c->stale_discarded);
        mp_mutex_unlock(&c->lock);
        free_job_vk(job);
        if (accepted || !ok)
            mp_filter_wakeup(c->f);
        if (!ok)
            break;
    }
    MP_THREAD_RETURN();
}

static void configure_vk_locked(struct vk_ctx *c, struct mp_aframe *frame)
{
    c->rate = mp_aframe_get_rate(frame);
    c->channels = mp_aframe_get_channels(frame);
    c->format = mp_aframe_get_format(frame);
    c->slice_samples = (int)((int64_t)c->rate * c->slice_ms / 1000);
    if (c->slice_samples < 1)
        c->slice_samples = 1;
    int H_samples = (int)(c->horizon_sec * c->rate);
    if (H_samples < c->P)
        H_samples = c->P;
    // Forward horizon + FDL lookahead/alignment margin + max frame jitter.
    c->raw_cap = H_samples + (int64_t)(c->Dq + c->Q + 4) * c->P + 2 * c->rate + 4096;
    c->raw = calloc((size_t)c->raw_cap * c->channels, sizeof(float));
    c->cfg = mp_aframe_new_ref(frame);
    c->configured = c->raw && c->cfg && c->rate == 48000 && c->channels >= 1 && c->channels <= 16 &&
                    (c->format == AF_FORMAT_FLOAT || c->format == AF_FORMAT_FLOATP);
    if (c->configured) {
        vk_log("CONFIG gen=%" PRIu64 " rate=%d ch=%d fmt=0x%x P=%d Q=%d L=%d D=%d"
               " Dq=%d Dr=%d H=%.3fs raw_mb=%.1f window_mb=%.1f",
               c->generation, c->rate, c->channels, c->format, c->P, c->Q,
               c->L, c->D, c->Dq, c->Dr, c->horizon_sec,
               (c->raw_cap * c->channels * sizeof(float)) / 1048576.0,
               ((size_t)c->window_samples * c->channels * sizeof(float)) / 1048576.0);
    } else {
        vk_log("CONFIG_FAILED gen=%" PRIu64 " rate=%d ch=%d fmt=0x%x"
               " (need 48000/1..16ch/float; worker --channels must match)", c->generation, c->rate, c->channels, c->format);
    }
}

static int64_t next_batch_start_sample(struct vk_ctx *c)
{
    int64_t m0 = c->next_k * (int64_t)c->stride;
    int64_t s = (m0 - 1) * c->P;
    return s < 0 ? 0 : s;
}

static void schedule_vk_locked(struct vk_ctx *c)
{
    if (!c->configured || c->pipe_failed || c->pending_head)
        return;
    for (;;) {
        int64_t k = c->next_k;
        int64_t m0 = k * c->stride;
        int64_t jEnd = m0 - c->Dq + c->Q - 2;
        int64_t progEndSamples = jEnd >= 0 ? (jEnd + 1) * (int64_t)c->P : 0;
        int64_t H = (int64_t)(c->horizon_sec * c->rate);
        if (progEndSamples - c->out_consumed > H)
            return;
        int64_t endSample = (m0 + c->Q) * (int64_t)c->P;
        if (!c->in_eof && c->raw_end < endSample)
            return;
        if (c->in_eof) {
            int64_t needBlocks = (c->total_out + c->P - 1) / c->P;
            if (c->prog_blocks_covered >= needBlocks)
                return;
        }
        struct vk_job *j = calloc(1, sizeof(*j));
        float *window = calloc((size_t)c->window_samples * c->channels, sizeof(float));
        if (!j || !window) {
            free(j);
            free(window);
            vk_log("OOM gen=%" PRIu64 " k=%" PRId64, c->generation, k);
            return;
        }
        j->gen = c->generation;
        j->id = ++c->next_job_id;
        j->k = (int)k;
        j->m0 = (int)m0;
        j->window_samples = c->window_samples;
        j->window = window;
        int64_t first = (m0 - 1) * (int64_t)c->P;
        int span = c->window_samples;
        for (int i = 0; i < span; i++) {
            int64_t pos = first + i;
            if (pos < 0 || pos >= c->raw_end)
                continue;
            if (pos < next_batch_start_sample(c)) {
                // Raw slot already reclaimed: can only happen if a bug.
                continue;
            }
            float *src = c->raw + (size_t)(pos % c->raw_cap) * c->channels;
            for (int ch = 0; ch < c->channels; ch++)
                window[(size_t)ch * span + i] = src[ch];
        }
        if (c->pending_tail)
            c->pending_tail->next = j;
        else
            c->pending_head = j;
        c->pending_tail = j;
        c->pending_count++;
        c->next_k++;
        if (jEnd >= 0) {
            int64_t blocks = jEnd + 1; // j starts below 0 are skipped
            if (blocks > c->prog_blocks_covered)
                c->prog_blocks_covered = blocks;
            if (progEndSamples > c->out_submitted_high)
                c->out_submitted_high = progEndSamples;
        }
        mp_cond_broadcast(&c->cond);
        return; // one pending job at a time
    }
}

static void vk_process(struct mp_filter *f)
{
    struct vk_ctx *c = f->priv;

    if (mp_pin_in_needs_data(f->ppins[1])) {
        struct vk_result *r = NULL;
        struct mp_aframe *cfg = NULL;
        bool send_eof = false;
        int count = 0;
        int64_t start_sample = 0;
        uint64_t gen = 0;
        mp_mutex_lock(&c->lock);
        gen = c->generation;
        if (c->configured && c->ready_head) {
            r = c->ready_head;
            int remaining = r->count - r->offset;
            count = remaining < c->slice_samples ? remaining : c->slice_samples;
            start_sample = r->start_sample + r->offset;
            if (c->in_eof) {
                int64_t remain = c->total_out - c->out_consumed;
                if (count > remain)
                    count = remain > 0 ? (int)remain : 0;
                if (remain <= 0) {
                    c->ready_head = r->next;
                    if (!c->ready_head)
                        c->ready_tail = NULL;
                    c->ready_count--;
                    c->ready_samples -= remaining;
                    r->offset = r->count;
                    count = 0;
                }
            }
            if (count > 0) {
                r->offset += count;
                c->ready_samples -= count;
                bool done = r->offset >= r->count ||
                            (c->in_eof && c->out_consumed + count >= c->total_out);
                if (done) {
                    c->ready_head = r->next;
                    if (!c->ready_head)
                        c->ready_tail = NULL;
                    c->ready_count--;
                }
            }
            c->out_consumed += count > 0 ? count : 0;
            if (c->cfg)
                cfg = mp_aframe_new_ref(c->cfg);
        } else if (c->in_eof && c->configured &&
                   c->out_consumed >= c->total_out && !c->eof_sent) {
            send_eof = true;
        } else if (c->in_eof && !c->configured && !c->eof_sent) {
            send_eof = true;
        }
        mp_mutex_unlock(&c->lock);

        if (r && cfg) {
            if (count > 0) {
                struct mp_aframe *af = mp_aframe_create();
                mp_aframe_config_copy(af, cfg);
                if (!mp_aframe_alloc_data(af, count)) {
                    vk_log("ALLOC_OUTPUT_FAILED gen=%" PRIu64 " count=%d", gen, count);
                    talloc_free(af);
                    talloc_free(cfg);
                    free_result_vk(r);
                    return;
                }
                uint8_t **data = mp_aframe_get_data_rw(af);
                bool planar = af_fmt_is_planar(c->format);
                for (int ch = 0; ch < c->channels; ch++) {
                    float *dst = (float *)data[planar ? ch : 0] +
                                 (planar ? 0 : ch);
                    for (int i = 0; i < count; i++)
                        dst[planar ? i : i * c->channels] =
                            r->samples[(size_t)(r->offset - count + i) * c->channels + ch];
                }
                double pts = (c->base_pts_set ? c->base_pts : 0.0) +
                             (double)start_sample / c->rate;
                mp_aframe_set_pts(af, pts);
                bool log_first = false;
                int64_t wall = 0;
                mp_mutex_lock(&c->lock);
                if (!c->first_output_logged && gen == c->generation) {
                    c->first_output_logged = true;
                    c->first_output_gen = gen;
                    log_first = true;
                    wall = now_ms() - c->t0_ms;
                }
                if (gen == c->generation) {
                    c->total_outputs++;
                    c->total_samples += count;
                }
                mp_mutex_unlock(&c->lock);
                talloc_free(cfg);
                if (r->offset >= r->count ||
                    (c->in_eof && c->out_consumed >= c->total_out)) {
                    free_result_vk(r);
                    r = NULL;
                }
                if (log_first)
                    vk_log("FIRST_OUTPUT gen=%" PRIu64 " pts=%.6f samples=%d wall_ms=%" PRId64,
                           gen, pts, count, wall);
                mp_pin_in_write(f->ppins[1], (struct mp_frame){MP_FRAME_AUDIO, af});
                goto after_delivery;
            }
            if (r->offset >= r->count ||
                (c->in_eof && c->out_consumed >= c->total_out)) {
                free_result_vk(r);
                r = NULL;
            }
            talloc_free(cfg);
            return;
        }
        if (r) {
            if (r->offset >= r->count ||
                (c->in_eof && c->out_consumed >= c->total_out)) {
                free_result_vk(r);
                r = NULL;
            }
            talloc_free(cfg);
            return;
        }
        if (send_eof) {
            mp_mutex_lock(&c->lock);
            c->eof_sent = true;
            mp_mutex_unlock(&c->lock);
            vk_log("EOF_SENT gen=%" PRIu64 " gen_out=%.3fs gen_samples=%" PRId64
                   " wall_ms=%" PRId64 " stale=%" PRIu64 " gpu_jobs=%" PRIu64,
                   gen, c->rate ? c->total_samples / (double)c->rate : 0.0,
                   c->total_samples, now_ms() - c->t0_ms,
                   c->stale_discarded, c->gpu_jobs);
            mp_pin_in_write(f->ppins[1], (struct mp_frame){MP_FRAME_EOF, NULL});
            return;
        }
    }

after_delivery:
    // Schedule the next GPU batch if input and output-horizon credits allow.
    mp_mutex_lock(&c->lock);
    schedule_vk_locked(c);
    bool can_read = c->configured && !c->in_eof && c->raw &&
                    c->raw_end - next_batch_start_sample(c) <
                    c->raw_cap - c->rate;
    if (!c->configured && !c->in_eof)
        can_read = true;
    mp_mutex_unlock(&c->lock);

    for (int iter = 0; iter < 8 && can_read; iter++) {
        mp_mutex_lock(&c->lock);
        can_read = c->configured && !c->in_eof && c->raw &&
                   c->raw_end - next_batch_start_sample(c) <
                   c->raw_cap - c->rate;
        if (!c->configured && !c->in_eof)
            can_read = true;
        mp_mutex_unlock(&c->lock);
        if (!can_read)
            break;
        mp_pin_out_request_data(f->ppins[0]);
        if (!mp_pin_out_has_data(f->ppins[0]))
            break;
        struct mp_frame frame = mp_pin_out_read(f->ppins[0]);
        if (!frame.type)
            break;
        if (frame.type == MP_FRAME_EOF) {
            mp_mutex_lock(&c->lock);
            c->in_eof = true;
            if (!c->configured)
                c->total_out = 0;
            else
                c->total_out = c->raw_end;
            int64_t total = c->total_out;
            c->base_pts_set = c->base_pts_set;
            vk_log("INPUT_EOF gen=%" PRIu64 " raw=%.3fs total_out=%.3fs",
                   c->generation, c->raw_end / (double)(c->rate ? c->rate : 48000),
                   total / (double)(c->rate ? c->rate : 48000));
            schedule_vk_locked(c);
            mp_mutex_unlock(&c->lock);
            mp_filter_wakeup(f);
            break;
        }
        if (frame.type != MP_FRAME_AUDIO) {
            mp_frame_unref(&frame);
            continue;
        }
        struct mp_aframe *af = frame.data;
        int fmt = mp_aframe_get_format(af);
        int n = mp_aframe_get_size(af);
        int ch = mp_aframe_get_channels(af);
        int rate = mp_aframe_get_rate(af);
        if (fmt != AF_FORMAT_FLOAT && fmt != AF_FORMAT_FLOATP) {
            vk_log("REJECT_FORMAT gen=%" PRIu64 " fmt=0x%x (require float)", c->generation, fmt);
            mp_frame_unref(&frame);
            break;
        }
        if (!c->configured) {
            mp_mutex_lock(&c->lock);
            double p = mp_aframe_get_pts(af);
            c->base_pts = p == MP_NOPTS_VALUE ? 0.0 : p;
            c->base_pts_set = true;
            configure_vk_locked(c, af);
            mp_mutex_unlock(&c->lock);
        }
        bool room = false;
        mp_mutex_lock(&c->lock);
        int64_t keep = next_batch_start_sample(c);
        room = c->configured && n > 0 && n <= c->raw_cap &&
               (c->raw_end - keep + n <= c->raw_cap) &&
               ch == c->channels && rate == c->rate && fmt == c->format;
        if (room) {
            uint8_t **data = mp_aframe_get_data_ro(af);
            bool planar = af_fmt_is_planar(fmt);
            for (int i = 0; i < n; i++) {
                int64_t pos = c->raw_end + i;
                int slot = (int)(pos % c->raw_cap);
                float *dstp = c->raw + (size_t)slot * c->channels;
                if (planar) {
                    for (int cc = 0; cc < ch; cc++)
                        dstp[cc] = ((float *)data[cc])[i];
                } else {
                    memcpy(dstp, ((float *)data[0]) + (size_t)i * ch,
                           (size_t)ch * sizeof(float));
                }
            }
            c->raw_end += n;
        }
        mp_mutex_unlock(&c->lock);
        mp_frame_unref(&frame);
        if (!room) {
            if (c->configured)
                break; // ring full; mpv will invoke us again after consumption
        }
    }

    mp_mutex_lock(&c->lock);
    schedule_vk_locked(c);
    mp_mutex_unlock(&c->lock);
    // Never self-wake just because ready audio exists: the filter runner would
    // spin while downstream does not need data, starving the core event loop.
    // The GPU I/O thread wakes us when a new result actually arrives.
}

static void vk_reset(struct mp_filter *f)
{
    struct vk_ctx *c = f->priv;
    int64_t t0 = now_ms();
    mp_mutex_lock(&c->lock);
    c->generation++;
    c->reset_count++;
    uint64_t gen = c->generation;
    uint64_t pd0 = c->pending_dropped, rd0 = c->ready_dropped;
    clear_pending_vk(c);
    clear_ready_vk(c);
    uint64_t pd = c->pending_dropped - pd0;
    uint64_t rd = c->ready_dropped - rd0;
    uint64_t stale = c->stale_discarded;
    free(c->raw);
    c->raw = NULL;
    if (c->cfg) {
        talloc_free(c->cfg);
        c->cfg = NULL;
    }
    c->configured = false;
    c->raw_end = 0;
    c->next_k = 0;
    c->prog_blocks_covered = 0;
    c->out_submitted_high = 0;
    c->out_consumed = 0;
    c->total_out = 0;
    c->in_eof = false;
    c->eof_sent = false;
    c->cfg_logged_gen = false;
    c->base_pts_set = false;
    c->t0_ms = now_ms();
    c->first_output_logged = false;
    c->horizon_logged = false;
    mp_cond_broadcast(&c->cond);
    mp_mutex_unlock(&c->lock);
    vk_log("RESET gen=%" PRIu64 " resets=%" PRIu64
           " generation_bumped pending_dropped=%" PRIu64
           " ready_dropped=%" PRIu64 " stale=%" PRIu64 " ms=%" PRId64,
           gen, c->reset_count, pd, rd, stale, now_ms() - t0);
}

static void vk_destroy(struct mp_filter *f)
{
    struct vk_ctx *c = f->priv;
    mp_mutex_lock(&c->lock);
    c->stop = true;
    mp_cond_broadcast(&c->cond);
    mp_mutex_unlock(&c->lock);
    if (c->thread_started)
        mp_thread_join(c->thread);
    if (c->pipe && c->pipe != INVALID_HANDLE_VALUE) {
    int32_t cmd = 3;
        pipe_write_all(c->pipe, &cmd, 4);
        CloseHandle(c->pipe);
        c->pipe = INVALID_HANDLE_VALUE;
    }
    mp_mutex_lock(&c->lock);
    clear_pending_vk(c);
    clear_ready_vk(c);
    if (c->cfg) {
        talloc_free(c->cfg);
        c->cfg = NULL;
    }
    free(c->raw);
    c->raw = NULL;
    vk_log("FINAL outputs=%" PRIu64 " samples=%" PRId64 " resets=%" PRIu64
           " stale_discarded=%" PRIu64 " pending_dropped=%" PRIu64
           " ready_dropped=%" PRIu64 " gpu_jobs=%" PRIu64
           " worker_resets=%" PRIu64 " gpu_ms_avg=%.2f gpu_ms_max=%.2f"
           " total_ms_avg=%.2f total_ms_max=%.2f pipe_failed=%d",
           c->total_outputs, c->total_samples, c->reset_count,
           c->stale_discarded, c->pending_dropped, c->ready_dropped,
           c->gpu_jobs, c->worker_resets,
           c->gpu_jobs ? c->gpu_ms_sum / c->gpu_jobs : 0.0, c->gpu_ms_max,
           c->gpu_jobs ? c->total_ms_sum / c->gpu_jobs : 0.0, c->total_ms_max,
           c->pipe_failed ? 1 : 0);
    mp_mutex_unlock(&c->lock);
    mp_mutex_destroy(&c->lock);
    mp_cond_destroy(&c->cond);
    mp_filter_free_children(f);
}

static const struct mp_filter_info vk_filter = {
    .name = "lookahead-vk-spike",
    .priv_size = sizeof(struct vk_ctx),
    .process = vk_process,
    .reset = vk_reset,
    .destroy = vk_destroy,
};

struct mp_filter *mp_lookahead_vk_spike_create(struct mp_filter *parent)
{
    struct mp_filter *f = mp_filter_create(parent, &vk_filter);
    if (!f)
        return NULL;
    struct vk_ctx *c = f->priv;
    c->f = f;
    c->pipe = INVALID_HANDLE_VALUE;
    c->generation = 0;
    c->worker_gen = 0;
    c->horizon_sec = env_double_vk("MPV_LOOKAHEAD_H", 30.0, 0.5, 120.0);
    c->P = env_int_vk("MPV_LOOKAHEAD_P", 32768, 4096, 32768);
    c->Q = env_int_vk("MPV_LOOKAHEAD_Q", 4, 2, 8);
    c->L = env_int_vk("MPV_LOOKAHEAD_L", 625001, 3, 2000001);
    c->slice_ms = env_int_vk("MPV_LOOKAHEAD_OUT_MS", 200, 10, 2000);
    if (c->Q != 2 && c->Q != 4 && c->Q != 8)
        c->Q = 4;
    if ((c->P & (c->P - 1)) != 0)
        c->P = 32768;
    c->D = (c->L - 1) / 2;
    c->Dq = c->D / c->P;
    c->Dr = c->D % c->P;
    c->stride = c->Q - 1;
    c->window_samples = (c->Q + 1) * c->P;
    c->out_block_count = c->Q - 1;
    c->K = (c->L + c->P - 1) / c->P;
    mp_filter_add_pin(f, MP_PIN_IN, "in");
    mp_filter_add_pin(f, MP_PIN_OUT, "out");
    mp_mutex_init(&c->lock);
    mp_cond_init(&c->cond);
    const char *pn = getenv("MPV_LOOKAHEAD_PIPE");
    if (!pn || !*pn) {
        vk_log("INIT_FAILED missing MPV_LOOKAHEAD_PIPE");
        return NULL;
    }
    snprintf(c->pipe_name, sizeof(c->pipe_name), "%s", pn);
    c->pipe = connect_worker_pipe(c->pipe_name);
    if (c->pipe == INVALID_HANDLE_VALUE) {
        vk_log("INIT_FAILED connect pipe=%s err=%lu", c->pipe_name, (unsigned long)GetLastError());
        return NULL;
    }
    uint8_t banner[24];
    if (!pipe_read_all(c->pipe, banner, sizeof(banner))) {
        vk_log("INIT_FAILED read banner");
        CloseHandle(c->pipe);
        return NULL;
    }
    int32_t magic, ver, p, q, l, d;
    memcpy(&magic, banner, 4); memcpy(&ver, banner + 4, 4);
    memcpy(&p, banner + 8, 4); memcpy(&q, banner + 12, 4);
    memcpy(&l, banner + 16, 4); memcpy(&d, banner + 20, 4);
    bool accept_any = env_int_vk("MPV_LOOKAHEAD_ACCEPT_ANY", 0, 0, 1) != 0;
    if ((uint32_t)magic != VK_MAGIC || ver != 1 || (!accept_any &&
        (p != c->P || q != c->Q || l != c->L || d != c->D))) {
        vk_log("INIT_FAILED banner magic=0x%x ver=%d P=%d Q=%d L=%d D=%d"
               " expected P=%d Q=%d L=%d D=%d", magic, ver, p, q, l, d,
               c->P, c->Q, c->L, c->D);
        CloseHandle(c->pipe);
        return NULL;
    }
    if (accept_any) {
        c->P = p; c->Q = q; c->L = l; c->D = d;
        c->Dq = d / p; c->Dr = d % p; c->stride = q - 1;
        c->window_samples = (q + 1) * p; c->out_block_count = q - 1;
        c->K = (l + p - 1) / p;
    }
    c->t0_ms = now_ms();
    if (mp_thread_create(&c->thread, gpu_io_thread, c) != 0) {
        vk_log("INIT_FAILED thread create");
        CloseHandle(c->pipe);
        return NULL;
    }
    c->thread_started = true;
    vk_log("INIT pid=%lu P=%d Q=%d L=%d D=%d Dq=%d Dr=%d K=%d H=%.3fs"
           " taps=%" PRIu64 " PIPE=%s", GetCurrentProcessId(), p, q, l, d,
           c->Dq, c->Dr, c->K, c->horizon_sec, (uint64_t)256 * l, c->pipe_name);
    return f;
}
