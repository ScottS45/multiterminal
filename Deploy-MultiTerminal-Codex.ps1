[CmdletBinding()]
param(
    [string]$ReleaseDirectory,
    [string]$BaselineDirectory,
    [string[]]$AllowRemovedTool = @(),
    [switch]$ConversationBoard
)

$ErrorActionPreference = 'Stop'
if (-not $ReleaseDirectory) {
    $ReleaseDirectory = Join-Path $PSScriptRoot 'bin\Release\net10.0-windows\win-x64\publish'
}
$release = (Resolve-Path -LiteralPath $ReleaseDirectory).Path
$workspace = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$installation = Join-Path $workspace 'services\multiterminal-codex'
$app = Join-Path $installation 'app'
$liveIndex = Join-Path $installation 'state\roaming\multiterminal\mcp\index.js'
$sourceIndex = Join-Path $PSScriptRoot 'mcp\index.js'
$verifier = Join-Path $PSScriptRoot 'mcp\verify_deploy.py'
$runtimeName = 'MultiTerminal.Codex.runtimeconfig.json'
$requiredFiles = @(
    'MultiTerminal.Codex.exe', 'MultiTerminal.Codex.dll', 'MultiTerminal.Codex.deps.json', $runtimeName,
    'Start-MultiTerminal-Codex.ps1', 'Conversation\index.html', 'Conversation\theme.js',
    'Conversation\lead-ui.js', 'Conversation\markdown.js', 'FilePreviewPanel\file-preview.html', 'WebView2Loader.dll'
)
foreach ($file in $requiredFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $release $file) -PathType Leaf)) {
        throw "Missing publish artifact $file"
    }
}
$config = (Get-Content -LiteralPath (Join-Path $release $runtimeName) -Raw | ConvertFrom-Json).runtimeOptions
if ($config.tfm -ne 'net10.0') { throw "Unexpected application target $($config.tfm)" }
$frameworks = @($config.frameworks | Where-Object { $_ })
if ($config.framework) { $frameworks += $config.framework }
if ($frameworks.Count) {
    $dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
    $installed = & $dotnet --list-runtimes
    if ($LASTEXITCODE -ne 0) { throw 'Unable to verify installed .NET 10 runtimes.' }
    foreach ($framework in $frameworks) {
        $pattern = '^' + [regex]::Escape($framework.name) + ' (10\.\d+\.\d+) '
        $compatible = @($installed | ForEach-Object {
            if ($_ -match $pattern) { [version]$Matches[1] }
        } | Where-Object { $_ -ge [version]$framework.version })
        if (-not $compatible) { throw "Missing compatible runtime $($framework.name) $($framework.version)" }
    }
}
if ($release -eq $app -or $release.StartsWith("$app\", [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Publish to a staging directory outside the live app.'
}
if (Get-Process -Name 'MultiTerminal.Codex' -ErrorAction SilentlyContinue) {
    throw 'MultiTerminal Codex must be idle and closed during the application swap.'
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
if (-not $BaselineDirectory) {
    $BaselineDirectory = Join-Path $workspace "operations\backups\multiterminal-codex-deploy-$stamp"
    $priorApp = Join-Path $BaselineDirectory 'services\multiterminal-codex\app'
    $priorIndex = Join-Path $BaselineDirectory 'services\multiterminal-codex\state\roaming\multiterminal\mcp\index.js'
    New-Item -ItemType Directory -Path $priorApp, (Split-Path -Parent $priorIndex) -Force | Out-Null
    & robocopy $app $priorApp /E /XJ /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw 'Failed to back up the installed application.' }
    Copy-Item -LiteralPath $liveIndex -Destination $priorIndex
}
$backup = (Resolve-Path -LiteralPath $BaselineDirectory).Path
$priorApp = Join-Path $backup 'services\multiterminal-codex\app'
$priorIndex = Join-Path $backup 'services\multiterminal-codex\state\roaming\multiterminal\mcp\index.js'
foreach ($name in @('MultiTerminal.Codex.dll', 'MultiTerminal.Codex.exe', $runtimeName)) {
    if ((Get-FileHash -LiteralPath (Join-Path $priorApp $name)).Hash -ne
        (Get-FileHash -LiteralPath (Join-Path $app $name)).Hash) {
        throw "The installed application changed after the deployment baseline was saved. $name"
    }
}
if ((Get-FileHash -LiteralPath $priorIndex).Hash -ne (Get-FileHash -LiteralPath $liveIndex).Hash) {
    throw 'The MCP adapter changed after the deployment baseline was saved.'
}

# Stage a complete publish beside the live directory. Retaining old runtime DLLs would mix frameworks.
$stage = Join-Path $installation "app-staged-$stamp"
$previous = Join-Path $installation "app-previous-$stamp"
New-Item -ItemType Directory -Path $stage | Out-Null
& robocopy $release $stage /E /XJ /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw 'Failed to stage the published application.' }
foreach ($name in $requiredFiles) {
    if ((Get-FileHash -LiteralPath (Join-Path $release $name)).Hash -ne
        (Get-FileHash -LiteralPath (Join-Path $stage $name)).Hash) { throw "Staged artifact differs. $name" }
}

# Preserve installation-level settings only when present. Conversation and database state is outside this directory.
$localSettings = Join-Path $app 'appsettings.Local.json'
if (Test-Path -LiteralPath $localSettings -PathType Leaf) {
    Copy-Item -LiteralPath $localSettings -Destination $stage -Force
}

$adapterChanged = $false
$oldMoved = $false
$newMoved = $false
try {
    $inventory = & python $verifier sync $sourceIndex $liveIndex @AllowRemovedTool
    if ($LASTEXITCODE -ne 0) { throw 'MCP inventory guard refused deployment.' }
    $adapterChanged = $true
    if (Get-Process -Name 'MultiTerminal.Codex' -ErrorAction SilentlyContinue) {
        throw 'MultiTerminal Codex started during deployment.'
    }

    # Both moves remain inside the verified installation directory.
    [IO.Directory]::Move($app, $previous)
    $oldMoved = $true
    [IO.Directory]::Move($stage, $app)
    $newMoved = $true
} catch {
    if ($newMoved) { [IO.Directory]::Move($app, $stage) }
    if ($oldMoved) { [IO.Directory]::Move($previous, $app) }
    if ($adapterChanged) { Copy-Item -LiteralPath $priorIndex -Destination $liveIndex -Force }
    throw
}
[pscustomobject]@{
    backup = $backup
    previous = $previous
    inventory = ($inventory | ConvertFrom-Json)
    app = $app
    target = $config.tfm
    frameworkDependent = [bool]$frameworks.Count
}

