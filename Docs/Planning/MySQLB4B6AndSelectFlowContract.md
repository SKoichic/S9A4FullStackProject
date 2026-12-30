# MySQL B2/B3 余项、B4–B6 与选角退出回读契约

> 迁移版本 6–9 新增 **17 张表**（1 + 2 + 8 + 6），目标库共 48 张实建表。显式 MySQL 复用入城包和城镇分派，临时视图不读写旧存档。入城后目前只接入引导任务 3145 的接取、退出位置和合法公共城镇的保存，**不代表全量玩法持久化**。默认模式仍为 `local-file`。见[总计划](MySQLMigrationAndDualLauncherPlan.md)与 [P0 对账](P0/README.md)。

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
- `SaveCharacterExitAsync` 使用选角或最近一次已提交命令返回的 B2 快照；按账号→角色→状态→文档顺序加锁，状态与文档各自 CAS。实际位置与 `last_public_town` 分开：只接受本角色经频道、阶段、等级、任务和可行走区校验的公共位置，登录房或副本坐标不能替代公共位置。仅合并变化的已知字段，保留未知字段，不降级覆盖未知版本。文档冲突整笔回滚。
- C7 成功保存且名册仍可访问才发 ACK7、N2、N1363；领域冲突只发失败并保留原会话阶段。C3 领域冲突拒绝并释放视图；断线尽力保存并记录异常，提交结果未知不从连接清理重复执行。旧会话不能自动提升期望修订覆盖新状态。

## 4. 验证

- Windows 上先按仓库约定编译 Release，再用 PowerShell 7.6+ 在根目录执行 `pwsh -NoProfile -File .\Tools\BuildScripts\TestMySqlStorage.ps1 -MySqlRoot <MySQL 8.4 发行目录>`。[回归脚本](../../Tools/BuildScripts/TestMySqlStorage.ps1)只使用自建临时数据目录和随机回环端口，核对实例目录后依次执行目录检查和 B0–B6 真库自测，不连接现有业务库。
- B4–B6 包括删角保护、忙时拒绝、引导接取与重选、旧修订 C7/C3 拒绝、公共位置文档冲突回滚、重建运行期及奖励幂等。内存流构包验证不替代用户真实客户端验收。
- 待补：引导完成或放弃与经验、背包、奖励的同事务处理；其余任务、装备、疲劳等玩法写回；C135 资格与关系更新；拍卖、交易、公会仓库与排名、婚礼、宠物协议、B7/B8。B8 前不开放 GM 业务。
