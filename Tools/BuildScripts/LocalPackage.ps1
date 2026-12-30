#requires -Version 7.2
# build.ps1 的单机分发步骤。不复制运行现场、客户端、私有 PVF 或旧账号配置。
function Copy-LocalRuntime([string]$Destination,[switch]$Desktop){
    $dotnet=Split-Path -Parent (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
    $parts=@('host\fxr','shared\Microsoft.NETCore.App')
    if($Desktop){$parts+='shared\Microsoft.WindowsDesktop.App'}
    foreach($part in $parts){
        $version=Get-ChildItem -LiteralPath "$dotnet\$part" -Directory |
            Where-Object Name -Match '^10\.0\.\d+$' | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
        if(!$version){throw "缺少 .NET 10 x64 发行运行库：$part"}
        $target=Join-Path $Destination $part
        [void][IO.Directory]::CreateDirectory($target)
        Copy-Item -LiteralPath $version.FullName -Destination $target -Recurse -Force
    }
    foreach($name in 'dotnet.exe','LICENSE.txt','ThirdPartyNotices.txt'){
        Copy-Item -LiteralPath "$dotnet\$name" -Destination $Destination -Force
    }
}

function Copy-LocalServer([string]$Publish,[string]$Destination,[string]$BridgeRoot,[string]$ChannelFile){
    $core=Join-Path $Destination 'Core'
    $bridge=Join-Path $Destination 'Bridge'
    foreach($dir in "$core\Resources","$Destination\Data\Pvf","$Destination\Logs",$bridge){
        [void][IO.Directory]::CreateDirectory($dir)
    }
    Get-ChildItem -LiteralPath $Publish -File | Where-Object {
        $_.Extension -eq '.dll' -or $_.Name -in 'FreshRoot.exe','FreshRoot.deps.json','FreshRoot.runtimeconfig.json','blade2021.json'
    } | Copy-Item -Destination $core -Force
    foreach($name in 'account-cargo-policy.json','past-quest-texts.json'){
        Copy-Item -LiteralPath "$Publish\Resources\$name" -Destination "$core\Resources" -Force
    }
    # 不覆盖已经投放的频道表。运行配置由登录器按当前实例生成。
    if(!(Test-Path -LiteralPath "$Destination\channel_info.etc" -PathType Leaf)){
        if(Test-Path -LiteralPath $ChannelFile -PathType Leaf){[IO.File]::Copy($ChannelFile,"$Destination\channel_info.etc")}
        else{Write-Warning '未找到频道表，请指定 -ChannelFile 或自行放入 Server\channel_info.etc。'}
    }
    if(!(Test-Path -LiteralPath "$BridgeRoot\DnfBridge.exe" -PathType Leaf)){
        Write-Warning '未找到本地通信组件，请用 -BridgeRoot 指定自包含的 DnfBridge 发行目录。'
        return
    }
    # 仅取发布清单列出的程序集/原生依赖，不复制日志、Config 或任意附加插件。
    $deps=[IO.File]::ReadAllText("$BridgeRoot\DnfBridge.deps.json") | ConvertFrom-Json -AsHashtable
    $files=@('DnfBridge.exe','DnfBridge.deps.json','DnfBridge.runtimeconfig.json')
    foreach($library in $deps.targets[$deps.runtimeTarget.name].Values){
        $files+=@($library.runtime.Keys)+@($library.native.Keys)
    }
    foreach($file in $files | Where-Object {$_} | Sort-Object -Unique){
        if($file -notmatch '^[a-z0-9_.-]+\.(dll|exe)$|^DnfBridge\.(deps|runtimeconfig)\.json$'){throw "异常 Bridge 清单项：$file"}
        [IO.File]::Copy("$BridgeRoot\$file","$bridge\$file",$true)
    }
    foreach($file in 'DnfBridge.dll','coreclr.dll'){
        if($file -notin $files){throw "Bridge 不是完整的自包含版本：缺少 $file"}
    }
    [void][IO.Directory]::CreateDirectory("$bridge\Config")
    if(!(Test-Path -LiteralPath "$bridge\Config\launcher.json")){
        $template=[ordered]@{
            account=''; appearance=@{background='elf';shade=0.0;blur=0.0;brightness=1.0;panelOpacity=0.8}
            clientDirectory='..\..\Client'; clientLoggingEnabled=$true; closeBehavior='ask'; mode='online'
            server=@{host='127.0.0.1';port=7001}; serverAddress='127.0.0.1:7001'; serverDirectory=''
        }
        $template | ConvertTo-Json | Out-File -LiteralPath "$bridge\Config\launcher.json" -Encoding utf8NoBOM -NoClobber
    }
}

function Copy-LocalMySql([string]$Source,[string]$Destination){
    # 仅支持原版 Windows x64 包。按白名单提取运行依赖和原始许可，排除配置、调试符号和数据目录。
    $include='^(LICENSE|README|docs/INFO_(BIN|SRC)|bin/(mysqld\.exe|[\w.-]+(?<!-debug)\.dll)|lib/plugin/[\w.-]+\.dll|share/(?:[\w-]+/)*[\w.-]+)$'
    $zip=$null
    try{
        if([IO.Directory]::Exists($Source)){
            $files=Get-ChildItem -LiteralPath $Source -File
            foreach($part in 'bin','docs','lib\plugin','share'){
                $files+=Get-ChildItem -LiteralPath "$Source\$part" -File -Recurse
            }
        }else{
            $zip=[IO.Compression.ZipFile]::OpenRead($Source)
            $files=$zip.Entries
        }
        $selected=@{}
        foreach($file in $files){
            $relative=if($zip){$file.FullName -replace '^mysql-8\.4\.[\d.]+-winx64/',''}
                      else{[IO.Path]::GetRelativePath($Source,$file.FullName).Replace('\','/')}
            if($relative -match $include -and $relative -notmatch '(^|/)\.{1,2}$'){$selected.Add($relative,$file)}
        }
        foreach($required in 'LICENSE','README','bin/mysqld.exe','share/english/errmsg.sys'){
            if(!$selected[$required].Length){throw "MySQL 8.4 x64 发行包不完整：缺少 $required"}
        }
        foreach($item in $selected.GetEnumerator()){
            $target=Join-Path $Destination $item.Key
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            if($zip){[IO.Compression.ZipFileExtensions]::ExtractToFile($item.Value,$target,$true)}
            else{[IO.File]::Copy($item.Value.FullName,$target,$true)}
        }
    }finally{if($zip){$zip.Dispose()}}
}
