/*
 * Experimental mpv lookahead node for the AES67 MIMO FIR Phase-2 spike.
 * Inserted between mp_output_chain and ao_process; not upstream mpv code.
 *
 * Model:
 *   - accepts already-DSP'd float PCM from the output chain;
 *   - buffers a bounded horizon of future input (MPV_LOOKAHEAD_H seconds);
 *   - runs a real zero-phase odd-length FIR asynchronously in a worker thread;
 *   - simulates GPU compute latency (MPV_LOOKAHEAD_DELAY_MS per chunk);
 *   - exposes ready PCM with original program PTS;
 *   - reset() bumps generation: pending/ready work is dropped, in-flight
 *     worker results with the old generation are discarded.
 */
#include <stdint.h>
#include <stdbool.h>
#include <stdarg.h>
#include <inttypes.h>
#include <stdlib.h>
#include <string.h>
#include <stdio.h>
#include <math.h>
#include <limits.h>

#include "mpv_talloc.h"
#include "common/common.h"
#include "audio/aframe.h"
#include "audio/format.h"
#include "filters/filter.h"
#include "filters/filter_internal.h"
#include "audio/filter/af_lookahead_spike.h"
#include "osdep/threads.h"
#include "osdep/timer.h"

struct spell_job {
    uint64_t gen;
    int64_t out_index;
    int count;
    float *window; // (count + 2*D) frames, interleaved, ch floats/frame
    struct spell_job *next;
};

struct spell_result {
    int64_t out_index;
    int count;
    float *samples; // count * ch, interleaved
    struct spell_result *next;
};

struct spell_ctx {
    struct mp_filter *f;
    mp_mutex lock;
    mp_cond cond;
    mp_thread thread;
    bool thread_started;
    bool stop;

    // Environment configuration.
    double horizon_sec;
    int taps;
    int D;
    int chunk_ms;
    int delay_ms;
    bool tail_enabled;

    // Stream format (learned from first frame after reset).
    bool configured;
    int rate, channels, format;
    int chunk, H_samples;
    struct mp_aframe *cfg;
    double base_pts;
    int64_t raw_end;         // total input samples ingested this generation
    int64_t out_submitted;   // samples handed to worker jobs
    int64_t out_consumed;    // samples written to downstream (AO) this gen
    int64_t computed_samples; // samples computed and queued/ready
    int64_t total_out;
    bool in_eof, all_scheduled;

    float *raw;
    int raw_cap; // frames
    uint64_t generation;
    int inflight;
    struct spell_job *pending_head, *pending_tail;
    struct spell_result *ready_head, *ready_tail;
    int pending_count, ready_count;
    int outputs_this_gen;
    int64_t samples_this_gen;
    bool horizon_logged;
    uint64_t horizon_logged_gen;
    int64_t t0_ms;

    // Global diagnostics.
    uint64_t stale_discarded;
    uint64_t pending_dropped;
    uint64_t ready_dropped;
    uint64_t total_outputs;
    int64_t total_samples;
    uint64_t reset_count;
    uint64_t worker_jobs;
    bool first_output_logged_gen;
};

static int env_int(const char *name, int def, int lo, int hi)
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

static double env_double(const char *name, double def, double lo, double hi)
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

static void log_line(const char *fmt, ...)
{
    va_list ap;
    va_start(ap, fmt);
    fprintf(stderr, "[lookahead-spike] ");
    vfprintf(stderr, fmt, ap);
    fprintf(stderr, "\n");
    fflush(stderr);
    va_end(ap);
}

static void free_job(struct spell_job *j)
{
    if (!j)
        return;
    free(j->window);
    free(j);
}

static void free_result(struct spell_result *r)
{
    if (!r)
        return;
    free(r->samples);
    free(r);
}

static void clear_pending_locked(struct spell_ctx *c)
{
    while (c->pending_head) {
        struct spell_job *j = c->pending_head;
        c->pending_head = j->next;
        free_job(j);
        c->pending_count--;
        c->pending_dropped++;
    }
    c->pending_tail = NULL;
    c->pending_count = 0;
}

static void clear_ready_locked(struct spell_ctx *c)
{
    while (c->ready_head) {
        struct spell_result *r = c->ready_head;
        c->ready_head = r->next;
        free_result(r);
        c->ready_count--;
        c->ready_dropped++;
    }
    c->ready_tail = NULL;
    c->ready_count = 0;
}

static double make_taps(int taps, int D, float **out)
{
    float *h = calloc((size_t)taps, sizeof(float));
    if (!h)
        return 0;
    double sum = 0;
    const double fc = 0.12; // low-pass cutoff, fraction of sample rate
    for (int k = -D; k <= D; k++) {
        double x = k == 0 ? 2.0 * fc : sin(2.0 * M_PI * fc * k) / (M_PI * k);
        double w = 0.54 - 0.46 * cos(2.0 * M_PI * (k + D) / (double)(2 * D));
        h[k + D] = (float)(x * w);
        sum += h[k + D];
    }
    if (fabs(sum) > 1e-12) {
        for (int i = 0; i < taps; i++)
            h[i] = (float)(h[i] / sum);
    }
    *out = h;
    return sum;
}

static void schedule_locked(struct spell_ctx *c)
{
    if (!c->configured)
        return;
    for (;;) {
        if (c->out_submitted - c->out_consumed >= c->H_samples)
            break;
        int want;
        if (!c->in_eof) {
            // Need D future samples beyond this full chunk before running it.
            if (c->raw_end < c->out_submitted + c->chunk + c->D)
                break;
            want = c->chunk;
        } else {
            if (c->out_submitted >= c->total_out) {
                c->all_scheduled = true;
                break;
            }
            int64_t left = c->total_out - c->out_submitted;
            want = (int)(left < c->chunk ? left : c->chunk);
        }
        int win = want + 2 * c->D;
        struct spell_job *j = calloc(1, sizeof(*j));
        float *window = malloc((size_t)win * c->channels * sizeof(float));
        if (!j || !window) {
            free(j);
            free(window);
            log_line("OOM gen=%" PRIu64 " want=%d", c->generation, want);
            break;
        }
        memset(window, 0, (size_t)win * c->channels * sizeof(float));
        for (int n = 0; n < win; n++) {
            int64_t idx = c->out_submitted - c->D + n;
            if (idx < 0 || idx >= c->raw_end)
                continue;
            int slot = (int)(idx % c->raw_cap);
            const float *srcp = c->raw + (size_t)slot * c->channels;
            float *dstp = window + (size_t)n * c->channels;
            memcpy(dstp, srcp, (size_t)c->channels * sizeof(float));
        }
        j->gen = c->generation;
        j->out_index = c->out_submitted;
        j->count = want;
        j->window = window;
        j->next = NULL;
        if (c->pending_tail)
            c->pending_tail->next = j;
        else
            c->pending_head = j;
        c->pending_tail = j;
        c->pending_count++;
        c->out_submitted += want;
    }
    if (c->in_eof && c->out_submitted >= c->total_out)
        c->all_scheduled = true;
}

static void compute_job(struct spell_ctx *c, struct spell_job *j, float *h, float *out)
{
    const int D = c->D;
    const int ch = c->channels;
    for (int n = 0; n < j->count; n++) {
        const float *base = j->window + (size_t)(n + D) * ch;
        for (int k = 0; k < ch; k++) {
            double acc = 0.0;
            for (int t = -D; t <= D; t++) {
                float s = base[(size_t)t * ch + k];
                acc += (double)h[t + D] * (double)s;
            }
            out[(size_t)n * ch + k] = (float)acc;
        }
    }
}

static MP_THREAD_VOID worker_main(void *arg)
{
    struct spell_ctx *c = arg;
    float *h = NULL;
    make_taps(c->taps, c->D, &h);
    for (;;) {
        struct spell_job *j = NULL;
        mp_mutex_lock(&c->lock);
        while (!c->stop && !c->pending_head)
            mp_cond_wait(&c->cond, &c->lock);
        if (c->stop) {
            mp_mutex_unlock(&c->lock);
            break;
        }
        j = c->pending_head;
        c->pending_head = j->next;
        if (!c->pending_head)
            c->pending_tail = NULL;
        c->pending_count--;
        c->inflight++;
        c->worker_jobs++;
        mp_mutex_unlock(&c->lock);

        if (c->delay_ms > 0)
            Sleep(c->delay_ms);

        mp_mutex_lock(&c->lock);
        bool stale = c->stop || j->gen != c->generation;
        if (stale) {
            if (!c->stop)
                c->stale_discarded++;
            uint64_t cur_gen = c->generation;
            bool stopped = c->stop;
            c->inflight--;
            mp_mutex_unlock(&c->lock);
            if (!stopped)
                log_line("STALE_DISCARD job_gen=%" PRIu64 " current_gen=%" PRIu64 " phase=before_compute",
                         j->gen, cur_gen);
            free_job(j);
            continue;
        }
        int count = j->count;
        int ch = c->channels;
        uint64_t gen = j->gen;
        int64_t out_index = j->out_index;
        mp_mutex_unlock(&c->lock);

        float *out = malloc((size_t)count * ch * sizeof(float));
        if (!out) {
            mp_mutex_lock(&c->lock);
            c->inflight--;
            mp_mutex_unlock(&c->lock);
            log_line("OOM worker gen=%" PRIu64 " count=%d", gen, count);
            free_job(j);
            continue;
        }
        compute_job(c, j, h, out);

        bool wake = false;
        mp_mutex_lock(&c->lock);
        stale = c->stop || gen != c->generation;
        if (stale) {
            uint64_t cur_gen = c->generation;
            bool stopped = c->stop;
            if (!c->stop)
                c->stale_discarded++;
            c->inflight--;
            mp_mutex_unlock(&c->lock);
            if (!stopped)
                log_line("STALE_DISCARD job_gen=%" PRIu64 " current_gen=%" PRIu64 " phase=after_compute",
                         gen, cur_gen);
            free_job(j);
            continue;
        } else {
            struct spell_result *r = calloc(1, sizeof(*r));
            if (!r) {
                c->inflight--;
                log_line("OOM result gen=%" PRIu64, gen);
            } else {
                r->out_index = out_index;
                r->count = count;
                r->samples = out;
                out = NULL;
                if (c->ready_tail)
                    c->ready_tail->next = r;
                else
                    c->ready_head = r;
                c->ready_tail = r;
                c->ready_count++;
                c->computed_samples += count;
                c->inflight--;
                wake = true;
                if (!c->horizon_logged && c->computed_samples - c->out_consumed >= c->H_samples) {
                    c->horizon_logged = true;
                    c->horizon_logged_gen = c->generation;
                    int64_t upto = c->base_pts * c->rate + c->computed_samples; // pts only for diagnostics
                    (void)upto;
                    log_line("HORIZON gen=%" PRIu64 " computed=%.3fs ahead=%.3fs ready=%d pending=%d wall_ms=%" PRId64,
                             gen, c->computed_samples / (double)c->rate,
                             (c->computed_samples - c->out_consumed) / (double)c->rate,
                             c->ready_count, c->pending_count,
                             (int64_t)(mp_time_ns() / 1000000) - c->t0_ms);
                }
            }
        }
        mp_mutex_unlock(&c->lock);
        free(out);
        free_job(j);
        if (wake)
            mp_filter_wakeup(c->f);
    }
    free(h);
    MP_THREAD_RETURN();
}

// Forward declarations for callbacks; info must be static.
static void spell_process(struct mp_filter *f);
static void spell_reset(struct mp_filter *f);
static void spell_destroy(struct mp_filter *f);

static const struct mp_filter_info spell_filter = {
    .name = "lookahead-spike",
    .priv_size = sizeof(struct spell_ctx),
    .process = spell_process,
    .reset = spell_reset,
    .destroy = spell_destroy,
};

static void configure_locked(struct spell_ctx *c, struct mp_aframe *frame)
{
    c->rate = mp_aframe_get_rate(frame);
    c->channels = mp_aframe_get_channels(frame);
    c->format = mp_aframe_get_format(frame);
    c->chunk = (int)((int64_t)c->rate * c->chunk_ms / 1000);
    if (c->chunk < 2 * c->D + 1)
        c->chunk = 2 * c->D + 1;
    c->H_samples = (int)(c->horizon_sec * c->rate);
    if (c->H_samples < c->chunk)
        c->H_samples = c->chunk;
    // Raw ring only needs H + chunk + history + D future + margin for large frames.
    c->raw_cap = c->H_samples + 2 * c->chunk + 3 * c->D + 2 * c->rate + 4096;
    c->raw = calloc((size_t)c->raw_cap * c->channels, sizeof(float));
    c->cfg = mp_aframe_new_ref(frame);
    c->configured = c->raw && c->cfg;
    c->t0_ms = (int64_t)(mp_time_ns() / 1000000);
    if (c->configured) {
        log_line("CONFIG gen=%" PRIu64 " rate=%d ch=%d fmt=0x%x taps=%d D=%d H=%.3fs chunk=%d delay=%dms tail=%d raw_mb=%.1f",
                 c->generation, c->rate, c->channels, c->format, c->taps, c->D,
                 c->horizon_sec, c->chunk, c->delay_ms, c->tail_enabled ? 1 : 0,
                 (c->raw_cap * c->channels * sizeof(float)) / 1048576.0);
    } else {
        log_line("CONFIG_FAILED gen=%" PRIu64 " rate=%d ch=%d fmt=0x%x", c->generation,
                 c->rate, c->channels, c->format);
    }
}

static void spell_process(struct mp_filter *f)
{
    struct spell_ctx *c = f->priv;
    // Deliver ready audio / EOF when downstream asks.
    if (mp_pin_in_needs_data(f->ppins[1])) {
        struct spell_result *r = NULL;
        struct mp_aframe *cfg = NULL;
        bool send_eof = false;
        mp_mutex_lock(&c->lock);
        if (c->ready_head) {
            r = c->ready_head;
            c->ready_head = r->next;
            if (!c->ready_head)
                c->ready_tail = NULL;
            c->ready_count--;
            if (c->cfg)
                cfg = mp_aframe_new_ref(c->cfg);
        } else if (c->in_eof && c->all_scheduled && c->inflight == 0 &&
                   !c->pending_head && c->configured) {
            send_eof = true;
        }
        uint64_t gen = c->generation;
        mp_mutex_unlock(&c->lock);

        if (r && cfg) {
            struct mp_aframe *af = mp_aframe_create();
            mp_aframe_config_copy(af, cfg);
            bool ok = mp_aframe_alloc_data(af, r->count);
            if (ok) {
                uint8_t **data = mp_aframe_get_data_rw(af);
                bool planar = af_fmt_is_planar(c->format);
                int ch = c->channels;
                if (planar) {
                    for (int k = 0; k < ch; k++) {
                        float *dstp = (float *)data[k];
                        for (int n = 0; n < r->count; n++)
                            dstp[n] = r->samples[(size_t)n * ch + k];
                    }
                } else {
                    memcpy(data[0], r->samples, (size_t)r->count * ch * sizeof(float));
                }
                double pts = c->base_pts + r->out_index / (double)c->rate;
                mp_aframe_set_pts(af, pts);
                mp_mutex_lock(&c->lock);
                c->out_consumed += r->count;
                bool log_first = !c->first_output_logged_gen;
                c->first_output_logged_gen = true;
                c->outputs_this_gen++;
                c->samples_this_gen += r->count;
                c->total_outputs++;
                c->total_samples += r->count;
                int64_t wall = (int64_t)(mp_time_ns() / 1000000) - c->t0_ms;
                mp_mutex_unlock(&c->lock);
                if (log_first && gen == c->generation) {
                    log_line("FIRST_OUTPUT gen=%" PRIu64 " pts=%.6f samples=%d wall_ms=%" PRId64,
                             gen, pts, r->count, wall);
                }
                mp_pin_in_write(f->ppins[1], (struct mp_frame){MP_FRAME_AUDIO, af});
            } else {
                log_line("ALLOC_OUTPUT_FAILED gen=%" PRIu64 " count=%d", gen, r->count);
                mp_mutex_lock(&c->lock);
                c->out_consumed += r->count; // avoid loop on corrupt frame
                mp_mutex_unlock(&c->lock);
            }
            talloc_free(cfg);
            free_result(r);
        } else if (r) {
            free_result(r);
        }
        if (send_eof) {
            mp_mutex_lock(&c->lock);
            int64_t wall = (int64_t)(mp_time_ns() / 1000000) - c->t0_ms;
            mp_mutex_unlock(&c->lock);
            log_line("EOF_SENT gen=%" PRIu64 " gen_out=%.3fs gen_samples=%" PRId64 " stale=%" PRIu64 " wall_ms=%" PRId64,
                     gen, c->rate ? c->samples_this_gen / (double)c->rate : 0.0,
                     c->samples_this_gen, c->stale_discarded, wall);
            mp_pin_in_write(f->ppins[1], (struct mp_frame){MP_FRAME_EOF, NULL});
            return;
        }
    }

    // Schedule compute for any newly available input window.
    mp_mutex_lock(&c->lock);
    schedule_locked(c);
    bool signal = c->pending_head != NULL;
    bool can_read = c->configured && !c->in_eof && c->raw &&
                    (c->raw_end - (c->out_submitted > c->D ? c->out_submitted - c->D : 0)) <
                    c->raw_cap - c->rate;
    mp_mutex_unlock(&c->lock);
    if (signal)
        mp_cond_broadcast(&c->cond);

    // Pull up to a few input frames from the output chain.
    for (int iter = 0; iter < 8; iter++) {
        mp_mutex_lock(&c->lock);
        can_read = c->configured && !c->in_eof && c->raw &&
                   (c->raw_end - (c->out_submitted > c->D ? c->out_submitted - c->D : 0)) <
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
        if (frame.type == MP_FRAME_AUDIO) {
            struct mp_aframe *af = frame.data;
            int fmt = mp_aframe_get_format(af);
            int n = mp_aframe_get_size(af);
            int ch = mp_aframe_get_channels(af);
            int rate = mp_aframe_get_rate(af);
            if (fmt != AF_FORMAT_FLOAT && fmt != AF_FORMAT_FLOATP) {
                log_line("REJECT_FORMAT gen=%" PRIu64 " fmt=0x%x (require float)", c->generation, fmt);
                mp_frame_unref(&frame);
                break;
            }
            if (!c->configured) {
                mp_mutex_lock(&c->lock);
                double pts = mp_aframe_get_pts(af);
                c->base_pts = pts == MP_NOPTS_VALUE ? 0.0 : pts;
                configure_locked(c, af);
                mp_mutex_unlock(&c->lock);
            }
            bool room;
            mp_mutex_lock(&c->lock);
            int64_t keep_from = c->out_submitted > c->D ? c->out_submitted - c->D : 0;
            room = c->configured && n > 0 && n <= c->raw_cap &&
                   (c->raw_end - keep_from + n <= c->raw_cap) &&
                   ch == c->channels && rate == c->rate && fmt == c->format;
            if (room) {
                uint8_t **data = mp_aframe_get_data_ro(af);
                bool planar = af_fmt_is_planar(fmt);
                for (int i = 0; i < n; i++) {
                    int64_t pos = c->raw_end + i;
                    int slot = (int)(pos % c->raw_cap);
                    float *dstp = c->raw + (size_t)slot * ch;
                    if (planar) {
                        for (int k = 0; k < ch; k++)
                            dstp[k] = ((const float *)data[k])[i];
                    } else {
                        memcpy(dstp, ((const float *)data[0]) + (size_t)i * ch,
                               (size_t)ch * sizeof(float));
                    }
                }
                c->raw_end += n;
                schedule_locked(c);
                bool sig = c->pending_head != NULL;
                mp_mutex_unlock(&c->lock);
                if (sig)
                    mp_cond_broadcast(&c->cond);
            } else {
                mp_mutex_unlock(&c->lock);
                if (c->channels > 0 && (ch != c->channels || rate != c->rate || fmt != c->format)) {
                    log_line("CONFIG_CHANGE gen=%" PRIu64 " got rate=%d ch=%d fmt=0x%x", c->generation, rate, ch, fmt);
                }
                mp_pin_out_unread(f->ppins[0], frame);
                break;
            }
            mp_frame_unref(&frame);
            continue;
        } else if (frame.type == MP_FRAME_EOF) {
            mp_mutex_lock(&c->lock);
            c->in_eof = true;
            if (c->configured) {
                c->total_out = c->raw_end + (c->tail_enabled ? c->D : 0);
                schedule_locked(c);
            } else {
                c->all_scheduled = true;
            }
            bool sig = c->pending_head != NULL;
            mp_mutex_unlock(&c->lock);
            if (sig)
                mp_cond_broadcast(&c->cond);
            log_line("INPUT_EOF gen=%" PRIu64 " raw=%.3fs total_out=%.3fs",
                     c->generation, c->configured ? c->raw_end / (double)c->rate : 0.0,
                     c->configured ? c->total_out / (double)c->rate : 0.0);
            break;
        } else {
            mp_frame_unref(&frame);
            break;
        }
    }

    // Keep an input request outstanding when there is still room.
    mp_mutex_lock(&c->lock);
    can_read = c->configured && !c->in_eof && c->raw &&
               (c->raw_end - (c->out_submitted > c->D ? c->out_submitted - c->D : 0)) <
               c->raw_cap - c->rate;
    if (!c->configured && !c->in_eof)
        can_read = true;
    mp_mutex_unlock(&c->lock);
    if (can_read)
        mp_pin_out_request_data(f->ppins[0]);
}

static void spell_reset(struct mp_filter *f)
{
    struct spell_ctx *c = f->priv;
    mp_mutex_lock(&c->lock);
    c->generation++;
    c->reset_count++;
    uint64_t gen = c->generation;
    clear_pending_locked(c);
    clear_ready_locked(c);
    if (c->cfg) {
        talloc_free(c->cfg);
        c->cfg = NULL;
    }
    free(c->raw);
    c->raw = NULL;
    c->raw_cap = 0;
    c->configured = false;
    c->raw_end = c->out_submitted = c->out_consumed = c->computed_samples = c->total_out = 0;
    c->in_eof = false;
    c->all_scheduled = false;
    c->outputs_this_gen = 0;
    c->samples_this_gen = 0;
    c->horizon_logged = false;
    c->first_output_logged_gen = false;
    c->inflight = 0;
    uint64_t stale = c->stale_discarded;
    uint64_t pd = c->pending_dropped, rd = c->ready_dropped;
    int64_t t0 = c->t0_ms;
    mp_mutex_unlock(&c->lock);
    log_line("RESET gen=%" PRIu64 " resets=%" PRIu64 " generation_bumped pending_dropped=%" PRIu64 " ready_dropped=%" PRIu64 " stale=%" PRIu64,
             gen, c->reset_count, pd, rd, stale);
    (void)t0;
}

static void spell_destroy(struct mp_filter *f)
{
    struct spell_ctx *c = f->priv;
    mp_mutex_lock(&c->lock);
    c->stop = true;
    mp_cond_broadcast(&c->cond);
    mp_mutex_unlock(&c->lock);
    if (c->thread_started)
        mp_thread_join(c->thread);
    mp_mutex_lock(&c->lock);
    clear_pending_locked(c);
    clear_ready_locked(c);
    if (c->cfg) {
        talloc_free(c->cfg);
        c->cfg = NULL;
    }
    free(c->raw);
    c->raw = NULL;
    log_line("FINAL outputs=%" PRIu64 " samples=%" PRId64 " resets=%" PRIu64 " stale_discarded=%" PRIu64 " pending_dropped=%" PRIu64 " ready_dropped=%" PRIu64 " worker_jobs=%" PRIu64,
             c->total_outputs, c->total_samples, c->reset_count, c->stale_discarded,
             c->pending_dropped, c->ready_dropped, c->worker_jobs);
    mp_mutex_unlock(&c->lock);
    mp_mutex_destroy(&c->lock);
    mp_cond_destroy(&c->cond);
    mp_filter_free_children(f);
}

struct mp_filter *mp_lookahead_spike_create(struct mp_filter *parent)
{
    struct mp_filter *f = mp_filter_create(parent, &spell_filter);
    if (!f)
        return NULL;
    struct spell_ctx *c = f->priv;
    c->f = f;
    c->horizon_sec = env_double("MPV_LOOKAHEAD_H", 30.0, 0.25, 120.0);
    c->taps = env_int("MPV_LOOKAHEAD_TAPS", 65, 3, 4097);
    if ((c->taps & 1) == 0)
        c->taps++;
    c->D = c->taps / 2;
    c->chunk_ms = env_int("MPV_LOOKAHEAD_CHUNK_MS", 250, 10, 5000);
    c->delay_ms = env_int("MPV_LOOKAHEAD_DELAY_MS", 6, 0, 2000);
    c->tail_enabled = env_int("MPV_LOOKAHEAD_TAIL", 0, 0, 1) != 0;
    c->t0_ms = (int64_t)(mp_time_ns() / 1000000);
    mp_mutex_init(&c->lock);
    mp_cond_init(&c->cond);
    mp_filter_add_pin(f, MP_PIN_IN, "in");
    mp_filter_add_pin(f, MP_PIN_OUT, "out");
    if (mp_thread_create(&c->thread, worker_main, c) != 0) {
        log_line("THREAD_CREATE_FAILED");
        talloc_free(f);
        return NULL;
    }
    c->thread_started = true;
    log_line("INIT H=%.3fs taps=%d D=%d chunk_ms=%d delay_ms=%d tail=%d",
             c->horizon_sec, c->taps, c->D, c->chunk_ms, c->delay_ms, c->tail_enabled ? 1 : 0);
    return f;
}
