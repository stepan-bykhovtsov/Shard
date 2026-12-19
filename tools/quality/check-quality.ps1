param(
    [switch]$SkipTests,
    [switch]$SkipDry,
    [switch]$SkipCrap,
    [double]$CrapThreshold = 10.0,
    [switch]$FailOnCrap,
    [double]$DryThreshold = 3.0,
    [int]$Top = 20,
    [string]$JacocoPath = "Shard.IntelliJ/build/reports/jacoco/test/jacocoTestReport.xml"
)

$ErrorActionPreference = "Stop"
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
Push-Location $RepoRoot

try {
    $overallExit = 0

    if (-not $SkipDry) {
        Write-Host "=== [1/2] DRY Check (jscpd) ===" -ForegroundColor Cyan
        & npx.cmd jscpd --threshold $DryThreshold
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "jscpd failed with exit code $LASTEXITCODE"
            $overallExit = $LASTEXITCODE
        }
    }

    if (-not $SkipCrap) {
        Write-Host ""
        Write-Host "=== [2/2] CRAP Check (Coverlet OpenCover + JaCoCo) ===" -ForegroundColor Cyan
        $coverletDir = Join-Path $RepoRoot "TestResults\coverlet"

        if (-not $SkipTests) {
            if (Test-Path $coverletDir) {
                Remove-Item -Recurse -Force $coverletDir
            }
            & dotnet test --verbosity minimal --collect:"XPlat Code Coverage" --settings Shard.Tests/coverlet.runsettings --results-directory TestResults/coverlet
            if ($LASTEXITCODE -ne 0) {
                throw "dotnet test failed with exit code $LASTEXITCODE"
            }
        }

        $opencoverXml = Get-ChildItem -Path $coverletDir -Recurse -Filter "coverage.opencover.xml" -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTimeUtc -Descending |
            Select-Object -First 1

        $crapArgs = @(
            (Join-Path $PSScriptRoot "crap_report.py"),
            "--top", $Top,
            "--threshold", $CrapThreshold
        )

        if ($null -ne $opencoverXml) {
            $crapArgs += @("--opencover", $opencoverXml.FullName)
        }

        if (Test-Path $JacocoPath) {
            $crapArgs += @("--jacoco", $JacocoPath)
        }

        if ($FailOnCrap) {
            $crapArgs += "--fail-on-threshold"
        }

        & python @crapArgs
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "crap_report.py exited with code $LASTEXITCODE"
            if ($overallExit -eq 0) {
                $overallExit = $LASTEXITCODE
            }
        }
    }

    exit $overallExit
}
finally {
    Pop-Location
}
