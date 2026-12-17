#requires -Version 7.3
# Run in a separate pwsh process. The Git URL is rewritten only in this test process.
param([Parameter(Mandatory)][string]$Feed, [switch]$LauncherOnly)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$Feed = (Resolve-Path $Feed).Path
Set-Location "$PSScriptRoot/.."
$dir = Join-Path (Get-Location) "artifacts/test-$([guid]::NewGuid().ToString('N'))"
$source = Join-Path $dir 'source'
[void][IO.Directory]::CreateDirectory($source)
foreach ($file in '.gitattributes','manifest.sig','manifest.json','server.zip') {
    Copy-Item -LiteralPath (Join-Path $Feed $file) -Destination $source
}
git -C $source init -q -b stable
function Save-TestRelease {
    git -C $source add .
    git -C $source -c user.name=test -c user.email=test@example.invalid commit -q -m test
}
Save-TestRelease
dotnet build src/Launcher -c Release
$launcher = (Resolve-Path 'src/Launcher/bin/Release/net10.0/Launcher.dll').Path
$env:MM_MCP_CACHE = Join-Path $dir 'cache'
$env:GIT_CONFIG_COUNT = '1'
$url = ([Uri]$source).AbsoluteUri
$env:GIT_CONFIG_KEY_0 = "url.$url.insteadOf"
$env:GIT_CONFIG_VALUE_0 = 'https://gitflic.ru/project/ardent/machinemakermcp.git'
if ((git ls-remote --get-url $env:GIT_CONFIG_VALUE_0) -ne $url) { throw 'Test feed not selected.' }
$state = Join-Path $env:MM_MCP_CACHE 'active.json'
[void][IO.Directory]::CreateDirectory($env:MM_MCP_CACHE)
'{"Current":"0.0.0","Previous":null,"Sha256":"old"}' | Set-Content -LiteralPath $state
$stalled = Join-Path $env:MM_MCP_CACHE 'feed.git'
git init --bare --quiet $stalled
$shallowLock = Join-Path $stalled 'shallow.lock'
Set-Content -LiteralPath $shallowLock -Value 'interrupted'
dotnet $launcher --update-only
if ((Get-Content -LiteralPath $shallowLock -Raw).Trim() -ne 'interrupted') { throw 'Existing Git lock was modified.' }
$active = Get-Content $state -Raw | ConvertFrom-Json
$ver = (Get-Content "$Feed/manifest.json" -Raw | ConvertFrom-Json).Version
if ($active.Current -ne $ver -or $active.Previous -ne '0.0.0') { throw 'Update did not switch versions.' }
dotnet $launcher --update-only
function Assert-Rejected([string]$expected) {
    $PSNativeCommandUseErrorActionPreference = $false
    $log = dotnet $launcher --update-only 2>&1 | Out-String
    if ($LASTEXITCODE -ne 2 -or $log -notmatch $expected) { throw "Expected $expected, got $log" }
    Write-Output $log.Trim()
}
$corrupt = Join-Path $source 'manifest.sig'
[IO.File]::WriteAllBytes($corrupt,[byte[]]::new(384))
Save-TestRelease
Assert-Rejected 'signature'
Copy-Item -LiteralPath "$Feed/manifest.sig" -Destination $corrupt -Force
[IO.File]::AppendAllText("$source/server.zip",'corrupt')
Save-TestRelease
$env:MM_MCP_CACHE = Join-Path $dir 'empty-cache'
Assert-Rejected 'digest'
if (Test-Path "$env:MM_MCP_CACHE/active.json") { throw 'Corrupt install activated.' }
$env:MM_MCP_CACHE = Join-Path $dir 'cache'
$env:GIT_CONFIG_KEY_0 = "url.$url-missing.insteadOf"
if ((git ls-remote --get-url $env:GIT_CONFIG_VALUE_0) -eq $env:GIT_CONFIG_VALUE_0) { throw 'Missing feed not selected.' }
(Get-Item "$env:MM_MCP_CACHE/check").LastWriteTimeUtc = [DateTime]::UtcNow.AddDays(-1)
$env:MM_TEST_SERVER = $launcher
if ($LauncherOnly) {
    $request = '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"launcher-test","version":"1"}}}'
    # Keep stdin open until the asynchronous initialization reply has arrived.
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $start.ArgumentList.Add($launcher)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $process = [Diagnostics.Process]::Start($start)
    try {
        $process.StandardInput.WriteLine($request)
        $process.StandardInput.Flush()
        $line = $process.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(25)).GetAwaiter().GetResult()
        $reply = $line | ConvertFrom-Json
        if ($reply.result.serverInfo.name -ne 'MachineMakerMcp' -or
            ([version]$reply.result.serverInfo.version).ToString(3) -ne $ver) { throw "Cached server did not start offline. $line" }
    } finally {
        $process.StandardInput.Close()
        if (-not $process.WaitForExit(5000)) { $process.Kill($true) }
        $process.Dispose()
    }
} else {
    dotnet test tests/MachineMakerMcp.Tests -c Release
}
if ((Get-Content $state -Raw | ConvertFrom-Json).Current -ne $ver) { throw 'Lost installed version.' }
Write-Output 'Update, idempotency, signature, digest and offline fallback passed.'
