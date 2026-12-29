# 100CN 1.1–1.3 客户端与 1.3 公开版服务端迁移计划

**状态：C1、C2、C3、S1、S2、S3、S4 已完成代码迁移与离线验证；实机验收待用户在同版发行环境执行。** 目标为 S9A4 `develop`，盘点基线 `010b625`。以下盘点表格保留迁移前的差异基线；本阶段实际结果和验证证据见第 5–7 节及 [执行进度记录](OpcodeAndLogicGapAnalysis.md#100cn-11–13-客户端与-13-公开版服务端2026-12-29-规划)。本轮没有覆盖正在使用的发行目录、玩家数据或推送远端。

## 1. 依据与取舍

- 对照 1.1 修复源码 ZIP、1.2 修复源码、1.3 公开基础源码及当前仓库。`更新内容.txt` 第 1–45、46–102、103–145 行分别是三个版本的发行说明；以实际源码、资源和调用链确定可交付范围，不照公告整包覆盖。
- **1.3 公开包不是完整典藏版**。`编译说明.txt` 第 3、20–26 行明确保留普通登录、原生职业与组队、通用 MOD、真宽屏、内辅，新增 DLL 插件接口 V1，但不带典藏专属职业与智能组队扩展，也不含完整客户端或作者工程。保留本项目已有 AI、协战师与女蓝拳代码和数据。公告中的 65 职业、独立战术、职业专属演示与配套物品等增强须另有相应源码及资源才能按发行版验收，不用空实现替代。
- [既有迁移记录](OpcodeAndLogicGapAnalysis.md#8-执行进度按-a--poemtry-of-elves-为权威源逐步合入)中的“启动器不做”是上一批范围。本次明确纳入，不重开旧公会模型、已放弃的六个重复实现或无关 poemtry 路由。
- 对源码和常见文本消除 UTF-8 BOM、CRLF 差异后比较 SHA-256；补丁 ZIP 按非目录条目的相对路径和原始字节比较。按目录映射、资源改名及服务端唯一同名文件匹配；文件相同不代表接线和构建相同，未匹配也不等于功能缺失。清单按三版源路径并集统计，不包含仓库独有的所有文件。

## 2. 客户端盘点与实施顺序

| 源范围 | 1.1 / 1.2 / 1.3 文件数 | 当前项目和下一步 |
| --- | ---: | --- |
| 启动器顶层（含工程、图标和活动表） | 29 / 48 / 48 | 37 项与 1.3 相同，9 个 C# 文件和活动表仍是 1.2，工程保留仓库自有布局。不能只看工程里写的 `1.0`。 |
| 界面 | 9 / 33 / 35 | 28 项相同，更新启动器 HTML 和 4 个 GM 脚本。新增 `框架设置.css/js` 在上游项目中也被排除发布，区分源码收录和运行启用。 |
| MOD 管理顶层 | 15 / 15 / 16 | 6 项相同，9 项待更新，新增 `ModSkillReplay.cs`。沿用 `ClientLauncher/ModManagement`，不重复编译外部源码。 |
| PVF 合并 / 物品检索 | 12 / 14 / 14；4 / 4 / 4 | 对照 `ArchiveAdapter.cs`、`ModRules.cs`、合并脚本与 `ItemCatalog.cs`；保留仓库离线构建，另核对两侧工程和脚本名。 |
| 独立入口 | 1 / 1 / 1 | 当前入口不是三版中任一版本；启动器已支持接管事件，入口尚未配套。 |
| 原生组件 | 13 / 32 / 25 | 本项目 32 项与 1.2 相符。公开版 5 新增、6 修改、14 不变、12 不再提供；后 12 项保留。 |
| 内置修复 | 12,881 / 15,733 / 16,144 | 当前 12,795 项；相对 1.3 同路径同内容 11,072 项、不同内容 1,723 项、缺 3,349 项，当前包独有 0 项。不能只迁 1.2 → 1.3 的 411 新增和 13 修改。 |

### C1　先修通独立启动与宽屏资源（最小可验收批次）

1. 统一 [构建脚本](../../build.ps1)、[独立入口](../../ClientLauncher/StartupEntry/LaunchSingle.cs)、[启动器目录判定](../../ClientLauncher/Program.cs) 和 [服务端登录校验](../../Server/DNFServer/Application/SoloLogin.cs)。当前脚本发布到 `服务端/Launcher`，后三者按 `服务端/100CN典藏启动器` 查找。以已校验的中文发行目录为准，保留 `LaunchSingle.exe` 入口兼容性，不放宽路径和进程校验，不维护双份启动器。接入 `CN100_CHECK_AND_SHOW`，保留 `--check`、`--check-runtime`、旧版回退、缺件和双目录冲突拒绝。
2. [工程](../../ClientLauncher/Client100Launcher.csproj) 只嵌入 `CN100.WideRoomBorders.zip`，但 [读取端](../../ClientLauncher/LauncherWideRoom.cs) 要求 `CN100.WideRoom.wide_side.ani` 和 `CN100.WideRoom.wide_side_40.ani`。保留 ZIP 为单一来源，构建期按固定路径提取并嵌入两个逻辑名，缺件即失败。两张侧图归一化换行与 BOM 后和上游一致。
3. 验证：隔离输出构建入口与启动器，检查目录、程序集清单、两个资源可读、缺件与混合布局拒绝；只执行检查模式，不启动游戏。更新根说明及补丁文档中已过时的目录约定。

### C2　MOD、资源、检索与启动器界面配套迁移

- 从 1.1 补查 GM 城镇修改、清图/热键与宽屏；从 1.2 补查存档预览、备份、条件撤销、换机导入、中断恢复及脱敏日志。已对齐的代码不回放旧补丁。1.3 重点合并 `GmPanelItems`、`LauncherGm`、`LauncherTools`、`SessionExit`、`SoloTransferCheck` 和三份 `BugLogSummary`，连同活动表、界面及消息消费者验收。`LauncherShortcuts` 与 C3 配套。
- 按 [补丁约定](../../ClientPatchs/README.md) 更新 `BuiltInRepairs.zip`，保留 `_variants` 和原相对路径。1.2、1.3 各自的内置修复目录均与同版 `CN100.Repairs.zip` 逐项一致；对 `quest-text-v1/merge/string/quest.chn.str` 单独复核本地差异。核对活动开关、乔安入口、背包扩展、角色栏券、剧情与团本资源。禁止替换玩家 PVF、作品目录和存档。
- 当前 `CN100.Items.gz`、`CN100.ModRuntime.zip` 与 1.1 同摘要。更新时将同版索引、合并运行库、修复基线和 [构建准备脚本](../../Tools/BuildScripts/PrepareEmbeddedResources.ps1) 一起核验。制作期工程与离线发布分开；两个 `ModRules.cs`（合并端、服务端）分别检查格式兼容，在服务端支持前不下发新规则。
- 迁入回放路径与格式校验、导入、部署、撤销，覆盖非法路径、损坏 REP、重复导入与失败恢复；验证 GM 检索和作品覆盖优先级。只用合成测试数据，日志包不得包含存档、口令或令牌。

### C3　原生宿主、插件 V1、内辅和版本识别

- 对照新增 `build.cmd`、`plugin_host.h`、`plugin_native_notice.h`、`us100_plugin_api.h`、`wide_cinematic_custom.h`；逐段合并 `build_shortcuts.cmd`、`client_runtime.cpp`、`shortcuts.cpp`、`shortcut_menu.h`、`shortcut_settings.h`、`wide_client.h`。保留本地 `shortcut_companion_*`、`shortcut_art.h` 和 `shortcut_career_labels.h`，检查共用菜单、配置和消息边界。仅采用公开接口，测试用受控样例，拒绝不兼容版本或重复 ID。
- `全部` 构建先产出 `us100_client.dll` 与 `us100_shortcuts.dll`，再将本次内辅摘要作为 `CN100MenuBuild` 写入启动器程序集。保持仅构建主程序时无原生工具链也可构建；无有效组件时不误认旧输出。版本标识、内辅识别、菜单和启动器作为一组验收。
- 使用 Windows x64、.NET 10、PowerShell 7.2+、.NET Framework 4.x 编译器；原生组件另需 VS 2022 C++ 和 Windows SDK。核验 x64 产物、元数据、组件缺失与旧键位回退。匹配的 Esc 菜单布局需由配套 MOD 提供，不能把 DLL 构建成功视为实机可见。

## 3. 服务端：先区分基线缺口，再合 1.3 增量

使用同一份 [对账脚本](../../Tools/OpcodeAudit/audit_opcodes.py) 分别指定参考目录，`--out` 分开输出。它检查 `DispatchCoreAsync` 区间的 case 数字和 `TryGuildAsync` 守卫，不验证包体、消费者或业务语义。

| 参考 | 参考 / B / 共同 | 仅参考 / 守卫覆盖 / MISSING | 仅 B |
| --- | ---: | ---: | ---: |
| poemtry | 325 / 433 / 283 | 42 / 42 / 0 | 150 |
| 1.2 修复版 | 342 / 433 / 342 | 0 / 0 / 0 | 91 |
| 1.3 公开版 | 364 / 433 / 364 | 0 / 0 / 0 | 69 |

上表 B 列是 S3/S4 完成后的实测口径（S1 补齐 C48、C408 后为 408；迁移前为 406 / 342 / 346，见 [执行进度记录](OpcodeAndLogicGapAnalysis.md#100cn-11–13-客户端与-13-公开版服务端2026-12-29-规划)）。历史 318/318 是此前迁移时点的结果。S3/S4 补齐了 1.3 剩余的 16 个 opcode；同时 poemtry 参考源在迁移期间更新到 `eee1610`（A 由 313 增至 325），新增的公会小组/红包/排名（C1294/1296/1297/1298/1498/1499/1774/1775）、C262 货物历史、C47 禁止丢弃与 C604 怪物卡片备用入口也已按实现迁入并接入，三套口径均达到 `MISSING 0`。

`精灵的诗歌/src/FreshRoot` 从 977 到 1,042 个文件：新增 96、变更 345、公开版不再提供 31、未变 601。新增中 95 个未匹配，另 1 个 `GameServer.CrystalContract.cs` 已有本地实现；变更中 201 个本地仍等于 1.2、143 个存在独立差异、1 个 `GuildDungeonProgress.cs` 属旧公会模型。31 个缺省文件涉及队友、`ModCareers`、`ATInfighterSkills`、`ATParamedicSkills` 等，均非删除列表。另计 `服务端规则/ModRules.cs`，不混入上述数字。

| 批次 | 必须配套处理 | 最低验收 |
| --- | --- | --- |
| S1 既有分发偏差 | C48 耐久：B 当前从 C39 首杀调用要求 1 字节的 `CombatWearAsync`，应改为独立 C48 报损，不再从击杀触发。C408 单件提取需补 6 字节专用分支，不复用 C26/235 的包长假设。 | 非报损不扣耐久；重放、错误槽位、保护场景、提取器职业不符均不落账；复测正常死亡 N38、分解与拾取时序。 |
| S2 数据与账号 | 对照技能、觉醒、上限、初始技能及扩展任务房间 5 张 JSON 表；保留本地职业数据。同步 MOD 规则解析。角色栏为默认 50、按账号扩至 100，不直接修改全局上限；配套 C64、券/礼盒、建角、收藏排序和角色列表。 | 旧档读写、50/51/99/100、重复购买与满额拒绝；上游扩容仅支持文件模式，需单列 PostgreSQL 事务适配，未支持时拒绝且不得扣费。 |
| S3 装备、交易、外观 | C271/370 转换与异界气息，C406/595 怪物卡片，C1410/1413 史诗制作，C1556/1596/1636 普雷制作，C1597 暗黑启示，C1737 追加战利品，C1847 史诗转换，C1585/1587 装扮窗口，C1950 武器克隆。同步背包扩展、强化保护、继承、附魔、护石、双彩孔皮肤、金库、兑换及礼盒。 | 扣费和发放同一提交；材料不足、背包满、重复包、掉线重试、锁定与跨栏。回归金币契约混合购物车、共享材料和存档重开。 |
| S4 任务、地图与结算 | C237 移动药剂；爱莎、根特北门、92/94 级剧情、乔安许可与次数、双祭坛、代号希望、智慧引导、裂缝、圣域、漩涡、希洛克、黑鸦、奥兹玛与公会副本。补查升级攻击类型、TP、刃影奖励及剧情模型。 | 入口、折返、结算一次、撤退、重连和跨日；保留 P5 公会状态、奥兹玛理智、AI 同行限制和当前掉落回执。 |

**同号单独裁决**：C201 皮肤/装扮徽章；C467 本地 `HandleImageCommunicationAsync` 对公开版 `SloughCallAsync`；C527 本地 `crystal_selection` 对公开版 `premium_crystal_slot`，沿用一个角色选择字段；C1539 突击选择；C1586 当前是拒绝预设，需与 C1585/1587 一并核验；C1591 武器外观与林纳斯检查；C1787 神器装扮。先对照请求、条件尾、失败和通知顺序，再确定唯一路由。另复核 C44/211/212 城镇变身与远征分流，不直接接入 `RouteFifthAsync`。

## 4. 验证、交付与回滚

1. 客户端按目标执行 `pwsh -NoProfile -File .\build.ps1 -项目 入口`、`启动器`、`客户端组件`、`全部`，核对发布清单和嵌入内容；C1–C3 完成后再进入 S1。客户端与服务端共享的规则、物品和协议成套验证后才启用。
2. 服务端按资源 → 规则 → `CharStore` CAS/事务 → 会话与封包 → 路由顺序合入，不整文件覆盖核心类。执行 `dotnet build Server/DNFServer/DNFServer.csproj -c Release -v q --nologo -m:1 -p:UseSharedCompilation=false`，要求零警告零错误；用临时根目录执行既有及新增自检。涉及队友和内辅条件编译时验证两种开关。
3. 默认对账保持 `MISSING 0`；另以 1.2、1.3 的 `FreshRoot` 为 `--source` 分别复核，目标均为零缺口，不靠空 handler 或放宽统计达标。共享入口须有成功、拒绝、重复和包序证据。由用户实机验证启动、MOD 启停、宽屏、内辅、AI 与新职业回归、角色扩容、任务和副本。
4. 每批单独保留变更与原始资源摘要；失败时回退该批及依赖它的组件组合，禁止只换一端或自动降级已扩容存档。只使用隔离目录，不改玩家库、不覆盖在用发行目录，不自动推送或发布。

## 5. C1–C3 阶段结果（2026-12-29）

### C1　独立入口与启动布局

- 完成：统一发布目录为 `服务端/100CN典藏启动器`；独立入口接入目录冲突拒绝和 `CN100_CHECK_AND_SHOW` 接管事件；宽屏补丁由构建脚本从 ZIP 提取两张固定侧图并分别嵌入。详见 [执行进度记录](OpcodeAndLogicGapAnalysis.md#c1-独立运行入口和启动器发布布局已完成代码验证)。
- 验证：`pwsh -NoProfile -File .\build.ps1 -项目 入口`、`启动器` 编译通过；`Tools/BuildScripts/TestLauncherLayout.ps1` 覆盖资源摘要、缺件、双布局拒绝、只检查、接管事件和旧版回退。布局测试使用临时目录中的探针代替真实窗口。

### C2　MOD、资源、检索和启动器界面

- MOD 核心：`ClientLauncher/ModManagement/` 的 16 个顶层源文件全部对齐 1.3，新增 `ModSkillReplay.cs`；保留 `replayCount` 界面计数（这是 `UI/ModAdmin.js`，原名 `MOD管理.js`，相对 1.3 的唯一有意差异）。导入、替换和失败恢复继续走原有原子提交与 CAS 路径。
- 启动器业务与界面：更新 1.3 的 GM 发放、活动与日志展示、存档换机检查及相应界面；保留智能队友日志、AI/职业相关提示、回放计数和仓库自有离线构建。GM 直接入包需服务端 `status.directGifts=true`，旧服务端会被明确拒绝；活动 2646 与 `ExtraRosterSlots` 的完整联动属于 S2/S4，不在本阶段上线。
- 资源：`BuiltInRepairs.zip`、`CN100.Repairs.zip`、`CN100.Items.gz`、`CN100.ModRuntime.zip` 对齐 1.3；内置修复共 16,144 条、35 个 `_variants` 目录、945 条变体文件，物品索引 295,324 条。制作期 `PvfMerge`/`ItemCatalog` 规则和适配器同步；其中 `PvfMerge` 与 `ItemCatalog` 依赖外部 PVF-Utility 制作工作区，本轮只做脚本解析和工程检查，未构建制作工具或访问私有 PVF。
- 验证：`-项目 启动器`、`-项目 全部` 编译通过；`TestLauncherMods.ps1` 在临时目录读取 84 个内置修复分组、295,324 条物品目录，验证 1.4 REP 路径映射、CRC 错误拒绝及每周任务变体；各更新 JS 经 `node --check`，PowerShell 脚本经解析器检查。

### C3　原生宿主、插件 V1、内辅和版本识别

- 完成：迁入 `us100_plugin_api.h`、`plugin_host.h`、`plugin_native_notice.h`、`wide_cinematic_custom.h` 和原生 `build.cmd`；`client_runtime.cpp` 接入通用 DLL 插件工作线程与帧回调；`wide_client.h` 接入剧情镜头固定宽度与本地镜头保护。`build.ps1` 先编译原生组件并将本次 `us100_shortcuts.dll` 的 SHA-256 写入启动器程序集元数据 `CN100MenuBuild`。
- 保留：本项目 12 个 AI/队友专用原生头文件，以及 B 版菜单、设置和快捷键提示。公开版 1.3 中移除这些扩展的差异不据以删功能；`client_runtime.cpp` 已在 S3/S4 阶段切换到服务端 `client-current` 契约。
- 验证：`build.ps1 -项目 客户端组件` 与 `-项目 全部` 成功，两个 DLL 均为 x64；启动器元数据与本次内辅摘要一致。受控原生测试验证 ABI 不匹配拒绝、重复 ID 拒绝、`on_load`/`on_tick`/`on_frame`/`on_unload` 顺序和工作线程启停。

## 6. S1、S2 阶段结果（2026-12-29）

### S1　C48 耐久报损与 C408 单件提取

- `GameServer.cs`：C39 首杀不再调用 `CombatWearAsync`，C48 分发到独立报损入口；C26/C235/C408 共用 `HandleDisassembleAsync`。非报损击杀不再扣耐久，C48 继续保留 `body.Length==1`、副本保护、结算/加速/死亡守卫、`GoodsReplay` 防重放与破损修理。
- `AuctionHouse.cs`：抽出 `TryParseDisassemblyHeader` 与 `DisassemblyAck` 两个纯函数，与自检共用口径。C408 固定 6 字节 `[profession][toolLo][toolHi][list][slotLo][slotHi]`，回包无槽位计数前缀、只回显目标槽，不回显工具；C26 便携式分解机工具作为普通消耗物并带 1 秒 `PotionReadyAt` 冷却。1.3 的 `NativeGearLimitsCN` 类型本仓库不存在，未盲目引入，仍沿用本地 `NoDisassembly` craft mark 检查。
- `CharStore.Disassembly.cs`：`PortableDisjoint` 增加 5 个便携工具等级区间，并由 `CommitDisassemblyWithPieces` 在分解事务内一次扣除。

### S2　数据账号资源、MOD 规则、角色栏扩容和服务端契约

- 数据与规则：对照 1.3 同步 5 张 JSON 表——`all-job-skills.json`、`awakening-skill-caps.json`、`initial-job-skills.json` 的公共职业全部对齐（仅本地 job `5`、`14` 保留独立数据）；`awakening-profiles.json` 本地 199 项包含 1.3 全部 193 项，保留额外 6 项；`extended-quest-rooms.json` 同步 `92271`、`92291` 的 `Enemies` 差异。服务端 `ModRules.cs` 增加可选 `GmMergedItemFields`，旧组合可不带该字段，不参与物品或奖励判定。
- 角色栏：`FileDb` 新增 `ExtraRosterSlots`，PostgreSQL `accounts` 新增 `extra_roster_slots`（含 `ADD COLUMN IF NOT EXISTS` 兼容迁移）。默认 50、每账号独立扩至 100；新增 `CharStore.RosterExpansion.cs`，C64 仅接受 `103660 / 2660239×1 / 2900 点券`，C44 券与 C160 十个原生包装礼盒走同一扩容服务。文件模式以 `StageRoster()` 一次提交；PostgreSQL 模式用 `SELECT ... FOR UPDATE` 行锁把角色状态与账号容量放在同一事务，任何失败回滚且不扣费。C5 建角、N2 角色列表、N66 容量通知、C295 收藏排序同步按账号容量校验。
- GM 与角色服务契约：`GmApplication.Status()` 返回 `directGifts=true`，新增 `client-current` GM 操作（`GameServer.ClientCurrent.cs`），GM `mail` 改为直接入包。新增 `CharStore.GmDirect.cs`，单件与批量共用 `gm_bag_receipts` 幂等流水，不触碰邮箱与 `mail_receipts`；`GameServer.GmTown.cs`/`GmPanel.cs`/`GmDelivery.cs` 同步刷新与批量回执；`AdventureOffers.AccountGift` 复用现有账号材料判定。服务端已具备 C1–C3 启动器所指的能力，但原生 `client_runtime.cpp` 本轮未切路由，仍用 `convenience-shortcut current`。
- 条件编译：`GameSession.RelayVisit` 移出 `CN100_SHORTCUTS` 守卫，使 `-p:CN100Shortcuts=false` 基础版也能编译通过。

### 验证证据

- `dotnet build Server/DNFServer/DNFServer.csproj -c Release`：默认、`-p:CN100Shortcuts=false`、`-p:CN100Shortcuts=true` 均 **0 警告 0 错误**。
- 新增 `cn100-selftest`（`CharStore.CN100SelfTest.cs`）：4 项全 PASS——角色栏默认 50/上限 100/点券与扩展券/账号隔离/满额不扣费/重开持久化；GM 直接入包与幂等流水、`directGifts`、`client-current`；C48 单点报损与破损标记；C408 6 字节帧头与回包、C26 多槽回包。
- 既有 31 项离线自检全量运行 PASS；`audit_opcodes.py` 默认口径 **313 / 408 / common 272 / MISSING 0**，1.2 口径 **342 / 408 / MISSING 0**，1.3 口径 **364 / 408 / MISSING 16**（全部为 S3/S4）。
- 未覆盖 `dist/` 与运行目录，未启动真实客户端或游戏；实机登录、GM 发放、角色栏扩容、存档兼容与 MOD 联动需用户在同版成套发行环境验收。

## 7. S3、S4 阶段结果（2026-12-29）

### S3　装备、交易、外观

- 主体处理器：迁入并对齐 1.3 的 `NativeConversionCN`（C271）、`CharStore.ChronicleBreath`（C370）、`GameServer.MonsterCards` 与 `MonsterCards.Pvf`（C406/595）、`EpicProductionCN`（C1410/1413）、`CharStore.PreyCraft` 与 `PreyCraftCN.Pvf`（C1556/1596/1636）、`CharStore.DarkRevelation`（C1597）、`AdditionalRaidTrophyCN`（C1737）、`EpicChoiceCN`/`EpicProductionCN`（C1847）、`CharStore.AvatarWindows`（C1585/1587）、`GameServer.NativeAvatarForms`（C1950 武器克隆），以及 `AvatarSkinSockets`、`CharStore.AvatarCopies`、`AvatarCraftCatalog`、`GiftCatalog` 双彩孔皮肤字段适配；C1787 神器装扮沿用本仓库既有 `GameServer.AvatarCompound.cs`，不重复覆盖。`CraftState` 增加 1.3 的称号附魔字段；`AvatarServices`、`ModCatalog`、`GiftCatalog` 与 `EmblemRecipesCN` 同步依赖。
- 既有配套：背包扩展、强化/继承/附魔/护石、账号金库、兑换及本地礼盒仍使用本仓库成熟实现；1.3 独有的辅助表（`BagExpansionCN`、`NativeGearLimitsCN`、`GiftCatalog.NativePacks/NativeSelection`、`InventoryRepackCN` 等）未整包覆盖，避免绕过本地 CAS、锁定与存档迁移路径。C26/C408 因此仍沿用本地 `NoDisassembly` craft mark 校验。
- 验证：Release 构建 0 警告 0 错误；`CN100S3SelfTest` 覆盖转换票/保留物品/输入与目标、1410/1413 帧解码与重复槽拒绝、普雷材料与暗黑启示选项、追加战利品表、怪物卡片工具与升级概率、C47 拒绝包；全部 PASS。

### S4　任务、地图与结算 / 公会扩展

- C237 移动药剂：迁入 `TravelPotionsCN`，八个传送物品的保留集合、等级与旅馆目标按 1.3 口径；`TownResume.PotionLanding`/`PotionInnExit` 适配本地 `TownResume` 权限落点。
- 默认基线补齐：poemtry 参考源更新后新增的公会小组/红包/排行榜（C1294/1296/1297/1298/1498/1499/1774/1775）、C262 货物历史、C47 禁止丢弃、C604 怪物卡片备用入口，均按 poemtry 实现迁入：`GameServer.GuildExtras.cs`、`CharStore.GuildExtras.cs`、`Guilds.cs`/`CharStore.GuildClient.cs` 的 Circle/Envelope/评分与货物历史/密印模型、`GameServer.Guild.cs` 的 C262 回包与 1499 正式月榜替换旧空榜桩。`TryGuildAsync` 守卫补 262。
- 既有 S4 能力复核：活动 2646 已在 `ActivityControl` 的实装集合中并保持 1.3 口径；爱莎、乔安许可/次数（本地 `LandLeft` 账本）、双祭坛、代号希望、智慧引导、裂缝、圣域、漩涡、希洛克、黑鸦、奥兹玛与公会副本沿用本仓库既有实现；1.3 的独立辅助文件（`JoannEntry/Tickets`、`MetroRiftCN`、`Sanctuary*`、`TpTraining`、`NativeGrowthCN` 等）未整包覆盖，避免替换本地已验收的结算/回执/理智/同行限制逻辑。
- 原生契约：`client_runtime.cpp` 的在线角色查询由 `convenience-shortcut current` 切换到服务端 `client-current`，与启动器/服务端成套构建。
- 验证：`CN100S4SelfTest` 覆盖传送药剂物品/等级/旅馆目标、公会评分与月榜结转、C1498 117 字节与 C1499 列表/拒绝包、C262 货物历史与密印选项、红包有效期/账号限领。

### 验收结果

- `dotnet build Server/DNFServer/DNFServer.csproj -c Release`：默认、`CN100Shortcuts=false`、`CN100Shortcuts=true` 均 **0 警告 0 错误**。
- `pwsh -NoProfile -File .\build.ps1 -项目 全部`：服务端、客户端组件、启动器、独立入口全部成功。
- `cn100-selftest` 6 项（S1/S2 4 项 + S3/S4 2 项）与既有 31 项离线自检全量 PASS。
- `TestLauncherLayout.ps1`、`TestLauncherMods.ps1` PASS。
- `audit_opcodes.py`：poemtry 口径 **325 / 433 / common 283 / 42 项守卫覆盖 / MISSING 0**；1.2 口径 **342 / 433 / 342 / MISSING 0**；1.3 口径 **364 / 433 / 364 / MISSING 0**。
- 未修改 `dist/`、玩家数据，未推送远端，未启动真实客户端或游戏；实机登录、窗口、MOD 应用/撤销、宽屏剧情镜头、AI 队友、内辅快捷键、插件加载、新职业、角色扩容、任务与副本仍由用户在同版成套发行环境验收。
