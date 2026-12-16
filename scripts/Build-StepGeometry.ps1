#requires -Version 7.3
param([string]$SolidCraftRepo = $env:MM_SOLIDCRAFT_REPO)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
function Get-SourceFingerprint([string] $Folder) {
    $base = [IO.Path]::GetFullPath($Folder)
    [string[]]$names = [IO.Directory]::GetFiles($base,'*',[IO.SearchOption]::AllDirectories)
    [Array]::Sort($names,[StringComparer]::Ordinal)
    $hash = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
    try {
        foreach ($file in $names) {
            $name = [IO.Path]::GetRelativePath($base,$file).Replace('\','/')
            $hash.AppendData([Text.Encoding]::UTF8.GetBytes($name + [char]0))
            $hash.AppendData([Security.Cryptography.SHA256]::HashData([IO.File]::ReadAllBytes($file)))
        }
        [Convert]::ToHexString($hash.GetHashAndReset())
    } finally { $hash.Dispose() }
}

$root = (Resolve-Path "$PSScriptRoot/..").Path
$rev = '0d753a903ace19a2d8c0ddee6f98d845df70b223'
$expected = 'F2BAFAEBE57B26DEA64587E8D78052B19355813CC2088F47C8D84FB9F23BED88'
$deps = Join-Path $root "artifacts/step-$rev"
$source = Join-Path $deps 'solidcore'
$manifest = Join-Path $root 'src/StepGeometry/Cargo.toml'
$target = Join-Path $root 'src/StepGeometry/target'
$bundle = Join-Path $root 'artifacts/step-module'
if (!(Test-Path -LiteralPath $source)) {
    [void][IO.Directory]::CreateDirectory($deps)
    if (!$SolidCraftRepo) {
        $SolidCraftRepo = Join-Path $deps 'upstream.git'
        git init --bare --quiet $SolidCraftRepo
        git -C $SolidCraftRepo remote add origin https://github.com/tangency-labs/solidcraft.git
        git -C $SolidCraftRepo fetch --depth=1 --filter=blob:none origin $rev
    }
    $tree = git -C $SolidCraftRepo rev-parse "${rev}:solidcore"
    if ($tree -ne '6f28bc891691492ae3e526035843b3e8bebaeeb5') { throw 'Unexpected solidcore tree.' }
    $archive = Join-Path $deps 'deps.tar'
    git -C $SolidCraftRepo archive --format=tar -o $archive $rev solidcore
    tar -xf $archive -C $deps
}
if ((Get-SourceFingerprint $source) -ne $expected) { throw 'Unexpected solidcore source bytes.' }

# Preserve argument boundaries even when the checkout path contains spaces.
$previous = $env:CARGO_ENCODED_RUSTFLAGS
try {
    $flags = @("--remap-path-prefix=$env:USERPROFILE=/builder", "--remap-path-prefix=$root=/src")
    if ($env:CARGO_HOME) { $flags += "--remap-path-prefix=$env:CARGO_HOME=/cargo" }
    if ($previous) { $flags = @($previous) + $flags }
    $env:CARGO_ENCODED_RUSTFLAGS = $flags -join [char]31
    cargo build --locked --release --manifest-path $manifest --target-dir $target
} finally {
    $env:CARGO_ENCODED_RUSTFLAGS = $previous
}
$binary = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes("$target/release/mm-step-geometry.exe"))
if ($binary.Contains($env:USERPROFILE) -or $binary.Contains($root)) { throw 'Local path in STEP module.' }
$packages = (cargo metadata --locked --format-version 1 --manifest-path $manifest | ConvertFrom-Json).packages
$notice = [Text.StringBuilder]::new()
[void]$notice.AppendLine("MachineMakerMcp STEP geometry. Built with solidcore at https://github.com/tangency-labs/solidcraft/tree/$rev/solidcore")
foreach ($file in 'NOTICE','LICENSE','ATTRIBUTION.md') {
    [void]$notice.AppendLine([IO.File]::ReadAllText((Join-Path $source $file)))
}
foreach ($package in $packages | Where-Object { $_.source } | Sort-Object name,version) {
    $directory = Split-Path -Parent $package.manifest_path
    $licenses = Get-ChildItem -LiteralPath $directory -File | Where-Object { $_.Name -match '^(LICENSE|COPYING|NOTICE|COPYRIGHT|UNLICENSE)' }
    if (!$licenses) { throw "Missing third party notice for $($package.name)" }
    [void]$notice.AppendLine("----- $($package.name) $($package.version) $($package.license) -----")
    foreach ($file in $licenses | Sort-Object Name) {
        [void]$notice.AppendLine([IO.File]::ReadAllText($file.FullName))
    }
}
[void][IO.Directory]::CreateDirectory($bundle)
[IO.File]::WriteAllText((Join-Path $bundle 'STEP-NOTICES.txt'), $notice.ToString())
Copy-Item -LiteralPath "$target/release/mm-step-geometry.exe" -Destination $bundle -Force
