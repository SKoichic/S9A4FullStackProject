#requires -Version 7.2
# 仅验证构建产物。真实启动器只用 --check-runtime，双击流程由临时探针代替。
$ErrorActionPreference='Stop'
$root=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$stage=Join-Path $root 'artifacts/程序/服务端'
$launcher=Join-Path $stage '100CN典藏启动器'
$assembly=Join-Path $launcher '100CN启动器.dll'
$dll=[Reflection.Assembly]::Load([IO.File]::ReadAllBytes($assembly))
$zip=[IO.Compression.ZipFile]::OpenRead((Join-Path $root 'ClientPatchs/Mods/WideRoomBorders.zip'))
function Digest([IO.Stream]$stream){
    if(!$stream){throw '缺少资源流'}
    try{[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))}finally{$stream.Dispose()}
}
try{
    foreach($name in 'wide_side.ani','wide_side_40.ani'){
        $entry=$zip.GetEntry("pvf/map/common/seria_room/$name")
        if(!$entry.Length -or (Digest $entry.Open()) -ne (Digest $dll.GetManifestResourceStream("CN100.WideRoom.$name"))){throw "侧图不匹配：$name"}
    }
}finally{$zip.Dispose()}
foreach($name in 'CN100.Repairs.zip','CN100.Items.gz','CN100.ModRuntime.zip'){
    $file=Join-Path $root "artifacts/中间件/内置/$name"
    if((Digest $dll.GetManifestResourceStream($name)) -ne (Get-FileHash -LiteralPath $file).Hash){throw "内嵌组件不匹配：$name"}
}
function Check-Process($exe,$arguments,$expected,$pattern){
    $info=[Diagnostics.ProcessStartInfo]::new($exe)
    $info.UseShellExecute=$false
    $info.RedirectStandardOutput=$info.RedirectStandardError=$true
    $info.StandardOutputEncoding=[Text.Encoding]::UTF8
    $info.Environment.Remove('CN100_CHECK_AND_SHOW') | Out-Null
    foreach($arg in $arguments){$info.ArgumentList.Add($arg)}
    $process=[Diagnostics.Process]::Start($info)
    try{
        $stdout=$process.StandardOutput.ReadToEndAsync()
        $stderr=$process.StandardError.ReadToEndAsync()
        if(!$process.WaitForExit(20000)){throw "检查超时：$exe"}
        if($process.ExitCode -ne $expected -or $stdout.Result -notmatch $pattern){
            throw "检查失败：$exe $arguments，退出码 $($process.ExitCode)，$($stdout.Result) $($stderr.Result)"
        }
    }finally{$process.Dispose()}
}
$temp=[IO.Path]::Combine([IO.Path]::GetTempPath(),'cn100-layout-'+[Guid]::NewGuid().ToString('N'))
$server=Join-Path $temp '服务端'
$entry=Join-Path $server 'LaunchSingle.exe'
$test=Join-Path $server '100CN典藏启动器'
[void][IO.Directory]::CreateDirectory($server)
try{
    Copy-Item -LiteralPath (Join-Path $stage 'LaunchSingle.exe') -Destination $entry
    Check-Process $entry '--bad' 2 '^$'
    Check-Process $entry '--check' 1 '缺少 100CN启动器.exe'
    Copy-Item -LiteralPath $launcher -Destination $test -Recurse
    # 真实启动器应该完成所有界面检查，然后在空白服务端目录拒绝运行。
    Check-Process 'dotnet.exe' @((Join-Path $test '100CN启动器.dll'),'--check-runtime') 20 '缺少 FreshRoot.exe'
    # 在另一个目录里编译探针，不覆盖发布目录或实际启动器。
    $stub=Join-Path $temp 'probe/服务端'
    $folder=Join-Path $stub '100CN典藏启动器'
    [void][IO.Directory]::CreateDirectory($folder)
    $probe=Join-Path $folder '100CN启动器.exe'
    $shell=Join-Path $stub 'LaunchSingle.exe'
    Copy-Item -LiteralPath $entry -Destination $shell
    foreach($suffix in '.dll','.runtimeconfig.json','.deps.json'){
        [IO.File]::WriteAllText([IO.Path]::ChangeExtension($probe,$suffix),'probe')
    }
    $code=Join-Path $temp 'Probe.cs'
    @'
using System;
using System.IO;
using System.Threading;
class Probe {
    static int Main(string[] args) {
        if (args.Length==0) {
            using(var fallback=EventWaitHandle.OpenExisting(File.ReadAllText("signal"))) fallback.Set();
            return 0;
        }
        if (args.Length!=1 || args[0]!="--check-runtime") return 2;
        string v=Environment.GetEnvironmentVariable("CN100_CHECK_AND_SHOW");
        if (v!=null && !File.Exists("legacy")) {
            using(var ready=EventWaitHandle.OpenExisting(@"Local\CN100CheckAndShow_"+v.Substring(0,32))) {
                File.WriteAllText("ready", "1"); ready.Set();
            }
        }
        Console.WriteLine(v==null ? "check-only" : "ok"); return 0;
    }
}
'@ | Set-Content -LiteralPath $code -Encoding utf8BOM
    & "$env:WINDIR/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /target:winexe "/out:$probe" $code
    if($LASTEXITCODE){throw '入口测试探针编译失败'}
    $signal='Local\CN100TestFallback_'+[Guid]::NewGuid().ToString('N')
    [IO.File]::WriteAllText("$folder/signal",$signal)
    $fallback=[Threading.EventWaitHandle]::new($false,'ManualReset',$signal)
    try{
        Check-Process $shell '--check' 0 '^check-only'
        Check-Process $shell @() 0 '^$'
        if(!(Test-Path "$folder/ready") -or $fallback.WaitOne(0)){throw '接管事件异常'}
        [IO.File]::WriteAllText("$folder/legacy",'1')
        Check-Process $shell @() 0 '^$'
        if(!$fallback.WaitOne(5000)){throw '旧版回退失败'}
    }finally{$fallback.Dispose()}
    [void][IO.Directory]::CreateDirectory("$stub/01-单机运行/服务端")
    [void][IO.Directory]::CreateDirectory("$stub/06-版本成品/单机版本/100CN典藏启动器")
    Check-Process $shell '--check' 1 '同时存在两套目录'
    Write-Host 'launcher-layout PASS resources interface missing-files check-only handoff fallback ambiguous-layout'
}finally{
    $actual=(Resolve-Path -LiteralPath $temp).Path
    if($actual -eq $temp -and (Split-Path $actual -Leaf) -match '^cn100-layout-[0-9a-f]{32}$'){
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}
