<#
.SYNOPSIS
    Builds DeviceBatteryTray.exe with the .NET Framework C# compiler.

.DESCRIPTION
    The project is a single C# file with no project file, so this script wraps the
    csc.exe invocation from README.md. It locates the framework compiler itself,
    embeds app.ico into the executable and reports the produced file.

.PARAMETER OutputDirectory
    Where DeviceBatteryTray.exe is written. Defaults to the repository root.

.PARAMETER Run
    Starts the built executable afterwards.

.EXAMPLE
    .\build.ps1

.EXAMPLE
    .\build.ps1 -OutputDirectory .\bin -Run

.NOTES
    Requires Windows and .NET Framework 4.x (csc.exe ships with the framework).
#>
[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [switch]$Run
)

$ErrorActionPreference = 'Stop'

function Find-Csc {
    $candidates = @(
        (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'),
        (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'),
        (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v3.5\csc.exe'),
        (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v3.5\csc.exe')
    )
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }

    $command = Get-Command csc.exe -ErrorAction SilentlyContinue
    if ($command) { return $command.Source }

    throw 'No C# compiler found. Install .NET Framework 4.x or run this from a Developer Command Prompt.'
}

$root = $PSScriptRoot
if ([string]::IsNullOrEmpty($root)) { $root = (Get-Location).Path }
if ([string]::IsNullOrEmpty($OutputDirectory)) { $OutputDirectory = $root }

$source = Join-Path $root 'DeviceBatteryTray.cs'
$icon = Join-Path $root 'app.ico'
if (-not (Test-Path -LiteralPath $source)) { throw "Source file not found: $source" }

$csc = Find-Csc

New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$outputPath = (Resolve-Path -LiteralPath $OutputDirectory).Path
$exe = Join-Path $outputPath 'DeviceBatteryTray.exe'

if (Test-Path -LiteralPath $exe) {
    try {
        $probe = [System.IO.File]::Open($exe, [System.IO.FileMode]::Open,
            [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
        $probe.Close()
    }
    catch {
        throw "Cannot overwrite $exe because it is in use. Exit the running tray app, then retry."
    }
}

$arguments = @(
    '-nologo'
    '-target:winexe'
    '-optimize'
    ('-out:' + $exe)
    '-r:System.Windows.Forms.dll'
    '-r:System.Drawing.dll'
)
if (Test-Path -LiteralPath $icon) { $arguments += ('-win32icon:' + $icon) }
$arguments += $source

Write-Verbose "Compiler: $csc"
& $csc @arguments
if ($LASTEXITCODE -ne 0) { throw "csc.exe failed with exit code $LASTEXITCODE" }

$info = Get-Item -LiteralPath $exe
Write-Host ('Built {0} ({1:N0} bytes)' -f $info.FullName, $info.Length)

if ($Run) { Start-Process -FilePath $exe }
