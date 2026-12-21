#!/usr/bin/env python3
"""Apply the real-Vulkan streaming lookahead node to an extracted mpv tree."""
import shutil, sys
from pathlib import Path
if len(sys.argv) != 2: raise SystemExit("usage: apply_vk_spike.py <mpv-src-dir>")
root = Path(sys.argv[1]); here = Path(__file__).resolve().parent
for name in ("af_lookahead_vk_spike.c", "af_lookahead_vk_spike.h"):
    # copy (not copy2): make Ninja see the overlay as newer than old objects.
    shutil.copy(here / name, root / "audio/filter" / name)
def patch(rel, old, new, marker=None):
    p = root / rel; text = p.read_text(encoding="utf-8")
    if (marker and marker in text) or new in text:
        print("already present:", rel); return text
    if text.count(old) != 1: raise SystemExit(f"expected one match in {rel}, got {text.count(old)}")
    text = text.replace(old, new); p.write_text(text, encoding="utf-8"); print("patched:", rel); return text
patch("meson.build", "    'audio/filter/af_format.c',\n", "    'audio/filter/af_format.c',\n    'audio/filter/af_lookahead_vk_spike.c',\n", marker="af_lookahead_vk_spike.c")
patch("player/audio.c", '#include "audio/format.h"\n', '#include "audio/format.h"\n#include "audio/filter/af_lookahead_vk_spike.h"\n', marker="af_lookahead_vk_spike.h")
p = root / "player/audio.c"; text = p.read_text(encoding="utf-8")
new = ('    mp_filter_add_pin(ao_c->ao_filter, MP_PIN_IN, "in");\n'
       '    // Spike knob: only insert the experimental node when a GPU worker pipe is configured;\n'
       '    // otherwise keep stock mpv audio output behavior.\n'
       '    if (getenv("MPV_LOOKAHEAD_PIPE") && getenv("MPV_LOOKAHEAD_PIPE")[0]) {\n'
       '        struct mp_filter *lookahead = mp_lookahead_vk_spike_create(ao_c->ao_filter);\n'
       '        if (!lookahead)\n'
       '            goto init_error;\n'
       '        mp_pin_connect(lookahead->pins[0], ao_c->filter->f->pins[1]);\n'
       '        mp_pin_connect(ao_c->ao_filter->pins[0], lookahead->pins[1]);\n'
       '    } else {\n'
       '        mp_pin_connect(ao_c->ao_filter->pins[0], ao_c->filter->f->pins[1]);\n'
       '    }\n')
if 'if (getenv("MPV_LOOKAHEAD_PIPE")' not in text:
    old = ('    mp_filter_add_pin(ao_c->ao_filter, MP_PIN_IN, "in");\n'
           '    struct mp_filter *lookahead = mp_lookahead_vk_spike_create(ao_c->ao_filter);\n'
           '    if (!lookahead)\n'
           '        goto init_error;\n'
           '    mp_pin_connect(lookahead->pins[0], ao_c->filter->f->pins[1]);\n'
           '    mp_pin_connect(ao_c->ao_filter->pins[0], lookahead->pins[1]);\n')
    if text.count(old) != 1:
        old = '    mp_filter_add_pin(ao_c->ao_filter, MP_PIN_IN, "in");\n    mp_pin_connect(ao_c->ao_filter->pins[0], ao_c->filter->f->pins[1]);\n'
    if text.count(old) != 1: raise SystemExit("audio.c wiring anchor not found")
    p.write_text(text.replace(old, new), encoding="utf-8"); print("patched audio.c wiring for Vulkan spike")
