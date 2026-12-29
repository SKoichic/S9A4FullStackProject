#requires -Version 7.2
param(
    [Parameter(Mandatory)][string]$Intermediate,
    [string]$Workspace="$PSScriptRoot\..\..\.."
)
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH='false'
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=$OutputEncoding=[Text.UTF8Encoding]::new($false)
$root=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Workspace)
$repairZip=[IO.Path]::GetFullPath("$PSScriptRoot\..\..\ClientPatchs\Mods\BuiltInRepairs.zip")
if(!(Test-Path -LiteralPath $repairZip -PathType Leaf)){throw '缺少本版内置修复资源包。'}
$config=Join-Path $root '07-工作区工具\工作区配置.json'
if(!(Test-Path -LiteralPath $config -PathType Leaf)){throw '缺少外部 PVF-Utility 工作区配置，请通过 -Workspace 指定制作工作区根目录。'}
$cfg=(Get-Content -LiteralPath $config -Raw -Encoding UTF8 | ConvertFrom-Json).PVF工具
$tool=Join-Path $root $cfg.目录
$plain=Join-Path $root '00-文档与参考\PVF参考\Script_CN100_明文.pvf'
$base=Join-Path $root '05-原版与备份\原版资源\Script.pvf'
$info=(& (Join-Path $root $cfg.中文入口) -操作 信息 -文件 $plain | Out-String | ConvertFrom-Json)
if($info.format -ne 'NewNkpiPlainReference' -or !$info.background -or $info.tool -ne 'PVF-Utility' -or $info.path -ne $plain){
    throw '请先核对本区 PVF-Utility 后台和同版明文。'
}
$work=[IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Intermediate)).FullName
$build=Join-Path $work '物品检索'
$program=Join-Path $build '生成程序'
& dotnet.exe build "$PSScriptRoot\ItemCatalog.csproj" -c Release --nologo -m:1 --artifacts-path "$build\编译" --source "$tool\后台依赖" "-p:Tool=$tool" -p:NuGetAudit=false -p:UseSharedCompilation=false -o $program
if($LASTEXITCODE){throw '物品索引生成程序编译失败。'}
# 生成成功才替换中间文件。程序、工具依赖及明文均不进入启动器目录。
$file=Join-Path $work 'CN100.Items.gz'
$pending="$file.$([guid]::NewGuid().ToString('N')).tmp"
# 只读取本仓库的源码侧修复包，避免误用旧工作区中另一版本的修复清单。
$repairs=Join-Path $build ('repairs-'+[guid]::NewGuid().ToString('N'))
try{
    [IO.Compression.ZipFile]::ExtractToDirectory($repairZip,$repairs)
    & "$program\100CN.PvfCatalog.exe" --build-base $tool $base $plain $repairs $pending
    if($LASTEXITCODE -or !(Test-Path -LiteralPath $pending -PathType Leaf)){throw '生成物品索引失败。'}
}finally{
    if(Test-Path -LiteralPath $repairs -PathType Container){
        $actual=(Resolve-Path -LiteralPath $repairs).Path
        if($actual -eq $repairs -and (Split-Path $actual -Parent) -eq $build -and (Split-Path $actual -Leaf) -match '^repairs-[0-9a-f]{32}$'){
            Remove-Item -LiteralPath $actual -Recurse -Force
        }
    }
}
[IO.File]::Move($pending,$file,$true)
Write-Output "原版物品索引 $((Get-FileHash -LiteralPath $file).Hash)"
