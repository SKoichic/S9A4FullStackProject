# MySQL B1 账号、角色与身份：存储批实现契约

> 状态：2026-12-29 完成 B1 的独立 MySQL 存储批（迁移版本 3、身份与名册仓储、真实 MySQL 自测）；2026-12-30 完成 B1 运行期接入：显式 `Storage` 配置、写者租约生命周期、本地账号注册/登录、单人 profile、`storage-*` 与 `run`/`start`/`stop` 生命周期，以及显式 MySQL 模式下的登录报告、名册读取、角色名可用性检查、创建/删除角色和名册排序处理器。默认模式仍是 `local-file`；进入游戏、改名、玩法存档（B2–B8）、云断言/T7、GM 业务操作和启动器尚未全量迁移，不能把 B1 完成理解为全量数据库迁移完成。B0 的通用基础与 T0/G0 契约见 [B0 实现契约](MySQLB0ImplementationContract.md) 和 [分批计划](MySQLMigrationAndDualLauncherPlan.md)。

## 1. 范围与边界

本批负责 B1 中可独立冻结的身份和名册持久状态：

- 本地账号凭据、账号启停、修订号；
- 云身份 `(provider, subject) → account_id` 映射及一次性预配、显式绑定；
- 账号封禁、撤销、到期判定和登录决策；
- 角色槽位容量、角色基础身份、规范化名字唯一与历史名保留、名册普通/收藏排序。

本批**不负责**角色玩法数据（等级经验、技能、任务、物品等，属于 B2–B7）、外部云身份断言验证与会话签发（属于云后端 T7）、启动器初始化/监听/控制、旧 `CharStore` 业务路径和本机/PG 文件写入退场。云后端完成断言验证后，才可把可信 `provider`/`subject` 交给本批的预配、绑定和登录查询接口；本批不解析或验证客户端令牌/断言。当前显式 MySQL 模式已为本机认证与单人 profile、游戏会话的登录报告、名册读取、角色名检查、创建/删除角色和名册排序接入本批仓储；进入游戏、改名、玩法数据和其他操作显式失败或按既有只读/状态规则处理，不静默落回旧存储。

## 2. 代码与迁移

入口见 [Program.cs](../../Server/DNFServer/Application/Program.cs)：`mysql-b1-migrate`、`mysql-b1-validate`、`mysql-b1-selftest`，以及运行期命令 `storage-migrate`、`storage-validate`、`storage-status`、`run`/`start`/`stop` 和 MySQL 模式的 `create-account`。

| 组件 | 文件 | 说明 |
| --- | --- | --- |
| 迁移 3 | [0003_b1_identity_roster.sql](../../Server/DNFServer/Persistence/Storage/Migrations/0003_b1_identity_roster.sql) | 创建 9 张 B1 表；嵌入程序集并由 `MySqlMigrationCatalog` 登记 |
| 身份仓储 | [StorageIdentity.cs](../../Server/DNFServer/Persistence/Storage/StorageIdentity.cs) | `MySqlIdentityRules`、`MySqlIdentityRepository` 及账号/身份/封禁/登录结果记录 |
| 名册仓储 | [StorageRoster.cs](../../Server/DNFServer/Persistence/Storage/StorageRoster.cs) | `MySqlRosterRepository` 及角色、名册快照、排序和历史名记录 |
| 命令与自测 | [StorageB1Commands.cs](../../Server/DNFServer/Persistence/Storage/StorageB1Commands.cs) | 迁移/校验入口和 11 项真实 MySQL 自测；第 10 项走显式 `StorageRuntime`，第 11 项验证运行期名册、旧存储隔离及失败关闭 |
| 集成 | [StorageExceptions.cs](../../Server/DNFServer/Persistence/Storage/StorageExceptions.cs)、[StorageMigrations.cs](../../Server/DNFServer/Persistence/Storage/StorageMigrations.cs)、[StorageB0Commands.cs](../../Server/DNFServer/Persistence/Storage/StorageB0Commands.cs) | 新增 `MySqlIdentityException(code, message, inner)`；迁移目录加入版本 3，校验要求 B0+B1 共 16 张表；B0 回归测试的迁移计数更新为 3 |
| 运行期接缝与处理器 | [AppConfig.cs](../../Server/DNFServer/Application/AppConfig.cs)、[StorageRuntime.cs](../../Server/DNFServer/Persistence/Storage/StorageRuntime.cs)、[StorageRuntimeRoster.cs](../../Server/DNFServer/Persistence/Storage/StorageRuntimeRoster.cs)、[AuthHttpHost.cs](../../Server/DNFServer/Application/AuthHttpHost.cs)、[GameServer.MySql.cs](../../Server/DNFServer/Game/Systems/GameServer.MySql.cs)、[Packets.MySql.cs](../../Server/DNFServer/Network/Packets.MySql.cs)、[Program.cs](../../Server/DNFServer/Application/Program.cs) | 显式 `Storage.Mode=mysql` 下：本地注册/登录、solo profile、登录报告、名册读取、角色名可用性、创建/删除角色、排序包走 MySQL 仓储，名册封包由 `Packets.MySql.cs` 适配；`run` 持租约、heartbeat 失效即拒绝业务入口并记录诊断，退出释放；`start`/`stop` 沿用本机 pid/ready/stop.request 握手 |
| 旧初始化归档 | [CharStoreArchive](../../Server/DNFServer/Persistence/CharStoreArchive/README.md) | 从活动 `CharStore` 移出已无调用方的旧 PostgreSQL `SchemaSql`/`InitializeDb()`/`ValidateDb()` 原文；只作历史资料，不参与编译或运行 |

已冻结迁移：版本 1 `b0_foundation`（6 张基础表）、版本 2 `b0_object_revisions`（1 张修订表）、版本 3 `b1_identity_roster`（9 张表）；B2/B3 后续新增版本 4/5 后当前共 31 张表（B1 自身仍为 16 张）。不得修改已提交迁移的 SQL 来“修补”结构；后续只能新增迁移。当前结构校验覆盖迁移名称/校验和、表存在性和 InnoDB 引擎；未逐列/逐索引比对人工漂移，B1 的约束由迁移 SQL 和真实 MySQL 自测验证。

## 3. 表与约束

- `s9_accounts`：`account_id` 主键（1–190 字符、无空白/控制字符、二进制大小写敏感）；`password_hash` 可为空以支持仅云身份账号；`status` 仅 `active`/`disabled`；`revision >= 1`。本地账号创建同时创建默认 `s9_account_roster`。
- `s9_cloud_identities`：`(provider, subject)` 主键，一个账号可有多个 provider 身份；`account_id` 外键 `ON DELETE RESTRICT`；`provider` 为 1–32 小写 ASCII 字母，`subject` 为 1–190 无控制字符。
- `s9_account_bans`：`ban_id` 自增，`reason` 非空（最大 255）、`source` 非空（最大 64），`expires_at_utc` 为空表示永久；撤销时间只允许不早于开始时间；有效封禁查询使用 `revoked_at_utc IS NULL AND (expires_at_utc IS NULL OR expires_at_utc > UTC_TIMESTAMP(6))`。
- `s9_account_roster`：每账号一行，默认 `base_slots=50`、`extra_slots=0`、`revision=1`。规则层要求基础槽位 1–50、额外槽位 0–68 且基础+额外不超过 100；SQL CHECK 同时约束 `extra_slots <= 68`、总数 `<= 100`，容量为两者之和。
- `s9_characters`：全局角色 ID 1–65535（通过 B0 稳定序列 `character`/`id` 分配，耗尽映射为 `character_id_exhausted`），`(account_id, slot_index)` 唯一、槽位 0–99、等级 `>= 1`、修订 `>= 1`；角色基础身份仅保存 `name/job/grow_type/level`，高级资料留给后续批次；职业分支经 `ModCareers.Available(job, grow_type & 15)` 校验。
- `s9_character_names`：名字注册唯一权威，使用规范化键 `uppercase(name)` 的 UTF-8 字节十六进制小写串。`active` 行必须绑定角色且无到期时间；`reserved` 行必须无角色且有到期时间。`character_id` 外键 `ON DELETE CASCADE` 使角色删除时自动释放其活跃名，历史保留行不级联删除。同一角色只允许一个活跃名（唯一索引）。
- `s9_former_character_names`：只追加的重命名历史（保留原名、角色/账号、保留起止时间）；`character_id` 不设外键，以便角色删除后历史仍可追溯。`expires_at_utc` 是历史快照，真实占用状态只读取 `s9_character_names`。
- `s9_roster_orders` 与 `s9_roster_order_items`：每账号一个排序头（`revision` 可从 0 开始表示尚未保存，保存后从 1 起递增）；`list_type` 仅 `ordinary`（位置从 0 起）或 `favorite`（位置从 1 起、不超过当前容量）；同账号每个角色只能出现在任意一种列表一次，排序必须恰好覆盖全部存活角色（普通列表加收藏列表），且每个可见名册条目使用所有名册/名称约束。删除角色会移除其排序项并把已有排序头修订加 1；没有排序头的账号删除角色不创建排序行。

## 4. 身份操作语义

- 密码仅以格式 `pbkdf2-sha256$100000$<salt-base64>$<hash-base64>` 保存（PBKDF2-SHA256、16 字节随机盐、32 字节摘要），比较使用定时安全比较；明文不落库。修改密码和启停账号递增 `revision`。错误密码与不存在账号都返回 `invalid_credentials`，不泄漏账号存在性；凭据损坏不抛到认证接口外。
- `CreateLocalAccountAsync(uow, accountId, password, baseSlots=50)` 在调用方 UoW 内创建账号、密码散列和空名册；重复账号返回 `account_exists`。所有写方法要求已有有效世界写租约的 `MySqlUnitOfWork`，本仓储不自行提交。
- `ProvisionCloudAccountAsync(uow, provider, subject, accountId, baseSlots=50)`：不存在身份时要求账号不存在并原子创建账号（无密码）与身份；相同身份再次预配且归属相同账号时幂等返回 `Created=false`；身份属于其他账号返回 `cloud_identity_in_use`；同名账号已存在但未绑定该身份返回 `account_unlinked`，必须显式绑定。
- `LinkCloudIdentityAsync(uow, accountId, provider, subject)` 要求账号存在；已绑定同账号幂等返回，绑定其他账号返回 `cloud_identity_in_use`。调用方必须验证当前登录会话拥有该目标账号。
- 封禁：`BanAccountAsync(uow, accountId, reason, source, duration?)` 允许临时或永久封禁，时间为 UTC；`RevokeBanAsync` 仅撤销仍有效且未撤销的本账号封禁并返回是否命中；`GetActiveBanAsync` 与 `FindBanAsync` 为独立连接读取。
- 登录查询：`VerifyLocalLoginAsync(factory, accountId, password)` 与 `VerifyCloudLoginAsync(factory, provider, subject)` 返回 `MySqlLoginDecision(Allowed, Code, Account, Identity, ActiveBan)`；依次判断凭据/映射、账号存在、启用状态、有效封禁。仅返回领域决策，不建立会话、不发令牌、不替代云断言验证或运行期限流。
- 运行期入口：`StorageRuntime.OpenAsync(cfg)` 先校验 schema 并获取 `WriterScope` 租约；`RegisterLocalAsync`、`LoginLocalAsync`、`VerifyLocalProfileAsync(account, proof, create)` 以及名册仓储入口受控访问本批数据。`AuthHttpHost` 仅在显式 `Storage.Mode=mysql` 且 runtime 可用时调用 MySQL 注册/登录；`GmPipeHost` 的 solo profile 也只在 MySQL 模式调用仓储。`GameServer` 在显式 MySQL 模式下创建不加载本地 `state/store.json` 的会话路径，对 op1/3/5/6/8/585/684/295 走 B1 仓储；op4（进入游戏）、op135（改名）及未登记的玩法写操作显式返回失败并记录 `DIAG mysql-*-unavailable`，不写旧 JSON/PG。旧 `local-file` 路径保持默认，不在查询失败后静默回退。

## 5. 名册与名字语义

- `LoadRosterSnapshotAsync(factory, accountId)` 使用独立 `RepeatableRead` 只读事务取账号、名册、角色、排序的一致快照；不存在账号/名册返回 `account_not_found`/`roster_not_found`。`DisplayCharacters` 排序规则为：已保存排序时先按 `ordinary` 位置，再按收藏位置/未收藏槽位顺序补齐；没有排序时按槽位；排序只引用存活角色。
- `SetRosterExtraSlotsAsync(uow, accountId, extraSlots, expectedRevision)` 要求账号启用且名册修订匹配（否则 `roster_revision_conflict`），容量规则见上，成功后修订 +1。
- `CreateCharacterAsync(uow, accountId, name, job, slotIndex, growType=0)` 要求账号启用、槽位小于容量且未占用（`slot_unavailable`/`slot_occupied`）、名字 GB18030 长度 1–12 字节、非空/控制字符并往返一致；名字比较不区分大小写但保留原始显示名，冲突返回 `name_taken`。分配角色 ID、插入角色、占用名字在同一 UoW 内完成。
- `RenameCharacterIdentityAsync(uow, accountId, characterId, expectedOldName, newName, eligible)` 仅在调用方明确证明可改名（`eligible=true`）时执行；旧名必须匹配、新名未被占用，旧名转 `reserved` 180 天并写历史表，新名转 `active`，角色名字与修订 +1。取消/非法资格由调用方把关，不能把 `eligible` 当作角色等级等业务规则的替代。角色属于其他账号返回 `character_not_found`。
- `DeleteCharacterIdentityAsync(uow, accountId, characterId)` 要求账号启用且在 UoW 内锁定账号；角色不存在或不属于该账号返回 `false`；删除角色并释放其活跃名，清理排序项和递增已有排序头修订，保留历史名记录。`SetRosterOrderAsync` 校验修订、覆盖全部角色、列表互斥和位置范围，成功后插入/递增排序头并整体重建排序项。
- `CreateCharacterAsync`/`DeleteCharacterIdentityAsync`/`SetRosterExtraSlotsAsync`/`SetRosterOrderAsync` 均要求账号 `active`，禁用账号名册变更返回 `account_disabled`。只读查询和登录决策允许读取禁用/封禁信息。

## 6. 事务、并发与锁顺序

仓储写方法不自行打开连接或提交，必须在 B0 的 `MySqlWriterLease` 对应 `MySqlUnitOfWork` 内调用；身份/名册写入与回执、发件箱或调用方业务变化共用同一事务。锁顺序保持：**账号行 → 名册/排序头 → 角色/排序项/名字注册 → 历史插入**（创建和改名在账号锁后锁定名册/角色与名字键；并发创建互斥名、并发改名同一角色、并发排序通过行锁/修订 CAS 只允许一个成功）。`LoadRosterSnapshotAsync` 为独立只读事务，不参与调用方 UoW，不要用它的事务快照去做后续写判断。

失败时整个 UoW 由调用方回滚（死锁 1213 可安全重试整个幂等入口；结果未知按 B0 契约处理）。本批不自动续租、不自动重试、不调度封禁到期任务；到期由查询时 UTC 判断，历史清理/封禁归档策略留给后续运维批次。唯一例外是自测内的显式重试/断言，不进入运行路径。

## 7. 验证与交接

- 构建：`dotnet build Server/DNFServer/DNFServer.csproj -c Release -v q --nologo -m:1 -p:UseSharedCompilation=false`，要求 0 警告 0 错误。
- 真库自测：须在隔离的 MySQL 8.4 测试实例同时设置 `DNF_MYSQL_CONNECTION` 与 `DNF_MYSQL_TEST_CONNECTION`，运行 `FreshRoot.exe mysql-b1-selftest --root <隔离目录>`；自动创建随机 `s9a4_b1_selftest_*` 库、应用迁移 1–3、校验并重放，执行 11 项自测后删除随机库。不得指向生产库。2026-12-30 使用本地便携 MySQL 8.4.13.1 的全新临时实例通过 11/11：前 10 项覆盖身份规则与密码格式、本地认证、云身份预配绑定、封禁生命周期、名册容量 CAS、角色创建约束、改名保留、排序显示删除、并发名字与排序 CAS、显式 runtime 租约互斥与认证/profile/fencing；第 11 项 `runtime-roster-and-legacy-isolation` 覆盖运行期名册/排序/删除/隔离边界。另以 `storage-migrate`、`storage-validate`、`storage-status`、`create-account` 及真实 `start`/`run`/`stop` 烟雾验证进程生命周期和本地账号认证，测试实例、临时库和目录已关闭并清理。
- B0 回归：`mysql-b0-selftest` 期望迁移数保持 3，2026-12-30 全新临时实例通过 9/9；`mysql-b0-catalog-check`、`python Tools/StorageAudit/build_t0_catalog.py --check`、`python Tools/StorageAudit/audit_persistence.py` 通过（32 个生产文件/100 个唯一行/106 次写入登记，34 个 Npgsql 文件/266 行仍登记为后续批次；T0 `typed=486 dynamic=160`）。后续新增持久写点/表时必须更新 T0 目录与边界账本；B1 的 9 张表已由迁移 3 实建。
- 当前边界：已归档旧 PG 初始化并从活动 `CharStore` 删除，但没有删除 Npgsql 驱动或其余 JSON/文件业务路径；显式 MySQL 模式已接入认证、solo profile、运行期 `run`/`start`/`stop` 配置继承/租约释放以及 B1 名册处理器，但进入游戏、改名、玩法与社交/交易等业务存档（B2–B8）、GM 业务操作、启动器和云断言/T7 尚未接入。旧 `local-file` 是默认且仍可运行；新库模式没有静默回退，未登记的写操作显式失败。B1 完成只针对本契约冻结的账号/角色/身份范围，不能声明全量数据库迁移完成。

## 8. 运行期接缝与显式模式

- 配置：`config.json` 的 `Storage` 段必须显式写入 `Mode="mysql"`、`Host`、`Port`、`Database`、`Username`、`Password`（可为空）、`WriterScope`、`LeaseSeconds`。不把旧的 `Database` 配置解释为 MySQL，也不提交实际密码；默认缺省为 `Mode="local-file"`。
- 启动：`run` 在创建 `CharStore` 前调用 `StorageRuntime.OpenAsync`；租约失联通过后台 heartbeat 标记并拒绝新的 MySQL 认证/profile 入口，`finally` 中释放租约和清理 `pid`/`ready`。`start` 仍启动本地子进程并继承环境/配置，`stop` 仍通过既有本机 `pid`/`stop.request` 受控握手，不引入跨主机控制或隐式 DB 关停。
- 命令：`storage-migrate` 只对显式 MySQL 执行版本化迁移并校验；`storage-validate` 校验 schema；`storage-status` 输出 `backend/connected/schemaValid/writerScope`。旧 `initialize-db`/`validate-db` 在显式 MySQL 配置下复用这些 MySQL 实现，不触碰旧 PG 初始化。
- 游戏会话：显式 MySQL 模式下 `GameServer` 的登录握手、op585 登录报告、op8 名册/JT/items 封包、op684 名字可用性、op5 创建、op6 删除、op295 排序都经 `StorageRuntime`/名册仓储并在同一租约下执行；op4 进入游戏和 op135 改名显式返回失败，其他 op 记录 `DIAG mysql-operation-unavailable` 并按需返回失败。客户端完整进入游戏与 B2–B8 业务不在此范围。
- 验收边界：真库自测、CLI/真实进程与认证烟雾通过只证明 B1 仓储、显式模式、基础生命周期和已登记的名册处理器；不能证明资源/PVF、完整客户端进入游戏链路、B2–B8 玩法存档、云断言/T7、GM 业务操作或启动器已经迁完。
