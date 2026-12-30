# CharStore 旧初始化归档

本目录只保存已从活动 `CharStore` 移出的旧 PostgreSQL 初始化定义，避免它们继续被误当作运行时入口。

- `LegacyPostgresInitialization.cs.txt`：移出前的 `SchemaSql`、`InitializeDb()` 与 `ValidateDb()` 原文。
- 移出原因：MySQL 的 schema 由 `Persistence/Storage/Migrations/` 下的版本化迁移和 `MySqlSchemaValidator` 管理；旧 PostgreSQL 建表 SQL 不再有调用方，也不应和新 MySQL schema 混用。
- 本目录不是编译输入，不允许生产代码引用或重新接入这些成员。
- 这并不表示 `CharStore` 的本地文件/业务路径已经退场；其余活动逻辑仍由后续批次按计划迁移。
