# B0–B6 协议逻辑的 CharStore/FileDb 视图缺口盘点与归档规则

> 日期：2026-12-31。迁移方向：**MySQL 为唯一权威存储**，以彻底摒弃 `CharStore`/`FileDb` 临时视图为目标。存储已迁到 MySQL 的 `CharStore` 片段移入 [`Persistence/CharStoreArchive/`](../../Server/DNFServer/Persistence/CharStoreArchive/README.md)（`.cs.txt`，不参与编译），迁移中的域不得提前归档。

## 1. 当前三档状态

1. **MySQL 直写（同步提交后才 ACK）**：op1/5/6/8/295/585/684/1436/1430、op4 选角、op3/op7/断线退出；3145 接取/放弃/交付（B2 成长/技能/任务 + B3 物品/钱包 + B6 回执同事务）；教程完成标记、教程药水 8474、7115 固定金币；Lv.100 满级邮件；冒险团命名（C1436/C1430）；C135 改名仍显式拒绝（`mysql-rename-unavailable`）。
2. **写穿 + 退出回彻（视图是计算临时态，MySQL 是权威）**：
   - 角色级：等级/经验、SP 与技能、任务、金币、装备/背包/装扮/个人仓库物品、扩容阶段、疲劳、决斗履历——经 `StorageSessionState` 写穿 `session_state` 文档，退出 `StorageSessionReconcile` 写结构化域并删除临时文档。
   - 账号级：冒险团台账（`adventure_ledger`，含 `LastReward`）、冒险团档案（`adventure_profile`）、共享晶块（`account_cubes`）、账号金库（`account_cargo`，**2026-12-31 补：容量/仓库金币/物品/属性，退出回彻 `SyncAccountCargoAsync`**）；教程/引导标志（`s9_account_tutorial_flags`，op143 scope=1，**2026-12-31 二批起改为协议处理器直写**）。
3. **仍只在 `FileDb` 视图/旧文件里**（未接入 MySQL，需后续批次迁移）：

| 批次 | 域 | 协议/入口（示例） | 当前存储 | 目标 |
| --- | --- | --- | --- | --- |
| B4 | 邮箱/附件/发件 | `AuctionHouse.cs`（`HandleMailboxOpenAsync`/`Extract`/`ChangeState`、`PlayerMailAsync`）、`GameServer.Mailbox.cs` | 仍在旧 `auction.json`（`AuctionState`），**未进 `FileDb` 也未进 MySQL**；`MySqlMailRepository` 已在选角时读邮箱但处理器不写 | `MySqlMailRepository`（SendMail/Claim/SetFlags）+ B3 钱包物品同事务 |
| B5 | 公会/申请/贡献/公会仓库 | `GameServer.Guild.cs`（`TryGuildAsync`，80+ 处 `_store` 调用） | `_file.GuildRegistry`（MySQL 会话视图里为空，未从 B5 种子） | `MySqlB5Repository` 公会系列 |
| B5 | 好友/黑名单/婚姻 | `Social*.cs`、`Wedding*.cs`（`EditAccountFriends`/`AccountFriends`/`WeddingPartner` 等） | `_file.SocialAccounts`（视图未种子） | `MySqlB5Repository` 关系系列 |
| B6 | 冒险团经济/档案/商店 | `AdventureEconomy.cs`、`CharStore.Adventure*.cs`（op1337/1395/1406/1491/1795-1805/1833-1836/186x…） | `_file.AdventureLedgers`/`AdventureAccounts` + 写穿账号文档 | 结构化或版本化文档命令 + 事务（当前写穿文档已保数据不丢） |
| B6 | 疲劳/决斗 | 副本入口/结算、疲劳药、决斗结算等一切经 `CommitCharacterState` 的路径 | **已直写（2026-12-31 二批）**：提交点比对 `fatigue`、`duel_*` 并在返回前写 `s9_character_fatigue`/`s9_character_duel_records`；`NormalizeFatigueState` 等纯规则仍在 `DailyFatigue.cs` | 先把纯规则调用方迁到类型化疲劳读取，再归档 `DailyFatigue.cs` |
| B6 | 计数器/奖励回执 | `CharStore.DungeonCounts.cs`（`oculus_daily`/`fiend_weekly`/`ozma_*`/`exile_*`/`blackcrow_*`/`sirocco_raid_*` 等 25 项日/周计数）、引导/活动奖励 | 角色状态 JSON 视图 | `MySqlB6Repository.AdjustCounterAsync/GrantRewardAsync`；需先定 `counter_key`/`period_key` 映射表，**尚未接入** |
| B6 | 战令/赛季/恶魔契约/PC房/红宝石箱/收藏箱 | `BattlePass`、`Seasons`、`DevilServices`、`PcRoomClaims`、`RubyChests`、`SharedCollectBoxes` 等账号级字典 | `FileDb` 视图（**MySQL 会话未种子**） | MySQL 账号域表/文档；需先在选角种子并纳入回彻或直写 |
| B3 | 装备/背包交互（穿戴、分解、强化、特殊栏位等） | `Bag*.cs`、`Equipment*.cs` 等（Inventory/Equipment 关键字约 280+ 处 `_store` 调用） | 角色状态 JSON 视图（写穿/回彻） | `MySqlB3Repository` 物品/容器命令 |
| B2 | 普通任务、技能学习/重置、转职/觉醒 | `GameServer.cs` 任务/技能分支（Quest 关键字 200+ 处） | 角色状态 JSON 视图（写穿/回彻） | `MySqlB2Repository` 技能/任务/成长命令 |
| B1 | 改名 C135 | `GameServer.cs: case 135` | 显式拒绝 | B1 资格核销 + 名字保留事务 |

**静态规模**（本次扫描 `Server/DNFServer/Game/Systems/*.cs`）：404 个文件仍调用 `_store.*` 或 `CharStore.*`；按关键字粗计调用点 Quest 204、Inventory 223、Equipment 62、Guild 80、Wedding 93、Adventure 70、Fatigue 63、Cargo 36、Friends 22、Mail 20 等（仅用于排期，非精确清单）。

## 2. 本轮已修缺口

- **B3 账号金库未随退出回彻**：`MySqlB3Repository.SyncAccountCargoAsync` 之前没有任何调用方，`ChangeAccountCargo`/`CommitAccountCargoSnapshot`/`CommitAccountCargoItems` 的视图改动既不写穿也不回彻；重选角后容量/仓库金币/物品可丢失。现已在三处提交点写穿 `account_cargo` 账号文档，退出时 `ReconcileSessionExitAsync` 调 `SyncAccountCargoAsync` 写入 `s9_account_assets` + `s9_account_items`（容量、仓库金币、物品、属性），崩溃恢复文档优先。自测 `session-write-through-reconcile-and-reselect` 已覆盖。

### 第二批（2026-12-31）：B6 疲劳/决斗/教程标志直写

- **疲劳、决斗履历**：新增 `Persistence/Storage/StorageSessionB6Direct.cs`，在唯一提交点 `CommitCharacterState` 成功发布视图后调用 `Runtime.CommitB6Direct(before, after)`：比对 `fatigue`、`duel_grade/duel_win_point/duel_wins/duel_losses`，有变化则在一个 UoW 内锁账号→角色→B6 行并写 `s9_character_fatigue` / `s9_character_duel_records`，**在提交返回前完成**（协议应答时 MySQL 已是新值）。所有经该提交点的协议路径（副本入口扣疲劳、疲劳药、每日跨日重置、决斗结算等）自动覆盖，无需逐个改接。直写失败只记 `DIAG mysql-session-write-failed what=b6-direct`，不阻断玩法，写穿泵与退出回彻仍兜底。
- **账号教程/指引标志（op143 scope=1）**：`GameServer.cs` case 143 在 MySQL 会话中先 `await _storageRuntime.SetAccountTutorialFlagAsync(account, flag)` 提交 `s9_account_tutorial_flags`，再 `_store.SetAccountFlag(..., persist:false)` 更新视图缓存（本会话 N715 使用），然后才回 ACK；`local-file` 路径保持原样。
- **未完成：计数器/奖励回执**。`s9_character_counters` 是通用 `(counter_key, period_key, used)` 表，而旧版计数是 `CharStore.DungeonCounts.cs` 的 25 个固定 JSON 字段（`oculus_daily`/`fiend_weekly`/`ozma_*`/`exile_*`/`blackcrow_*`/`sirocco_raid_*` 等，日/周/周六 06:00 多套周期键），接入前需先出「字段 → counter_key + period_key + 上限」映射表并在选角把行播回视图；本批未动，列为下一批首项。
- **DailyFatigue 未归档**：`CharStore.DailyFatigue.cs` 同时包含 `FatigueDay`/`NormalizeFatigueState` 等纯规则（约 90 处调用）和 `RefreshDailyFatigue` 视图提交。直写接入后其存储职责已被 `CommitB6Direct` + `EnsureFatigueAsync` 取代，但文件本身仍被纯规则引用，不能整体移入 `CharStoreArchive`；待纯规则调用方改为类型化疲劳读取后再归档（见 §3）。

## 3. 归档规则（CharStoreArchive）

- 只有当某域的**存储 owner 已完全在 MySQL**、协议/计算路径不再通过 `FileDb` 视图读写该域数据后，才把该域的 `CharStore*.cs` 片段（或整文件）以 `.cs.txt` 移入 `Persistence/CharStoreArchive/`，并在该目录 `README.md` 追加一行：文件名、移出原因、原调用方改用的 MySQL 命令。
- 归档文件不参与编译，不允许生产代码引用；归档前须确认 `grep _store.<域方法>` 与 `CharStore.<域方法>` 无活动调用方。
- 当前**没有新增归档**：各域协议路径仍在使用视图/旧文件（见上表）；`CharStore.DailyFatigue.cs` 因纯规则（`FatigueDay`/`NormalizeFatigueState`，约 90 处调用）仍被引用而不能归档。最先满足归档条件的候选依次是 `CharStore.DailyFatigue.cs`（搬走纯规则调用方后）与 `CharStore.AccountCargo.cs`（接 B3 金库直写后）。

## 4. 后续批次顺序（建议）

1. B6 剩余：计数器/奖励回执（先定 `DungeonCounts` 字段→`s9_character_counters` 映射表，选角播回视图）；随后把疲劳纯规则调用方迁出 `CharStore` 并归档 `DailyFatigue.cs`。
2. B3 直写：背包/装备交互与金库操作改走 `MySqlB3Repository`；随后归档 `CharStore.AccountCargo*.cs`。
3. B4 邮箱：`AuctionHouse.cs` 邮件路径改 `MySqlMailRepository`，`AuctionState` 邮件字段退场。
4. B5 社交/公会/婚姻：视图种子缺位，优先级高于单纯性能类改造；接 `MySqlB5Repository`。
5. B6 账号级字典（战令/赛季/契约/PC房/红宝箱/收藏箱）建表或受限文档并接入选角种子。
6. B2 普通任务/技能/转职与 B1 改名 C135；最后补 B7 全服运营与 B8 收口。
