# CharStore 归档目录

本目录保存已从活动 `CharStore` 移出、不再参与编译的代码。文件统一改为 `.cs.txt`；不允许生产代码引用或重新接入。

- `LegacyPostgresInitialization.cs.txt`：移出前的 `SchemaSql`、`InitializeDb()` 与 `ValidateDb()` 原文。
  - 移出原因：MySQL 的 schema 由 `Persistence/Storage/Migrations/` 下的版本化迁移和 `MySqlSchemaValidator` 管理；旧 PostgreSQL 建表 SQL 不再有调用方，也不应和新 MySQL schema 混用。
- `CharStore.DailyFatigue.cs.txt`：2026-12-31 移出。
  - 疲劳纯规则 `FatigueDay`/`NormalizeFatigueState` 迁到 `Persistence/FatigueRules.cs`（`FatigueRules` 静态类）；视图提交 `RefreshDailyFatigue` 留在 `Persistence/CharStore.DailyFatigueCommit.cs`，跨日通知处理器留在 `Game/Systems/GameServer.DailyFatigueRefresh.cs`。
  - 移出原因：疲劳的存储 owner 已是 MySQL B6（选角 `EnsureFatigueAsync` 跨日补满，提交点 `CommitB6Direct` 直写 `s9_character_fatigue`），原文件不再承担存储职责；全仓库 45 个文件 / 88 处调用改为 `FatigueRules.*`。
- 本目录不是编译输入；`CharStore` 其余活动逻辑仍由迁移批次逐域迁往 MySQL。

## 归档规则（2026-12-31 起）

迁移方向为 MySQL 唯一权威存储，逐步摒弃 `CharStore`/`FileDb` 临时视图。某域的存储 owner 完全在 MySQL、协议/计算路径不再经 `FileDb` 视图读写该域数据后，才把对应 `CharStore*.cs` 片段（或整文件）以 `.cs.txt` 移入本目录，并在此处追加条目：文件名、移出原因、原调用方改用的 MySQL 命令。

当前**尚无业务域文件移入**：B0–B6 各域协议路径仍有视图依赖，缺口与先后顺序见 [B0–B6 协议视图缺口盘点](../../../../Docs/Planning/MySQLB0B6ProtocolViewGapInventory.md)。
