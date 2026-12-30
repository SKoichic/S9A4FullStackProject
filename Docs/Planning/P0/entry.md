# P0 · 从创角到进城：op4 的状态和事务边界

**结论：先改创角事务，再做只读装载和选角计划，最后才接网络。** 仅有 B1 名册不能合成一份空角色。普通频道也会触发邮件、社交、活动和运营规则。B2/B3 可以先在隔离库验证，不以发送成功包作为阶段目标。下文「当前」是源码行为，「目标」「验收」是 P1 约束，不是已经执行的测试。退出和改名另见[配套清单](exit-rename.md)。

## 1. 入站与身份

- [连接分流](../../../Server/DNFServer/Game/Systems/GameServer.cs#L251-L271)：显式 MySQL 进入 [B1 独立循环](../../../Server/DNFServer/Game/Systems/GameServer.MySql.cs#L59-L160) 后直接返回。C4、C135 目前固定回 `class=1, op=原号, Fail(20)`，C7/C63/C1715 等落未支持分支；`finally` 仅清 `Stream`。不能只改一个 `case` 再跳进旧循环；[旧写口](../../../Server/DNFServer/Persistence/CharStore.cs#L305-L324) 在此模式禁止，旧文件模式则先发布内存、120ms 后尝试落盘。
- [Wire](../../../Server/DNFServer/Network/Wire.cs#L49-L105) 校验帧长与校验和，C→S 头 13 字节；[本地 C4](../../../Server/DNFServer/Game/Systems/GameServer.cs#L3639-L3679) 从包体偏移 0 读小端 U16 **名册线序号**。这里只证实消费 2 字节，未证实只允许 2 字节或所有版本尾部；两条循环均按 op 分派，不能声称已校验请求 class。P1 须用匹配版本消费者/合规样本确认 class、全长及条件尾，截断、未知格式不得进入事务。本地未认证 `Fail(1)` 并走登录重试，越界、越权、失效角色、禁用职业 `Fail(20)`；[失败体](../../../Server/DNFServer/Network/Packets.cs#L10897-L10900) 为 `00 code 00`。
- [B1 名册](../../../Server/DNFServer/Network/Packets.MySql.cs#L8-L42) 以 `DisplayCharacters` 顺序编码下标，成功发 N2 后才重建连接内 `wireIds`。C295 成功[只 ACK](../../../Server/DNFServer/Game/Systems/GameServer.MySql.cs#L346-L368)，[原实现也要求](../../../Server/DNFServer/Game/Systems/RosterOrder.cs#L111-L118)下次名册 N2 前保持线号。**不能拿最新排序、slot_index 或角色 ID 代替线号**。C5 ACK 也是下一张名册的序号；[现有查找](../../../Server/DNFServer/Game/Systems/GameServer.MySql.cs#L291-L306) 的值元组 `FirstOrDefault` 未命中会给 `index=0`，`<0` 捕获不到。P1 测创建提交后角色已被删，不得误指首行。
- 目标：只在认证且处于 `CharacterList`、未选角、线序列属于本连接当前身份时解析；换线跳过名册不能猜索引，需补齐可信映射或拒绝并重取。按映射出的角色 ID 在事务内复核账号有效、封禁、归属、角色存在、[职业可进](../../../Server/DNFServer/Game/Systems/ModCareers.cs#L16-L35)、频道与在线互斥。`CheckAccountAccessAsync` 和 `LoadRosterAsync` 的独立读不能替代写事务内复核。成功选角后限制重复 C4 与名册写入口；不能用 C8 直接清 `Selected` 跳过退角。

## 2. 创角基线：27 个初始化键

以 [NewState](../../../Server/DNFServer/Persistence/CharStore.cs#L849-L885) 及[本地创建](../../../Server/DNFServer/Persistence/CharStore.cs#L3095-L3125)为准。下表的键名逐项对照 [T0](../../../Tools/StorageAudit/t0-persistence-catalog.json) 的 `Characters[*].StateJson`；「补」为 160 条动态记录中**没有同名键**，不是把所有同名键都当成语义匹配。特别是 `skills/sp_spent` 可命中 GM 文件、`exp` 还可指副职业；定位应带来源、路径和作用域。

| 初始化键 | 唯一权威与初值 | 关联读写与验收 |
| --- | --- | --- |
| job,grow_type,level,created | B1 `s9_characters` 的现有列，创角分支经 NormalizeCareer，等级 1；创建时间用 created_at_utc 转 Unix 秒。B2 是转职/升级命令方，沿同一行 revision 更新，不另存可写副本 | 名册 Job/GrowType/Level 各 U8；校验宽度、角色 ID 1–65535、时间边界和重登一致，不能用重登时间补生日 |
| exp | B2 角色经验，`TotalExpForLevel(level)`；与等级同事务 | [AddExp 与阈值](../../../Server/DNFServer/Persistence/CharStore.cs#L3327-L3357)：选角只对经验推算等级更高者执行增量 0 校正，最高 100，不反向降级 |
| town_id,area_id,pos_x,pos_y | 补；B2 初始兼容值 38/0/1677/222，非最后公共城镇 | 频道落点、公共区记忆、客户端过门是三件事，详见下节。不得把初始化坐标当恢复点 |
| gold | B3 角色金币，0；与账号金库 Gold 分开 | N13 主包非负；存取两端同事务，溢出拒绝 |
| cera | B3 账号钱包 `AccountCera`，初始镜像 0 **不代表最终余额** | 每次真正新建角色 `max(旧余额, 1000000)`，高于不扣；删除保留，删后重建可补，重登/重试绝不补。负变动另核对 B6 战令，见 [StageAccountCera](../../../Server/DNFServer/Persistence/CharStore.cs#L256-L303) |
| duel_grade,duel_win_point,duel_wins,duel_losses | 补；B6 角色决斗履历，初始 20/5000/100/0，见[常量](../../../Server/DNFServer/Game/Activities03/CharStore.Duel.cs#L26-L28) | 与 B2 决斗技能分开；普通城镇也会 SyncDuelWinPoint，重登不重置 |
| fatigue,fatigue_day | B6 角色当日余额 156；`fatigue_day` 补，UTC+8 06:00 切日 | ACK4/N36 同一时间快照；上限、权益用量、日任务一起核对，不能用服务器自然日 |
| tutorial_finished | B2 角色教程 false；不等同 B6 账号 AccountTutorialFlags | ACK4 尾标记与 N715 分别测试，换角色不串 |
| accepted_quests,completed_quests | B2 角色任务两空集，完成/计数/分支需保序保未知项；共享任务单独按账号归属 | 不把条件过滤后的客户端可见列表保存回库；任务奖励必须带回执 |
| skills,sp_spent | B2 `SkillBranches.Initial(growType,level,job)`、0；技能等级、槽位、SP/TP、折扣标志和决斗套分开 | 跨档重定价、过期退款、重复登录、未建立决斗套均需验证 |
| equipment | B3 [CreationEquipment](../../../Server/DNFServer/Persistence/CharStore.CreationEquipment.Pvf.cs#L8-L18) 按职业与分支生成实例和穿戴位置 | 不等于 [EnsureStarterEquipment](../../../Server/DNFServer/Persistence/CharStore.cs#L1063-L1089) 的旧档缺键补齐。主动脱空、损坏、缺失、从未初始化须区分，不可根据 0 行装备补发 |
| inventory,avatar_inventory,inventory_expansion_stage | B3 背包、装扮栏初始为空，扩展 0；账号晶体/灵魂在创角时投影 | [StageAccountCubes](../../../Server/DNFServer/Persistence/CharStore.AccountCubes.cs#L105-L139) 按差额结算，创建和删除不改账号总量；同一实例不可在背包和穿戴同时拥有 |
| personal_cargo_expansion_stage | B3 个人仓库 16 阶，[8+16×16=264](../../../Server/DNFServer/Persistence/CharStore.cs#L2468-L2479) 格 | N13 容器 2 与账号容器 12 不串；空仓不代表未开通 |

**账号仓库数字冲突**：创角另处理 `AccountCargoCapacity`，取已有值与 `32+(AccountCargoSales.Length-1)×8` 较大者。[销售表](../../../Server/DNFServer/Persistence/CharStore.AccountCargo.cs#L15-L16) 当前 27 项，即 **240**，非创角注释的 248。P1 默认按公式保行为，覆盖低于 240、等于 240、已有 248 不降级；若要改规则须另确认，不因参考表或注释改数值。

**前置迁移**：[B1 当前提交边界](../../../Server/DNFServer/Persistence/Storage/StorageRuntimeRoster.cs#L42-L63)只做身份。新建须在调用仓储后、同一个 `CommitAsync` 前写 B2/B3 及必要初值、初始化版本和业务回执。对已有 B1 仅身份角色，在升级时按可证明的旧版本与初始化标记明确一次性补建策略；不能从「无物品」「低点券」反推要补发。部分存在或版本不明须报错隔离。C6 同时核对婚约、活动限制、邮件/交易托管、子表清除及账号资产保留，不让升级后继续裸删身份。

## 3. 顺着一次普通选角查写点

下表列出主路径与会改变存档的代表分支，非所有玩法的调用图。每个步骤的失败测试都要同时核对库、会话、通知；「待办」只允许对业务上可延后的工作使用，不能绕过必需依赖。

| 阶段 / 现有入口 | 读写与目标归属 | 失败或重放的验收条件 |
| --- | --- | --- |
| E1 [帧外层](../../../Server/DNFServer/Game/Systems/GameServer.ClientFrame.cs#L8-L41)、[前置路由](../../../Server/DNFServer/Game/Systems/GameServer.cs#L2898-L2909) | 旧帧先过 `_testCommandGate`、疲劳刷新与票据投影，清房间、临时交互；B1 不经过此入口。沿用现有会话串行和 `SendLock`，不加第二份在线表 | 两连接争同角色只有一个胜者；失败不能清旧连接、改临时状态或向其他人广播 |
| E2 [频道判断](../../../Server/DNFServer/Game/Systems/GameServer.cs#L3674-L3716) | B6 [刃影转常规](../../../Server/DNFServer/Game/Systems/BladeSongRestrictions.cs#L265-L282)可能先写 converted/reason/time；帝国竞技场看等级，远征/次元/启示看任务，特殊频道检查限制 | 先以转换候选判定再提交；原流程有拒绝前写入的可能，若需独立到期转换，单列命令和回执。未支持频道在成功前拒绝，不套普通城镇 |
| E3 [在线注册](../../../Server/DNFServer/Game/Systems/GameServer.cs#L71-L85) | `_online.TryAdd` 后调用 [MarkAradConnection](../../../Server/DNFServer/Persistence/CharStore.Arad.cs#L37-L67)，首连/断开能推进战局、移除普通战斗、写冒险团 B6；不是纯缓存 | 同账号两角色连退，首连和末退语义不丢。禁止把未提交对象先放入可广播的 `_online` |
| E4 [装备、经验、技能](../../../Server/DNFServer/Game/Systems/GameServer.cs#L3717-L3738) | B2 [成长修正](../../../Server/DNFServer/Persistence/CharStore.Growth.cs#L141-L244)依赖 B3 `PremiumExpirations` 类型 27、技能下限、前置、觉醒折扣、槽 255 修复；后续还有 [ExpireSkillMaster](../../../Server/DNFServer/Persistence/CharStore.SkillCompat.cs#L42-L91) | 同一时刻判定，到账 SP 只退一次；先重计再补免费技能，不能把 PvE 覆写已有 PvP。B3 快照修正不清合法的锁和换装引用 |
| E5 [剧情与任务](../../../Server/DNFServer/Game/Systems/GameServer.cs#L3738-L3756) | B2 `EpicQuests.AddNextSteps`、[保存时合并](../../../Server/DNFServer/Game/Systems/GameServer.cs#L575-L595)、移除真实已完成与重复项；[狩猎恢复](../../../Server/DNFServer/Game/Systems/LevelStory.HuntResume.cs#L30-L41)可执行交任务；[账号同步](../../../Server/DNFServer/GameWorld/WorldTreeStory.cs#L48-L61)跨角色合并共享完成、活动回执和故事簿 | 资格暂不满足的已接任务不丢。满包不消耗未兑计数；与另一角色并发交付不重复。进入阶段要区分无变化和 CAS 失败，不把 `null` 一概视为成功 |
| E6 [任务 6404](../../../Server/DNFServer/Game/Systems/GuideQuestRewards.cs#L5-L18) | B2 已完成且无 `quest_reward_receipts[6404]` → B3 物品 490014161 ×2，B6 领奖凭证与入包同事务 | 满包保留待补、不得写成功凭证；补后断线、并发补偿、客户端重试均不增发；同键异载荷拒绝 |
| E7 [权益](../../../Server/DNFServer/GmWeb/GmPanelRates.Perks.cs#L82-L118)、[疲劳日](../../../Server/DNFServer/Persistence/CharStore.DailyFatigue.cs#L11-L54) | [SoloPerks.Read](../../../Server/DNFServer/Application/SoloPerks.cs#L10-L46) 现读本地版本 1，缺省 2 级、黑钻常开；B7 规则版本、B3 权益、B6 RoomControl/每日额度及余额、B2 日任务分工。限额中的 extra/baseLeft/unused/spentAboveLimit 不可丢 | 05:59:59/06:00、时钟回拨、权益调整不二次补足；旧日期缺失保留已有余额。不能把 GM 开关文件变成 MySQL 模式第二真源 |
| E8 [SelectBurst](../../../Server/DNFServer/Game/Systems/GameServer.cs#L926-L971) | ACK 后还做装扮规范化、技能过期、跨日、活动、账号及角色设置、教程、观察者、恶魔服务、次数；[邮箱提醒](../../../Server/DNFServer/Game/Systems/GameServer.Mailbox.cs#L119-L146)可能 `AlignInbox` 并保存头，归 B4 | 把决定 ACK 和首屏的写入提前到相应命令提交，不能仅复制发包函数。真实空邮箱与读取失败不同，失败不覆写、不伪造未读数 |
| E9 [TownBurst 前段](../../../Server/DNFServer/Game/Systems/GameServer.cs#L2533-L2578) | B6 团本/代号希望/剧情卡片恢复、B4 指南针和奖励投递、B3 旧碎片/矿石/勋章校正、B2 共享任务、B6 [冒险团登录日](../../../Server/DNFServer/Persistence/CharStore.Adventure.cs#L106-L117)、[满级邮件](../../../Server/DNFServer/Game/Systems/AuctionHouse.cs#L7006-L7054) | 满级投递资格、邮件附件、唯一业务键与回执不能分裂；回执存在不得再次发件。账号同日两角色仅记一次。不从空 `FileDb` 推断无待投递 |
| E10 [资产投影](../../../Server/DNFServer/Game/Systems/GameServer.cs#L2575-L2644) | B3 [NormalizeStacks](../../../Server/DNFServer/Game/Activities03/CharStore.StackMerge.cs#L45-L86) 涉背包、个人和账号仓库，旧代码分次提交。货币、装备、耐久/解封/打造、装扮、宠物、勋章、护石、玉、罗盘、称号、快捷栏、皮肤、换装和账号材料要能按版本一起装载 | 带属性、期限、装备不可错误合并；保留堆叠上限、总量、旧属性键 131072 偏移的归属。以实例和容器槽唯一约束代替裸槽号；换装/锁失效按 [CommitCharacterState](../../../Server/DNFServer/Persistence/CharStore.Gifts.cs#L225-L265) 处理 |
| E11 [城镇尾部](../../../Server/DNFServer/Game/Systems/GameServer.cs#L2644-L2682)、[婚姻](../../../Server/DNFServer/Game/Systems/GameServer.WeddingPoints.cs#L130-L146) | B6 节庆、周常、旅程、战令、802 签到和发放，B2 恢复键位，B5 公会/好友登录、团本重入、已婚心意点及卡片 | 按活动周期、账号/角色、奖励项防重；婚姻关系失效不发点。角色切换清前一角色视图，公会缓存不能在角色重建前发布 |
| E12 [分派后](../../../Server/DNFServer/Game/Systems/GameServer.cs#L2718-L2783) | 回城恢复、休息、冒险团同步、换装/锁、激活契约；[自动清理](../../../Server/DNFServer/Game/Activities03/GameServer.TownCleanup.cs#L27-L74)可能迁移误入背包的宠物、卖白装、分解蓝装和修理 | 1500ms 会话抑制不等于持久回执。先处理宠物；栏满保留，售出/分解的实例与金币材料守恒。独立动作应提交后才通知差量 |
| E13 [就绪补发](../../../Server/DNFServer/Game/Systems/GameServer.cs#L973-L1011) | [C63](../../../Server/DNFServer/Game/Systems/GameServer.cs#L3909-L3916) 或 [C1715](../../../Server/DNFServer/Game/Systems/GameServer.cs#L7500-L7516) 触发 `EntryQuestSyncPending`，含 [剧情物品补齐](../../../Server/DNFServer/Game/Systems/LevelStory.cs#L112-L121)、收集箱、邮件提醒、活动、公告与可能的传送 | 两种就绪乱序、重复、断开和重选时，不得串角色或重复补道具。C143/C1715 的初次外观刷新另有条件，不重复发区域包 |

## 4. 协议核对点（非新封包规范）

1. [成功体构造](../../../Server/DNFServer/Game/Systems/GameServer.cs#L3758-L3803) 用 246 字节模板，写 U32 创建秒（偏移 5）、U16 角色 ID（9）、U16 已耗疲劳（11）、U16 上限（13）。[BuildNativeEntryState](../../../Server/DNFServer/Game/Systems/GameServer.EntryState.cs#L7-L18) 取前 219 字节再加 11 字节含教程标记，先写初始城镇 U32（215），再由 [SelectPerks](../../../Server/DNFServer/Game/Systems/PremiumContracts.cs#L85-L111) 替换原 10 字节列表为 `1+9n`。所以包体是 **221+9n**，非日志名中的固定 246；[S→C 头](../../../Server/DNFServer/Network/Wire.cs#L49-L79) 另加 16。权益 1/2 行分别校验体长 230/239、城镇偏移随列表变化。禁止仅按模板长度截取。
2. [频道初始位置](../../../Server/DNFServer/Game/Systems/GameServer.OculusLobby.cs#L57)普通默认 38/1、450/234、方向 5；ACK4 与 N23/N24 须一致。另有 B2 `last_public_town`（Town/Area/X/Y/Dir），见[验证和写入](../../../Server/DNFServer/Game/Systems/GameServer.TownResume.cs#L12-L99)与[离房规则](../../../Server/DNFServer/Game/Systems/GameServer.TownResume.cs#L113-L138)。完成教程、普通频道、位置和任务合法才使用对应出口，不直接传回街道坐标。特殊频道逐一核对，尤其单独判断的频道与 ACK 固定偏移分支是否一致，未证实不放行。
3. 普通顺序抽查：ACK4 → N108/设置等 → N1 在角色 N2 前 → [N561 与压缩 N342 同次写、随后 N703](../../../Server/DNFServer/Game/Systems/GameServer.cs#L355-L364) → N1370/N21/N124 → N23/N24 → 角色/资产 → [键位恢复](../../../Server/DNFServer/Game/Systems/GameServer.NativeOptions.cs#L332-L362) → 公会/好友、婚姻 → N1 重连就绪 → 条件补发。穿戴依赖技能的光剑时 N19 在城镇详情 N2 前，否则稍后；装备不混入 N13 主背包。C63 还有 ACK 和 N53。决斗是 [DuelBurst](../../../Server/DNFServer/Game/Systems/GameServer.OculusLobby.cs#L15-L40) 独立序列，不能复用普通活动包。
4. B1 的 `SendMySqlAsync` 虽有同一发送锁，却没有[原发送路径](../../../Server/DNFServer/Game/Systems/GameServer.cs#L402-L439)的打造投影、压缩 N342 及连续写。接入前验证逐帧序号、压缩标志、角色切换、部分发送失败；旧 N2 名册中的占位值不能当作游戏角色投影。未做客户端实测。

## 5. P1 的事务切分与开放门槛

- **先冻结写序。** 复用 [B0 租约、事务、回执](../MySQLB0ImplementationContract.md#L63-L99)。B0 推荐序列先于业务行，但 [B1 创建](../../../Server/DNFServer/Persistence/Storage/StorageRoster.cs#L161-L205) 实际先锁账号/名册/名字再分配角色 ID。扩展必须先统一有交集的锁顺序，禁止新增相反依赖；跨账号/角色/容器按稳定键排序。已发布 0001–0003 不变。每个聚合只选一种 CAS 来源，B1 角色、容量、排序各自修订不互相替代。
- **只读预演 → 有界写事务 → 提交后发布。** 在既有串行边界下确定线号与目标，使用同一时钟和规则版本生成候选；读装载要么一致快照，要么锁定并复核涉及的所有修订，不能把多次 READ COMMITTED 普通读当一致快照。选角必须的校正、资产增减、凭证及相关名册投影在同一受租约保护的 UoW 完成；无网络等待。前置失败不发布 Selected、Roster、Phase、在线状态或成功包。成功后才安装会话并按序发送；断线清本连接，不回滚已提交资产。
- **限定独立后续命令。** 原先 ACK 之后的邮件、活动、自动处理等逐一界定是否影响首屏；需保证执行但可延后的，以同事务任务/发件箱和稳定业务键承接，领域消费端去重。不要把整段发包、后台工作塞进长事务。客户端帧序号、线序号、时间戳均不是发奖幂等键。修订冲突重读，不盲目覆盖；失租停止新写；提交结果未知先查回执与聚合，不直接重试。无合法读源不等于空值，缺依赖仍拒绝 C4。
- **必须配套验收。** 空库和升级库分别验证创角、重排后立即选择、退角重选、同账号多角色、普通房间出门、断线和重启回读；再注入账号封禁/删除竞争、未初始化与损坏行、时钟跨日、满包、重复投递、旧修订、失租、提交结果未知及发送中断。核对所有涉及域的版本、余额、任务、物品归属、回执、在线表和帧序，同时确认无旧存档读写。未达成前只测试仓储和构包，不打开游戏入口。
