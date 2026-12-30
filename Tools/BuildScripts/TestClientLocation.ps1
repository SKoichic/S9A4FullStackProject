#requires -Version 7.2
# 反射调用实际构建产物，不启动登录器或游戏；只在隔离目录创建空白文件。
param([string]$AssemblyPath = (Join-Path $PSScriptRoot '../../artifacts/DNF100CN/LauncherUI/LauncherUI.dll'))
$ErrorActionPreference = 'Stop'
$dll = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $AssemblyPath).Path))
$location = $dll.GetType('ClientLocation', $true)
$temp = [IO.Path]::Combine([IO.Path]::GetTempPath(), 'dnf100cn-location-' + [Guid]::NewGuid().ToString('N'))
$root = Join-Path $temp '精灵之诗 目录/DNF100CN'
$settings = Join-Path $root 'LauncherUI/Settings/client.json'
$client = Join-Path $root 'cLiEnT'
function Add-Client([string]$folder) {
    [void][IO.Directory]::CreateDirectory($folder)
    [IO.File]::WriteAllBytes((Join-Path $folder 'DNF.exe'), [byte[]]@())
}
function Check-Client($expected, [bool]$manual, [string]$label) {
    $actual = $location::Resolve($root)
    if ($actual -cne $expected -or $location::IsManual($root) -ne $manual) {
        throw "${label}：预期 '$expected'，得到 '$actual'，手选状态应为 $manual。"
    }
}
try {
    Add-Client (Join-Path $root 'Server')
    Check-Client $null $false '不扫描非 Client 目录'
    $third = Join-Path $client '安装/游戏 目录/客户端'
    Add-Client (Join-Path $third 'level4')
    Check-Client $null $false '第四层不命中'
    Add-Client $third
    Check-Client $third $false '中文空格、混合大小写及第三层命中'
    $first = Join-Path $client 'A'
    Add-Client (Join-Path $client 'Z')
    Add-Client $first
    Check-Client $first $false '浅层优先且同层确定排序'
    Add-Client $client
    Check-Client $client $false '本层优先'
    $external = Join-Path $temp '外部 客户端'
    Add-Client $external
    $location::Save($root, $external)
    Check-Client $external $true '外部手选优先'
    $rejected = $false
    try { $location::Save($root, (Join-Path $temp '不存在')) } catch { $rejected = $true }
    if (!$rejected) { throw '无效选择未被拒绝' }
    Check-Client $external $true '无效选择不覆盖原配置'
    $externalExe = Join-Path $external 'DNF.exe'
    if ((Resolve-Path -LiteralPath $externalExe).Path -cne $externalExe) { throw '临时文件路径不一致' }
    [IO.File]::Delete($externalExe)
    Check-Client $null $true '手选失效不回退'
    $location::Save($root, $third)
    Check-Client $third $true '手动指定包内深层目录'
    $copy = Join-Path $temp '移动后/DNF100CN'
    [void][IO.Directory]::CreateDirectory((Split-Path $copy))
    Copy-Item -LiteralPath $root -Destination $copy -Recurse
    if ($location::Resolve($copy) -cne (Join-Path $copy ([IO.Path]::GetRelativePath($root, $third)))) {
        throw '整包移动后仍指向旧目录'
    }
    [IO.File]::WriteAllText($settings, '{bad')
    Check-Client $null $true '损坏的手选记录不回退'
    [IO.File]::WriteAllText($settings, '"../DNF100CN/../跳出目录"')
    Add-Client (Join-Path (Split-Path $root) '跳出目录')
    Check-Client $null $true '相对路径不得越界'
    $location::Reset($root)
    Check-Client $client $false '清除后恢复自动发现'
    if (Get-ChildItem -LiteralPath (Split-Path $settings) -Filter '*.tmp') { throw '残留临时文件' }
    $root = Join-Path $temp '链接测试'
    [void][IO.Directory]::CreateDirectory((Join-Path $root 'Client'))
    $link = Join-Path $root 'Client/linked'
    [void](New-Item -ItemType Junction -Path $link -Target $client)
    Check-Client $null $false '自动查找跳过联接'
    $rejected = $false
    try { $location::Save($root, $link) } catch { $rejected = $true }
    if (!$rejected) { throw '手选不应允许目录联接' }
    [void][IO.Directory]::CreateDirectory((Join-Path $root 'LauncherUI'))
    [void](New-Item -ItemType Junction -Path (Join-Path $root 'LauncherUI/Settings') -Target $client)
    $rejected = $false
    try { $location::Save($root, $client) } catch { $rejected = $true }
    if (!$rejected -or (Test-Path -LiteralPath (Join-Path $client 'client.json'))) { throw '设置写入沿联接越界' }
    Write-Host 'ClientLocation：自动发现、手选持久化、整包移动与失败保护通过。'
} finally {
    if ([IO.Directory]::Exists($temp) -and (Resolve-Path -LiteralPath $temp).Path -ceq $temp -and
        (Split-Path -Leaf $temp) -match '^dnf100cn-location-[0-9a-f]{32}$') {
        [IO.Directory]::Delete($temp, $true)
    }
}
