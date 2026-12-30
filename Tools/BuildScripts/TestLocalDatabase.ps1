#requires -Version 7.2
param([Parameter(Mandatory)][string]$MySqlRoot)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
$vendor = (Resolve-Path -LiteralPath $MySqlRoot).Path
if (!(Test-Path "$vendor/bin/mysqld.exe" -PathType Leaf)) { throw 'Specify a clean MySQL 8.4 distribution.' }
$test = Join-Path $repo ('artifacts/db-test-' + [guid]::NewGuid().ToString('N'))
$root = Join-Path $test '中文 路径/Server'
New-Item -ItemType Directory -Path $root | Out-Null
New-Item -ItemType Junction -Path "$root/MySQL" -Target $vendor | Out-Null
@'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0-windows</TargetFramework>
    <UseWindowsForms>true</UseWindowsForms>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="MySqlConnector" Version="3.0.0" />
    <Compile Include="../../ClientLauncher/LocalDatabase.cs" Link="LocalDatabase.cs" />
  </ItemGroup>
</Project>
'@ | Set-Content "$test/Test.csproj"
@'
using MySqlConnector;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
string root = args[0];
static void Require(bool ok, string description)
{
    if (!ok) throw new Exception(description);
    Console.WriteLine("PASS " + description);
}
static async Task Refused(string root, string description)
{
    try { await using var unexpected = await LocalDatabase.StartAsync(root); }
    catch (IOException) { Require(true, description); return; }
    throw new Exception("Expected rejection: " + description);
}
string cfg = Path.Combine(root, "database.json");
using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
int port = ((IPEndPoint)listener.LocalEndpoint).Port;
File.WriteAllText(cfg, JsonSerializer.Serialize(new { Mode = "bundled", Port = port }));
await Refused(root, "occupied port never adopted");
listener.Stop();
string data = Path.Combine(root, "Data", "MySQL");
Directory.CreateDirectory(data);
string sentinel = Path.Combine(data, "sentinel");
File.WriteAllText(sentinel, "unchanged");
await Refused(root, "unknown data preserved");
Require(File.ReadAllText(sentinel) == "unchanged", "sentinel intact");
File.Delete(sentinel);
string first;
await using (var db = await LocalDatabase.StartAsync(root))
{
    Require(db.IsRunning && !db.IsExternal, "first boot, Chinese path with spaces");
    first = db.Password;
    Require(first != db.MigrationPassword && !Directory.EnumerateFiles(Path.Combine(root,"Data"),"*.sql").Any(), "separate secrets and no bootstrap SQL left");
    await Refused(root, "duplicate owner refused");
    var builder = new MySqlConnectionStringBuilder { Server=db.Host, Port=(uint)port, Database=db.Database, UserID=db.Username, Password=db.Password, Pooling=false };
    await using var conn = new MySqlConnection(builder.ConnectionString);
    await conn.OpenAsync();
    string uuid = Convert.ToString(await new MySqlCommand("SELECT @@server_uuid",conn).ExecuteScalarAsync())!;
    try { await new MySqlCommand("CREATE TABLE denied (id INT)",conn).ExecuteNonQueryAsync(); throw new Exception("runtime DDL unexpectedly allowed"); }
    catch (MySqlException e) when(e.Number == 1142) { Require(true, "runtime DDL blocked"); }
    string other = Path.Combine(root, "External");
    Directory.CreateDirectory(other);
    string extFile = Path.Combine(other,"database.json");
    void External(string id) => File.WriteAllText(extFile, JsonSerializer.Serialize(new { Mode="external", db.Host, db.Port, db.Database, db.Username, db.MigrationUsername, ServerUuid=id }));
    Environment.SetEnvironmentVariable("DNF100CN_EXTERNAL_PASSWORD", db.Password);
    Environment.SetEnvironmentVariable("DNF100CN_EXTERNAL_MIGRATION_PASSWORD", db.MigrationPassword);
    LocalDatabase.CaptureEnvironment();
    Require(Environment.GetEnvironmentVariable("DNF100CN_EXTERNAL_PASSWORD") == null, "external password removed from environment");
    External(Guid.NewGuid().ToString());
    await Refused(other, "external instance identity mismatch");
    External(uuid);
    await using (var external = await LocalDatabase.StartAsync(other)) Require(external.IsExternal, "external identity checked");
    Require(await conn.PingAsync(), "external disposal leaves server running");
}
Require(!File.Exists(Path.Combine(data,"mysqld.pid")), "graceful shutdown");
await using (var again = await LocalDatabase.StartAsync(root))
{
    Require(again.IsRunning && first == again.Password, "restart with same DPAPI credentials");
    await Task.WhenAll(again.DisposeAsync().AsTask(), again.DisposeAsync().AsTask());
    Require(!again.IsRunning, "idempotent close");
}
'@ | Set-Content "$test/Program.cs"
Write-Host "Isolated test directory: $test"
& dotnet build "$test/Test.csproj" -c Release -v q --nologo -m:1 -p:UseSharedCompilation=false
if ($LASTEXITCODE) { throw 'test build failed' }
& dotnet "$test/bin/Release/net10.0-windows/Test.dll" $root
if ($LASTEXITCODE) { throw 'test failed; isolated directory retained for diagnosis' }
if ((Resolve-Path -LiteralPath $test).Path -ne $test -or (Split-Path $test) -ne (Join-Path $repo 'artifacts')) { throw 'unexpected test path' }
[IO.Directory]::Delete("$root/MySQL") # remove the test junction, never the target
Remove-Item -LiteralPath $test -Recurse -Force
