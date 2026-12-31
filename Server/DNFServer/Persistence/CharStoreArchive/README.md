# CharStore 归档目录

本目录保存已从活动 `CharStore` 移出、不再参与编译的代码。文件统一改为 `.cs.txt`；不允许生产代码引用或重新接入。

- `LegacyPostgresInitialization.cs.txt`：移出前的 `SchemaSql`、`InitializeDb()` 与 `ValidateDb()` 原文。
  - 移出原因：MySQL 的 schema 由 `Persistence/Storage/Migrations/` 下的版本化迁移和 `MySqlSchemaValidator` 管理；旧 PostgreSQL 建表 SQL 不再有调用方，也不应和新 MySQL schema 混用。
- `CharStore.DailyFatigue.cs.txt`：2026-12-31 移出。
  - 疲劳纯规则 `FatigueDay`/`NormalizeFatigueState` 迁到 `Persistence/FatigueRules.cs`（`FatigueRules` 静态类）；视图提交 `RefreshDailyFatigue` 留在 `Persistence/CharStore.DailyFatigueCommit.cs`，跨日通知处理器留在 `Game/Systems/GameServer.DailyFatigueRefresh.cs`。
  - 移出原因：疲劳的存储 owner 已是 MySQL B6（选角 `EnsureFatigueAsync` 跨日补满，提交点 `CommitB6Direct` 直写 `s9_character_fatigue`），原文件不再承担存储职责；全仓库 45 个文件 / 88 处调用改为 `FatigueRules.*`。
- `CharStore.AccountCargo.cs.txt`：2026-12-31 移出。
  - 存活成员（`AccountCargoCapacity`/`AccountCargoBody`/`CreateAccountCargo`/`UpgradeAccountCargo`/`BuyAccountCargo`/`AccountCargoSales`/`EnqueueAccountCargoDocument`/`ChangeAccountCargo`）原样迁到 `Persistence/CharStore.AccountCargoView.cs`：MySQL 会话下它们只作为「直写命令（`StorageRuntime.CreateAccountCargoAsync`/`UpgradeAccountCargoAsync`/`BuyAccountCargoAsync`/`MoveAccountCargoGoldAsync`/`MoveAccountCargoAsync`）成功后的视图缓存同步」被调用（提交钩子幂等）；local-file 模式仍是唯一写入口。
  - 移出原因：账号金库（容量/仓库金币/物品/属性）的存储 owner 已是 MySQL B3（`s9_account_assets`/`s9_account_items`），原文件只剩视图镜像与遗留 Npgsql 分支。
- `CharStore.AccountCargoItems.cs.txt`：2026-12-31 移出（第十四批）。
  - 成员按归宿拆分：`AccountCargoPolicy`（`Allows`/`Tradable`/`SelfTest`）→ `Persistence/AccountCargoPolicy.cs`；Packets 成员（`AccountCargoItems13`/`ExpiryProjection`/`ApplyCraftAttributes`）→ `Network/Packets.AccountCargo.cs`；C19/C307/C308 处理器 → `Game/Systems/GameServer.AccountCargo.cs`；CharStore 金库快照与流转成员（`AccountCargoSnapshot`/`AccountCargoVirtual`/`PlanAccountCargoMove`/`PlanAccountCargoGold`/`MoveAccountCargo*`/`CommitAccountCargo*` 等）→ `Persistence/CharStore.AccountCargoView.cs`。
  - 移出原因：前置的 `AccountCargoVirtual`/`FinishCargoMove` 调用方已全部切换为 `LoadAccountCargoSnapshotAsync` 类型化读取，C19/C307/C308 协议路径已是 MySQL B3 直写；原文件只剩视图镜像、遗留 Npgsql 分支与纯策略/打包代码，不再承担存储 owner。
- 2026-12-31 全量死亡扫描归档（成员在外部零引用，编译器逐一裁决确认）：
  - `CharStore.PlayerTrade.cs.txt`（4 成员）、`CharStore.QuestEssence.cs.txt`（2）、`CharStore.RaidEntry.cs.txt`（1）、`CharStore.SpecialRewards.cs.txt`（9）——无任何调用方；其中 PlayerTrade/SpecialRewards 原含 legacy Npgsql 分支，已从 `legacy-postgres-baseline.json` 移除条目。
- 本目录不是编译输入；`CharStore` 其余活动逻辑仍由迁移批次逐域迁往 MySQL。

## 归档规则（2026-12-31 起）

迁移方向为 MySQL 唯一权威存储，逐步摒弃 `CharStore`/`FileDb` 临时视图。某域的存储 owner 完全在 MySQL、协议/计算路径不再经 `FileDb` 视图读写该域数据后，才把对应 `CharStore*.cs` 片段（或整文件）以 `.cs.txt` 移入本目录，并在此处追加条目：文件名、移出原因、原调用方改用的 MySQL 命令。

当前已移入：legacy Npgsql 初始化、`DailyFatigue`、`AccountCargo`、`AccountCargoItems`，以及 4 个零引用死亡文件（PlayerTrade/QuestEssence/RaidEntry/SpecialRewards）。其余 B0–B6 各域协议路径仍有视图依赖，缺口与先后顺序见 [B0–B6 协议视图缺口盘点](../../../../Docs/Planning/MySQLB0B6ProtocolViewGapInventory.md)。
