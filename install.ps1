param(
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\Biofactory Playtest",
    [string]$ModZipUrl = "https://github.com/MrHori/Sixth-Sense/releases/latest/download/SixthSense.zip",
    [string]$LocalZip = "",
    [string]$BepInExVersion = "5.4.23.3"
)

$ErrorActionPreference = "Stop"
$bepInExUrl = "https://github.com/BepInEx/BepInEx/releases/download/v$BepInExVersion/BepInEx_win_x64_$BepInExVersion.zip"

Write-Host "================================" -ForegroundColor Magenta
Write-Host " Sixth Sense installer" -ForegroundColor Magenta
Write-Host "================================" -ForegroundColor Magenta
Write-Host "Game folder: $GameDir"

if (-not (Test-Path -LiteralPath (Join-Path $GameDir "Biofactory.exe"))) {
    Write-Host "Biofactory.exe was not found. Pass the game folder as -GameDir." -ForegroundColor Red
    exit 1
}

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Host "Not running as administrator. If copying fails, restart PowerShell as administrator." -ForegroundColor Yellow
}

# 1. BepInEx
$bepInExCore = Join-Path $GameDir "BepInEx\core\BepInEx.dll"
if (-not (Test-Path -LiteralPath $bepInExCore)) {
    Write-Host "BepInEx not found, downloading $BepInExVersion..." -ForegroundColor Cyan
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $bepInExZip = Join-Path $env:TEMP "BepInEx_win_x64_$BepInExVersion.zip"
    Invoke-WebRequest -Uri $bepInExUrl -OutFile $bepInExZip -UseBasicParsing
    Write-Host "Extracting BepInEx..."
    Expand-Archive -LiteralPath $bepInExZip -DestinationPath $GameDir -Force
    Remove-Item $bepInExZip -Force
}
else {
    Write-Host "BepInEx already installed." -ForegroundColor Green
}

# 2. Mod package
$tempRoot = Join-Path $env:TEMP ("SixthSense_" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $tempRoot | Out-Null
try {
    $zipPath = $LocalZip
    if ([string]::IsNullOrWhiteSpace($zipPath)) {
        $zipPath = Join-Path $tempRoot "SixthSense.zip"
        Write-Host "Downloading Sixth Sense..." -ForegroundColor Cyan
        Invoke-WebRequest -Uri $ModZipUrl -OutFile $zipPath -UseBasicParsing
    }
    if (-not (Test-Path -LiteralPath $zipPath)) {
        throw "Mod archive not found: $zipPath"
    }
    Expand-Archive -LiteralPath $zipPath -DestinationPath $tempRoot -Force

    $pluginSrc = Get-ChildItem -Path $tempRoot -Recurse -Filter "SixthSense.dll" | Select-Object -First 1
    if (-not $pluginSrc) { throw "SixthSense.dll was not found in the archive." }
    $pluginsDir = Join-Path $GameDir "BepInEx\plugins"
    New-Item -ItemType Directory -Force -Path $pluginsDir | Out-Null
    Copy-Item -LiteralPath $pluginSrc.FullName -Destination (Join-Path $pluginsDir "SixthSense.dll") -Force
    Write-Host "Plugin installed." -ForegroundColor Green

    $configSrc = Get-ChildItem -Path $tempRoot -Recurse -Filter "dsh.biofactory.sixthsense.cfg" | Select-Object -First 1
    if ($configSrc) {
        $configDir = Join-Path $GameDir "BepInEx\config"
        New-Item -ItemType Directory -Force -Path $configDir | Out-Null
        $configDst = Join-Path $configDir "dsh.biofactory.sixthsense.cfg"
        if (Test-Path -LiteralPath $configDst) {
            Write-Host "Config already exists, keeping it: $configDst" -ForegroundColor Yellow
        }
        else {
            Copy-Item -LiteralPath $configSrc.FullName -Destination $configDst -Force
            Write-Host "Config installed." -ForegroundColor Green
        }
    }
}
finally {
    Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ""
Write-Host "Done. Launch Biofactory and start a new game." -ForegroundColor Magenta
Write-Host "F9 - toggle the mod, F6 - reload the config."
Write-Host "Config: $(Join-Path $GameDir 'BepInEx\config\dsh.biofactory.sixthsense.cfg')"

