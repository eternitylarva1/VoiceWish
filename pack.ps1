param(
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2",
    [string]$Configuration = "Release",
    [string]$ModelSource = "",
    [switch]$NoBuild,
    [switch]$NoZip
)

# 打「解压即用」包：dist\VoiceWish-<版本>.zip，zip 里只有一层 VoiceWish\。
# 装的时候把 VoiceWish 整个文件夹丢进 mods\ 就完事。
#
#   .\pack.ps1                    # 编译 + 打包
#   .\pack.ps1 -NoBuild           # 用现有 bin\Release 打包
#   .\pack.ps1 -ModelSource D:\models\vosk-model-small-cn-0.22

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$src = Join-Path $root "src"
$id = "VoiceWish"
$modelName = "vosk-model-small-cn-0.22"

$manifestPath = Join-Path $src "Manifest.json"
$manifest = Get-Content $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$version = $manifest.version
if (-not $version) { throw "Manifest.json 里没有 version" }

if (-not $NoBuild) {
    Write-Host "== build ==" -ForegroundColor Cyan
    dotnet build (Join-Path $src "$id.csproj") -c $Configuration "-p:Sts2GameDir=$GameDir"
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed" }
}

$out = Join-Path $src "bin\$Configuration"
if (-not (Test-Path (Join-Path $out "$id.dll"))) { throw "找不到 $out\$id.dll，先编译" }

# 模型从哪来：显式指定 > 游戏里已装的那份 > 仓库里的 models\
if (-not $ModelSource) {
    $candidates = @(
        (Join-Path $GameDir "mods\$id\models\$modelName"),
        (Join-Path $root "models\$modelName")
    )
    $ModelSource = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $ModelSource -or -not (Test-Path $ModelSource)) {
    throw "找不到模型目录 $modelName，用 -ModelSource 指定一份"
}

$stage = Join-Path $root "build\pack\$id"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stage | Out-Null

Write-Host "== stage ==" -ForegroundColor Cyan

# 托管 dll + 原生库（libvosk 等）
Get-ChildItem $out -File -Filter "*.dll" |
    Where-Object { $_.Name -notlike "*.pending.dll" } |
    ForEach-Object { Copy-Item $_.FullName (Join-Path $stage $_.Name) -Force }

Copy-Item $manifestPath (Join-Path $stage "$id.json") -Force

# 词表与同音字表
foreach ($asset in @("words.txt", "pinyin.tsv")) {
    $from = Join-Path $root "assets\$asset"
    if (Test-Path $from) {
        $to = if ($asset -eq "words.txt") { Join-Path $stage "models\words.txt" } else { Join-Path $stage $asset }
        New-Item -ItemType Directory -Force -Path (Split-Path $to) | Out-Null
        Copy-Item $from $to -Force
    }
}

# 许可、第三方声明、安装说明
foreach ($doc in @("LICENSE", "THIRD-PARTY.md")) {
    $from = Join-Path $root $doc
    if (Test-Path $from) { Copy-Item $from (Join-Path $stage $doc) -Force }
}
$readme = Join-Path $root "assets\安装说明.txt"
if (Test-Path $readme) { Copy-Item $readme (Join-Path $stage "安装说明.txt") -Force }

# 模型
Write-Host "  model: $ModelSource" -ForegroundColor DarkGray
$modelDest = Join-Path $stage "models\$modelName"
New-Item -ItemType Directory -Force -Path $modelDest | Out-Null
Copy-Item (Join-Path $ModelSource "*") $modelDest -Recurse -Force

$files = Get-ChildItem $stage -Recurse -File
$bytes = ($files | Measure-Object Length -Sum).Sum
Write-Host ("  {0} 个文件，{1:N1} MB" -f $files.Count, ($bytes / 1MB)) -ForegroundColor DarkGray

if ($NoZip) {
    Write-Host "NoZip: 暂存目录在 $stage" -ForegroundColor Yellow
    return
}

$dist = Join-Path $root "dist"
New-Item -ItemType Directory -Force -Path $dist | Out-Null

# Compress-Archive 会把 $stage 自己塞进去，所以从 build\pack 这一层压
$packRoot = Split-Path $stage
$zipVersioned = Join-Path $dist "$id-$version.zip"
$zipLatest = Join-Path $dist "$id.zip"
foreach ($z in @($zipVersioned, $zipLatest)) {
    if (Test-Path $z) { Remove-Item $z -Force }
    Compress-Archive -Path $stage -DestinationPath $z -CompressionLevel Optimal
}

Write-Host "== zip ==" -ForegroundColor Cyan
foreach ($z in @($zipVersioned, $zipLatest)) {
    $item = Get-Item $z
    $hash = (Get-FileHash $z -Algorithm SHA256).Hash
    Write-Host ("  {0}  {1:N1} MB" -f $item.Name, ($item.Length / 1MB)) -ForegroundColor Green
    Write-Host ("    SHA256 {0}" -f $hash) -ForegroundColor DarkGray
}

Write-Host "done. 版本 $version" -ForegroundColor Green
