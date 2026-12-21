param(
    [ValidateSet("build", "audit", "stats")]
    [string]$Mode = "build",
    [string[]]$Versions = @(),
    [ValidateSet("", "auto", "hf", "heuristic")]
    [string]$Tokenizer = "",
    [string]$Config = "",
    [string]$OutputDir = "",
    [switch]$RunTests
)

$ErrorActionPreference = "Stop"

$MlRoot = $PSScriptRoot
$RepoRoot = (Resolve-Path (Join-Path $MlRoot "..")).Path
$ScriptPath = Join-Path $MlRoot "build_dataset.py"
$VenvPython = Join-Path $MlRoot ".venv\Scripts\python.exe"
$PythonExe = if (Test-Path $VenvPython) { $VenvPython } else { "python" }

if ([string]::IsNullOrWhiteSpace($Config)) {
    $Config = Join-Path $MlRoot "configs\dataset.toml"
}

if ($RunTests) {
    Write-Host "Running Shard ML unit and integration tests ($PythonExe)..." -ForegroundColor Cyan
    $env:PYTHONPATH = Join-Path $MlRoot "src"
    & $PythonExe -m unittest discover -s (Join-Path $MlRoot "tests") -v
    $testExit = $LASTEXITCODE
    Remove-Item Env:PYTHONPATH -ErrorAction SilentlyContinue
    if ($testExit -ne 0) {
        exit $testExit
    }
}

$pyArgs = @($ScriptPath, $Mode, "--repo-root", $RepoRoot, "--config", $Config)
if (-not [string]::IsNullOrWhiteSpace($OutputDir)) {
    $pyArgs += @("--output-dir", $OutputDir)
}
if (-not [string]::IsNullOrWhiteSpace($Tokenizer)) {
    $pyArgs += @("--tokenizer", $Tokenizer)
}
if ($Versions.Count -gt 0) {
    $pyArgs += "--versions"
    $pyArgs += $Versions
}

& $PythonExe @pyArgs
exit $LASTEXITCODE
