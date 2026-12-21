#!/usr/bin/env python3
"""Independent full-scale dense FIR spot-check against the 12s dense capture.

Compares selected output samples (all 16 channels) from ao=pcm WAV against a
NumPy float64 direct evaluation of the deterministic dense coefficients.
It does not call the Vulkan engine or its host-side helpers.
"""
import pathlib, struct, sys
import numpy as np

ROOT = pathlib.Path(__file__).resolve().parents[3]
RES = ROOT / "tools/MpvLookaheadSpike/results-vk"
L = 625001; D = (L - 1) // 2; SEED = 0x5EED1234

def load_wav(path):
    b = pathlib.Path(path).read_bytes(); pos = 12; data = None
    while pos + 8 <= len(b):
        cid = b[pos:pos+4]; n = struct.unpack_from("<I", b, pos+4)[0]; p = pos + 8
        if cid == b"data": data = b[p:p+n]
        pos = p + n + (n & 1)
    return np.frombuffer(data, dtype="<f4").reshape(-1, 16)

def dense_coeffs(path, length):
    k = np.arange(length, dtype=np.uint32)
    h = np.uint32((path * 0x9E3779B1) & 0xFFFFFFFF) ^ (k * np.uint32(0x85EBCA6B)) ^ np.uint32(SEED)
    h ^= h >> np.uint32(16); h *= np.uint32(0x7FEB352D)
    h ^= h >> np.uint32(15); h *= np.uint32(0x846CA68B)
    h ^= h >> np.uint32(16)
    u = (h & np.uint32(0x00FFFFFF)).astype(np.float32) / np.float32(8388607.5) - np.float32(1.0)
    scale = np.float32(np.sqrt(np.float32(3.0) / (np.float32(16.0) * np.float32(length))))
    return (u * scale).astype(np.float64)

def main():
    src_path = RES / "source12.f32"
    if not src_path.exists(): raise SystemExit(f"missing {src_path}; extract with ffmpeg pcm_f32le")
    src = np.fromfile(src_path, dtype="<f4").reshape(-1, 16)
    out = load_wav(RES / "dense12.wav")
    n_total = min(len(src), len(out)); assert n_total == 576000
    xpad = np.zeros((len(src) + 2 * D, 16), dtype=np.float32); xpad[D:D+len(src)] = src
    points = [0, 1, 65537, 300000, 575999]
    Xw = np.stack([xpad[n:n+L][::-1].astype(np.float64) for n in points], axis=1)  # L x S x 16
    expected = np.zeros((len(points), 16), dtype=np.float64)
    for o in range(16):
        for i in range(16):
            c = dense_coeffs(o * 16 + i, L)
            expected[:, o] += Xw[:, :, i].T @ c
    got = out[points].astype(np.float64)
    err = np.abs(got - expected)
    print("points", points)
    print("max_abs_error", float(err.max()), "rms_error", float(np.sqrt(np.mean(err*err))))
    print("expected_peak", float(np.abs(expected).max()), "got_peak", float(np.abs(got).max()))
    for idx, n in enumerate(points):
        print(f"n={n} maxErr={err[idx].max():.3e} expected0={expected[idx,0]:.9f} got0={got[idx,0]:.9f}")
    if not np.isfinite(got).all(): raise SystemExit("capture contains non-finite values")
    if err.max() > 2e-5: raise SystemExit("dense oracle spot-check failed")
    print("DENSE ORACLE SPOT-CHECK PASS")

if __name__ == "__main__": main()
