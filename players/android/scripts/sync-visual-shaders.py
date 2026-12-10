#!/usr/bin/env python3
"""Writes the TV's VisualsShaders.kt from the desktop engine (players/desktop/renderer/js/music/visuals/engine.js): one
shader source for both players. VisualsShadersTest fails when the two drift; run this, then rebuild."""
import pathlib, re

root = pathlib.Path(__file__).resolve().parents[2]
engine = (root / "desktop/renderer/js/music/visuals/engine.js").read_text()
out = root / "android/app/src/main/java/com/snacks/player/tv/ui/music/visuals/VisualsShaders.kt"

named = dict(re.findall(r"const (V2|F2|DUST_UPDATE|DUST_DRAW_V|DUST_DRAW_F|SILK_V|SILK_F)=`([^`]*)`", engine))
block = engine[engine.index("const SRC={"):engine.index("\n};", engine.index("const SRC={"))]
passes = re.findall(r"\n(\w+):`([^`]*)`", block)
feedback = re.search(r"prog\(DUST_UPDATE,`([^`]*)`", engine).group(1)
for text in [*named.values(), *(b for _, b in passes), feedback]:
    assert '"""' not in text and "$" not in text, "a shader the Kotlin raw string cannot hold"

def raw(text):
    return '"""' + text + '"""'

lines = [
    "package com.snacks.player.tv.ui.music.visuals",
    "",
    "/**",
    " * The visuals' GLSL ES 3.00, exactly the desktop's (players/desktop/renderer/js/music/visuals/engine.js), written by",
    " * players/android/scripts/sync-visual-shaders.py; VisualsShadersTest fails when the two drift. Do not edit by hand.",
    " */",
    "object VisualsShaders {",
]
for name in ["V2", "F2", "DUST_UPDATE", "DUST_DRAW_V", "DUST_DRAW_F", "SILK_V", "SILK_F"]:
    lines.append(f"    const val {name} = {raw(named[name])}")
lines.append(f"    const val FEEDBACK_F = {raw(feedback)}")
lines.append("")
lines.append("    /** The full-screen passes, each appended to [F2] and run with [V2], by the desktop's names. */")
lines.append("    val PASSES: Map<String, String> = linkedMapOf(")
for name, body in passes:
    lines.append(f'        "{name}" to {raw(body)},')
lines.append("    )")
lines.append("}")
out.write_text("\n".join(lines) + "\n")
print(f"wrote {out.relative_to(root)}: {len(passes)} passes")
