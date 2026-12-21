#!/usr/bin/env python3
"""Compare PCM captured from the custom mpv node with the float64 FIR oracle."""
import argparse, json, math, subprocess, tempfile
from pathlib import Path
import numpy as np

def decode(ffmpeg, src, dst):
    subprocess.run([ffmpeg, "-v", "error", "-y", "-i", str(src), "-map", "0:a:0",
                    "-vn", "-c:a", "pcm_f32le", "-f", "f32le", str(dst)], check=True)

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--fixture", required=True)
    ap.add_argument("--wav", required=True)
    ap.add_argument("--ffmpeg", required=True)
    ap.add_argument("--channels", type=int, default=16)
    ap.add_argument("--taps", type=int, default=65)
    ap.add_argument("--cutoff", type=float, default=0.12)
    ap.add_argument("--json-out")
    a = ap.parse_args()
    with tempfile.TemporaryDirectory() as td:
        raw_in, raw_out = Path(td) / "in.raw", Path(td) / "out.raw"
        decode(a.ffmpeg, a.fixture, raw_in)
        decode(a.ffmpeg, a.wav, raw_out)
        x = np.fromfile(raw_in, dtype="<f4").reshape(-1, a.channels).astype(np.float64)
        y = np.fromfile(raw_out, dtype="<f4").reshape(-1, a.channels).astype(np.float64)
    if x.shape != y.shape:
        raise SystemExit(f"shape mismatch: input {x.shape}, captured {y.shape}")
    D = a.taps // 2
    h = np.array([
        (2.0 * a.cutoff if k == 0 else math.sin(2.0 * math.pi * a.cutoff * k) / (math.pi * k))
        * (0.54 - 0.46 * math.cos(2.0 * math.pi * (k + D) / (2.0 * D)))
        for k in range(-D, D + 1)
    ], dtype=np.float64)
    h /= h.sum()
    N = len(x)
    pad = 1 << int(math.ceil(math.log2(N + len(h))))
    H = np.fft.rfft(h, pad)
    ref = np.empty_like(x)
    for c in range(a.channels):
        full = np.fft.irfft(np.fft.rfft(x[:, c], pad) * H, pad)
        ref[:, c] = full[D:D + N]   # zero-phase center at D; both boundaries zero-padded
    err = y - ref
    abs_err = np.abs(err)
    rms_err = float(np.sqrt(np.mean(err * err)))
    rms_ref = float(np.sqrt(np.mean(ref * ref)))
    rel = rms_err / rms_ref
    report = {
        "fixture": str(a.fixture), "wav": str(a.wav), "channels": a.channels,
        "samples_per_channel": int(N), "total_float_samples": int(err.size),
        "taps": a.taps, "D": D, "cutoff": a.cutoff,
        "input_peak": float(np.max(np.abs(x))), "input_rms": float(np.sqrt(np.mean(x * x))),
        "output_peak": float(np.max(np.abs(y))), "oracle_peak": float(np.max(np.abs(ref))),
        "max_abs_error": float(abs_err.max()), "rms_error": rms_err,
        "relative_rms_error": rel,
        "relative_rms_db": 20.0 * math.log10(rel),
        "absolute_rms_dbfs": 20.0 * math.log10(rms_err),
        "peak_error_dbfs": 20.0 * math.log10(float(abs_err.max())),
        "samples_within_1e_6": int(np.count_nonzero(abs_err <= 1e-6)),
        "first_64_max_error": float(abs_err[:64].max()),
        "interior_max_error": float(abs_err[64:-64].max()),
        "last_64_max_error": float(abs_err[-64:].max()),
        "pass": bool(abs_err.max() <= 1e-6 and np.isfinite(y).all()),
    }
    text = json.dumps(report, indent=2)
    print(text)
    if a.json_out:
        Path(a.json_out).write_text(text + "\n", encoding="utf-8")

if __name__ == "__main__":
    main()
