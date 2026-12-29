#!/usr/bin/env python3
"""Zero-dependency consistency gate for SkyDesk release metadata, i18n READMEs, and docs.

Verifies that:
1. Code & packaging sources (pyproject.toml, server.json, win_ssh_gui/__init__.py,
   win_ssh_gui/mcp/schemas.py, cli/win-ssh-gui, windows/Program.cs, optional plugin manifests)
   match docs/METRICS.json on version.
2. Live MCP server introspection (mcp/win_ssh_gui_mcp.py) matches docs/METRICS.json on
   tool count, char count, and est_tokens for both canonical profiles (`default` and `full`),
   verifies opt-in `--allow-launch` (8 / 15 tools), verifies all 4 backward-compatible
   aliases (`core`, `frontier`, `local-sgr`, `realtime`), and verifies `server/discover`
   returns JSON-RPC `-32601 Method not found` (Codex CLI 0.180.0 compatibility).
3. User-facing docs (README.md, README.zh-CN.md, docs/i18n/README.ru.md,
   docs/i18n/README.ja.md, SKILL.md, llms.txt, server.json, docs/BENCHMARKS.md,
   docs/SPEC.md, docs/SECURITY.md) accurately state current version, binary size
   (218 KB / 223,232 B), tool counts, profile budgets, critical SKILL.md hints,
   and working relative doc links.
4. No stale current-state leaks (110 KB, 112.5 KB, 164 KB, 180 KB, mixed-denominator
   0/6 -> 2/3, Windsurf as primary chip) appear outside explicitly scoped historical sections.
"""
from __future__ import annotations

import argparse
import glob
import json
import os
import re
import subprocess
import sys
import tomllib
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
METRICS_PATH = ROOT / "docs" / "METRICS.json"

HISTORICAL_HEADING_RE = re.compile(
    r"^(#{1,4})\s+.*(?:v5\.2\.0|v5\.1\.0|v5\.0\.0|v4\.0\.0|v3\.\d|v2\.\d|v1\.\d|"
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


def _clean_mcp_env() -> dict[str, str]:
    return {k: v for k, v in os.environ.items() if not k.startswith(("SKYDESK_", "WIN_SSH_GUI_"))}


def _probe_mcp(repo_root: Path, extra_args: list[str]) -> tuple[str, list[dict], dict]:
    mcp_script = repo_root / "mcp" / "win_ssh_gui_mcp.py"
    reqs = "\n".join([
        json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2026-07-28"}}),
        json.dumps({"jsonrpc": "2.0", "id": 2, "method": "tools/list"}),
        json.dumps({"jsonrpc": "2.0", "id": 3, "method": "server/discover"}),
    ]) + "\n"
    proc = subprocess.run(
        [sys.executable, str(mcp_script), "--local", *extra_args],
        input=reqs,
        capture_output=True,
        text=True,
        check=True,
        cwd=str(repo_root),
        env=_clean_mcp_env(),
    )
    lines = [json.loads(line) for line in proc.stdout.strip().splitlines() if line.strip()]
    if len(lines) != 3:
        raise RuntimeError(f"Unexpected MCP output for args={extra_args}: {len(lines)} lines")
    return lines[0]["result"]["instructions"], lines[1]["result"]["tools"], lines[2]


def introspect_live_profiles(repo_root: Path) -> dict[str, dict[str, int]]:
    """Run the actual stdio MCP server for both canonical profiles and measure exact wire budgets."""
    out: dict[str, dict[str, int]] = {}
    for prof, extra in (("default", []), ("full", ["--profile", "full"])):
        instr, tools, _ = _probe_mcp(repo_root, extra)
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

    # Verify Codex CLI 0.180.0 compatibility (server/discover -> -32601), opt-in --allow-launch, and 4 legacy aliases
    _, def_tools, disc_resp = _probe_mcp(repo_root, [])
    if disc_resp.get("error", {}).get("code") != -32601:
        errors.append(f"MCP server/discover returned {disc_resp!r}, expected JSON-RPC error -32601")
    if any(t["name"] == "win_gui_launch" for t in def_tools):
        errors.append("default profile must NOT expose win_gui_launch without --allow-launch")

    _, def_launch_tools, _ = _probe_mcp(repo_root, ["--allow-launch"])
    if len(def_launch_tools) != live["default"]["tools"] + 1 or not any(t["name"] == "win_gui_launch" for t in def_launch_tools):
        errors.append(f"default + --allow-launch expected {live['default']['tools'] + 1} tools incl. win_gui_launch")

    _, full_launch_tools, _ = _probe_mcp(repo_root, ["--profile", "full", "--allow-launch"])
    if len(full_launch_tools) != live["full"]["tools"] + 1 or not any(t["name"] == "win_gui_launch" for t in full_launch_tools):
        errors.append(f"full + --allow-launch expected {live['full']['tools'] + 1} tools incl. win_gui_launch")

    for alias in ("core", "frontier", "local-sgr", "realtime"):
        _, alias_tools, _ = _probe_mcp(repo_root, ["--profile", alias])
        if len(alias_tools) != live["default"]["tools"]:
            errors.append(f"Legacy alias --profile {alias} returned {len(alias_tools)} tools != {live['default']['tools']}")


def check_readme_parity_and_links(repo_root: Path, metrics: dict, readme_files: list[str], errors: list[str]) -> None:
    profs = metrics["profiles"]
    mcp_marker = f"<!-- mcp-name: {metrics['mcp_registry_name']} -->"
    tests_str = str(metrics["tests_passed"])
    jump_str = metrics["local_sgr_jump"]
    def_tok = fmt_int(profs["default"]["est_tokens"])
    full_tok = fmt_int(profs["full"]["est_tokens"])
    full_tools = str(profs["full"]["tools"])
    def_tools = str(profs["default"]["tools"])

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
            (f"~{def_tok}", "default profile token budget"),
            (f"~{full_tok}", "full profile token budget"),
            (jump_str, "local VLM T4 pass jump"),
            (tests_str, "unit test count"),
            (full_tools, "full profile tool count"),
            (def_tools, "default profile tool count"),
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

    version_docs = readme_files + ["SKILL.md", "llms.txt", "docs/BENCHMARKS.md", "docs/SPEC.md", "docs/SECURITY.md"]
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

    for rel in ("README.md", "docs/SPEC.md", "llms.txt"):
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
            if rel == "llms.txt" and f"{pdata['tools']} tools" not in txt:
                errors.append(f"llms.txt: missing '{pdata['tools']} tools' for profile {prof!r}")

    skill_txt = (repo_root / "SKILL.md").read_text(encoding="utf-8")
    for tok in ("default", "full", "--fast", "--allow-launch", "exclude_process", "PrintWindow", "win_gui_status"):
        if tok not in skill_txt:
            errors.append(f"SKILL.md: missing required token/hint {tok!r}")
    if f"{profs['default']['tools']} tools" not in skill_txt:
        errors.append(f"SKILL.md: missing '{profs['default']['tools']} tools' for default profile")
    if f"{profs['full']['tools']} tools" not in skill_txt:
        errors.append(f"SKILL.md: missing '{profs['full']['tools']} tools' for full profile")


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
        f"default={p['default']['tools']}t/{p['default']['total_chars']}c (~{p['default']['est_tokens']} tok) "
        f"full={p['full']['tools']}t/{p['full']['total_chars']}c (~{p['full']['est_tokens']} tok) | "
        f"aliases=4 OK | codex_discover=-32601 OK"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
