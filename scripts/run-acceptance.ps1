# run-acceptance.ps1 — build the solution, run unit tests, then integration tests milestone by milestone.
# Milestones: M1 (Calculator), M2 (Notepad, Settings), M3 (DPI), M4 (Marks), M5 (Explorer batch), M6 (Safety),
# M7 (Injector: signed input, pointer speed, Unicode typing, freshness gate, kill chord),
# M8 (Settle: windows_wait stable speed, screen change reports, x,y hit element, keyboard risky gate),
# M9 (Game mode against GameTestApp: status, scan-code keys, raw mouse motion, clicks, wheel, text, held keys,
# client-area capture and its frame strip, game_exited, the watchdog after a kill, change-driven waits,
# mouse_to bound to its frame, the state interface and its dead-man limit),
# M10 (the game driver executable with a scripted engine against GameTestApp).
# Usage: ./scripts/run-acceptance.ps1 [-Milestone M3] [-ContinueOnFailure]
# Without -ContinueOnFailure the run stops at the first failing milestone; with it every milestone runs, a
# per-milestone summary is printed and the exit code is non-zero when any of them failed.

param(
    [Parameter(Mandatory = $false)]
    [ValidateSet("M1", "M2", "M3", "M4", "M5", "M6", "M7", "M8", "M9", "M10")]
    [string]$Milestone = "",

    [Parameter(Mandatory = $false)]
    [switch]$ContinueOnFailure
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$unitTests = Join-Path $repoRoot "tests\FlaUI.Mcp.Tests"
$integrationTests = Join-Path $repoRoot "tests\FlaUI.Mcp.IntegrationTests"

# Runs dotnet with stderr merged into the output. Windows PowerShell 5.1 turns every stderr line of a native
# command redirected with 2>&1 into an error record, which "Stop" makes a terminating error: dotnet test writes
# its failure details to stderr, so the first failing milestone used to end the whole script before its output
# was printed, -ContinueOnFailure or not. Inside this function the preference is "Continue" and the records are
# turned back into plain lines.
function Invoke-Dotnet {
    $ErrorActionPreference = "Continue"
    $lines = & dotnet @args 2>&1 | ForEach-Object { "$_" }
    [pscustomobject]@{ Output = @($lines); ExitCode = $LASTEXITCODE }
}

function Write-Milestone($name, $passed, $output) {
    $tag = if ($passed) { "PASS" } else { "FAIL" }
    Write-Host "[$name] $tag"
    Write-Host ($output -join [Environment]::NewLine)
}

# The vstest summary line, e.g. "Passed!  - Failed:     0, Passed:     2, Skipped:     0, Total:     2, ...".
function Get-TestCounts($output) {
    $pattern = "Failed:\s+\d+, Passed:\s+\d+, Skipped:\s+\d+, Total:\s+\d+"
    $line = $output | Where-Object { $_ -match $pattern } | Select-Object -Last 1
    if ($line -and $line -match $pattern) { return ($Matches[0] -replace "\s+", " ") }
    return "no test summary"
}

# 1. Build the solution.
Write-Host "=== Building solution ==="
$build = Invoke-Dotnet build (Join-Path $repoRoot "FlaUI.Mcp.sln") --nologo
if ($build.ExitCode -ne 0) {
    Write-Host "=== Build FAILED ==="
    Write-Host ($build.Output -join [Environment]::NewLine)
    exit 1
}
Write-Host "=== Build OK ==="

# 2. Run unit tests.
Write-Host "=== Running unit tests ==="
$unit = Invoke-Dotnet test $unitTests --no-build --nologo
if ($unit.ExitCode -ne 0) {
    Write-Host "=== Unit tests FAILED ==="
    Write-Host ($unit.Output -join [Environment]::NewLine)
    exit 1
}
Write-Host "=== Unit tests OK ==="
Write-Host ($unit.Output -join [Environment]::NewLine)
$driverUnit = Invoke-Dotnet test (Join-Path $repoRoot "tests\FlaUI.Mcp.Game.Tests") --no-build --nologo
if ($driverUnit.ExitCode -ne 0) {
    Write-Host "=== Game driver unit tests FAILED ==="
    Write-Host ($driverUnit.Output -join [Environment]::NewLine)
    exit 1
}
Write-Host "=== Game driver unit tests OK ==="
Write-Host ($driverUnit.Output -join [Environment]::NewLine)

# 3. Integration tests.
$integrationTestsCsproj = Join-Path $integrationTests "FlaUI.Mcp.IntegrationTests.csproj"
$milestones = if ($Milestone) { @($Milestone) } else { @("M1", "M2", "M3", "M4", "M5", "M6", "M7", "M8", "M9", "M10") }
$summary = @()
foreach ($name in $milestones) {
    $run = Invoke-Dotnet test $integrationTestsCsproj --no-build --nologo --filter "FullyQualifiedName~${name}_"
    $passed = $run.ExitCode -eq 0
    Write-Milestone $name $passed $run.Output
    $summary += [pscustomobject]@{ Milestone = $name; Result = $(if ($passed) { "PASS" } else { "FAIL" }); Tests = (Get-TestCounts $run.Output) }
    if (-not $passed -and -not $ContinueOnFailure) {
        Write-Host "=== Stopping at the first failure ==="
        exit 1
    }
}

Write-Host "=== Milestone summary ==="
foreach ($row in $summary) {
    Write-Host ("{0}  {1}  {2}" -f $row.Milestone, $row.Result, $row.Tests)
}
if ($summary | Where-Object { $_.Result -eq "FAIL" }) {
    Write-Host "=== Integration tests FAILED ==="
    exit 1
}
Write-Host "=== Integration tests OK ==="
