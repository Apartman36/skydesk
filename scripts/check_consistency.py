#!/usr/bin/env python3
"""Zero-dependency consistency gate for SkyDesk release metadata, i18n READMEs, and docs.

Verifies that:
1. Code & packaging sources (pyproject.toml, server.json, win_ssh_gui/__init__.py,
   win_ssh_gui/mcp/schemas.py, cli/win-ssh-gui, windows/Program.cs, optional plugin manifests)
   match docs/METRICS.json on version.
2. Live MCP server introspection (mcp/win_ssh_gui_mcp.py --local --profile <p>) matches
   docs/METRICS.json on tool count, char count, and est_tokens for all 5 profiles.
3. User-facing docs (README.md, README.zh-CN.md, docs/i18n/README.ru.md,
   docs/i18n/README.ja.md, SKILL.md, llms.txt, server.json, docs/BENCHMARKS.md, docs/SPEC.md)
   accurately state current version, binary size (218 KB / 223,232 B), tool counts,
   profile budgets, and working relative doc links.
4. No stale current-state leaks (110 KB, 112.5 KB, 164 KB, 180 KB, 14 tools, Windsurf as
   primary chip) appear outside explicitly scoped historical sections.
"""
from __future__ import annotations

import argparse
import glob
import json
import re
import subprocess
import sys
import tomllib
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
METRICS_PATH = ROOT / "docs" / "METRICS.json"

HISTORICAL_HEADING_RE = re.compile(
    r"^(#{1,4})\s+.*(?:v5\.0\.0|v5\.1\.0|v4\.0\.0|v3\.\d|v2\.\d|v1\.\d|"
    r"Head-to-Head|Binary Evolution|Architecture Evolution|Historical|8K Context|Local VLM Computer Use)",
    re.IGNORECASE,
)
HEADING_RE = re.compile(r"^(#{1,6})\s+")
FENCED_BLOCK_RE = re.compile(r"```(?:powershell|json)\n(.*?)```", re.DOTALL)
REL_LINK_RE = re.compile(r'(?:href="|src="|srcset="|]\()([^)"#]+?)(?:#[^)"]*)?(?:"|\))')


def fmt_int(n: int) -> str:
    return f"{n:,}"


def collect_readmes(repo_root: Path, metrics: dict) -> list[str]:
    found = set(metrics.get("localized_readmes", []))
    for pattern in ("README*.md", "docs/i18n/README*.md"):
        for p in glob.glob(str(repo_root / pattern)):
            found.add(Path(p).relative_to(repo_root).as_posix())
    return sorted(found)


def introspect_live_profiles(repo_root: Path) -> dict[str, dict[str, int]]:
    """Run the actual stdio MCP server for every profile and measure exact wire budgets."""
    mcp_script = repo_root / "mcp" / "win_ssh_gui_mcp.py"
    reqs = "\n".join([
        json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2026-07-28"}}),
        json.dumps({"jsonrpc": "2.0", "id": 2, "method": "tools/list"}),
    ]) + "\n"
    out: dict[str, dict[str, int]] = {}
    for prof in ("full", "frontier", "local-sgr", "core", "realtime"):
        proc = subprocess.run(
            [sys.executable, str(mcp_script), "--local", "--profile", prof],
            input=reqs,
            capture_output=True,
            text=True,
            check=True,
            cwd=str(repo_root),
        )
        lines = [json.loads(line) for line in proc.stdout.strip().splitlines() if line.strip()]
        if len(lines) != 2:
            raise RuntimeError(f"Unexpected MCP output for profile={prof}: {len(lines)} lines")
        instr = lines[0]["result"]["instructions"]
        tools = lines[1]["result"]["tools"]
        tools_json = json.dumps(tools, separators=(",", ":"))
        total_chars = len(tools_json) + len(instr)
        out[prof] = {
            "tools": len(tools),
            "tools_chars": len(tools_json),
            "instructions_chars": len(instr),
            "total_chars": total_chars,
            "est_tokens": round(total_chars / 4),
        }
    return out


def check_code_versions(repo_root: Path, expected_ver: str, errors: list[str]) -> None:
    pyproj = tomllib.loads((repo_root / "pyproject.toml").read_text(encoding="utf-8"))
    py_ver = pyproj.get("project", {}).get("version")
    if py_ver != expected_ver:
        errors.append(f"pyproject.toml: version={py_ver!r} != {expected_ver!r}")

    pkg_init = (repo_root / "win_ssh_gui" / "__init__.py").read_text(encoding="utf-8")
    m_init = re.search(r'^__version__\s*=\s*"([^"]+)"', pkg_init, re.M)
    if not m_init or m_init.group(1) != expected_ver:
        errors.append(f"win_ssh_gui/__init__.py: __version__={m_init.group(1) if m_init else None!r} != {expected_ver!r}")

    srv = json.loads((repo_root / "server.json").read_text(encoding="utf-8"))
    if srv.get("version") != expected_ver:
        errors.append(f"server.json: version={srv.get('version')!r} != {expected_ver!r}")
    for idx, pkg in enumerate(srv.get("packages", [])):
        if pkg.get("version") != expected_ver:
            errors.append(f"server.json: packages[{idx}].version={pkg.get('version')!r} != {expected_ver!r}")

    schemas_txt = (repo_root / "win_ssh_gui" / "mcp" / "schemas.py").read_text(encoding="utf-8")
    m = re.search(r'^VERSION\s*=\s*"([^"]+)"', schemas_txt, re.M)
    if not m or m.group(1) != expected_ver:
        errors.append(f"win_ssh_gui/mcp/schemas.py: VERSION={m.group(1) if m else None!r} != {expected_ver!r}")

    cli_txt = (repo_root / "cli" / "win-ssh-gui").read_text(encoding="utf-8")
    m_cli = re.search(r'^VERSION\s*=\s*"([^"]+)"', cli_txt, re.M)
    if not m_cli or m_cli.group(1) != expected_ver:
        errors.append(f"cli/win-ssh-gui: VERSION={m_cli.group(1) if m_cli else None!r} != {expected_ver!r}")

    prog_txt = (repo_root / "windows" / "Program.cs").read_text(encoding="utf-8")
    m_cs = re.search(r'const\s+string\s+VERSION\s*=\s*"([^"]+)"', prog_txt)
    if not m_cs or m_cs.group(1) != expected_ver:
        errors.append(f"windows/Program.cs: VERSION={m_cs.group(1) if m_cs else None!r} != {expected_ver!r}")

    for rel in ("manifest.json", ".claude-plugin/plugin.json"):
        p = repo_root / rel
        if p.is_file():
            obj = json.loads(p.read_text(encoding="utf-8"))
            if obj.get("version") != expected_ver:
                errors.append(f"{rel}: version={obj.get('version')!r} != {expected_ver!r}")


def check_live_profiles(repo_root: Path, metrics: dict, errors: list[str]) -> None:
    live = introspect_live_profiles(repo_root)
    declared = metrics["profiles"]
    for prof, live_vals in live.items():
        if prof not in declared:
            errors.append(f"docs/METRICS.json: missing profile {prof!r}")
            continue
        for key in ("tools", "tools_chars", "instructions_chars", "total_chars", "est_tokens"):
            if declared[prof].get(key) != live_vals[key]:
                errors.append(
                    f"docs/METRICS.json: profiles.{prof}.{key}={declared[prof].get(key)} "
                    f"!= live {live_vals[key]} (run --refresh-profiles and update docs)"
                )


def check_readme_parity_and_links(repo_root: Path, metrics: dict, readme_files: list[str], errors: list[str]) -> None:
    profs = metrics["profiles"]
    mcp_marker = f"<!-- mcp-name: {metrics['mcp_registry_name']} -->"
    tests_str = str(metrics["tests_passed"])
    jump_str = metrics["local_sgr_jump"]
    frontier_tok = fmt_int(profs["frontier"]["est_tokens"])
    local_sgr_tok = fmt_int(profs["local-sgr"]["est_tokens"])
    full_tools = str(profs["full"]["tools"])

    en_path = repo_root / "README.md"
    en_txt = en_path.read_text(encoding="utf-8")
    first_line = en_txt.splitlines()[0].strip() if en_txt.splitlines() else ""
    if first_line != mcp_marker:
        errors.append(f"README.md:1 must be {mcp_marker!r}, got {first_line!r}")
    en_blocks = FENCED_BLOCK_RE.findall(en_txt)

    for rel in readme_files:
        p = repo_root / rel
        if not p.is_file():
            errors.append(f"Missing localized README: {rel}")
            continue
        txt = p.read_text(encoding="utf-8")
        if "\u2014" in txt:
            errors.append(f"{rel}: contains forbidden em-dash (U+2014)")
        for needle, label in (
            (f"~{frontier_tok}", "frontier token budget"),
            (f"~{local_sgr_tok}", "local-sgr token budget"),
            (jump_str, "local-sgr pass jump"),
            (tests_str, "unit test count"),
            (full_tools, "full profile tool count"),
        ):
            if needle not in txt:
                errors.append(f"{rel}: missing {label} ({needle!r})")

        blocks = FENCED_BLOCK_RE.findall(txt)
        if blocks != en_blocks:
            errors.append(f"{rel}: powershell/json fenced code blocks drifted from README.md")

        # Validate all relative doc, config, and asset links resolve on disk
        for m in REL_LINK_RE.finditer(txt):
            target = m.group(1).strip()
            if not target or target.startswith(("http://", "https://", "mailto:")):
                continue
            resolved = (p.parent / target).resolve()
            if not resolved.exists():
                errors.append(f"{rel}: broken relative link/asset {target!r}")


def check_required_doc_facts(repo_root: Path, metrics: dict, errors: list[str], warnings: list[str]) -> None:
    ver = metrics["version"]
    bin_bytes = metrics["binary"]["bytes"]
    kb_short = metrics["binary"]["kb_display"]
    kb_exact = metrics["binary"]["kb_exact"]
    bytes_re = re.compile(rf"\b{bin_bytes}\b|\b{re.escape(fmt_int(bin_bytes))}\b")
    kb_re = re.compile(rf"\b(?:{re.escape(kb_short)}|{re.escape(kb_exact)})\b")
    profs = metrics["profiles"]

    readme_files = collect_readmes(repo_root, metrics)
    check_readme_parity_and_links(repo_root, metrics, readme_files, errors)

    version_docs = readme_files + ["SKILL.md", "llms.txt", "docs/BENCHMARKS.md", "docs/SPEC.md"]
    for rel in version_docs:
        p = repo_root / rel
        if not p.is_file():
            errors.append(f"Missing required user-facing doc: {rel}")
            continue
        txt = p.read_text(encoding="utf-8")
        if ver not in txt:
            errors.append(f"{rel}: missing current version {ver!r}")

    for rel in readme_files + ["llms.txt", "server.json", "pyproject.toml", "docs/BENCHMARKS.md", "docs/SPEC.md"]:
        p = repo_root / rel
        if not p.is_file():
            continue
        txt = p.read_text(encoding="utf-8")
        if not kb_re.search(txt):
            errors.append(f"{rel}: missing current binary size ({kb_short} or {kb_exact})")
        if rel in ("README.md", "llms.txt", "docs/BENCHMARKS.md", "docs/SPEC.md") and not bytes_re.search(txt):
            errors.append(f"{rel}: missing exact byte size ({bin_bytes} or {fmt_int(bin_bytes)})")

    for rel in ("README.md", "docs/SPEC.md"):
        txt = (repo_root / rel).read_text(encoding="utf-8")
        for prof, pdata in profs.items():
            ch_str = fmt_int(pdata["total_chars"])
            tok_str = fmt_int(pdata["est_tokens"])
            if prof not in txt:
                errors.append(f"{rel}: missing profile {prof!r}")
                continue
            if ch_str not in txt and str(pdata["total_chars"]) not in txt:
                errors.append(f"{rel}: missing exact char budget {ch_str} for profile {prof!r}")
            if tok_str not in txt and str(pdata["est_tokens"]) not in txt:
                errors.append(f"{rel}: missing token budget ~{tok_str} for profile {prof!r}")

    # Verify llms.txt has all 5 profiles, exact tool counts, and near-exact char/token budgets
    llms_txt = (repo_root / "llms.txt").read_text(encoding="utf-8")
    for prof, pdata in profs.items():
        if prof not in llms_txt:
            errors.append(f"llms.txt: missing profile {prof!r}")
            continue
        ch_str = fmt_int(pdata["total_chars"])
        tok_str = fmt_int(pdata["est_tokens"])
        if f"{pdata['tools']} tools" not in llms_txt:
            errors.append(f"llms.txt: missing '{pdata['tools']} tools' for profile {prof!r}")
        if ch_str not in llms_txt and str(pdata["total_chars"]) not in llms_txt:
            m_prof = re.search(rf"--profile\s+{re.escape(prof)}[^\n]*?`([\d,]+)`\s*chars", llms_txt)
            if m_prof:
                found_chars = int(m_prof.group(1).replace(",", ""))
                delta = abs(found_chars - pdata["total_chars"])
                if delta > 64:
                    errors.append(f"llms.txt: profile {prof!r} chars={found_chars} != live {pdata['total_chars']}")
                else:
                    warnings.append(
                        f"llms.txt: profile {prof!r} chars={found_chars} (~{round(found_chars/4)}) "
                        f"differs slightly from live {ch_str} (~{tok_str}); sync llms.txt"
                    )
            else:
                errors.append(f"llms.txt: missing char budget {ch_str} for profile {prof!r}")

    skill_txt = (repo_root / "SKILL.md").read_text(encoding="utf-8")
    for prof in profs:
        if prof not in skill_txt:
            errors.append(f"SKILL.md: missing profile {prof!r}")
    if f"{profs['full']['tools']} tools" not in skill_txt:
        errors.append(f"SKILL.md: missing '{profs['full']['tools']} tools' for full profile")
    if f"{profs['realtime']['tools']} tools" not in skill_txt:
        errors.append(f"SKILL.md: missing '{profs['realtime']['tools']} tools' for realtime profile")


def check_forbidden_current_terms(repo_root: Path, metrics: dict, errors: list[str]) -> None:
    rules = [
        (re.compile(item["pattern"], re.IGNORECASE), item["reason"])
        for item in metrics["forbidden_current_terms"]
    ]
    markers = [m.lower() for m in metrics.get("historical_line_markers", [])]

    readme_files = collect_readmes(repo_root, metrics)
    targets = readme_files + [
        "SKILL.md",
        "llms.txt",
        "server.json",
        "pyproject.toml",
        "docs/BENCHMARKS.md",
        "docs/SPEC.md",
        "docs/HUMAN_INPUT.md",
        "docs/SECURITY.md",
    ]
    if (repo_root / "manifest.json").is_file():
        targets.append("manifest.json")

    ver = metrics["version"]
    for rel in targets:
        p = repo_root / rel
        if not p.is_file():
            continue
        historical_level: int | None = None
        for lineno, line in enumerate(p.read_text(encoding="utf-8").splitlines(), start=1):
            stripped = line.strip()
            hm = HEADING_RE.match(stripped)
            if hm:
                lvl = len(hm.group(1))
                if historical_level is not None and lvl <= historical_level:
                    historical_level = None
                if historical_level is None and HISTORICAL_HEADING_RE.match(stripped):
                    if f"v{ver}" not in stripped or "evolution" in stripped.lower():
                        historical_level = lvl
            if historical_level is not None:
                continue
            low = line.lower()
            if any(m in low for m in markers):
                continue
            for rx, reason in rules:
                if rx.search(line):
                    errors.append(f"{rel}:{lineno}: stale/forbidden current claim -> {reason}\n    {stripped[:140]}")


def check_compiled_binary(bin_path: Path, metrics: dict, tolerance: int, errors: list[str]) -> None:
    if not bin_path.is_file():
        errors.append(f"--check-binary: file not found: {bin_path}")
        return
    actual = bin_path.stat().st_size
    ceiling = metrics["binary"]["ci_max_bytes"]
    expected = metrics["binary"]["bytes"]
    if actual > ceiling:
        errors.append(f"Compiled binary {actual} B exceeds ci_max_bytes {ceiling} B")
    if abs(actual - expected) > tolerance:
        errors.append(
            f"Compiled binary size {actual} B drifted from docs/METRICS.json {expected} B "
            f"(tolerance={tolerance} B). Update docs/METRICS.json and user-facing docs."
        )


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="SkyDesk release metadata & doc consistency gate")
    ap.add_argument("--repo", type=Path, default=ROOT, help="Repository root path")
    ap.add_argument("--refresh-profiles", action="store_true", help="Rewrite docs/METRICS.json profiles from live MCP server")
    ap.add_argument("--check-binary", type=Path, default=None, help="Verify compiled win-ssh-gui.exe byte size")
    ap.add_argument("--size-tolerance-bytes", type=int, default=4096, help="Allowed binary byte delta vs METRICS.json")
    args = ap.parse_args(argv)

    metrics_file = args.repo / "docs" / "METRICS.json"
    metrics = json.loads(metrics_file.read_text(encoding="utf-8"))

    if args.refresh_profiles:
        metrics["profiles"] = introspect_live_profiles(args.repo)
        metrics_file.write_text(json.dumps(metrics, indent=2) + "\n", encoding="utf-8")
        print(f"Updated {metrics_file} with live MCP profile budgets.")
        return 0

    errors: list[str] = []
    warnings: list[str] = []
    check_code_versions(args.repo, metrics["version"], errors)
    check_live_profiles(args.repo, metrics, errors)
    check_required_doc_facts(args.repo, metrics, errors, warnings)
    check_forbidden_current_terms(args.repo, metrics, errors)
    if args.check_binary is not None:
        check_compiled_binary(args.check_binary, metrics, args.size_tolerance_bytes, errors)

    for w in warnings:
        print(f"CONSISTENCY GATE WARNING: {w}", file=sys.stderr)

    if errors:
        print(f"CONSISTENCY GATE FAILED ({len(errors)} issue(s)):", file=sys.stderr)
        for err in errors:
            print(f"  - {err}", file=sys.stderr)
        return 1

    p = metrics["profiles"]
    readmes = collect_readmes(args.repo, metrics)
    print(
        f"CONSISTENCY GATE PASS: v{metrics['version']} | {metrics['binary']['kb_exact']} "
        f"({metrics['binary']['bytes']:,} B) | {len(readmes)} READMEs | "
        f"full={p['full']['tools']}t/{p['full']['total_chars']}c "
        f"frontier={p['frontier']['tools']}t/{p['frontier']['total_chars']}c "
        f"local-sgr={p['local-sgr']['tools']}t/{p['local-sgr']['total_chars']}c "
        f"core={p['core']['tools']}t/{p['core']['total_chars']}c "
        f"realtime={p['realtime']['tools']}t/{p['realtime']['total_chars']}c"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
