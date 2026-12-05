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
# Tried in order until one works (download sites move files now and then).
$urls = if ($Url) { @($Url) }
        elseif ($arm) { @("https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-winarm64-gpl.zip") }
        else { @(
            "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip",
            "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip",
            "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-full.zip") }

$dest = Join-Path $PSScriptRoot "..\src\FlowCut.App\ffmpeg" | Resolve-Path
$tmp = Join-Path $env:TEMP ("flowcut-ffmpeg-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
    $zip = Join-Path $tmp "ffmpeg.zip"
    $ok = $false
    foreach ($u in $urls) {
        try {
            Write-Host "Downloading $u ..."
            Invoke-WebRequest -Uri $u -OutFile $zip -UseBasicParsing
            $ok = $true; break
        } catch { Write-Warning "Download failed: $($_.Exception.Message.Split([Environment]::NewLine)[0])" }
    }
    if (-not $ok) { throw "Couldn't download FFmpeg from any source. Put ffmpeg.exe and ffprobe.exe in $dest yourself." }
    Write-Host "Extracting ..."
    Expand-Archive -Path $zip -DestinationPath $tmp -Force
    foreach ($exe in "ffmpeg.exe", "ffprobe.exe") {
        $found = Get-ChildItem -Path $tmp -Recurse -Filter $exe | Select-Object -First 1
        if (-not $found) { throw "$exe not found in the archive" }
        Copy-Item $found.FullName -Destination $dest -Force
    }
    # Show the version (skipped when the build is for another CPU, e.g. ARM64 on an x64 machine).
    try { & (Join-Path $dest "ffmpeg.exe") -hide_banner -version | Select-Object -First 1 } catch { Write-Host "ffmpeg.exe copied (not runnable on this CPU)." }
    Write-Host "FFmpeg is ready in $dest" -ForegroundColor Green
}
finally {
    Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}
