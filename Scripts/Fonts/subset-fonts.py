#!/usr/bin/env python3
"""Subset Tide's bundled fonts to what the app actually uses.

Why: the full FluentSystemIcons fonts are ~3.2 MB combined and Tide only
references a few dozen symbols; the Rubik variable font is only ever used
as "Rubik Light" (wght=300) in the Byfron bootstrapper dialog. Together
the subsets save ~3.2 MB in Tide.exe.

IMPORTANT: if you add a new SymbolRegular/SymbolFilled name anywhere in
Seastrap XAML/code (or Wpf.Ui templates), the subset fonts in the tree do
NOT contain it and the icon will render as a missing glyph. To fix:
restore the full upstream FluentSystemIcons-*.ttf (from Wpf.Ui) and the
full Rubik variable font, then run this script again. It refuses to run
against an already-subset font that is missing required glyphs.

Requires: pip install fonttools
Usage:    python3 Scripts/Fonts/subset-fonts.py
"""
import glob
import os
import re
import subprocess
import sys
import tempfile

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))

# glyphs referenced as raw codepoints in Wpf.Ui templates/code
# (FontIcon default, SymbolIcon default, MenuItem checkmark, Navigation)
LITERAL_CODEPOINTS = {0xE006, 0xEA01, 0xF294, 0xEBD8}

RUBIK_UNICODES = (
    "U+0000-00FF,U+0100-024F,U+2000-206F,U+2070-209F,U+20A0-20BF,"
    "U+2100-214F,U+2190-21FF,U+2212,U+2713,U+2717"
)


def collect_symbol_names():
    names = set()
    for base in ("Seastrap", os.path.join("wpfui", "src", "Wpf.Ui")):
        for path in glob.glob(os.path.join(ROOT, base, "**", "*.xaml"), recursive=True):
            text = open(path, encoding="utf-8-sig", errors="ignore").read()
            # Value= covers <Setter Property="Symbol" Value="..."/> in
            # Wpf.Ui templates (InfoBar, PasswordBox, CheckBox, ...);
            # non-icon values are filtered out by the enum lookup below
            names.update(re.findall(r'(?:Icon|Symbol|HeaderIcon|Value)="([A-Z][A-Za-z0-9]+)"', text))
            # {x:Static common:SymbolRegular.ChevronLeft24} in templates
            names.update(re.findall(r"Symbol(?:Regular|Filled)\.([A-Za-z0-9_]+)", text))
        for path in glob.glob(os.path.join(ROOT, base, "**", "*.cs"), recursive=True):
            if os.path.basename(path) in ("SymbolRegular.cs", "SymbolFilled.cs"):
                continue
            text = open(path, encoding="utf-8-sig", errors="ignore").read()
            names.update(re.findall(r"Symbol(?:Regular|Filled)\.([A-Za-z0-9_]+)", text))
    names.discard("Empty")
    return names


def parse_enum(file_name):
    path = os.path.join(ROOT, "wpfui", "src", "Wpf.Ui", "Common", file_name)
    text = open(path, encoding="utf-8-sig").read()
    return {name: int(cp, 16) for name, cp in
            re.findall(r"^\s+([A-Za-z0-9_]+) = 0x([0-9A-Fa-f]+),", text, re.M)}


def subset(font_path, codepoints):
    from fontTools.ttLib import TTFont

    cmap = TTFont(font_path).getBestCmap()
    missing = sorted(cp for cp in codepoints if cp not in cmap)
    if missing:
        sys.exit(
            f"{font_path} is missing {len(missing)} required glyphs "
            f"(e.g. U+{missing[0]:04X}); restore the full upstream font first."
        )
    with tempfile.NamedTemporaryFile("w", suffix=".txt", delete=False) as f:
        f.write(",".join(f"U+{cp:04X}" for cp in sorted(codepoints)))
        unicodes_file = f.name
    out = font_path + ".subset"
    subprocess.run(
        [sys.executable, "-m", "fontTools.subset", font_path,
         f"--unicodes-file={unicodes_file}", f"--output-file={out}",
         "--name-IDs=*", "--name-legacy",
         "--notdef-glyph", "--notdef-outline", "--recommended-glyphs"],
        check=True)
    print(f"{os.path.relpath(font_path, ROOT)}: "
          f"{os.path.getsize(font_path)} -> {os.path.getsize(out)} bytes")
    os.replace(out, font_path)


def main():
    names = collect_symbol_names()
    print(f"{len(names)} symbol names referenced")
    for enum_file, font_name in (
        ("SymbolRegular.cs", "FluentSystemIcons-Regular.ttf"),
        ("SymbolFilled.cs", "FluentSystemIcons-Filled.ttf"),
    ):
        enum = parse_enum(enum_file)
        # keep exactly the referenced symbol names (both fonts get the
        # same set, so IconFilled toggles keep working). Keeping every
        # size variant of each base name cost ~66 KB for glyphs nothing
        # references; verified 2026-12-09 that all references are static
        # XAML/code names collected above plus LITERAL_CODEPOINTS.
        keep = {n for n in names if n in enum}
        codepoints = {enum[n] for n in keep} | LITERAL_CODEPOINTS
        font_path = os.path.join(
            ROOT, "wpfui", "src", "Wpf.Ui", "Fonts", font_name)
        subset(font_path, codepoints)

    # Rubik: instantiate the Light (wght=300) instance Tide uses, then
    # subset to Latin + punctuation/symbols (Japanese falls back anyway).
    # Skip when the tree copy is already the instanced subset (no fvar).
    rubik = os.path.join(
        ROOT, "Seastrap", "Resources", "Fonts", "Rubik-VariableFont_wght.ttf")
    from fontTools.ttLib import TTFont
    if "fvar" not in TTFont(rubik):
        print("Rubik: already instanced subset, skipping")
        return
    with tempfile.TemporaryDirectory() as tmp:
        instanced = os.path.join(tmp, "rubik-300.ttf")
        subprocess.run(
            [sys.executable, "-m", "fontTools.varLib.instancer", rubik,
             "wght=300", "-o", instanced], check=True)
        out = rubik + ".subset"
        subprocess.run(
            [sys.executable, "-m", "fontTools.subset", instanced,
             f"--unicodes={RUBIK_UNICODES}", f"--output-file={out}",
             "--name-IDs=*", "--name-legacy",
             "--notdef-glyph", "--notdef-outline", "--layout-features=*"],
            check=True)
        print(f"{os.path.relpath(rubik, ROOT)}: "
              f"{os.path.getsize(rubik)} -> {os.path.getsize(out)} bytes")
        os.replace(out, rubik)


if __name__ == "__main__":
    main()
