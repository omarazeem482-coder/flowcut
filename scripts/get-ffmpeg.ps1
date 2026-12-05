<#
.SYNOPSIS
  Downloads FFmpeg (ffmpeg.exe + ffprobe.exe) into src\FlowCut.App\ffmpeg so it is bundled with FlowCut.

.DESCRIPTION
  x64: gyan.dev "full" release build (includes NVENC, AMF, Quick Sync, x264, x265, SVT-AV1).
  ARM64: BtbN winarm64 GPL build.
  Run from any folder:  powershell -ExecutionPolicy Bypass -File scripts\get-ffmpeg.ps1
#>
param(
    [string]$Url
)
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"   # makes Invoke-WebRequest much faster

$arm = $env:PROCESSOR_ARCHITECTURE -eq "ARM64"
if (-not $Url) {
    $Url = if ($arm) { "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-winarm64-gpl.zip" }
           else      { "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-full.zip" }
}

$dest = Join-Path $PSScriptRoot "..\src\FlowCut.App\ffmpeg" | Resolve-Path
$tmp = Join-Path $env:TEMP ("flowcut-ffmpeg-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
    $zip = Join-Path $tmp "ffmpeg.zip"
    Write-Host "Downloading $Url ..."
    Invoke-WebRequest -Uri $Url -OutFile $zip -UseBasicParsing
    Write-Host "Extracting ..."
    Expand-Archive -Path $zip -DestinationPath $tmp -Force
    foreach ($exe in "ffmpeg.exe", "ffprobe.exe") {
        $found = Get-ChildItem -Path $tmp -Recurse -Filter $exe | Select-Object -First 1
        if (-not $found) { throw "$exe not found in the archive" }
        Copy-Item $found.FullName -Destination $dest -Force
    }
    & (Join-Path $dest "ffmpeg.exe") -hide_banner -version | Select-Object -First 1
    Write-Host "FFmpeg is ready in $dest" -ForegroundColor Green
}
finally {
    Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}
