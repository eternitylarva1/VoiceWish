param(
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2",
    [string]$Configuration = "Release",
    [switch]$NoInstall,
    [switch]$NoModel
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$src = Join-Path $root "src"
$id = "VoiceWish"
$modelName = "vosk-model-small-cn-0.22"

Write-Host "== build ==" -ForegroundColor Cyan
dotnet build (Join-Path $src "$id.csproj") -c $Configuration "-p:Sts2GameDir=$GameDir"
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed" }

if ($NoInstall) {
    Write-Host "NoInstall: skip install" -ForegroundColor Yellow
    return
}

$out = Join-Path $src "bin\$Configuration"
$dest = Join-Path $GameDir "mods\$id"
New-Item -ItemType Directory -Force -Path $dest | Out-Null

Write-Host "== install to $dest ==" -ForegroundColor Cyan
Get-ChildItem $out -File -Filter "*.dll" |
    ForEach-Object { Copy-Item $_.FullName (Join-Path $dest $_.Name) -Force }
Copy-Item (Join-Path $src "Manifest.json") (Join-Path $dest "$id.json") -Force

$modelsDir = Join-Path $dest "models"
New-Item -ItemType Directory -Force -Path $modelsDir | Out-Null
$modelDir = Join-Path $modelsDir $modelName

if (-not (Test-Path $modelDir)) {
    if ($NoModel) {
        Write-Host "NoModel: skip model download" -ForegroundColor Yellow
    }
    else {
        $zip = Join-Path $env:TEMP "$modelName.zip"
        if (-not (Test-Path $zip)) {
            $mirrors = @(
                "https://hf-mirror.com/guloooovoooo/vosk-model-small-cn/resolve/main/vosk-model-small-cn.zip",
                "https://alphacephei.com/vosk/models/$modelName.zip"
            )
            $ok = $false
            foreach ($url in $mirrors) {
                Write-Host "downloading ($url) ..." -ForegroundColor Cyan
                & curl.exe -L --max-time 900 --retry 2 -o $zip $url
                if ((Test-Path $zip) -and (Get-Item $zip).Length -gt 30MB) { $ok = $true; break }
                Remove-Item $zip -Force -ErrorAction SilentlyContinue
            }
            if (-not $ok) { throw "model download failed (try setting HTTP_PROXY/HTTPS_PROXY)" }
        }
        Write-Host "extracting model ..." -ForegroundColor Cyan
        Expand-Archive -Path $zip -DestinationPath $modelsDir -Force
        $alt = Join-Path $modelsDir "vosk-model-small-cn"
        if ((-not (Test-Path $modelDir)) -and (Test-Path $alt)) { Rename-Item $alt $modelName }
        if (-not (Test-Path $modelDir)) { throw "model extraction failed: $modelDir missing" }
    }
}

$wordsSrc = Join-Path $PSScriptRoot "assets\words.txt"
if (Test-Path $wordsSrc) {
    Copy-Item $wordsSrc (Join-Path $modelsDir "words.txt") -Force
    Write-Host "== words.txt installed (Vosk grammar vocabulary) ==" -ForegroundColor Cyan
}
else {
    Write-Host "assets\words.txt missing: grammar falls back to free recognition" -ForegroundColor Yellow
}
$pinyinSrc = Join-Path $PSScriptRoot "assets\pinyin.tsv"
if (Test-Path $pinyinSrc) {
    Copy-Item $pinyinSrc (Join-Path $dest "pinyin.tsv") -Force
    Write-Host "== pinyin.tsv installed (homophone matching) ==" -ForegroundColor Cyan
}
else {
    Write-Host "assets\pinyin.tsv missing: homophone matching disabled" -ForegroundColor Yellow
}
# BaseLib 的模组配置面板要求每个 mod 目录里有 mod_image.png，否则整页不显示
$iconSrc = Join-Path $PSScriptRoot "assets\mod_image.png"
if (Test-Path $iconSrc) {
    Copy-Item $iconSrc (Join-Path $dest "mod_image.png") -Force
    Write-Host "== mod_image.png installed (BaseLib config page icon) ==" -ForegroundColor Cyan
}
else {
    Write-Host "assets\mod_image.png missing: BaseLib config page may not render" -ForegroundColor Yellow
}
$cfg = Join-Path $GameDir "override.cfg"
$needInput = $true
if (Test-Path $cfg) {
    $text = [System.IO.File]::ReadAllText($cfg)
    if ($text -match "enable_input\s*=\s*true") { $needInput = $false }
}
if ($needInput) {
    Write-Host "== patch override.cfg (audio input) ==" -ForegroundColor Cyan
    if (Test-Path $cfg) {
        Copy-Item $cfg "$cfg.bak" -Force
        $text = [System.IO.File]::ReadAllText($cfg).TrimEnd()
        [System.IO.File]::WriteAllText($cfg, $text + "`r`n`r`n[audio]`r`ndriver/enable_input=true`r`n")
    }
    else {
        [System.IO.File]::WriteAllText($cfg, "[audio]`r`ndriver/enable_input=true`r`n")
    }
}

Write-Host "done." -ForegroundColor Green
Write-Host "  mod:    $dest"
Write-Host "  model:  $(if (Test-Path $modelDir) { 'ok' } else { 'MISSING (use build.ps1 again to download)' })"
Write-Host "  config: $(if (Test-Path $cfg) { $cfg } else { 'none' })"
