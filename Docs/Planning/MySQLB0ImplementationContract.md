# MySQL B0 存储基础与骨架：实现契约与交接说明

> 状态：B0 的基础与骨架、T0 全量静态叶字段与参考目标映射、G0 来源决策和全新空库干跑均已于 2026-12-29 实现并验证，现按负责人指令暂停于 B1 之前。本文冻结可供后续批次复用的接口和边界；B1–B8 业务表、运行期 MySQL 接管和全量切换尚未开始。当前验收目标是全新服务端，正式历史数据导入不属于本次 B0 范围；若未来需要承接旧生产数据，应单独立项。T0/G0 与干跑的详细契约见 [B0-T0-G0 契约](B0-T0-G0-MappingAndDryRun.md)。作者不得以本文替代计划。

## 1. 本次交付范围

已交付独立于现有 `CharStore` / `FileDb` 的 MySQL 8.4 基础层，位于 [Persistence/Storage](../../Server/DNFServer/Persistence/Storage/)：

- 连接与版本约束、只连接已有数据库的连接工厂；
- 内嵌 SQL 迁移目录、顺序执行、校验和防漂移、重复执行无操作、迁移历史；
- InnoDB 单写租约、递增 fencing token、事务内租约资格检查、续租与释放；
- 显式 `MySqlUnitOfWork`（`READ COMMITTED`），事务内命令、提交、回滚、结果未知分类；
- 事务内对象修订 CAS（`s9_object_revisions`）；
- 事务内稳定序列、幂等回执与幂等执行器；
- 事务内发件箱入队、租约领取、确认/失败；持久任务入队、领取、完成/失败；
- B0 结构校验、CLI 入口与 9 项真实 MySQL 自测；
- 服务端字段与代码边界盘点：34 个 `FileDb` 根字段、32 个生产文件中的 106 次直接文件调用、34 个仍引用 Npgsql 的文件/266 行 API，以及可重复运行的静态门禁（覆盖同步和 Task 异步文件写，B0 的 T0/干跑显式导出登记为 `diagnostic-artifact`，B1 自测临时目录登记为 `embedded-test`）。
- T0 全量静态叶字段目录：34 个根字段对应的 486 个类型化叶字段、160 个动态 JSON 键（204 个源码位置）与 5 条参考到目标决策；程序集内嵌副本和结构/来源门禁。
- G0 来源决策账本：开发组共享项目确认、外部 MySQL/依赖/游戏资源边界；以及 `mysql-b0-dryrun` 全新空库端到端干跑。

**不在本次范围**：接入 `run`/`stop`/`initialize-db`、替换 `CharStore`、业务表与正式历史数据导入、启动器或云登录器代码、删除 Npgsql/JSON 分支。负责人已明确 B0 面向全新服务端，不导入正式旧数据；真实历史导入不属于本次 B0 验收。现有游戏入口继续使用原有存储，MySQL 目前不是运行期权威库。本次未移动或修改任何登录器。

## 2. 代码与 schema 清单

入口在 [Program.cs](../../Server/DNFServer/Application/Program.cs) 的 `mysql-b0-migrate`、`mysql-b0-validate`、`mysql-b0-selftest`、`mysql-b0-t0-export`、`mysql-b0-catalog-check`、`mysql-b0-dryrun`。新文件全部使用 `internal`，不会自动接入尚未迁移的业务路径，也不写静默默认回退。

| 组件 | 文件 | 关键接口 |
| --- | --- | --- |
| 连接 | [StorageConnectionFactory.cs](../../Server/DNFServer/Persistence/Storage/StorageConnectionFactory.cs) | `Create(string)`、`OpenAsync()`、`MySqlServerVersion.RequireAsync` |
| 异常 | [StorageExceptions.cs](../../Server/DNFServer/Persistence/Storage/StorageExceptions.cs) | 兼容/迁移/结构/租约/幂等/序列异常和 `MySqlCommitException` |
| 校验 | [StorageValidation.cs](../../Server/DNFServer/Persistence/Storage/StorageValidation.cs) | 作用域、ASCII token、UTF-8 键、SHA-256 指纹、延迟与截断 |
| 迁移 | [StorageMigrations.cs](../../Server/DNFServer/Persistence/Storage/StorageMigrations.cs) | `MySqlMigrationCatalog.LoadDefault()`、`MySqlMigrationRunner.MigrateAsync()`、`MySqlSchemaValidator.ValidateAsync()` |
| 事务 | [StorageUnitOfWork.cs](../../Server/DNFServer/Persistence/Storage/StorageUnitOfWork.cs) | `CreateCommand`、`ExecuteAsync`、`CommitAsync`、`RollbackAsync`、`State` |
| 租约 | [StorageWriterLease.cs](../../Server/DNFServer/Persistence/Storage/StorageWriterLease.cs) | `AcquireAsync`、`RenewAsync`、`ReleaseAsync`、`Fence`、`IsLost` |
| 修订 | [StorageObjectRevisions.cs](../../Server/DNFServer/Persistence/Storage/StorageObjectRevisions.cs) | `GetAsync`、`CompareAndSwapAsync` |
| 序列 | [StorageSequences.cs](../../Server/DNFServer/Persistence/Storage/StorageSequences.cs) | `AllocateOneAsync`、`AllocateRangeAsync` |
| 回执 | [StorageIdempotency.cs](../../Server/DNFServer/Persistence/Storage/StorageIdempotency.cs) | `MySqlReceiptStore.FindAsync` / `InsertAsync`、`MySqlIdempotentExecutor.ExecuteAsync<T>` |
| 发件箱 | [StorageOutbox.cs](../../Server/DNFServer/Persistence/Storage/StorageOutbox.cs) | `EnqueueAsync`、`ClaimAsync`、`AckAsync`、`FailAsync` |
| 任务 | [StorageJobs.cs](../../Server/DNFServer/Persistence/Storage/StorageJobs.cs) | `EnqueueAsync`、`ClaimAsync`、`CompleteAsync`、`FailAsync` |
| 自测与目录导出 | [StorageB0Commands.cs](../../Server/DNFServer/Persistence/Storage/StorageB0Commands.cs) | `mysql-b0-migrate`/`validate`/`selftest`、反射叶字段导出和 9 项集成自测 |
| T0/G0 门禁 | [StorageT0Catalog.cs](../../Server/DNFServer/Persistence/Storage/StorageT0Catalog.cs)、[StorageB0Commands.cs](../../Server/DNFServer/Persistence/Storage/StorageB0Commands.cs) | 校验内嵌 [T0 目录](../../Tools/StorageAudit/t0-persistence-catalog.json) 与 [G0 账本](../../Tools/StorageAudit/g0-source-ledger.json)；`mysql-b0-t0-export` 经 `MySqlB0Commands` 导出运行时可见叶字段 |
| 全新空库干跑 | [StorageB0DryRun.cs](../../Server/DNFServer/Persistence/Storage/StorageB0DryRun.cs) | `mysql-b0-dryrun --report <path>`；只使用测试管理员连接和随机临时库 |
| 边界门禁 | [audit_persistence.py](../../Tools/StorageAudit/audit_persistence.py) 与 [README](../../Tools/StorageAudit/README.md) | 校验 [字段与写入账本](../../Tools/StorageAudit/file-db-fields.json)、[生产文件写点](../../Tools/StorageAudit/persistence-write-baseline.json)、[旧 PG 边界](../../Tools/StorageAudit/legacy-postgres-baseline.json)；人工阅读见 [B0 字段与代码边界清单](B0-PersistenceBoundaryInventory.md) |

已内嵌迁移：

1. `0001_b0_foundation.sql`（版本 1，名称 `b0_foundation`）：`s9_schema_migrations`、`s9_writer_leases`、`s9_sequences`、`s9_receipts`、`s9_outbox_messages`、`s9_jobs`。
2. `0002_b0_object_revisions.sql`（版本 2，名称 `b0_object_revisions`）：`s9_object_revisions`。

两张迁移现在共 7 张表。`DNFServer.csproj` 用 `LogicalName="FreshRoot.MySqlMigrations.%(Filename)%(Extension)"` 内嵌这两个 SQL。已应用迁移的 SQL 内容、名称或校验和发生变化会被校验拒绝；后续不得编辑 0001/0002 来“修补”业务结构，应新增递增版本并同步更新 `MySqlMigrationCatalog` 与 `RequiredB0Tables`（若增加基础表）。共享项目/迁移清单只由集成 owner 修改。

边界盘点在容器和调用点之外，已由 T0 补齐 486 个带类型叶字段和 160 个动态 JSON 键的静态目标；`FileDb` 的 34 个根属性均有唯一逻辑 owner、首个接管批次、目标与兼容规则。`StateJson` 仍是历史单角色聚合，`s9_character_domain` 只是逻辑域目标，叶键的最终物理表/列或受限 JSON、索引、默认值、版本和消费者仍必须在 B2–B6 开工时逐域落实，不能把整个 `StateJson` 当作最终不透明列。服务端直接写点按业务、控制面、秘密、只读输入、诊断日志与临时自测分类；未计入此账本的启动器/客户端文件由后续启动器批次单独盘点。审计命令为 `python Tools/StorageAudit/audit_persistence.py` 与 `build_t0_catalog.py --check`，当前均通过。

## 3. 连接、迁移与结构门禁

- 只支持 MySQL `8.4.x`（连接时读取 `VERSION()` 并校验主次版本），存储引擎必须是 InnoDB。基础表使用 `utf8mb4_0900_ai_ci`，作用域/token/修订键按需使用 `ascii_bin` 或 `utf8mb4_bin`。
- `MySqlConnectionFactory.Create` 要求连接串已有数据库名；**连接工厂不建库、不初始化账号**。`mysql-b0-migrate`/`validate` 读取 `DNF_MYSQL_CONNECTION`，目标库必须已存在；数据库和专用账号由后续 Host/部署入口管理。
- `MySqlMigrationRunner.MigrateAsync()` 使用 `GET_LOCK` 防同库并发迁移，按版本顺序执行，历史与内嵌目录的名称/校验和必须匹配；数据库存在比程序更新的迁移会拒绝。重复执行返回 `Applied=false`，不重复写历史。
- 迁移 SQL 为前向、重放安全的 DDL（现有脚本使用 `CREATE TABLE IF NOT EXISTS`）。MySQL DDL 不是整体可回滚的事务；某条语句失败后可能留下已创建的表，但不会写该版本历史，修复后重跑应可继续。后续迁移必须自行验证重放安全，不能假设整份脚本会原子回滚。
- `mysql-b0-validate` 检查 MySQL 版本、迁移历史无缺漏/未知/校验和漂移、7 张基础表存在且为 InnoDB。当前是骨架级门禁，**不逐列/逐索引比对手工改动的结构**；业务批次接入前须按该批验收补足必需的列/索引/约束漂移检查。
- 自测的 `migrate-validate-idempotent` 验证首次按序应用、重复无操作、结构门禁通过；`schema-drift-and-missing-table` 验证已应用 SQL 的校验和漂移与缺表拒绝。

## 4. 事务、锁与失败语义

### 4.1 统一事务单元

业务命令使用 `handler → 领域变更/仓储 + 回执/发件箱 → MySqlUnitOfWork.CommitAsync() → 发布已提交结果/应答`。一次请求只用一个 UoW 和一个连接；不要在 UoW 打开时偷偷开第二个连接提交业务变化。读取已提交状态用普通查询，不能先改共享在线对象再试图用回滚撤销。

`MySqlUnitOfWork.BeginAsync(factory, fence)` 在新连接上开启 `IsolationLevel.ReadCommitted`，并在同一事务内对 `s9_writer_leases` 共享锁行校验：作用域、owner、fencing token 一致且 `lease_until_utc > UTC_TIMESTAMP(6)`。校验失败抛 `MySqlStaleWriterLeaseException`，不创建可用 UoW。

- `State`：`Active`、`Committed`、`RolledBack`、`UnknownOutcome`。非活动 UoW 任何写/提交/回滚都抛 `InvalidOperationException`；`DisposeAsync` 对活动事务尝试回滚。
- `CommitAsync` 成功后状态为 `Committed`。仅 MySQL 死锁（错误 1213）映射为 `MySqlCommitFailureKind.DefiniteRollback`；其他提交异常（如提交阶段连接被杀、网络中断）映射为 `UnknownOutcome`，`MySqlCommitException` 保留原始异常并明确“不能假定回滚”。结果未知时不要用同一 UoW 重试，也不要直接重复发奖；通过幂等键查询回执或先核对业务提交结果。
- 回滚成功状态为 `RolledBack`；回滚本身异常归为 `UnknownOutcome`。
- 自测 `transaction-rollback` 覆盖回滚不消耗序列、范围分配、边界耗尽的拒绝；`commit-unknown-outcome` 用独立管理连接 `KILL` 提交事务的连接，验证分类为结果未知且未提交序列不可见。

### 4.2 租约与 fencing

每个世界/写入作用域先取得唯一 `MySqlWriterLease`。`AcquireAsync(factory, scopeKey, ttl)` 在事务内用 `FOR UPDATE` 检查未过期租约：有效则 `MySqlLeaseHeldException`；已过期或不存在则递增 token（旧写者不能复用），提交后返回 `Fence(ScopeKey, OwnerId, FencingToken)`。`BeginUnitOfWorkAsync` 必须由当前 lease 发起；旧 fence 在换主后不能开始新事务。

`RenewAsync` 只延长仍属于当前 token 的有效租约；影响 0 行标记 `IsLost=true` 并抛 `MySqlLeaseLostException`。`ReleaseAsync` 把 `lease_until_utc` 置为当前 UTC 时间。`DisposeAsync` 尽力释放，释放失败依靠租约到期。

**使用边界**：持有 UoW 时其租约行共享锁会阻止续租和换主完成，因此续租任务应在独立事务以外定期运行，TTL 要覆盖最长正常事务；不要把“续租被自己的长事务阻塞”误判成换主成功。换主/失效后，Host 必须撤销就绪、停止新写命令和后台写队列，并在边界内退出；本骨架不负责自动重启或连接重试。该行锁同时保证一个已经开始的事务不会被换主插入；fencing 校验不是业务行上额外的版本列，业务聚合仍须使用修订 CAS 或自己的行约束。

### 4.3 锁顺序与 CAS

同一 UoW 内推荐并保持统一顺序：**租约行（Begin 获取共享锁）→ 序列行 → 对象修订行 → 业务聚合/槽位/资产行 → 回执/发件箱/任务插入**。不要在不同命令中反转；跨账号操作按稳定排序处理业务行，不把普通读升级成隐性写法。死锁按 1213 处理：整个事务回滚后由幂等入口安全重试，不能把半套内存修改发布出去。

对象修订 API：

- `GetAsync(factory, objectKind, objectKey)`：独立连接读取已提交修订；不存在返回 `0`。不是事务锁定读，不能代替事务内 CAS。
- `CompareAndSwapAsync(uow, kind, key, expectedRevision)`：只在 UoW 中调用。`expected=0` 用 `INSERT IGNORE` 创建修订 1，只有首次创建成功；`expected>0` 以 `WHERE revision=@expected` 原子递增。返回 `false` 时不得覆盖业务数据，整笔业务应在同一事务内回滚/由调用方处理冲突。修订更新与业务变更共享同一提交。
- `s9_object_revisions` 是通用 CAS 元数据，不是把领域对象存进去的全局 JSON；`objectKind`/`objectKey` 仅标识聚合。自测 `object-revision-cas` 验证创建唯一、旧修订并发写不能覆盖已提交修订。

## 5. 可复用存储原语

- **序列**：`AllocateOneAsync`/`AllocateRangeAsync` 在 UoW 内确保行存在，`FOR UPDATE` 读取并递增，失败回滚会归还本次分配值，因此**不是无间隙序列**；需要失败后不可复用的外部可见编号须在成功提交或业务回执中固定。范围 `count>0`，默认最大值 `long.MaxValue-1`，耗尽抛 `MySqlSequenceExhaustedException`。业务前缀、账号/角色作用域等由领域层赋予，不能跨世界共用一个未隔离的序列语义。
- **回执与幂等**：`MySqlReceiptStore` 以 `(scope_key, operation_key)` 唯一，存 SHA-256 `request_hash`、`result_json`、`expires_at_utc`。`MySqlIdempotentExecutor.ExecuteAsync<T>` 在租约下同 UoW 查回执、执行 `work`、插入回执并提交；相同键相同指纹直接返回已保存结果，指纹不同抛 `MySqlIdempotencyConflictException`，并发插入冲突最多重试一次后抛 `MySqlIdempotencyConcurrencyException`。`work` 不得自行提交或回滚 UoW；必须返回有效 JSON（列有 `JSON_VALID` CHECK）。过期时间目前只作保留期策略字段，**B0 不自动清理过期回执，也不允许过期键被重新当成新操作**；清理和保留策略由后续模块冻结。
- **发件箱**：`EnqueueAsync(uow, originScope, topic, payloadJson, dedupeKey, delaySeconds)` 与业务变化同事务。`(origin_scope, dedupe_key)` 非空时唯一；重复键返回既有 `MessageId` 且 `Inserted=false`，不覆盖原 payload，调用方负责确保同键语义一致。`ClaimAsync` 用 `FOR UPDATE SKIP LOCKED` 选取未投递且可领取消息，递增消息 `lease_token`，返回 `MySqlOutboxDelivery`；`AckAsync`/`FailAsync` 必须以 `(MessageId, LeaseOwner, LeaseToken)` 条件更新，旧领取者不能确认/失败新领取。投递为至少一次：领取后崩溃会在租约过期后重领，消费者必须按消息 ID/业务键幂等。
- **持久任务**：`EnqueueAsync(uow, jobType, payloadJson, dedupeKey, delaySeconds, maxAttempts)` 与业务同事务；`(job_type, dedupe_key)` 唯一，重复同键不覆盖 payload。`ClaimAsync` 把 `pending` 或过期 `running` 且 `attempt_count<max_attempts` 的任务置为 `running`、递增 token/次数；过期且次数耗尽的运行中任务置为 `failed`。`CompleteAsync` 保存可选结果并置 `succeeded`；`FailAsync` 未耗尽则回 `pending` 并延迟，耗尽则 `failed`。`ClaimAsync` 的每次领取均有独立消息/任务 token；业务写仍须使用有效世界写租约和 UoW。
- 所有 JSON payload/result 最终受 MySQL `JSON_VALID` CHECK 约束；调用前应由序列化层生成合法 JSON，不要把用户直接输入当 SQL 拼接。诊断/错误文本只保存截断后的安全摘要，不得写入密码、令牌或完整账号敏感数据。

## 6. 测试入口与环境隔离

- `mysql-b0-selftest`：必须设置 `DNF_MYSQL_TEST_CONNECTION`（管理级连接串，只用于测试实例），随机创建 `s9a4_b0_selftest_<随机>` 数据库，逐项运行 9 项测试后删除临时库。不得把生产库或业务专用库填进该变量；清理失败会让命令返回非零。
- `mysql-b0-migrate` / `mysql-b0-validate`：设置 `DNF_MYSQL_CONNECTION`，目标数据库必须已存在。迁移与校验不是生产初始化授权，也不应拿真实玩家数据做试验。
- `mysql-b0-catalog-check` / `python Tools/StorageAudit/build_t0_catalog.py --check`：分别校验程序集内嵌副本与磁盘 T0/G0 契约、以及源文件和生成目录一致性；不连接数据库。源文件变更后必须通过 `mysql-b0-t0-export` 与 `build_t0_catalog.py --typed` 重建，再重新构建以更新程序集内嵌副本。
- `mysql-b0-dryrun`：必须设置专用 `DNF_MYSQL_TEST_CONNECTION`；随机创建空的 `s9a4_b0_dryrun_<随机>` 库，验证空库迁移/结构/重放、内嵌 T0/G0 和事务基础设施烟雾，不读取旧档或 `DNF_MYSQL_CONNECTION`，最后仅删除自己创建的临时库。2026-12-29 在隔离 MySQL 8.4.10 实测通过，`legacyImport=false` 且临时库残留为 0。
- 9 项自测固定为：`migrate-validate-idempotent`、`writer-lease-fencing`、`transaction-rollback`、`commit-unknown-outcome`、`object-revision-cas`、`idempotent-receipts`、`outbox-lifecycle`、`jobs-lifecycle`、`schema-drift-and-missing-table`。
- 仓库 `Directory.Build.props` 强制离线恢复。本次新增 `Tools/MySqlOfflinePackages/`，`NuGet.Config` 追加来源；其中 `MySqlConnector 3.0.0` 以及 `Microsoft.Extensions.Logging.Abstractions` / `DependencyInjection.Abstractions 10.0.15` 是当前构建所需包。不要把 NuGet 缓存或解压后的 MySQL 数据目录提交入库。

## 7. 后续批次交接规则与尚未完成的 B0 门

1. 后续业务迁移从版本 3 起新增独立 SQL 和仓储/命令，不改 0001/0002、其他批表或共享迁移清单以外的基础契约；共享入口/迁移目录由集成 owner 合入。
2. B1 起每个持久状态要有唯一 owner、业务表/受限 JSON 列与版本、事务伙伴、导入映射和旧实现退场点。不得把全局 `FileDb` 换成一个大 JSON blob；不得继续用 9.3 秒/后台重试式“最终保存”代替提交后应答。
3. **本次已完成**：T2 存储基础与骨架、容器级边界清单与静态门禁、T0 全量静态叶字段与参考目标映射、G0 来源决策、全新空库迁移/结构/重放与事务干跑；见 [边界清单](B0-PersistenceBoundaryInventory.md) 和 [T0/G0 契约](B0-T0-G0-MappingAndDryRun.md)。**后续批次尚未开始、不得在交接中宣称完成**：Host/启动器的初始化+监听+控制、服务端 `run`/`stop` 对 MySQL 的接线、业务批次 B1–B8、登录器对照/重构、Npgsql/JSON 退场和客户端验收。正式历史数据导入/核对、备份恢复及旧生产切换不在本次全新服务端 B0 验收范围，未来如需承接旧数据须另行单独立项。
4. 当前阶段按负责人指令暂停于 B1 之前。收到下一阶段指令前，不启动 B1、不导入正式历史数据、不改登录器目录、不提交或推送 Git。后续新增持久字段时必须同步重建 T0 目录并执行 G0/T0 门禁。
