#requires -Version 7.2
[CmdletBinding()]
param(
    [ValidateSet('主程序','服务端','启动器','入口','客户端组件','全部')][string]$项目='主程序',
    # 显式指定 MySQL 8.4 x64 原版 zip 或解压目录。默认不下载、不捆绑数据库。
    [string]$MySqlRoot,
    [string]$BridgeRoot=(Join-Path $PSScriptRoot 'dist\服务端\单机通信'),
    [string]$ChannelFile=(Join-Path $PSScriptRoot 'dist\服务端\核心\channel_info.etc')
)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$false
if(!$IsWindows -or ![Environment]::Is64BitProcess){throw '请使用 Windows x64 的 PowerShell 7。'}
$root=$PSScriptRoot
$env:CN100BuildShell=Join-Path $PSHOME 'pwsh.exe'
# cmd.exe 在超长 PATH 下可能丢失整个变量，导致 vcvars64 找不到 Windows SDK。
if($env:Path.Length -gt 5500){
    $bin=@($PSHOME,"$env:SystemRoot\System32",$env:SystemRoot,"$env:SystemRoot\System32\Wbem","$env:SystemRoot\System32\WindowsPowerShell\v1.0")
    foreach($command in 'dotnet.exe','cl.exe','rc.exe'){
        $tool=Get-Command $command -CommandType Application -ErrorAction SilentlyContinue|Select-Object -First 1
        if($tool){$bin+=Split-Path -Parent $tool.Source}
    }
    $env:Path=($bin|Select-Object -Unique) -join ';'
}
$out=Join-Path $root 'artifacts'
$stage=Join-Path $out 'DNF100CN'
$serverDir=Join-Path $stage 'Server'
$launcherDir=Join-Path $stage 'LauncherUI'
$cache=Join-Path $out '缓存'
$art=Join-Path $out '中间件'
$server=Join-Path $root 'Server\DNFServer\DNFServer.csproj'
$launcher=Join-Path $root 'ClientLauncher\Client100Launcher.csproj'
$native=Join-Path $root 'ClientTools\NativeClientComponents\build_shortcuts.cmd'
$entry=Join-Path $root 'ClientLauncher\StartupEntry\LaunchSingle.cs'
$icon=Join-Path $out 'pic\DNF.ico'
if(!(Test-Path -LiteralPath $icon -PathType Leaf)){$icon=Join-Path $root 'ClientLauncher\Launcher.ico'}
$main=$项目 -in '主程序','全部'
. (Join-Path $root 'Tools\BuildScripts\LocalPackage.ps1')
if($MySqlRoot){$MySqlRoot=(Resolve-Path -LiteralPath $MySqlRoot).Path}
$BridgeRoot=[IO.Path]::GetFullPath($BridgeRoot)
$ChannelFile=[IO.Path]::GetFullPath($ChannelFile)
foreach($process in Get-Process -Name LauncherUI,FreshRoot,DnfBridge,mysqld,DNFLocalLauncher -ErrorAction SilentlyContinue){
    if($process.Path -and $process.Path.StartsWith("$stage\",[StringComparison]::OrdinalIgnoreCase)){
        throw "目标目录有进程正在运行，不能覆盖：$($process.Path)"
    }
}
foreach($dir in @($stage,$cache,$art,"$cache\tmp")){
    [void][IO.Directory]::CreateDirectory($dir)
}
$env:TEMP=$env:TMP="$cache\tmp"
$env:DOTNET_CLI_HOME="$cache\dotnet"
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:DOTNET_NOLOGO='1'
$env:DOTNET_PROCESSOR_COUNT='5'
$env:NUGET_PACKAGES="$cache\packages"
$env:NUGET_HTTP_CACHE_PATH="$cache\http"
$env:NUGET_PLUGINS_CACHE_PATH="$cache\plugins"
$env:NUGET_SCRATCH="$cache\scratch"
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='1'
$common=@('-c','Release','--nologo','-tl:off','-v:m','--artifacts-path',$art,'--configfile',(Join-Path $root 'NuGet.Config'),'-p:NuGetAudit=false','-p:UseSharedCompilation=false','-m:1')
function Confirm-CompileExit([string]$Part){
    if($LASTEXITCODE -ne 0){throw "$Part 编译失败，退出码 $LASTEXITCODE。"}
}
Push-Location -LiteralPath $root
try{
    if($main -or $项目 -in '服务端','启动器'){
        $sdk=& dotnet.exe --version
        if($LASTEXITCODE -or $sdk -notmatch '^10\.'){throw '需要 .NET 10 SDK x64，建议 10.0.403。'}
        Write-Host "使用 .NET SDK $sdk，离线还原。"
    }
    if($main -or $项目 -eq '服务端'){
        Write-Host '正在编译服务端'
        & dotnet.exe publish $server @common '-p:CN100Shortcuts=true' '--self-contained' 'false' '-p:AppHostRelativeDotNet=..\Runtime' '-p:AppHostDotNetSearch=AppRelative' -o "$art\LocalCore"
        Confirm-CompileExit '服务端'
        Copy-LocalServer -Publish "$art\LocalCore" -Destination $serverDir -BridgeRoot $BridgeRoot -ChannelFile $ChannelFile
        Copy-LocalRuntime -Destination "$serverDir\Runtime"
        if($MySqlRoot){Copy-LocalMySql -Source $MySqlRoot -Destination "$serverDir\MySQL"}
        if(!(Test-Path -LiteralPath "$serverDir\MySQL\bin\mysqld.exe")){
            Write-Warning '未捆绑 MySQL；需要自有实例时使用 -MySqlRoot 指定 MySQL 8.4 x64 发行包。'
        }
    }
    if($项目 -in '客户端组件','全部'){
        Write-Host '正在编译通用插件宿主和典藏内辅'
        [void][IO.Directory]::CreateDirectory("$art\客户端组件")
        [void][IO.Directory]::CreateDirectory("$out\客户端组件")
        Push-Location -LiteralPath "$art\客户端组件"
        try{
            & $native "$art\客户端组件"
            Confirm-CompileExit '客户端组件'
            foreach($n in 'us100_client.dll','us100_shortcuts.dll'){
                [IO.File]::Copy("$art\客户端组件\$n","$out\客户端组件\$n",$true)
            }
        }finally{Pop-Location}
    }
    if($main -or $项目 -eq '启动器'){
        Write-Host '正在编译启动器和通用 MOD 管理代码'
        $menu=Join-Path $out '客户端组件\us100_shortcuts.dll'
        $stamp=if(Test-Path -LiteralPath $menu -PathType Leaf){ (Get-FileHash -LiteralPath $menu).Hash }else{ '' }
        # 独立入口、Program.Workspace 与服务端 SoloLogin 共用固定的发行目录。
        & dotnet.exe publish $launcher @common "-p:CN100MenuBuild=$stamp" '--self-contained' 'false' '-p:AppHostRelativeDotNet=Runtime' '-p:AppHostDotNetSearch=AppRelative' "-p:ModBuildRoot=$art\内置" -o $launcherDir
        Confirm-CompileExit '启动器'
        Copy-LocalRuntime -Destination "$launcherDir\Runtime" -Desktop
    }
    if($main -or $项目 -eq '入口'){
        Write-Host '正在编译启动单机入口'
        $csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
        if(!(Test-Path -LiteralPath $csc -PathType Leaf)){throw '缺少 Windows 的 .NET Framework 4.x x64 编译器。'}
        & $csc /nologo /target:winexe /codepage:65001 /platform:x64 /optimize+ "/out:$stage\DNFLocalLauncher.exe" "/win32icon:$icon" "$entry"
        Confirm-CompileExit '入口'
    }
    if($项目 -eq '客户端组件'){Write-Host "客户端组件编译完成：$out\客户端组件"}
    else{Write-Host "编译完成：$stage"}
}finally{Pop-Location}
