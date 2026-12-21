#!/usr/bin/env python3
"""Add the merged AES67 pull AO to an mpv source tree for FIR integration tests."""
import shutil, sys
from pathlib import Path
if len(sys.argv) != 3: raise SystemExit("usage: apply_ao_aes67.py <mpv-src> <aes67-output-worktree>")
root = Path(sys.argv[1]); wt = Path(sys.argv[2])
shutil.copy(wt / "native/mpv/ao_aes67.c", root / "audio/out/ao_aes67.c")
p = root / "meson.build"; t = p.read_text(encoding="utf-8")
if "ao_aes67.c" not in t:
    anchor = "wasapi = cc.has_header_symbol('audioclient.h', 'IAudioClient', required:\n"
    if anchor not in t: raise SystemExit("meson sndio anchor missing")
    t = t.replace(anchor, "if win32\n    sources += files('audio/out/ao_aes67.c')\nendif\n\n" + anchor, 1)
    p.write_text(t, encoding="utf-8"); print("patched meson.build")
p = root / "audio/out/ao.c"; t = p.read_text(encoding="utf-8")
if "audio_out_aes67" not in t:
    a1 = "extern const struct ao_driver audio_out_null;\n"
    if a1 not in t: raise SystemExit("ao.c extern anchor missing")
    t = t.replace(a1, a1 + "#ifdef _WIN32\nextern const struct ao_driver audio_out_aes67;\n#endif\n", 1)
    a2 = "#if HAVE_WASAPI\n    &audio_out_wasapi,\n#endif\n"
    if a2 not in t: raise SystemExit("ao.c table anchor missing")
    t = t.replace(a2, a2 + "#ifdef _WIN32\n    &audio_out_aes67,\n#endif\n", 1)
    p.write_text(t, encoding="utf-8"); print("patched ao.c")
print("AO AES67 overlay applied")
