# 持久化边界静态门禁

`audit_persistence.py` 校验 B0 的字段与代码边界清单。它不是构建、游戏玩法或 MySQL 运行测试，也不会启动任何服务。

运行：

```powershell
python Tools/StorageAudit/audit_persistence.py
```

检查内容：

- `persistence-write-baseline.json`：`Server/DNFServer` 生产源码中每个直接文件系统写入/打开/移动/删除调用点，必须对应一个明确 owner、分类和目标；新增、删除或同一行调用次数变化都会失败。
- `file-db-fields.json`：`FileDb` 根属性按名称和声明类型逐个对账，所有 34 个字段必须有 owner、batch、目标及兼容规则。
- `legacy-postgres-baseline.json`：仍引用 Npgsql API/类型的生产源码文件与行数逐个对账；用于防止迁移期间新增另一套长期 PG 路径。

更新方法：

1. 先阅读 [B0 字段与代码边界清单](../../Docs/Planning/B0-PersistenceBoundaryInventory.md) 及所属批次设计。
2. 迁移某域时同时更新实现和对应基线，在批次记录中写明移除了哪些旧调用、由哪个领域接口替换、哪些新写入属于哪个 owner。
3. 不得为消除报错直接删基线；同批次应提交清单解释与可回滚验证证据。

扫描边界不含 `ClientLauncher/`、`ClientTools/` 和外部 PVF/客户端文件；服务端 `SelfTests/`、`bin/`、`obj/` 也不在直接写入账本内。脚本仅需 Python 标准库。

## T0 全量叶字段与 G0 账本

B0 增补的权威文件是 `t0-persistence-catalog.json` 和 `g0-source-ledger.json`。前者记录类型化叶字段、动态 JSON 键的来源位置/次数、逻辑目标和五条参考映射，后者记录共享来源确认及外部依赖/资源边界。

- 服务端先构建并导出当前进程可见的持久类型叶字段：

```powershell
dotnet build Server/DNFServer/DNFServer.csproj -c Release -v q --nologo -m:1 -p:UseSharedCompilation=false
dotnet Server/DNFServer/bin/Release/net10.0/FreshRoot.dll mysql-b0-t0-export --output artifacts/t0-export.json
```

- 根据反射导出与 `Persistence/*.cs` 的字符串键 JSON 访问重建目录并检查溯源：

```powershell
python Tools/StorageAudit/build_t0_catalog.py --typed artifacts/t0-export.json
python Tools/StorageAudit/build_t0_catalog.py --check
```

- 重建后再次构建服务端，使其内嵌副本更新；然后校验运行时门禁：

```powershell
dotnet Server/DNFServer/bin/Release/net10.0/FreshRoot.dll mysql-b0-catalog-check
```

`build_t0_catalog.py --check` 对账 190 个持久化源文件的 SHA-256；源码改动后先重建并复核动态行，不能删基线或手改数量过关。程序集门禁与磁盘账本、目标逻辑表/批次引用、G0 放行状态和 `openGaps=[]` 一并核对。动态键按限定接收者的词法访问提取，未识别的自定义嵌套 JSON 由后续领域批次保留未知项并补充；`s9_character_domain` 是逻辑目标而非已实建的业务表，B2–B6 必须物理落实并同步目录。

全新空库干跑走 `FreshRoot.dll mysql-b0-dryrun --report artifacts/b0-dryrun-report.json`，只接受专用测试连接 `DNF_MYSQL_TEST_CONNECTION`，不读取旧 JSON 或正式数据库，并自动清理随机临时库。详细口径见 [B0 T0/G0 契约](../../Docs/Planning/B0-T0-G0-MappingAndDryRun.md) 与 [B0 实现契约](../../Docs/Planning/MySQLB0ImplementationContract.md)。
