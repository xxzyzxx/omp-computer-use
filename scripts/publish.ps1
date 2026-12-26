# Publishes the Windows computer-use MCP server and the game driver, each as a self-contained folder:
# publish/<rid> (FlaUI.Mcp.exe) and publish/<rid>-game (FlaUI.Mcp.Game.exe). Two folders, so a running server
# never locks the driver's files and the other way round.
# Usage: ./scripts/publish.ps1 [-Arm64] [-Configuration Release] [-Only server|game]
[CmdletBinding()]
param(
    # Publish for win-arm64 instead of win-x64.
    [switch]$Arm64,
    [string]$Configuration = "Release",
    # Publish only one of the two.
    [ValidateSet("", "server", "game")]
    [string]$Only = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$rid = if ($Arm64) { "win-arm64" } else { "win-x64" }
$targets = @(
    @{ Name = "server"; Project = "src/FlaUI.Mcp/FlaUI.Mcp.csproj"; Output = "publish/$rid"; Exe = "FlaUI.Mcp.exe" },
    @{ Name = "game"; Project = "src/FlaUI.Mcp.Game/FlaUI.Mcp.Game.csproj"; Output = "publish/$rid-game"; Exe = "FlaUI.Mcp.Game.exe" }
)
foreach ($target in $targets) {
    if ($Only -and $Only -ne $target.Name) { continue }
    $output = Join-Path $repoRoot $target.Output
    dotnet publish (Join-Path $repoRoot $target.Project) `
        -c $Configuration `
        -r $rid `
        --self-contained true `
        -p:PublishSingleFile=false `
        -o $output
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Write-Host "Published $rid $($target.Name):"
    Write-Host (Join-Path $output $target.Exe)
}
