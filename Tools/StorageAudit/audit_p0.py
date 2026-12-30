#!/usr/bin/env python3
"""P0 文档静态门禁：只读 Markdown、账本及可选参考快照，不执行 SQL/JS。"""
from __future__ import annotations

import argparse
from collections import Counter
import csv
import hashlib
import json
from pathlib import Path
import re
import sys
from urllib.parse import unquote


ROOT = Path(__file__).resolve().parents[2]
P0 = ROOT / "Docs/Planning/P0"
T0 = ROOT / "Tools/StorageAudit/t0-persistence-catalog.json"
EXPECTED_REFERENCE = {
    "sql/serve100-schema.sql": "fa997446ce113fc3378ff666a7607f66ef2262a24f16499577d035d454b7ddce",
    "docs/serve100-columns.csv": "56863e0f177f2b1105a331516340eea55d93e3e9269beaea959622692b366d0f",
    "docs/gm-api-endpoints.json": "962c679b0b362e5b4660ba03d84befe812d8df3f600382147d39b5229e28657c",
    "gm-web/source-manifest.json": "813e78f9407eac74bf5ca703f9c13f47a4fc923a76b33b920dfbd52de5db6eb0",
}
GM_HEADERS = ("序号", "方法", "路径", "wrapper", "页面动作与请求要点",
              "响应消费或待证、错误", "目标命令与本项目依据", "批次与 T0 锚点",
              "权限、防重与审计", "取舍", "验收")
SCHEMA_HEADERS = ("表名", "列名组", "批次及唯一 owner", "T0 锚点与当前调用方",
                  "MySQL 8.4 目标/处理", "版本、失败与验收")


def require(condition: bool, message: str) -> None:
    if not condition:
        raise ValueError(message)


def read_text(path: Path) -> str:
    return path.read_text(encoding="utf-8-sig")


def table_after(text: str, first_header: str, width: int) -> tuple[tuple[str, ...], list[list[str]]]:
    lines = text.splitlines()
    starts = [i for i, line in enumerate(lines) if line.startswith("| ") and line.split("|")[1].strip() == first_header]
    require(len(starts) == 1, f"{first_header}: 预期一张主表，实际 {len(starts)}")
    i = starts[0]
    header = tuple(cell.strip() for cell in lines[i][1:-1].split("|"))
    require(len(header) == width and lines[i].strip().endswith("|"), f"{first_header}: 表头列数错误")
    require(i + 1 < len(lines), f"{first_header}: 缺少表头分隔行")
    divider = [cell.strip() for cell in lines[i + 1][1:-1].split("|")]
    require(len(divider) == width and all(re.fullmatch(r":?-{3,}:?", cell) for cell in divider),
            f"{first_header}: 无效 Markdown 表头分隔行")
    rows: list[list[str]] = []
    for line in lines[i + 2:]:
        if not line.startswith("|"):
            break
        require(line.strip().endswith("|"), f"{first_header}: 行尾缺少竖线：{line[:60]}")
        cells = [cell.strip() for cell in line[1:-1].split("|")]
        require(len(cells) == width, f"{first_header}: 列数为 {len(cells)}，预期 {width}：{line[:100]}")
        require(all(cells), f"{first_header}: 存在空单元格：{line[:100]}")
        rows.append(cells)
    require(bool(rows), f"{first_header}: 主表无数据")
    return header, rows


def audit_schema(t0: dict, reference: Path | None) -> set[tuple[str, str]]:
    text = read_text(P0 / "schema.md")
    header, rows = table_after(text, "表名", len(SCHEMA_HEADERS))
    require(header == SCHEMA_HEADERS, "schema.md: 表头与约定不一致")
    seen: dict[tuple[str, str], int] = {}
    tables: set[str] = set()
    for n, row in enumerate(rows, 2):
        table, group, owner, anchor, target, verifier = row
        require(bool(re.fullmatch(r"[a-z][a-z0-9_]*", table)), f"schema.md:{n}: 无效表名 {table}")
        tables.add(table)
        require(re.match(r"^(?:B[0-8]|T[578])(?!\d)", owner), f"schema.md:{n}: 批次/owner 无有效前缀")
        require(any(word in target for word in ("已建", "提案", "暂缓")), f"schema.md:{n}: 未区分已建、提案或暂缓")
        for column in group.split(","):
            column = column.strip()
            require(bool(re.fullmatch(r"[a-z][a-z0-9_]*", column)), f"schema.md:{n}: 无效列名 {column}")
            key = (table, column)
            require(key not in seen, f"schema.md:{n}: 重复列 {table}.{column}，首次 {seen.get(key)}")
            seen[key] = n
    require(len(tables) == 53 and len(seen) == 373, f"schema.md: 覆盖 {len(tables)} 表/{len(seen)} 列，预期 53/373")
    require("53 表、373 列" in text[:1200], "schema.md: 范围未写明 53 表、373 列")
    if reference is not None:
        csv_path = reference / "docs/serve100-columns.csv"
        sql_path = reference / "sql/serve100-schema.sql"
        with csv_path.open(encoding="utf-8-sig", newline="") as source:
            reader = csv.DictReader(source)
            require(reader.fieldnames == ["schema", "table", "ordinal", "column", "definition"],
                    "columns.csv: 字段头发生漂移")
            csv_rows = list(reader)
        ddl = read_text(sql_path)
        ddl_tables = re.findall(r"CREATE TABLE serve100\.(\w+) \(\n(.*?)\n\);", ddl, re.S)
        ddl_columns: list[tuple[str, int, str, str]] = []
        for table, body in ddl_tables:
            ordinal = 0
            for raw in body.splitlines():
                line = raw.strip().rstrip(",")
                if not line or line.startswith("CONSTRAINT "):
                    continue
                name, definition = line.split(" ", 1)
                ordinal += 1
                ddl_columns.append((table, ordinal, name, definition))
        csv_columns = [(r["table"], int(r["ordinal"]), r["column"], r["definition"]) for r in csv_rows]
        require(len(ddl_tables) == 53 and len(csv_rows) == 373, "参考 DDL/CSV: 表列计数漂移")
        require(len(ddl_columns) == 373 and csv_columns == ddl_columns,
                "参考 DDL 与 CSV 的列集合、定义或顺序不一致")
        require({t for t, _ in seen} == {r[0] for r in csv_columns},
                "schema.md 表集合与参考 CSV 不一致")
        require(set(seen) == {(r[0], r[2]) for r in csv_columns},
                "schema.md 的 表+列 与参考 CSV 不一致")
        functions = len(re.findall(r"^CREATE FUNCTION serve100\.", ddl, re.M))
        triggers = len(re.findall(r"^CREATE TRIGGER ", ddl, re.M))
        require((functions, triggers) == (6, 2), "参考 SQL: 函数/触发器计数不是 6/2")
        print("reference schema PASS tables=53 columns=373 functions=6 triggers=2")
    return set(seen)


def audit_readme(t0: dict) -> None:
    text = read_text(P0 / "README.md")
    header, rows = table_after(text, "FileDb 根", 4)
    require(header == ("FileDb 根", "类型叶数", "参考表或缺口 / GM 记录", "本项目归属、版本与拒绝条件"),
            "README.md: T0 索引表头与约定不一致")
    counts = Counter(row["root"] for row in t0["typedLeaves"])
    listed: set[str] = set()
    group_total = 0
    for row in rows:
        roots = [name.strip() for name in row[0].split(",")]
        require(bool(re.fullmatch(r"[1-9]\d*", row[1])), f"README.md: 无效叶数 {row[1]}")
        for root in roots:
            require(root not in listed, f"README.md: 重复根 {root}")
            listed.add(root)
        require(sum(counts[r] for r in roots) == int(row[1]), f"README.md: 根 {row[0]} 叶数与 T0 不一致")
        group_total += int(row[1])
    require(listed == set(counts) and len(listed) == 34, "README.md: T0 根集合不一致")
    require(group_total == 486 and sum(counts.values()) == 486, "README.md: 类型叶总数不是 486")
    require(t0["counts"] == {"typedLeafCount": 486, "dynamicKeyCount": 160}
            and len(t0["typedLeaves"]) == 486 and len(t0["dynamicKeys"]) == 160, "T0 账本计数漂移")
    roots = Counter(row["targetTable"] for row in t0["dynamicKeys"])
    require(roots == {"s9_character_domain": 157, "s9_account_cargo": 3},
            "README.md: 动态键归属与 T0 不一致")
    require("3 条归 `s9_account_cargo`" in text and "157 条指向 `s9_character_domain`" in text,
            "README.md: 动态键分布文字与 T0 不一致")
    fields = json.loads(read_text(ROOT / "Tools/StorageAudit/file-db-fields.json"))
    require(len(fields["fields"]) == 34 and {r["name"] for r in fields["fields"]} == set(counts),
            "README.md/T0/FileDb 根账本不一致")
    print("T0 index PASS roots=34 typed=486 dynamic=160")


def audit_entry() -> None:
    text = read_text(P0 / "entry.md")
    header, rows = table_after(text, "初始化键", 3)
    require(header == ("初始化键", "唯一权威与初值", "关联读写与验收"), "entry.md: 初始化表头与约定不一致")
    actual = set()
    for row in rows:
        keys = [part.strip().strip("`") for part in row[0].split(",")]
        require(all(re.fullmatch(r"[a-z][a-z0-9_]*", key) for key in keys),
                f"entry.md: 无效初始化键组 {row[0]}")
        actual.update(keys)
    store = read_text(ROOT / "Server/DNFServer/Persistence/CharStore.cs")
    body = store.split("public static string NewState(", 1)[1].split("});", 1)[0]
    initialized = re.findall(r"^\s+([a-z][a-z0-9_]*) = ", body, re.M)
    require(len(initialized) == 27 and len(set(initialized)) == 27,
            f"NewState: 预期 27 个唯一初始化键，实际 {len(initialized)}")
    require(set(initialized) == actual,
            f"entry.md/NewState 初始化键不一致：缺 {sorted(set(initialized) - actual)}，多 {sorted(actual - set(initialized))}")
    print("creation index PASS keys=27")


def audit_gm(reference: Path | None) -> None:
    all_rows: list[tuple[int, list[str]]] = []
    for name in ("gm-01-50.md", "gm-51-101.md"):
        header, rows = table_after(read_text(P0 / name), "序号", len(GM_HEADERS))
        require(header == GM_HEADERS, f"{name}: 表头与约定不一致")
        for row in rows:
            require(bool(re.fullmatch(r"[1-9]\d*", row[0])), f"{name}: 无效序号 {row[0]}")
            all_rows.append((int(row[0]), row))
    require(sorted(n for n, _ in all_rows) == list(range(1, 102)), "GM 序号未恰好覆盖 1–101")
    seen: set[tuple[str, str]] = set()
    for num, row in sorted(all_rows):
        _, method, path, wrapper = row[:4]
        require(bool(re.fullmatch(r"[A-Za-z][A-Za-z0-9_$]*", wrapper)), f"GM {num}: 无效 wrapper {wrapper}")
        require(method in {"GET", "POST", "DELETE"}, f"GM {num}: 未知 HTTP 方法 {method}")
        require(path.startswith("/api/") and "?" not in path and " " not in path, f"GM {num}: 无效路径 {path}")
        require((method, path) not in seen, f"GM {num}: 方法+路径重复 {method} {path}")
        seen.add((method, path))
        require((num <= 94) == path.startswith("/api/proxy/"),
                f"GM {num}: 代理/Web 自身调用分组与编号边界不一致")
        require(row[9] in {"支持", "改造", "暂缓"}, f"GM {num}: 未标记支持、改造或暂缓")
    if reference is not None:
        raw = (reference / "docs/gm-api-endpoints.json").read_bytes()
        records = json.loads(raw.decode("utf-8-sig"))["records"]
        require(len(records) == 101, "gm-api-endpoints.json: 记录数不是 101")
        for num, row in sorted(all_rows):
            record = records[num - 1]
            expected = (record["http_method"], record["path"], record["wrapper"])
            require(tuple(row[1:4]) == expected,
                    f"GM {num}: 文档 {tuple(row[1:4])} != 参考 {expected}")
            source = reference / "gm-web/assets" / record["source_file"]
            require(source.is_file(), f"GM {num}: 缺少调用源文件 {record['source_file']}")
            lines = read_text(source).splitlines()
            line_no = record["source_line"]
            require(isinstance(line_no, int) and 1 <= line_no <= len(lines), f"GM {num}: 来源行越界")
            fragment = record["route_fragment"]
            require(bool(fragment) and fragment in lines[line_no - 1],
                    f"GM {num}: 来源行未包含 route_fragment {fragment}")
            require(record["wrapper"] in read_text(source), f"GM {num}: 来源文件未包含 wrapper")
        require(len({(r["http_method"], r["path"]) for r in records}) == 101,
                "参考清单存在重复的方法+路径")
        print("reference GM PASS records=101 proxy=94 web=7")
    print("GM index PASS records=101 columns=11")


def audit_reference(reference: Path) -> None:
    for relative, expected in EXPECTED_REFERENCE.items():
        path = reference / relative
        require(path.is_file(), f"参考缺少 {relative}")
        actual = hashlib.sha256(path.read_bytes()).hexdigest()
        require(actual == expected, f"参考文件摘要漂移：{relative}，请重新核对快照而非自动改指纹")
    manifest = json.loads(read_text(reference / "gm-web/source-manifest.json"))
    require(isinstance(manifest, list) and bool(manifest), "参考 source-manifest 无资源记录")
    paths = set()
    for item in manifest:
        relative = Path(item["local_path"])
        require(not relative.is_absolute() and ".." not in relative.parts, f"source-manifest 路径越界：{relative}")
        require(str(relative).replace("\\", "/") not in paths, f"source-manifest 重复路径：{relative}")
        paths.add(str(relative).replace("\\", "/"))
        path = reference / "gm-web" / relative
        require(path.is_file(), f"GM 页面资源缺失：{relative}")
        require(hashlib.sha256(path.read_bytes()).hexdigest() == item["sha256"],
                f"GM 页面资源摘要不符：{relative}")
        require(item.get("status") == 200, f"GM 页面资源非 200：{relative}")
    require((reference / "gm-web/index.html").resolve() in
            {(reference / "gm-web" / p).resolve() for p in paths}, "source-manifest 未覆盖入口")
    print(f"reference snapshot PASS manifest_files={len(manifest)} pinned={len(EXPECTED_REFERENCE)}")


def audit_links() -> None:
    expected_docs = {"README.md", "entry.md", "exit-rename.md", "schema.md", "gm-01-50.md", "gm-51-101.md"}
    require({p.name for p in P0.glob("*.md")} == expected_docs, "P0 文档集合与约定不一致")
    links = 0
    readonly_targets: set[Path] = set()
    for doc in sorted(P0.glob("*.md")):
        text = read_text(doc)
        for match in re.finditer(r"(?<!!)\[[^\]]*\]\(([^)\n]+)\)", text):
            dest = match.group(1).strip()
            if dest.startswith("<") and dest.endswith(">"):
                dest = dest[1:-1]
            if not dest or dest.startswith("#") or re.match(r"^[a-zA-Z][a-zA-Z0-9+.-]*:", dest):
                continue
            path_part, _, anchor = dest.partition("#")
            path_part = unquote(path_part)
            require(path_part, f"{doc.name}: 空相对链接 {dest}")
            target = (doc.parent / path_part).resolve()
            require(target.exists(), f"{doc.name}: 链接目标不存在 {dest}")
            links += 1
            if re.fullmatch(r"L\d+(?:-L\d+)?", anchor):
                require(target.is_file(), f"{doc.name}: 行锚点指向非文件 {dest}")
                nums = [int(n) for n in re.findall(r"\d+", anchor)]
                total = len(target.read_bytes().splitlines())
                require(1 <= min(nums) <= max(nums) <= total,
                        f"{doc.name}: 行锚点超出范围 {dest}（文件 {total} 行）")
                readonly_targets.add(target)
    require(len(readonly_targets) > 0, "没有检查到源码行锚点")
    print(f"document links PASS links={links} source_line_targets={len(readonly_targets)}")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--reference", type=Path,
                        help="可选：本地 DNF100SP 参考目录，额外核验表列、GM 和快照摘要")
    args = parser.parse_args()
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    reference = args.reference.resolve() if args.reference else None
    t0 = json.loads(read_text(T0))
    audit_schema(t0, reference)
    audit_readme(t0)
    audit_entry()
    audit_gm(reference)
    if reference is not None:
        audit_reference(reference)
    audit_links()
    print("P0 static audit PASS (contract coverage only; not runtime or reference service validation)")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except (OSError, ValueError, KeyError) as error:
        print(f"P0 static audit FAIL: {error}", file=sys.stderr)
        raise SystemExit(1)
