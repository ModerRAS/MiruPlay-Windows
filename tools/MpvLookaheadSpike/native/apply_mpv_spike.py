#!/usr/bin/env python3
"""Apply the experimental lookahead node to an extracted mpv source tree."""
import shutil
import sys
from pathlib import Path

if len(sys.argv) != 2:
    raise SystemExit("usage: apply_mpv_spike.py <mpv-src-dir>")
root = Path(sys.argv[1])
here = Path(__file__).resolve().parent

shutil.copy2(here / "af_lookahead_spike.c", root / "audio/filter/af_lookahead_spike.c")
shutil.copy2(here / "af_lookahead_spike.h", root / "audio/filter/af_lookahead_spike.h")

def patch_once(rel, old, new):
    p = root / rel
    text = p.read_text(encoding="utf-8")
    if new in text or (rel == "meson.build" and "af_lookahead_spike.c" in text):
        print("already patched:", rel)
        return
    if text.count(old) != 1:
        raise SystemExit(f"expected one match in {rel}, got {text.count(old)}")
    p.write_text(text.replace(old, new), encoding="utf-8")
    print("patched:", rel)

patch_once("meson.build",
    "    'audio/filter/af_format.c',\n",
    "    'audio/filter/af_format.c',\n    'audio/filter/af_lookahead_spike.c',\n")

patch_once("player/audio.c",
    '#include "audio/format.h"\n',
    '#include "audio/format.h"\n#include "audio/filter/af_lookahead_spike.h"\n')

patch_once("player/audio.c",
    '    mp_filter_add_pin(ao_c->ao_filter, MP_PIN_IN, "in");\n'
    '    mp_pin_connect(ao_c->ao_filter->pins[0], ao_c->filter->f->pins[1]);\n',
    '    mp_filter_add_pin(ao_c->ao_filter, MP_PIN_IN, "in");\n'
    '    struct mp_filter *lookahead = mp_lookahead_spike_create(ao_c->ao_filter);\n'
    '    if (!lookahead)\n'
    '        goto init_error;\n'
    '    mp_pin_connect(lookahead->pins[0], ao_c->filter->f->pins[1]);\n'
    '    mp_pin_connect(ao_c->ao_filter->pins[0], lookahead->pins[1]);\n')
