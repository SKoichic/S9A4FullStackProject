#requires -Version 7.6
# Run from a fresh pwsh process after the Release build. Never adopt an existing server.
param([Parameter(Mandatory)][string]$MySqlRoot)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
$bin = (Resolve-Path "$repo/Server/DNFServer/bin/Release/net10.0").Path
$server = (Resolve-Path "$bin/FreshRoot.dll").Path
$vendor = (Resolve-Path -LiteralPath $MySqlRoot).Path
$exe = (Resolve-Path "$vendor/bin/mysqld.exe").Path
if ((& $exe --no-defaults --version) -notmatch 'Ver 8\.4\.') { throw 'MySQL 8.4 required' }
foreach ($lib in 'Microsoft.Extensions.DependencyInjection.Abstractions','Microsoft.Extensions.Logging.Abstractions','MySqlConnector') {
    Add-Type -Path "$bin/$lib.dll"
}
$parent = (New-Item -ItemType Directory -Path "$repo/artifacts" -Force).FullName
$root = Join-Path $parent ('storage-test-' + [guid]::NewGuid().ToString('N'))
$acl = [Security.AccessControl.DirectorySecurity]::new()
$acl.SetAccessRuleProtection($true, $false)
$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
    [Security.Principal.WindowsIdentity]::GetCurrent().User, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
[IO.FileSystemAclExtensions]::Create([IO.DirectoryInfo]::new($root), $acl)
$data = Join-Path $root 'data'
$bootstrap = Join-Path $root 'bootstrap.sql'
$instance = $null
$connection = $null
$owned = $false
$admin = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$options = @('--no-defaults','--no-monitor','--persisted-globals-load=OFF','--mysqlx=OFF','--skip-log-bin',
    '--secure-file-priv=NULL','--local-infile=OFF',"--basedir=$vendor","--datadir=$data")
Write-Host "Isolated storage test: $root"
try {
    @(
        "CREATE USER 'storage_test'@'127.0.0.1' IDENTIFIED BY '$admin';"
        "GRANT ALL ON *.* TO 'storage_test'@'127.0.0.1';"
    ) | Set-Content -LiteralPath $bootstrap -Encoding ascii
    # Never forward the temporary root password printed during initialization.
    & $exe @options --initialize --console "--init-file=$bootstrap" *> $null
    if ($LASTEXITCODE) { throw "Isolated initialization failed: $LASTEXITCODE" }
    if ((Resolve-Path -LiteralPath $bootstrap).Path -ne (Join-Path $root 'bootstrap.sql')) { throw 'Unexpected bootstrap path' }
    Remove-Item -LiteralPath $bootstrap
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
    try { $listener.Start(); $port = $listener.LocalEndpoint.Port } finally { $listener.Stop() }
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    foreach ($arg in $options + @('--bind-address=127.0.0.1','--skip-name-resolve',"--port=$port","--log-error=$root/mysql.log")) {
        $start.ArgumentList.Add($arg)
    }
    $instance = [Diagnostics.Process]::Start($start)
    Write-Host "Owned mysqld pid=$($instance.Id) port=$port"
    $cs = "Server=127.0.0.1;Port=$port;User ID=storage_test;Password=$admin;Pooling=false;Connection Timeout=5;AllowPublicKeyRetrieval=true"
    $connection = [MySqlConnector.MySqlConnection]::new($cs)
    $deadline = [datetime]::UtcNow.AddSeconds(60)
    while ($true) {
        if ($instance.HasExited) { throw 'Isolated mysqld exited during startup' }
        try { $connection.Open(); break } catch {
            if ([datetime]::UtcNow -gt $deadline) { throw }
            Start-Sleep -Milliseconds 250
        }
    }
    $actual = [MySqlConnector.MySqlCommand]::new('SELECT @@datadir', $connection).ExecuteScalar()
    if ([IO.Path]::GetFullPath($actual).TrimEnd('\','/') -ne $data -or $instance.HasExited) { throw 'Unexpected MySQL instance' }
    $owned = $true
    foreach ($check in 'mysql-b0-catalog-check','mysql-b0-selftest','mysql-b1-selftest','mysql-b2-b3-selftest','mysql-b4-b6-selftest') {
        $command = [Diagnostics.ProcessStartInfo]::new('dotnet')
        $command.UseShellExecute = $false
        $command.WorkingDirectory = $root
        $command.Environment['TMP'] = $root
        $command.Environment['TEMP'] = $root
        $command.Environment['DNF_MYSQL_TEST_CONNECTION'] = $cs
        [void]$command.Environment.Remove('DNF_MYSQL_CONNECTION')
        foreach ($arg in $server,$check,'--root',"$root/server") { $command.ArgumentList.Add($arg) }
        $test = [Diagnostics.Process]::Start($command)
        try { $test.WaitForExit(); if ($test.ExitCode) { throw "$check failed: $($test.ExitCode)" } }
        finally { $test.Dispose() }
    }
} finally {
    if ($owned -and !$instance.HasExited) {
        try { [void][MySqlConnector.MySqlCommand]::new('SHUTDOWN', $connection).ExecuteNonQuery() }
        catch { Write-Warning 'SQL shutdown interrupted; checking owned PID' }
    }
    if ($connection) { $connection.Dispose() }
    if ($instance) {
        if (!$instance.WaitForExit(15000)) { $instance.Kill(); $instance.WaitForExit() }
        $instance.Dispose()
    }
    if ((Resolve-Path -LiteralPath $root).Path -ne $root -or (Split-Path $root) -ne $parent -or
        (Split-Path $root -Leaf) -notmatch '^storage-test-[0-9a-f]{32}$') { throw 'Unexpected cleanup path' }
    Remove-Item -LiteralPath $root -Recurse -Force
    Write-Host 'Isolated storage test cleaned up.'
}
