# MySQL B2/B3 余项、B4–B6 与选角退出回读契约

> **2026-12-31 重启迁移**：暂停已解除。方向修正为 **MySQL 唯一权威存储、逐步摒弃 CharStore/FileDb 临时视图**：已完成会话写穿与退出回彻（见 [B2/B3 契约 §6](MySQLB2B3DomainContract.md#6-会话写穿与退出回彻2026-12-31)），原实机问题的持久化层已修复；本轮补齐账号金库回彻（`SyncAccountCargoAsync`）。剩余仍依赖 CharStore/FileDb 视图的 B0–B6 协议路径清单、归档规则与后续批次见 [B0–B6 协议视图缺口盘点](MySQLB0B6ProtocolViewGapInventory.md)。

> 迁移版本 6–9 新增 **17 张表**（1 + 2 + 8 + 6），目标库共 48 张实建表。显式 MySQL 复用入城包和城镇分派，临时视图不读写旧存档；已接入 3145 接取、目标房进度、放弃与交付，教程完成标记、药水和 7115 固定金币，以及退出位置和合法公共城镇，**不代表全量玩法持久化**。默认模式仍为 `local-file`。见[总计划](MySQLMigrationAndDualLauncherPlan.md)与 [P0 对账](P0/README.md)。

## 1. 迁移（0006–0009，未改 0001–0005）

- [0006_b2b3_remaining.sql](../../Server/DNFServer/Persistence/Storage/Migrations/0006_b2b3_remaining.sql)
  - `s9_character_pets`：`instance_id` 主键，`(character_id, slot_index)` 唯一，`pet_id`、`level 1–200`、`exp`、`attributes JSON`、修订；实例号来自 `b3.pets/instance` 序列。
- [0007_b4_mail.sql](../../Server/DNFServer/Persistence/Storage/Migrations/0007_b4_mail.sql)
  - `s9_character_mails`：`(character_id, mail_id)` 主键、`(character_id, mail_key)` 唯一，发件人/标题/正文/创建与过期 Unix 秒、已读/收藏/删除标志、修订。
  - `s9_mail_attachments`：`(character_id, mail_id, attachment_index)` 主键，`kind ∈ {item, gold, cera}`，物品附件带 `attributes`，领取标记/时间/领取角色/修订。
  - 投递与领取幂等复用 B0 `s9_receipts`（scope `b4.mail` / `b4.claim`），`b4.mail/mail_id` 序列分配邮件号。
- [0008_b5_relations.sql](../../Server/DNFServer/Persistence/Storage/Migrations/0008_b5_relations.sql)
  - `s9_guilds`、`s9_guild_members`（角色唯一公会，`master/officer/member`，周/总贡献）、`s9_guild_applications`（每角色一条待审）、`s9_guild_cargo_state`（容量 8–56）、`s9_character_friends`、`s9_account_blocks`、`s9_marriage_records`（状态 0–4、戒指 0–4、聚合 JSON）、`s9_marriage_active_members`（有效关系占用）。
- [0009_b6_progress_rewards.sql](../../Server/DNFServer/Persistence/Storage/Migrations/0009_b6_progress_rewards.sql)
  - `s9_character_fatigue`（UTC+8 06:00 游戏日键、余额 ≤ 上限）、`s9_character_duel_records`（初始 20/5000/100/0）、`s9_account_tutorial_flags`、`s9_adventure_groups`（登录日/名称唯一键）、`s9_character_counters`（`counter_key + period_key`）、`s9_character_reward_receipts`（`receipt_key` + 载荷哈希 + JSON）。

## 2. 仓储与不变量

- **迁移完整性与升级**：`MySqlSchemaContract` 按嵌入的 0001–0009 SQL 核对列类型、可空、默认值、排序规则、声明索引、外键、启用的 CHECK，并拒绝额外列、外键或唯一索引；外键自动创建的非唯一索引允许存在。失败时不登记对应迁移。`MySqlLegacyBootstrap` 按迁移 4/5/9 的应用时间与角色创建时间判定资格，只补完整缺失批次；B1-only 补 B2/B3/B6，已有 B2/B3 只补 B6；部分缺失或升级后空洞拒绝，不上调已有账号点券或仓库容量。迁移命令只负责 schema；服务端 `run` 在取得运行租约、开放端口前用运行账号补齐。可用 `mysql-b0-legacy-complete` 独立执行数据补齐，不给 DDL 账号追加写权限。

- B2/B3 余项：`MySqlB3Repository` 增加 `TransferCharacterItemToAccountCargoAsync` / `TransferAccountItemToCharacterAsync`（同一实例 ID 在两表间迁移、保留属性与数量、修订 +1、槽位容量校验）与 `AddCharacterPetAsync` / `RemoveCharacterPetAsync` / `LoadCharacterPetsAsync`。
- B4：`MySqlMailRepository`
  - `SendMailAsync`：同一角色 `deliveryKey` 同载荷返回原邮件且 `Created=false`，异载荷报 `mail_delivery_conflict`；发送与回执同事务。
  - `ClaimAttachmentAsync`：物品自动找第一个空背包槽，币种走 B3 钱包调整；领取、附件/邮件修订与领取回执同事务；同 `requestKey` 重放返回原邮件不再增发；已领/过期/删除分别报错。
  - `SetMailFlagsAsync`：已读/收藏/删除修订 CAS；有未领附件禁止删除（`mail_unclaimed_attachments`）。`LoadMailboxAsync` 返回未删除列表与未读计数。
- B5：`MySqlB5Repository`
  - 公会：创建扣 300000 金币、名称大小写不敏感唯一、会长成员与仓库状态同事务；申请/审批（容量与审批权限）、改职、捐赠（扣金币入周/总贡献与公会仓库金币）、退会（会长有成员时须先转让，最后一人退会解散）。
  - 好友（上限 50）、账号黑名单（增删与快照）。
  - 婚姻：同账号、不同角色、非同职业、双方 30 级；状态 1–4 的活跃关系占用 `s9_marriage_active_members`，状态更新/分离按修订 CAS；状态 4 必须有婚礼时间。
- B6：`MySqlB6Repository`
  - 疲劳按 `CharStore.FatigueDay` 计算，06:00 UTC+8 跨日仅补满一次；时钟回拨不倒退；消耗/恢复按修订 CAS 且限制在 `0..limit`。
  - 账号教程标记幂等；冒险团登录日按账号每日仅加一次，名称 1–16 字节 GB18030 且规范化唯一。
  - 计数按 `(character, counterKey, periodKey)` 有上限调整；奖励 `GrantRewardAsync` 以 `receiptKey` 防重（同载荷返回原结果，异载荷报 `reward_receipt_conflict`），物品/金币/点券与回执同事务；背包满时不写回执并报 `inventory_full`。
  - 引导任务 6404：已完成且无回执时发放 `490014161 ×2`；满包保持待补。满级邮件：Lv.100 选角时发送一次 `level100-highest`（6 格附件），重复选角不重发。
- 创角事务：`StorageRuntime.CreateCharacterAsync` 在 B1/B2/B3 之后追加 B6 初始化（疲劳 156 与当日键、决斗履历 20/5000/100/0），失败整笔回滚。

### 删除保护

- B1 按名和按 ID 删除共用 `DeleteCharacterIdentityAsync`，先锁账号和角色并确认归属，再检查 B5 会长或会员、活跃婚姻记录或成员占用、B4 未删且未过期的待领附件。命中分别报 `character_in_guild`、`character_marriage_active`、`character_mail_pending`，不先动名字、排序或资产。加入公会审批按角色 ID 顺序先锁双方，再锁公会和申请。退会、分离及领取仍走各自命令，不由删角隐式代办。
- 单角色视图被占用时 C6 拒绝；选中期间的建角、删角和排序不进入旧分派。C5 建角后若新角色已不在名册，拒绝而非返回线号 0。没有新增销号命令；有角色的账号仍受 `fk_s9_characters_account ON DELETE RESTRICT` 保护。未覆盖未来销号的多角色、跨账号资产、历史保留与审计策略。

## 3. 选角 / 退出 / 重启回读

- `StorageRuntime.SelectCharacterAsync(account, characterId, now)`：
  1. 单个受租约 UoW 内锁定账号（有效且无生效封禁）、角色归属与职业可进；执行成长校正（等级只升不降）、疲劳跨日补满、冒险团账号登录日、引导任务 6404 补发（满包跳过不阻断）。
  2. 若角色 Lv.100，幂等投递满级邮件。
  3. 提交后按域仓储读取完整快照：B1 角色、B2 成长/位置/技能/任务/文档、B3 资产与宠物、B4 收件箱、B5 公会/好友/黑名单/婚姻、B6 疲劳/决斗/教程标记/冒险团/计数器。
  4. 失败时不发布会话；跨账号角色报 `character_not_found`。
- C4 校验认证、名册阶段与 `wireIds` 线号。先取得唯一视图使用权，忙时 `Fail(20)`，不产生登录日和奖励副作用。提交后核对选中角色仍与名册一致，再建立 `CharStore.MySqlSessionView`。复用 `SelectBurstAsync`/`TownBurstAsync`；ACK4 长度 `221+9n`，普通频道起点为赛丽亚房间 38/1/450/234。名册 N2 后发 N1363，C1436 预查、C1430 确认冒险团名。C135 仍拒绝。
- C31/3145 沿用现有资格检查；通过后，`AcceptEntryQuestAsync` 在租约事务中按会话 B2 修订追加一条已接任务。提交后更新快照再发送成功通知；重复接取不增加修订。不会将临时视图的其他任务批量写回，未将涉及借物、阵营、宠物的其他接取套用此命令。
- C32 在已选 MySQL 会话仅支持放弃 3145：通过既有不可放弃规则检查后，按快照状态修订删除 accepted 行并提交，再同步视图并按原顺序发 ACK32、N345、N561/342、N21。其他任务在此边界发 `Fail(7)`，不把唯一视图的伪成功当持久化。放弃后可再次 C31；重复 C32 返回失败，不写新修订。
- 3145 仅在现有剧情分派确认副本 3、目标房 76126 的清房证据后写 `entry_quest_3145` 版本文档；重选恢复进度，放弃清除进度。C34 复用普通任务奖励算法和原包序，按 B2 修订及文档 CAS、B3 槽位/物品修订，在同一事务中提交完成状态、经验/等级/自动技能、应发物品或币及 B6 回执。当前 3145 资源不发金币；临时视图的其他战斗经验不会合并进任务奖励。无进度、背包不足、占位冲突或重复提交不重复发奖。
- 教程标记先按 B2 状态修订写 `tutorial_finished`，再发教程 N31 或 C42 返回成功；C46 的既有完成判定保留。C143/flag38 在合格教程房间发放 `8474 ×1`，与版本化角色凭据同事务，满包后可重试；C44 对该药水做单槽扣减，领取凭据不清除。7115 C43 固定金币只接受已有房间击杀证据的 415（18）和 421（17），按本次入场和掉落键防重；未迁的活动掉落不借该路径写回。
- B4 发件者 ID 和 Unix 写入时间在写库前校验。B6 新通用回执摘要覆盖实际物品 ID、数量、属性和两种货币；旧格式只兼容唯一原有运行期发行者 6404 的固定载荷，防止已发奖励重新发放。
- `SaveCharacterExitAsync` 使用选角或最近一次已提交命令返回的 B2 快照；按账号→角色→状态→文档顺序加锁，状态与文档各自 CAS。实际位置与 `last_public_town` 分开：只接受本角色经频道、阶段、等级、任务和可行走区校验的公共位置，登录房或副本坐标不能替代公共位置。仅合并变化的已知字段，保留未知字段，不降级覆盖未知版本。文档冲突整笔回滚。
- C7 成功保存且名册仍可访问才发 ACK7、N2、N1363；领域冲突只发失败并保留原会话阶段。C3 领域冲突拒绝并释放视图；断线尽力保存并记录异常，提交结果未知不从连接清理重复执行。旧会话不能自动提升期望修订覆盖新状态。

- **B6 直写（2026-12-31 二/三批）**：`StorageSessionB6Direct.cs` 在 `CommitCharacterState` 提交点同步比对 `fatigue`、`duel_*` 与 `DungeonCounts` 的 26 个计数字段，写入 `s9_character_fatigue`/`s9_character_duel_records`/`s9_character_counters`（协议应答前落库，回彻保留兜底）；计数器映射表在 `StorageSessionCounters.cs`（日/周四/周六 prey 周三类周期键），选角由快照回播当前周期计数。op143 scope=1 账号指引标志先 `SetAccountTutorialFlagAsync` 提交再应答。`CharStore.DailyFatigue.cs` 已归档，纯规则在 `Persistence/FatigueRules.cs`。奖励回执 `GrantRewardAsync` 尚未接入玩法。

## 4. 验证

- Windows 上先按仓库约定编译 Release，再用 PowerShell 7.6+ 在根目录执行 `pwsh -NoProfile -File .\Tools\BuildScripts\TestMySqlStorage.ps1 -MySqlRoot <MySQL 8.4 发行目录>`。[回归脚本](../../Tools/BuildScripts/TestMySqlStorage.ps1)只使用自建临时数据目录和随机回环端口，核对实例目录后依次执行目录检查和 B0–B6 真库自测，不连接现有业务库。
- B0 10 项包括迁移与结构漂移、失败不登记未来迁移、历史缺口、旧库按 1–3→4–6→7–9 升级补齐与不重复补发；B1 11 项、B2/B3 9 项、B4–B6 7 项继续覆盖身份、资产、选角、放弃/重接、教程重放、退出冲突与奖励幂等。内存流构包与直接调用同方法不能替代真实客户端验收。
- 待补：其他任务和普通副本战斗/活动掉落、装备与背包其他操作、疲劳等玩法写回；C135 资格与关系更新；拍卖、交易、公会仓库与排名、婚礼、宠物协议、B7/B8。B8 前不开放 GM 业务。
