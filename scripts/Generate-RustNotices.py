#!/usr/bin/env python3
"""Generate Licenses/ThirdPartyNotices-Rust.txt from cargo metadata.

Standard library only. Run from anywhere:
    python scripts/Generate-RustNotices.py
    python scripts/Generate-RustNotices.py --check
"""

import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys

TARGET = "x86_64-pc-windows-msvc"
ROOT_CRATE = "airtoss-engine"
LICENSE_FILE_RE = re.compile(r"^(license|licence|copying|unlicense)", re.IGNORECASE)
MIN_BODY_LEN = 200

MIT_BODY = """MIT License

Copyright (c) {copyright}

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE."""

BSD3_BODY = """BSD 3-Clause License

Copyright (c) {copyright}
All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its
   contributors may be used to endorse or promote products derived from
   this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE."""

# Verified from realfft 3.5.1 upstream LICENSE (3.5.0 shipped without a LICENSE file).
KNOWN_FALLBACK_COPYRIGHT = {
    "realfft": "2020 Henrik Enquist and RealFFT contributors",
}


def repo_root() -> Path:
    return Path(__file__).resolve().parent.parent


def find_cargo() -> tuple[str, dict[str, str]]:
    env = dict(os.environ)
    exe_name = "cargo.exe" if os.name == "nt" else "cargo"
    candidates: list[Path] = []

    cargo_home = env.get("CARGO_HOME")
    if cargo_home:
        candidates.append(Path(cargo_home) / "bin" / exe_name)
    candidates.append(Path.home() / ".cargo" / "bin" / exe_name)

    local_appdata = env.get("LOCALAPPDATA")
    if local_appdata:
        candidates.append(Path(local_appdata) / "WinPod.BuildTools" / "cargo" / "bin" / exe_name)
    candidates.append(Path.home() / "AppData" / "Local" / "WinPod.BuildTools" / "cargo" / "bin" / exe_name)

    for candidate in candidates:
        if candidate.is_file():
            cargo_bin = candidate.absolute()
            resolved_home = cargo_bin.parent.parent
            if cargo_home and Path(cargo_home).absolute() == resolved_home:
                env["CARGO_HOME"] = str(resolved_home)
            elif not cargo_home:
                env["CARGO_HOME"] = str(resolved_home)
            sibling_rustup = resolved_home.parent / "rustup"
            if sibling_rustup.is_dir() and (
                not env.get("RUSTUP_HOME") or "WinPod.BuildTools" in str(sibling_rustup)
            ):
                env["RUSTUP_HOME"] = str(sibling_rustup)
            return str(cargo_bin), env

    which = shutil.which("cargo")
    if which:
        return which, env
    raise SystemExit("cargo executable not found; set CARGO_HOME or add cargo to PATH")


def eval_cfg_expr(expr: str, cfg: dict[str, str]) -> bool:
    tokens = re.findall(r'\w+|"(?:[^"\\]|\\.)*"|[(),=]', expr)
    pos = 0

    def peek() -> str | None:
        return tokens[pos] if pos < len(tokens) else None

    def take() -> str:
        nonlocal pos
        tok = tokens[pos]
        pos += 1
        return tok

    def parse() -> bool:
        tok = take()
        if tok == "not":
            take()
            val = not parse()
            take()
            return val
        if tok in ("all", "any"):
            take()
            results: list[bool] = []
            if peek() != ")":
                while True:
                    results.append(parse())
                    if peek() == ",":
                        take()
                    else:
                        break
            take()
            return all(results) if tok == "all" else any(results)
        key = tok
        val = None
        if peek() == "=":
            take()
            val = take().strip('"')
        if key == "unix":
            return cfg.get("family") == "unix"
        if key == "windows":
            return cfg.get("family") == "windows"
        mapping = {
            "target_os": "os",
            "target_arch": "arch",
            "target_family": "family",
            "target_env": "env",
            "target_vendor": "vendor",
        }
        if key in mapping:
            return cfg.get(mapping[key]) == val
        return False

    return parse()


def platform_cfg(target: str) -> dict[str, str]:
    arch = target.split("-")[0]
    if "windows" in target:
        os_name, family, env_name = "windows", "windows", "msvc" if "msvc" in target else "gnu"
    elif "apple" in target or "darwin" in target:
        os_name, family, env_name = "macos", "unix", ""
    else:
        os_name, family, env_name = "linux", "unix", "gnu"
    return {"arch": arch, "os": os_name, "family": family, "env": env_name, "vendor": "unknown"}


def dep_kind_matches(kind: str | None, target: str | None, cfg: dict[str, str]) -> bool:
    if kind not in (None, "normal"):
        return False
    if target:
        if target.startswith("cfg("):
            return eval_cfg_expr(target.strip()[4:-1], cfg)
        return target == TARGET
    return True


def load_metadata(cargo_bin: str, env: dict[str, str], manifest_dir: Path) -> dict:
    cmd = [
        cargo_bin,
        "metadata",
        "--format-version",
        "1",
        "--locked",
        "--filter-platform",
        TARGET,
    ]
    proc = subprocess.run(
        cmd,
        cwd=str(manifest_dir),
        env=env,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        check=False,
    )
    if proc.returncode != 0:
        sys.stderr.buffer.write(proc.stderr)
        raise SystemExit(f"cargo metadata failed with exit code {proc.returncode}")
    return json.loads(proc.stdout.decode("utf-8"))


def normal_closure(meta: dict) -> list[dict]:
    packages = {p["id"]: p for p in meta["packages"]}
    nodes = {n["id"]: n for n in meta["resolve"]["nodes"]}
    root_id = meta["resolve"].get("root")
    if not root_id:
        root_id = next(p["id"] for p in meta["packages"] if p["name"] == ROOT_CRATE)

    cfg = platform_cfg(TARGET)
    adj: dict[str, set[str]] = {}
    for nid, node in nodes.items():
        out: set[str] = set()
        for dep in node.get("deps", []):
            for dk in dep.get("dep_kinds", []):
                if dep_kind_matches(dk.get("kind"), dk.get("target"), cfg):
                    out.add(dep["pkg"])
                    break
        adj[nid] = out

    seen = {root_id}
    stack = [root_id]
    while stack:
        cur = stack.pop()
        for nxt in adj.get(cur, ()):
            if nxt not in seen:
                seen.add(nxt)
                stack.append(nxt)

    third_party = [
        packages[pid]
        for pid in seen
        if pid != root_id and packages[pid]["name"] != ROOT_CRATE
    ]
    third_party.sort(key=lambda p: (p["name"], p["version"]))
    return third_party


def read_license_files(pkg: dict) -> tuple[list[tuple[str, str]], list[str], list[str]]:
    crate_dir = Path(pkg["manifest_path"]).resolve().parent
    all_files = [c for c in crate_dir.iterdir() if c.is_file()]
    paths: dict[str, Path] = {}
    for child in all_files:
        if LICENSE_FILE_RE.match(child.name):
            paths[child.name] = child

    lf = pkg.get("license_file")
    if lf:
        lf_path = Path(lf)
        if not lf_path.is_absolute():
            lf_path = crate_dir / lf_path
        if lf_path.is_file():
            paths.setdefault(lf_path.name, lf_path)

    bodies: list[tuple[str, str]] = []
    notes: list[str] = []
    copyrights: list[str] = []
    seen_paths: set[Path] = set()
    for name in sorted(paths.keys(), key=lambda s: s.lower()):
        path = paths[name]
        if path in seen_paths:
            continue
        seen_paths.add(path)
        raw = path.read_text(encoding="utf-8", errors="replace")
        text = raw.replace("\r\n", "\n").replace("\r", "\n").strip()
        if not text:
            continue
        if len(text) < MIN_BODY_LEN:
            notes.append(f"{name}: {text}")
        else:
            bodies.append((path.name, text))
        for line in text.splitlines():
            s = line.strip()
            if "copyright" in s.lower() and len(s) < 200 and s not in copyrights:
                copyrights.append(s)
    return bodies, notes, copyrights


def fallback_body(pkg: dict) -> tuple[str, str]:
    lic = pkg.get("license") or "MIT"
    name = pkg["name"]
    authors = ", ".join(pkg.get("authors") or []) or f"{name} contributors"
    holder = KNOWN_FALLBACK_COPYRIGHT.get(name, authors)
    if "BSD-3-Clause" in lic and lic.startswith("BSD"):
        return "BSD-3-Clause fallback text", BSD3_BODY.format(copyright=holder)
    return "MIT fallback text", MIT_BODY.format(copyright=holder)


def generate_notices() -> tuple[str, int, list[str]]:
    cargo_bin, env = find_cargo()
    root_dir = repo_root()
    meta = load_metadata(cargo_bin, env, root_dir / "Engine")
    crates = normal_closure(meta)

    crate_records = []
    groups: dict[str, dict] = {}
    missing_local: list[str] = []

    for pkg in crates:
        bodies, notes, copyrights = read_license_files(pkg)
        label_fallback = None
        if not bodies:
            missing_local.append(f"{pkg['name']} {pkg['version']}")
            label_fallback, fallback_text = fallback_body(pkg)
            bodies = [(label_fallback, fallback_text)]
        refs = []
        for label, text in bodies:
            group = groups.get(text)
            if group is None:
                group = {"id": f"L{len(groups) + 1:03d}", "text": text, "sources": set()}
                groups[text] = group
            group["sources"].add(f"{pkg['name']} {pkg['version']} ({label})")
            refs.append(f"{group['id']} [{label}]")
        crate_records.append({
            "pkg": pkg,
            "refs": sorted(set(refs), key=lambda r: r.split()[0]),
            "notes": notes,
            "copyrights": copyrights,
            "fallback": label_fallback is not None,
        })

    lines: list[str] = [
        "AirToss — Rust third-party notices",
        "==================================",
        "",
        "The AirToss audio engine (airtoss-engine) is licensed under GPL-3.0-or-later",
        "(see root LICENSE and Licenses/LICENSE). It statically links Rust crates from",
        "the normal dependency graph for target x86_64-pc-windows-msvc. Dev-only",
        "dependencies (such as alac) are not linked into release artifacts and are",
        "excluded; crates in the normal transitive closure (including procedural macro",
        "and code-generation dependencies) are included.",
        "",
        "Generated deterministically by scripts/Generate-RustNotices.py from:",
        "  cargo metadata --format-version 1 --locked --filter-platform x86_64-pc-windows-msvc",
        "Regenerate: python scripts/Generate-RustNotices.py",
        "Verify:     python scripts/Generate-RustNotices.py --check",
        "",
        f"Number of third-party crates covered: {len(crates)}",
        "",
        "PART 1 — SUMMARY TABLE",
        "Format: name version — license expression — authors",
        "=" * 78,
    ]
    for rec in crate_records:
        p = rec["pkg"]
        lic = p.get("license") or "SEE LICENSE FILE"
        authors = ", ".join(p.get("authors") or []) or "(authors not specified)"
        lines.append(f"{p['name']} {p['version']} — {lic} — {authors}")
    lines.append("")
    lines.append("PART 2 — PER-CRATE ATTRIBUTION AND LICENSE GROUPS")
    lines.append("=" * 78)
    for rec in crate_records:
        p = rec["pkg"]
        lic = p.get("license") or "SEE LICENSE FILE"
        repo = p.get("repository") or p.get("homepage") or "(no repository URL)"
        authors = ", ".join(p.get("authors") or []) or "(no authors listed)"
        lines.append(f"{p['name']} {p['version']}")
        lines.append(f"  License: {lic} | Repository: {repo}")
        lines.append(f"  Authors: {authors}")
        for cp in rec["copyrights"][:6]:
            lines.append(f"  Notice: {cp}")
        for note in rec["notes"]:
            lines.append(f"  Package note ({note[:90]})")
        lines.append(f"  License texts (see Part 3 groups): {', '.join(rec['refs'])}")
        if rec["fallback"]:
            lines.append("  Note: source package lacked a license file; standard fallback text supplied below.")
        lines.append("")

    lines.append("PART 3 — FULL LICENSE TEXTS (GROUPED BY IDENTICAL TEXT)")
    lines.append("=" * 78)
    for group in groups.values():
        lines.append("")
        lines.append(f"=== License group {group['id']} ===")
        lines.append("Applies to: " + "; ".join(sorted(group["sources"])))
        lines.append("")
        lines.append(group["text"])
        lines.append("")
    return "\n".join(lines), len(crates), missing_local


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="verify output matches without writing")
    args = parser.parse_args()

    out_path = repo_root() / "Licenses" / "ThirdPartyNotices-Rust.txt"
    content, count, missing = generate_notices()
    data = content.encode("utf-8")

    if args.check:
        # Git for Windows checkouts may convert LF to CRLF; compare normalized content.
        existing = out_path.read_bytes().replace(b"\r\n", b"\n") if out_path.is_file() else None
        if existing != data:
            print(f"STALE or MISSING: {out_path}", file=sys.stderr)
            return 1
        print(f"OK: {out_path} up to date ({count} crates, {len(data)} bytes)")
        return 0

    out_path.write_bytes(data)
    print(f"Wrote {out_path} ({count} crates, {len(data)} bytes)")
    if missing:
        print("Crates missing local license files (fallback used): " + ", ".join(missing))
    return 0


if __name__ == "__main__":
    sys.exit(main())


