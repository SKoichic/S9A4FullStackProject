#!/usr/bin/env python3
"""T0 gate: verify that server persistence boundaries stay inventoried.

This is deliberately a source-boundary audit, not a gameplay or database test.
Every current direct filesystem side effect and every legacy PostgreSQL source
file must match an explicit owner/target entry. FileDb fields are checked by
name and declared type. Adding, removing or moving a covered line requires an
intentional change to the corresponding manifest.
"""

from __future__ import annotations

import json
import re
import sys
from collections import Counter
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
SERVER = ROOT / "Server" / "DNFServer"
AUDIT_DIR = Path(__file__).resolve().parent

FILE_WRITE_PATTERN = re.compile(
    r"(?<![\w.\"])"
    r"(?:"
    r"File\.(?:WriteAll(?:Text|Bytes|Lines)|AppendAll(?:Text|Lines)|Copy|Move|Delete|"
    r"Create|CreateText|OpenWrite|Open|Replace)\s*\("
    r"|File\.(?:WriteAll(?:Text|Bytes|Lines)|AppendAll(?:Text|Lines)|Copy|Move|Delete|"
    r"Create|CreateText|OpenWrite|Open|Replace)Async\s*\("
    r"|new\s+(?:FileStream|StreamWriter)\s*\("
    r"|Directory\.(?:CreateDirectory|Delete|Move)\s*\("
    r")"
)
POSTGRES_PATTERN = re.compile(r"\bNpgsql\w*\b")
FIELD_PATTERN = re.compile(
    r"^\s*public\s+(.+?)\s+([A-Za-z_]\w*)\s*\{\s*get;\s*set;\s*\}\s*"
)


def fail(message: str) -> None:
    raise SystemExit(f"ERROR: {message}")


def load_manifest(name: str) -> dict:
    path = AUDIT_DIR / name
    try:
        value = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as exc:
        fail(f"cannot read {path}: {exc}")
    if value.get("schema") != 1:
        fail(f"{name}: expected schema 1")
    return value


def normalize_space(value: str) -> str:
    # Type spelling comparisons ignore formatting whitespace only; names and
    # generic arguments remain exact.
    return re.sub(r"\s+", "", value.strip())


def production_sources() -> list[Path]:
    result: list[Path] = []
    for path in sorted(SERVER.rglob("*.cs")):
        relative = path.relative_to(SERVER)
        if any(part in {"bin", "obj", "SelfTests"} for part in relative.parts):
            continue
        result.append(path)
    return result


def source_lines(path: Path) -> list[str]:
    return path.read_text(encoding="utf-8-sig", errors="replace").splitlines()


def is_comment(line: str) -> bool:
    stripped = line.lstrip()
    return stripped.startswith("//") or stripped.startswith("/*") or stripped.startswith("*")


def scan_file_writes() -> Counter[tuple[str, str]]:
    found: Counter[tuple[str, str]] = Counter()
    for path in production_sources():
        relative = path.relative_to(ROOT).as_posix()
        for line in source_lines(path):
            if is_comment(line) or FILE_WRITE_PATTERN.search(line) is None:
                continue
            found[(relative, line.strip())] += 1
    return found


def scan_postgres() -> Counter[str]:
    found: Counter[str] = Counter()
    for path in production_sources():
        for line in source_lines(path):
            if is_comment(line):
                continue
            if POSTGRES_PATTERN.search(line) is not None:
                found[path.relative_to(ROOT).as_posix()] += 1
    return found


def scan_fields(sources: list[str]) -> list[tuple[str, str]]:
    found: list[tuple[str, str]] = []
    for relative in sources:
        path = ROOT / relative
        if not path.is_file():
            fail(f"FileDb source file missing: {relative}")
        in_file_db = False
        saw_class = False
        for line in source_lines(path):
            if re.search(r"\bclass\s+FileDb\b", line):
                in_file_db = True
                saw_class = True
                continue
            if not in_file_db:
                continue
            if re.match(r"^    }\s*$", line):
                break
            match = FIELD_PATTERN.match(line)
            if match:
                found.append((match.group(2), normalize_space(match.group(1))))
        if not saw_class:
            fail(f"FileDb class not found in {relative}")
    return found


def require_metadata(scope: str, path: str, entry: dict) -> None:
    for key in ("classification", "owner", "target"):
        if not isinstance(entry.get(key), str) or not entry[key].strip():
            fail(f"{scope}: {path!r} has no {key}")


def check_file_writes() -> str:
    manifest = load_manifest("persistence-write-baseline.json")
    entries = manifest.get("files")
    if not isinstance(entries, dict) or not entries:
        fail("persistence-write-baseline.json: files must be a non-empty object")
    expected: Counter[tuple[str, str]] = Counter()
    for path, entry in entries.items():
        if not path.startswith("Server/DNFServer/") or not (ROOT / path).is_file():
            fail(f"write manifest refers to missing or out-of-scope source: {path}")
        require_metadata("write manifest", path, entry)
        lines = entry.get("lines")
        if not isinstance(lines, dict) or not lines:
            fail(f"write manifest: {path!r} has no line inventory")
        for code, count in lines.items():
            if not isinstance(count, int) or count <= 0:
                fail(f"write manifest: {path!r} has invalid count for {code!r}")
            expected[(path, code)] = count

    actual = scan_file_writes()
    errors: list[str] = []
    for (path, code), count in sorted(actual.items()):
        accepted = expected.get((path, code), 0)
        if accepted == 0:
            errors.append(f"UNINVENTORIED write site ({count}x) {path}: {code}")
        elif accepted < count:
            errors.append(
                f"NEW OCURRENCE {path}: expected {accepted}, found {count}: {code}"
            )
    for (path, code), count in sorted(expected.items()):
        actual_count = actual.get((path, code), 0)
        if actual_count < count:
            errors.append(
                f"STALE inventory {path}: recorded {count}, found {actual_count}: {code}"
            )
    if errors:
        print("\n".join(errors))
        fail(f"persistence write boundary has {len(errors)} mismatch(es)")
    return (
        f"persistence writes: {len(entries)} files, {len(expected)} unique lines, "
        f"{sum(actual.values())} hits covered"
    )


def check_postgres() -> str:
    manifest = load_manifest("legacy-postgres-baseline.json")
    entries = manifest.get("files")
    if not isinstance(entries, dict):
        fail("legacy-postgres-baseline.json: files must be an object")
    # 2026-12-31: Npgsql removed; an empty object is the expected steady state.
    for path, entry in entries.items():
        if not path.startswith("Server/DNFServer/") or not (ROOT / path).is_file():
            fail(f"PostgreSQL manifest refers to missing or out-of-scope source: {path}")
        require_metadata("PostgreSQL manifest", path, entry)
        if not isinstance(entry.get("lines"), int) or entry["lines"] <= 0:
            fail(f"PostgreSQL manifest: {path!r} has invalid line count")

    actual = scan_postgres()
    errors: list[str] = []
    for path in sorted(set(actual) | set(entries)):
        found = actual.get(path, 0)
        recorded = int(entries.get(path, {}).get("lines", 0))
        if found > 0 and recorded == 0:
            errors.append(f"NEW legacy PostgreSQL source: {path} ({found} lines)")
        elif found != recorded:
            errors.append(
                f"CHANGED legacy PostgreSQL source: {path} "
                f"(recorded {recorded}, found {found} lines)"
            )
    if errors:
        print("\n".join(errors))
        fail(f"legacy PostgreSQL boundary has {len(errors)} mismatch(es)")
    return (
        f"legacy PostgreSQL: {len(entries)} files, {sum(actual.values())} API lines "
        "still registered for later batches"
    )


def check_fields() -> str:
    manifest = load_manifest("file-db-fields.json")
    sources = manifest.get("source_files")
    fields = manifest.get("fields")
    if not isinstance(sources, list) or not sources or not isinstance(fields, list) or not fields:
        fail("file-db-fields.json: source_files and fields must be non-empty arrays")
    actual = scan_fields(sources)
    actual_map: dict[str, str] = {}
    for name, declared_type in actual:
        if name in actual_map:
            fail(f"duplicate FileDb field in source: {name}")
        actual_map[name] = declared_type
    expected_map: dict[str, str] = {}
    for entry in fields:
        name = entry.get("name", "")
        if not isinstance(name, str) or not name:
            fail("file-db-fields.json: field without a name")
        if name in expected_map:
            fail(f"file-db-fields.json: duplicate field {name}")
        for key in ("owner", "batch", "target"):
            if not isinstance(entry.get(key), str) or not entry[key].strip():
                fail(f"FileDb fields: {name!r} has no {key}")
        declared_type = normalize_space(str(entry.get("type", "")))
        if not declared_type:
            fail(f"FileDb fields: {name!r} has no declared type")
        expected_map[name] = declared_type

    errors: list[str] = []
    for name in sorted(set(actual_map) | set(expected_map)):
        if name not in expected_map:
            errors.append(f"UNINVENTORIED FileDb field: {name} ({actual_map[name]})")
            continue
        if name not in actual_map:
            errors.append(f"STALE FileDb field: {name} ({expected_map[name]})")
            continue
        if actual_map[name] != expected_map[name]:
            errors.append(
                f"CHANGED FileDb field type: {name} "
                f"(recorded {expected_map[name]}, found {actual_map[name]})"
            )
    if errors:
        print("\n".join(errors))
        fail(f"FileDb field inventory has {len(errors)} mismatch(es)")
    return f"FileDb fields: {len(expected_map)} fields matched by name and declared type"


def main() -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    try:
        write_result = check_file_writes()
        field_result = check_fields()
        postgres_result = check_postgres()
    except SystemExit as exc:
        if isinstance(exc.code, str):
            print(exc.code, file=sys.stderr)
            return 1
        raise
    print(f"[OK] {write_result}")
    print(f"[OK] {field_result}")
    print(f"[OK] {postgres_result}")
    print("B0 static persistence boundary audit passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
