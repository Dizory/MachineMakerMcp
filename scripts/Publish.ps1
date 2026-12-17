#requires -Version 7.3
param([switch]$Push)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = 'https://gitflic.ru/project/ardent/machinemakermcp.git'
$sshRepo = 'git@gitflic.ru:ardent/machinemakermcp.git'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$work = Join-Path $root "artifacts/$([guid]::NewGuid().ToString('N'))"
$feed = Join-Path $work 'feed'
$publish = Join-Path $work 'server'
[void][IO.Directory]::CreateDirectory($feed)
Push-Location $root
try {
    if ($Push -and (git status --porcelain)) { throw 'Commit changes before publishing.' }
    $commit = git rev-parse HEAD
    if ($Push) {
        if ((git ls-remote $repo refs/heads/main).Split()[0] -ne $commit) {
            throw 'Push the tested source to GitFlic main first.'
        }
        # A publisher can use a project deploy key. Readers always use public HTTPS.
        $pushUrl = $repo
        $pushOptions = @()
        if ((git remote) -contains 'gitflic') {
            $pushUrl = git remote get-url --push gitflic
            if ($pushUrl -cnotin @($repo, $sshRepo)) { throw 'Unexpected GitFlic push URL.' }
            if ($pushUrl -ceq $sshRepo) {
                $sshCommand = git config --local --get --default '' core.sshCommand
                if ($sshCommand) { $pushOptions = @('-c', "core.sshCommand=$sshCommand") }
            }
        }
    }
    & "$PSScriptRoot/Build-StepGeometry.ps1"
    dotnet restore --locked-mode
    dotnet test tests/MachineMakerMcp.Tests -c Release --no-restore
    dotnet publish src/MachineMakerMcp -c Release --no-restore -o $publish -p:DebugType=None
    foreach ($asset in 'mm-step-geometry.exe','STEP-NOTICES.txt') {
        if ((Get-FileHash "$publish/$asset").Hash -ne (Get-FileHash "$root/artifacts/step-module/$asset").Hash) {
            throw "STEP component mismatch. $asset"
        }
    }
    $version = dotnet "$publish/MachineMakerMcp.dll" --self-test
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid version.' }
    if (Get-ChildItem $publish -Recurse -File | Where-Object Name -Match '^(MachineCore|OSDMaker|CHMaker|UnityPlayer)|\.(osd|ch|xml|pdb)$') {
        throw 'Unexpected content in archive.'
    }
    if ($Push) {
        git -C $feed init -q -b stable
        git -C $feed remote add origin $repo
        if (git ls-remote $repo refs/heads/stable) {
            git -C $feed fetch --quiet --depth=1 origin stable
            $old = git -C $feed show FETCH_HEAD:manifest.json | ConvertFrom-Json
            if ([version]$version -le [version]$old.Version) { throw 'Increment the server version first.' }
            git -C $feed reset --soft FETCH_HEAD
        }
    }
    [IO.Compression.ZipFile]::CreateFromDirectory($publish, "$feed/server.zip")
    $manifest = [ordered]@{
        Product='Dizory/MachineMakerMcp'
        Version=$version
        Sha256=(Get-FileHash "$feed/server.zip" -Algorithm SHA256).Hash
        Source=$commit
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($manifest | ConvertTo-Json -Compress))
    $key = [Security.Cryptography.CngKey]::Open("Dizory-MachineMakerMcp-Releases-v1")
    $rsa = [Security.Cryptography.RSACng]::new($key)
    try {
        $trusted = [IO.File]::ReadAllText("$root/src/Launcher/release.spki").Trim()
        if ($trusted -cne [Convert]::ToBase64String($rsa.ExportSubjectPublicKeyInfo())) { throw 'Signing key mismatch.' }
        $sig = $rsa.SignData($bytes,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pss)
    } finally {
        $rsa.Dispose()
        $key.Dispose()
    }
    [IO.File]::WriteAllBytes("$feed/manifest.json",$bytes)
    [IO.File]::WriteAllBytes("$feed/manifest.sig",$sig)
    Set-Content "$feed/.gitattributes" -Encoding ascii -Value '* -text'
    if ($Push) {
        git -C $feed add -- .gitattributes manifest.json manifest.sig server.zip
        $name = git config user.name
        $email = git config user.email
        git -C $feed -c "user.name=$name" -c "user.email=$email" commit -q -m "MachineMakerMcp $version"
        if ((git ls-remote $repo refs/heads/main).Split()[0] -ne $commit) {
            throw 'GitFlic main changed during publishing.'
        }
        git -C $feed @pushOptions push $pushUrl HEAD:refs/heads/stable
    }
    Write-Output $feed
} finally {
    Pop-Location
}
