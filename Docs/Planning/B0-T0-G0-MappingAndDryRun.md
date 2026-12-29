# B0：T0/G0 固化契约与全新空库干跑

> 状态：2026-12-29 已完成“面向全新服务端、不导入正式历史数据”的 B0 增补。本文冻结 T0 全量静态叶字段地图、G0 来源决策和 `mysql-b0-dryrun` 验收口径；B1–B8 与登录器重构仍未开始，不授权提交、推送或生产数据库操作。

## 1. 目标与边界

- B0 以**全新空 MySQL 8.4 数据库**为交付起点。初始化、迁移、结构校验和事务烟雾均从空库开始，不读取旧 JSON、旧 PostgreSQL、玩家库或生产连接。
- 正式历史数据导入已由负责人明确移出本次目标；B0 不提供也不执行旧档回灌。计划中的历史导入/核对只在未来重新明确需求后单独设计。
- T0 全量指**源码可证的持久化叶字段**：全部带类型声明/反射可得字段，以及持久化源码中可静态识别的动态 JSON 键。任意用户自定义嵌套 JSON 的未知子键不会被猜测；由所属 B2–B6 领域在物理设计时保留未知项并补充映射。
- `targetTable`/`targetField` 是后续批次必须兑现的**逻辑目标**；B0 仅实建 7 张基础设施表，不把 31 个目标表名当作已存在 DDL。`s9_character_domain` 是角色动态状态的逻辑域占位，禁止最终以整份 `StateJson` 不透明列落地；B2–B6 必须把叶键继续落到关系表或受限领域 JSON 列，并同步更新 T0，不能删除叶子。

## 2. G0 来源与使用边界

负责人于 2026-12-29 确认：父目录下的项目均为 DNF 开发组群共享自有项目，可以自由参考使用，无需再考虑授权问题。该确认已写入 [g0-source-ledger.json](../../Tools/StorageAudit/g0-source-ledger.json) 的 `decisionSource` 与 `ownerClarification`。

| 来源 | 决策 | B0 使用方式 |
| --- | --- | --- |
| `dnf100-cn-mysql` | 共享项目可复用；“无根许可证”不再是阻塞 | 参考 MySQL 适配器、修订号和恢复语义；架构上仍不采用整包 `snapshot_json`/`globals_json` 作为最终模型 |
| `dof100service` | 共享项目可复用 | 参考 S9 领域拆表模型；不整体复制较早客户端的 schema |
| `110cn` | 共享项目可复用 | 登录器阶段可参考 `CloudLauncher` 与 `LauncherUI`；本阶段未改动或移动登录器 |
| MySQL 8.4 Community | 由部署方/后续 Host 提供，仓库不捆绑 `mysqld` | B0 测试使用隔离的外部便携运行时，结束后停止并删除临时库；若未来分发再补对应许可清单 |
| .NET/NuGet、游戏客户端资源 | 各自依赖/权利人的条款不因项目间复用而消失 | 保持依赖清单；不把客户端、`Script.pvf` 或游戏美术资源加入仓库 |

`allowedForB0=true` 表示 G0 已放行该来源进入工程判断，不表示 B0 已复制其代码或已把其 schema 当目标。以下限制继续有效：不使用不透明整包 JSON 作为目标 schema；不在全新路径加入旧档导入；不捆绑外部客户端/游戏资源。

## 3. T0 账本与代码接入

机器可读权威文件：

- [t0-persistence-catalog.json](../../Tools/StorageAudit/t0-persistence-catalog.json)：B0/T0 目录，`schemaVersion=1`、`openGaps=[]`。
- [g0-source-ledger.json](../../Tools/StorageAudit/g0-source-ledger.json)：G0 决策和来源证据。
- [build_t0_catalog.py](../../Tools/StorageAudit/build_t0_catalog.py)：根据服务端反射导出和持久化源码重建/校验目录。
- [StorageT0Catalog.cs](../../Server/DNFServer/Persistence/Storage/StorageT0Catalog.cs)：把两份 JSON 嵌入服务端程序集并在启动门禁校验；不是第二份手写映射。
- [StorageB0DryRun.cs](../../Server/DNFServer/Persistence/Storage/StorageB0DryRun.cs)：全新空库干跑入口，见下一节。

当前目录规模：

- **486 个类型化叶字段**，由 `FreshRoot mysql-b0-t0-export` 反射 `FileDb`/记录/状态类型得到，覆盖全部 **34/34 个 `FileDb` 根字段**。
- 映射分类：`direct-field` 384、`legacy-merge-source` 94、`decomposed-string-container` 3，其余 5 个叶字段各属递归记录、旧组合并、旧兼容、旧归档或序列分解类。
- **160 个动态键、204 处静态位置、205 次引用**，来源为 `Persistence/CharStore*.cs` 中限定接收者的字符串键 JSON 访问；每行保留 `sourceFile`、行号、次数及来源根。目标域为 `s9_character_domain` 157 个、`s9_account_cargo` 3 个。
- 5 条参考到目标的逐项决策（`referenceMappings`）：稳定账号身份可借鉴；账号/角色整包、世界全局 JSON 拒绝为最终不透明列；旧 `documents.payload` 不采用。
- 生成目录带 190 个持久化源文件的 SHA-256 指纹。源文件变化后 `build_t0_catalog.py --check` 必须失败，需重建并复核动态行，不能用删除基线消除失败。

构建和验证顺序：

```powershell
dotnet build Server/DNFServer/DNFServer.csproj -c Release -v q --nologo -m:1 -p:UseSharedCompilation=false
dotnet Server/DNFServer/bin/Release/net10.0/FreshRoot.dll mysql-b0-t0-export --output artifacts/t0-export.json
python Tools/StorageAudit/build_t0_catalog.py --typed artifacts/t0-export.json
dotnet build Server/DNFServer/DNFServer.csproj -c Release -v q --nologo -m:1 -p:UseSharedCompilation=false
dotnet Server/DNFServer/bin/Release/net10.0/FreshRoot.dll mysql-b0-catalog-check
python Tools/StorageAudit/build_t0_catalog.py --check
```

`mysql-b0-catalog-check` 校验账本内嵌副本与磁盘一致、数量与必填映射一致、`openGaps` 为空、G0 来源均允许进入 B0 且存在目标平台声明。它不连接数据库。

## 4. 全新空库干跑

```powershell
$env:DNF_MYSQL_TEST_CONNECTION = "Server=127.0.0.1;Port=<test-port>;User ID=<test-admin>;Password=<test-password>;SslMode=Preferred;Connection Timeout=15"
dotnet Server/DNFServer/bin/Release/net10.0/FreshRoot.dll mysql-b0-dryrun --report artifacts/b0-dryrun-report.json
```

约束与动作：

1. 只读取 `DNF_MYSQL_TEST_CONNECTION`（专用测试管理员连接）；不读取 `DNF_MYSQL_CONNECTION`，不连接已有业务库。
2. 要求服务端为 MySQL 8.4；随机创建 `s9a4_b0_dryrun_<随机>`，断言目标库初始基表数为 0。
3. 顺序执行内嵌迁移并校验、重放迁移确认零新增；校验程序集内嵌 T0/G0 门禁。
4. 在全新库中完成一次基础设施事务烟雾：写租约、序列、对象修订 CAS、幂等回执、发件箱入队/领取/确认，提交后验证可见性。
5. 记录 `legacyImport=false`、`productionConnectionUsed=false`，报告步骤与迁移版本；无论成功失败都在 `finally` 只删除本命令创建的临时库，清理失败返回非零。
6. 禁止把该变量指向生产实例/业务库；测试结束应核对无 `s9a4_b0_dryrun_*` 临时库残留并停止测试实例。

2026-12-29 实测：在隔离的便携 MySQL 8.4.10 上执行成功，`mysql-b0-dryrun` 输出临时库为空、迁移/校验/重放通过、T0=486、dynamicKeys=160、G0=7、事务烟雾通过、`legacyImport=false`；随后临时库残留数为 0，测试实例已停止并清理。报告结构见 `artifacts/b0-dryrun-report.json`（构建产物目录，不提交）。

## 5. 后续批次如何使用和更新

- B1 起读取本契约、机器目录和 [B0 实现契约](MySQLB0ImplementationContract.md)。每个目标叶字段必须能追到所属批次、物理表/受限 JSON 列、迁移版本、事务伙伴与验证用例；`s9_character_domain` 不得作为最终大字段交付。
- 新增 `FileDb` 根字段、状态记录字段或持久化 JSON 键时，先更新源声明/实现，再重建 T0 并审查 `occurrences`；必须同步完成 G0 新来源登记和 `openGaps` 处理。
- 共享账本、内嵌清单、迁移目录与 Program 入口由集成 owner 合入；领域 Agent 不自行手改 JSON 数量或跳过静态门禁。
- B0 完成后按负责人指令暂停于 B1 之前；历史正式导入、运行期 MySQL 接管、`run`/`stop`/`initialize-db` 和登录器迁移均不属于本次已完成内容。
