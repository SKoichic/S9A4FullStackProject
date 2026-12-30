#requires -Version 7.2
# 调用发布程序集中的实际实现，不运行窗口、不生成或修改游戏 PVF。
param([string]$LauncherAssembly)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$assembly=if($LauncherAssembly){(Resolve-Path -LiteralPath $LauncherAssembly).Path}else{Join-Path $root 'artifacts/DNF100CN/LauncherUI/LauncherUI.dll'}
$dll=[Reflection.Assembly]::Load([IO.File]::ReadAllBytes($assembly))
$type=$dll.GetType('ModManager',$true)
$instance=[Reflection.BindingFlags]'Instance,NonPublic'
$static=[Reflection.BindingFlags]'Static,NonPublic'
$temp=Join-Path ([IO.Path]::GetTempPath()) ('cn100-mods-'+[Guid]::NewGuid().ToString('N'))
function Reject([scriptblock]$action){
    try{ & $action | Out-Null }catch{
        if($_.Exception.GetBaseException() -is [IO.InvalidDataException]){return}
        throw
    }
    throw "输入应被拒绝：$action"
}
[void][IO.Directory]::CreateDirectory("$temp/state")
try{
    $stateType=$dll.GetType('GameState',$true)
    $readState=[Linq.Expressions.Expression]::Lambda(
        [Func``1].MakeGenericType($stateType),[Linq.Expressions.Expression]::Default($stateType)).Compile()
    $log=[Action[string]]{ param($text) }
    $ctorArgs=[object[]]@([string]$temp,[string]"$temp/client",[string]$temp,$readState.PSObject.BaseObject,$log.PSObject.BaseObject)
    $manager=$type.GetConstructors()[0].Invoke($ctorArgs)
    $ctorArgs[0]="$temp/移动 后"
    $ctorArgs[1]="$temp/移动 后/CLIENT"
    $moved=$type.GetConstructors()[0].Invoke($ctorArgs)
    $ctorArgs[1]="$temp/其他 客户端"
    $external=$type.GetConstructors()[0].Invoke($ctorArgs)
    if([IO.Path]::GetRelativePath($temp,$manager.Home) -cnotmatch '^LauncherUI[\\/]Mods[\\/][0-9A-F]{32}$' -or
       [IO.Path]::GetFileName($manager.Home) -cne [IO.Path]::GetFileName($moved.Home) -or
       $moved.Home -eq $external.Home){throw '客户端或整体搬迁的 MOD 清单隔离错误'}
    $repairs=$type.GetMethod('ReadRepairs',$instance)
    $initial=$repairs.Invoke($manager,$null)
    if(![object]::ReferenceEquals($initial,$repairs.Invoke($manager,$null))){throw '内置修复未复用已验证变体'}
    foreach($key in 'wide-seria-v1','joann-entry-v1','bag-expansion-cn-v1','roster-ticket-v1'){
        if($key -notin $initial.Key){throw "内置修复缺件：$key"}
    }
    foreach($weekly in $false,$true){
        $calendar=@{MasterEnabled=$true;Events=@(@{Id=2615;Enabled=$true},@{Id=2514;Enabled=$weekly})}
        $calendar | ConvertTo-Json -Depth 4 | Set-Content "$temp/state/activities.json" -Encoding utf8
        $active=$repairs.Invoke($manager,$null)
        $guide=$active | Where-Object Key -eq 'elf-room-guide-v1'
        if(!$guide.Files.ContainsKey('pvf/n_quest/gcontents/200813_weekmissionsystem/weekmissionsystem_01.qst') -or
           $guide.Files.ContainsKey('pvf/npc/chn_weekdungeon_seriaroom_cat.npc') -eq $weekly){throw '每周任务变体错误'}
    }
    $digest=$type.GetField('BasePvf',$static).GetRawConstantValue()
    $index=$type.GetMethod('IndexFor',$instance).Invoke($manager,@($digest,[Threading.CancellationToken]::None))
    if(!$index.Items.Count -or $index.Items.Exists([Predicate[object]]{param($row) $row.id -lt 0})){throw '物品索引泄漏内部引用'}
    $import=$dll.GetType('ModImport',$true).GetMethod('Stage',$static)
    $target=$dll.GetType('ModSkillReplay',$true).GetMethod('Target',$static)
    # 合成 REP 1.4：一个空帧，一个键和一个名称，含长度、CRC 和两个 zlib 块。
    $rep=[byte[]]::new(427)
    [Convert]::FromHexString('830501d8a3010000013333b33f0074010000').CopyTo($rep,0)
    [Convert]::FromHexString('0b000000789c6360400000000c000112000000789c636480001628cd08c5150c00017c0080').CopyTo($rep,390)
    $src="$temp/pack"
    foreach($path in 'replay/intro/a.rep','replay/skillreplay/job/b.rep'){
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName("$src/$path"))
        [IO.File]::WriteAllBytes("$src/$path",$rep)
    }
    $id=[Guid]::NewGuid().ToString('N')
    $pack=$import.Invoke($null,@($src,"$temp/staged",$id))
    if($pack.Files.Count -ne 2 -or $pack.Enabled -or ($pack.Files | Where-Object Kind -ne 'replay')){throw '回放导入状态不正确'}
    $null=$manager.Import([string[]]@($src))
    $catalog=Join-Path $manager.Home 'catalog.json'
    $load=$type.GetMethod('Load',$instance)
    $saved=$load.Invoke($manager,$null)
    if(![object]::ReferenceEquals($saved,$load.Invoke($manager,$null)) -or
       !(Test-Path -LiteralPath (Join-Path $manager.Folder $saved.Packs[0].Id)) -or
       ($external.ListJson()|ConvertFrom-Json).entries.Count -or (Test-Path "$temp/client/extend")){throw '导入副本、清单缓存或隔离错误'}
    # 不改变长度、时间戳和版本号的损坏也须失效；恢复原内容后可再次读取。
    $bytes=[IO.File]::ReadAllBytes($catalog)
    $modified=[IO.File]::GetLastWriteTimeUtc($catalog)
    $invalid=[Text.Encoding]::UTF8.GetBytes(([Text.Encoding]::UTF8.GetString($bytes) -creplace '"Hash":"[0-9A-F]','"Hash":"G'))
    [IO.File]::WriteAllBytes($catalog,$invalid)
    [IO.File]::SetLastWriteTimeUtc($catalog,$modified)
    Reject { $load.Invoke($manager,$null) }
    [IO.File]::WriteAllBytes($catalog,$bytes)
    if(($manager.ListJson()|ConvertFrom-Json).entries.Count -ne 1){throw '恢复清单后条目缺失'}
    $legacy=Join-Path $temp 'client/extend/100CN管理'
    [void][IO.Directory]::CreateDirectory($legacy)
    [IO.File]::WriteAllText((Join-Path $legacy '清单.json'),'{}')
    try{$null=$manager.PlanForLaunch();throw '未拒绝旧清单'}catch{if($_.Exception.GetBaseException().Message -notlike '*旧版 MOD*'){throw}}
    if($target.Invoke($null,@('replay/intro/a.rep')) -cne 'Replay/Intro/a.rep' -or
       $target.Invoke($null,@('replay/skillreplay/job/b.rep')) -cne 'Replay/SkillReplay/job/b.rep'){throw '回放路径映射不正确'}
    Reject { $target.Invoke($null,@('replay/intro/../outside.rep')) }
    Reject { $target.Invoke($null,@('replay/intro/other.exe')) }
    $rep[0]=$rep[0] -bxor 1
    [IO.File]::WriteAllBytes("$src/replay/intro/a.rep",$rep)
    Reject { $import.Invoke($null,@($src,"$temp/invalid",$id)) }
    Write-Host "launcher-mods PASS repairs=$($initial.Length) variants gm-items=$($index.Items.Count) replay paths crc client-isolation cache-invalidation legacy-guard"
}finally{
    $actual=(Resolve-Path -LiteralPath $temp).Path
    if($actual -eq $temp -and (Split-Path $actual -Leaf) -match '^cn100-mods-[0-9a-f]{32}$'){
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}
