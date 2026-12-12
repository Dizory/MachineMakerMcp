#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$name = "Dizory-MachineMakerMcp-Releases-v1"
$public = Join-Path $PSScriptRoot '../src/Launcher/release.spki'
if (Test-Path -LiteralPath $public) { throw 'A release trust anchor already exists.' }
if ([Security.Cryptography.CngKey]::Exists($name)) {
    $key = [Security.Cryptography.CngKey]::Open($name)
} else {
    $settings = [Security.Cryptography.CngKeyCreationParameters]::new()
    $settings.ExportPolicy = [Security.Cryptography.CngExportPolicies]::None
    $settings.KeyUsage = [Security.Cryptography.CngKeyUsages]::Signing
    $settings.Parameters.Add([Security.Cryptography.CngProperty]::new('Length', [BitConverter]::GetBytes(3072), 0))
    $key = [Security.Cryptography.CngKey]::Create([Security.Cryptography.CngAlgorithm]::Rsa,$name,$settings)
}
$rsa = [Security.Cryptography.RSACng]::new($key)
try {
    [IO.File]::WriteAllText($public,[Convert]::ToBase64String($rsa.ExportSubjectPublicKeyInfo()))
    Write-Output "Windows CNG, RSA $($rsa.KeySize), export policy $($key.ExportPolicy)"
} finally {
    $rsa.Dispose()
    $key.Dispose()
}
