#!/usr/bin/env python3
"""Merge per-module i18n fragment JSONs into Core/Strings.en.json and Strings.zh.json."""
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
FRAG_DIR = ROOT / "backups" / "i18n"
EN_PATH = ROOT / "Core" / "Strings.en.json"
ZH_PATH = ROOT / "Core" / "Strings.zh.json"

PLACEHOLDER_RE = re.compile(r"\{\d+(?::[^}]+)?\}")
CJK_RE = re.compile(r"[一-鿿]")


def placeholders(text: str) -> set[str]:
    return set(m.group(0).split(":")[0] for m in PLACEHOLDER_RE.finditer(text))


def load_json(path: Path) -> dict:
    return json.loads(path.read_text(encoding="utf-8"))


def main() -> int:
    existing_en = load_json(EN_PATH) if EN_PATH.exists() else {}
    existing_zh = load_json(ZH_PATH)
    merged_en = dict(existing_en)
    merged_zh = dict(existing_zh)

    if not FRAG_DIR.is_dir():
        print("No fragment directory found.", file=sys.stderr)
        return 1

    conflicts = []
    bad_placeholders = []
    allowed = {"ui-main.json", "ui-play.json", "ui-extra.json", "tray.json", "hostcore.json",
               "ui-main.zhmap.json", "ui-play.zhmap.json", "ui-extra.zhmap.json", "tray.zhmap.json", "hostcore.zhmap.json"}
    for frag in sorted(f for f in FRAG_DIR.glob("*.json") if f.name in allowed):
        data = load_json(frag)
        is_zhmap = frag.name.endswith(".zhmap.json")
        target = merged_zh if is_zhmap else merged_en
        added = 0
        for key, value in data.items():
            if not isinstance(key, str) or not isinstance(value, str) or not key or not value:
                bad_placeholders.append((frag.name, "empty/non-string", str(key)[:40]))
                continue
            if placeholders(key) != placeholders(value):
                bad_placeholders.append((frag.name, "placeholder-mismatch", key[:80]))
                continue
            if key in target and target[key] != value:
                if is_zhmap:
                    # Keep curated existing Strings.zh.json values authoritative.
                    continue
                conflicts.append((key, target[key], value))
                # Prefer the existing translation if we already had one, otherwise first-seen.
                continue
            if key not in target:
                target[key] = value
                added += 1
        print(f"{frag.name}: +{added} entries ({'zhmap' if is_zhmap else 'en'})")

    if bad_placeholders:
        print("Invalid placeholder or empty entries:", file=sys.stderr)
        for item in bad_placeholders[:30]:
            print("  ", item, file=sys.stderr)

    EN_PATH.write_text(json.dumps(dict(sorted(merged_en.items())), ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    ZH_PATH.write_text(json.dumps(dict(sorted(merged_zh.items())), ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"Wrote Strings.en.json ({len(merged_en)} keys) and Strings.zh.json ({len(merged_zh)} keys)")
    if conflicts:
        print(f"Conflicting duplicate en translations resolved (first kept): {len(conflicts)}")

    missing_z = collect_missing_lz(merged_en)
    print(f"Unmapped L.Z literals in source: {len(missing_z)}")
    for m in missing_z[:25]:
        print("  missing L.Z:", repr(m[:90]))

    return 0


def iter_cs_strings(text: str):
    i = 0
    n = len(text)
    while i < n:
        if text[i] == '"':
            start = i + 1
            buf = []
            i += 1
            while i < n:
                c = text[i]
                if c == "\\" and i + 1 < n:
                    nxt = text[i + 1]
                    if nxt == "n": buf.append("\n")
                    elif nxt == "r": buf.append("\r")
                    elif nxt == "t": buf.append("\t")
                    elif nxt == "0": buf.append("\0")
                    elif nxt == '"': buf.append('"')
                    elif nxt == "\\": buf.append("\\")
                    else: buf.extend(["\\", nxt])
                    i += 2
                    continue
                if c == '"':
                    yield "".join(buf)
                    i += 1
                    break
                buf.append(c)
                i += 1
        else:
            i += 1


def collect_missing_lz(dictionary: dict) -> list[str]:
    missing = set()
    for folder, pattern in [("UI", "*.cs"), ("Host", "*.cs"), ("Core", "*.cs")]:
        for f in (ROOT / folder).glob(pattern):
            txt = f.read_text(encoding="utf-8", errors="ignore")
            for m in re.finditer(r"\bL\.Z\s*\(\s*\"((?:\\.|[^\"\\])*)\"", txt):
                raw = '"' + m.group(1) + '"'
                val = next(iter_cs_strings(raw), None)
                if val is not None and CJK_RE.search(val) and val not in dictionary:
                    missing.add(val)
    return sorted(missing)


if __name__ == "__main__":
    raise SystemExit(main())
