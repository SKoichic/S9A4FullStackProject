# P0 · MySQL 8.4 迁移交叉对账

本次对账只决定**谁负责数据、何时可以接入**。目标仍是单一 MySQL 8.4；不执行参考 DDL，不导入旧档，不增加运行依赖。当前可用的是 B0/B1 存储与名册，不是完整进城或 GM。范围以[总计划第 8 节](../MySQLMigrationAndDualLauncherPlan.md#L303-L327)为准。

| 从哪里查 | 对账结果 | 使用方式 |
| --- | --- | --- |
| Serve100 PostgreSQL 18.6 | [53 表、373 列和约束](schema.md) | 用表名和列名查本项目依据、版本、取舍、失败测试。同版本不等于规则相同；函数和触发器要追踪业务副作用 |
| 当前本地实现 → MySQL | [创角、选角、进城和延后写点](entry.md) · [退角、断线、重登和改名](exit-rename.md) | 先处理创角缺失的玩法初始化，再拆出装载、校正和发布；每次写操作单独保证提交，不把退出当成唯一保存点 |
| GM v27 页面 → 领域命令 | [调用 1–50](gm-01-50.md) · [调用 51–101](gm-51-101.md) | 编号为参考清单 `records` 的一基序号，**不是 opcode**。94 个代理调用、7 个 Web 调用；页面字段是观察结果，不是已验证的服务响应。仅登记，B8 后才接线 |
| 本项目 → 参考资料 | 下表与 [T0 目录](../../../Tools/StorageAudit/t0-persistence-catalog.json) | 先查 `typedLeaves[].root` 或 `dynamicKeys[].sourceFile + key`，再查参考表、GM 编号。表中关联表示消费者或相近语义，不表示参考页能改整域 |

## T0 反向索引

每个根只列一次，覆盖其所有类型叶；字段路径、类型、原 owner 和兼容规则沿用[根账本](../../../Tools/StorageAudit/file-db-fields.json)。参考 `characters.state_json`、`settings.body` 未给出内部数据，不据此断言有具体子键。仅 `0001–0003` 已落库；T0 名称是逻辑目标，**不是默认建表指令**。下表给出与实际 B1 的差异，后续新增物理表时再配套更新内嵌目录与源码门禁。

| FileDb 根 | 类型叶数 | 参考表或缺口 / GM 记录 | 本项目归属、版本与拒绝条件 |
| --- | --- | --- | --- |
| Accounts,ExtraRosterSlots,NextCharId | 5 | accounts、account_credentials、characters.id / 3、38、78–79、89 | B1 `s9_accounts`、`s9_account_roster`、B0 `s9_sequences`；账号状态与封禁分开。角色 ID 耗尽拒绝，0–99 仍受容量限制，扩槽扣费联 B3 |
| Characters | 7 | characters / 3–4、10–11、37、73–74 | B1 六个类型化身份字段和已建 grow_type、created_at_utc、revision；剩下 StateJson 由 B2–B6 分域。不得在 GM 再维护角色快照；按角色+账号校验，修订不符整笔拒绝 |
| FormerCharacterNames | 1 | character_reserved_names、characters.name / 73 | B1 活跃/保留名同一注册表，旧名历史独立；规范化后并发抢名只允许一次成功 |
| RosterOrders | 2 | settings 仅通用容器 / 3 | **以 B1 实表为准**：`s9_roster_orders` 与 `s9_roster_order_items`、无头修订 0；不再按早期 T0 的 B2 `s9_roster_preferences` 建第二套。重排后线号不变直至下次名册 |
| NativeOptions | 7 | settings / 无直接设置页契约 | B2 账号选项与按角色 ID 的键位、角色选项分开，长度/版本不明不覆盖；换角不复用槽位继承设置 |
| AccountCera,HappyTokens,NewCharCeraGranted | 3 | 无专用钱包表 / 4、10、64、84–85 | B3 账号分币种余额与流水；旧一次性标志只归档，不新增运行列。创角补足与新人礼物互不替代；重复请求不入账 |
| AccountCubes,AccountFixedItems | 2 | 无明确列 / 18、20–21 需核实材料范围 | B3 账号晶体/灵魂按材料索引结算，旧 Fixed 仅历史候选；不得与角色投影求和，溢出拒绝 |
| AccountCargoCapacity,AccountCargoItems | 2 | settings 仅候选 / 20–21 | B3 账号容量、金币、物品、属性同版本校验，不能拿个人仓库格号当全局实例。容量冲突见[创角公式](entry.md) |
| AccountSkinStorage,PremiumExpirations | 2 | 无明示列 / 24–28、33–34 | B3 皮肤归属与权益截止各自修订；B2 读取同一到期快照算 SP，不因刷新重复退款 |
| LatestAuctionChange | 1 | auction_*、character_mail*、player_trade_receipts / 64、76、82 | B4 此根仅变更标识，不覆盖独立 `AuctionState`；另建挂单、托管、收发、领取和交易回执边界。无可信回执不可重发 |
| GuildRegistry,Guilds | 188 | guild_*、guilds / 35–36 | B5 现注册表与旧可选书各 94 叶，不等于两套公会。冲突须报告；权限、成员与 B3 金库变动同事务 |
| SocialAccounts | 3 | 无等价好友表；婚姻在 marriage_* / 73–74 | B5 双向关系、黑名单与角色改删引用同验；婚姻不能当普通好友或照搬异账号约束 |
| AccountTutorialFlags | 1 | 无明示列 / 22–23 为候选 | B6 账号位序与 B2 单角色教程独立，合并并发位变更不得清旧位 |
| AdventureGroups,AdventureAccounts,AdventureLedgers,EpicPieces | 103 | adventure_name_key、settings / 90–94 | B6 团名规范键、账号进度与领取账本；EpicPieces 两来源需先核量不累加，消费和奖励联 B3。改名冲突和周期重置可重放 |
| JourneyKills,SharedCollectBoxes,RubyChests | 12 | 无等价专表 / 29–30、68–69 只作需求对照 | B6 远征记录、账号收集箱槽位、宝箱周期各自校验；B4 恢复不另写，空数组与缺失分开 |
| BattlePass,Seasons,BladeSong | 123 | 无等价专表 / 59–60 是活动配置而非玩家进度 | B6 按账号/赛季与绑定角色校验，转换、资格与发放记录同事务，B7 开关不能覆盖玩家领取状态 |
| DevilServices,RoomControl,PcRoomClaims | 24 | 无明示列 / 43–45、53–54、65 | B6 服务时段、账号额外额度、每日领取；B7 全局规则与角色覆盖并非同一对象，B3 扣款联动。按各自业务日验重，禁止一律按零点 |

动态键中 3 条归 `s9_account_cargo`（`Items/Attributes/Gold`），157 条指向 `s9_character_domain`。后者是待拆容器，不是 157 个确定的物理列。仅扫描 `Persistence` 的限定访问会漏掉其它目录、匿名对象初值与常量键，反向补录方式如下：

- [创角键表](entry.md)逐项核对 27 个键，9 个无同名动态记录：坐标 4、决斗履历 4、`fatigue_day`。另外 `last_public_town`、`quest_reward_receipts`、权益用量和剧情恢复状态等按真实消费者核对。**不把同名当等价**，例如 `CharStore.ExpertJobs.cs:exp` 不是主角色经验，`CharStore.AccountCargoItems.cs:Gold` 不是角色 `gold`。
- 版本方案：B1 的角色行、名册容量、排序头各守自己的版本；B2 角色成长、技能、任务与位置按写入边界校验修订，文档型数据另带格式版本并保留未知键；B3 独立余额、实例归属和槽位锁定后校验版本；B4–B7 按作用域、周期与业务键唯一。旧版本写入、新格式不可解、同键异载荷一律不覆盖。跨域写使用[同一 B0 UoW](../MySQLB0ImplementationContract.md#L63-L99)，不创建多份修订真源。
- 参考不足部分不删本项目能力：GM 操作员、审计、备份与 PVF、运营配置等不能强塞进玩家 T0；对照表中无 T0 的条目由对应批次先定义权限和存储，未通过前关闭。所有 GM 写操作必须能关联已认证操作者、目标、原因、请求与结果；页面传来的操作者名称不构成身份。跨域发放按目标验重，读写和主机控制均不开放任意转发。

## P1 交接

1. **先后**：冻结账号/角色/实例/槽位、修订、业务回执、锁序和初始化版本；补 B1 仅身份角色的升级判据与 C5/C6 配套设计。再分别做 B2 成长、任务与 B3 钱包、背包、装备、仓库的真库测试。B2/B3 能单测不代表 C4 已可用。
2. **配套**：按 E1–E13 对齐普通入口的必需依赖，覆盖 B4 邮件、B5 关系、B6 周期与奖励、B7 规则的实际子集及 C7/C3/断线清理。先验证只读装载、候选变更、提交后构包和重启回读，进入路径缺任何必要域仍拒绝。C135 另验资格来源，不因 B1 有改名仓储而打开。
3. **互斥**：按参考库换成 32 槽、重建排序、整份角色 JSON、旧文件回退、第二套在线注册或 GM 直写均不采纳。**独立**：单机界面优化可另行排期；本次不改宿主和 UI。

## 复核

```powershell
python Tools/StorageAudit/audit_p0.py
python Tools/StorageAudit/audit_p0.py --reference artifacts/DNF100SP
```

首条仅查仓库内对账主键、T0 根与叶数、创角键和文档引用；第二条额外核验本地参考快照、DDL ↔ CSV 的定义和顺序、GM 记录 ↔ 页面调用位置。不安装依赖，不执行 SQL 或 JS。参考包不在仓库时第一条仍可运行。静态覆盖不能证明接口可用、SQL 等价、事务原子或游戏内验收通过。
