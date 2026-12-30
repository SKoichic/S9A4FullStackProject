# S9A4FullStackProject

DNF 全栈项目统一工作仓库：集中管理客户端登录器、客户端补丁、客户端辅助工具、服务端、插件与依赖运行库，以及项目全部文档。

> **当前状态**：已完成 `DNF100CN-Perfect`（100CN 典藏单机版 1.0 修复源码）的 5 个阶段迁移与整理，主程序（服务端 + 启动器 + 启动入口）编译通过。原项目保留未动。详细路径映射、英文化对照与构建说明见 [迁移与构建说明](Docs/Build/MigrationAndBuildGuide.md)。

## 快速开始

```powershell
# Windows x64、.NET 10 SDK、PowerShell 7.2+
pwsh -NoProfile -File .\build.ps1
# 或双击 Build.cmd
```

- 统一解决方案入口：`Server/S9A4.slnx`（服务端 + 启动器）；服务端独立入口：`Server/DNFServer/DNFServer.slnx`
- 分目标构建：`build.ps1 -项目 服务端 | 启动器 | 入口 | 客户端组件 | 全部`
- 离线 NuGet 源：`Tools/NuGetOfflinePackages/`；内嵌构建资源：`Tools/EmbeddedResources/`
- 编译输出：`artifacts/DNF100CN/`（`LauncherUI/`、`Server/`、`DNFLocalLauncher.exe`；`Server/MySQL/` 需用 `-MySqlRoot` 指定 MySQL 8.4 x64 发行包才捆绑；已被 `.gitignore` 忽略）
- 单机目录：登录器自动在 `Client/` 的 0–3 层内不区分大小写查找 `DNF.exe`，也可在首页自由选择任意客户端目录（选择存于 `LauncherUI/Settings/client.json`）
- 编译入口与启动器后，可运行 `pwsh -NoProfile -File .\Tools\BuildScripts\TestLauncherLayout.ps1`、`TestClientLocation.ps1`、`TestLauncherMods.ps1`、`TestLocalDatabase.ps1 -MySqlRoot <MySQL 8.4 目录>`、`TestLocalLauncher.ps1` 检查发布布局、路径发现、MOD、数据库与服务端启停，不进入游戏。
- 服务端运行需自备程序旁 `Data/Pvf/Script.pvf` 等私有资源，仓库不包含客户端与 PVF

## 目录总览

```text
S9A4FullStackProject/
├── ClientLauncher/                   # 客户端登录器本体（net10.0-windows，WinForms + WebView2）
│   ├── Program.cs                    # 项目入口
│   ├── Client100Launcher.csproj      # 构建入口（AssemblyName 保持 100CN启动器）
│   ├── Launcher.ico / ActivityPeriods.json
│   ├── *.cs                          # 窗口、单机启动、GM、存档、工具与热键
│   ├── ModManagement/                # 直接编入启动器的通用 MOD 管理源码
│   ├── UI/                           # 启动器 / GM / MOD 页面（运行期按相对路径读取）
│   └── StartupEntry/                 # 独立 .NET Framework 启动入口（单独编译，不参与启动器）
├── ClientPatchs/                     # 客户端补丁源码与数据
│   ├── README.md                     # 补丁组织与构建期打包说明
│   └── Mods/                         # 构建期 zip 资源包（源码侧真源）
│       ├── BuiltInRepairs.zip        # 本版 12795 份内置修复数据
│       └── WideRoomBorders.zip       # 真宽屏房间补边动画（登录器内嵌）
├── ClientTools/                      # 客户端周边工具与制作期辅助工程
│   ├── NativeClientComponents/       # 两个 C++ 客户端组件源码（可选编译）
│   ├── PvfMerge/                     # PVF 合并器辅助工程（制作期）
│   └── ItemCatalog/                  # 物品索引辅助工程（制作期）
├── Docs/                             # 项目全部文档
│   ├── Build/                        # 迁移与构建说明、原版编译说明
│   ├── ReleaseComparison/            # 发行差异与核对表
│   └── Reference/                    # 原项目 README、源码校验清单
├── Plugins/                          # 前后端服务插件源码（默认留空）
├── Server/
│   ├── S9A4.slnx                     # 统一解决方案入口
│   └── DNFServer/                    # 后端服务（net10.0，AssemblyName/RootNamespace 保持 FreshRoot）
│       ├── DNFServer.csproj          # 服务端主项目
│       ├── DNFServer.slnx            # 服务端独立解决方案
│       ├── Application/              # 程序入口、配置、会话、认证 HTTP
│       ├── Infrastructure/           # 日志、诊断、连接任务
│       ├── Network/                  # 封包、协议、频道与 UDP
│       ├── Persistence/              # 角色/账号存档、收据、账本（CharStore 等）
│       ├── GmWeb/                    # 服务端侧 GM 应用与管道接口
│       ├── GameWorld/                # 副本/团本运行态、世界与城镇
│       ├── Resources/                # 静态资源表（json/json.gz）、目录定义、服务端 ModRules.cs
│       ├── Game/                     # 核心玩法规则
│       │   ├── GameServer/           # GameServer 分部主服务（219 个文件）
│       │   ├── Activities03/         # 活动玩法模块（61 个文件）
│       │   └── Systems/              # 其余玩法模块（457 个文件）
│       ├── Data/Pvf/                 # 运行期 PVF 输入（仅 README 入库）
│       ├── Development/              # 开发调试辅助（预留）
│       └── SelfTests/                # 自测与验证（预留）
├── Tools/                            # 构建、运行、依赖工具
│   ├── NuGetOfflinePackages/         # 4 个离线 NuGet 包
│   ├── EmbeddedResources/            # 3 个构建期内嵌资源
│   └── BuildScripts/                 # PrepareEmbeddedResources.ps1 等脚本
├── .gitignore / NuGet.Config / global.json
├── Directory.Build.props / Directory.Build.targets
├── build.ps1 / Build.cmd
└── README.md                         # 项目总入口（本文档）
```

## 顶层目录职责

| 目录 | 职责 | 放置内容 | 边界说明 |
| --- | --- | --- | --- |
| `ClientLauncher` | 客户端登录器本体源码 | 项目入口、构建入口、窗口/单机/工具/GM 面板/MOD 管理/界面等模块 | 周边辅助工具放 `ClientTools`，补丁放 `ClientPatchs` |
| `ClientPatchs` | 客户端补丁源码与数据 | 每个补丁一个独立子目录，含源码、资源、说明 | 补丁之间互不引用、互不干扰，不直接改动登录器或客户端本体；沿用现有目录名 |
| `ClientTools` | 客户端周边工具与制作期辅助工程 | C++ 客户端组件、PVF 合并器、物品索引等 | 与登录器本体解耦；构建/运行期外部依赖放 `Tools` |
| `Docs` | 项目全部文档 | 项目说明、构建说明、发行对照、修复总结、开发日志等 | 根目录 `README.md` 为总入口，其余文档按主题归入子目录 |
| `Plugins` | 前后端服务的插件源码 | 遵循宿主插件接口的可插拔模块 | 默认留空，按需启用，不作为公共依赖存放处 |
| `Server` | 后端服务源码与解决方案入口 | `S9A4.slnx` 与 `DNFServer/` 分层源码 | 运行数据与构建产物不随源码提交 |
| `Tools` | 构建/运行所需运行库、依赖与脚本 | 离线 NuGet 包、内嵌构建资源、准备脚本，每种工具一个独立子目录 | 与 `Plugins` 的区别：`Tools` 是外部依赖，`Plugins` 是业务插件源码 |

## ClientLauncher 模块划分

| 模块 | 职责 |
| --- | --- |
| 根目录 | `Program.cs`（项目入口）、`Client100Launcher.csproj`（构建入口）、`Launcher.ico`、`ActivityPeriods.json` |
| 根目录 `*.cs` | WebView2 宿主、单机启动、账号档案、存档、内置 GM 面板、热键、宽屏和日志 |
| `ModManagement/` | 直接编入启动器的通用 MOD 管理代码 |
| `UI/` | 启动器、GM 与 MOD 页面资源（运行期按相对路径读取） |
| `StartupEntry/` | 独立 .NET Framework 启动入口 `LaunchSingle.cs`（由 `build.ps1` 单独编译） |

## 关键边界与放置约定

1. **GM 归属**：GM 能力保留在启动器（`ClientLauncher/LauncherGm.cs` 与 `ClientLauncher/UI/`）和服务端（`Server/DNFServer/GmWeb/`），不单独迁出为独立 GM 工具。
2. **命名规范**：源码目录与启动器页面文件均使用英文；仅发行目录中与运行校验绑定的目录名沿用中文，详见 [英文命名对照](Docs/Build/MigrationAndBuildGuide.md#英文命名对照)。
3. **登录器 vs 客户端工具**：`ClientLauncher` 只放登录器本体；周边工具、C++ 组件、制作期辅助工程放 `ClientTools`。
4. **补丁隔离**：`ClientPatchs/Mods/` 下每个补丁独立打包；`BuiltInRepairs.zip` 为内置修复集，`WideRoomBorders.zip` 为宽屏补边动画，均由启动器构建期内嵌。
5. **Plugins vs Tools**：参与业务扩展的插件源码放 `Plugins`；SDK、运行库、第三方程序放 `Tools`。
6. **Data / Resources**：`Data` 放可变运行数据与本地输入，`Resources` 放随程序发布的表与资源加载逻辑，二者不混放；不再单独设置 SQLite 目录（原服务端使用 PostgreSQL/Npgsql）。
7. **文档引用**：文档之间统一使用相对路径。

## 数据与版本控制

- **不入库内容**：`Script.pvf`、`sk.dat`、`DNF.exe`、完整客户端与运行库、`*.db` / `*.sqlite`、日志与抓包、构建与运行产物（`bin/`、`obj/`、`artifacts/`、`runtime/`、`Work/`）、外部二进制（`*.exe`、`*.dll`、`*.pdb`）、压缩包与密钥文件，具体以 `.gitignore` 为准。
- **PVF 约定**：本地运行布局固定为服务端程序旁 `Data/Pvf/Script.pvf`，详见 `Server/DNFServer/Data/Pvf/README.md`。
- **数据库约定**：原服务端使用 PostgreSQL（Npgsql 9.0.3）。
