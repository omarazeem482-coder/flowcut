<#
.SYNOPSIS
  Downloads yt-dlp (link downloader) and whisper.cpp (speech-to-text) into src\FlowCut.App\tools,
  so they ship inside the installer instead of downloading on first use.
  Windows on ARM runs the x64 builds through Windows' built-in emulation when no ARM64 build exists.
#>
param([string]$Arch = "x64")
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$dest = Join-Path $PSScriptRoot "..\src\FlowCut.App\tools"
New-Item -ItemType Directory -Force -Path $dest | Out-Null
$headers = @{ "User-Agent" = "FlowCut-build" }
if ($env:GITHUB_TOKEN) { $headers["Authorization"] = "Bearer $env:GITHUB_TOKEN" }

function Latest($repo) { Invoke-RestMethod -Headers $headers "https://api.github.com/repos/$repo/releases/latest" }

# yt-dlp
try {
    $rel = Latest "yt-dlp/yt-dlp"
    $asset = $null
    if ($Arch -eq "ARM64") { $asset = $rel.assets | Where-Object { $_.name -match '^yt-dlp.*arm64.*\.exe$' } | Select-Object -First 1 }
    if (-not $asset) { $asset = $rel.assets | Where-Object { $_.name -eq "yt-dlp.exe" } | Select-Object -First 1 }
    Invoke-WebRequest $asset.browser_download_url -OutFile (Join-Path $dest "yt-dlp.exe")
    Write-Host "yt-dlp $($rel.tag_name) ($($asset.name))"
} catch { Write-Warning "yt-dlp not bundled: $_ (FlowCut will download it on first use)" }

# whisper.cpp command-line tool. Its Windows builds are published as pre-releases, which
# "releases/latest" skips, so search the recent releases for the newest one that has the zip.
try {
    $rels = Invoke-RestMethod -Headers $headers "https://api.github.com/repos/ggml-org/whisper.cpp/releases?per_page=20"
    $asset = $null; $rel = $null
    foreach ($r in $rels) {
        $a = $null
        if ($Arch -eq "ARM64") { $a = $r.assets | Where-Object { $_.name -match 'whisper-bin-arm64\.zip$' } | Select-Object -First 1 }
        if (-not $a) { $a = $r.assets | Where-Object { $_.name -eq "whisper-bin-x64.zip" } | Select-Object -First 1 }
        if ($a) { $asset = $a; $rel = $r; break }
    }
    if (-not $asset) { throw "no release has whisper-bin-x64.zip" }
    $tmp = Join-Path $env:TEMP ("whisper-" + [guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $tmp | Out-Null
    Invoke-WebRequest $asset.browser_download_url -OutFile "$tmp\w.zip"
    Expand-Archive "$tmp\w.zip" -DestinationPath "$tmp\x"
    Get-ChildItem "$tmp\x" -Recurse -File | Where-Object { $_.Extension -in ".exe", ".dll" } | ForEach-Object { Copy-Item $_.FullName $dest -Force }
    Remove-Item $tmp -Recurse -Force
    if (-not (Test-Path (Join-Path $dest "whisper-cli.exe"))) { throw "whisper-cli.exe missing from $($asset.name)" }
    Write-Host "whisper.cpp $($rel.tag_name) ($($asset.name))"
} catch { Write-Warning "whisper not bundled: $_ (FlowCut will download it on first use)" }

Get-ChildItem $dest | Format-Table Name, Length
