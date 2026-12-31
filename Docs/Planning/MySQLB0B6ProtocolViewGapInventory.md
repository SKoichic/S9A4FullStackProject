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
| B6 | 疲劳/决斗 | 副本入口/结算、疲劳药、决斗结算等一切经 `CommitCharacterState` 的路径 | **已直写（2026-12-31 二批）**：提交点比对 `fatigue`、`duel_*` 并在返回前写 `s9_character_fatigue`/`s9_character_duel_records`；纯规则已迁到 `Persistence/FatigueRules.cs`，原 `CharStore.DailyFatigue.cs` 已归档 | 无（视图提交点 `RefreshDailyFatigue` 仍留作跨日归一） |
| B6 | 计数器/奖励回执 | `CharStore.DungeonCounts.cs`（26 个日/周/prey 周字段：`oculus_*`、`fiend_*`、`ozma_*`、`prey_*`、`exile_*`、`blackcrow_*`、`sirocco_raid_*`、`cosmofiend_*`）、引导/活动奖励 | **计数器已直写（2026-12-31 三批）**：映射表见 `StorageSessionCounters.cs`，提交点直写 `s9_character_counters`，选角由快照回播当前周期值；**奖励回执已直写+回播（2026-12-31 十六批）**：提交点把旧状态 `dungeon_reward_receipts` 新增键写入 `s9_character_reward_receipts`（`dungeon-reward:` 前缀），选角回播回旧字段 | 旧状态字段 `dungeon_reward_receipts` 退场（消费方改读类型化回执）；`GrantRewardAsync` 承接后续结构化奖励发放 |
| B6 | 战令/赛季/恶魔契约/PC房/红宝石箱/收藏箱 | `BattlePass`、`Seasons`、`DevilServices`、`PcRoomClaims`、`RubyChests`、`SharedCollectBoxes` 等账号级字典 | `FileDb` 视图（**MySQL 会话未种子**） | MySQL 账号域表/文档；需先在选角种子并纳入回彻或直写 |
| B3 | 装备/背包交互（穿戴、卸下、分解、强化、移动、出售、购买扩容、特殊栏位等） | `Bag*.cs`、`Equipment*.cs` 等（Inventory/Equipment 关键字约 280+ 处 `_store` 调用，全部经 `CommitCharacterState`） | **已直写（2026-12-31 四批）**：提交点 `CommitB3Direct` 比对金币、装备/背包/装扮/个人仓库物品、扩容阶段并同步 `s9_character_wallets`/`s9_character_items`/`s9_character_containers`；协议处理器本身仍读写视图缓存 | 后续把协议逐条改为直接调用 B3 仓储命令（去掉视图前提）后再归档对应 CharStore 片段 |
| B3 | 账号金库（开启/扩容、存取金币、存取物品、共享展示） | `CharStore.AccountCargo*.cs`（C305/C306/C307/C308/C19 等） | **已直写（2026-12-31 四批）**：`EnqueueAccountCargoDocument` 三处提交点成功后同步 `SyncAccountCargoAsync`（容量/仓库金币/物品/属性），写穿 `account_cargo` 文档与退出回彻继续兜底 | 迁完 `AccountCargoSnapshot` 的 7 个视图读取方后归档 `CharStore.AccountCargo*.cs` |
| B3 | 账号材料（共享小晶块/灵魂，`AccountCubes`） | 仓库固定槽 363–374；`CharStore.AccountCubes.cs`、`StageAccountCubes` | **已直写（2026-12-31 四批）**：映射 `3033–3037/3262`→`cube`、`10100115/10100116/10099773–75/10158124`→`soul`，余额变化时 `SetAccountMaterialAsync` 写 `s9_account_materials`；选角 `BeginMySqlSessionView` 由 `accountAssets.Materials` 回播 `AccountCubes`（`account_cubes` 文档可覆盖） | 视图仍以仓库槽镜像表现余额；后续改类型化读取 |
| B2 | 普通任务、技能学习/重置、转职/觉醒 | `GameServer.cs` 任务/技能分支（Quest 关键字 200+ 处） | 角色状态 JSON 视图（写穿/回彻） | `MySqlB2Repository` 技能/任务/成长命令 |
| B1 | 改名 C135 | `GameServer.cs: case 135` | 显式拒绝 | B1 资格核销 + 名字保留事务 |

**静态规模**（本次扫描 `Server/DNFServer/Game/Systems/*.cs`）：404 个文件仍调用 `_store.*` 或 `CharStore.*`；按关键字粗计调用点 Quest 204、Inventory 223、Equipment 62、Guild 80、Wedding 93、Adventure 70、Fatigue 63、Cargo 36、Friends 22、Mail 20 等（仅用于排期，非精确清单）。

## 2. 本轮已修缺口

- **B3 账号金库未随退出回彻**：`MySqlB3Repository.SyncAccountCargoAsync` 之前没有任何调用方，`ChangeAccountCargo`/`CommitAccountCargoSnapshot`/`CommitAccountCargoItems` 的视图改动既不写穿也不回彻；重选角后容量/仓库金币/物品可丢失。现已在三处提交点写穿 `account_cargo` 账号文档，退出时 `ReconcileSessionExitAsync` 调 `SyncAccountCargoAsync` 写入 `s9_account_assets` + `s9_account_items`（容量、仓库金币、物品、属性），崩溃恢复文档优先。自测 `session-write-through-reconcile-and-reselect` 已覆盖。

### 第二批（2026-12-31）：B6 疲劳/决斗/教程标志直写

- **疲劳、决斗履历**：新增 `Persistence/Storage/StorageSessionB6Direct.cs`，在唯一提交点 `CommitCharacterState` 成功发布视图后调用 `Runtime.CommitB6Direct(before, after)`：比对 `fatigue`、`duel_grade/duel_win_point/duel_wins/duel_losses`，有变化则在一个 UoW 内锁账号→角色→B6 行并写 `s9_character_fatigue` / `s9_character_duel_records`，**在提交返回前完成**（协议应答时 MySQL 已是新值）。所有经该提交点的协议路径（副本入口扣疲劳、疲劳药、每日跨日重置、决斗结算等）自动覆盖，无需逐个改接。直写失败只记 `DIAG mysql-session-write-failed what=b6-direct`，不阻断玩法，写穿泵与退出回彻仍兜底。
- **账号教程/指引标志（op143 scope=1）**：`GameServer.cs` case 143 在 MySQL 会话中先 `await _storageRuntime.SetAccountTutorialFlagAsync(account, flag)` 提交 `s9_account_tutorial_flags`，再 `_store.SetAccountFlag(..., persist:false)` 更新视图缓存（本会话 N715 使用），然后才回 ACK；`local-file` 路径保持原样。
### 第三批（2026-12-31）：DungeonCounts 计数器映射接入 + 归档 DailyFatigue

- **计数器映射表**：新增 `Persistence/Storage/StorageSessionCounters.cs`。`counter_key` 沿用旧状态字段名，`period_key` 按重置周期取 China 06:00 日期键：日计数 14 项（`oculus_daily`、`oculus_abyss_reward_daily`、`fiend_daily`、`ozma_daily`、`prey_daily`、`exile_daily`、`blackcrow_daily`、`blackcrow_final_daily`、`blackcrow_daily_522..525`、`sirocco_raid_daily`、`cosmofiend_daily`）→ `DungeonCountsDay`；周四周计数 8 项（`oculus_weekly`、`oculus_reward_weekly`、`fiend_weekly`、`exile_weekly`、`exile_boss_reward_weekly`、`exile_card_weekly`、`blackcrow_weekly`、`blackcrow_reward_weekly`）→ `DungeonCountsWeek`；周六 prey 周 4 项（`prey_weekly`、`ozma_weekly`、`sirocco_raid_weekly`、`cosmofiend_weekly`）→ `PreyWeek`。
- **提交点直写**：`CommitB6Direct` 同时比对上述 26 个字段，变化项在同一个 UoW 内 `SetCounterAsync`（新增于 `MySqlB6Repository`，按绝对 `used` 写入；同 `counter_key` 的旧周期行同事务删除，避免按日累积）。
- **选角回播**：`BuildMySqlLegacyState` 先写入当前 `dungeon_counts_day`/`dungeon_counts_week`/`prey_week`，再把 `snapshot.Counters` 中周期匹配的行写回状态字段，避免 `NormalizeDungeonCountsState` 把新一天的值误清零。
- **奖励回执未接**：`GrantRewardAsync`（`s9_character_reward_receipts`）仍只有选角引导 6404 与测试在用，玩法内奖励仍走旧状态字段。
- **DailyFatigue 已归档**：`CharStore.DailyFatigue.cs` → `CharStoreArchive/CharStore.DailyFatigue.cs.txt`。纯规则 `FatigueDay`/`NormalizeFatigueState` 迁入 `Persistence/FatigueRules.cs`（`CharStore.StateViews`/`ResetDailyQuests`/`ResetDiamond`/`ResetRoom` 改为 internal 供调用）；视图提交 `RefreshDailyFatigue` 留在 `Persistence/CharStore.DailyFatigueCommit.cs`，跨日通知处理器留在 `Game/Systems/GameServer.DailyFatigueRefresh.cs`；全仓库 45 个文件 88 处调用改为 `FatigueRules.*`。

### 第四批（2026-12-31）：B3 背包/装备/金库/账号材料直写

- **`StorageSessionB3Direct.cs`**：`CommitCharacterState` 提交点（与 B6 直写同一位置）调用 `CommitB3Direct(before, after)`，比对 `gold`、`equipment`、`inventory`、`avatar_inventory`、`personal_cargo_items`、三个 `*_expansion_stage`；有变化则在单个 UoW 内锁账号→角色后：金币走 `AdjustGoldAsync`（按目标余额补差额）、阶段走 `SetContainerStagesAsync`、四个容器走 `SyncCharacterContainerAsync` 按 `(slot,itemId)` 同步，提交返回前落库。容器目标行复用 `CharStore.GetEquipment/GetInventory/GetAvatarInventory/GetPersonalCargo`，与退出回彻同一口径，避免双份解析规则。失败只记 `DIAG mysql-session-write-failed what=b3-direct`，写穿泵与退出回彻兜底。
- **账号金库直写**：`EnqueueAccountCargoDocument`（`ChangeAccountCargo`/`CommitAccountCargoSnapshot`/`CommitAccountCargoItems` 三处提交成功后）追加 `CommitAccountCargoDirect` → `SyncAccountCargoAsync` 写 `s9_account_assets`/`s9_account_items`；`MySqlB3Repository.SyncAccountCargoAsync` 由「仅退出回彻」变为「提交点即写」。写穿 `account_cargo` 文档与退出回彻保留兜底。
- **账号材料（`s9_account_materials`）迁移**：`SetAccountMaterialAsync`（新增于 B3 仓储，按绝对余额写，0 余额不建行）；映射表 `StorageRuntime.AccountMaterialKind`：`3033–3037` 与金色小晶块 `3262` → `cube`，`10100115/10100116/10099773/10099774/10099775/10158124`（灵魂固定槽 369–374）→ `soul`，`fixed` 暂未产生。视图 `SaveFile` 账号级阶段检测到 `AccountCubes` 余额变化即 `CommitAccountMaterialsDirect` 直写；选角 `BeginMySqlSessionView` 用 `accountAssets.Materials` 回播 `AccountCubes`（`account_cubes` 文档可覆盖为更新值）。
- **自测**：`session-write-through-reconcile-and-reselect` 增加 B3 直写断言（金币 25000、背包扩容阶段 2 / 个人金库阶段 3、背包物品、账号金库容量 24/金币 150000/物品/属性、材料 `cube 3033=120` 与 `soul 10099775=7`）与重选读回断言；隔离套件 b0 10 / b1 11 / b2b3 9 / b4b6 8 全过（含城镇突发帧回归）。

### 第五批（2026-12-31）：B3 点券直写 + 金库开启 C305 直写命令

- **点券（`cera`）直写**：`CommitB3Direct` 增补 `cera` 比对 → `LockAccountWalletAsync(CurrencyCera)` + `AdjustAccountWalletAsync` 补差额，账号点券在提交返回前落库（此前只在退出回彻写）。
- **C305 账号金库开启改为 MySQL 直写命令**：新增 `StorageRuntime.CreateAccountCargoAsync(account, characterId)` —— 单 UoW 内锁账号→角色，校验 `s9_characters.level >= 60` 且 `s9_account_assets.cargo_capacity == 0`、角色金币 ≥ 100000，扣 100000 金币（`AdjustGoldAsync`）并 `SyncAccountCargoAsync(capacity=1)`，提交成功后才由处理器应答；处理器 `CreateAccountCargoAsync` 在 MySQL 会话走直写命令，再用 `ChangeAccountCargo(0→1, 100000, 0)` 把同样的变化同步进视图缓存（其提交钩子因 DB 已是新值而幂等跳过）。`ChangeAccountCargo` 由 private 改 internal 供处理器复用。`local-file` 路径保持原样。
- 自测新增：`cera=777` 直写；`CreateAccountCargoAsync` 未满 60 级拒绝、60 级 +15 万金币成功开 1 格并扣 10 万、重复调用拒绝。
- 仍未做：C306 升级（含 3037 材料消耗 4000）、C64 商城购容量（点券价）、C307/C308 存取金币、C19 存取物品与 `AccountCargoSnapshot` 的 7 个读取方迁移 → 完成后归档 `CharStore.AccountCargo*.cs`。

### 第六批（2026-12-31）：C306 升级与 C64 商城购容量直写

- 新增 `StorageSessionAccountCargo.cs`：`UpgradeAccountCargoAsync`（容量 1→8 扣 2,000,000 金币；16→24、24→32 从 DB 背包消耗 `3037×4000`，跳过视图 `LockedInBag` 锁定槽位；`SyncCharacterContainerAsync` 落库剩余堆叠）与 `BuyAccountCargoAsync`（按 `AccountCargoSales` 索引 8→16 / 24+8k→32+8k，校验容量档与等级 ≥60，扣账号点券）。`MySqlB3Repository.SetAccountCargoCapacityAsync` 只改容量不动仓库金币/物品。
- 两个处理器（C305 同款模式）：MySQL 会话先跑直写命令，提交成功后调用旧视图方法（`UpgradeAccountCargo` / `BuyAccountCargo`）同步会话缓存，其提交钩子因 DB 已同步而幂等。
- 自测：C306 1→8 扣 200 万金；C64 8→16 扣点券；C306 16→24 扣 `3037×4000` 且剩 100 个；三次容量断言（8/16/24）。隔离套件 b0 10 / b1 11 / b2b3 9 / b4b6 8 全过。
- 仍未做：C307/C308 存取金币、C19 存取物品（`PlanPersonalCargo`/`AccountCargoPolicy` 规则较多），以及 `AccountCargoSnapshot` 的 7 个读取方迁移 → 之后归档 `CharStore.AccountCargo*.cs`。

### 第七批（2026-12-31）：C307/C308 存取金币直写

- 新增 `StorageRuntime.MoveAccountCargoGoldAsync(account, characterId, deposit, amount)`：与旧版共用 `CharStore.PlanAccountCargoGold` 规划；单 UoW 内锁账号→角色→角色金币钱包，按计划调整角色金币（`AdjustGoldAsync`）与仓库金币（新增 `MySqlB3Repository.SetAccountCargoGoldAsync`），提交成功后处理器再调用旧视图 `MoveAccountCargoGold` 同步缓存（钩子幂等）。`HandleAccountCargoGoldAsync` 在 MySQL 会话走直写命令，`local-file` 不变。
- **C19 存取物品现状**：`HandleAccountCargoMoveAsync` → `_store.MoveAccountCargo` → `CommitAccountCargoItems` 内部先 `CommitCharacterState`（`CommitB3Direct` 同步背包容器）再 `EnqueueAccountCargoDocument`（`CommitAccountCargoDirect` → `SyncAccountCargoAsync` 同步账号金库物品/属性），两步都在返回前同步落库，因此 C19 在 ACK 前已写入 MySQL（失败只记 DIAG）。尚未改成独立的「仓储命令先提交」形态：`PlanPersonalCargo` 是 100+ 行依赖视图状态的堆叠/属性/锁槽/过期规则，需整段移植到类型化模型后再做，留待下一批。
- 自测：C307 存 2 万（角色 5 万→3 万、仓库 0→2 万）、C308 取 1.5 万（仓库 2 万→5 千、角色 3 万→4.5 万）、超余额取款拒绝；隔离套件全过。

### 第八批（2026-12-31）：C19 存取物品独立命令（移植 PlanPersonalCargo）

- `CharStore.AccountCargoItems.cs` 新增 `PlanAccountCargoMove(expected, deposit, source, target, count, item)`：与 `MoveAccountCargo` 同一校验（`AccountCargoPolicy.Allows`、`SharedStone/DatedJarStone`、craft 绑定判定）与 `PlanPersonalCargo` 规划，但只返回（新角色状态 JSON、新账号金库快照 JSON、落点槽），不提交视图。
- 新增 `StorageRuntime.MoveAccountCargoAsync(account, characterId, plannedStateJson, plannedCargoJson)`：解析计划里的金库（容量/仓库金币/物品/属性 key `131072+slot`）与背包（`BuildInventoryRows`），单 UoW 锁账号→角色，`SyncCharacterContainerAsync(inventory)` + `SyncAccountCargoAsync` 作为独立 MySQL 事务提交。
- `HandleAccountCargoMoveAsync` 在 MySQL 会话：先 `PlanAccountCargoMove` 得到计划 → `MoveAccountCargoAsync` 提交 → 成功后 `_store.MoveAccountCargo` 同步视图缓存（钩子幂等）；`local-file` 不变。C19 至此与 C305/C306/C64/C307/C308 同为「仓储命令先提交、视图后同步」形态。
- 自测：给出计划输出（背包 `3037×100→40`、金库新增 `[0,3037,60]`）断言事务落库后 DB 背包数量 40、账号金库行存在；隔离套件 b0 10 / b1 11 / b2b3 9 / b4b6 8 全过。



## 3. 归档规则（CharStoreArchive）

- 只有当某域的**存储 owner 已完全在 MySQL**、协议/计算路径不再通过 `FileDb` 视图读写该域数据后，才把该域的 `CharStore*.cs` 片段（或整文件）以 `.cs.txt` 移入 `Persistence/CharStoreArchive/`，并在该目录 `README.md` 追加一行：文件名、移出原因、原调用方改用的 MySQL 命令。
- 归档文件不参与编译，不允许生产代码引用；归档前须确认 `grep _store.<域方法>` 与 `CharStore.<域方法>` 无活动调用方。
- 已归档：2026-12-31 `CharStore.DailyFatigue.cs` → `CharStoreArchive/CharStore.DailyFatigue.cs.txt`（纯规则改由 `FatigueRules` 提供，疲劳存储由 MySQL B6 承担）。
- ~~`CharStore.AccountCargo.cs` / `CharStore.AccountCargoItems.cs`~~（均已归档，见第十三、十四批）。

## 4. 后续批次顺序（建议）

以「**读出类型化快照 → 业务命令先提交 → 包和会话只投影 → 停用同域旧写点**」为交付单位。提交钩子的直写镜像不算原生命令；未迁字段不能因切换读取而丢失。以下顺序允许独立域并行设计，但每个域只有一个存储 owner。

| 顺序 | 下一阶段 | 验收和旧路径退场条件 |
| --- | --- | --- |
| 1 | **B6/B3 奖励及资产**：从 3051 扩展到已核验模板的普通材料和金币，再迁活动/翻牌的预留、去重、公告与发放。按类型接背包、装备属性、账号晶块/灵魂；覆盖维护同一资产的存取、叠放、消费、出售和扩容写点。 | 新旧回执共用可验证的键空间；满包、跨档容量、错槽、重复请求、并发和未知提交可回读，资产及回执同一事务；崩溃重选不得从旧快照重建数量。待最后一个读写点迁完才停用奖励字段回播和对应退出回写。 |
| 2 | **B4 邮箱**：先让选角提醒、打开列表、查看内容使用同一类型化邮箱读模型；领取/删除/发件及故事卡补寄与读切换配套，使用稳定邮件/附件映射。 | 已在旧库/文件里的邮件、金币和附件先对账并防重导入；验证重复领取、满包、过期、删除与重新登录。不得只显示新表而隐藏可领取的旧邮件，也不得只迁发送不迁收件。 |
| 3 | **B5 社交/公会/婚姻**：从已加载的 B5 快照投影自己可见的关系、会员与权限；申请、批准、删友、黑名单、贡献信用与仓库按各自事务切换。 | 禁止用空快照冒充无关系；验证双角色重选、跨账号拒绝、权限变化和仓库资产守恒。无需为 MySQL 再复制整份旧公会簿。 |
| 4 | **B6 账号域**：先切冒险团每日奖励和通知，再按战令、赛季、契约、PC 房、红宝箱、收藏箱分域。疲劳/决斗/计数器先迁完实时写点，再让结构化值覆盖恢复文档。 | 以账号和服务日约束防重，验证跨角色、06:00 边界、满额和断线；新手指引 N715 与每日冒险奖励不是同一个状态。不以整份旧账号字典写透作为最终方案。 |
| 5 | **B2/B1 角色**：成组迁移副本经验/普通任务经验、SP/技能、转职觉醒和改名资格核销；3145 已有的独立命令不回退到旧存档。 | 验证交叉顺序升级不倒退、SP 预算与技能匹配、前置任务及奖励同事务，C135 同名竞态和券原子扣除。此后才移除对应退出回写。 |
| 6 | **总收口**：逐域验收 B7/B8 等剩余入口；控制台、登录器、GM 和后台任务一起切到 MySQLStore。 | `CharStore`/`FileDb`、`session_state`、账号旧文档和 `local-file` 默认路径最后退场；先有历史数据演练、可回退清单和实机验收，不在迁移中途删旧档。Npgsql 继续保持 0 引用。 |

### 第九批（2026-12-31）：读取方迁移基础——MySQL 金库快照加载器

- 新增 `StorageRuntime.LoadAccountCargoSnapshotAsync(account)`：直接由 `MySqlB3Repository.LoadAccountAssetsAsync`（`s9_account_assets.cargo_capacity/cargo_gold` + `s9_account_items`）构造与旧 `AccountCargoSnapshot` 同形状的 JSON（`Capacity` / `Gold` / `Items:[[slot,item,qty]]` / `Attributes:{unsealed/durability/equipment_craft/change_ability/AdventureExpiry:{ "131072+slot": 值 }}`），作为 7 个读取方的迁移原语。
- 读取方现状（尚未改调用点）：`StackMerge` `MergeStacks`、`AccountGoldTransferCN.TransferAccountGold`、`GameServer.AttendanceStone.TransportEpic`、`GameServer.Epic.TransportEpic`、`NativeConversionCN` 的 `InVault` 判定、`GmPanelStorage`（`PanelVaultStamp`/`PanelInventory`/编辑）。它们都是同步规划函数，内部还调用 `CommitAccountCargoItems` / `FinishCargoMove` / `AccountCargoVirtual` 等视图提交助手；改为 MySQL 读取需要把这 6 个规划器改为 async 并向其调用链（共 9 处入口）透传 `await`，属于独立一批改造。
- 自测：`LoadAccountCargoSnapshotAsync` 返回容量 24、金币 5000、物品行 `[0,3037,60]`；隔离套件 b0 10 / b1 11 / b2b3 9 / b4b6 8 全过。

### 第十批（2026-12-31）：读取方迁移 1/7 —— AccountGoldTransferCN

- `TransferAccountGold` 拆出 `TransferAccountGoldWith(row, deposit, amount, before)`；新增 `TransferAccountGoldAsync`：MySQL 会话经 `LoadAccountCargoSnapshotAsync` 从 `MySqlB3Repository` 读取金库快照再走同一规划与 `CommitAccountCargoItems` 视图提交（快照 JSON 先序列化再解析，数字表示与旧 `AccountCargoSnapshot` 一致，保证内部 `DeepEquals` 比对成立）；`AccountGoldTransferAsync` 处理器在 MySQL 会话调用异步版本。
- 剩余读取方：`GmPanelStorage`（3 处，调用点在 `GameServer.GmPanel.cs:157/165/174`）、`StackMerge`、`NativeConversionCN`、`AttendanceStone`/`Epic` 的 `TransportEpic`——均需把同步规划器 async 化并透传 `await`。

### 第十一批（2026-12-31）：读取方迁移 2/7–7/7 完成

- 统一做法：读取方规划函数增加可选参数 `cargoSnapshot`（未传时仍取视图 `AccountCargoSnapshot`，保 `local-file`），MySQL 会话下由异步入口先 `await LoadAccountCargoSnapshotAsync` 从 `MySqlB3Repository` 读金库快照再传入：
  - `NormalizeStacks`（`StackMerge.cs`）：进城调用点（`GameServer.cs:2594`）预读快照。
  - `HasOldFightSource` / `ExchangeDungeonTrade` / `BuyDungeonTrade`（`NativeConversionCN.cs`、`NativeDungeonTrades.cs`）：参数透传 `cargoSnapshot`；`BuyDungeonTrade` 目前无调用方。
  - `TransportEpic` ×2（`AttendanceStone.cs` / `Epic.cs`）：各自异步处理器（`UseAttendanceStoneAsync` / `HandleEpicAsync`）预读快照后传入。
  - GmPanel：`Panel` / `PanelVaultStamp` / `PanelInventory` / `PanelInventoryWrite` 增加 `cargoSnapshot` 参数，`GmPanelAsync` 在 MySQL 视图激活时预读后传入。
- 至此除 `CharStore.AccountCargo*.cs` 内部与兜底回退外，不再有外部读取方直接读 `AccountCargoSnapshot`；下一步即可归档 `CharStore.AccountCargo.cs` 并逐步收拢 `AccountCargoItems.cs`。
- 验证：隔离套件 b0 10 / b1 11 / b2b3 9 / b4b6 8；门禁通过；Release 0 警告 0 错误；FreshRoot 部署 dist。

### 第十三批（2026-12-31）：CharStore 归档收尾——账号金库文件入档 + 全量死亡扫描

- `CharStore.AccountCargo.cs` 归档：存活成员（`AccountCargoCapacity`/`AccountCargoBody`/`CreateAccountCargo`/`UpgradeAccountCargo`/`BuyAccountCargo`/`AccountCargoSales`/`EnqueueAccountCargoDocument`/`ChangeAccountCargo`）原样迁到新文件 `Persistence/CharStore.AccountCargoView.cs`（MySQL 会话下仅作直写命令成功后的视图缓存同步，提交钩子幂等；local-file 不变）；审计基线按 7 行 Npgsql 遗留分支注册该新源。
- 全量死亡扫描：对 192 个 `CharStore*.cs` 分部做成员级外部引用扫描（语料索引法），候选 33 个交由编译器裁决——最终确认 4 个完全死亡文件归档：`CharStore.PlayerTrade.cs`（4 成员）、`CharStore.QuestEssence.cs`（2）、`CharStore.RaidEntry.cs`（1）、`CharStore.SpecialRewards.cs`（9）；其余 29 个候选均被编译器证实仍有活引用（含嵌套类型 `TitleBookEntry`、`TutorialBagSlotLocked` 被 `StorageTutorialRewards.cs` 使用等），全部保留。`legacy-postgres-baseline.json` 同步移除 3 个归档源条目。
- 归档目录现含：LegacyPostgresInitialization、DailyFatigue、AccountCargo、PlayerTrade、QuestEssence、RaidEntry、SpecialRewards 共 7 个 `.cs.txt`；规则与去向见 `CharStoreArchive/README.md`。
- 验证：Release 全量重建 0 警告 0 错误；隔离 MySQL 套件 b0 10 / b1 11 / b2b3 9 / b4b6 8 全过；`audit_persistence.py`（含新基线）与 `audit_opcodes.py` MISSING 0 通过。

### 第十四批（2026-12-31）：CharStore.AccountCargoItems 拆分归档——金库物品/属性与流转的成员安置

- 前置达成：`AccountCargoVirtual`/`FinishCargoMove` 的全部外部调用方（GmPanelStorage、RaidSongs、AttendanceStone、Epic、NativeConversionCN、PoemtryCompat2）已在前几批切换为 `LoadAccountCargoSnapshotAsync` 类型化读取（MySQL 会话传快照，legacy 分支保留 `?? AccountCargoSnapshot` 兜底），本批复核调用链无遗漏。
- `CharStore.AccountCargoItems.cs` 按成员归宿拆分归档：
  - `AccountCargoPolicy`（`Allows`/`Tradable`/`SelfTest`，物品绑定纯策略）→ 新文件 `Persistence/AccountCargoPolicy.cs`；
  - Packets 成员（`AccountCargoItems13` C13 金库物品包、`ExpiryProjection`、`ApplyCraftAttributes`）→ 新文件 `Network/Packets.AccountCargo.cs`；
  - GameServer 处理器（C19 `HandleAccountCargoMoveAsync`、C307/C308 `HandleAccountCargoGoldAsync`）→ 并入 `Game/Systems/GameServer.AccountCargo.cs`（与 C305/C306/C64 同居一处）；
  - CharStore 成员（`AccountCargoSnapshot`/`AccountCargoVirtual`/`MoveAccountCargo`/`PlanAccountCargoMove`/`PlanAccountCargoGold`/`MoveAccountCargoGold`/`FinishAccountCargoPlan`/`CommitAccountCargoItems`/`CommitAccountCargoSnapshot`/`ReplaceCargoAttributes`/`CargoAttributes`/`CargoAttrKey`）→ 并入 `Persistence/CharStore.AccountCargoView.cs`（与第十三批迁入的金库容量/创建成员同处）。
  - 原文件归档为 `CharStoreArchive/CharStore.AccountCargoItems.cs.txt`；`legacy-postgres-baseline.json` 移除该条目、`AccountCargoView` 的 Npgsql 遗留行数更新为 17（原 7 + 并入 10）。
- `build_t0_catalog.py`：`hints` 增加 `AccountCargoView→AccountCargoItems`（保持动态键 B3/s9_account_cargo 归属），`DYNAMIC_KEY_OVERRIDES` 的 `personal_cargo_items` 键改挂 `CharStore.AccountCargoView.cs`；T0 目录全量重建（typed=486、dynamic=160 不变，金库键改记 AccountCargoView 行号）。
- 验证：Release 全量重建 0 警告 0 错误（两次）；`build_t0_catalog.py --check`、`mysql-b0-catalog-check` 通过；`audit_persistence.py` 与 `audit_opcodes.py` MISSING 0 通过；隔离 MySQL 套件结果见本批执行记录。

### 第十五批（2026-12-31）：Npgsql 遗留清理——253 行基线归零

- 背景：`PostgresUp` 全仓库从未置 true（仅初始化为 false），所有 `if (PostgresUp)` / PG try-catch / PG 专用辅助方法均为死代码；MySQL 为唯一权威存储，Npgsql 彻底摒弃。
- 清理 31 个文件共 253 行 Npgsql 登记：删除 `using Npgsql;` 与 `NpgsqlException` 异常过滤项；删除全部 PG 读写分支与仅 PG 使用的辅助方法（`PvfModuleCache` 的 pvf_cache_meta/pvf_module_cache 持久化层整体移除，仅保留进程内缓存与指纹日志；`CharStore.Drops` 只留 drops.json；`Guilds`/`GuildClient` 只留本地公会簿；`AdventureEconomy`/`Season`/`PcRoom`/`Epic`/`MythOptions`/`SpecialEntry`/`BladeSong`/`GuildClient` 等只留文件/视图分支）；`PvfModuleCache` 缓存 HTTP 化后改内存字典。
- `GuildClient.GuildMutate`、`Guilds.GuildAction`、`AccountCargoView` 的 `CommitAccountCargo*`/`ChangeAccountCargo` 等原「file+PG 双分支」改为单文件分支；`AccountFriends.FindAccountByAdventureName` 改查 `_file.AdventureGroups`；`AdventureGalleryRead/Save`、`BackfillPostgresMyths`、`ExpandRosterSlotPostgres` 等 PG 专用方法删除并清理调用点。
- `CharStore.GrowthBooster` 的 Get/Save 原本只写 PG（无 FileDb/MySQL 存储），清理后与 legacy 无库行为一致（空状态/返回 false），标记为 B6 账号字典待接入项。
- `DNFServer.csproj` 移除 `Npgsql` 包引用；`legacy-postgres-baseline.json` 清空为 `files:{}`；`audit_persistence.py` 允许空基线并要求实际扫描 0 行；T0 目录重建（typed=486/dynamic=160 不变）。
- 保留 `CharStore.PostgresUp` 属性恒 false 作为历史守卫条件（291 处 `if (PostgresUp) return …` 等），后续批次再批量清除。
- 验证：Release 全量重建 0 警告 0 错误；`audit_persistence.py`（Npgsql 0 行）、`audit_opcodes.py` MISSING 0；隔离 MySQL 套件 b0 10 / b1 11 / b2b3 9 / b4b6 8 全过；`build_t0_catalog.py --check`、`mysql-b0-catalog-check` 通过。

### 第十六批（2026-12-31）：B6 玩法奖励回执直写 + 选角回播

- 背景：玩法内奖励（翻牌/拾取/结算/故事卡/活动掉落等）仍把幂等键记在状态 JSON 字段 `dungeon_reward_receipts`；该字段随 `session_state` 写穿文档退出即删、结构化回彻不落，重选后回执丢失。`GrantRewardAsync`（`s9_character_reward_receipts`）此前只有选角引导 6404、教程金币与 3145 交付在用。
- **表键映射**（`MySqlB6Repository`）：旧状态键加 `dungeon-reward:` 前缀写入同一张 `s9_character_reward_receipts`（与 `GrantRewardAsync` 的奖励键隔离）；旧键 ≤80 字符且全为可打印 ASCII 时保留可读形式，超长或含非 ASCII 时改用 `dungeon-reward:sha256:<64hex>`（≤96 字符），原始旧键保存在 `payload_json.key`，payload 标记 `legacy=dungeon_reward_receipts`。`EnsureLegacyRewardReceiptAsync` 先查后插（重复提交幂等返回 false）；`LoadLegacyRewardReceiptKeysAsync` 按主键前缀范围只读 `dungeon-reward:%` 行还原旧键。
- **提交点直写**：`StorageSessionB6Direct.CommitB6Direct` 增加 `DiffLegacyRewardReceipts(before, after)` —— 对比提交前后 `dungeon_reward_receipts` 的新增键（该字段只追加不删除），与疲劳/决斗/计数器在同一个 UoW 内写入，协议应答前落库；重复提交（写穿重播/崩溃恢复）按幂等跳过。
- **选角回播**：`MySqlSessionSnapshot` 增加 `LegacyRewardReceipts`（`LoadSessionSnapshotAsync` 载入）；`CharStore.BeginMySqlSessionView` 在 `ApplyMySqlSessionDocuments`（崩溃恢复文档）之后调用 `MergeMySqlRewardReceipts` 把数据库回执键并回选中角色的 `dungeon_reward_receipts`（纯函数 `MergeMySqlRewardReceiptStateJson`，已存在为 no-op），即使恢复文档较旧也不丢回执。
- 状态字段 `dungeon_reward_receipts` 现阶段保留为视图投影（约 20 个玩法读点未逐个迁移）；其 MySQL 权威副本从本批起由 `s9_character_reward_receipts` 承担。
- 自测：`TestProgressAsync` 断言可读/摘要两种键形式、`EnsureLegacyRewardReceiptAsync` 写一次与重放幂等、`LoadLegacyRewardReceiptKeysAsync` 还原 3 个旧键（含超长与非 ASCII）；`TestSessionWriteThroughAsync` 断言 `CommitB6Direct` 直写 2 个回执、重复提交幂等、重选 `LegacyRewardReceipts` 回播、`MergeMySqlRewardReceiptStateJson` 合并与 no-op。
- 验证：Release 重建 0 警告 0 错误；隔离 MySQL 套件 b0 10 / b1 11 / b2b3 9 / b4b6 8 全过；`audit_persistence.py`（0 Npgsql 行）与 `audit_opcodes.py` MISSING 0 通过；T0 目录重建（typed=486/dynamic=160 不变）、`build_t0_catalog.py --check` 与 `mysql-b0-catalog-check` 通过；FreshRoot.dll 部署 `dist/DNF100CN/Server/Core/`。

### 第十七批（2026-12-31）：B6 首批协议回执读取脱离临时视图

- `MySqlB6Repository.ReadGameplayRewardReceiptsAsync` 按归属校验和 `(character_id, receipt_key)` 索引批量查指定键。沿用第十六批的可读键/摘要键编码，再以 payload 原键及表键做序号比较，不依赖选角 JSON 回播，也不把其它奖励命名空间当成玩法回执。
- MySQL 会话的团本翻牌结算确认、希洛克征战掉落是否重现、故事卡待寄校验改查 MySQL；非 MySQL 路径保持原语义。故事卡在进入旧拍卖锁前完成查询，并保留锁内角色快照复核。无新增 JSON 写入、数据库表或迁移脚本。
- 本批只切换读取，不能以查到旧镜像回执证明奖励资产与回执同事务。旧发奖仍可能经过临时视图，且 B3 与 B6 直写分属事务。剩余发布/去重、预留恢复与旧字段退场需按玩法迁到 MySQL 原生命令；故事卡邮件实际发送与领取仍属 B4 待迁范围。
- 隔离库新增覆盖批量边界、重键、缺失键、摘要键、大小写与角色/账号隔离。Release 0/0，隔离 MySQL 38/38；P0 文档检查发现前批 Npgsql 清理后遗留的源码行锚点越界，本批未修改该锚点。

### 第十八批（2026-12-31）：首条剧情材料拾取与回执同事务

- C43 的剧情普通掉落 `3051 ×1` 在 MySQL 会话走原生命令：现有背包规则只负责计算无副作用的落位，MySQL 在账户和角色锁下校验槽位、容量和原数量，把新栈或叠加与 B6 回执放入同一 fenced UoW。成功提交后才更新会话包视图，原 C43/N39/N14 包序不变；不新增 JSON 存储写点。
- 沿用原 `pickup:<ticks>:<drop>` 的表键，旧回执能阻止升级后补发。新回执记录材料与数量，只供类型化查验，不再回播进 `dungeon_reward_receipts`。回滚时不留下阻挡重试的回执。重选时仅为该材料涉及的背包槽以类型化库存校正旧恢复快照。
- 范围仅覆盖 `3051 ×1` 普通剧情拾取。其他掉落、装备、活动和团本发放仍未切换，旧全量状态视图和兼容回播尚不能删除。B4 邮箱未动。
- 隔离 MySQL 验证空位建栈、同实例叠加、重复拾取、满包和预期数量不符回滚、槽冲突后重试、旧回执防重，以及新连接读回和陈旧恢复视图校正。Release 0/0，隔离套件 38/38，T0 486/160（只刷新来源指纹），协议 `MISSING 0`。

### 第十九批（2026-12-31）：选角重建优先采用已迁域的 MySQL 状态

- N715 直接从会话的 B6 账号标志投影，不再从 FileDb 视图种子或排队补写。C143 scope=1 先提交，再更新类型化会话快照；数据库拒绝时不标记已看。文件模式的本地读写暂时保留。
- 角色恢复文档保留尚未迁移的内容，但 3145 的接取/完成/目标房间状态、教程完成、教程药水 38 凭据以 B2/相关文档为准。退出保存其他任务时，3145 的状态从数据库重读，不接受临时视图变更。其他成长、普通任务和资产的旧恢复路径尚未退场。
- 隔离库注入与真实教程/3145 状态冲突的 `session_state`，经重新选角验证已提交状态保留、无关片段仍恢复；C143 账号标志提交及重选回读不依赖旧缓存。Release 0/0、隔离 MySQL 38/38、T0 486/160、协议 `MISSING 0`。P0 仍受已有源码锚点越界影响。
