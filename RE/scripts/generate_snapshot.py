#!/usr/bin/env python3
"""Generate NordSampleManager.Protocol/Simulation/snapshot.json from the HTML exports
in RE/Export Nordmanager/. The simulated device (SimulatedNordDevice) uses this snapshot
so the app can run without a connected Nord Stage 3.

The exports are the HTML tables written by the Windows Nord Sound Manager.
"""
import html
import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
EXPORT_DIR = ROOT / "RE" / "Export Nordmanager"
OUT_FILE = ROOT / "NordSampleManager.Protocol" / "Simulation" / "snapshot.json"

# Program category names -> ProgramCategory enum codes (see ProgramCategory.cs).
PROGRAM_CATEGORIES = {
    "Acoustic": 0, "Bass": 1, "Wind": 2, "Fantasy": 4, "FX": 5, "Lead": 6,
    "Organ": 7, "Pad": 8, "Guitar/Plucked": 10, "String": 11, "Synth": 12,
    "Grand": 21, "Upright": 22, "EPiano1": 23, "EPiano2": 24, "Clavinet": 27,
    "Harpsichord": 28, "Arpeggio": 30, "Undefined": 0xFFFFFFFF,
}

# Sample library category names -> codes (see SampInfo.cs SampCategoryExtensions).
SAMPLE_CATEGORIES = {
    "Bass": 0x00010000, "Accordion/Harm": 0x00030000, "Guitar/Plucked": 0x00050000,
    "Organ": 0x00060000, "Tuned Percussion": 0x00070001, "Piano": 0x00080000,
    "Solo Strings": 0x00090001, "Ensemble Strings": 0x00090002,
    "Analog Strings": 0x00090003, "Bass Synth": 0x000a0003,
    "Classic Synth": 0x000a0004, "Lead Synth": 0x000a0007, "Choir": 0x000b0000,
    "Solo Brass": 0x000c0001, "Ensemble Brass": 0x000c0002, "Orchestral": 0x000d0000,
    "Misc": 0x000e0000, "Mellotron": 0x00100000,
}

# Synth category names -> codes (see SynthInfo.cs SynthCategoryExtensions).
SYNTH_CATEGORIES = {
    "Drums": 0x00020000, "Effects": 0x00040000, "Tuned Percussion": 0x00070001,
    "Piano": 0x00080000, "Analog Strings": 0x00090003, "Pad Synth": 0x000a0001,
    "Bass Synth": 0x000a0003, "Classic Synth": 0x000a0004, "Lead Synth": 0x000a0007,
    "Misc": 0x000e0000, "Rhythmic": 0x00110000,
}

PIANO_BANKS = ["Grand", "Upright", "Electric", "Clav", "Digital", "Misc"]
LIB_128K = 128 * 1024


def read_rows(name):
    path = EXPORT_DIR / f"Nord Stage 3 {name} 2025-12-13.html"
    text = path.read_text(encoding="utf-8")
    table = re.search(r"<table.*?</table>", text, flags=re.S).group(0)
    rows = []
    for tr in re.findall(r"<tr>(.*?)</tr>", table, flags=re.S)[1:]:
        cells = [html.unescape(re.sub(r"<.*?>", "", td)).strip()
                 for td in re.findall(r"<t[dh][^>]*>(.*?)</t[dh]>", tr, flags=re.S)]
        rows.append(cells)
    return rows


def size_mb_to_bytes(text):
    return int(round(float(text.split()[0]) * 1024 * 1024))


def program_index(location):
    # HTML location 11..15, 21..25 ... maps to item index 0..24.
    return ((location // 10) - 1) * 5 + (location % 10 - 1)


def main():
    pianos = []
    for r in read_rows("Piano"):
        _, bank, loc, name, version, size, _ = r
        pianos.append({
            "bank": PIANO_BANKS.index(bank),
            "index": int(loc) - 1,
            "name": name,
            "version": version,
            "size": size_mb_to_bytes(size),
        })
    pianos.sort(key=lambda p: (p["bank"], p["index"]))

    programs = []
    for r in read_rows("Program"):
        _, bank, loc, name, category, version, piano_a = r[:7]
        programs.append({
            "bank": ord(bank.split()[-1]) - ord("A"),  # "Bank A" -> 0, "Bank N" -> 13
            "index": program_index(int(loc)),
            "name": name,
            "categoryCode": PROGRAM_CATEGORIES[category],
            "version": version,
            "pianoA": None if piano_a in ("", "(No sound)") else piano_a,
        })
    programs.sort(key=lambda p: (p["bank"], p["index"]))

    samples = []
    for r in read_rows("Samp Lib"):
        _, _, loc, name, category, version, size, _ = r
        samples.append({
            "index": int(loc) - 1,
            "name": name,
            "categoryCode": SAMPLE_CATEGORIES[category],
            "version": version,
            "size": size_mb_to_bytes(size),
        })
    samples.sort(key=lambda s: s["index"])

    synths = []
    for r in read_rows("Synth"):
        _, bank, loc, name, category, version = r[:6]
        synths.append({
            "bank": int(bank.split()[-1]) - 1,
            "index": int(loc) - 1,
            "name": name,
            "categoryCode": SYNTH_CATEGORIES[category],
            "version": version,
        })
    synths.sort(key=lambda s: (s["bank"], s["index"]))

    songs = []
    for r in read_rows("Song"):
        _, bank, loc, name, version = r[:5]
        song_programs = [p for p in r[5:10] if p and p != "(No sound)"]
        songs.append({
            "bank": int(bank.split()[-1]) - 1,
            "index": int(loc) - 1,
            "name": name,
            "version": version,
            "programs": song_programs,
        })
    songs.sort(key=lambda s: (s["bank"], s["index"]))

    for label, items in [("Piano", pianos), ("Program", programs), ("Sample", samples),
                         ("Synth", synths), ("Song", songs)]:
        for item in items:
            for key, value in item.items():
                if isinstance(value, str):
                    assert all(32 <= ord(c) <= 126 for c in value), (label, key, value)
                elif isinstance(value, list):
                    for name in value:
                        assert 3 <= len(name) < 128, (label, key, name)
                        assert all(32 <= ord(c) <= 126 for c in name), (label, key, name)

    # Storage numbers observed on the test device (see PROTOCOL.md).
    snapshot = {
        "pianoCategories": PIANO_BANKS,
        "pianos": pianos,
        "programs": programs,
        "samples": samples,
        "synths": synths,
        "songs": songs,
        "sampFreeBlocks": 568,
    }

    OUT_FILE.parent.mkdir(parents=True, exist_ok=True)
    OUT_FILE.write_text(json.dumps(snapshot, indent=1) + "\n", encoding="utf-8")
    print(f"Wrote {OUT_FILE}")
    print(f"pianos={len(pianos)} programs={len(programs)} samples={len(samples)} "
          f"synths={len(synths)} songs={len(songs)}")


if __name__ == "__main__":
    main()
