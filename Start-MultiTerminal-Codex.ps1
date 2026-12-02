[CmdletBinding()]
param(
    [string]$ExecutablePath,
    [string]$StateDirectory
)
$ErrorActionPreference = 'Stop'
if (-not $ExecutablePath) {
    $candidates = @(
        (Join-Path $PSScriptRoot 'MultiTerminal.Codex.exe'),
        (Join-Path $PSScriptRoot 'app\MultiTerminal.Codex.exe'),
        (Join-Path $PSScriptRoot 'bin\Release\net10.0-windows\win-x64\MultiTerminal.Codex.exe')
    )
    $ExecutablePath = $candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
}
if (-not $ExecutablePath -or -not (Test-Path -LiteralPath $ExecutablePath -PathType Leaf)) {
    throw 'MultiTerminal.Codex.exe was not found. Place this launcher beside the published app or supply -ExecutablePath.'
}
$ExecutablePath = (Resolve-Path -LiteralPath $ExecutablePath).Path
if ($StateDirectory) { $env:MULTITERMINAL_CODEX_STATE = [IO.Path]::GetFullPath($StateDirectory) }
if (Get-NetTCPConnection -LocalPort 5050 -State Listen -ErrorAction SilentlyContinue) {
    throw 'Port 5050 is in use. Close the existing MultiTerminal/test host before starting this edition.'
}
Start-Process -FilePath $ExecutablePath -WorkingDirectory (Split-Path -Parent $ExecutablePath) -WindowStyle Normal
