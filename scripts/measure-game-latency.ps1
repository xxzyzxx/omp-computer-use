# measure-game-latency.ps1 — game-loop latency of game mode against GameTestApp, printed as Markdown tables.
# Builds the solution (incrementally), then runs the integration test GameLatencyMeasurements (trait
# Category=Latency, skipped unless this script names its output file): at GameTestApp's default window size and
# borderless full screen on the primary monitor, with the flat scene and the detailed one (--detail), drawn with
# OpenGL, plus borderless full screen through a Direct3D 11 flip-model swap chain (--dxgi): the stages of a game
# screenshot (JPEG and PNG) and its tool-call time, frame age, input to state, input to pixel, and two
# windows_game_input + screenshot loops, each in-process (with its breakdown) and over stdio: events (one key tap per
# call) and state (one key held under a 500 ms dead-man limit per call).
# Needs an interactive desktop: the game window comes to the front and keys are sent to it.
# Usage: ./scripts/measure-game-latency.ps1 [-Configuration Debug|Release]

param(
    [Parameter(Mandatory = $false)]
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$integrationTests = Join-Path $repoRoot "tests\FlaUI.Mcp.IntegrationTests\FlaUI.Mcp.IntegrationTests.csproj"

# dotnet writes failure details to stderr; under Windows PowerShell 5.1 "Stop" would make that a terminating error.
function Invoke-Dotnet {
    $ErrorActionPreference = "Continue"
    $lines = & dotnet @args 2>&1 | ForEach-Object { "$_" }
    [pscustomobject]@{ Output = @($lines); ExitCode = $LASTEXITCODE }
}

Write-Host "=== Building ($Configuration) ==="
$build = Invoke-Dotnet build (Join-Path $repoRoot "FlaUI.Mcp.sln") --nologo -c $Configuration
if ($build.ExitCode -ne 0) {
    Write-Host ($build.Output -join [Environment]::NewLine)
    Write-Host "=== Build FAILED ==="
    exit 1
}

$output = Join-Path ([IO.Path]::GetTempPath()) ("game-latency-" + [Guid]::NewGuid().ToString("N") + ".md")
$env:GAME_LATENCY_OUT = $output
try {
    Write-Host "=== Measuring (about five minutes; leave the mouse and keyboard alone) ==="
    $run = Invoke-Dotnet test $integrationTests --no-build --nologo -c $Configuration --filter "Category=Latency"
    if ($run.ExitCode -ne 0 -or -not (Test-Path $output)) {
        Write-Host ($run.Output -join [Environment]::NewLine)
        Write-Host "=== Measurement FAILED ==="
        exit 1
    }

    $cpu = (Get-CimInstance Win32_Processor | Select-Object -First 1).Name.Trim()
    $gpus = (Get-CimInstance Win32_VideoController | ForEach-Object { $_.Name }) -join ", "
    $ram = [math]::Round((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1GB)
    $os = Get-CimInstance Win32_OperatingSystem
    Write-Host ""
    Write-Host "Machine: $cpu, $ram GB RAM, $gpus; $($os.Caption) $($os.Version); .NET $((dotnet --version).Trim()) SDK, $Configuration build."
    Write-Host (Get-Content -Raw -Encoding UTF8 $output)
}
finally {
    Remove-Item Env:GAME_LATENCY_OUT -ErrorAction SilentlyContinue
    Remove-Item $output -ErrorAction SilentlyContinue
}
