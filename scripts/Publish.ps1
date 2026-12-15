# Requires PowerShell 7 and the .NET 10 SDK. The optional distribution key is recoverable from the binary.
[CmdletBinding()]
param(
    [switch]$IncludeCurseForge,
    [string]$OutputDirectory = 'artifacts'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$stage = Join-Path $root ('.check/publish-' + [guid]::NewGuid().ToString('N'))
$destination = Join-Path ([IO.Path]::GetFullPath($OutputDirectory, $root)) 'FSM3.10.exe'
# Never let a keyed build supply intermediate files to a later public publish.
$build = Join-Path $stage 'build'
$resource = Join-Path $stage 'distribution.bin'
$arguments = @('publish', (Join-Path $root 'src/FSM3.App/FSM3.App.csproj'), '-c', 'Release', '-r', 'win-x64',
    '--self-contained', 'true', '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=false',
    '-p:EnableCompressionInSingleFile=true', '-p:DebugType=None', '-p:UseSharedCompilation=false',
    '--artifacts-path', $build, '-m:1', '-o', (Join-Path $stage 'out'))
[void][IO.Directory]::CreateDirectory($stage)
try {
    if ($IncludeCurseForge) {
        $key = $env:FSM3_CURSEFORGE_KEY
        if ([string]::IsNullOrWhiteSpace($key)) {
            $path = Join-Path $env:APPDATA '.fsm/FSM3/accounts.dat'
            if (![IO.File]::Exists($path)) { throw 'No local distribution key available.' }
            $raw = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($path), $null,
                [Security.Cryptography.DataProtectionScope]::CurrentUser)
            try { $key = ([Text.Encoding]::UTF8.GetString($raw) | ConvertFrom-Json).CurseKey }
            finally { [Array]::Clear($raw, 0, $raw.Length) }
        }
        if ([string]::IsNullOrWhiteSpace($key) -or $key -match '[\r\n]') { throw 'Invalid distribution key.' }
        [IO.File]::WriteAllText($resource, $key.Trim())
        $key = $null
        $arguments += "-p:FSMDistributionResource=$resource"
    }
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw "Publish failed ($LASTEXITCODE)." }
    $binaries = @(Get-ChildItem -LiteralPath (Join-Path $build 'bin') -Filter 'FSM3.10.dll' -File -Recurse)
    if ($binaries.Count -ne 1) { throw 'Expected one launcher assembly in the private build directory.' }
    $assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($binaries[0].FullName))
    $names = $assembly.GetManifestResourceNames()
    if (($names -contains 'FSM3.Distribution') -ne $IncludeCurseForge.IsPresent) {
        throw 'The distribution resource does not match the requested build.'
    }
    if (@($names | Where-Object { $_ -like 'FSM3.Desktop.*' }).Count -ne 5 -or $names -notcontains 'FSM3.LICENSE') {
        throw 'The single-file runtime or license resources are incomplete.'
    }
    $out = @(Get-ChildItem -LiteralPath (Join-Path $stage 'out') -Force)
    $unexpected = @($out | Where-Object {
        $_.Name -ne 'FSM3.10.exe' -and $names -notcontains ('FSM3.Desktop.' + $_.Name)
    })
    if ($unexpected.Count -gt 0) { throw "Unexpected standalone runtime dependency: $($unexpected.Name -join ', ')." }
    if (-not [IO.File]::Exists((Join-Path $stage 'out/FSM3.10.exe'))) { throw 'Published executable was not found.' }
    Write-Host "Verified launcher resources. Embedded personal key: $($IncludeCurseForge.IsPresent)"
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $destination))
    [IO.File]::Move((Join-Path $stage 'out/FSM3.10.exe'), $destination, $true)
    Get-FileHash -LiteralPath $destination -Algorithm SHA256
} finally {
    if ([IO.File]::Exists($resource)) { [IO.File]::Delete($resource) }
    $check = [IO.Path]::GetFullPath((Join-Path $root '.check'))
    if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($stage)) -eq $check -and
        [IO.Path]::GetFileName($stage) -match '^publish-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}
