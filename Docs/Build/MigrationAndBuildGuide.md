# 迁移与构建说明

本文件记录从 `DNF100CN-Perfect`（100CN 典藏单机版 1.0 修复源码）迁移至本仓库后的目录映射、英文命名对照、构建入口与已知边界。

## 构建环境

- Windows x64
- .NET 10 SDK x64（`global.json` 指定 10.0.100，rollForward latestFeature；本机已验证 10.0.401）
- PowerShell 7.2+（本机已验证 7.7.0）
- 离线 NuGet 源：`Tools/NuGetOfflinePackages/`（Npgsql 9.0.3、Microsoft.Web.WebView2 1.0.3179.45、Microsoft.Extensions.Logging.Abstractions 8.0.2、Microsoft.Extensions.DependencyInjection.Abstractions 8.0.2）

## 构建命令

在仓库根目录执行：

```powershell
pwsh -NoProfile -File .\build.ps1
# 或双击 Build.cmd
```

可指定目标：

```powershell
pwsh -NoProfile -File .\build.ps1 -项目 服务端
pwsh -NoProfile -File .\build.ps1 -项目 启动器
pwsh -NoProfile -File .\build.ps1 -项目 入口
pwsh -NoProfile -File .\build.ps1 -项目 客户端组件   # 需 VS 2022 C++ x64 工具与 Windows SDK；先于启动器编译以写入 CN100MenuBuild
pwsh -NoProfile -File .\build.ps1 -项目 全部
```

默认目标「主程序」编译服务端、启动器与独立启动入口。编译输出统一位于 `artifacts/`（已被 `.gitignore` 忽略）：

- `artifacts/程序/服务端/核心/FreshRoot.dll`：服务端主程序
- `artifacts/程序/服务端/100CN典藏启动器/`：启动器发布目录，与独立入口和服务端登录校验一致。旧 `Launcher/` 输出不参与发布。
- `artifacts/程序/服务端/LaunchSingle.exe`：.NET Framework 4.x 启动入口
- `artifacts/客户端组件/`：`us100_client.dll`、`us100_shortcuts.dll`
- `artifacts/中间件/内置/`：启动器内嵌资源（`CN100.ModRuntime.zip`、`CN100.Repairs.zip`、`CN100.Items.gz` 和两张侧图）

编译启动器与入口后执行 `pwsh -NoProfile -File .\Tools\BuildScripts\TestLauncherLayout.ps1`。此测试在临时目录核对实际程序集和界面，并用探针验证接管与旧版回退。完整发行环境可用 `LaunchSingle.exe --check` 检查运行条件，不会启动游戏。仅源码构建不包含随包桌面运行库、单机通信及客户端，不能直接用于实机验收。

编译启动器后执行 `pwsh -NoProfile -File .\Tools\BuildScripts\TestLauncherMods.ps1`，用临时目录校验 1.3 内置修复模板分组、物品目录和合成回放样本。原生组件采用 `ClientTools/NativeClientComponents/plugin_host.h` 的通用 DLL 接口 V1；`us100_shortcuts.dll` 摘要通过程序集元数据 `CN100MenuBuild` 写入同批启动器。保留了本项目已有的 AI 队友原生头文件和菜单扩展；GM 直接入包、角色栏扩容等跨端能力要等同版服务端批次完成后才能联动启用。

解决方案入口位于 `Server/S9A4.slnx`（包含服务端与启动器两个项目），服务端独立入口为 `Server/DNFServer/DNFServer.slnx`。

## 原项目 → 新项目路径映射

| 原路径（DNF100CN-Perfect） | 新路径 | 说明 |
| --- | --- | --- |
| `02-开发源码/精灵的诗歌/src/FreshRoot/*.cs` | `Server/DNFServer/` 各分层目录 | 747 个 C# 文件按主类职责归类，命名空间保持 `FreshRoot` |
| `02-开发源码/精灵的诗歌/src/FreshRoot/*.json*` | `Server/DNFServer/Resources/` | 74 个静态资源表，嵌入式逻辑名保持 `FreshRoot.<文件名>` |
| `02-开发源码/精灵的诗歌/服务端规则/ModRules.cs` | `Server/DNFServer/Resources/ModRules.cs` | 服务端专用规则，与合并器版本分离 |
| `02-开发源码/100CN启动器/*.cs` | `ClientLauncher/` | 主体代码平铺 |
| `02-开发源码/100CN启动器/界面/` | `ClientLauncher/UI/` | 运行期按相对路径读取，页面资源统一改为英文文件名 |
| `02-开发源码/100CN启动器/内置修复/` | `ClientPatchs/Mods/BuiltInRepairs.zip` | 16144 份 1.3 修复数据，按原相对路径打包，减少入库文件数 |
| `02-开发源码/100CN启动器/100CN启动器.csproj` | `ClientLauncher/Client100Launcher.csproj` | 移除外部索引重建与重复打包目标，统一由 `Directory.Build.targets` 驱动 |
| `02-开发源码/MOD管理核心/*.cs` | `ClientLauncher/ModManagement/` | 直接编入启动器的 15 个通用 MOD 管理源码 |
| `02-开发源码/MOD管理核心/PVF合并/` | `ClientTools/PvfMerge/` | 制作期辅助工程，依赖外部 PVF-Utility |
| `02-开发源码/MOD管理核心/物品检索/` | `ClientTools/ItemCatalog/` | 制作期辅助工程，物品索引脚本支持以 `-Workspace` 指定制作工作区 |
| `02-开发源码/客户端组件/native/client_runtime/` | `ClientTools/NativeClientComponents/` | 两个 C++ 客户端组件源码 |
| `02-开发源码/独立运行/启动单机.cs` | `ClientLauncher/StartupEntry/LaunchSingle.cs` | 独立 .NET Framework 入口，已从启动器项目排除 |
| `03-MOD开发/作品/真宽屏/房间补边/` | `ClientPatchs/Mods/WideRoomBorders.zip` | 启动器内嵌的两份补边动画，打包存放 |
| `构建支持/离线包/`、`内嵌资源/`、`准备内置.ps1` | `Tools/` 下对应子目录 | 构建依赖与脚本 |
| `发行对照/`、`编译说明.txt`、`源码校验.csv`、原 `README.md` | `Docs/` 下对应英文子目录 | 参考资料 |

## 英文命名对照

源码、工具和启动器页面统一英文；仅发行布局保留运行期校验所需的中文名：

| 原中文名称 | 英文名称 |
| --- | --- |
| `一键编译.cmd` | `Build.cmd` |
| `准备内置.ps1` | `Tools/BuildScripts/PrepareEmbeddedResources.ps1` |
| `启动器.ico` / `活动周期.json` | `ClientLauncher/Launcher.ico` / `ActivityPeriods.json` |
| `启动单机.cs` | `ClientLauncher/StartupEntry/LaunchSingle.cs` |
| `界面/` | `ClientLauncher/UI/`（全部文件与 `Wallpapers/` 改为英文名） |
| `构建合并器.ps1` / `打包通用组件.ps1` | `ClientTools/PvfMerge/BuildMerger.ps1` / `PackageCommonComponents.ps1` |
| `生成索引.ps1` | `ClientTools/ItemCatalog/GenerateCatalogIndex.ps1` |
| `Docs/构建/` / `Docs/发行对照/` / `Docs/参考/` | `Docs/Build/` / `ReleaseComparison/` / `Reference/` |
| `迁移与构建说明.md` / `原版编译说明.txt` | `Docs/Build/MigrationAndBuildGuide.md` / `OriginalBuildInstructions.txt` |
| `1.0增量修复.txt` / `9项发行文件.csv` 等 7 份核对表 | `Docs/ReleaseComparison/` 下对应英文文件名 |

> `ClientLauncher/PortableCheck.cs` 检查 `UI/` 下两个入口页依赖的样式与脚本；`Client100Launcher.csproj` 排除不发布的 `UI/FrameSettings.*`。改名后须同步两个 HTML 的 `href`/`src`、`AdminNav.js` 与 `Launcher.js` 的壁纸路径、`Common.css`/`Admin.css` 的 `--art`/`--scenery`、`LauncherWindow.Local` 的页面白名单以及 `PortableCheck` 文件表。

## 构建入口优化点

1. **统一入口位置**：`Server/S9A4.slnx` 集中引用服务端与启动器；根目录的 `Directory.Build.props`、`Directory.Build.targets`、`build.ps1`、`Build.cmd` 集中管理离线源、缓存路径、内嵌资源准备与分目标构建。原 `Directory.Build.targets` 跨目录替换 `ModRules.cs` 的技巧改为物理分离，两份规则各自独立。
2. **服务端分层与构建解耦**：747 个源码按 `Application`、`Infrastructure`、`Network`、`Persistence`、`GmWeb`、`GameWorld`、`Resources`、`Game/`（`GameServer`、`Activities03`、`Systems`）归类；`DNFServer.csproj` 用通配符与统一逻辑名声明嵌入式资源，同时保留 `FreshRoot` 程序集名与 `CN100Shortcuts` 条件编译。
3. **启动器资源**：`Tools/BuildScripts/PrepareEmbeddedResources.ps1` 按条目内容哈希核对并同步 `ClientPatchs/Mods/BuiltInRepairs.zip`；从 `WideRoomBorders.zip` 提取两张侧图，以 `CN100.WideRoom.<文件名>` 逻辑名内嵌，供 `LauncherWideRoom.cs` 读取。`Tools/EmbeddedResources/` 下的修复、物品索引、合并运行库同步使用 1.3 公开版资源。
4. **独立入口隔离**：`ClientLauncher/Client100Launcher.csproj` 显式排除 `StartupEntry/**`，避免 .NET Framework 入口的程序集特性与启动器自动生成的 `AssemblyInfo` 冲突。
5. **串行与分析器保护**：`Directory.Build.props` 设置 `BuildInParallel=false`，`build.ps1` 以 `-m:1`、`-p:UseSharedCompilation=false` 分目标顺序编译；`DNFServer.csproj` 设置 `EnableNETAnalyzers=false`、`RunAnalyzersDuringBuild=false`。服务端是单一大型编译单元（747 个源码文件），Roslyn 5.9 的 `AnalyzerDriver` / `NullableWalker` 在大型初始化器上偶发 CLR 内部错误，串行 + 关闭内置分析器可稳定全量编译。

## 已知边界与待办

- **运行数据不包含**：`Script.pvf`、`sk.dat`、`DNF.exe`、完整客户端与运行库、账号/存档数据库均不在仓库中；服务端运行布局为程序旁 `Data/Pvf/Script.pvf`，详见 `Server/DNFServer/Data/Pvf/README.md`。
- **GM 归属**：GM 能力保留在启动器（`ClientLauncher/LauncherGm.cs`、`ClientLauncher/UI/`）和服务端（`Server/DNFServer/GmWeb/`），不设独立 GM 目录。
- **数据库**：原服务端使用 PostgreSQL（Npgsql），未包含 SQLite schema；已移除预留的 `Sqlite/` 目录。
- **制作期辅助工程**：`ClientTools/PvfMerge/` 与 `ClientTools/ItemCatalog/` 依赖外部 `PVF-Utility-60-115-重建版`，不参与常规主程序构建；可通过 `-p:Tool=<路径>`、`BuildMerger.ps1 -Tool` 或 `GenerateCatalogIndex.ps1 -Workspace` 指定外部目录。缺少外部工具时脚本明确拒绝，不改用空索引。
- **C++ 客户端组件**：需 Visual Studio 2022 Build Tools（C++ x64）与 Windows SDK；`-项目 客户端组件` 或 `-项目 全部` 编译，启动器会在编译时嵌入本次 `us100_shortcuts.dll` 的 SHA-256。通用插件接口位于 `ClientTools/NativeClientComponents/us100_plugin_api.h`；本阶段保留的 AI 队友专用头文件与菜单实现不与通用接口混用。
- **跨端依赖未启用**：C2 启动器的 GM 直接入包、活动 2646 开关和角色栏扩容存档检查需要 S2/S3 服务端配套；新启动器检测到旧服务端不支持 `directGifts` 时会拒绝直接入包，不应只用新启动器搭配旧服务端进行这些操作。C3 原生宿主继续调用本项目已支持的 `convenience-shortcut current`，未切换到 1.3 服务端待迁入的 `client-current`。
