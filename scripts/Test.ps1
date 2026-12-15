#requires -Version 7.0
[CmdletBinding()]
param(
    [switch]$Visual,
    [switch]$LiveIcons,
    [switch]$Published,
    [switch]$Catalog,
    [switch]$ImportedJava,
    [switch]$NoRestore,
    [string]$Executable = 'artifacts/FSM3.10.exe'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
function Invoke-DotNetCheck {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed with exit code $LASTEXITCODE." }
}

Push-Location -LiteralPath $root
try {
    $build = @('build', 'FSM3.sln', '-c', 'Release', '-m:1', '-p:UseSharedCompilation=false')
    if ($NoRestore) { $build += '--no-restore' }
    Invoke-DotNetCheck @build
    Invoke-DotNetCheck tests/FSM3.Tests/bin/Release/net10.0/FSM3.Tests.dll
    if ($Visual -or $LiveIcons) {
        $ui = 'tests/FSM3.VisualTests/bin/Release/net10.0-windows10.0.17763.0/FSM3.VisualTests.dll'
        Invoke-DotNetCheck $ui --interaction
        if ($LiveIcons) { Invoke-DotNetCheck $ui --live-icons }
        else { Invoke-DotNetCheck $ui }
    }
    if ($Published -or $Catalog -or $ImportedJava) {
        $exe = [IO.Path]::GetFullPath($Executable, $root)
        if (-not [IO.File]::Exists($exe)) { throw "No published EXE at $exe. Run scripts/Publish.ps1 first." }
        $test = 'tests/FSM3.PublishedTests/bin/Release/net10.0-windows/FSM3.PublishedTests.dll'
        Invoke-DotNetCheck $test $exe --repair-runtime
        Invoke-DotNetCheck $test $exe --read-only --block-runtime-cache
        Invoke-DotNetCheck $test $exe --session-only --warning
        if ($Catalog) { Invoke-DotNetCheck $test $exe --read-only --catalog }
        if ($ImportedJava) { Invoke-DotNetCheck $test $exe --import-java }
    }
} finally {
    Pop-Location
}
