# MySQL B2/B3 第一批：角色成长状态与钱包资产契约

> **2026-12-31 更新**：会话实时写穿（write-through）与退出回彻（reconcile）已落地，此前暂停说明中列出的实机问题（金库开启/扩容、经验与 SP、背包和账号资产回退、冒险团每日弹窗、新手指引重复）已全部修复，见 §6 会话写穿。金库默认值改为分档规则（对齐 servers5a3 参考项目）：迁移 0005 的 `s9_account_assets.cargo_capacity` 默认值与 CHECK 已改为 `0`（未创建），**0005 校验和随之变化**——存量库需一次性执行 `ALTER TABLE s9_account_assets MODIFY COLUMN cargo_capacity SMALLINT UNSIGNED NOT NULL DEFAULT 0; DROP CHECK ck_s9_account_assets_capacity; ADD CONSTRAINT ck_s9_account_assets_capacity CHECK (cargo_capacity BETWEEN 0 AND 65535);` 并更新 `s9_schema_migrations` 第 5 行校验和（开发库已于 2026-12-31 修复）。

> 状态：2026-12-30 完成 B2/B3 第一批 MySQL 存储与创角事务接入；B2/B3 余项（宠物实例与账号仓库双向转移，迁移版本 6）及 B4–B6/选角退出回读见 [MySQLB4B6AndSelectFlowContract.md](MySQLB4B6AndSelectFlowContract.md)。本批为迁移版本 4、5（31 张实建表，真实 MySQL 8.4 自测 9/9）。后续迁移 6–9 将总数扩至 48 张表，并已接入 B2/B3 余项、B4–B6 与 MySQL op4 选角/退出；当前边界与 op135 仍拒绝的状态见 [MySQLB4B6AndSelectFlowContract.md](MySQLB4B6AndSelectFlowContract.md)。默认服务端模式仍是 `local-file`。总计划与字段依据见 [迁移计划](MySQLMigrationAndDualLauncherPlan.md) 与 [P0 对账](P0/README.md)。

## 1. 范围

本批冻结并实现“创角即具备、选角/进城可回读”的最小 B2/B3 状态：

- B2：角色经验/等级投影、位置、教程标记、技能列表与 SP 消耗、任务接受/完成有序列表、角色与账号版本化文档（如 `last_public_town`、`native_options`）。
- B3：账号钱包（`cera`、`happy_token`）、角色金币、角色容器阶段、账号资产（仓库容量/仓库金币）、角色/账号物品实例、账号材料（晶体/灵魂/固定材料）、账号皮肤与会员到期。
- 创角：`StorageRuntime.CreateCharacterAsync` 在同一个带租约的 UoW 内依次执行 B1 身份/名册/名字、B2 初始化、B3 初始化后提交；任何一步失败整笔回滚。
- 测试与命令：`mysql-b2-b3-migrate`、`mysql-b2-b3-validate`、`mysql-b2-b3-selftest`。

不在本批：op4/进入城镇与协议封包、选角后的属性/技能上限重算、任务奖励发放与 B4 邮件、B5 关系、B6 周期/疲劳/决斗履历、账号仓库物品转移、宠物实例与序列、C135 改名资格与消耗、装备扩充/打造/耐久细节、随机属性完整规则、GM 与性能/容量上限参数。`B2/B3` 尚未全量完成，不能视为本轮已开放游戏。

## 2. 迁移

- [0004_b2_character_state.sql](../../Server/DNFServer/Persistence/Storage/Migrations/0004_b2_character_state.sql)
  - `s9_character_growth`：`(character_id PK, exp BIGINT UNSIGNED, revision, updated_at_utc)`；角色 FK 级联删除。
  - `s9_character_state`：`character_id PK`，`schema_version`，`revision`，`town_id`/`area_id`（`INT UNSIGNED`），`pos_x`/`pos_y`，`tutorial_finished`，`sp_spent`，`updated_at_utc`。
  - `s9_character_skills`：`(character_id, skill_set, skill_id)` 主键，唯一 `(character_id, skill_set, slot_index)`，`skill_set ∈ {normal,duel}`，槽位 0–255。
  - `s9_character_quests`：`(character_id, quest_state, quest_id)` 主键，唯一 `(character_id, quest_state, position)`，`quest_state ∈ {accepted,completed}`。
  - `s9_character_documents` / `s9_account_documents`：`(owner, doc_key)` 主键，`format_version`、`body JSON`、独立 `revision`，保留未知键。
- [0005_b3_wallet_assets.sql](../../Server/DNFServer/Persistence/Storage/Migrations/0005_b3_wallet_assets.sql)
  - `s9_account_wallets`（`account_id,currency` 主键，余额上限 `INT MAX`）、`s9_character_wallets`（`character_id,currency` 主键，金币）。
  - `s9_character_containers`（三个扩容阶段，默认 `0/0/0`，个人仓库容量 `8+16×stage` 分档扩容）、`s9_account_assets`（仓库容量默认 `0`=未创建，需 C305 金币购买创建后按档扩容、仓库金币、修订）。
  - `s9_character_items` / `s9_account_items`：`instance_id` 来自 B0 `s9_sequences` 的 `b3.items/instance` 全局序列，唯一 `(owner, container, slot_index)`，`attributes JSON`、`quantity >= 1`、修订；角色物品 FK 级联删除，账号物品随账号级联。
  - `s9_account_materials`（`(account_id, material_kind, material_id)` 主键，`kind ∈ {cube,soul,fixed}`）、`s9_account_skins`、`s9_premium_contracts`。

已发布 0001–0003 未改动，迁移校验和与重放语义保持。`MySqlSchemaValidator` 当前要求 B0–B6 共 48 张表且为 InnoDB（本批时为 31 张），并核对列、键、外键和 CHECK；0001–0009 的结构指纹与校验规则见[运行契约](MySQLB4B6AndSelectFlowContract.md#2-仓储与不变量)。

## 3. 创角事务与默认值

在同一次创角 UoW 中（账号行锁定后）：

1. B1 `CreateCharacterAsync`：分配角色 ID 1–65535、插入 `s9_characters`（`level=1, revision=1`）、占用名字。
2. B2 `InitializeCharacterAsync`：`s9_character_growth.exp = TotalExpForLevel(level)`（1 级为 0，rev 1）；`s9_character_state` 初始 `38/0/1677/222`、教程 `false`、SP 0、rev 1；技能来自 `SkillBranches.Initial(grow_type, level, job)`（`normal` 集合）。
3. B3 `InitializeCharacterAssetsAsync`：
   - 账号资产不存在则创建 `cargo_capacity=0`（账号金库未创建）、`cargo_gold=0`；已有容量不升不降（扩容只走 C305/C306 购买流程）。
   - 账号 `cera` 余额低于 1,000,000 时补足到 1,000,000，高于则不扣；删除角色保留账号钱包与仓库容量。
   - 角色 `gold` 钱包 0；容器 `inventory=0, avatar=0, personal_cargo=0`（个人仓库初始 8 格，扩容券每级 +16，最高 264）。
   - 按现有静态职业表 `CharStore.NewCharacterEquipment(job, grow_type)` 写初始装备 `equipment` 槽 11–16；每个实例通过 B3 全局序列分配 `instance_id`。
4. 全部成功后提交；任何步骤异常回滚整笔，包括 B1 角色和名字占用。B3 的序列分配也随事务回滚不消耗。

## 4. 接口语义

- B2 `MySqlB2Repository`
  - `LoadCharacterStateAsync(factory, accountId, characterId)`：`RepeatableRead` 一致快照读取角色、成长、状态、技能、任务、文档；缺失成长/状态行报 `character_state_incomplete`；非本账号报 `character_not_found`。
  - `AddExperienceAsync(uow, accountId, characterId, expectedGrowthRevision, delta)`：锁账号 → 角色 → 成长；经验上限 `TotalExpForLevel(100)`；按阈值推导等级并只升不降，等级变化同时更新 `s9_characters.level/revision`；修订不符报 `growth_revision_conflict`。
  - `CorrectGrowthAsync(uow, accountId, characterId, minimumExp)`：只做选角校正所需的最低经验/等级提升，不降级、无变化不修订。
  - `SavePositionAsync`、`SetTutorialFinishedAsync`、`SetSkillsAsync`、`SetQuestsAsync`：状态修订 CAS（`state_revision_conflict`）；技能校验集合/槽位唯一与 SP；任务保持顺序、去重；禁用账号报 `account_disabled`。
  - `SaveDocumentAsync` / `SaveAccountDocumentAsync`：`docKey` 为 1–64 位 ASCII 标识，`formatVersion ≥ 1`，`body` 必须为 ≤1 MiB JSON 对象；`expectedRevision=0` 要求新建，否则严格匹配；未知键原样保存。
- B3 `MySqlB3Repository`
  - `LoadCharacterAssetsAsync` / `LoadAccountAssetsAsync`：`RepeatableRead` 读钱包、容器/资产、物品、材料、皮肤、会员；缺失初始化报 `character_assets_incomplete` / `account_assets_incomplete`。
  - `AdjustAccountWalletAsync` / `AdjustGoldAsync` / `AdjustAccountCargoGoldAsync`：锁账号（及角色/钱包/资产），校验修订与 `0..int.MaxValue`，不满足报 `wallet_balance_out_of_range` 或 `wallet_revision_conflict`；成功修订 +1。
  - `SetContainerStagesAsync`：阶段 0–64，缩容时若个人仓库仍有超出新容量的物品报 `container_occupied`。
  - `AddCharacterItemAsync` / `MoveCharacterItemAsync` / `RemoveCharacterItemAsync`：容器容量校验（装备 32 / 背包 256 / 装扮 256 / 个人仓库按阶段）、槽位唯一、物品实例修订 CAS、属性 JSON 对象 ≤64 KiB；跨角色/归属不符报 `character_not_found`/`item_not_found`。
  - `AddAccountItemAsync`：账号仓库槽位 `< cargo_capacity`，与角色物品共用实例序列但独立表与归属。
  - `AdjustAccountMaterialAsync`：晶体/灵魂/固定材料；负值不足报 `material_insufficient`，溢出报 `material_balance_out_of_range`。
  - `SetPremiumContractAsync` / `SetAccountSkinAsync`：UTC 到期或无到期；修订递增。
- 锁顺序：统一 **账号行 → 角色行 → B2/B3 聚合行 → 序列**；同一 UoW 内不跨账号。所有写方法必须在 B0 `MySqlWriterLease` 的 `MySqlUnitOfWork` 内调用，不自行提交或重试。异常统一使用 `MySqlDomainException.Code`，B1 `MySqlIdentityException` 继承该类型。

## 5. 验证与边界

- 构建：`dotnet build Server/DNFServer/DNFServer.csproj -c Release -v q --nologo -m:1 -p:UseSharedCompilation=false`，0 警告 0 错误。
- 真库自测：在隔离的 MySQL 8.4 临时实例设置 `DNF_MYSQL_TEST_CONNECTION` 与 `DNF_MYSQL_CONNECTION`，运行 `FreshRoot.exe mysql-b2-b3-selftest --root <隔离目录>`，自动创建随机 `s9a4_b2b3_selftest_*` 库、应用迁移 1–5、校验并重放，执行 9 项后删除随机库：
  1. 创角初始化与回读（B2 基线、初始技能、B3 金币/容器/初始装备/账号点卷与仓库下限）；
  2. 成长升级、100 级上限、等级投影与 CAS、校正不降级；
  3. 位置/教程/技能/任务/文档与未知键保留、账号文档；
  4. 回滚不可见、跨账号拒绝、失败初始化整笔回滚、禁用账号拒绝；
  5. 点卷只补到下限、不降级高余额/248 容量、删建保留账号资产；
  6. 金币/仓库金币守恒、越界与修订冲突；
  7. 物品增移删/槽位冲突/归属外键/属性、账号仓库物品、材料、皮肤与会员；
  8. 删角级联清理 B2/B3 角色行并保留账号资产；
  9. 真实 `StorageRuntime` 显式 MySQL 创角全初始化和失败回滚。
- 回归：`mysql-b0-selftest` 9/9（迁移计数 5）、`mysql-b1-selftest` 11/11；`audit_persistence.py`、`build_t0_catalog.py --check`、`audit_p0.py`、`audit_opcodes.py`（`MISSING 0`）通过；2026-12-30 在临时 MySQL 8.4.13.1 实例（端口 33409，测试后已停止并清理目录）实际执行。
- 未验证/未开放：真实游戏客户端与 op4/C135；技能成长上限与属性合法性的完整业务规则；账号仓库物品转移；宠物实例/编号；商城/任务奖励与 B4–B7；旧 `local-file` 与 Npgsql 路径仍为默认/保留，未做退场。后续需继续 B2/B3 余项与 B4/B5/B6 选角依赖，再评估开放 op4。

## 6. 会话写穿与退出回彻（2026-12-31）

选角后的玩法处理器仍然同步改动 CharStore 内存视图，但所有需要持久化的数据现在都实时落 MySQL，不再依赖 `store.json`/FileDb 临时视图做最终存储：

- **写穿泵**（`StorageSessionState.cs`，挂在 `StorageRuntime` 上）：
  - `CommitCharacterState` 每次提交视图状态后调用 `EnqueueSessionState`，由后台泵以最新胜出方式写入 `s9_character_documents` 的 `session_state` 文档（`{"level":N,"state":{…}}`，1 秒合并延迟）。崩溃恢复：选角时 `LoadSessionStateAsync` 读回该文档并覆盖视图行。
  - 账号级数据同样写穿为 `s9_account_documents`：`adventure_ledger`（冒险团台账，含 `LastReward`——修复每日金币弹窗重复）、`adventure_profile`、`account_cubes`（共享晶块）；账号教程/引导标志（op143 scope=1）写 `s9_account_tutorial_flags`，选角时回播——修复新手指引重复。
  - 退出/回名册/断线时 `FlushSessionWritesAsync` 同步冲刷队列，再执行**回彻**（`StorageSessionReconcile.cs`）：单个围栏 UoW 内把最终视图镜像到结构化域（成长经验/等级只升不降、技能+SP、任务、金币/点卷、装备/背包/装扮/个人仓库 `SyncCharacterContainerAsync` 按 `(slot,itemId)` 匹配保留实例属性、容器阶段、疲劳/决斗），最后**删除 `session_state` 文档**（临时视图数据及时清理）。`MarkSessionEnded`/`MarkSessionResumed` 防止泵在回彻删除后复活陈旧文档。
  - **B3 账号金库（`account_cargo`）**：视图中的账号金库（容量/仓库金币/物品/属性）在 `ChangeAccountCargo`、`CommitAccountCargoSnapshot`、`CommitAccountCargoItems` 成功提交后写穿 `s9_account_documents` 的 `account_cargo` 账号文档；退出回彻调用 `SyncAccountCargoAsync` 写入 `s9_account_assets.cargo_capacity/cargo_gold` 与 `s9_account_items`（保留实例并回写属性），崩溃恢复时该文档优先于结构化行覆盖视图金库（2026-12-31 补；此前容量/金币/物品未随退出回彻，属遗漏）。
  - **B3 直写（2026-12-31 四批）**：`StorageSessionB3Direct.cs` 在 `CommitCharacterState` 提交点比对金币、装备/背包/装扮/个人仓库物品与三个扩容阶段，同一 UoW 内写 `s9_character_wallets`（`AdjustGoldAsync` 补差额）、`s9_character_containers`（`SetContainerStagesAsync`）、`s9_character_items`（`SyncCharacterContainerAsync`），提交返回前落库；`EnqueueAccountCargoDocument` 三处提交点同步调 `SyncAccountCargoAsync` 直写账号金库。账号材料（分享小晶块/灵魂）映射为 `s9_account_materials`：`3033–3037/3262`→`cube`、`10100115/10100116/10099773–75/10158124`→`soul`，`AccountCubes` 余额变化即 `SetAccountMaterialAsync` 直写，选角由 `accountAssets.Materials` 回播。失败只记 DIAG，写穿泵与退出回彻继续兜底。
  - **账号金库开启（C305）直写命令（2026-12-31 五批）**：`StorageRuntime.CreateAccountCargoAsync` 在单 UoW 内校验等级 ≥60、容量为 0、金币 ≥100000，扣 10 万金币并 `SyncAccountCargoAsync(capacity=1)`，提交后处理器才应答，再同步视图缓存。`CommitB3Direct` 同时补齐账号点券 `cera` 直写。
  - 边界：`SyncCharacterContainerAsync` 只对**新插入**行写入 NULL 属性（已匹配行保留原实例与属性）；冒险团台账/档案、晶块余额、教程标志以写穿文档/标志行为准。
- **选角恢复行一致性**：`BeginMySqlSessionView` 现在返回**文档恢复后**的选中行（`ApplyMySqlSessionDocuments` 替换 `_file.Characters` 行时同步更新返回值），保证 `session.Selected` 与视图文件严格一致，否则 `CommitCharacterState` 的精确 StateJson CAS 会拒绝提交（此 bug 已由 3145 入门任务 burst 自测捕获并修复）。
- **写穿信号量移除**：泵唤醒只用 `Monitor.Wait/PulseAll`；原 `SemaphoreSlim(0,1)` 在多次入队时会抛 `SemaphoreFullException`（自测捕获），已删除。
- 自测：`mysql-b4-b6-selftest` 扩至 8 项，新增 `session-write-through-reconcile-and-reselect`（入队→冲刷→崩溃恢复读回→回彻→文档删除→全新 runtime 重选角逐域断言等级/经验/金币/物品/扩容阶段/SP/疲劳/决斗，并覆盖账号金库 `account_cargo` 文档写穿与 `SyncAccountCargoAsync` 回彻的容量/仓库金币/物品/属性）。隔离套件 b0 10/10、b1 11/11、b2b3 9/9、b4b6 8/8；静态门禁 `audit_persistence.py`、`audit_opcodes.py`（MISSING 0）通过。
