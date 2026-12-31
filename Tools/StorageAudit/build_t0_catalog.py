#!/usr/bin/env python3
"""Build the checked-in T0 catalog from the live CharStore exporter and source audit.

This tool never opens a database or reads save files.  The typed half comes from the
server assembly's reflection export; the dynamic half is a deterministic scan of string-key
JSON accesses in Persistence/CharStore*.cs.  Run it after adding/changing a FileDb field or
StateJson key, then run `mysql-b0-t0-export` again to verify the checked-in map.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
from collections import Counter, defaultdict
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SERVER = ROOT / "Server" / "DNFServer"
PERSISTENCE = SERVER / "Persistence"
AUDIT = ROOT / "Tools" / "StorageAudit"
CATALOG = AUDIT / "t0-persistence-catalog.json"
GATE = AUDIT / "g0-source-ledger.json"

DECOMPOSED = {
    "Characters[*].StateJson": ("s9_character_domain", "state_json_source", "decomposed-state-container"),
    "AccountCargoItems[*]": ("s9_account_cargo", "cargo_json_source", "decomposed-string-container"),
    "AccountSkinStorage[*]": ("s9_skin_storage", "skin_json_source", "decomposed-string-container"),
    "AdventureLedgers[*]": ("s9_adventure_ledgers", "ledger_json_source", "decomposed-string-container"),
}
ROOT_OVERRIDES = {
    "NextCharId": ("s9_sequences", "next_value", "decomposed-sequence-source"),
    "LatestAuctionChange": ("s9_auction_meta", "generation", "direct-field"),
    "Guilds": ("s9_guilds", "legacy_guild_source", "legacy-merge-source"),
    "AccountFixedItems": ("s9_account_cubes", "legacy_fixed_items_source", "legacy-compat-source"),
    "NewCharCeraGranted": ("s9_accounts", "new_char_cera_granted_source", "legacy-archive-source"),
}
REFERENCE_MAP = [
    {"reference": "cn100_accounts.account_id", "decision": "adopt-stable-identity-semantics", "target": "s9_accounts.id"},
    {"reference": "cn100_accounts.snapshot_json", "decision": "reject-opaque-blob-and-decompose", "target": "T0 typed Accounts leaves plus StateJson/cargo/skin dynamic rows"},
    {"reference": "cn100_characters.snapshot_json", "decision": "reject-opaque-blob-and-decompose", "target": "s9_characters typed index leaves plus s9_character_domain dynamic rows"},
    {"reference": "cn100_world.globals_json", "decision": "reject-opaque-blob-and-decompose", "target": "all non-Character FileDb root mappings in T0"},
    {"reference": "cn100_documents.payload", "decision": "not-adopted", "target": "domain tables referenced by T0; never an opaque final column"},
]
# A named persistence partial can also read a key that belongs to a different
# owner (for example, the account-cargo helper projects personal cargo from the
# character StateJson).  These overrides keep that cross-owner access from
# assigning the wrong logical domain to an observed key.
DYNAMIC_KEY_OVERRIDES = {
    ("CharStore.AccountCargoView.cs", "personal_cargo_items"): (
        "s9_character_domain", "B3",
    ),
    ("CharStore.GuildClient.cs", "guild_power_war"): (
        "s9_character_domain", "B4",
    ),
}


def sha(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def snake(name: str) -> str:
    name = re.sub(r"[^A-Za-z0-9]+", "_", name)
    name = re.sub(r"(?<=[a-z0-9])(?=[A-Z])", "_", name)
    return name.strip("_").lower() or "value"


def decode_cs(text: str) -> str:
    return bytes(text, "utf-8").decode("unicode_escape").encode("latin1").decode("utf-8", "replace")


def tokenize(text: str):
    i, n, line = 0, len(text), 1
    out = []
    while i < n:
        c = text[i]
        if c in " \t\r":
            i += 1
        elif c == "\n":
            line += 1
            i += 1
        elif text.startswith("//", i):
            j = text.find("\n", i)
            i = n if j < 0 else j
        elif text.startswith("/*", i):
            j = text.find("*/", i + 2)
            if j < 0:
                break
            line += text.count("\n", i, j + 2)
            i = j + 2
        elif c == '"':
            j = i + 1
            raw = []
            while j < n:
                if text[j] == "\\":
                    raw.append(text[j:j + 2])
                    j += 2
                    continue
                if text[j] == '"':
                    break
                raw.append(text[j])
                j += 1
            out.append(("str", decode_cs("".join(raw)), line, i))
            i = min(j + 1, n)
        elif c == "@" and i + 1 < n and text[i + 1] == '"':
            j = i + 2
            raw = []
            while j < n:
                if text[j] == '"' and j + 1 < n and text[j + 1] == '"':
                    raw.append('"')
                    j += 2
                    continue
                if text[j] == '"':
                    break
                raw.append(text[j])
                j += 1
            out.append(("str", "".join(raw), line, i))
            i = min(j + 1, n)
        elif c == "'":
            j = i + 1
            while j < n and text[j] != "'":
                j += 2 if text[j] == "\\" else 1
            i = min(j + 1, n)
        elif (c.isascii() and c.isalpha()) or c == "_":
            m = re.match(r"[A-Za-z_][A-Za-z0-9_]*", text[i:])
            word = m.group(0)
            out.append(("ident", word, line, i))
            i += len(word)
        elif c.isdigit():
            m = re.match(r"[0-9]+", text[i:])
            out.append(("num", m.group(0), line, i))
            i += len(m.group(0))
        else:
            out.append(("punct", c, line, i))
            i += 1
    return out


def source_files():
    return sorted(PERSISTENCE.glob("CharStore*.cs"))


def constants_map(files):
    per_file = {}
    global_counts = defaultdict(set)
    for path in files:
        tokens = tokenize(path.read_text(encoding="utf-8-sig"))
        consts = {}
        for i in range(len(tokens) - 3):
            if tokens[i][:2] == ("ident", "const") and tokens[i + 1][0] == "ident":
                j = i + 2
                while j < len(tokens) and tokens[j][1] != "=" and j < i + 10:
                    j += 1
                if j + 1 < len(tokens) and tokens[j][1] == "=" and tokens[j + 1][0] == "str":
                    name, value = tokens[i + 1][1], tokens[j + 1][1]
                    consts.setdefault(name, []).append(value)
        per_file[path.name] = consts
        for name, values in consts.items():
            if len(set(values)) == 1:
                global_counts[name].add(values[0])
    return per_file, {name: next(iter(values)) for name, values in global_counts.items() if len(values) == 1}


def scan_dynamic(files, roots):
    per_file_consts, global_consts = constants_map(files)
    counter = Counter()
    json_receivers = (
        "root", "state", "json", "obj", "doc", "jsonDocument", "jsonObject", "other",
        "bagRoot", "craft", "attrs", "attributes", "bag", "fields", "map", "ledger",
        "tally", "counts", "node", "seal", "stored", "current", "value", "pending",
        "receipt", "profile", "saved", "field", "snapshot", "data", "entry", "records",
        "projected", "parsed", "flags", "stateObj", "stateRoot", "cargo", "byType",
        "job", "st", "origin", "original", "next", "gear", "record", "mark", "link",
        "o", "staged", "vault", "before", "after", "row", "block", "status", "prior",
        "b", "updated", "registry", "guild", "plan", "ready", "stagedState",
        "stat", "stateJson", "StateJson", "second", "result", "savedState",
    )
    receiver_pattern = re.compile(
        r"\b(?:" + "|".join(json_receivers) + r")\b\s*(?:\?\.|\.|\[)"
    )
    for path in files:
        text = path.read_text(encoding="utf-8-sig")
        tokens = tokenize(text)
        local_consts = per_file_consts.get(path.name, {})
        for i, tok in enumerate(tokens):
            kind, value, line, pos = tok
            if value in ("[", "TryGetProperty(", "GetProperty(", "TryGetPropertyValue("):
                pass
            # String literal immediately inside an indexer, or first argument of a
            # TryGetProperty/GetProperty/TryGetPropertyValue call.
            take = False
            if kind == "punct" and value == "[" and i + 1 < len(tokens):
                take = True
            if kind == "ident" and value in ("TryGetProperty", "GetProperty", "TryGetPropertyValue"):
                take = True
            if not take:
                continue
            if kind == "punct" and value == "[" and i > 0:
                previous = tokens[i - 1][1]
                if previous in (",", "(", "{", "=", "["):
                    # JSON object initializer keys (`{ ["key"] = value }`) are state keys;
                    # list literals such as `["[all]"]` are not.
                    k = i + 1
                    while k < len(tokens) and tokens[k][1] != "]":
                        k += 1
                    if k + 1 >= len(tokens) or tokens[k + 1][1] != "=":
                        continue
            line_start = text.rfind("\n", 0, pos) + 1
            prefix = text[max(line_start, pos - 180):pos]
            if not receiver_pattern.search(prefix):
                continue
            j = i + 1
            if kind == "ident":
                while j < len(tokens) and tokens[j][1] != "(":
                    j += 1
                j += 1
            if j >= len(tokens):
                continue
            first = tokens[j]
            if first[0] == "str":
                end = j
                while end < len(tokens) and tokens[end][1] not in ("]", ")", ","):
                    end += 1
                window = tokens[j:end]
                has_concat = any(t[1] == "+" for t in window) and any(t[0] == "str" for t in window)
                pattern = first[1] + "*" if has_concat else first[1]
                # Ignore JSON serializer options and non-state config property names when
                # this is not a root/state-style variable; the source map still records all
                # direct persistence literal accesses for maintainer review.
                if pattern and not pattern.startswith(("Postgres", "MySql", "FreshRoot", "SELECT ", "INSERT ")):
                    counter[(path.name, pattern, line)] += 1
            elif first[0] == "ident":
                seq = [tokens[j + k][1] for k in range(min(4, len(tokens) - j))]
                name = first[1]
                if seq[:2] == ["nameof", "("]:
                    k = j + 2
                    while k < len(tokens) and tokens[k][1] not in (")",):
                        k += 1
                    if k > j + 2 and tokens[k - 1][0] == "ident":
                        counter[(path.name, tokens[k - 1][1], line)] += 1
                elif name in local_consts:
                    for val in local_consts[name]:
                        counter[(path.name, val, line)] += 1
                elif name in global_consts:
                    counter[(path.name, global_consts[name], line)] += 1
    return counter


def root_target(field, references):
    if field["name"] in ROOT_OVERRIDES:
        table, column, cls = ROOT_OVERRIDES[field["name"]]
        return table, column, cls
    m = re.search(r"\bs9_[a-z0-9_]+\b", field["target"])
    if not m:
        raise SystemExit(f"no s9 target for root {field['name']}: {field['target']}")
    return m.group(0), None, "direct-field"


def make_typed(export_path: Path, roots_by_name):
    exported = json.loads(export_path.read_text(encoding="utf-8-sig"))
    rows = []
    for item in exported.get("typedLeaves", []):
        root = item["root"]
        field = roots_by_name.get(root)
        if field is None:
            raise SystemExit(f"exported root is not in file-db-fields.json: {root}")
        if item["path"] in DECOMPOSED:
            table, column, cls = DECOMPOSED[item["path"]]
        else:
            table, column, cls = root_target(field, [])
            if item["type"].startswith("recursive:"):
                cls = "recursive-record-map"
                column = snake(item["path"].split(".")[-1].replace("[*]", "")) + "_recursive_record"
            if root == "Characters":
                table = "s9_characters"
            elif column is None:
                segments = item["path"].split(".")
                tail = segments[1:] if len(segments) > 1 else segments
                column = "__".join(snake(s.replace("[*]", "") if s.endswith("[*]") else s) for s in tail)
        rows.append({
            "id": f"T0.T.{item['path']}",
            "root": root,
            "path": item["path"],
            "sourceType": item["type"],
            "owner": field["owner"],
            "batch": field["batch"].split("（")[0].strip(),
            "targetTable": table,
            "targetField": column,
            "mappingClass": cls,
            "reference": "100CN snapshot_json/globals_json is a behavior reference only; this typed field is mapped independently.",
        })
    # Normalize duplicate physical targets while preserving a deterministic path identity.
    grouped = defaultdict(list)
    for row in rows:
        grouped[(row["targetTable"], row["targetField"])].append(row)
    for (table, column), group in grouped.items():
        if len(group) > 1:
            for row in group:
                row["targetField"] = f"{snake(row['root'])}__{column}"
    # If root-prefixing still collides (e.g. same root repeated), use a path hash suffix.
    final = defaultdict(list)
    for row in rows:
        final[(row["targetTable"], row["targetField"])].append(row)
    for (table, column), group in final.items():
        if len(group) > 1:
            for row in group:
                row["targetField"] = f"{column}__{hashlib.sha1(row['path'].encode()).hexdigest()[:8]}"
    return sorted(rows, key=lambda r: r["id"])


def make_dynamic(counter, roots_by_name, files):
    rows = []
    for (file, key, line), count in sorted(counter.items()):
        if not key or key.startswith("FreshRoot") or key in ("value", "name"):
            continue
        # Only property names that look like state keys or appear in a JSON access.
        stem = file.removesuffix(".cs").removeprefix("CharStore.")
        root_candidates = []
        text = (PERSISTENCE / file).read_text(encoding="utf-8-sig")
        if "StateJson" in text:
            root_candidates.append(("Characters", "s9_character_domain"))
        # Any explicit `_file.Root` use in this source file is an additional source hint.
        for m in sorted(set(re.findall(r"_file\.([A-Z][A-Za-z0-9_]*)", text))):
            if m in roots_by_name:
                table, _, _ = root_target(roots_by_name[m], [])
                root_candidates.append((m, table))
        if not root_candidates:
            root_candidates = [("StateJson", "s9_character_domain")]
        source_roots = sorted(set(r for r, _ in root_candidates))
        hints = {
            "AccountCargo": "AccountCargoItems", "AccountCargoView": "AccountCargoItems", "SkinStorage": "AccountSkinStorage",
            "GuildClient": "GuildRegistry", "GuildExtras": "GuildRegistry",
            "Guild": "GuildRegistry", "Season": "Seasons", "Social": "SocialAccounts",
        }
        primary_root = hints.get(stem)
        if primary_root is None:
            for name in sorted(roots_by_name, key=len, reverse=True):
                if stem == name or stem.startswith(name) or name.startswith(stem):
                    primary_root = name
                    break
        target_table = "s9_character_domain"
        batch = "B3–B6"
        if primary_root in roots_by_name:
            table, _, _ = root_target(roots_by_name[primary_root], [])
            # The main root of a named persistence partial wins; StateJson remains
            # listed in sourceRoots/targetTables for maintainer review in split files.
            target_table = table
            batch = roots_by_name[primary_root]["batch"].split("（")[0].strip()
        if (file, key) in DYNAMIC_KEY_OVERRIDES:
            target_table, batch = DYNAMIC_KEY_OVERRIDES[(file, key)]
        # Hash-stable, readable field name. Key characters are retained for review.
        safe = re.sub(r"[^a-z0-9_]+", "_", key.lower()).strip("_") or "key"
        rows.append({
            "id": f"T0.D.{file}.{key}",
            "key": key,
            "owner": f"{stem}（动态 StateJson/集合键）",
            "batch": batch,
            "sourceFile": "Server/DNFServer/Persistence/" + file,
            "occurrences": [{"line": line, "count": count}],
            "sourceRoots": source_roots,
            "targetTables": sorted(set([target_table] + [t for _, t in root_candidates])),
            "targetTable": target_table,
            "targetField": safe[:80] + "__" + hashlib.sha1(key.encode()).hexdigest()[:8],
            "mappingClass": "dynamic-key-pattern" if key.endswith("*") else "dynamic-key-target-column",
            "reference": "Keys/values observed in legacy behavior; reference does not reuse its snapshot_json.",
        })
    # Merge repeated key occurrences across files into the same id only if file is same;
    # file+key identity is intentional because one key can live in different roots.
    merged = {}
    for row in rows:
        ident = row["id"]
        if ident in merged:
            merged[ident]["occurrences"].extend(row["occurrences"])
            merged[ident]["occurrences"].sort(key=lambda x: x["line"])
        else:
            merged[ident] = row
    result = sorted(merged.values(), key=lambda r: r["id"])
    for row in result:
        row["occurrences"].sort(key=lambda x: (x["line"], x["count"]))
    return result


def validate(catalog, gate):
    errors = []
    if catalog.get("schemaVersion") != 1 or gate.get("schemaVersion") != 1:
        errors.append("schemaVersion must be 1")
    typed, dynamic = catalog.get("typedLeaves", []), catalog.get("dynamicKeys", [])
    if catalog.get("counts") != {"typedLeafCount": len(typed), "dynamicKeyCount": len(dynamic)}:
        errors.append("counts mismatch")
    for kind, rows, required in (
        ("typed", typed, ["id", "root", "path", "sourceType", "owner", "batch", "targetTable", "targetField", "mappingClass"]),
        ("dynamic", dynamic, ["id", "key", "owner", "batch", "targetTable", "targetField", "mappingClass", "occurrences"]),
    ):
        seen = set()
        for row in rows:
            for key in required:
                if key not in row or (key != "occurrences" and not str(row[key]).strip()):
                    errors.append(f"{kind} {row.get('id')} missing {key}")
            if row["id"] in seen:
                errors.append(f"duplicate {kind} id {row['id']}")
            seen.add(row["id"])
            if not row["targetTable"].startswith("s9_") and row["targetTable"] != "s9_character_domain":
                errors.append(f"{kind} {row['id']} has no concrete s9 target")
            if row["mappingClass"] in ("direct-field", "legacy-compat-source", "legacy-merge-source"):
                pass
            elif row["mappingClass"] in ("decomposed-state-container", "decomposed-string-container", "decomposed-sequence-source", "legacy-archive-source", "dynamic-key-target-column", "dynamic-key-pattern", "recursive-record-map"):
                pass
            else:
                errors.append(f"{kind} {row['id']} unknown mappingClass {row['mappingClass']}")
    if catalog.get("openGaps"):
        errors.append("openGaps must be empty for the B0 gate")
    if gate.get("target", {}).get("os") != "Windows x64" or gate.get("target", {}).get("mysqlSeries") != "8.4":
        errors.append("G0 target mismatch")
    for entry in gate.get("entries", []):
        if not entry.get("allowedForB0"):
            errors.append(f"G0 source not cleared: {entry.get('id')}")
    if not gate.get("entries"):
        errors.append("G0 has no entries")
    if errors:
        raise SystemExit("T0/G0 validation failed:\n- " + "\n- ".join(errors))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--typed", type=Path, help="JSON emitted by `FreshRoot mysql-b0-t0-export --output`")
    ap.add_argument("--out", type=Path, default=CATALOG)
    ap.add_argument("--check", action="store_true")
    args = ap.parse_args()
    roots_doc = json.loads((AUDIT / "file-db-fields.json").read_text(encoding="utf-8-sig"))
    roots_by_name = {f["name"]: f for f in roots_doc["fields"]}
    gate = json.loads(GATE.read_text(encoding="utf-8-sig"))
    if args.check:
        existing = json.loads(CATALOG.read_text(encoding="utf-8"))
        validate(existing, gate)
        derived = existing.get("derivedFrom")
        if not derived:
            raise SystemExit("catalog has no derivedFrom provenance")
        for row in derived.get("sourceFiles", []):
            if not (ROOT / row["path"]).is_file() or sha(ROOT / row["path"]) != row["sha256"]:
                raise SystemExit("source changed; rebuild T0 catalog: " + row["path"])
        print(f"[t0-catalog] check PASS typed={len(existing['typedLeaves'])} dynamic={len(existing['dynamicKeys'])}")
        return
    if not args.typed:
        raise SystemExit("--typed is required to build the catalog")
    files = source_files()
    counter = scan_dynamic(files, roots_by_name)
    typed = make_typed(args.typed, roots_by_name)
    dynamic = make_dynamic(counter, roots_by_name, files)
    catalog = {
        "schemaVersion": 1,
        "scope": "B0/T0 complete FileDb typed leaves, dynamic JSON keys, and reference-to-target mapping",
        "counts": {"typedLeafCount": len(typed), "dynamicKeyCount": len(dynamic)},
        "typedLeaves": typed,
        "dynamicKeys": dynamic,
        "referenceMappings": REFERENCE_MAP,
        "openGaps": [],
        "derivedFrom": {
            "typedExporter": "FreshRoot.MySqlT0Catalog (assembly reflection)",
            "sourceFiles": [
                {"path": str(p.relative_to(ROOT)).replace("\\", "/"), "sha256": sha(p)} for p in files
            ],
            "note": "Review tool-generated dynamic key rows after source changes; occurrences point to exact lines.",
        },
    }
    validate(catalog, gate)
    text = json.dumps(catalog, ensure_ascii=False, indent=2) + "\n"
    if args.out.exists():
        args.out.write_text(text, encoding="utf-8")
    else:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        args.out.write_text(text, encoding="utf-8")
    print(f"[t0-catalog] wrote {args.out} typed={len(typed)} dynamic={len(dynamic)}")


if __name__ == "__main__":
    main()
