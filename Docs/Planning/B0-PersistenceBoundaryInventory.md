# B0 字段与代码边界清单

> 本清单是 **B0 容器级盘点与路由基线**，不是各领域最终物理表设计。`FileDb` 的 34 个根属性、服务端生产代码内 106 处直接文件系统调用（含 2 处异步导出）和 34 个仍引用 Npgsql 的源码文件均被封账。全量静态叶字段、动态 JSON 键和参考到逻辑目标的映射已另由 [T0 目录与 G0 决策](B0-T0-G0-MappingAndDryRun.md) 固化（486 个类型化叶字段、160 个动态键、5 条参考映射）；B2–B6 开工时仍须按本文“聚合边界”规则把逻辑目标落实为物理表/受限 JSON 列，不能把 `StateJson` 整包作为最终不透明字段。

## 1. 机器门禁与权威文件

- 使用清单：[file-db-fields.json](../../Tools/StorageAudit/file-db-fields.json)、[persistence-write-baseline.json](../../Tools/StorageAudit/persistence-write-baseline.json)、[legacy-postgres-baseline.json](../../Tools/StorageAudit/legacy-postgres-baseline.json)。
- 校验入口：[audit_persistence.py](../../Tools/StorageAudit/audit_persistence.py)。运行 `python Tools/StorageAudit/audit_persistence.py`，当前输出：

```text
[OK] persistence writes: 32 files, 100 unique lines, 106 hits covered
[OK] FileDb fields: 34 fields matched by name and declared type
[OK] legacy PostgreSQL: 34 files, 266 API lines still registered for later batches
B0 static persistence boundary audit passed.
```

- 扫描范围仅 `Server/DNFServer` 的生产 `*.cs`，排除 `bin`、`obj`、`SelfTests`。它不替代运行时、协议或 MySQL 事务测试。改动被封账行前，必须同步修改对应批次设计和本清单；不得为了绿测试直接删除基线条目。
- `ClientLauncher/`、`ClientTools/`、启动器/客户端的本地文件与方案 C 迁移不纳入此 B0 账本，由启动器重构批次的独立盘点接管；服务端边界内的 Pvf 工具只做分类登记。

## 2. 判定口径与唯一 owner 规则

- **业务持久状态**：跨重启存在、影响玩家资产/进度/权益/交易/社交/公会，或影响所有实例一致视图的运营配置；唯一 owner 为对应 B1–B7 领域服务，物理表可在其他 batch 建但写入只能经 owner 接口。
- **账号偏好与控制面**：排序、快捷设置、选项归 B2；公告、播报、倍率、活动日历、掉落收益配置归 B7 全服运营域（B7 为唯一 owner，发放资产走 B3 接口）；PID/Ready/Stop、GM 令牌、日志和 PVF 输入不与业务表混用。
- **禁止第二权威**：切换某域前不得同时写旧 JSON/PG 与 MySQL；切换后不得保留文件作为运行时兜底。旧文件只能离线归档/回灌。T3 序列、Receipt、Outbox 只服务协调与可追溯，不去复制角色/背包/钱包业务字段。
- **聚合边界**：`StateJson` 是历史单角色聚合，最终必须按消费域拆开。B2 管位置/装备外观/技能/任务基础与选项；B3 管背包/装备/仓库/货币/流通资产与契约权益；B4 管拍卖/交易/邮件/礼包收支与托管；B5 管公会/社交/团关系；B6 管活动/成长/成就/次数/进度；B1 只管身份/归属/名称/登录。需要跨域操作时由 B0 `MySqlUnitOfWork` 组合领域 API，禁止 B2–B7 自行直写 B3 钱包或库存表。
- **角色字段索引**：`Characters` 只先冻结归属/等级/职业/名称等可见索引，完整 `StateJson` 叶键的批次归属、DDL、格式变化、旧默认值、回滚读法必须在相应 batch 的字段设计表产出并经 owner 复核；B0 不以“后面再看”放行。

## 3. FileDb 根字段总表（34/34）

`type` 为源码声明类型（空白归一）；`batch` 为首个接管批次；目标列是最终领域归属，不是已建表清单。

| # | 字段 / 声明类型 | 所属 owner | 批次 | 目标与兼容规则 |
|---:|---|---|---|---|
| 1 | `Accounts`<br>`List<AccountRow>` | CharStore 账号/身份提交入口 | B1 | s9_accounts；保留账号 ID、创建时间、密码哈希和唯一约束；密码哈希永不进入日志，B1 同时为云账号旁路预留稳定内部账号主键。 |
| 2 | `Characters`<br>`List<CharRow>` | CharStore 角色目录/归属 | B1 + B2–B6 | s9_characters 索引；StateJson 按域拆分；角色归属/等级/职业/位置索引归 B1；StateJson 必须按域拆入 B2–B6 领域表，禁止把整个 StateJson 当最终不透明列；旧角色名前缀与账号删除策略须保持。 |
| 3 | `FormerCharacterNames`<br>`Dictionary<string,long>?` | CharStore.CharacterRename | B1 | s9_former_character_names；保留旧名占用/历史语义；名称规范化与唯一性索引在 B1 冻结，改名与角色更新同事务，不可只写历史而丢当前名冲突。 |
| 4 | `NextCharId`<br>`int` | CharStore.NewCharacter | B1 | s9_sequences(character_id)；改用 T3 序列表原子分配，不在运行时用 MAX+1；割接以导入最大 ID 初始化序列且不再次自增，导入已有角色时维持原 ID。 |
| 5 | `LatestAuctionChange`<br>`Guid` | AuctionHouse / 拍卖恢复 | B4 | s9_auction_meta；与拍卖挂单/托管/邮件结算在同一事务更新；恢复扫描只信数据库提交结果，不再以 JSON 文件修改时间判断。 |
| 6 | `JourneyKills`<br>`Dictionary<string,JourneyKillRun>?` | GameServer.JourneyKills / AuctionRecovery | B6 | s9_account_activity（玩法进度）/ B4 恢复只读；以账号为键的远征击杀记录；奖励和记录变更须同事务，拍卖恢复不得直接反序列化整个 FileDb。 |
| 7 | `SharedCollectBoxes`<br>`Dictionary<string,int[]>?` | CharStore.CollectBox | B6 | s9_collect_boxes；保留账号级收集箱与槽位数组的形状语义；写入使用账号/槽位唯一约束及 CAS，空数组删除规则由 B6 回归覆盖。 |
| 8 | `BattlePass`<br>`Dictionary<string,BattlePassState>` | CharStore.BattlePass | B6 | s9_battle_pass；按账号归属，保留 Revision CAS、等级/奖励领取账本；与钱包/道具发放同事务，B3 只提供钱包子接口。 |
| 9 | `BladeSong`<br>`Dictionary<string,BladeSongState>` | CharStore.BladeSong | B6 | s9_blade_song；账号级刃影之歌状态；取消当前 SaveBladeSong 整份 store 落盘，改领域写入并经 B0 UnitOfWork 提交。 |
| 10 | `DevilServices`<br>`Dictionary<string,DevilService>` | CharStore.DevilService | B6 | s9_devil_service；保留服务期限与自然日语义，时间为 UTC 的既定业务换算；购买扣款、权益和发放必须同事务。 |
| 11 | `RoomControl`<br>`Dictionary<string,GmRoom>?` | CharStore.GmRoomControl / GmPanelRates.Perks | B6（B7 GM 命令经服务） | s9_pc_room_control；按账号保存 GM 设置的额外疲劳/登录/租赁等覆盖及回执，不让 B7 直接写玩家表；重置与 PC 日领取状态须一致。 |
| 12 | `PcRoomClaims`<br>`Dictionary<string,PcClaimDay>` | CharStore.PcRoom | B6 | s9_pc_room_claims；保留账号+自然日唯一键与领取回执，重复领取由唯一约束和事务保证幂等；T3 Receipt 不替代业务领取记录。 |
| 13 | `RubyChests`<br>`Dictionary<string,RubyChest03>` | CharStore.RubyChest03 | B6 | s9_ruby_chest；账号级宝箱次数/进度；保留每日/活动边界和并发领取拒绝，奖励与记录同事务。 |
| 14 | `PremiumExpirations`<br>`Dictionary<string,Dictionary<byte,long>>` | CharStore.PremiumContracts | B3 | s9_entitlements；按账号、权益类型、UTC 到期时间保存；到期只做查询规则，购买/续期/发放同事务，B3 对权益唯一 owner。 |
| 15 | `AccountCargoItems`<br>`Dictionary<string,string>` | CharStore.AccountCargoItems | B3 | s9_account_cargo + 物品/属性结构；当前值为 JSON 文本；迁时必须拆出容量/金币/Items/Attributes 等结构与槽位，不能把整段字符串直接作为最终不透明列。 |
| 16 | `AccountSkinStorage`<br>`Dictionary<string,string>` | CharStore.SkinStorage | B3 | s9_skin_storage；账号/角色皮肤仓库与外观版本；拆出所有权和装备状态，不能只留整段 JSON；与点券/道具流水一致。 |
| 17 | `AccountCera`<br>`Dictionary<string,int>` | CharStore.StageAccountCera | B3 | s9_wallets / s9_wallet_ledger；账号点券余额与各角色镜像归 B3 钱包；所有增减经事务与不可变流水，禁止角色 StateJson 成为第二余额权威。 |
| 18 | `AccountCubes`<br>`Dictionary<string,long[]>` | CharStore.AccountCubes | B3 | s9_account_cubes；账号共用晶块/灵魂唯一权威；保留索引含义和旧版兼容读取只在迁移阶段，运行时不得另写角色镜像。 |
| 19 | `AccountFixedItems`<br>`Dictionary<string,long[]>?` | CharStore.AccountFixed（旧存档） | B3（仅迁移源） | 仅迁入 s9_account_cubes / 钱包；只在 AccountCubes 缺失时作为首次迁移输入；不得再镜像或生成新的独立权威列，迁移需记录采用与忽略规则。 |
| 20 | `NewCharCeraGranted`<br>`Dictionary<string,bool>?` | CharStore.NewCharacter（旧标记） | B3（兼容归档） | 仅旧档导入核对，可选归档；旧一次性发放标记不限制现行每角色补足 100 万规则；保留原值以便回滚审计，不作为运行时发点券条件。 |
| 21 | `AccountCargoCapacity`<br>`Dictionary<string,int>` | CharStore.AccountCargo/Capacity | B3 | s9_cargo_capacity；账号仓库容量上限与购买扩展归 B3；与金币/物品提交同事务，容量校验必须读取权威值而不是角色快照副本。 |
| 22 | `Seasons`<br>`Dictionary<string,SeasonState>` | CharStore.Season | B6 | s9_seasons；按账号赛季进度/奖励状态；保留赛季切换与到期规则，取消整份 store 文件落盘。 |
| 23 | `GuildRegistry`<br>`GuildBook` | CharStore/Guilds 公会注册表 | B5（资产委派 B3） | s9_guilds / s9_guild_members；金库资产由 B3 API 管；作为当前公会权威注册表；成员、等级、权限、申请等归 B5，公会金库值与物品虽在 B3 表内也按公会边界同事务，防止双 owner。 |
| 24 | `RosterOrders`<br>`Dictionary<string,RosterOrder>?` | RosterOrder | B2 | s9_roster_preferences；角色列表/收藏排序属于界面偏好，保留缺失默认与 CAS；不迁进 B7 世界快照。 |
| 25 | `ExtraRosterSlots`<br>`Dictionary<string,int>?` | CharStore.RosterExpansion | B1（权益金额由 B3 审计） | s9_account_roster；账号扩展栏位数，保持默认 50/上限 100 与购买幂等；扣点券由 B3 钱包事务提供，B1 保存栏位权威。 |
| 26 | `AdventureGroups`<br>`Dictionary<string,string>` | CharStore.Adventure | B6 | s9_adventure_groups；冒险团名/组归属，保留规范化与同组唯一性；改名与角色列表校验同事务。 |
| 27 | `AdventureAccounts`<br>`Dictionary<string,AdventureAccount>` | CharStore.Adventure / Poemtry | B6 | s9_adventure_accounts；保存冒险团挑战/进度/账本领域；与旧 EpicPieces 双口径并入前须输出对账规则并明确唯一权威，禁止暗自覆盖。 |
| 28 | `Guilds`<br>`GuildBook?` | CharStore/Guilds（旧存档） | B5（仅兼容源） | 只迁移合并至 s9_guilds，不与 GuildRegistry 双写；旧可选书可能与 GuildRegistry 并存；迁移必须检测并报告差异，按已确认规则取并集/权威后生成单一公会表，不可静默选边。 |
| 29 | `SocialAccounts`<br>`Dictionary<string,SocialAccount>` | CharStore.Social | B5 | s9_social_accounts / s9_social_relations；好友、黑名单、声望等账号社交；角色改名/删除须同事务更新引用，唯一约束与双向关系规则在 B5 冻结。 |
| 30 | `NativeOptions`<br>`Dictionary<string,NativeGameOptions>?` | CharStore.Companions | B2 | s9_game_options；每账号+角色槽位的客户端选项；保留缺失默认与结构边界，不把选项当可交易资产或世界广播状态。 |
| 31 | `AccountTutorialFlags`<br>`Dictionary<string,List<byte>>` | CharStore.Cutscenes | B6 | s9_tutorial_flags；账号级教程位图；改字节数组为规范化行或受长度约束的二进制，保留位序与并发合并规则，防止并发丢更新。 |
| 32 | `AdventureLedgers`<br>`Dictionary<string,string>` | CharStore.Adventure（Poemtry） | B6 | s9_adventure_ledgers；Poemtry 新增账号账本；拆分领奖流水/进度与 B3 钱包物品发放，不让当前独立 JSON 文件与 MySQL 双写长期并存。 |
| 33 | `EpicPieces`<br>`Dictionary<string,Dictionary<uint,int>>` | CharStore.Epic（Poemtry） | B6 | s9_epic_pieces；Poemtry 账号史诗碎片；与 AdventureAccounts.EpicPieces/JourneyDismantled 的另一套口径需在 B6 迁移前对账并冻结唯一存储，当前只登记两者。 |
| 34 | `HappyTokens`<br>`Dictionary<string,int>` | CharStore.HappyTokens（Poemtry） | B3 | s9_wallets / s9_wallet_ledger；作为账号余额参与点券钱包协议展示/增减的数值；按货币账本处理，奖励与余额增减同事务并可幂等重放。 |

### 已明确需要单独决策的旧口径

- `LatestAuctionChange` 必须落到 B4 的拍卖一致性与恢复设计，不允许只迁一个“时间戳”而让挂单/邮件结算仍靠文件快照。
- `RoomControl` 由 B6 保存与领取/权益同事务，B7 的 GM 命令只能走领域服务；不能因为操作入口在 GM 就归 B7 直写。
- `GuildRegistry` 是现行权威，`Guilds` 是旧兼容书且两者可同时出现；B5 必须输出差异处理与合并记录，禁止静默覆盖。
- `EpicPieces`（FileDb 根）与 `AdventureAccounts` 内同名/`JourneyDismantled` 是两套口径；B6 必须完成比较、选定唯一权威并保留迁移前审计证据。
- `AccountFixedItems` 与 `NewCharCeraGranted` 仅作旧档输入/审计兼容，不获得新的运行时写入权；`AccountCubes` 与现行每次创角补足规则才是目标行为，B3 设计需引用具体消费者与回滚路径。

## 4. 服务端直接写入点（32 文件 / 106 次）

`embedded-test` 是生产文件中内嵌自测的临时写入；`maintenance-tool` 是必须退出运行路径的旧档修复旁路。两者不能当成可继续扩展的持久化入口。逐行精确文本与次数以机器清单为准。

| 文件 | 分类 | 行数 | owner / 目标 |
|---|---|---:|---|
| `Server/DNFServer/Application/AppConfig.cs` | bootstrap-secret | 2 | Application/AppConfig；启动配置与数据库凭据；T5 秘密继续本地受保护，属于部署配置而非业务表。 |
| `Server/DNFServer/Application/Program.cs` | control-plane | 12 | Application/Program；B7 控制面就绪/停止/PID 文件；B0 边界内保留进程控制，多实例协调由 T2/T4 接替，不当作玩家状态。 |
| `Server/DNFServer/Application/SoloPerks.cs` | embedded-test | 5 | SoloPerks 内嵌自测；无业务写入；启动器特权文件是只读外部输入（见 B2 的本地兼容边界），这里的写入仅创建和清理临时测试目录。 |
| `Server/DNFServer/Game/Activities03/CharStore.AccountFixed.cs` | embedded-test | 3 | CharStore 内嵌自测；无运行时持久化；只写临时 store.json 验证旧存档迁移，临时写入不进入目标设计。 |
| `Server/DNFServer/Game/Activities03/GameServer.Announcement.cs` | operator-config | 2 | GameServer.Announcement；B7 全服运营配置域：公告文本与版本；首次生成默认文件只是兼容种子，B7 迁入数据库后由配置服务发布。 |
| `Server/DNFServer/Game/Activities03/GameServer.PickupBroadcast.cs` | operator-config | 2 | GameServer.PickupBroadcast；B7 全服运营配置域：拾取播报开关/模板/版本；GM 界面经 B7 服务写入，不另建副本。 |
| `Server/DNFServer/Game/Systems/ActivityControl.cs` | operator-config | 3 | ActivityControl；B7 全服运营配置域：活动日历时间与修订号；并发保存改 CAS，活动奖励流水另归 B6/T3。 |
| `Server/DNFServer/Game/Systems/AuctionHouse.cs` | business-store | 3 | AuctionHouse；B4 交易域：拍卖挂单、托管与结算恢复状态；由 CharStore/UnitOfWork 提交，邮件/金币与物品同事务。 |
| `Server/DNFServer/Game/Systems/GameServer.Adventure.PoemtryCompat.cs` | business-store | 3 | GameServer.Adventure.PoemtryCompat；B6 冒险团账本兼容写；归 AdventureLedgers 领域，迁后去掉独立 JSON 文件与旁路写，使用 B6 领域方法。 |
| `Server/DNFServer/Game/Systems/GameServer.Shortcuts.cs` | account-preference | 4 | GameServer.Shortcuts；B2 角色偏好/快捷设置；按角色保存并用版本 CAS，不进入 B7 世界状态。 |
| `Server/DNFServer/Game/Systems/GmHttpHost.cs` | secret | 3 | GmHttpHost；T5/GM 控制面秘密：GM 令牌继续本地受保护或秘密存储，不写日志、不进业务表/版本库。 |
| `Server/DNFServer/Game/Systems/PremiumContracts.PoemtryCompat.cs` | embedded-test | 2 | PremiumContracts 内嵌自测；无业务写入；此处只创建/删除临时自测目录，运行时特权数据由 B3 负责。 |
| `Server/DNFServer/Game/Systems/PvfModuleCache.cs` | external-input | 1 | PvfModuleCache；只读 PVF/模块输入，不是玩家持久状态；PVF/基础设施输入缓存不得混入 B1–B7 业务存档。 |
| `Server/DNFServer/GmWeb/GmApplication.cs` | account-preference | 4 | GmApplication.Convenience；B2 角色界面/快捷设置：旧 convenience.json 按角色迁移为带版本的偏好记录，经 B2 服务提交。 |
| `Server/DNFServer/GmWeb/GmPanelRates.cs` | operator-config | 4 | GmPanelRates；B7 全服运营配置域：全服与角色经营倍率，CAS 修订与审计流水同事务；资产变更通过 B3 领域接口。 |
| `Server/DNFServer/Infrastructure/FileLog.cs` | diagnostic-log | 5 | Infrastructure/FileLog；非业务持久化：本地诊断日志轮转与读取，保留敏感数据脱敏约束，不迁移进 MySQL 玩家表。 |
| `Server/DNFServer/Persistence/Storage/StorageB1Commands.cs` | embedded-test | 2 | Persistence/Storage/StorageB1Commands；B1 真实 MySQL 自测的临时运行目录创建和清理，只供隔离自测，不属于业务权威状态，不进入数据库。 |
| `Server/DNFServer/Persistence/Storage/StorageB0DryRun.cs` | diagnostic-artifact | 2 | Persistence/Storage/MySqlB0DryRun；B0 全新空库干跑显式 `--report` 报告及目录创建；只写运维指定路径，不属于业务权威状态，不进入数据库。 |
| `Server/DNFServer/Persistence/Storage/StorageT0Catalog.cs` | diagnostic-artifact | 1 | Persistence/Storage/MySqlT0Catalog；反射叶字段显式 `--output` 导出；只供 T0 目录重建，不属于业务权威状态，不进入数据库。 |
| `Server/DNFServer/Persistence/CharStore.BladeSong.cs` | business-store | 3 | CharStore.BladeSong；B6 刃影之歌状态；当前写整份 store 的旁路必须改为领域写入 + B0 UnitOfWork，禁止保留整包文件为运行时第二权威。 |
| `Server/DNFServer/Persistence/CharStore.CN100SelfTest.cs` | embedded-test | 4 | CharStore CN100 内嵌自测；无运行时持久化；临时目录/文件只供自测，迁后自测改跑 MySQL/隔离 schema。 |
| `Server/DNFServer/Persistence/CharStore.Drops.cs` | operator-config | 5 | CharStore.DropsControl；B7 全服运营配置域：掉落收益配置/快照，CAS 由 B7 服务接管；物品/货币发放走 B3 接口，不再写 drops.json 或 fresh_drops 单行 JSON。 |
| `Server/DNFServer/Persistence/CharStore.GoldContracts.cs` | embedded-test | 2 | CharStore 金币契约内嵌自测；无运行时持久化；此处写入只服务临时自测，真实购买属于 B3/B4 事务。 |
| `Server/DNFServer/Persistence/CharStore.MythOptions.cs` | maintenance-tool | 3 | CharStore.MythOptions.Backfill；T1/B2/B3 一次性旧存档修复工具：只可作为迁移脚本，不得保留运行时整库文件旁路；需在迁入对应字段前退出生产路径。 |
| `Server/DNFServer/Persistence/CharStore.Season.cs` | business-store | 3 | CharStore.Season；B6 赛季通行证/成长状态；去掉整份 store 文件落盘，由 B6 领域方法调用 UnitOfWork。 |
| `Server/DNFServer/Persistence/CharStore.SkinStorage.cs` | business-store | 3 | CharStore.SkinStorage；B3 账号/角色皮肤仓库；拆出仓库槽位与外观版本，事务提交时与货币/物品一致。 |
| `Server/DNFServer/Persistence/CharStore.SpecialEntry.cs` | business-store | 3 | CharStore.SpecialEntry；B6 特殊地下城/活动入场与进度；从整份 store 旁路写迁到 B6 领域聚合，并保留次数扣减幂等键。 |
| `Server/DNFServer/Persistence/CharStore.cs` | business-store+embedded-test | 6 | CharStore；B1–B6 业务权威根快照（state/store.json）及同文件内嵌自测；最终拆为按领域归属的 MySQL 表，禁止把整包 StateJson 永久当运行时单行 JSON。 |
| `Server/DNFServer/Persistence/Guilds.cs` | business-store | 3 | Guilds/CharStore.Guild；B5 公会主数据与成员关系，公会金库/资产由 B3 资产表承担但同属公会边界；消除写整份 store.json 的旁路。 |
| `Server/DNFServer/Pvf/NativePvf100/NativePvf100/Client100Envelope.cs` | non-runtime-tool | 3 | NativePvf100 envelope 工具；PVF/客户端封装工具的输入输出与只读/归档操作，非服务端在线玩家状态；不纳入 MySQL 业务表。 |
| `Server/DNFServer/Pvf/PvfSupport/ClientPvfKeys.cs` | secret-tool | 1 | PvfSupport.ClientPvfKeys；T5 密钥生成/导出工具，输出敏感材料；不落业务库、不入 Git/日志，运行边界按部署秘密管理。 |
| `Server/DNFServer/Resources/QuestCatalog.cs` | embedded-test | 4 | QuestCatalog 内嵌自测；无运行时持久化；临时目录只供自测，任务目录保持只读嵌入资源。 |

说明：`CharStore.cs` 同时含生产整根快照保存、临时自测写入；因此分类为混合。`GmApplication` 的 convenience 文件已确认是每角色 GM/快捷设置，归 B2 偏好，不是 GM 令牌；GM 令牌由 `GmHttpHost` 的受保护文件承担。

## 5. 仍依赖 Npgsql 的旧代码边界（34 文件 / 266 API 行）

此表不表示该文件的所有存储都已迁移，而是 B1–B8 需要逐步消除的 PG 兼容范围。新增 Npgsql 文件/API 行会使门禁失败，防止迁移过程中长出第二套长期后端。

| 文件 | API 行 | 分类 | 接管批次 / 范围 |
|---|---:|---|---|
| `Server/DNFServer/Game/Systems/AdventureCampaign.cs` | 2 | legacy-pg | B6 冒险团活动进度；迁入冒险团领域表/事务接口。 |
| `Server/DNFServer/Game/Systems/AdventureConquest.cs` | 3 | legacy-pg | B6 冒险团征伐进度/次数；保持奖励与次数幂等。 |
| `Server/DNFServer/Game/Systems/AdventureEconomy.cs` | 7 | legacy-pg | B6 冒险团养成/进度，钱包与物品发放走 B3 子接口。 |
| `Server/DNFServer/Game/Systems/AdventureOptions.cs` | 2 | legacy-pg | B2/B6 冒险团偏好与设置，归账号/角色偏好域。 |
| `Server/DNFServer/Game/Systems/GameServer.AccountFriends.cs` | 4 | legacy-pg | B5 账号好友/社交关系；统一由 B5 社交事务维护。 |
| `Server/DNFServer/Game/Systems/GameServer.Adventure.PoemtryCompat.cs` | 8 | legacy-pg | B6 冒险团兼容读取/写入与测试；迁后移除旁路文件与直接 SQL。 |
| `Server/DNFServer/Game/Systems/GameServer.DevilHelpers.cs` | 4 | legacy-pg | B6 魔王契约相关帮助/自测；业务读写归 DevilService 领域。 |
| `Server/DNFServer/Game/Systems/GuildDungeon.cs` | 3 | legacy-pg | B5 公会副本入口/参与检查；最终经 B5 公会服务。 |
| `Server/DNFServer/Game/Systems/PremiumContracts.PoemtryCompat.cs` | 3 | legacy-pg+embedded-test | B3 权益兼容代码与内嵌自测；最终只保留 B3 服务契约和 MySQL 测试。 |
| `Server/DNFServer/Game/Systems/PremiumContracts.cs` | 6 | legacy-pg | B3 付费权益到期与购买；使用 s9_entitlements 与 T3 队列/事务。 |
| `Server/DNFServer/Game/Systems/PvfModuleCache.cs` | 23 | legacy-pg+cache-lock | B7/T4 只读 PVF 模块缓存元数据与租约；外部 PVF 仍是只读输入，不迁玩家存档。 |
| `Server/DNFServer/Persistence/CharStore.AccountCargo.cs` | 7 | legacy-pg | B3 账号金库容量/物品；拆结构并走统一 UoW。 |
| `Server/DNFServer/Persistence/CharStore.AccountCargoItems.cs` | 11 | legacy-pg | B3 账号金库物品/属性与流转；替换 settings JSON 行。 |
| `Server/DNFServer/Persistence/CharStore.BattlePass.cs` | 7 | legacy-pg | B6 通行证状态与修订；奖励发放在同事务。 |
| `Server/DNFServer/Persistence/CharStore.BladeSong.cs` | 9 | legacy-pg | B6 刃影之歌；移除旧 PG 查询和整份 store 文件旁路。 |
| `Server/DNFServer/Persistence/CharStore.DevilService.cs` | 6 | legacy-pg | B6 魔王服务期限/购买；原 PG 行迁 MySQL。 |
| `Server/DNFServer/Persistence/CharStore.Drops.cs` | 9 | legacy-pg | B7 掉落收益配置；替换 fresh_drops 单行 JSON 为版本化配置表，资产发放走 B3 接口。 |
| `Server/DNFServer/Persistence/CharStore.Epic.cs` | 8 | legacy-pg | B6 史诗碎片；与 AdventureAccounts 口径在 B6 前对账合并。 |
| `Server/DNFServer/Persistence/CharStore.Gifts.cs` | 3 | legacy-pg | B3/B4 礼包/奖励发放；物品与钱包经 B3，交易记录归 B4。 |
| `Server/DNFServer/Persistence/CharStore.GrowthBooster.cs` | 7 | legacy-pg | B6 成长加速进度；保留等级边界与奖励幂等。 |
| `Server/DNFServer/Persistence/CharStore.GuildClient.cs` | 6 | legacy-pg | B5 公会客户端/成员关系，归属 Guilds 服务。 |
| `Server/DNFServer/Persistence/CharStore.HappyTokens.cs` | 5 | legacy-pg | B3 账号余额/账本（Show 币协议关联），不再与 FileDb 双写。 |
| `Server/DNFServer/Persistence/CharStore.HopeGroup.cs` | 3 | legacy-pg | B6 希望/活动组状态，保持次数与奖励同事务。 |
| `Server/DNFServer/Persistence/CharStore.MiangEntry.cs` | 3 | legacy-pg | B6 米娅/特殊入场进度，保留入场次数扣减幂等。 |
| `Server/DNFServer/Persistence/CharStore.MythOptions.cs` | 6 | legacy-pg | B2/B3/T1 神话选项旧档回填维护，只服务迁移阶段，最终退出运行路径。 |
| `Server/DNFServer/Persistence/CharStore.PcRoom.cs` | 8 | legacy-pg | B6 PC 房每日领取/回执，账号+自然日唯一键。 |
| `Server/DNFServer/Persistence/CharStore.PlayerTrade.cs` | 4 | legacy-pg | B4 玩家交易状态与托管，物品/金币同事务，保留旧行迁移与回滚。 |
| `Server/DNFServer/Persistence/CharStore.RosterExpansion.cs` | 8 | legacy-pg | B1 账号角色栏扩展，金币/点券扣款由 B3 事务提供，幂等同事务。 |
| `Server/DNFServer/Persistence/CharStore.Season.cs` | 8 | legacy-pg | B6 赛季进度，移除整份 store 旁路；数据迁入 MySQL。 |
| `Server/DNFServer/Persistence/CharStore.SkinStorage.cs` | 8 | legacy-pg | B3 皮肤仓库与外观状态；替换 settings 行并接入 UoW。 |
| `Server/DNFServer/Persistence/CharStore.SpecialEntry.cs` | 3 | legacy-pg | B6 特殊入场状态与次数；兼容旧 PG 行并迁 MySQL。 |
| `Server/DNFServer/Persistence/CharStore.SpecialRewards.cs` | 8 | legacy-pg | B6 特殊奖励进度/领取，物品进入 B3 钱包/库存同事务。 |
| `Server/DNFServer/Persistence/CharStore.cs` | 61 | legacy-pg+embedded-test | B1–B6 旧 PG 主路径与内嵌自测；B1 拆分根聚合后按批迁移各域，B8 移除全部 Npgsql。 |
| `Server/DNFServer/Persistence/Guilds.cs` | 8 | legacy-pg | B5 公会主路径与旧 Book；迁入 B5 表并移除整份 store 落盘。 |

## 6. 跨批次交付与更新协议

1. 每个批次开工先读本清单和 [B0 实现契约](MySQLB0ImplementationContract.md)，将本域涉及的每个叶字段、消费者、旧默认值、索引、并发条件、幂等键写入批次设计；缺项未补齐不得写迁移 DDL。
2. 每批次只改自己 owner 的读写。需要依赖别域（如 B4 扣款/发道具、B6 领奖）时，先合入公开领域接口契约，再在 B0 `MySqlUnitOfWork` 事务内组合；禁止 SQL 跨库/跨 owner 偷写。
3. 切换完成并跑完迁移+回归后，更新相应基线：移除已改写的旧行、Npgsql 行；把新配置/偏好写入登记到原 owner 行。对账、迁移重跑、回滚演练证据写入批次报告与阶段日志。
4. 仅当旧领域所有读写路径及后台恢复任务都退出后，才允许删除旧文件/PG 分支；`maintenance-tool` 必须转换为离线迁移脚本并关闭启动调用。
5. B8 前保留 Npgsql 基线是为了可审计的渐进迁移，不是允许继续双写；任何新增业务持久写入未登记都会被静态门禁和代码评审拒绝。
