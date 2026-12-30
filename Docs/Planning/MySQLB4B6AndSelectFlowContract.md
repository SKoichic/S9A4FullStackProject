# MySQL B2/B3 余项、B4–B6 与选角退出回读契约

> 状态：2026-12-30 完成迁移版本 6–9（新增 22 张表，共 48 张实建表）、B2/B3 余项（宠物实例、账号仓库双向转移）、B4 邮件与附件领取、B5 公会/好友/黑名单/婚姻基础关系、B6 疲劳/教程标记/冒险团登录日/计数器/奖励回执，以及 MySQL 模式 op4 选角事务、op7/C3 退出保存和重启回读。此后接入真实客户端入城所需的最小运行期桥接：选角时用 MySQL 快照构造进程内旧版角色视图，复用既有 `SelectBurst`/`TownBurst` 与城镇分派完成进城镇、接受引导任务和城镇心跳；名册补发 N1363 并支持 C1436/C1430 冒险团命名；服务端启动按配置初始化 `Data/Pvf/Script.pvf`。真实 MySQL 8.4 临时实例自测 `mysql-b4-b6-selftest` 6/6 通过（含名册 N1363/冒险团命名、入城突发帧与返回名册清理、退出位置与 `last_public_town` 落库），B0 9/9、B1 11/11、B2/B3 9/9 回归通过；`TestLocalLauncher.ps1` 通过。**边界**：入城后的玩法运行在进程内视图上，除退出/返回名册保存的 B2 位置与 `last_public_town` 文档外，任务/物品/等级/疲劳等本次会话内变更尚未回写 MySQL（B7/B8 再收口），不应视为已持久化；真实客户端画面与操作仍需用户验收；op135 改名、拍卖/交易/公会仓库存取/婚姻预约与婚礼/黑名单改名联动、B7/B8 未开放；默认模式仍为 `local-file`。见 [总计划](MySQLMigrationAndDualLauncherPlan.md) 与 [P0 对账](../P0/README.md)。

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

## 3. 选角 / 退出 / 重启回读

- `StorageRuntime.SelectCharacterAsync(account, characterId, now)`：
  1. 单个受租约 UoW 内锁定账号（有效且无生效封禁）、角色归属与职业可进；执行成长校正（等级只升不降）、疲劳跨日补满、冒险团账号登录日、引导任务 6404 补发（满包跳过不阻断）。
  2. 若角色 Lv.100，幂等投递满级邮件。
  3. 提交后按域仓储读取完整快照：B1 角色、B2 成长/位置/技能/任务/文档、B3 资产与宠物、B4 收件箱、B5 公会/好友/黑名单/婚姻、B6 疲劳/决斗/教程标记/冒险团/计数器。
  4. 失败时不发布会话；跨账号角色报 `character_not_found`。
- `StorageRuntime.SaveCharacterExitAsync(account, characterId, town, area, x, y, dir)`：同一 UoW 更新 B2 `s9_character_state` 位置并写版本化文档 `last_public_town`（Town/Area/X/Y/Dir），供退出与重启回读。
- 游戏会话（显式 MySQL）：op4 校验 `Authed`、`CharacterList`、未选中与当前 `wireIds` 线序号，调用选角事务并取得 `s9_character_documents.last_public_town`。随后在进程内构造单角色旧版视图（`CharStore.MySqlSessionView`，不读写 `store.json`，`SaveFile` 仅改内存视图），复用既有 `SelectBurstAsync`/`TownBurstAsync` 发送完整入城序列；`ACK4` 为 `221+9n` 字节（写入创建时间、角色 ID、已耗/上限疲劳、普通频道初始城镇 38 与权益行），入城起点与旧版一致为赛丽亚房间 38/1/450/234。入城期间除 op3/op7/op135 外的请求交既有城镇分派处理；op135 显式 `Fail(20)`。op7 返回名册、op3 退出和断线都会先把当前 B2 位置与 `last_public_town` 写入 MySQL，再清理内存视图并（op7）发送 `ACK7` 与 N2 名册。名册每次发送 N2 后附带 N1363（无冒险团名为空串以触发创建弹窗），C1436 只读校验名称、C1430 确认后写入 `s9_adventure_groups`；账号尚无冒险团行时确认会创建首行。

## 4. 验证

- 临时 MySQL 8.4.13.1（端口 33410，使用后已停止并清理）执行：
  - `mysql-b4-b6-selftest`：6/6（B2/B3 余项、B4 邮件投递/领取幂等与过期、B5 公会/好友/黑名单/婚姻、B6 疲劳跨日/教程/冒险团/计数器/奖励与 6404、选角退出重启回读与满级邮件、名册冒险团 N1363/命名 + 完整入城突发帧 + 返回名册清理与位置落库）。
  - 回归：`mysql-b0-selftest` 9/9、`mysql-b1-selftest` 11/11、`mysql-b2-b3-selftest` 9/9。
  - 构建：服务端 Release 0 警告 0 错误。
  - 静态：`audit_persistence.py`（32 文件/100 行/106 次写入）、`build_t0_catalog.py --check`（486/160）、`audit_p0.py`（101 调用/161 链接）、`audit_opcodes.py`（`MISSING 0`）通过。
- 未验证/后续：真实客户端入城画面与操作验收；入城后各玩法变更回写 MySQL（当前仅退出位置与 `last_public_town` 持久化）；op135 改名（资格来源、扣费、保留名与 B5 联动）；账号仓库物品在角色删除/转移的 B8 收口；公会仓库存取、公会等级/排名、婚姻预约/婚礼/礼金、拍卖与玩家交易、宠物序列协议、B7 运营/GM；旧 `local-file` 仍为默认。
