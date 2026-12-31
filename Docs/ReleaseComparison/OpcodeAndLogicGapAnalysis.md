# poemtry-of-elves ↔ S9A4FullStackProject 服务端 opcode 与处理逻辑对比梳理

> 对比基准：`poemtry-of-elves/src/FreshRoot`（下称 **A**，精灵的诗歌，V34.1.6.0 客户端）与
> `S9A4FullStackProject/Server/DNFServer`（下称 **B**，S9A4 分层迁移版）。
> 两个项目均为 `net10.0` / `LangVersion 14.0` / `AssemblyName=FreshRoot` / `RootNamespace=FreshRoot` / `Npgsql 9.0.3`，
> 均为 SDK 风格默认 `.cs` glob 编译，同属一个客户端前端，仅后端目录结构与分支演进不同。
> B 基线编译已验证：`dotnet build Server/DNFServer/DNFServer.csproj -c Release` → 0 警告 0 错误。

## 1. 总量对比

| 维度 | A（FreshRoot） | B（DNFServer） | 说明 |
| --- | ---: | ---: | --- |
| `.cs` 文件总数 | 351（顶层 343） | 748 | B 多出 Activities03 / Systems 扩展等 553 个独有文件 |
| 同名 `.cs` 文件 | 195 | 195 | 31 完全一致、43 轻微差异(≥0.85)、121 显著差异(<0.85) |
| A 独有 `.cs` | 156 | — | 含 40+ 个 `GameServer.*` 处理器、CharStore 扩展、PVF/目录、资源 |
| 主分发 `DispatchCoreAsync` case | 287 | 285 | 共同 198；**A 独有 89**；B 独有 87 |
| 全局 `case <数字>`（含子命令） | 335 | 368 | A 独有 87；B 独有 120 |
| 嵌入式资源（json/json.gz/html） | 95 | 94 | **A 独有 32 个**（称号簿、徽章、皮肤仓库、自由决斗等依赖） |

**结论**：两边同源但并行演进。B 并非 A 的简化版，而是包含了大量 A 没有的活动/副本模块；
A 则包含大量 B 完全缺失的客户端实际命令（账号好友、公会客户端扩展、皮肤仓库、称号簿、徽章、自由决斗、现代团本路由等）。
因此修复方向是**按模块增量补齐 + 按 A 的协议修正逐项对齐**，不能整体覆盖 B 的文件。

## 2. 主分发结构差异

| 位置 | A | B |
| --- | --- | --- |
| 分发入口 | `GameServer.cs:2589 DispatchAsync` → `DispatchTestSerializedAsync` → `DispatchCoreAsync` | `Game/Systems/GameServer.cs:2199 DispatchAsync` → `DispatchTestSerializedAsync` → `DispatchCoreAsync` |
| 前置路由 | op195 自由决斗、`SpecialObjectiveAsync`、`RouteDuelAsync`、`HandlePendingMiangAsync`、`RouteMiangPartyAsync`、`RouteRaidLinkAsync`(16/39/654)、`RouteSpecialPartyAsync`、`RouteStoryEntryAsync`(16)、op707 `SendShopUsageAsync`、op814/1634/825 团本、op650-662 Anton、op1793/1794/1876 冒险战斗、op31-34 退役任务、装备打造 `EpicSequence` 检查 | `HandleCareerPreviewAsync`、`HandleOculusMovieAsync`、`RouteSpecialPartyAsync`、**`TryGuildAsync`**、Terranium(21/707/885)、op17/416 语音与频道文本、op650-662 Anton |
| 公会分发 | 主 switch 内 `case 67..1762` → `HandleClientGuildAsync` | 前置 `TryGuildAsync` 白名单：`67,68,74,139,140,141,153,154,155,156,158,224,303,339,733,735,1447,1448` |

B 中**完全不存在**的 A 前置路由方法：`SpecialObjectiveAsync`、`RouteDuelAsync`、`RouteMiangPartyAsync`、
`RouteRaidLinkAsync`、`RouteStoryEntryAsync`、`SendShopUsageAsync`、`HandleAdventureBattleAsync`、
`HandleRaidApplicationAsync`、`HandleRaidMarkerAsync`、`RaidSearchAsync`、`HandlePendingMiangAsync`、`HandleClientGuildAsync`。
这 12 个入口是 opcode 差异的根因，优先补齐可一次性带回几十个 opcode。

## 3. A 独有 89 个 opcode 分组清单

> 其中 14 个（`67,68,140,153,154,155,156,158,224,303,339,733,735,1447`）B 已通过 `TryGuildAsync` 白名单覆盖，
> 但语义与 A 的 `HandleClientGuildAsync` 未必完全一致；其余 75 个 B 未处理。

| 分组 | opcode | A 中 handler / 文件 | B 现状 |
| --- | --- | --- | --- |
| **账号好友 / 联系人** | `60,61,118,119,136,290,1676,1431,1432,1433,1434,1435,1675` | `HandleContactAsync`、`HandleFriendRefreshAsync`、`HandleAccountFriendAsync`；`GameServer.AccountFriends.cs`(807) | 完全缺失（`GameServer.Social.cs` 仅现有社交功能） |
| **公会客户端扩展** | `73,126,151,152,247,248,249,261,265,346,348,349,350,351,352,365,731,732,734,736,737,753,1445,1446,1761,1762` | `HandleClientGuildAsync`；`GameServer.Guild.cs`(1476)、`CharStore.GuildClient.cs`(723)、`Guilds.cs`(285) | `TryGuildAsync` 仅覆盖基础 14 个，扩展子命令全部缺失 |
| **装扮 / 徽章 / 皮肤 / 表情** | `201,206,404,405,817,826,880,881,889,890,988,1551,1565,1591,1787,2038,2139` | `HandleAvatarEmblemAsync`、`HandleAvatarDrillAsync`、`HandleTitleBookOpAsync`、`HandleMedalGemAsync`、`HandleEquipmentEmblemAsync`、`SealCreatureAsync`、`HandleSendEmoticonAsync`、`HandleSelectSkinAsync`、`HandleMakeWeaponSkinAsync`、`HandleUniqueAvatarAsync`、`HandleEmoticonShortcutAsync`、`HandleUseSprayAsync`；`GameServer.Emblem.cs`、`GameServer.TitleBook.cs`、`GameServer.VideoAndAvatar.cs`、`CharStore.Emblem.cs`、`CharStore.TitleBook.cs` 等 | 完全缺失对应 handler；B 有 `GameServer.SkinStorage.cs`、`GameServer.MedalDaphne.cs` 但分属不同分支实现 |
| **仓库 / 背包 / 技能树 / 商店** | `24,260,307,308,400,422,467,527,705,706,707,1111` | `HandleTradeStateAsync`、`HandleChangeSkillTreeAsync`、`HandleAccountCargoGoldAsync`、`HandleUpgradeCargoAsync`、`HandleUpgradeInventoryAsync`、`HandleUpgradeAvatarAsync`、`HandleBagSortLockAsync`、`HandleShopPurchaseCountAsync`、`HandleImageCommunicationAsync`、`HandleCrystalSelectionAsync`；`CharStore.SkillTree.cs`、`CharStore.InventoryLock.cs` 等 | 除 707 被 Terranium 占用外，其余未处理 |
| **节日面板 / 剧情房间 / 其他** | `316,379,829,590,591,592,1418,1710,1873,1913,1949` | `HandleFestivalPanelActionAsync`、`ListTownPartiesAsync`、`HandleNativeShopAsync`、`ReturnFromSeriaAsync`；`GameServer.FestivalPanels.cs`(369)、`GameServer.NativeShop.cs` | 完全缺失 |
| **自由决斗（独立频道路由）** | `195` + 频道内 `50..59` | `RouteDuelAsync`、`GameServer.FreeDuel.cs`(807)、`CharStore.DuelSkills.cs`、`DuelSkillRules.cs` | `op195` / `FreeDuel` 完全不存在 |
| **前置路由带来的成组 opcode** | `16,39,654,814,825,1634,1793,1794,1876` 及 316/326/327/33/34/37/38/42 剧情房间分支 | `RouteRaidLinkAsync`、`HandleRaidApplicationAsync`、`RaidSearchAsync`、`HandleRaidMarkerAsync`、`HandleAdventureBattleAsync`、`RouteStoryEntryAsync`、`SpecialObjectiveAsync`；`GameServer.Raid*.cs`、`GameServer.StoryEntry.cs`、`SpecialObjectives.cs`、`AdventureCampaign.cs`、`AdventureConquest.cs`、`AdventureEconomy.cs` | B 有 `GameServer.RaidInvites.cs`、`Game/Systems/AdventureChallenges.cs` 等，但现代团本/冒险团路由与 814/825/1634/1793/1794/1876 缺失 |

B 独有 87 个 opcode 主要是 `Activities03` / `Aeterna` / `Arad` / `Danjin` / `Neo` / `Privilege` / `Expedition` 等 B 分支功能，
**迁移时应保留，不做删除**。

### 同名 opcode 中 handler 不同的重点项（需逐项裁决，不可盲改）

| op | A | B | 说明 |
| --- | --- | --- | --- |
| 21 | `HandleDaphneBuyAsync` | `RouteFestivalShopAsync` | 需确认 B 是否已覆盖 A 的商店购买逻辑 |
| 202 / 256 / 272 | `HandleAvatarDisassemblyAsync` / `HandleEmblemCompoundAsync` / `HandleBeadEnchantAsync` | `DisjointAvatarAsync` / `CompoundEmblemsAsync` / `HandlePetBeadAsync` | 同名不同实现，对照协议体与扣物逻辑 |
| 254 / 1551 / 1565 | `HandleChangeEmotionAsync` / `HandleSendEmoticonAsync` / `HandleSelectSkinAsync` | `HandleMoodSelectionAsync` / `DisplayEmoteAsync` / `SelectSkinAsync` | 语义接近，需核对 A 的修复点 |
| 549 / 780 / 1409-1412 | `HandleEpicAsync` | `UseAttendanceStoneAsync` / `MakeCatalogEpicAsync` / `EpicMachineAsync` | 史诗体系分支差异，A 的 100 级史诗制作器提交较新(12-22) |
| 1421 / 1788 / 1895 / 1920 / 1921 | `HandleSkillSwitchAsync` / `HandleEmblemUpgradeAsync` / `DestinyEquipmentAsync` / `DestinyAsync` | `SetSwitchAsync` / `HandleBrightEmblemAsync` / `WearDestinyAsync` / `PrepareDestinyAsync` + `ReportDestinyAsync` | 双技能栏/徽章升级/命运装备实现不同 |
| 680 / 681 | `TryHandleGrowthBoosterRewardAsync` + `HandleBladeSongRewardAsync` / `AngelAsync`+`JewelAsync` | `HandleEvent03` + `RouteFestivalRequestAsync` | 多活动共用 opcode 的分流优先级不同，冲突风险最高 |

## 4. A 独有模块与资源依赖

A 独有 156 个 `.cs` 可按用途分为：

1. **处理器（优先迁移）**：`GameServer.AccountFriends.cs`、`GameServer.FreeDuel.cs`、`GameServer.Guild.cs`、
   `GameServer.TitleBook.cs`、`GameServer.Emblem.cs`、`GameServer.VideoAndAvatar.cs`、`GameServer.FestivalPanels.cs`、
   `GameServer.NativeShop.cs`、`GameServer.PlayerTrade.cs`(525)、`GameServer.CashShopCart.cs`(547)、
   `GameServer.RaidLink.cs`、`GameServer.RaidClock.cs`、`GameServer.RaidReconnect.cs`、`GameServer.RaidSearch.cs`、
   `GameServer.RaidSettlement.cs`、`GameServer.Season.cs`、`GameServer.Durability.cs`、`GameServer.Epic.cs`、
   `GameServer.Expansion.cs`、`GameServer.GrowthBooster.cs`、`GameServer.Workshop.cs`、`GameServer.MenuOptions.cs`、
   `GameServer.MenuSocial.cs`、`GameServer.SeriaExit.cs`、`GameServer.SiroccoDraw.cs`、`GameServer.SpecialRewards.cs`、
   `GameServer.StoryParty.cs`、`GameServer.StoryQuestObjects.cs`、`GameServer.StorySelector.cs`、`GameServer.WisdomBuff.cs` 等。
2. **存档与规则**：`CharStore.GuildClient.cs`、`CharStore.TitleBook.cs`、`CharStore.Emblem.cs`、`CharStore.SkillTree.cs`、
   `CharStore.InventoryLock.cs`、`CharStore.AccountCera.cs`、`CharStore.DuelSkills.cs`、`CharStore.Season.cs`、
   `CharStore.SkinStorage.cs`、`CharStore.UniqueAvatar.cs`、`Guilds.cs`、`GuildDungeon.cs`、`Professions.cs`、
   `DuelSkillRules.cs`、`DungeonFatigue.cs`、`FatiguePotions.cs`、`GrowthCapsules.cs`、`SettlementExperience.cs` 等。
3. **目录与 PVF 支持**：`TitleBookCatalog.cs`、`EmblemCatalog.cs`、`SkinStorageCatalog.cs`、`UniqueAvatarCatalog.cs`、
   `AbsoluteAvatarCatalog.cs`、`EquipmentCatalog.cs`、`EquipmentEnchant.cs`、`PvfArchive.cs`、`PvfDecryptor.cs`、
   `PvfModuleCache.cs`、`PvfResources.cs`、`ResourceReadCache.cs` 等（注意 B 已有自己的 PVF 体系，不可盲目覆盖）。

A 独有 32 个资源文件需同步迁入 B 的 `Resources/` 并补 `EmbeddedResource` 的 `LogicalName="FreshRoot.<文件名>"`：
`absolute-avatar-cube.json.gz`、`compound-avatar.json`、`emblem-catalog.json.gz`、`enchant-beads.json.gz`、
`guild-workshop.json.gz`、`npc-shops.json.gz`、`professions.json.gz`、`rune-boxes.json.gz`、`skin-catalog.json.gz`、
`unique-avatar.json`、`unique-avatars.json`、`title-beads.json`、`story-cast.json`、`story-selector.json`、
`v34-fatigue.json`、`weapon-job-masks.json.gz` 等。

## 5. 迁移风险与约束

1. **同名分部类/字段冲突**：`GameServer`（分部类）、`GameSession`、`CharStore`、`Packets`、`Program` 两边均有独立演进，
   `GameSession.cs` 相似度 0.614、`CharStore.cs` 0.714、`GameServer.cs` 0.454。A 的处理器可能引用 B 不存在的字段/方法，
   引入前需按 B 的 `GameSession`/`CharStore` 字段做适配，且**禁止整文件覆盖** `GameServer.cs` / `CharStore.cs` / `Packets.cs`。
2. **opcode 复用冲突**：B 的 `op707` 被 Terranium 占用，而 A 的 `op707` 是商店购买数量；`op680/681` 多活动共用，
   B 用 `HandleEvent03`/`RouteFestivalRequestAsync`、A 用 `FestivalPanels`+`GrowthBooster`+`BladeSong`。
   需要先做分流表裁决，避免破坏 B 已有活动。
3. **嵌入式资源逻辑名**：B 的 csproj 已对 `Resources\*.json` 显式设置 `LogicalName="FreshRoot.%(Filename)%(Extension)"`，
   新增 A 资源时沿用该规则即可保持读取路径一致。
4. **存档兼容**：B 使用 PostgreSQL/Npgsql，A 同时支持文件与 PostgreSQL；涉及 `CharStore.*` 的迁移要保留 B 的事务与多人并发校验。
5. **B 独有功能保护**：`Game/Activities03/`(61)、`Game/Systems/`(457) 中 B 独有文件占多数，任何阶段都不得删除或覆盖。

## 6. 分阶段修复计划

按「先补基础设施 → 再补独立模块 → 最后处理高冲突分发」的依赖顺序推进，每阶段结束后执行
`dotnet build Server/DNFServer/DNFServer.csproj -c Release` 并核对 opcode 覆盖表。

| 阶段 | 目标 | 涉及 opcode / 模块 | 主要文件 | 验收 |
| --- | --- | --- | --- | --- |
| **P0 基线与安全网** | 建立 opcode 对账脚本与回归构建，锁定 B 独有功能 | 全量 | 新增对账脚本/清单（可放 `Tools/` 或 `Docs/`），不改业务代码 | 构建 0 错误；A 独有 89 / B 独有 87 基线冻结 |
| **P1 结构/资源底座** | 补齐 A 独有数据结构、目录与 32 个资源，处理 `GameSession`/`CharStore` 字段差 | 无新 opcode，为后续铺路 | `CharStore.*`、`*Catalog.cs`、`Resources/*`、`DNFServer.csproj` | 构建通过；资源逻辑名 `FreshRoot.*` 与 A 一致 |
| **P2 账号好友 + 联系人** | 补齐独立度最高的一组 | `60,61,118,119,136,290,1676,1431-1435,1675` | `GameServer.AccountFriends.cs`、`GameServer.MenuSocial.cs` | 分发命中；好友请求/接受/删除/刷新应答正常 |
| **P3 装扮/徽章/称号/皮肤** | 补齐外观与称号体系 | `201,206,404,405,817,826,880,881,889,890,988,1551,1565,1591,1787,2038,2139`、`254` | `GameServer.Emblem.cs`、`GameServer.TitleBook.cs`、`GameServer.VideoAndAvatar.cs`、对应 `CharStore.*` | 与主分发合流；与 B 现有 `SkinStorage`/`MedalDaphne` 不冲突 |
| **P4 背包/仓库/技能树/商店** | 补齐容器与成长操作 | `24,260,307,308,400,422,467,527,705,706,707,1111` | `CharStore.SkillTree.cs`、`CharStore.InventoryLock.cs`、`GameServer.NativeShop.cs` 等 | 707 与 Terranium 分流明确；其余 case 命中 |
| **P5 公会客户端扩展** | 在 B 的 `TryGuildAsync` 白名单上扩展 A 的子命令 | `73,126,151,152,247-249,261,265,346,348-352,365,731,732,734,736,737,753,1445,1446,1761,1762` | `GameServer.Guild.cs`、`CharStore.GuildClient.cs`、`Guilds.cs` | 保留 B 已有 14 个，补齐扩展子命令，无重复分发 |
| **P6 现代团本 / 剧情 / 自由决斗** | 补齐 12 个前置路由入口及其成组 opcode | `16/39/654,814,825,1634,1793,1794,1876,195,50-59,316,326,327,829` | `GameServer.Raid*.cs`、`GameServer.FreeDuel.cs`、`GameServer.StoryEntry.cs`、`SpecialObjectives.cs`、`Adventure*.cs` | 路由顺序与 A 对齐；团本入场/重连/决斗频道独立验证 |
| **P7 同名 opcode 逻辑对齐与修复** | 对 198 个共同 opcode 中 handler 不同的重点项逐项裁决与合入 | `21,202,254,256,272,549,680,681,780,1409-1412,1421,1551,1565,1788,1895,1920,1921,1953-1955` | 按上表逐项定位 | 以 A 的协议修正为准且不破坏 B 独有活动；全量构建 + 对账表收敛 |

## 7. 结论与建议

- 第一阶段（P1-P3）即可覆盖 A 独有 89 个 opcode 中的 **40+ 个**，且几乎不触碰 B 的独有活动代码，风险最低、收益最高。
- 冲突最集中的是 `op680/681` 活动分流和 `op707` Terranium/商店复用，建议留到 P7 单独裁决。
- 由于 B 基线可稳定编译（30 秒/次），建议采用「按阶段合入 + 每阶段编译 + 对账脚本复核」的节奏推进，而非一次性整体覆盖。

---

## 8. 执行进度（按 A = poemtry-of-elves 为权威源逐步合入）

> 验收口径：`dotnet build Server/DNFServer/DNFServer.csproj -c Release` 0 警告 0 错误；`python Tools/OpcodeAudit/audit_opcodes.py` 复核缺口。
> 对账基线变化：A 独有缺失 opcode **89 → 36 → 10 → 0**（P0 时 89，P1-P4 后 36，P5 后 10，P4b/P3b 后 0）；B 分发 case 285 → 324 → 328 → 334 → 335 → 406（当前）；共同 opcode 198 → 237 → 241 → 247 → 272（当前）；当前 **A 313 / B 406 / common 272 / A-only 41 全由 `TryGuildAsync` 守卫覆盖 → MISSING 0**；P5 的 40 个公会 opcode 由 `TryGuildAsync` 前置路由覆盖；P6 FreeDuel 的 `195/50-59` 等走 `RouteDuelAsync` 前置路由（非 switch case），不改变对账计数；B 独有的 `295`（角色选择展示位置保存）属于 B 新增协议分支，使 B-only 87 → 88。

| 阶段 | 状态 | 结果 |
| --- | --- | --- |
| **P0 基线与安全网** | ✅ 完成 | 新增 `Tools/OpcodeAudit/audit_opcodes.py`，输出 `Docs/ReleaseComparison/opcode-audit.{json,txt}` |
| **P1 结构/资源底座** | ✅ 完成 | A 独有 32 个嵌入资源全部迁入 `Resources/`（`A only resources: 0`）；补 A 的 PVF 子系统（`Pvf/`）、`PvfArchive/PvfResources/PvfAssetCache/PvfModuleCache/PvfParse/ClientPvfKeys/Client100Envelope`、`AppConfig.PvfPath`、`GameSession` 字段（PartyId 等） |
| **P2 账号好友 + 联系人** | ✅ 完成 | 迁入 `GameServer.AccountFriends.cs`、`GameServer.MenuSocial.cs`；接入 `60,61,118,119,136,290,1676,1431-1435,1675`；`NativePartyInfo` 适配 B 字段 |
| **P3 装扮/徽章/称号/皮肤** | ✅ 完成（除 P3b） | 接入 `201,206,404,405,817,826,880,881,889,890,988,1551,1565,1591,1787,2038,2139,254`；迁入 `GameServer.Emblem/TitleBook/SkinStore/AvatarCompound`、`CharStore.Emblem/TitleBook/SkinStorage/ShopItems/InventoryLock/UniqueAvatar/AbsoluteAvatar`、`UniqueAvatars.cs`、`SkinStorageCatalog/Packets`、`EmblemCatalog(.Pvf)`、`TitleBookCatalog`、`Packets.TitleBook`、`CharStore.Vagabond.WeaponMatchesJob`、`WornUpdate14/ItemMain13` 附魔与整理锁参数 |
| **P4 背包/仓库/技能树/商店** | ✅ 完成（除 P4b） | 接入 `24,260,307,308,379,400,422,467,705,706,707,1111,1418`；迁入 `GameServer.Expansion/SeriaExit/VideoAndAvatar/PlayerTrade/InventorySort`、`CharStore.Expansion/SkillTree/AvatarExpansion/PlayerTrade/NpcShop/AccountCargoItems`、`ExpansionCatalog`、`NpcShopCatalog(.Pvf)/NpcShopPackets`、`Packets.Expansion/PlayerTrade`；新增兼容层 `CharStore.InventorySortCompat.cs`（`MoveSortedAttributes`、`SortAccountCargo`）、`CharStore.MedalGrantCompat.cs`（`TryAddMedals`）、`CharStore.AccountCargoGold.cs`；`op707` 保持 Terranium 优先、未命中回落 A 的限购查询 |
| **P3b 节日面板/赛季** | ✅ 完成 | 迁入 A 的 `Festival.cs`（359）、`FestivalWorkshop.cs`（173）、`SeasonCatalog.cs`、`CharStore.Season.cs`、`GameServer.FestivalPanels.cs`（369）；`FileDb` 新增 `Seasons` 字典；接入 `316,829,1710,1873,1913,1949`（316/829 用 `Packets.RetainGateRoom` + `Packets.IsStorm`，1710/1873/1913/1949 走 `FestivalPanelActionAsync`）。为适配 B：`BladeSongGrant` 使用 B 的 4 参数版；`SaveSeason` 省略 `DungeonRewards.IsDropGear/NewQuality` 的 craft 品质 roll；`CommitSeasonState` 去掉 `cost/AccountCera` 分支；`GameServer` 内的 `Festival` 统一写 `global::FreshRoot.Festival`（B 有同名嵌套 record）；`ChargeGuide`/`BuySeason` 的 `DungeonFatigue`、`FestivalNative`、`SeasonRun`、`SeasonPanels` 未迁（本阶段 6 个 opcode 不依赖） |
| **P4b 水晶契约/分解机商店** | ✅ 完成 | 新增 `Persistence/CharStore.Crystal.cs`（`CrystalContract` + `GetCrystalSelection/WithCrystalSelection/SetCrystalSelection/HasCrystal/ConsumeCrystal`）、`Game/Systems/GameServer.CrystalContract.cs`（`HandleCrystalSelectionAsync` + `GetPremiumDeadlines`）、`Game/Systems/GameServer.NativeShop.cs`（`NativeDisassemblyShop` + `HandleNativeShopAsync`）；`PremiumContracts` 增 `CrystalType=97`；`GameSession` 增 `DisassemblyShop/VisitingMachine/CrystalCycleScene/CrystalCycleStartedAt/PremiumDeadlines`；接入 `527` 与 `590,591,592`。适配：`NativeDisassemblyShop.Durability/Rank` 读 B 的 `ExpertJobs.State(row)`（`expert_job.durability/machine_level`），不是 A 的 `ExpertJobs.Info`；`HandleExpertJobAsync` 的 236 保持 B 原协议未替换为 A 的 `HandleMachineRepairAsync` |
| **P5 公会客户端扩展** | ✅ 完成 | 按方向 1 以 A 公会模型整体替换 B  Guild 存储：迁入 `Guilds.cs`、`CharStore.GuildClient.cs`、`GameServer.Guild.cs`；接入 A 的 40 个公会 opcode（`67,68,73,126,140,151-156,158,224,247-249,261,265,303,339,346,348-352,365,731-737,753,1445-1447,1761,1762`）并经 `TryGuildAsync` 前置路由；B 原有 `Guild.Solo` 策略与老聊天指令、`74/139/141/1448` 视图及登录/大厅/通关钩子抽到 `GameServer.GuildCompat.cs` + `GuildCompat.cs` 适配层；`GuildMutate` 增补单机文件模式存储；`FileDb.GuildRegistry` 替代旧 `Guilds`；GM 面板公会读写迁移到新模型 |
| **DungeonFatigue 副本疲劳对齐** | ✅ 完成 | 迁入 A 的 `Game/Systems/DungeonFatigue.cs` 与 `Resources/v34-fatigue.json`；`GameSession` 增 `FatigueRooms`；C16 最低疲劳校验/首图记录、C16 与 C37/op45 新房间扣 1、261 `SettlementOptions` 均改走 `DungeonFatigue.Cost/Minimum/Standard`；保留 B 的 `BlackCrowRun`/`SpecialEntry` 收费并在 `Standard` 中排除避免重复扣；`QuestObjectives.PrepareQuestDungeon` 改走表计价 |
| **P6 现代团本/剧情/自由决斗（FreeDuel 部分）** | ✅ 完成（其余待办） | 迁入 A 的 `DuelSkillRules.cs`、`SkillQuestDiscounts.cs`、`CharStore.DuelSkills.cs`、`CharStore.SkillQuestDiscount.cs`、`GameServer.FreeDuel.cs`；`SkillBranches.Initial/Grant` 加 `bool duel`；`GameServer.SkillTraining.cs` 增 DuelLobby 技能重置/训练分支（保留 B 城镇逻辑）；`GameServer.Relay.cs` 采用 A 版（决斗房间中继/待转发队列）；`ChannelTable` 增 `FreeDuelPort=10068`/`FreeDuelListening`/`SetBoundGamePorts`，`Program.BindGamePorts` 尽力监听 10068 并回填；`GameServer.cs` 接入 `IsDuelChannel`（`AvailableSp/Tp/ActiveSkills/SkillsForClient/SkillList/op28/SelectBurst/op2 UDP/C4/op195/RouteDuelAsync/连接关闭 LeaveDuel`）；`GameSession` 增 `PracticeAuto/PracticeRound`；`BuildNativeEntryState` 增 `skipIntro`；`SetChannelEntryTown` 增决斗大厅出生点（10/0/474/234/5） |
| **实机问题修复（个人金库/主副武器/角色排位/动作外观/冒险团名）** | ✅ 完成 | 见下表与文末「实机问题修复批次」适配说明；对账 B dispatch 335 / B-only 88 / common 247 / MISSING 0 |
| **1.2 修复源码迁移（服务端 + 启动器 + 客户端组件）** | ✅ 完成 | 以 `100CN典藏单机版-1.0修复源码` 为 base、`1.2修复源码` 为 theirs 三方合入；服务端 491 文件（NEW 160 / MERGED_CLEAN 181 / CLEAN 134 / CONFLICT 16 已解）；启动器采用 1.2 完整源码结构（45 个 .cs + 33 个中文界面 + MOD 管理核心）并 0 警告 0 错误编译；原生客户端组件 32 文件；跳过 `100启动器/内置修复` 4656 文件；双基线对账均 MISSING 0 |
| **Perfect 二期对齐（服务端 + 客户端组件）** | ✅ 完成 | 以 1.1 为 base、`DNF100CN-Perfect/02-开发源码/精灵的诗歌/src/FreshRoot` 为 theirs、本仓库为 ours 三方合入：64 个「本地有改动但上一轮被整体覆盖」的文件重新三方合并（10 个 0 冲突、22 个单冲突、11 个双冲突、21 个多冲突文件因依赖 Perfect 重构后的新 API 保留 Perfect 版本），19 个无 1.1 基线的文件逐个人工比对（5 个保留本地：`CharStore.CharacterRename`/`CompanionProfilePacket`/`GameServer.CharacterSession`/`GameServer.CompanionTown`/`LegacyArmorCN.Pvf`，其余 14 个保留 Perfect）；恢复 `GameServer.Shortcuts.cs` 的 `NoteBuffOpportunity`/`BuffWindow`、`GameServer.AutomaticCards.cs` 的 `SettlementCardRound.DisplayItems`、`GameServer.TownResume.cs` 的 `Allowed(row,stage,areaUnlocks)` 兼容签名与 `ResolveLoginRoomExit`、`GameServer.cs` 的 `case 1418 → RequestSeriaExitAsync`；`Packets.Roster` 合并为 4 参（appearance + favorites）、`Packets.DungeonInfo`/`StartMap` 补回 Perfect 的 difficulty/hell/extraItems；旧公会模型相关调用（`ClearGuildInvitations`/`WriteSceneGuild`/`UseGuildSecretAsync`/红包/自动入会/小组聊天/GM `guild-selftest`）按 P5 决策剥离或降级为拒绝；`audit_opcodes.py` 的 `case` 正则升级为支持 `case a or b or c` 组合标签（A 313 / B 406 / common 272 / A-only 41 全由守卫覆盖 → MISSING 0）；编译 0 警告 0 错误，已覆盖 `dist/服务端/核心/FreshRoot.dll` |
| **poemtry 72 个新功能模块迁移（一/二/三类）** | ✅ 编译通过（35 个冲突大项移出待人工复核） | 72 个 S9A4 缺失 .cs 逐文件分三类：37 个入树（31 个原样 + 6 个适配）、35 个移入 deferred；新增 4 个 `*.PoemtryCompat.cs` 兼容层、8 个 poemtry 依赖文件；`GameServer.cs`/`FestivalRoutes`/`BladeSong`/`DungeonRewards`/`EventSkillUseCN` 补接线；0 警告 0 错误，audit MISSING 0；细目见文末「poemtry 72 个新功能模块迁移批次」 |
| **P6 其余部分** | ⏳ 待办 | 11 个前置路由入口：`RouteRaidLinkAsync`、`RouteStoryEntryAsync`、`HandleClientGuildAsync`、`SendShopUsageAsync`、`SpecialObjectiveAsync`（含练习模式 1262-1264/403 与 `SpecialObjectives.Practice`）、`HandlePendingMiangAsync`、`RouteMiangPartyAsync`、`HandleAdventureBattleAsync`、`HandleRaidApplicationAsync`、`HandleRaidMarkerAsync`、`RaidSearchAsync`；以及 `316,326,327,814,825,1634,1793,1794,1876` 等团本/剧情 opcode 与 `GuildDungeon` 接入 |
| **P7 同名 opcode 对齐** | ⏳ 待办 | 重点 18 项逐项对照：`21,202,254,256,272,549,680,681,780,1409-1412,1421,1551,1565,1788,1895,1920,1921,1953-1955` |

### 已迁入但为适配 B 做的兼容处理（后续 P7 需复核）

- `GameServer.EmblemHandlers.cs`：从 A `GameServer.MedalDaphne.cs` 拆出 `HandleMedalGemAsync`/`HandleEquipmentEmblemAsync`，B 原方法改名为 `Legacy*`。
- `GameServer.Emblem.cs`/`TitleBook.cs`/`SkinStore.cs`：`SendSelfActorAsync` 改为 `SendAsync(0,2,...)`；`CrystalNotice488` 内联到 `GameServer.SkinStore.cs`。
- `GameServer.InventorySort.cs`：使用 B 的 `SendSwitchInventoryAsync` 替代 A 的 `SendSkillSwitchAsync`，`SkillSwitchKey` 改为字面量 `"skill_switch"`。
- `CharStore.AppearanceShop.cs`：原 `AvatarExpansionStage` 改名 `LegacyAvatarExpansionStage` 以让位 A 的实现。
- `GameServer.UniqueBeasts.cs`：保留 B 的 `HandleBeastAsync`，A 的 `UniqueAvatars.cs` 仅迁入静态数据与方法（去掉重复的 `HandleBeastAsync`）。
- `ActivityControl.cs`：新增 `Active(ushort)` 以兼容 A 的 `Activities.Active(...)` 调用。
- **P5** `GameServer.GuildCompat.cs`：保留 B 原有 `Guild.Solo`（10 级建会、无名望门槛、+5 协作点）与老文本聊天指令（创建/加入/成员/公告/留言/发言/转让/移除/解散/退出/捐款/晋阶/帮助/商店），映射到 A 的 `CharStore` 公会 API；补齐老客户端 `74/139/141/1448` 视图回包；`GuildLoginAsync` 改为调用 A 的 `RestoreGuildInTownAsync`，`GuildVisitAsync`/`GuildClearAsync`（B 周常贡献积分体系随旧模型停用）为兼容空实现，`GuildUseAsync` 对旧公会药剂/礼盒返回停用提示，`op21` 旧公会商店返回停用反馈。
- **P5** `GuildCompat.cs`：保留 `GuildCN` 精简常量/判定（`Coin/Potion/Box/Timed/Offer/Eligible/Solo` 等）供 B 现有分类与检测路径引用。
- **P5** `CharStore.GuildClient.cs`：`GuildMutate` 在 `!PostgresUp` 时补单机文件模式（复制 registry、写临时文件并原子替换），与 A 的 `GuildAction` 文件模式一致。
- **P5** `GuildDungeon.cs`：仅迁入 `GuildDungeon` 目录查询与 `CharStore.GuildMembership`（A 公会模块依赖），`UseDoll`/`GuildEntryAllowed`/`CreditGuildClearAsync` 留待 P6 公会副本接入。
- **DungeonFatigue**：`DungeonFatigue.Standard` 以表内 `cost<0` 判定；B 的 `PlanBlackCrowRun/PlanExileRun/PlanSpecialRun` 等已在各自入口扣费，故 `Standard` 排除 Exile/Charged/BlackCrow（daily 522-525 除外）与 Anton，避免 C16/op45 重复扣费；B 的每日疲劳边界与 `GmPanelRates` 等 B-only 机制保留。
- **P6 FreeDuel** `GameServer.SkillTraining.cs`：未整文件替换为 A 版，而是保留 B 城镇分支（`FixedSkillLevels`/`ExpertJobs`/`AwakeningSp`/`PanelSp`/失败回发 `SendLevelUpSkillsAsync`），在 `IsDuelChannel(s)` 时走新增的 `HandleDuelSkillResetAsync`/`HandleDuelSkillTrainingAsync`（A 协议：`DuelSkillRules.LearningLevel=85`、`SpBudget=10770`、`SkillQuestDiscounts` 折扣、`duel_legacy_free_ranks`、`autoAllocation` 记 `PracticeAuto`）。
- **P6 FreeDuel** `SendAsync` 增可选 `CancellationToken`（默认值），`SendDuelAsync` 用 2 秒超时调用；`SendAsync` 其余调用点不变。
- **P6 FreeDuel** `Program.BindGamePorts`：`10068` 属于固定端口段，监听失败仅记录日志并关闭自由决斗（`FreeDuelListening=false` 时从目录过滤），不影响其他频道；监听成功后回填 `SetBoundGamePorts`。
- **P6 FreeDuel** `SelectBurstAsync` 增 `NormalizeSkillQuestDiscount`（非决斗）/`NormalizeDuelSkillQuestDiscount`（决斗）调用；B 原 `DisplaySkills` 仍用于非决斗 `SkillList`，决斗走 `GetDuelSkillsForClient`。未迁 A 的 `ExpireSkillMaster`（B 无该函数，契约回收由 B 现有路径处理）。
- **P6 FreeDuel** 练习模式（op `1262/1263/1264/403`、`SpecialObjectives.Practice` 与 33 的 `PracticeAuto/PracticeRound` 复位）未迁：B 无 `SpecialObjectives` 文件，随 P6 剩余路由一并处理。

### 实机问题修复批次（客户端日志与存档定位）

1. **个人金库内部拖动物品**（op19 `2:X → 2:Y` 原报 `unsupported route 2->2`）：`CharStore.PersonalCargo.cs` 新增 `MovePersonalCargoWithin/PlanPersonalCargoWithin`，校验源/目标物品码与数量、`LockedForCraft(root,131072+slot)`，交换 `personal_cargo_items` 槽位与 `131072+slot` 的 `unsealed/durability/equipment_craft/change_ability`、周标记 `MoveAdventureTimes`；`GameServer.PersonalCargo.cs` `HandlePersonalCargoMoveAsync` 增 `destinationCode` 参数识别金库内部移动，ACK 回 `MoveItemspaceAck(source,sourceSlot,0u,destination,destinationSlot)`，随后刷新 `ItemMain13`/`PersonalCargo13`。
2. **流浪武士点击切换主副武器**（job11/grow4，op19 `3:12 ↔ 3:24`，原报 `unsupported route 3->3`）：`CharStore.SkillSeal.cs` 新增 `SwapEquipment(expected,equipA,equipB,expectA,expectB)`（限定 `11 ↔ OffHandSlot`、`CanPutOn`、非锁定、`TransferEquipmentRecords` 交换 66 键、`NeedsBinding` 时 `MarkWornBinding`、`SkillSwitchCN.Move` 交换技能动作槽位、`CommitCharacterState`）；`GameServer.cs` 新增 `SwapWornItemspace` 与 `WornChanged` 中的 `WornUpdate14(swapActorSlot,...)` 刷新（`DIAG op19-worn14-swap`）。
3. **角色列表拖拽保存排位**（C295，原为 unknown/no handler）：依据 110cn `Docs/Modules/Entry.md` 与 `Docs/Protocol.md`「角色选择展示位置」协议（mode0 12B / mode1 11B：`mode U8, direction U8?, sourceArea U8, sourceIndex U32, destinationArea U8, destinationIndex U32`；area0=普通列表、area1=展示槽+1；成功回 `01`、失败回 `00 00 00`）新增 `Persistence/CharStore.RosterLayout.cs`（`roster_position` 根字段 `{"order":..,"showcase":..}`、`ApplyRosterLayout`、`MoveRosterLayout` 的文件与 PostgreSQL CAS 双后端）与 `Game/Systems/GameServer.RosterLayout.cs`（`HandleRosterLayoutAsync`，限定 `Authed && Phase=="CharacterList"`）；`GameServer.cs` 分发加入 `case 295`；`CharStore.ListCharacters` 文件/数据库分支改用 `OrderRoster` 排序；`Packets.Roster` 的展示位字节改读 `RosterShowcases`；保存后不立即重发 N2，下次 C8/返回选角/重连时投影新顺序。
4. **设置界面修改转职/觉醒动作不生效**（缺 N343）：`GameServer.NativeOptions.cs` 新增 `NativeGameOptions.Word/IsMainUpload`、`Appearance343(CharRow)`（`flags = 4 | stage(3→64,2→32,1→2) | (Word110==0?8:0) | (Word148==0?16:0)`，maxStage 由 `GetGrowType(row)` 推导）与 `RestoreAppearanceAsync(Stream,GameSession)`；`SaveNativeOptionsAsync` 在主选项 C197 上传（`IsMainUpload`）且内容变化时 500ms 节流下发 N173，并下发 N343；`GameSession` 增 `LastMenuApplyTick`，`SelectBurstAsync` 进入时归零；在选角、初始头像摘要、op19 WornChanged、`town-userinfo637`、`dungeon-userinfo637` 后调用 `RestoreAppearanceAsync`。
5. **角色名称上方冒险团名固定显示 123456**：`GameServer.cs` `FillActorName` 改为实例方法，在读取旧长度前把 Mode 0 模板中 55..60 的 `"123456"` 占位替换为 `session.AdventureGroup ?? _store.GetAdventureGroup(AccountId)` 的 GB18030（codepage 54936）编码（最多 16 字节，清空原占位）。
- 备注：C439 角色选项在 B 已有处理链（`case 439 → SaveNativeOptionsAsync`，`NativeCharacterOptions.Values` 存 `NativeOptions` 并随选角 `SendCharacterOptionsAsync` 下发 N376）；本轮未改动该路径。

### 1.2 修复源码迁移批次（1.0 → 1.2）

- 迁移基线：`100CN典藏单机版-1.0修复源码/源码校验.csv` 与本仓库首轮基线 `Docs/Reference/SourceChecksums.csv` 完全一致（13723 条，SHA256 `DA5991BEC4EE17533570B7D5BF1CA42EA0333C9C1DA87344FC51EEF11A58AD64`）；`1.2修复源码/源码校验.csv` 16879 条，1.0→1.2 新增 3163、删除 7、修改 2108。三方合并以 1.0 为 base、1.2 为 theirs、本仓库为 ours；统一 LF 归一化后服务端冲突由 190 降至 16。按用户要求跳过 `100CN启动器/内置修复/`（4656 个文件）。
- 服务端：491 个目标文件，`NEW 160 / MERGED_CLEAN 181 / CLEAN 134 / CONFLICT 16`（16 个冲突已按 1.2 原生优先、B 独有能力保留原则逐项解决）。1.2 与 B 的 dispatch 完全一致：**318/318，common 318，MISSING 0**；首轮 poemtry-of-elves 基线：**A 311 / B 364 / common 270 / A-only 41 全由守卫覆盖 → MISSING 0**。
- 兼容层与 B 独有能力保留：
  - `GameServer.AlignCompat.cs` + `GameServer.cs` 前置 opcode 路由：补回 1.2 主分发未覆盖的首轮 42 个既有 opcode（`HandleAlignedOpAsync`），`GuildCompat` 守卫补 `824`，`GuildClientPackets` 补 `UserChannelFound/NotFound`（798）。
  - 公会模型：保留 B 的 P5 公会模型（`Guilds.cs`/`CharStore.GuildClient.cs`/`GameServer.Guild.cs`）；1.2 旧 `GuildBook(Groups/People)` 文件不采用，新增 `GameServer.GuildDungeonCompat.cs`/`CharStore.GuildDungeonCompat.cs`/`GuildDungeonVisit.cs` 适配 1.2 主分发中的公会地下城调用，不启用旧账本、不伪造奖励结算。
  - 字段与协议垫片：1.2 `ChannelTable` 补回 `FreeDuelPort=10068`/`FreeDuelListening`/`SetBoundGamePorts`；`CharStore.cs` 补回 `AccountSkinStorage`/`Seasons`/`GuildRegistry` 与 4 参 `WithAvatarInventory`；`Packets.EnchantCompat.cs` 补回 B A 对齐附魔/整理锁重载；`CharStore.EquipmentCraft.cs` 补 `TitleTable/TitleOption`；`CharStore.MedalDaphne.cs` 补 `MoveGuildGem`；`GameServer.Relay.cs` 补回自由决斗待转发帧字段。
  - 实机修复回归核对：个人金库内部移动（已保留 `MovePersonalCargoWithin` + `GoodsReplay`）、角色排位（1.2 原生 `RosterOrder.cs` 与 `case 295` 取代 B 临时实现）、转职/觉醒动作（1.2 原生 `WithCareerEffect`/`SendCareerEffectAsync` + N343）、冒险团名（1.2 原生 `FillActorName` + `Packets.WriteSceneAdventureName` 读 `s.AdventureGroup`，不再写 123456）；流浪武士 `3:12↔3:24` 主副武器切换由 `GameServer.WornSwapCompat.cs` 补回（含 `op19-worn14-swap` 第二槽刷新）。
- 启动器与客户端组件：启动器采用 1.2 完整源码结构（45 个平铺 .cs + `界面/` 33 个中文 UI 文件 + MOD 管理核心 15 个 .cs，保留 B 独有 9 个 MOD 文件与 `StartupEntry/LaunchSingle.cs`），`Client100Launcher.csproj` 的 Content 路径改为 `界面\**\*`，构建 0 警告 0 错误；PVF 合并器迁入 `WideScene.cs`/`WideScene.tsv` 等（其 Program.cs 依赖外部 PVF-Utility 工具目录，不参与常规构建）；原生客户端组件 `ClientTools/NativeClientComponents` 32 文件本地 include 全部齐全（`PvfMerge` 外部工具依赖、`build_shortcuts.cmd` 的 vcvars64 环境限制非本轮迁移引入）。
- 部署：`dist/服务端/核心/` 已覆盖 1.2 服务端产物（`FreshRoot.dll` 39004160 B，保留 `config.json`/`channel_info.etc`）；`dist/服务端/100CN典藏启动器/` 已覆盖 1.2 启动器产物与 33 个界面文件。构建与对账通过，游戏内实际验收由用户执行。

### Perfect 二期对齐批次（`DNF100CN-Perfect/02-开发源码` → 本仓库）

- 范围：仅迁移 `精灵的诗歌/src/FreshRoot`（服务端，933 个 .cs）与 `客户端组件/native/client_runtime`（12 个文件）；明确排除 `100CN启动器`、`DNF100-Launcher`、`MOD管理核心`、`独立运行/启动单机.cs`、`Plugins/`（DnfIme、DnfRapid）。
- 合并方式：1.1 基线 `/tmp` 解包目录为 base，Perfect 为 theirs，本仓库为 ours，逐文件 `diff3`；冲突按「Perfect 新实现 + 本仓库本地补丁（1.2 迁移后的字段/签名）」人工裁决，统一 CRLF→保留原文件行尾。核心文件（`GameServer*`、`CharStore*`、`Packets*`）采用「Perfect 为底 + 本地补丁回打」。
- 上一轮被整体覆盖的 127 个文件复核：`A` 类 44 个（HEAD 无本地改动）直接保留 Perfect；`B` 类 64 个重新三方合并（10 个自动合并、54 个逐冲突裁决、21 个多冲突文件因依赖 Perfect 重构后的 `IsPetTabItem`/`PlanPetTabItem`/`PlaceGrant`/`DuelChannel` 等新 API 回退为 Perfect 整文件）；`N` 类 19 个（无 1.1 基线）逐个比对，保留本地实现 5 个（`CharStore.CharacterRename.cs`、`CompanionProfilePacket.cs`、`GameServer.CharacterSession.cs`、`GameServer.CompanionTown.cs`、`LegacyArmorCN.Pvf.cs`），其余 14 个取 Perfect。
- 与 P5 公会模型的冲突处理：Perfect 仍保留旧公会模型（`CharStore.Guild*.cs`、`GameServer.GuildApplications/Invitations/Stone.cs`、`GuildCN.cs`、`Guild.Solo.cs`、`GuildDungeonProgress.cs`、`Packets.Guild*.cs` 共 13 个文件未迁入），相关调用点（`ClearGuildInvitations`、`WriteSceneGuild`、`UseGuildSecretAsync`、`IsHongbaoItem`/`HongbaoPurchaseState`、`AutoJoinDefaultGuild`、`GuildSmallGroupChatMembers`/`Packets.GuildSmallGroupChat`、`GuildSelfTest`、`guild-selftest` 入口）剥离或返回不可用提示，不恢复旧模型；`CharStore.GmHot.cs`（Perfect 内无调用方、依赖旧公会）不迁入。
- 回归核对：`AddPetMail`（HEAD 本地实现）已被 Perfect 的 `IsPetTabItem`/`PlanPetTabItem` 宠物栏规划取代，不再调用；`SendPurchaseRowsAsync` 定义位于 `GameServer.cs`（Perfect 与 HEAD 均有），无丢失；`FileLog`/`GmApplication`/`GameServer.GmTown`/`GameServer.Shortcuts` 等本地更完整实现已按裁决保留。
- 对账工具升级：`audit_opcodes.py` 的 `CASE_RE` 支持 `case 1015 or 1016 or 1017 or 1018:` 组合标签（此前把 1015-1018 误报为缺失），修正后 A 313 / B 406 / common 272 / A-only 41 全由守卫覆盖 → **MISSING 0**；`case 1418 → RequestSeriaExitAsync` 已在 `GameServer.cs` 恢复。
- 客户端组件结论：Perfect 的 `native/client_runtime` 12 个文件与 1.1 基线内容完全一致（仅 CRLF/LF 差异），无 Perfect 独有修复；本仓库 32 个文件（含 1.2 与 companion 系列）已是其超集，无需覆盖。
- 验证：`dotnet build Server/DNFServer/DNFServer.csproj -c Release` 0 警告 0 错误；`python Tools/OpcodeAudit/audit_opcodes.py` MISSING 0；`dist/服务端/核心/FreshRoot.dll` 已更新（39,743,488 B）。

### poemtry 修复同步批次（2026-12-22 同步点 → 2026-12-26 HEAD）

- 基线：S9A4 上次对齐 poemtry 为 2026-12-22（提交 `1700e36`），poemtry 之后有 31 个非合并提交（`085ab40` → `9fd0397`），涉及 204 个服务端 .cs。其中 72 个文件在 S9A4 中不存在（刃影之歌 `Blade2021`/`Summer21`/`MiningV34`/`GrowthCapsules`/`EpicChange`/`AvatarConversionCN`/`ArtifactCloneCN`/`DropControl` 等新功能模块），按「本次不做 P6 其余部分与 P7 同名 opcode 对齐」跳过；其余 132 个共享文件逐提交比对。本轮同步的修复：
  - **教程房 53129/53130**（`49df244`）：`Resources/TutorialCatalog.cs` 的 `LoadTutorialRooms` 不再跳过 53127-53130；`GameServer.Tutorials.cs` 去掉 `s.DungeonId==7115` 排除；`Packets.RoomMonsterCount`、`Packets.ExtendedRooms.ClearedEnemyCount`/`IsExtendedFriend` 去掉 53127-53130 排除，修复男鬼剑(7115)教程进图被拒与清场计数差 2。
  - **新手副本期查询**（`52ccfac`）：`GameServer.Arad.cs` 允许教程期间（`DungeonSelect/Dungeon`）的 op1800 角色目录查询；`GameServer.FestivalPanels.cs` 允许教程期 op1873 探索状态查询（`ok` 初值条件），修复新手副本加载时冒险团目录/活动状态被拒。
  - **冥域时空/黑色魔物剧情副本**（`0831f4b`）：`Network/Packets.ExtendedRooms.cs` 在 100000976-987 房间剔除同行剧情 NPC（109011571/72/76）、展示假人 63821、事件毒鼠 109009924 及其左右 `Enemies` 计数；`GameServer/SirocoQuestChain.cs` 的 `ExileRange` 补 `8662 → [39,0,698,66,280,180]`（`12217` 本地已有）。`QuestCatalog` 的 12312/12422 虚拟补完成逻辑在 S9A4（1.2/Perfect 版本）中不存在对应实现，未改。
  - **魔界大战周次数**（`17904e3`）：`CharStore.DungeonCounts.IsFiendWarDungeon` 排除剧情本 5428-5435 与挑战本 100000225-230，只保留 5416-5427/5436-5441/100002670-675 四种真实入场模式。
  - **个人金库取出槽位**（`17904e3`）：`CharStore.PersonalCargo.PlanPersonalCargo` 在取出方向当请求目标槽超出 `BagRange` 时也回落为可叠加槽/该栏首个空槽（不再直接拒绝）。
  - **GM 轮询日志降噪**（`95638b5`）：`GmWeb/GmPipeHost.cs` 不再记录 `status/characters/events-status` 成功日志，保留错误与其余操作日志。
- 已核对但判定不适用的修复（S9A4 采用 1.2/Perfect 的独立实现或无对应功能，不再重复移植）：`085ab40` 刃影之歌新建角色 ID 报名（S9A4 为 `RegisterGrowthCharacter` 下标模型，无 `NewBladeCandidateId` 流程）；`ee74b6f` 文件模式跳过 PG 缓存（S9A4 未调用 `PvfModuleCache.Initialize`）；`6dfd75f` op707 合并未央/赛季限购（S9A4 的未央限购存 `AdventureAccount.PalacePurchases`，707 仅查 NPC 商店，不存在被未央独占）；`17904e3` 其余（频道切换 by-IP 握手、普利昂药水、个人金库内部交换、符文镶嵌字段变体）及 `782dbf1`/`8cf980e`/`cb073ba`（成长加速/成长支援活动模块在 S9A4 缺失）；`423a9c5`/`69df602`/`2fe814a` 的时装孔位染色下发与礼盒材料提示（S9A4 的 `Packets.AvatarRow168` 不带孔位参数、`GiftCatalog` 已注释 `[need material] belongs to purchase` 且无 `MissingMaterial` 异常类型）；`9cae621/9e9b2a8/ddc8dfe/8478377` 选角排序（S9A4 已有 1.2 原生 `RosterOrder`/`case 295`）；`009e856`/`e6ab811`/`bfe5cca`/`9fd0397`/`710145b` 主体为新功能整合（刃影之歌、采矿大亨 V34、GM 掉落、史诗变换、团本翻牌、引导频道、神话词条、克隆外观、服务端更新等）或依赖缺失模块的修复。
- 验证：`dotnet build Server/DNFServer/DNFServer.csproj -c Release` 0 警告 0 错误；`audit_opcodes.py` A 313 / B 406 / common 272 / A-only 41 全由守卫覆盖 → **MISSING 0**；`dist/服务端/核心/FreshRoot.dll` 已覆盖（39,744,512 B）。

### poemtry 72 个新功能模块迁移批次（2026-12-28）

> 来源：`poemtry-of-elves/src/FreshRoot` 中 S9A4 不存在的 72 个服务端 .cs（即上节「按本次不做 P6/P7」跳过的新功能模块）。
> 方法：72 文件原样拷入 → 逐文件编译收敛 → 按冲突程度分三类裁决 → 补接线 → 0 警告 0 错误 → 对账/部署/记录。原文件副本与移出文件保存在 `D:/tmp/pm72/`（`src/` = 72 个原文，`deferred/` = 35 个三类文件 + 2 个拉入后同样移出的冒险团依赖），供后续人工审核与增量迁移，不入仓库。
> 分类口径：**一类** = 文件正文与 poemtry 完全一致、语义无冲突，直接迁入；**二类** = 文件正文或其接入点需改动、或依赖本批新增的共享补丁/兼容层才能成立；**三类** = 依赖 S9A4 缺失的成体系模型/API（或与 S9A4 已有等价实现重复且规模较大），移出并列为待办。

#### 一、一类：直接迁入（31 个，正文与 poemtry 逐字节一致）

- `Game/Systems/`：`ArtifactCloneCN.cs`、`AutogenDungeons.cs`、`AvatarLooks.cs`、`AwakeningFreeSkills.cs`、`Blade2021.cs`、`BladePass2021.cs`、`ClassQuestRules.cs`、`DropControl.cs`、`EpicChange.cs`、`EquipmentCatalog.cs`、`FatiguePotions.cs`、`GameServer.EpicChange.cs`、`GameServer.GrowthBooster.cs`、`GameServer.Pass21.cs`、`GameServer.PrionBuff.cs`、`GrowthDungeonRewards.cs`、`QuestSeries.cs`、`RaidRewardCatalog.cs`、`ServerUpdates.cs`、`SettlementExperience.cs`、`SkillSwitch.cs`、`Summer21.cs`、`TargetedAmplifyBooks.cs`
- `Persistence/`：`CharStore.Drops.cs`、`CharStore.DungeonEntry.cs`、`CharStore.GrowthBooster.cs`、`CharStore.MythOptions.cs`、`CharStore.PrionPotion.cs`、`CharStore.SpecialRewards.cs`、`CharStore.WisdomBuff.cs`
- `Resources/`：`SkillBranches.Pvf.cs`
- 说明：一类仅指文件正文未改；它们引用的 poemtry 侧共享符号（`CharStore.UnlimitedFatigue`、`EpicReplay`、`QuestSnapshot`、`WatcherInfo`、`BladePass2021` 存档字段等）由下列「二类：共享补丁」与「兼容层」提供，因此后续改这些兼容层时需回归这 31 个文件。

#### 二、二类：适配后迁入（6 个改动文件 + 共享补丁 + 4 个兼容层 + 8 个额外依赖）

**1) 文件本身有改动（6 个）**

- `Persistence/CharStore.EpicChange.cs`：`PlanLandMaterial` 的材料枚举 `EpicChangeCatalog.Sand → (int)EpicChangeCatalog.Sand`（S9A4 为 `int`）；`WriteReceivedItems` 返回可空，局部变量声明 `string? state`（消 CS8600）。
- `Game/Systems/EquipmentEnchant.cs`：去掉与 S9A4 既有 `CharStore.CraftState` 重复的 `GetItemEnchant`（`GetCraftState` 已有）；标题附魔写入改为 S9A4 的打包字段 `TitleEnchant = (uint)titleTable | ((uint)titleOption << 16)`，清空写 `TitleEnchant = 0`（poemtry 为 `TitleTable`/`TitleOption` 两字段）。
- `Game/Systems/GameServer.PetRename.cs`：补两个本地等价判定 `IsPortableForge(long) => WeaponCraftCN.Furnace(id)`、`OpensConversion(long)`（`AvatarDyes.IsMaterial || MythConversion.Supports || 指定道具 id`），替代 poemtry 缺失的共享表；补 `CharStore.GearSlotsOpen(row, params int[])`（走 S9A4 `LockedInBag`）。
- `Game/Systems/GameServer.PotFragments.cs`：掉落场景号 `s.StoryParty?.NextScene()` 在 S9A4 不存在 → `scene = (ushort)(1999 + s.GroundDropCounter % 60000)`。
- `Resources/GiftCatalog.Consumables.cs`：`GiftCatalog.Reward` 第 7 参在 S9A4 是 `byte Forge`（poemtry 为 `int Separate`）→ 构造处 `kind=="equipment"?(byte)separate:(byte)0`，校验 `item.Separate → item.Forge`。
- `Game/Systems/SeriaDailyQuest.cs`：收尾 N21 改走本批新增 `QuestCatalog.GuidanceOffers(row, Activities)` 二元入口（S9A4 原为一元 `GuidanceOffers(row)`）。

**2) 共享文件补丁（本批对既有文件的改动）**

- `Application/GameSession.cs`：新增 `PetRenameTarget`、`EpicSequence`/`EpicFrame`/`EpicRequests`（史诗请求去重）、`StoryObjectReports`、`SkillSwitchPushed`、`ConquestWake`、`AdventureRegionDay`、`GroundDropCounter`、`PrionBuffShown`、`Tournament` 内部 setter（`SoulTournament` 转发）；移除未用的 `NextRuneChange` 与依赖移出的 `AdventureBattle`。
- `Persistence/CharStore.cs`：`_startedOnPostgres => PostgresUp`（poemtry 存储模式判定，本仓库本地文件模式恒 false）。
- `Persistence/CharStore.Season.cs`：`SeasonState` 增 `BladePass2021 BladePass`；`CommitSeasonState(..., int cost = 0)`，`cost != 0` 记 `DIAG season cost unsupported in S9A4 compatible layer` 并拒绝（S9A4 角色 cera 模型不支持赛季扣费）。
- `Persistence/CharStore.PoemtryCompat.cs` 对应需求：`EpicLocked/EpicSpend`、`UpdateRegisteredGear` 见兼容层。
- `Game/Systems/BladeSongRestrictions.cs`：`BladeSongGrant(..., int expansion = 0)`，`rangeEnd = expansion > 0 ? Math.Min(range.End, range.Start + 31 + expansion) : range.End`（支持背包扩展后的发放范围）。
- `Game/Systems/AuctionHouse.cs`：`AuctionMail` 增 `string? DungeonReceipt`（第三方/通行券奖励邮件去重键，可空、旧档不回填）。
- `Network/Packets.cs`：`AvatarRow168/NewAvatar916/UpdateAvatar14` 增可选 `byte[]? sockets`、`bool locked`；基础体改 156 B，尾部追加 `Block(sockets)+Block(colors 空)+U32 option`，空 sockets 时仍为 168 B（`AvatarLooks` 依赖）。
- `Resources/QuestCatalog.cs`：新增 `GuidanceOffers(CharRow, ActivityControl)` 一元入口（沿用玩家活动开关，扣除已接受任务）。
- `Game/Systems/GameServer.cs`（12 处接线）：
  1. 选角 roster N1588 按 `PrimaryLevelupActivity` 二选一（成长加速 → `GrowthBoosterRosterBody`，否则 `BladeSongRosterBody`），活动 802 激活时追加 `SendPass21(stream, s, Season)`。
  2. `TownBurstAsync` 末尾 `PublishGrowthBoosterAsync`；活动 802 且当前玩家时 `Pass21Fact(Attendance)` + `DeliverPass21`。
  3. 活动请求多 case 首部：`op is 680 or 681 && body 前 4 字节 == 802 → Pass21Request`；`368/851/2107` 改为 `HandleAssaultGiftRequestAsync` 未命中后依次 `TryHandleGrowthBoosterRewardAsync`、`HandleBladeSongRewardAsync`。
  4. `case 272` 改走 `HandleBeadEnchantAsync`（宠物目标内部回委托 `HandlePetBeadAsync`）。
  5. `HandleUseTicketAsync` 解析后优先 `TryArtifactCloneAsync(..., zero3)`。
  6. `UpdateBladeSongTownMissionsAsync` 之后：状态变化 → `GrowthBoosterFactAsync`；活动 802 时 `op 16/36/42` → `Pass21Fact(Fatigue)`、`op 63 && Phase=="Town"` → `Pass21Fact(Shop)`。
  7. 结算段 `RecordBladeSongClear` 之后：`GrowthBoosterFactAsync(dungeon, raid)`；活动 802 且命中 `SeasonRecommended` → `Pass21Fact(RecommendedClear)`。
  8. 普通故事掉落分支 `RollPotFragment(s, sid, loot, ...)`。
  9. `HandleBladeSongRequestAsync` 首部 `f[0] == 609 → HandleEpicChangeRequestAsync`。
- `Game/Systems/GameServer.FestivalRoutes.cs`：`id == 802 → Pass21Request`；`368/851/2107 → TryHandleGrowthBoosterRequestAsync` 未命中再 `HandleBladeSongRequestAsync`。
- `Game/Systems/GameServer.DungeonRewards.cs`：地面死亡掉落改 `GroundDeathWithPot(s, (ushort)actor, 0, drops)`（智慧之石地面掉落）。
- `Game/Systems/EventSkillUseCN.cs`：`RecordEventSkillAsync` 在 `skill==0` 返回后加 `GrowthBoosterFactAsync(cast: skill)`。

**3) 新增兼容层（不覆盖既有实现，集中承载 poemtry 缺失的共享 helper）**

- `Persistence/CharStore.PoemtryCompat.cs`：`UnlimitedFatigue/SetUnlimitedFatigue/UnlimitedEntries/ApplyFatigueCost`；`WisdomStoneIds/IsWisdomStone`；`EpicLocked`、`EpicSpend`（史诗操作扣料，走 `CharStore` 背包计划）；`UpdateRegisteredGear(row, state, slot, item)`（同步技能切换注册装备）；**重载** `RecordEpicHuntKill(CharRow?, uint dungeonId, uint monsterCode, int difficulty, string fact, bool solo, uint objectQuest = 0)`（系列任务走 `QuestSeries.Catalog/Match`；`fact=="kill" && objectQuest==0` 回落 S9A4 原 6 参实现；`objectQuest!=0` 原样返回）。
- `Game/Systems/GameServer.PoemtryCompat.cs`：`SyncCommonInventoryAsync`；`WatcherInfo(GameSession)`（读 `GetSeason(Account).WatcherGauge`，钳 0..300000）；`EpicReplay/RememberEpic`（用 `s.EpicRequests`/`s.EpicFrame` 去重）；`QuestSnapshot(s, row, town=0, area=0)`（走 `QuestCatalog.Completed(row, 区域解锁, 道路阶段)`）；`QueueThirdMail(st, row, key, sender, title, items, gold=0)`（用 `AuctionMail.DungeonReceipt` 去重，附件上限 10，`SaveAuctionState`）。
- `Network/Packets.PoemtryCompat.cs`：`TrainingRoomDungeon/TrainingRoomMap/IsTrainingRoom`；`ActorAvatarRowLength`；`HasNativeDungeonRooms`；`HasCuratedRoom`；`VariousBuff473/474`。
- `Game/Systems/DungeonRewards.PoemtryCompat.cs`：`NewQuality()`（`CharStore.EncodeQuality(Random 0..100)`）、`ResolveWisdomWeight`、`ValidateWisdomRates`。

**4) 额外拉入的 poemtry 依赖文件（8 个，不在 72 清单内，被在树文件直接引用）**

`Game/Systems/GrowthBoosterCatalog.cs`、`SpecialRewardCatalog.cs`、`SpecialRewardCatalog.Pvf.cs`、`NamedMonsterCatalog.cs`、`EquipmentEnchant.Pvf.cs`、`TitleEnchant.cs`、`Network/SkillSwitchPackets.cs`、`Network/Packets.StoryCast.cs`。
（`AdventureConquest.cs`、`AdventureTraining.cs` 曾拉入，后随依赖文件一并移出至 `deferred/`。）

#### 三、三类：冲突较大，移出待人工审核（35 个，均在 `D:/tmp/pm72/deferred/`）

**A. 依赖 S9A4 缺失的成体系模型/服务端 API（29 个）**

| 文件 | 阻塞原因（缺失符号/模型） |
| --- | --- |
| `AdventureEconomy.cs`、`AdventureCampaign.cs`（另 `AdventureConquest.cs`/`AdventureTraining.cs` 为拉入依赖） | 冒险团经济/战役框架：`AdventureLedger`/`AdventureRules`/`FileDb.AdventureLedgers`、Gabriel 系、`SixPeers`、`AdventureRun`；S9A4 无该账本 |
| `GuildRewards.cs` | 新公会模型字段 `CrystalCraftEndsAt`/`GuildCoin`/`WeeklyContribution`（S9A4 为 P5 简化公会模型，不恢复旧模型） |
| `GameServer.CashShopCart.cs` | `Wallet53`/`CashCouponCatalog`/`MileageShop`/`PremiumContracts.TryResolveContractItem` |
| `GameServer.Third.cs` | Hope 系列：`ClaimHopeCard`/`SaveHopeGroup`/`PlanHopeEntry`/`ThirdObjects`/`OperationHope.Run.*` |
| `GameServer.SummerNative.cs` | Stella 系列：`StellaEncounter/Owner/Viewer/Show/Run`、`HandleDaphneBuyAsync` |
| `GameServer.FestivalNative.cs` | `GameServer.Festival.*`、`MineLoginMs`、`MineZone.Hourly` |
| `GameServer.Season.cs` | `GameSession.Season`/`JewelExpUntil`/`DestinyEntry`、`DestinyRules`、`SeasonRun`、`Festival.Milestone/Explore/Bump/Tiger` |
| `FifthItems.cs` | `AdventureAccount.Data`、`NeoActionAsync`/`JarWindowAsync`/`PrivilegeAsync`/`SendCareerStateAsync`/`RouteTrialAsync`/`PublishChallengesAsync`/`ExpeditionSupplyAsync`/`ExpeditionSpeechAsync`/`ResetPit`/`ChallengeProgress`/`BlockMemo` |
| `GameServer.GrowthEventItems.cs` | `UseInventoryExpansionTicket`/`UseSilverCargoTool`/`RestoreAutomaticAwakening`/`SkillInfoFor` |
| `RuneWorkshop.cs` | `TalismanWorn14All`/`RefreshRuneSkillsAsync` |
| `GameServer.ConsumableBoxes.cs` | `GiftCatalog.Plan.GoldDelta`/`DeferredItems`/`Craft`/`IsDropGear` |
| `GameServer.Blade2021.cs` | `Blade21Settled`/`SendBladeSongInfoAsync(refreshRoad)` |
| `GameServer.BladeTravel.cs` | `VisibilityPacket`（3 参）/`IsNeoChannel`/`Completed`（4 参） |
| `GameServer.QuestSettlement.cs` | `ProjectCompletionTicketsAsync(awakeningCompleted, ...)`、`ExpertJobs.Info` |
| `GrowthCapsules.cs`、`GrowthCapsules.Pvf.cs`、`GameServer.GrowthCapsules.cs` | 成长胶囊整组：依赖上述多套缺失模块（冒险团/活动/通行证） |
| `CharStore.Epic.cs`、`GameServer.Epic.cs` | S9A4 史诗碎片存 `AdventureAccount.EpicPieces`（poemtry 走 `FileDb.EpicPieces`）；`FinishCargoMove` 缺失 |
| `CharStore.CashCoupon.cs` | `SaveMileagePurchase`、`CommitPremiumGift`（5 参）；`BladeSongGrant(5)` 已就绪但其余仍缺 |
| `CharStore.RaidEntry.cs` | `PlanOzmaEntry`/`PlanPreyEntry`/`PlanSiroccoRaidEntry`/`PlanCosmoFiendEntry`/`PlanSpendItem`/`OzmaRun.EntryCostItemGuide` |
| `GameServer.StoryQuestObjects.cs` | `PremiumActive`、`PremiumContracts.GrowthType`、`QuestHelperSlot`、`LayerSceneConfirmed`/`LayerBossConfirmed`、`RecordEpicHuntKill(4)` |
| `GameServer.Trials.cs` | 试炼框架整体缺失 |
| `GameServer.RaidLink.cs`、`GameServer.RaidSettlement.cs`、`GameServer.SiroccoDraw.cs` | `ModernRun`、`AntonPackets.Seat` 等现代团本框架 |
| `MiningV34.cs` | 与 S9A4 既有 `FestivalWorkshop.cs` 重叠，需人工裁决 |
| `CharStore.TalismanBoxes.Pvf.cs` | 与 S9A4 `RuneBook` 重叠，需人工裁决 |

**B. 与 S9A4 已有等价实现重复（6 个）**

| 文件 | S9A4 既有等价实现 |
| --- | --- |
| `GameServer.WatcherBox.cs`、`WatcherBoxCatalog.cs` | `GameServer.WatcherGauge.cs`、`GuidanceItems`、`OpenWatcherBox`（已接线） |
| `AvatarConversionCN.cs`、`GameServer.AvatarConversion.cs` | `GameServer.NativeAvatarForms.cs` 的 `HandleCloneAvatarFormAsync` |
| `CharStore.RosterLayout.cs`、`GameServer.RosterLayout.cs` | 1.2 原生 `RosterOrder.cs` + `case 295 → MoveRosterAsync`（已接线） |

**C. 重复但保留在树内（仅作 helper 承载，入口未分发）**

- `Game/Systems/SkillSwitch.cs` + `Network/SkillSwitchPackets.cs`：两文件与 S9A4 既有 `GameServer.SkillSwitch.cs`（`SetSwitchAsync`/`SendSwitchInventoryAsync`，`skill_switch_cn` 键）属两套模型（本文件为 `skill_switch` 键 + `ApplySkillSwitch`/`ProjectSkillSwitch`/`WithSkillSwitch`）。因 `ArtifactCloneCN.cs`、`EquipmentEnchant.cs`、`CharStore.PoemtryCompat.cs`、`GameServer.GrowthBooster.cs` 直接依赖其 helper（`ProjectSkillSwitch`/`WithSkillSwitch`/`SendSelfActorAsync`），本轮保留在树内；其中 `HandleSkillSwitchAsync` **不接线**，`case 1421` 仍由 S9A4 现行 `SetSwitchAsync` 处理。后续裁决时需二选一并回归上述 4 个调用方。

#### 四、验证记录

- 编译：`dotnet build Server/DNFServer/DNFServer.csproj -c Release -v q --nologo -m:1 -p:UseSharedCompilation=false` → **0 警告 0 错误**（日志 `D:/tmp/pm72/build_p83.log`）。
- 对账：`python Tools/OpcodeAudit/audit_opcodes.py` → `A only: 41 (B guard covered: 41 -> MISSING: 0)`；`A only .cs: 108`、`B only .cs: 635`。
- 部署：`Server/DNFServer/bin/Release/net10.0/FreshRoot.dll` 已覆盖 `dist/服务端/核心/FreshRoot.dll`。
- 文件统计：本批新增未跟踪文件 49 个 = 在树迁移 37 + 额外依赖 8 + 兼容层 4；`git status` 另有 27 个已修改文件（含 `opcode-audit.json/.txt` 与上节 poemtry 同步批次的改动）。

#### 五、后续增量迁移指引

- 恢复三类文件时先补被依赖方而非本体，建议的解除顺序：① S9A4 已有但缺字段的 `SeasonState`/`GameSession` 字段（`Season`/`JewelExpUntil` 等）→ 解 `GameServer.Season.cs`/`FestivalNative.cs`；② Hope 系列（`GameServer.Third.cs`、`FifthItems.cs`）与 `AdventureLedger` 框架（冒险团 4 文件）→ 解 `GrowthCapsules` 组；③ Stella（`SummerNative.cs`）；④ 现代团本框架（`ModernRun`/`AntonPackets.Seat`）→ 解 `RaidLink/RaidSettlement/SiroccoDraw/Trials`；⑤ 最后处理重叠项（`WatcherBox`/`AvatarConversion`/`RosterLayout` 重复实现、`MiningV34`、`TalismanBoxes.Pvf`、`SkillSwitch`）并做人工裁决。
- 兼容层符号均集中在 4 个 `*.PoemtryCompat.cs`，增量迁移时若 S9A4 自身补齐同名实现，应删除对应 compat 成员并重编，避免双实现歧义。
- 本次未做（维持既有决定）：P6 其余 11 个前置路由入口与团本/剧情 opcode；P7 同名 opcode 对齐；启动器/客户端侧无改动。

### 三类模块在树内收敛批次（2026-12-28 第二轮：编译 0 警告 0 错误，交接项收尾）

> 范围：上节「三类 A：依赖 S9A4 缺失模型/API 的 29 个文件」+「B：与 S9A4 已有实现重复的 6 个文件（放弃迁移）」。
> 方法：按用户要求**弃用 autoloop**（`D:/tmp/pm72/autoloop*.py` 停用，`Server/DNFServer/Game/PoemtryDeps/` 的试挂目录已删除，备份在 `D:/tmp/pm72/poemtrydeps_autoloop_bak`），回到「逐条读 poemtry 源码 → 写兼容 partial → 定点脚本落盘 → 构建看错」的人工闭环，每轮脚本 `D:/tmp/pm72/fix_0NN.py`（`replace/replace_re/sub_once`，见 `pedit.py`）。
> 编译日志序列（均 `dotnet build Server/DNFServer/DNFServer.csproj -c Release ...`）：`build_manual_011` 59 错 → `012` 42 错 → `013` 1 错（CS0102 重复常量）→ `014` 23 错 → `015` 8 错 → `016` **0 错 14 警告**（本轮止点）。

#### 一、本轮新增文件（11 个；全部为新增类型/兼容 partial，不改既有语义）

| 文件 | 职责 |
| --- | --- |
| `Resources/DanjinJarCatalog.cs` | 土罐袖珍罐权重表与 `Roll/WeightedIndex`（poemtry 同名类原样，Notebook/Key/Jar=490711013/014/015） |
| `Persistence/CharStore.PoemtryCompat2.cs` | `SetCera(4参)`、`SaveBattlePassCapsule`、`GetStoredSkills`、`SkillLearningLevel`、`RestoreAutomaticAwakening`、`FinishCargoMove`、`ChargeGuide`、`BlockMemo`、`SpendExpeditionHorn`、`PaySupply`、`OpenJarWindow`、`IsPvfAccountMaterial`、`RecordEpicHuntKill` 两个 4 参重载 |
| `Game/Systems/PremiumContracts.PoemtryCompat.cs` | 权益常量（`ConquerorType/SkillMasterType/GrowthType`、`ServiceRules`、`QuestHelperSlot=2/AutoRepairSlot=6/SevenBuffSlot=3/HpMpSlot=4`、`ServiceKey`、`TryResolveContractItem`、`IsPremiumType/IsServiceKey`）+ `GameServer.PremiumActive(s,type,now)` |
| `Game/Systems/PoemtryQuestCompat.cs` | `EpicQuests.HuntProgressBits`、`ExpertJobs.Info`、`BloodAltar.Route()` |
| `Game/Systems/ActivityControl.PoemtryCompat.cs` | `VisibilityPacket(row, bladeTownGuide, showLevelup)`（复用 `ReadVisibility/OfficialFullRecords/WriteActivity03Parameters`，按 poemtry 规则加减 851/485/2603） |
| `Resources/QuestCatalog.PoemtryCompat.cs` | `NamelessWarpFlag=29998` + `Completed(row,town,area,showNameless)`（复制 `EffectiveCompleted`，置/清无名传送位） |
| `Game/Systems/GameServer.SkillCompat.cs` | `SkillMasterForDisplay(s)`、`SkillInfoFor(s,town,sp?,tp?)`（技能树双页快照 / 普通 op19） |
| `Persistence/CharStore.SkillCompat.cs` | `SkillsForDisplay(row,skillMaster,inactive)`、`GetSkillTreeSnapshots(row,bool)`、`GetInactiveSkillTreeClient(row,bool)` |
| `Game/Systems/NpcShopPackets.Compat.cs` | `Packets.AccountMaterialInventory44(row)`（op13 list44 账号材料，虚拟槽 0..23） |
| `Game/Systems/GameServer.AeternaCompat.cs` | `ExpeditionSpeechAsync`、`ExpeditionSupplyAsync`、`SendCareerStateAsync`、`SendBasketResultsAsync`、`RefreshTownSkillsAsync`、`RefreshRuneSkillsAsync`、`TalismanEmptyRow`、`TalismanWorn14All`、`SendDungeonGearAsync`、`RestoreAppearanceAsync`、`SyncAccountMaterialsAsync`、`JarWindowAsync`、`SyncOzmaMeterAsync`、`BladeLoginEligible` |
| `Game/Systems/GameServer.WeeklyCompat.cs` | `WeeklyMissionView(s,row,FreshRoot.WeeklyFacts)`（225B op2110，0914 规则表 `WeeklyRules`） |

#### 二、本轮对既有文件的改动（逐项，均为签名放宽 / 加可选参数 / 补分支，原路径默认不变）

- `Application/GameSession.cs`：新增 `NextHorn`（喇叭 3s 节流）。
- `Application/GameSession.PoemtryFields.cs`：追加 `PrivilegePassView`、`SkillMasterRefreshAt`、`HpMpRecoveryUsedRun`、`LastAccountMaterial44`（后两者当前仅声明未接线，故有 CS0649 警告）。
- `Persistence/CharStore.BattlePass.cs`：`SaveBattlePass(..., bool capsule=false)`。
- `Game/Systems/AeternaCN.Run.cs`：`AeternaCN.View` 增 `PendingSlot`/`PendingOwner`/`PendingAdmission`（poemtry 变身预览收据字段；`View` 为带主构造函数的 partial，只能在原声明处加）。
- `Game/Systems/GameServer.CompletionTickets.cs`：`ProjectCompletionTicketsAsync` 第 4 参由 `bool login` 改为 `awakeningCompleted=false, finishedQuest=0, earnedExp=0`（S9A4 侧无任何 `login:` 调用方）；新增「觉醒/转职结算」ACK34 kind2 分支（带 `finishedQuest`/`earnedExp` 与两套技能页），与原 `terminal` 分支互斥（`else if`）。
- `Game/Systems/GameServer.BladeSong.cs`：
  - 新增 `BladeInfo1589(participating, claimed, hideGuide, value, records, chapters, started)`（43+6×count 变长版）；
  - `SendBladeSongInfoAsync(..., bool refreshRoad=false)`：1589 改用 `BladeInfo1589`（`Blade2021.Enabled && (refreshRoad || 城镇) && Lv≥100` 时带积分/道路节点/章节），2085 在 `Blade2021.Enabled` 时改走 `Blade2021.Packet`，城镇且活动 62006 开启时追加 `SyncTigerBlade` + op2152 `Packets.TigerPanel`；
  - `RefreshBladeSongProgress(..., int actionMission=0, int cast=0)`：`use awakening skill` 允许按 `cast==(条件==2?297:300)` 计（与 `mission.Id==actionMission` 并存）。
- `Game/Systems/Festival.cs`：新增 `SyncTigerBlade(st, journal)`（`fest/tiger-blade-disjoint`=Counts[20]、`-clears`=Counts[2]、`-level`=Level）；`TigerProgress` 的 i=2/5/8 三项在 `Blade2021.Enabled` 时改用 `tiger-blade-*` 键。
- `Game/Systems/GameServer.FestivalPanels.cs`：`PublishFestivalPanelsAsync` 发 2152 前 `SyncTigerBlade`；2093 增 `BladeLoginEligible(s.Selected)` 门控；`FestivalPanelActionAsync` 的 `op==1949` 前 `SyncTigerBlade`。
- `Game/Systems/GameServer.MedalDaphne.cs`：`HandleDaphneBuyAsync(..., ushort responseOp=21)`，3 处 `SendAsync(1,21,…)` 改为 `1,responseOp`（`SummerNative.cs:99` 传 296）。
- `Game/Systems/QuestCollectionDrops.cs`：`GrantQuestCollections(..., bool? growthActive=null, bool? helperActive=null)`；`PlanQuestCollections` 同步加两个 `bool?`，`contract ??= growthActive ?? GrowthContractActive(expected)`、`helper ??= helperActive ?? QuestHelperActive(...)`（默认 `null` 保持 S9A4 原判据；注意**不能**用非空 `bool` 默认参数，否则会把成长契约/任务助手全关）。
- 其余更早几轮（`fix_010`–`fix_013`）改的既有文件：`CharStore.BattlePass.cs`、`CharStore.PoemtryCompat.cs`（`RecordEpicHuntKill` 7 参、`UpdateRegisteredGear`、`UnlimitedFatigue/Entries`、`ApplyFatigueCost`、`WisdomStoneIds(+10319281)`）、`Resources/CashShopCatalog.cs`（`Offer(..., int Gold=0)`）、`Network/Packets.cs`（`CeraWallet53(long,int happyTokens=0)`）、`Game/Systems/TrialRooms.cs`（`ExtendedRoom`）、`FifthItems.cs:120`（`ActivitySwitches`）、`GameServer.NeoDimension.PoemtryCompat.cs`、`GameServer.RaidClock.cs:47`、`GameServer.Weekly.cs:155`、`GameServer.CashShopCart.cs:82/478`、`GameServer.SummerNative.cs:52`、`GameServer.Privilege.cs:104/148-155`、`GameServer.Third.cs:185/207`、`Game/Systems/PremiumContracts.cs`（`Extend` 用 `TryResolveContractItem`、`CommitPremiumGift(..., int cost=0, bool kingPack=false)`+`ApplyOrder`）、`GameServer.Epic.cs:33`。

#### 三、本轮关键裁决（后续增量迁移前必读）

1. **不迁 poemtry `OzmaSanity.cs` 的并列 `Meter` 体系**：S9A4 已有更完整的 `GameWorld/OzmaRun.Sanity.cs`（`Gauge`/`_gauges`/`SanityDelivery`/`LoadSanity`/`ReportSanity`/`SanityCoin`/`SanitySupport`/`ArriveCamp`/`RecoverInCamp`/`SanityPacket` 与 `GameServer.OzmaSanity.cs` 的 `PublishSanityAsync`/`CampSanityAsync`）。`SyncOzmaMeterAsync` 写成**适配器**：`enter→LoadSanity`、`report→ReportSanity`、`camp→ArriveCamp`、`coin→SanityCoin`、`expand/heal→SanitySupport`、`tick→no-op`（S9A4 营地回血由 `CampSanityAsync` 周期处理）。
2. **`FifthItems.RouteFifthAsync` 在 S9A4 是死代码**：全仓库无调用点，S9A4 现行入口在 `GameServer.cs:3239`（211/212 直接调 `SelectExpeditionDisguiseAsync`/`ClearExpeditionDisguiseAsync`）、`GameServer.cs:1862`（op44 补给走 `UseExpeditionSupplyAsync`）。**最终裁决为维持不接线**（逐 op 依据见下节「RouteFifthAsync 接线裁决」）；本轮补的 `ExpeditionSpeechAsync`/`ExpeditionSupplyAsync`/`JarWindowAsync`/`SendCareerStateAsync` 仅作兼容依赖保留。
3. **变身药水存两套流程**：S9A4 现行 `UseExpeditionSupplyAsync` 在使用时立即扣道具并写 `view.PendingDisguise`（无 `PendingOwner`），`SelectExpeditionDisguiseAsync` 只做 `Pick` 置 `CurrentDisguise`；poemtry 新流程是先 `SendAsync(1,44,[1,..body[..11]])` 预览留道具、`Select` 里才 `PaySupply`。本轮**保留 S9A4 现行语义未改**，两套不可同时挂到同一 op44/211 链路，接线前需二选一。
4. **`WeeklyFacts` 有两个同名类型**：`FreshRoot.WeeklyFacts`（顶层，`RecordWeek` 用，`WeeklyRules` 计分）与 `GameServer.WeeklyFacts`（内嵌，1.2 版 `WeeklyWindow` 用，`FestivalRules` 计分）。本轮只加 `WeeklyMissionView` 的 `FreshRoot.WeeklyFacts` 重载，两个实现并存。
5. **技能契约 +5 的两处来源**：S9A4 展示层是 `_store.DisplaySkills(row, duel)`（内部读 `PremiumExpirations`）；新增 `SkillMasterForDisplay` 读 `GameSession.PremiumDeadlines`，两处口径不同源属既有状态，后续需统一前勿删任一。
6. **`CrystalType` 已存在于 `PremiumContracts.cs:4`**：兼容层只补 `ConquerorType=22/SkillMasterType=27/GrowthType=84`，不要把 97 再写一遍（否则 CS0102）。兼容层残留 `GrowthUnused = 0;` 占位常量（可删）。

#### 四、RouteFifthAsync 接线裁决（逐 op）

**结论：`FifthItems.RouteFifthAsync` 不接入 S9A4 分发。** 下表中的每个 op 在 S9A4 都已有现行入口（前置路由或主 switch）；接入会造成同一 op 双入口并与 S9A4 后续修正冲突。`BlockMemo`、`RosterImages`、`ChallengeProgress/ReceiveChallenges/ChallengePacket`、`NeoActionAsync`、`RouteTrialAsync` 等 poemtry 平行实现仅作为树内模块的兼容依赖保留，不改变现网行为。

| op | poemtry `RouteFifthAsync` | S9A4 现行入口 | 裁决 |
| --- | --- | --- | --- |
| 17 / 416（`body[0]==77`） | `ExpeditionSpeechAsync`（仅 op17，无失败反馈） | `GameServer.cs` 前置路由 → `SendHornSpeechAsync`（`GameServer.AeternaHorn.cs`：17/416、永恒大陆判定、内容校验、5s 去重、喊话屏蔽、喇叭堆叠刷新） | 保留 S9A4 |
| 1530 | `BlockMemo`（黑名单分组/备注） | `case 1530 → EditSocialBlocksAsync`（`GameServer.Social.cs`，Group/Note 写入与 `BlockListPacket` 回包） | 保留 S9A4 |
| 1937 | `ChooseDanjinEpicAsync`（带 replay 门） | `case 1937 → ChooseDanjinEpicAsync`（已接线） | 保留 S9A4 |
| 1938–1942 | `NeoActionAsync`（`AdventureLedger.Dimension` 平行账本） | `case → HandleNeoAsync`（`GameServer.NeoDimension.cs`，`FestivalOperationAsync`/`_file.Festivals.Neo` + 频道/城镇校验） | 保留 S9A4（两套次元账本互斥） |
| 16 / 37 / 39 / 45 / 46 / 255 / 258 / 317 / 449 / 450 等 | `RouteTrialAsync`（`StartTrial`/`TrialActive`） | `case 16`、`case 39/45/46/255/258/317/449/450` → S9A4 原生 Abaddon / Grief / Gathering / Altar / Tournament 入口 | 保留 S9A4 |
| 211 / 212 | `SelectExpeditionDisguiseAsync` / `ClearExpeditionDisguiseAsync`（`ExpeditionChannel` 门） | `case 211 → SelectExpeditionDisguiseAsync`、`case 212 → ClearExpeditionDisguiseAsync`（方法内部已校验 `ExpeditionChannel`/`ExpeditionView`） | 保留 S9A4（op44 变身药水同样保留 S9A4「使用时扣除」语义，不切到 poemtry 预览流程） |
| 1956 | `JarWindowAsync` | `case 1956 → HandleDanjinJarAsync`（`GameServer.DanjinExchange.cs`） | 保留 S9A4 |
| 1723 | `ChallengeProgress(category)` + `PublishChallengesAsync`（`AdventureLedger.Challenges`） | `case 1723 → HandleFeaturedChallengeAsync`（`GameServer.AdventureChallenges.cs`，`SetFeaturedChallenge` + `ShareChallengesAsync`） | 保留 S9A4 |
| 1632 / 1633 / 1769 | `PrivilegeAsync`（活动 2484 新面板） | `case 1632/1633/1769 → ReceivePrivilegeAsync/TravelPrivilegeAsync/RentPrivilegeAsync`（`GameServer.FestivalPrivilege.cs`/`PrivilegeRentals.cs`，节日特权面板模型） | 保留 S9A4 |
| 1724 | `RosterImages`（`AdventureLedger.Backgrounds`） | `case 1724 → SelectRosterImageAsync`（`GameServer.DestinyBackground.cs`，`Festivals[account].RosterImage` 背景模型） | 保留 S9A4 |
| 494 | `UseCareerBook` + `SendCareerStateAsync` | `case 494 → UseCareerBookAsync`（`GameServer.NeoCareer.cs`，含 `SendQuestInventoryChangesAsync`/`SendQuestCharacterStateAsync`/`SendSwitchInventoryAsync`） | 保留 S9A4 |
| 44 / 507 | `ConsumeFifth`/`HatchEgg`/`Managed` 物品 | `case 44 → HandleUseStackableAsync`（`UseStoryBookAsync`、`UseExpeditionSupplyAsync`、`OpenNeoRelicAsync`、`ShowCareerBookAsync`、`UseDestinyImageAsync` 等分支）；`case 507 → UseExpeditionEssenceAsync`/`UseEmoteAsync`/`HandleUseTicketAsync`（含 `HandleStoryBookActionAsync`、`UseDestinyImageAsync`） | 保留 S9A4 |

#### 五、验证与收尾结果

- 构建：`dotnet build Server/DNFServer/DNFServer.csproj -c Release -v q --nologo -m:1 -p:UseSharedCompilation=false --no-incremental` → **0 警告 0 错误**。交接点遗留的 14 条警告已清零：`GameServer.Adventure.PoemtryCompat.cs`（`Profile` 返回可空、`groupName` 可空、`session.Selected` 与 `p.Stream` 判空）与 `GameServer.AdventureChallenges.PoemtryCompat.cs`（`clear`/`account` 可空、`ReceiveChallenges` 返回可空、目标账号为空时提前返回）按可空标注修正；`GameSession.PoemtryFields.cs` 删除当前无引用且未赋值的 `SkillMasterRefreshAt`、`HpMpRecoveryUsedRun`（随未迁移的权益 API 一起后补），`PrivilegePassView`（`GameServer.Privilege.cs`）与 `LastAccountMaterial44`（`GameServer.AeternaCompat.cs`）已有赋值方。
- 对账：`python Tools/OpcodeAudit/audit_opcodes.py` → **A 313 / B 406 / common 272 / A-only 41 全由 `TryGuildAsync` 守卫覆盖 → MISSING 0**；A-only `.cs` 58、B-only `.cs` 662；**A-only 资源 0**（`opcode-audit.json/.txt` 已更新）。
- 资源补齐：`Resources/blade2021.json`（`Blade2021.cs` 从 `AppContext.BaseDirectory` 读取；csproj 排除嵌入并按 `Content` 复制到输出根）、`Resources/consumable-rewards.json.gz`、`Resources/quest-dungeons.json.gz`、`Resources/rune-upgrades.json.gz`（`Resources\*.json.gz` 嵌入，程序集内已确认 3 个逻辑名存在）。
- 部署：`dist/服务端/核心/FreshRoot.dll`（最新构建）与 `dist/服务端/核心/blade2021.json` 已覆盖；`FreshRoot.exe`/`deps.json`/`runtimeconfig.json`/`Npgsql.dll` 与构建输出哈希一致，未改动。部署时无服务端进程运行。
- 离线自检（临时 root）：全部通过。`save-selftest`/`dungeon-log-selftest` 改为通过 `FileLog.ReadShared`（`FileShare.ReadWrite`）读取运行中的日志；`soul-crystal-selftest` 的重复计数根因是旧 `AccountFixed` 迁移与 v1.2 `AccountCubes` 两套账本同时镜像同一批晶块/灵魂，已移除旧迁移/镜像调用并让 `AccountCubes` 在首次迁移时优先继承旧 `AccountFixedItems` 存量，按当前设计校验历史材料格金晶块留在原格。
- 未做：实机登录 + 进城 + 副本验收（由用户执行）。

#### 六、后续待办

1. 权益/角色服务 API 已迁移并接入（见下节「权益契约与角色服务 API 迁移批次」）。
2. 之前「B：6 个重复实现」仍未迁（`GameServer.WatcherBox`/`WatcherBoxCatalog`、`AvatarConversionCN`/`GameServer.AvatarConversion`、`CharStore.RosterLayout`/`GameServer.RosterLayout`），沿用既有结论放弃。
3. 保持不变：P6 其余部分、P7 同名 opcode 对齐、启动器迁移、P5 旧公会模型均不做。

### 权益契约与角色服务 API 迁移批次（2026-12-28 续）

- 新增/补齐的 poemtry 权益 API：
  - `CharStore`：`GetServiceUsage`、`WithServiceUsage`、`CommitState`、`IncrementServiceUsage`、`UseContractItem`（`Persistence` 侧兼容层）；`ExpireSkillMaster`（`Persistence/CharStore.SkillCompat.cs`，达人契约到期回收超上限技能并返还 SP）。
  - `GameServer`：`ServiceUsageFor`、`PublishPremiumContractsAsync`、`HandleCharacterServiceRequestAsync`、`GetPcRoomState`（`Game/Systems/PremiumContracts.PoemtryCompat.cs`）。
  - `Packets.PremiumServicesSnapshot`（`Network/Packets.PoemtryCompat.cs`，N897 77B 快照）。
  - `CharStore.CommitPremiumGift` 的 Postgres 分支补 `DebitInTransaction` 扣减账号点券（`PremiumContracts.cs`）。
  - `GameSession.PoemtryFields.cs` 恢复 `SkillMasterRefreshAt`、`HpMpRecoveryUsedRun`。
- 与 S9A4 既有实现的合流边界（保持唯一 owner，不新建平行状态）：
  - **角色服务期限/次数**：S9A4 既有 `FileDb.DevilServices`（`CharStore.DevilService.cs`、`GameServer.DevilBuffs.cs` 的 `NativeDevilStatus`/`UseDevilBuffs`/`RecoveryExpires`）仍是 897 与魔王契约商店的 owner；`HandleCharacterServiceRequestAsync` 作为 poemtry 入口名转发到既有 `NativeDevilUseAsync`，并补齐 poemtry 的 80B 零填充尾与 action=1/4 报告格式。poemtry 的 `character_services` JSON 工具函数按原文迁入，供使用该存储的迁移模块调用，**不要与 DevilService 同时接入同一 897 流程**。
  - **PC 房每日奖励**：S9A4 以持久化 `FileDb.PcRoomClaims`（`CharStore.PcDay`/`ClaimPcReward`、`SendPcClaimStateAsync`）为准；`GetPcRoomState` 为同名只读适配，不新增 poemtry 的 `_pcRoomClaimed` 内存字典。
  - **发布/推送**：`PublishPremiumContractsAsync` 合并进原 `SendPremiumContractsAsync`（保留 `SoloPerks`/`PcClaimDay`/`DevilService`）：1755 只列 `IsPremiumType`（22/27/84/97）并补 128，随后 66、889；存在角色服务 key 时重发 `SendDevilStatusAsync`；订阅到期/变更时按 `refreshSkills` 发 N19。城镇突传改为 `PublishPremiumContractsAsync(stream,s,refreshSkills:false)`（与 poemtry 的 town-skill19 follows 一致）。
  - **达人契约到期**：选角 `SelectBurstAsync` 与 `DispatchCoreAsync` 入口均执行 `ExpireSkillMaster`，`SkillMasterRefreshAt` 到期后再触发 `SendPremiumContractsAsync` 重算技能展示。
- 验证：新增 `premium-selftest`（契约/服务道具解析、期限延长、服务用量读写与日切、N897 快照、`UseContractItem` 扣道具并延期、`IncrementServiceUsage`）；`dotnet build Server/DNFServer/DNFServer.csproj -c Release -v q --nologo -m:1 -p:UseSharedCompilation=false` → **0 警告 0 错误**；全部 28 项离线自检通过；`audit_opcodes.py` 复核 MISSING 0；`dist/服务端/核心/FreshRoot.dll`（40,896,000 B）已更新。
- 未做：`PremiumContracts` 中 `HandleCharacterServiceRequestAsync` 的 `character_services` 写入路径未作为 897 主路径启用（原因见上）；实机登录+进城+副本验收由用户执行。

### 副本白影与商城购物车批量购买修复（2026-12-28 补丁）

- **副本击杀怪物留白影**：合入 `8302224` 时把死亡处理中的 `GrantWisdomLootAsync` 调用改成了 `if(!await GrantWisdomLootAsync(stream,s,sid))break;`，非智慧副本的所有 C39 在写 `death-report`、回 N38 之前被提前结束，客户端收不到死亡确认而反复重试并留下白影。恢复为仅 `DungeonId==CharStore.WisdomDungeon` 且 `Packets.WisdomPhase(MapId, actor)==8` 的出货标记进入智慧分支：已发放时回放空 N38（`wisdom-replay38`），未发放时调用 `GrantWisdomLootAsync` 后结束；其它怪物恢复 `death-report` → N38 正常结算。
- **商城多商品无法批量依次购买**：日志中的 4 行购物车（103061/105771/105770/105772，均为金币契约）被 `BuyMixedBasketAsync` 的 `SpecialPurchase` 以“扩展、契约和专属活动商品请单独购买”整单拒绝。改动：`CharStore.ValidGoldContractOffer` 统一单买与购物车的目录/价格校验；新增 `CharStore.PurchaseGoldContracts` 一次校验并扣减全部金币，经 `CommitPremiumGift` 一次写入各契约时长；`BuyMixedBasketAsync` 识别金币契约行，普通商品仍走既有 `PurchaseBasket`（放宽为允许 1 行），两者可混合结算，按原行数逐行回 N64（`SendPurchaseRowsAsync`），随后刷新背包/装扮/宠物/徽章、契约 1755/66/889、金币 14 与点券 53；失败路径提示不再对已部分结算的订单声称整单未扣点券。扩展、专属活动等其它特殊商品仍保持单买规则。
- **自检与构建**：新增 `cash-basket-selftest`（4 个金币契约整单扣 9,500,000 金币并分别写入 22/27/84/97 四类契约 7 天时长；金币不足不落账；单行普通商品可经 `PurchaseBasket` 结算），与 `premium-selftest`/`growth-selftest`/`save-selftest` 全部通过；构建 0 警告 0 错误；`audit_opcodes.py` → A 313 / B 406 / common 272 / **MISSING 0**。
- **部署与未做**：`dist/服务端/核心/FreshRoot.dll` 与验收运行目录的 `服务端/核心/FreshRoot.dll` 已更新为本次 Release 构建，未提交 Git；游戏内实机验收由用户执行（白影是否消失；4 个金币契约整单购买后金币扣减与四类契约时长）。

### 副本拾取与罐子修复（2026-12-28 第二批补丁）

- **副本拾取入包两次**：普通物品拾取分支先发 N14 背包更新、再回 C43 成功与 N39 地面移除；客户端在 C43 成功时已按本地地面物件入包，随后再应用 N14 导致同一次拾取叠加两次。将 `ground-item14` 移到 `ground-pick43`、`ground-remove39` 之后发送，用服务端权威数量覆盖，与同一处理器内金币拾取（`ground-gold43` → `ground-gold39` → `ground-gold14`）的时序一致。
- **副本罐子拾取报错背包空间不足**：`GameServer.PotFragments.cs` 中遗留的 `RollPotFragment` 仍以旧 15% 规则生成 `490026290` 地面掉落，但没有 `BrokenJarDrops03` 的 `JarRoom03` 回执；拾取时统一进入 `PickBrokenJar03Async` 校验失败并回 `Fail(22)`。按 DNF100CN-Perfect 与 1.2 修复源码移除旧 `GameServer.PotFragments.cs` 及其调用，`GrantWisdomLootAsync` 改用 `Packets.GroundDeath`，罐子碎片掉落只由带回执的 `BrokenJarDrops03Async` 产生。
- **基础功能复核**：逐项对照 DNF100CN-Perfect 的背包/仓库（`CharStore.Bag*`、`PersonalCargo`、`AccountCargoItems`、`InventorySort`）、掉落（`DungeonRewards`、`StoryDrops`、`AutoPickup`、`PickupBroadcast`）、装备（`EquipmentCraft`、`CharStore.BagReceipts`、`AttendanceStone`）、时装（`AvatarOptionRules`、`CharStore.AvatarMoves`、`GiftCatalog`）与任务（`QuestRewards`、`QuestCompletion`、`QuestObjects`、`StorySettlement`、`SirocoQuestChain`）。上游 1.2 之后的认证修复（如 `07cf6bdc` 商城跨格堆叠、`22d08b92` 掉落接线、`0bfc4fa6` 主线结算防护、`f65849fd` 阿尔伯特碎片、`18524a32` 账号仓库自由材料/金币存取）已在 B 的 1.2 基线与兼容层中；其余差异为 B 独有的锁/排序/共享快照/跨日校验等增强，不反向覆盖。
- **验证**：`dotnet build Server/DNFServer/DNFServer.csproj -c Release -v q --nologo -m:1 -p:UseSharedCompilation=false` → **0 警告 0 错误**；`audit_opcodes.py` → A 313 / B 406 / common 272、**MISSING 0**，因移除 A 仍保留的旧 `GameServer.PotFragments.cs`，A-only `.cs` 由 58 变为 **59**（opcode-audit.json/.txt 已同步）；`auto-pickup-selftest`、`premium-selftest`、`growth-selftest`、`save-selftest`、`cash-basket-selftest` 全部 PASS。
- **部署与未做**：`dist/服务端/核心/FreshRoot.dll` 与验收运行目录的 `服务端/核心/FreshRoot.dll` 已更新为本次 Release 构建，未提交 Git；副本普通拾取与罐子拾取的实机验收由用户执行。

### 100CN 1.1–1.3 客户端与 1.3 公开版服务端（2026-12-29，阶段进展）

- `develop` 基线 `010b625`；[迁移计划与分批验收](CN100MigrationPlan.md)。本次重新纳入启动器、MOD 管理、独立入口、原生组件和内置修复；先补齐启动链与资源，再合服务端增量。**C1–C3、S1、S2、S3、S4 已完成代码迁移与离线验证**，待用户实机验收；不得将客户端已迁能力视为超出服务端实际范围。
- 当前启动器顶层源码、界面和原生组件已有 1.2 基础；发布目录、入口接管事件、宽屏侧图资源及内嵌运行库仍需配套。1.3 公开包不含典藏专属职业和智能组队扩展，不以其缺少的 12 个原生文件和 31 个服务端文件为删除依据。
- 同一脚本复核（S3/S4 后最新口径）：poemtry **325 / B 433 / common 283 / 42 项守卫覆盖 / MISSING 0**；独立指定 1.2 为源 **342 / 433 / 342 / MISSING 0**；1.3 公开版 **364 / 433 / 364 / MISSING 0**。迁移前 B 为 406，1.2 口径 MISSING 2（48、408），1.3 口径 MISSING 18；此前 318/318 为历史时点；三套口径分开记录。poemtry 参考源在迁移期间更新到 `eee1610`（A 由 313 增至 325），新增的公会小组/红包/排名、C262、C47、C604 已一并补齐。

#### C1 独立运行入口和启动器发布布局（已完成代码验证）

- `LaunchSingle.exe` 接入 1.3 目录冲突检查和 `CN100_CHECK_AND_SHOW` 事件，独立 `--check` 不进入窗口流程。发布路径统一为 `服务端/100CN典藏启动器`，未修改服务端登录校验。构建准备脚本从 `WideRoomBorders.zip` 校验并提取两张固定侧图，分别按 `CN100.WideRoom.<文件名>` 嵌入。
- 入口与启动器分目标构建通过；[隔离测试](../../Tools/BuildScripts/TestLauncherLayout.ps1) 已验证资源摘要、界面检查、缺件、双布局拒绝、只检查、接管和旧版回退。接管和回退使用测试探针；未打开实际窗口或游戏。默认 opcode 对账保持 MISSING 0。

#### C2 MOD、修复资源、检索和启动器界面（已完成代码验证）

- `ClientLauncher/ModManagement/` 16 个顶层源文件迁移到 1.3；新增回放格式校验、待部署媒体事务、修复模板和物品索引能力。`ClientLauncher/UI/ModAdmin.js`（原 `界面/MOD管理.js`）在 1.3 基础上补入 `replayCount` 展示，避免纯回放作品无类别计数。启动器业务、界面与日志更新保留本项目 AI/职业相关文案、日志映射和回放扩展。
- `ClientPatchs/Mods/BuiltInRepairs.zip`、`Tools/EmbeddedResources/CN100.Repairs.zip`、`CN100.Items.gz`、`CN100.ModRuntime.zip` 对齐 1.3 公开版（16,144 条修复、35 个变体目录、945 条变体文件、295,324 条物品索引）；`PrepareEmbeddedResources.ps1` 只从固定侧图条目读取。制作期 `PvfMerge`/`ItemCatalog` 增加 `GmMergedItemFields`、纯文字引用、回放等适配，但外部 PVF-Utility 未在本机执行，未读取私有 PVF。
- 跨端边界：GM 页面现在要求 `status.directGifts=true`，旧服务端会被拒绝而非静默寄信；`ExtraRosterSlots` 校验与活动 2646 开关需要 S2/S4 的存档和活动模型配套，现阶段只完成客户端/启动器侧。
- 验证：`pwsh -NoProfile -File .\build.ps1 -项目 启动器`、`-项目 全部` 通过；[MOD 测试](../../Tools/BuildScripts/TestLauncherMods.ps1) 通过（84 个修复分组、295,324 条物品目录、合成 1.4 REP 的路径、CRC、越界拒绝、每周任务变体）；更新 JS 执行 `node --check`，PowerShell 脚本经解析检查。
- 启动器校验修正（2026-12-29）：客户端 `Script.pvf` 允许被外部替换，启动核对不再按清单摘要拦截；切换以磁盘当前 PVF 作为换出版本，失败事务恢复时保留外部 `Script.pvf` 并回滚已换入的其他文件；典藏选项不再要求先启用典藏 MOD，界面与后端同步放开。`-项目 启动器` 构建通过，隔离回归 `launcher-pvf-regression` 通过，已更新验收运行目录的 `服务端/100CN典藏启动器`，未提交 Git。

#### C3 原生插件宿主、镜头修复与版本识别（已完成代码验证）

- 新增 `us100_plugin_api.h`、`plugin_host.h`、`plugin_native_notice.h`、`wide_cinematic_custom.h`、原生 `build.cmd`。`client_runtime.cpp` 接入 `ThirdPartyTick`、帧回调渲染、插件停止与 `DllMain` 清理；`wide_client.h` 接入 `WideCinematic::Tracker` 的剧情镜头观察和释放逻辑；`build_shortcuts.cmd` 支持客户端/插件单独构建及 `/Brepro`。
- `build.ps1` 先编译原生组件，再将 `artifacts/客户端组件/us100_shortcuts.dll` 的 SHA-256 通过 `CN100MenuBuild` 写入启动器程序集；`LauncherShortcuts.cs` 识别本次摘要并保留本项目已有旧组件摘要。
- 保留 12 个 AI/队友原生头文件和 B 版菜单/设置/快捷键代码（1.3 公开版对这些文件的差异是移除典藏扩展或改称内辅，不是新增功能）。`client_runtime.cpp` 已在 S3/S4 阶段切换到服务端 `client-current`。
- 验证：`pwsh -NoProfile -File .\build.ps1 -项目 客户端组件` 与 `-项目 全部` 成功，两个 DLL 为 x64；受控样例验证 ABI 不匹配和重复 ID 被跳过，加载、三次 tick、一帧、卸载顺序正确；启动器元数据与本次内辅摘要一致。未打开真实客户端窗口。

#### S1 C48 耐久报损与 C408 单件提取（已完成代码验证）

- `Game/Systems/GameServer.cs`：从 C39 首杀移除 `CombatWearAsync` 调用；`case 48 → CombatWearAsync` 独立报损；`case 26/235/408 → HandleDisassembleAsync`。C48 继续要求 1 字节体、副本保护、非结算/非加速/非死亡与 `GoodsReplay` 防重放，成功仅回 `{1,wireSlot}`。
- `Game/Systems/AuctionHouse.cs`：新增 `TryParseDisassemblyHeader` / `DisassemblyAck` 纯函数并在处理链复用。C408 为 6 字节 `[profession][toolLo][toolHi][list][slotLo][slotHi]`，只接受城镇、职业匹配、合法提取器与 `GoodsReplay` 未命中；回包不带槽位计数前缀、只回显目标槽。C26 支持 `PortableDisjoint` 便携分解机消耗与 1 秒冷却。因本仓库无 1.3 的 `NativeGearLimitsCN` 类型，未引入该依赖，保留本地 `NoDisassembly` craft mark。
- `Persistence/CharStore.Disassembly.cs`：新增 5 档 `PortableDisjoint` 工具及 `CommitDisassemblyWithPieces` 的便携工具事务扣减。
- 验证：`cn100-selftest` 中 C48 单点扣耐久/破损/非法线位拒绝与 C408 帧头、回包、C26 多槽回包均 PASS；1.2 口径 MISSING 从 2 降为 0，1.3 口径从 18 降为 16。

#### S2 数据账号资源、规则、角色栏扩容与服务端契约（已完成代码验证）

- 数据：`Server/DNFServer/Resources/` 5 张 JSON 表对账 1.3——`all-job-skills.json`、`awakening-skill-caps.json`、`initial-job-skills.json` 除本地 job `5`、`14` 外全部一致；`awakening-profiles.json` 本地 199 项覆盖 1.3 的 193 项并保留额外 6 项；`extended-quest-rooms.json` 与 1.3 完全一致（`92271`、`92291` 的 `Enemies` 已补 `406`）。`ModRules.cs` 新增可选 `GmMergedItemFields`，兼容旧规则且不参与物品/奖励判定。
- 角色栏：新增 `Persistence/CharStore.RosterExpansion.cs`；`FileDb.ExtraRosterSlots` 与 PostgreSQL `accounts.extra_roster_slots` 支持默认 50、每账号最高 100。C64 校验 `103660 / 2660239×1 / 2900 点券` 与目录一致，C44 券和 C160 十个包装礼盒走同一服务；文件模式以 `StageRoster()` 一次提交，PostgreSQL 模式以行锁事务同时写角色状态和账号容量，失败回滚且不扣费。`GameServer.cs`（C5/C44/C64 与 N2 `Packets.Roster` 容量参数）、N66 容量通知、`RosterOrder.cs`（C295 收藏）和 `GameServer.Gifts.cs`（C160）按账号容量同步。
- GM/角色服务：`GmWeb/GmApplication.cs` 返回 `status.directGifts=true`，新增 `client-current`（`GameServer.ClientCurrent.cs`），GM `mail` 改为直接入包；`Persistence/CharStore.GmDirect.cs` 用 `gm_bag_receipts` 做单件/批量幂等流水，不写邮箱与 `mail_receipts`；`GameServer.GmTown.cs`/`GmPanel.cs`/`GmDelivery.cs` 补直接入包刷新与批量回执；`AdventureOffers.AccountGift` 复用现有账号材料判定。
- 条件编译修复：`GameSession.RelayVisit` 移出 `CN100_SHORTCUTS` 守卫，`-p:CN100Shortcuts=false` 与 `true` 均 0 警告 0 错误。
- 验证：`cn100-selftest` 4 项与既有 31 项离线自检全量 PASS；默认 `audit_opcodes.py` MISSING 0，1.2 MISSING 0，1.3 MISSING 16（S3/S4 范围）。

#### S3 装备、交易、外观（已完成代码验证）

- 迁入 1.3 主体与依赖：`NativeConversionCN`（C271）、`CharStore.ChronicleBreath`（C370）、`GameServer.MonsterCards`/`MonsterCards.Pvf`（C406/595）、`EpicProductionCN`（C1410/1413）、`CharStore.PreyCraft`/`PreyCraftCN.Pvf`（C1556/1596/1636）、`CharStore.DarkRevelation`（C1597）、`AdditionalRaidTrophyCN`（C1737）、`EpicChoiceCN`（C1847）、`CharStore.AvatarWindows`（C1585/1587）、`GameServer.NativeAvatarForms`（C1950 武器克隆），以及 `AvatarSkinSockets`、`CharStore.AvatarCopies`、`AvatarCraftCatalog`、`GiftCatalog`、`EmblemRecipesCN`、`OzmaChange.Pvf`、`UniqueBeasts.Pvf` 等依赖；`CraftState` 增加称号附魔字段。
- 配套边界：背包扩展、强化/继承/附魔/护石、账号金库、兑换及本地礼盒沿用本仓库既有实现；1.3 独有的 `BagExpansionCN`、`NativeGearLimitsCN`、`GiftCatalog.NativePacks/NativeSelection`、`InventoryRepackCN` 等辅助表未整包覆盖，C26/C408 保留本地 `NoDisassembly` craft mark 校验。
- 同号裁决：C1787 神器装扮保留 `GameServer.AvatarCompound.cs`；C1782–1784/1822/1823/1891 等继续走本地 Miang 路由；C201/467/527/1539 等不因同号直接覆盖。

#### S4 任务、地图、结算与公会扩展（已完成代码验证）

- `TravelPotionsCN`（C237）及 `TownResume.PotionLanding`/`PotionInnExit` 适配本地权限落点；活动 2646 已在 `ActivityControl` 实装集合中；爱莎、乔安许可/次数（本地 `LandLeft` 账本）、双祭坛、代号希望、智慧引导、裂缝、圣域、漩涡、希洛克、黑鸦、奥兹玛与公会副本沿用本地已验收实现。
- 默认基线更新补齐：`GameServer.GuildExtras.cs`、`CharStore.GuildExtras.cs` 与 `Guilds.cs`/`CharStore.GuildClient.cs`/`GameServer.Guild.cs` 迁入公会评分与月榜（C1498/C1499）、小组（C1774/C1775/1908–1912）、红包（C1294/1296/1297/1298/1256/1910）、C262 货物历史与密印；`TryGuildAsync` 守卫补 262；C47 返回禁止丢弃包；C604 复用怪物卡片升级入口但仅接受城镇 `body.Length==4+3*body[3]` 备用布局。旧的 C1499 空榜拒绝桩已由正式月榜替换。
- 原生 `client_runtime.cpp` 的在线角色查询切换为 `client-current`；`GmApplication` 已提供该操作。
- 1.3 独有的 `JoannEntry/Tickets`、`MetroRiftCN`、`Sanctuary*`、`TpTraining.Pvf`、`NativeGrowthCN` 等辅助文件未整包覆盖，保留本地对应的许可/次数、地图与结算模型。

#### 验证与交接

- 构建：默认、`CN100Shortcuts=false`、`CN100Shortcuts=true` 均 **0 警告 0 错误**；`build.ps1 -项目 全部` 通过（服务端、两个原生组件、启动器、独立入口）。
- 自检：`cn100-selftest` 6 项与既有 31 项全量 PASS；`CN100S3SelfTest`/`CN100S4SelfTest` 覆盖新增规则、协议构包与入口判定。启动器布局与 MOD 测试 PASS。
- 对账：poemtry **325 / 433 / common 283 / 42 项守卫覆盖 / MISSING 0**；1.2 **342 / 433 / 342 / MISSING 0**；1.3 **364 / 433 / 364 / MISSING 0**；`opcode-audit.json/.txt` 已同步。
- 未修改 `dist/`、玩家数据，未推送远端，未启动真实客户端或游戏；实机登录、窗口、MOD 应用/撤销、宽屏剧情镜头、AI 队友、内辅快捷键、插件加载、新职业、角色扩容、GM 直接入包、任务与副本由用户在同版成套发行环境验收。1.3 独有辅助表若后续需要与本仓库等价能力合并，应逐项核对扣费提交、锁定、存档迁移与回执后再迁入，不以覆盖替代。

### MySQL B0 存储基础与全新服务端增补（2026-12-29，阶段进展）

- 按 [MySQL 全量持久化迁移与双版本登录器重构计划](../Planning/MySQLMigrationAndDualLauncherPlan.md) 的 B0 先行：在 `Server/DNFServer/Persistence/Storage/` 新增独立 MySQL 8.4 基础层，含连接与版本门禁、两条内嵌迁移（7 张基础表）、迁移/结构校验、单写租约与 fencing、`READ COMMITTED` 显式事务单元、对象修订 CAS、稳定序列、幂等回执、发件箱、持久任务及 CLI `mysql-b0-migrate` / `mysql-b0-validate` / `mysql-b0-selftest`。
- 真实 MySQL 8.4.10 隔离实例下 `mysql-b0-selftest` 9 项全部通过，覆盖迁移重跑与校验和漂移、租约换主、回滚、提交结果未知、修订 CAS、幂等回执、发件箱、任务和缺表/引擎门禁；命名测试库首次迁移 applied=true、重复 applied=false，结构校验通过，迁移 2 条、基础表 7 张，临时库清理 0 残留。测试实例、测试库和临时缓存已清理。
- 验证：`dotnet build Server/DNFServer/DNFServer.csproj -c Release -v q --nologo -m:1 -p:UseSharedCompilation=false` 为 **0 警告 0 错误**；新增离线包仅用于构建，`Tools/MySqlOfflinePackages/` 与 `NuGet.Config` 已包含 MySQLConnector 3.0.0 及实际使用的抽象包 10.0.15。对账为 poemtry **325 / 433 / common 283 / 42 项守卫覆盖 / MISSING 0**，`opcode-audit.json/.txt` 已同步。
- T0/G0 固化：`Tools/StorageAudit/t0-persistence-catalog.json` 记录由服务端反射与持久化源码重建的 486 个类型化叶字段（覆盖 34/34 个 `FileDb` 根）、160 个动态 JSON 键（204 处源码位置、205 次引用）、5 条参考到目标映射及 190 个源文件指纹；未登记缺口为空。动态目标为 `s9_character_domain` 157 个、`s9_account_cargo` 3 个，均为后续批次须物理落实的逻辑目标，不能替换为整包不透明列。`g0-source-ledger.json` 按负责人确认记录父目录下开发组共享自有项目可复用，同时保留第三方 MySQL/依赖/游戏资源的分发边界。`StorageT0Catalog.cs` 与 `StorageB0Commands.cs` 将 T0/G0 接入程序集内嵌清单和 `mysql-b0-t0-export` / `mysql-b0-catalog-check` 门禁，`build_t0_catalog.py --check` 通过。
- 全新空库干跑：`StorageB0DryRun.cs` 与 `mysql-b0-dryrun --report <path>` 只读取专用 `DNF_MYSQL_TEST_CONNECTION`，随机创建并确认目标为空库，顺序验证迁移/结构/重放、内嵌 T0/G0 门禁和事务基础设施烟雾，最后仅删除自建临时库。2026-12-29 在隔离便携 MySQL 8.4.10 实测输出 PASS（T0=486、dynamicKeys=160、G0=7、`legacyImport=false`），清理后临时库残留为 0，测试实例已停止并删除临时目录；未读取旧 JSON/旧数据库，未导入正式历史数据。
- 边界：接口、失败语义与交接规则见 [MySQL B0 实现契约](../Planning/MySQLB0ImplementationContract.md)，T0/G0 与干跑细则见 [B0 T0/G0 映射与干跑契约](../Planning/B0-T0-G0-MappingAndDryRun.md)。本阶段未把 MySQL 接入 `run`/`stop`/`initialize-db`、现有 `CharStore` 或任何业务存档，未导入历史数据，未删除 Npgsql/JSON 分支，未移动或修改登录器；不将骨架完成等同于旧后端退场。当前目标为全新服务端，B0 中静态叶字段映射、G0 决策与全新空库干跑已完成；历史正式导入不在本次验收范围。按负责人指令暂停于 B1 之前，等待下一阶段指令。

### MySQL B1 账号、角色与身份存储批（2026-12-29，阶段进展）

- 按负责人指令在 B0 后继续 B1 的独立存储层：新增嵌入迁移 `0003_b1_identity_roster.sql`（版本 3），一次新增 9 张表（`s9_accounts`、`s9_cloud_identities`、`s9_account_bans`、`s9_account_roster`、`s9_characters`、`s9_character_names`、`s9_former_character_names`、`s9_roster_orders`、`s9_roster_order_items`），现共 16 张表；未改历史迁移 0001/0002，迁移校验和/重放语义保持。共享迁移清单、结构校验与 B0 回归自测计数同步到版本 3。
- 存储 API 落在 [StorageIdentity.cs](../../Server/DNFServer/Persistence/Storage/StorageIdentity.cs)、[StorageRoster.cs](../../Server/DNFServer/Persistence/Storage/StorageRoster.cs)、[StorageB1Commands.cs](../../Server/DNFServer/Persistence/Storage/StorageB1Commands.cs)：PBKDF2-SHA256 密码散列、账号启停与修订、云身份预配/显式绑定、封禁与到期判定、登录决策；账号槽位容量 CAS、角色 ID 稳定序列分配、规范化名字唯一、改名旧名保留 180 天与历史追溯、排序普通/收藏命名空间 CAS、禁用账号写操作拒绝及角色删除清理。新增 CLI `mysql-b1-migrate` / `mysql-b1-validate` / `mysql-b1-selftest`。
- 验证：Release 构建 0 警告 0 错误；在隔离的本地 MySQL 8.4 临时实例运行 `mysql-b1-selftest`，9/9 通过（身份规则与密码格式、本地账号认证、云身份预配绑定、封禁生命周期、名册容量 CAS、角色创建约束、改名保留、排序显示删除、并发名字与排序 CAS）；B0 `mysql-b0-selftest` 回归 9/9 通过（迁移 1–3 应用、结构校验、重放无操作）。测试临时库、进程和目录已清理，DNF 默认测试配置产物已删除。静态门禁：持久化边界审计通过（31 个文件/98 个唯一行/104 次命中；34 个根字段；旧 PostgreSQL 34 个文件/266 行登记）、T0 目录 `typed=486 dynamic=160`、`mysql-b0-catalog-check` 通过，opcode 对账 `MISSING 0`（B 独有文件 707，报告已同步）。
- 当轮交接边界（随后由下节所述运行期接入取代）：[MySQL B1 实现契约](../Planning/MySQLB1IdentityRosterContract.md) 的独立存储批最初只冻结 schema 与仓储 API，当时尚未接入运行期 `run`/`stop`/`initialize-db`、现有登录/建档/名册/封禁处理器、`CharStore` 或云断言服务，旧 Npgsql/JSON 仍是当时运行权威；未导入历史数据、未改登录器。

### MySQL B1 运行期接入、处理器与旧初始化归档（2026-12-30，阶段进展）

- 旧 `CharStore` 中已无调用方的 PostgreSQL `SchemaSql`、`InitializeDb()`、`ValidateDb()` 原文已移到 `Server/DNFServer/Persistence/CharStoreArchive/LegacyPostgresInitialization.cs.txt` 并补充归档说明；活动代码不再携带旧 PG 建表/初始化定义，其他本地文件/Npgsql 业务分支未删除。
- 运行期新增显式 `Storage` 配置和 [StorageRuntime.cs](../../Server/DNFServer/Persistence/Storage/StorageRuntime.cs)：开启 MySQL 时先校验 schema，再取得带 fencing 的世界写租约，后台续约，`run` 退出时释放；同一 scope 的第二实例被拒绝。`AuthHttpHost` 的本地注册/登录和 `GmPipeHost` 的 solo profile 入口在显式 MySQL 模式调用仓储，`storage-migrate`/`storage-validate`/`storage-status` 与 MySQL 模式 `create-account` 已接入；`initialize-db`/`validate-db` 复用 MySQL 实现；默认仍是 `local-file`，未静默回退。
- B1 游戏会话与名册处理器已接入显式 MySQL 模式：[GameServer.MySql.cs](../../Server/DNFServer/Game/Systems/GameServer.MySql.cs) 处理 op1/3/5/6/8/585/684/295（登录、退出、建角、删角、名册/JT/items、登录报告、名字可用性、排序），[Packets.MySql.cs](../../Server/DNFServer/Network/Packets.MySql.cs) 适配名册封包；会话在 `StorageRuntime` 租约下操作 B1 仓储，且不初始化本地 `state/store.json`。op4（进入游戏）、op135（改名）及未登记玩法操作显式返回失败并记录 `DIAG mysql-*-unavailable`，不写旧 JSON/PG。
- 验证：Release 构建 0 警告 0 错误；隔离本地 MySQL 8.4.13.1 临时实例下 `mysql-b1-selftest` 11/11 通过（前 10 项覆盖身份/名册/并发/显式 runtime 租约与认证，第 11 项 `runtime-roster-and-legacy-isolation` 覆盖运行期名册与旧存储隔离），`mysql-b0-selftest` 回归 9/9；`storage-migrate`/`storage-validate`/`storage-status`/`create-account` CLI、真实 `start`/`run`/`stop` 与本地 HTTP 认证烟雾通过。静态门禁通过（32 文件/100 唯一行/106 次写入；34 Npgsql 文件/266 行；T0 486/160；opcode `MISSING 0`）；临时实例、库和目录已清理。
- 边界：B1 仅完成账号、角色、身份和名册运行路径；进入游戏、改名、玩法/社交/交易等业务存档（B2–B8）、GM 业务操作、云断言/T7、正式历史数据导入和启动器未迁入；默认 `local-file` 路径与旧 Npgsql/JSON 分支仍保留，不能宣称全量数据库迁移完成。按负责人指令暂停于 B2 之前，后续先迁单机登录器；待新单机架构与目录方案明确后再开工，现有固定/中文目录暂不调整，本轮不开始登录器迁移。

### 单机登录器迁移（2026-12-30，阶段进展）

- 按负责人给出的单机架构完成登录器迁移并固化发布布局 `DNF100CN/{LauncherUI,Server,Client(可选),DNFLocalLauncher.exe}`：`build.ps1` 产出 `artifacts/DNF100CN/`，`DNFLocalLauncher.exe`（.NET Framework 4 入口）只加载同级 `LauncherUI/LauncherUI.exe` 并做自检/接管；`LauncherUI` 随包私有 .NET 10 桌面运行时与 WebView2，界面资源、`UI/Wallpapers`（18 张 `bg*.webp` 新壁纸 + 4 张旧壁纸）、`LauncherUI/Mods` 与设置全部位于根内。
- 目录/路径：`ClientLocation` 支持 `Client` 目录 0–3 层不区分大小写自动发现 `DNF.exe`，也支持首页自由选择任意目录（含中文/空格/外部卷）；手选持久化为相对路径或绝对路径，配置损坏/目标失效时不静默回退；整包移动保持可用。MOD 管理目录改到 `LauncherUI/Mods/<客户端标识>`，清单增加全字节校验缓存，PVF 原始备份与异卷部署先校验后原子发布。
- 数据库与服务端控制：`LocalDatabase` 监督随包 MySQL 8.4（独立数据目录、DPAPI 凭据、随机 `dnf_runtime`/`dnf_migrate`/`dnf_shutdown` 账号、端口与 PID/实例 UUID 校验、Job Object 兜底、优雅 `SHUTDOWN`），或按 `Server/database.json` 使用外部 MySQL（只校验 UUID/版本/库，不启动/不关闭）；`GameRuntime` 依次执行准备目录、`storage-migrate`、`run`、PID/ready/管道 `solo-runtime` 核对、`stop`，拒绝旧 `state/store.json` 与 `local-file` 回退；凭据仅经一次性进程环境传递，不落配置或日志。
- 界面与功能边界：首页改为 DNF100CN · 精灵之诗主题（`artifacts/pic/DNF.ico` 作为图标）；保留 MOD 管理、工具箱、启动/服务日志、原画切换、启动日志收集；GM 仅保留“GM 管理暂未开放”入口，待 MySQL 服务端迁移完成后重新接入；存档编辑/换机/旧 GM 页面不再挂到首页。
- 验证：`pwsh -NoProfile -File .\build.ps1` 发布成功且服务端 Release 构建 0 警告 0 错误；`TestLauncherLayout.ps1`、`TestClientLocation.ps1`、`TestLauncherMods.ps1`、`TestLocalDatabase.ps1`（14 项：端口占用、未知数据保留、中文路径首启、密钥分离、DDL 拦截、外部实例不接管、优雅停机与幂等关闭）、`TestLocalLauncher.ps1`（真实本地 MySQL→迁移→服务端启停→端口冲突清理→无客户端→中文路径→重启→退出归属）全部通过；`audit_opcodes.py` 输出 `MISSING 0`。未验证项：真实 Windows 桌面交互、客户端拉起/注入及游戏内流程由负责人验收；云登录器、GM 业务对接与 B2–B8 仍未开始。

### 新参考与实施顺序复核（2026-12-30，仅规划）

- [迁移计划](../Planning/MySQLMigrationAndDualLauncherPlan.md) 第 2.5、8 节补充三套参考及先后依赖。建议延续 MySQL 8.4，先核对 op4 所需 B2/B3 数据，单机界面优化并行，GM 在 B8 验收后分批接线。参考 PostgreSQL 的角色槽位与 B1 不同，不能以同版本或页面齐全代替后端兼容性验证。
- 此次仅调整计划，未执行参考 SQL、变更协议或开放玩法及 GM 操作；上节的客户端待验项不变。

### P0 迁移交叉对账（2026-12-30，静态契约）

- 完成 [P0 对账入口](../Planning/P0/README.md)：参考 PG 的 48 表/373 列、6 函数/2 触发器逐项映射到批次、T0 锚点、MySQL 8.4 处理及验收；101 条 GM 调用按原序映射请求、命令、权限/审计/防重与取舍。T0 反向索引覆盖 34 根、486 个类型叶、160 个动态键；创角 27 键补齐位置、决斗履历与疲劳日等扫描缺口，明确 B1 仅身份名册不足以开放 op4。
- 核对普通选角、创角、退角/断线重登与 C135 的实际副作用：需联动 B2/B3 初始化、B4 邮件、B5 关系、B6 活动奖励和 B7 规则；未发现买卡写 `cash_rename_pending=true` 的生产路径，资格取得待确认。保留本项目槽位 0–99、同账号婚姻、红包账号日限、活动编号、点券补足与账号仓库容量公式等差异；B0/B1 仅 16 张实建表，参考表都是逻辑依据，不宣称新建或已接入。
- 新增 `Tools/StorageAudit/audit_p0.py`。运行 `python -X utf8 Tools/StorageAudit/audit_p0.py` 与 `--reference artifacts/DNF100SP`：静态覆盖、DDL/CSV 顺序与定义、GM 101 条源行及快照摘要、27 个创角键、161 个文档链接和源码行锚点全部通过；`audit_opcodes.py` 为 A 325/B 433/common 283、A-only 42 有守卫、B-only 150、`MISSING 0`，持久化审计仍为 32 文件/100 唯一行/106 次写入、旧 PG 34 文件/266 行，T0 为 486/160。本轮未改业务代码，按文档规则不做编译、数据库或客户端验证；下一阶段为 B2/B3 实现，GM 与单机界面不在本轮开放。

### MySQL B2/B3 第一批（2026-12-30，存储与创角事务）

- 新增嵌入迁移版本 4 `0004_b2_character_state.sql`（`s9_character_growth/state/skills/quests/documents`、`s9_account_documents` 6 表）与版本 5 `0005_b3_wallet_assets.sql`（账号/角色钱包、容器、账号资产、角色/账号物品、材料、皮肤、会员 9 表），与 B0/B1 合计 31 张实建表；未改已发布 0001–0003。新增 `StorageB2.cs`、`StorageB3.cs`、`StorageCreationCatalog.cs` 与 `StorageB2B3Commands.cs`；`MySqlDomainException` 作为 B2/B3 领域错误基类，B1 `MySqlIdentityException` 继承之；`StorageMigrations` 目录与结构校验扩展至版本 5/31 表，B0/B1 自测迁移计数同步为 5。
- 创角事务：`StorageRuntime.CreateCharacterAsync` 在 B1 建角后同一 UoW 内调用 B2 初始化（经验=等级阈值、位置 38/0/1677/222、教程 false、初始技能、空任务/文档）与 B3 初始化（账号仓库容量下限 240/点卷补足 1,000,000 不高扣不降级、角色金币 0、容器 0/0/16、静态职业表初始装备 6 件、全局物品实例序列 `b3.items/instance`）；任何失败整笔回滚。B2 提供成长/位置/教程/技能/任务/版本化文档仓储，B3 提供钱包/容器/物品增移删/账号仓库物品/材料/皮肤/会员仓储，均按账号→角色→聚合→序列锁序与修订 CAS。`GameServer.MySql.cs` 创角失败捕获扩展为 `MySqlDomainException`；op4/op135 与未登记操作仍显式拒绝。
- 验证：Release 构建 0 警告 0 错误；隔离 MySQL 8.4.13.1 临时实例（端口 33409，测试后停止并清理目录）运行 `mysql-b2-b3-selftest` 9/9 通过（创角初始化/成长投影/状态文档/回滚与禁用账号/点卷仓库下限/钱包守恒/物品材料会员/删角级联/运行期创角）、`mysql-b0-selftest` 9/9、`mysql-b1-selftest` 11/11；`audit_persistence.py`（32 文件/100 行/106 次写入、34 个 Npgsql 文件/266 行）、`build_t0_catalog.py --check`（486/160）、`mysql-b0-catalog-check`、`audit_p0.py` 与 `audit_opcodes.py`（`MISSING 0`）通过。
- 边界：仅第一批存储与创角事务，未改协议/opcode 分派或客户端；op4、C135、进入城镇、技能上限重算、任务奖励/邮件/社交/活动（B4–B7）、账号仓库物品转移、宠物与 GM 仍未接入，`local-file` 仍是默认模式；不能视为 B2/B3 全量完成或可进入游戏。接口见 [B2/B3 领域契约](../Planning/MySQLB2B3DomainContract.md)。

### B2/B3 余项、B4–B6 与选角退出回读（2026-12-30）

- 新增迁移 0006–0009（宠物实例、B4 邮件/附件、B5 公会/好友/黑名单/婚姻、B6 疲劳/决斗/教程/冒险团/计数器/奖励回执），共 48 张实建表；未改 0001–0005。
- B4 投递/领取使用 `s9_receipts` 幂等，领取物品入 B3 背包、金币/点券入 B3 钱包，同事务写回执；B5 公会创建扣 30 万金币并与成员/仓库状态同事务，婚姻为同账号异职业 30 级、活跃成员占用与修订 CAS；B6 疲劳按 UTC+8 06:00 跨日补满一次，奖励回执防重，任务 6404 与 Lv.100 满级邮件随选角幂等发放。
- `StorageRuntime` 新增 `SelectCharacterAsync`（成长校正、疲劳跨日、冒险团登录日、6404/满级邮件与全量快照）和 `SaveCharacterExitAsync`（B2 位置 + `last_public_town` 文档）；MySQL 会话接入 op4（ACK4 221 字节 + N36 + N1）、op35/623 位置、op7 返回名册与 C3 退出保存；op135 仍显式拒绝。
- 验证：临时 MySQL 8.4.13.1 上 `mysql-b4-b6-selftest` 5/5（含新 `StorageRuntime` 重启回读）、B0 9/9、B1 11/11、B2/B3 9/9；服务端 Release 构建 0 警告 0 错误；`audit_persistence.py`、`build_t0_catalog.py --check`、`audit_p0.py`、`audit_opcodes.py`（`MISSING 0`）通过。未验证真实客户端 TownBurst/游戏内流程、op135、公会仓库存取、婚姻预约婚礼、拍卖交易、B7/B8 与云服务；`local-file` 仍为默认。

### P1 入城视图、引导接取与删角/退出保护（2026-12-30）

- `3f6eb85` 为工作树实况基线：在上段三个入城包之后已有临时 `CharStore` 视图、`SelectBurst`/`TownBurst`、N1363 与冒险团命名。此次沿用唯一视图和 `SendLock`，C4 忙时在写入前拒绝，C5 不再把未找到的角色映射到序号 0。B1 删角与 B4 待领附件、B5 公会/活跃婚姻检查必须同事务；账号仍无销号命令，有角色时 FK 限制删除。
- C31 只接入已核对的引导 3145：原资格检查后用 B2 修订追加已接任务，提交后才更新会话并走既有回包，重放不重写。C7/C3 按原会话修订保存，公共城镇单独校验且保留未知字段，冲突整笔回滚，不回成功包。C7 领域冲突保留原阶段，C3 释放视图。临时视图不是完整存档，交付、放弃和奖励仍须联动 B2/B3/B6 后验证。见[运行契约](../Planning/MySQLB4B6AndSelectFlowContract.md)。
- 验证：Release 0 警告 0 错误；[隔离真库回归](../../Tools/BuildScripts/TestMySqlStorage.ps1) B0 9/9、B1 11/11、B2/B3 9/9、B4–B6 7/7。旧修订 C7/C3 仅收到失败帧；新连接重选 N561 从空列表变为 `[3145]`。单机布局、客户端路径、MOD、数据库管理与隔离启停重启通过。T0 重新导出核实来源，仅更新定位/指纹和新增视图来源，486/160 不变。P0 双模式及持久化审计通过，opcode A 325/B 433/common 283，A-only 42 全守卫、B-only 150、`MISSING 0`。未改 0001–0009，未操作真实客户端，未开放 C135、GM 或云端。

### B0–B6 迁移兼容与引导状态收口（2026-12-31）

- 迁移审查发现 0001–0009 原先只校验历史与表引擎，旧 B1-only 或 B2/B3-only 角色升级后缺成长/资产/疲劳/决斗行。保持 0001–0009 不改；执行器新增列、默认、排序规则、键、外键、CHECK 结构核对，失败不登记，历史必须连续。`StorageLegacy` 按迁移应用时间识别可补的完整缺失批次，部分缺失与升级后空洞拒绝；补齐已有账号不追加点券/容量，重复执行为 no-op。`storage-migrate`、各 `mysql-b*-migrate` 成功后调用，另有 `mysql-b0-legacy-complete`。
- C32 只对已选 MySQL 的 3145 经 B2 修订删除 accepted 并提交，同步视图后原包序回应；重复/不支持/冲突拒绝。C31 支持重接。教程完成标记改异步先持久化再发布，重复不增修订；`CompleteNativeTutorialRoomAsync` 持久化失败不发 N31。3145 交付、经验/奖励/背包同事务、教程物品和掉落仍未迁移。
- 验证：Release 0 警告 0 错误；隔离 MySQL 8.4.13 上 B0 10/10（含真实顺序迁移和旧角色补齐）、B1 11/11、B2/B3 9/9、B4–B6 7/7；C31→C32→C31 与教程标记在真实数据库及新连接重选回读，重放修订不变。T0 重新导出仅视图来源指纹变化，486/160 不变。持久化审计、T0、P0 双模式通过；opcode A 325/B 433/common 283、A-only 42 全守卫、B-only 150、`MISSING 0`；新增两个 B 独有源码文件后 `B only .cs` 722→724，已刷新审计生成物。未启动真实客户端、未操作玩家库、未发布或推送。

### P1 3145 交付、教程奖励与单机初始化验证（2026-12-31）

- 3145《林纳斯的请求》沿用副本 3 的 76126 清房验证；B2 文档恢复重登进度，C32 清除进度，C34 的任务完成、经验/等级/技能、B3 奖励和 B6 回执同事务。复用现有任务奖励算法，只写本操作的类型化改动。隔离库注入奖励槽占用后整笔回滚，重试得到 1,668 EXP、Lv.2 和 `10165055 ×1`，重复交付不增发。
- C143 flag38 的 `8474 ×1` 和持久凭据同时提交；C44 使用同一药水按槽位和修订扣减，不重置领奖凭据。7115 的固定掉落 415/18、421/17 按房间、击杀和本次入场回执处理，重选回读 35 金币。通用活动掉落及普通战斗经验仍不在此次迁移范围。
- B6 新回执绑定实际资产与声明载荷，旧 6404 固定载荷仍防重；B4 拒绝溢出发送者 ID 和负时间。旧角色补齐移至取得租约后的运行阶段或显式命令，不要求受限 DDL 账号具备 UPDATE。
- 验证：隔离 MySQL B0–B6 37/37；Release 0/0；持久化、T0 486/160、P0 双模式通过；协议 A325/B433/common283/`MISSING 0`，B 独有源码 729。新发布核心通过登录器隔离副本的空库迁移、端口冲突保护及两次启停，再更新 `dist/DNF100CN`。用户要求空库实机验证，旧本地 MySQL 数据、凭据及单机身份已停机成套备份，不启动真实客户端。不提交、不推送。

### 迁移暂停检查点（2026-12-31，未完成）

- **暂停决定**：用户实机验证后确认迁移方向存在结构性缺陷，指示提交当前分支代码并暂停本次迁移的全部计划。当前分支只作为可回退检查点；不继续修复、不发布新包、不提交后续迁移，也不推送。此前已更新到 `dist/DNF100CN` 的服务端与封存备份保持原样，由用户决定后续处理。
- **结构性原因**：MySQL 选角后仍把类型化快照转成 `CharStore`/`FileDb` 临时角色视图，继续运行旧玩法处理器。多数玩法写入只改临时视图并被 `SaveFile` 丢弃；目前已落库的主要是 B0–B6 身份/名册/钱包/容器/物品/邮件/关系等类型化仓库、3145 的接取/目标房进度/放弃/交付奖励、教程标记/药水及 7115 固定金币、退出位置等局部路径。不能把这些局部路径当作完整玩法持久化。
- **已发现但未修复（用户实机）**：① 冒险团每日金币/冒险硬币只按账号发放一次，但弹窗在每个角色登录后重复，未做到账号每日只提示一次；新手指引是否永久只展示一次未验证。② 个人金库初始阶段 16（264 格）、账号金库初始容量 240，仍是一次性全开，未还原参考项目的首次开启与分档扩容规则。③ 购买主背包扩展后进入副本或退回角色列表再进入会恢复未扩展状态。④ 副本内升级后再经任务经验升级会回退等级。⑤ 退到角色列表或重启后，等级/经验、SP、背包材料、晶块、灵魂和装备等回退；这些字段的通用玩法写点尚未实时持久化。
- **未保留的实验**：暂停前曾尝试以 `gameplay_view_v1`/`gameplay_account_v1` 文档保存临时视图快照；该方案会把整包 `CharStore` 状态双写进文档、进一步固化错误 owner，且未完成真库回归，已从工作树撤回，不纳入本次提交。
- **提交前验证**：回退实验后 Release 构建 0 警告 0 错误；提交前重新核对静态门禁与隔离回归结果，记录见本次提交及工作日志。未启动真实客户端，未操作玩家数据库，未再发布，未推送。

### MySQL 重写续接：B6 首批回执读取（2026-12-31）

- 接续 `0e2373a`，目标是由 MySQL 事务命令全面替换 `CharStore`/`FileDb`，不再扩展临时 JSON 写入。团本翻牌确认、希洛克征战掉落重现、故事卡待寄校验在 MySQL 会话直接按指定键读取 B6 回执。没有新增表、迁移或协议号。
- 旧回执字段尚未退场：其他玩法仍有去重读取、待领预留和发奖写入；资产与回执尚非普遍同事务。故事卡仅迁回执校验，邮箱发送/领取仍待 B4 切换。细节见[协议视图缺口盘点](../Planning/MySQLB0B6ProtocolViewGapInventory.md#第十七批2026-12-31b6-首批协议回执读取脱离临时视图)。
- Opcode 对账 A325/B433/common283，A-only 42 全守卫、B-only 150、`MISSING 0`；A/B 独有源码 99/742。持久化审计 Npgsql 0 行，T0 486/160。

### MySQL 重写续接：C43 首条资产与回执同事务（2026-12-31）

- 普通剧情材料 `3051 ×1` 使用 B3/B6 单事务，旧回执防止升级后补发；新回执不回播 JSON。已提交库存直接更新协议视图，重选时不会被旧恢复文档覆盖。范围仅此物，不包含普通金币或特殊奖励；其余旧写点不变。
- Opcode 对账 A325/B433/common283，A-only 42 全守卫、B-only 150、`MISSING 0`，A/B 独有源码 99/744。无迁移脚本变更。

### MySQL 重写续接：选角重建与读取优先级（2026-12-31）

- N715 改由类型化账号标志投影；C143 拒绝时不回成功、不写临时缓存，移除无调用的账号标志写穿队列。选角应用旧崩溃恢复文档后，3145、教程完成和药水 38 凭据按已提交 MySQL 状态校正；其他旧字段保持原恢复规则。退出阶段不会用临时角色视图决定 3145 的接取/完成状态。
- 后续按[迁移计划与逐域退出条件](../Planning/MySQLB0B6ProtocolViewGapInventory.md#4-后续批次顺序建议)推进，先奖励与资产、再邮箱和 B5、账号域及角色成长，最后移除通用 JSON 恢复与旧后端。Opcode A325/B433/common283、`MISSING 0`；A/B 独有源码 99/744。
