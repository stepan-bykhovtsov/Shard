<#
.SYNOPSIS
    Помощник запуска обучения Qwen3.5 (2B / 9B) на Google Cloud Compute из Windows PowerShell 5.1.
    По умолчанию печатает команды (безопасный режим). Передайте -Execute, чтобы выполнить их через gcloud.

.EXAMPLE
    .\ml\training\gcp_launch.ps1 -Action bundle
    .\ml\training\gcp_launch.ps1 -Action create -Preset a100 -ProjectId my-gcp-project
    .\ml\training\gcp_launch.ps1 -Action upload -ProjectId my-gcp-project
    .\ml\training\gcp_launch.ps1 -Action download -ProjectId my-gcp-project
    .\ml\training\gcp_launch.ps1 -Action delete -ProjectId my-gcp-project
#>
param(
    [ValidateSet("bundle", "create", "upload", "ssh", "download", "delete")]
    [string]$Action = "bundle",

    [ValidateSet("a100", "a100-80", "l4")]
    [string]$Preset = "a100",

    [string]$ProjectId = "<YOUR_GCP_PROJECT_ID>",
    [string]$Zone = "us-central1-a",
    [string]$VmName = "shard-train-vm",
    [string]$RemoteOutputDir = "ml/outputs/qwen35-9b",
    [string]$LocalOutputDir = "ml/outputs/gcp-download",
    [switch]$Execute
)

$ErrorActionPreference = "Stop"
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$BundlePath = Join-Path $PSScriptRoot "shard_dataset.zip"

function Invoke-OrPrint {
    param([string]$CommandText)
    Write-Host "`n> $CommandText" -ForegroundColor Cyan
    if ($Execute) {
        Invoke-Expression $CommandText
        if ($LASTEXITCODE -ne 0) {
            throw "Команда завершилась с кодом $LASTEXITCODE"
        }
    }
}

function Get-MachineSpec {
    switch ($Preset) {
        "a100"    { return @{ Machine = "a2-highgpu-1g"; Accel = "type=nvidia-tesla-a100,count=1"; DiskGB = 150 } }
        "a100-80" { return @{ Machine = "a2-ultragpu-1g"; Accel = "type=nvidia-a100-80gb,count=1"; DiskGB = 200 } }
        "l4"      { return @{ Machine = "g2-standard-8"; Accel = "type=nvidia-l4,count=1"; DiskGB = 120 } }
    }
}

switch ($Action) {
    "bundle" {
        $Items = @(
            (Join-Path $RepoRoot "ml\configs"),
            (Join-Path $RepoRoot "ml\src"),
            (Join-Path $RepoRoot "ml\training\train.py"),
            (Join-Path $RepoRoot "ml\training\export.py"),
            (Join-Path $RepoRoot "ml\training\requirements-gpu.txt"),
            (Join-Path $RepoRoot "ml\training\Modelfile.template"),
            (Join-Path $RepoRoot "ml\training\gcp_setup.sh"),
            (Join-Path $RepoRoot "ml\data\splits"),
            (Join-Path $RepoRoot "ml\data\cpt"),
            (Join-Path $RepoRoot "ml\data\reports")
        )
        foreach ($item in $Items) {
            if (-not (Test-Path $item)) {
                throw "Не найден файл/каталог: $item. Сначала запустите .\ml\build_dataset.ps1"
            }
        }
        $StageDir = Join-Path $env:TEMP ("shard-train-bundle-" + [guid]::NewGuid().ToString("N"))
        New-Item -ItemType Directory -Path $StageDir | Out-Null
        try {
            foreach ($src in $Items) {
                $rel = $src.Substring($RepoRoot.Length).TrimStart('\', '/')
                $dst = Join-Path $StageDir $rel
                $dstParent = Split-Path $dst -Parent
                New-Item -ItemType Directory -Path $dstParent -Force | Out-Null
                Copy-Item -Path $src -Destination $dst -Recurse -Force
            }
            if (Test-Path $BundlePath) { Remove-Item $BundlePath -Force }
            $PythonExe = Join-Path $RepoRoot "ml\.venv\Scripts\python.exe"
            if (-not (Test-Path $PythonExe)) { $PythonExe = "python" }
            # Используем Python zipfile вместо PowerShell 5.1 Compress-Archive, потому что
            # Compress-Archive пишет разделители '\', которые на Linux распаковываются как часть имени файла.
            $ZipScript = @"
import pathlib, sys, zipfile
stage = pathlib.Path(sys.argv[1])
out_zip = pathlib.Path(sys.argv[2])
with zipfile.ZipFile(out_zip, 'w', compression=zipfile.ZIP_DEFLATED) as zf:
    for path in sorted(stage.rglob('*')):
        if not path.is_file():
            continue
        if '__pycache__' in path.parts or path.suffix == '.pyc':
            continue
        arcname = path.relative_to(stage).as_posix()
        zf.write(path, arcname)
"@
            $ZipScript | & $PythonExe - $StageDir $BundlePath
            if ($LASTEXITCODE -ne 0) {
                throw "Не удалось создать ZIP-архив (код $LASTEXITCODE)"
            }
            $SizeMb = [math]::Round((Get-Item $BundlePath).Length / 1MB, 2)
            Write-Host "Архив создан (POSIX '/'-пути): $BundlePath ($SizeMb MB)" -ForegroundColor Green
        }
        finally {
            Remove-Item -Path $StageDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    "create" {
        $spec = Get-MachineSpec
        $cmd = "gcloud compute instances create $VmName " +
               "--project=$ProjectId --zone=$Zone " +
               "--machine-type=$($spec.Machine) " +
               "--accelerator=$($spec.Accel) " +
               "--maintenance-policy=TERMINATE --restart-on-failure " +
               "--boot-disk-size=$($spec.DiskGB)GB --boot-disk-type=pd-ssd " +
               "--image-family=pytorch-latest-gpu --image-project=deeplearning-platform-release " +
               "--metadata=install-nvidia-driver=True"
        Invoke-OrPrint $cmd
        Write-Host "`nВАЖНО: не забудьте удалить VM после скачивания результатов (-Action delete), чтобы не платить за простой GPU." -ForegroundColor Yellow
    }

    "upload" {
        if (-not (Test-Path $BundlePath)) {
            throw "Архив $BundlePath не найден. Сначала выполните: .\ml\training\gcp_launch.ps1 -Action bundle"
        }
        Invoke-OrPrint "gcloud compute scp `"$BundlePath`" ${VmName}:~/shard_dataset.zip --project=$ProjectId --zone=$Zone"
        Invoke-OrPrint "gcloud compute ssh $VmName --project=$ProjectId --zone=$Zone --command `"mkdir -p ~/shard && python3 -m zipfile -e ~/shard_dataset.zip ~/shard && bash ~/shard/ml/training/gcp_setup.sh`""
    }

    "ssh" {
        Invoke-OrPrint "gcloud compute ssh $VmName --project=$ProjectId --zone=$Zone"
    }

    "download" {
        New-Item -ItemType Directory -Path $LocalOutputDir -Force | Out-Null
        Invoke-OrPrint "gcloud compute scp --recurse ${VmName}:~/shard/${RemoteOutputDir} `"$LocalOutputDir`" --project=$ProjectId --zone=$Zone"
    }

    "delete" {
        Invoke-OrPrint "gcloud compute instances delete $VmName --project=$ProjectId --zone=$Zone --quiet"
    }
}
