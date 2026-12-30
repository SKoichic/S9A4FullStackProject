#requires -Version 7.5
# 通过发布程序集的实际 GameRuntime 做集成测试，不开窗口，不使用发行包中的数据或凭据。
param([string]$Package=(Join-Path $PSScriptRoot '../../artifacts/DNF100CN'))
$ErrorActionPreference='Stop'
$Package=(Resolve-Path -LiteralPath $Package).Path
$testId='dnf100cn-runtime-'+[Guid]::NewGuid().ToString('N')
$temp=Join-Path ([IO.Path]::GetTempPath()) $testId
$root=Join-Path $temp '隔离 单机测试/DNF100CN'
$server=Join-Path $root 'Server'
$ui=Join-Path $Package 'LauncherUI'
$flags=[Reflection.BindingFlags]'Instance,NonPublic'
foreach($lib in 'Microsoft.Extensions.DependencyInjection.Abstractions','Microsoft.Extensions.Logging.Abstractions','MySqlConnector','LauncherUI'){
    $assembly=[Reflection.Assembly]::LoadFrom("$ui/$lib.dll")
}
$runtime=$assembly.GetType('GameRuntime',$true)
$start=$runtime.GetMethod('StartAsync',$flags)
function New-Runtime { $runtime.GetConstructors()[0].Invoke(@([string]$root)) }
function Open-Local { $start.Invoke($game,[object[]]::new(1)).GetAwaiter().GetResult() }
function Check-Offline {
    if(!$game.Read().CanStart -or (Test-Path "$server/state/ready") -or (Test-Path "$server/state/store.json")){throw '未正常停服或误用旧库'}
    if([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners().Port -contains $port){throw '数据库端口未释放'}
}
function Reserve-Port([int]$number){
    $listener=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,$number)
    $listener.ExclusiveAddressUse=$true
    $listener.Start()
    $listener
}
function Reject-Start([string]$pattern){
    try { $null=Open-Local }catch{
        if($_.Exception.GetBaseException().Message -match $pattern){return}
        throw
    }
    throw "启动时应拒绝：$pattern"
}
$game=$null
try {
    $listener=Reserve-Port 0
    $port=$listener.LocalEndpoint.Port
    $listener.Stop()
    [void][IO.Directory]::CreateDirectory($server)
    foreach($part in 'Core','Runtime','MySQL','channel_info.etc'){
        Copy-Item -LiteralPath "$Package/Server/$part" -Destination $server -Recurse
    }
    [IO.File]::WriteAllText("$server/database.json",(@{Mode='bundled';Port=$port}|ConvertTo-Json))
    $game=New-Runtime
    $listener=Reserve-Port 7001
    try { Reject-Start '服务端启动失败' } finally { $listener.Stop() }
    Check-Offline
    $token=Get-FileHash -LiteralPath "$server/Data/mysql.dpapi"
    foreach($attempt in 1,2){
        if($attempt -eq 2){
            $folder=Join-Path $root 'CLient/中文 路径/安装目录'
            [void][IO.Directory]::CreateDirectory($folder)
            [IO.File]::WriteAllBytes("$folder/DNF.exe",[byte[]]@())
            $game=New-Runtime
        }
        $serverId=Open-Local
        if($game.Read().Pid -ne $serverId -or !$game.Read().ReadyAndIdle){throw '服务端进程与就绪标记不一致'}
        Reject-Start '服务已关闭'
        $foreign=New-Runtime
        try { $null=$foreign.StopAsync($serverId,$false).GetAwaiter().GetResult(); throw '错误接管他人进程' }
        catch { if($_.Exception.GetBaseException().Message -notmatch '本次没有停服'){throw} }
        if($attempt -eq 1){$null=$game.StopAsync($serverId,$false).GetAwaiter().GetResult()}
        else{$null=$runtime.GetMethod('EndSessionAsync',$flags).Invoke($game,@([Action[string]]{param($text)})).GetAwaiter().GetResult()}
        Check-Offline
    }
    if((Get-FileHash -LiteralPath $token.Path).Hash -ne $token.Hash){throw '重启时重置了凭据'}
    if([IO.File]::ReadAllText("$server/config.json") -match 'password|username'){throw '连接凭据不应写入配置'}
    [IO.File]::WriteAllText("$server/config.json",'{"storage":{"mode":"local-file"}}')
    Reject-Start '未覆盖现有配置'
    Check-Offline
    Write-Host 'local-launcher PASS managed MySQL migration, port conflict cleanup, PID + pipe readiness, no client, Chinese path, restart, ownership, exit, no legacy fallback'
} catch {
    Write-Warning "测试失败，保留隔离现场：$temp"
    throw
} finally {
    if($game -and $game.Read().CanStop){$null=$game.StopAsync($game.Read().Pid,$false).GetAwaiter().GetResult()}
}
if((Resolve-Path -LiteralPath $temp).Path -ceq [IO.Path]::Combine([IO.Path]::GetTempPath(),$testId)){
    Remove-Item -LiteralPath $temp -Recurse -Force
}
