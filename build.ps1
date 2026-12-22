<#
  Builds G14 Pilot and (if Inno Setup is installed) the installer.
    .\build.ps1                 -> publish\G14Pilot.exe + dist\G14Pilot-Setup.exe
    .\build.ps1 -SkipInstaller  -> just publish\G14Pilot.exe
  Needs: .NET 8 SDK or newer (winget install Microsoft.DotNet.SDK.8)
         Inno Setup 6 for the installer (winget install JRSoftware.InnoSetup)
#>
param([switch]$SkipInstaller, [switch]$Auto)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

function Refresh-Path {
    $env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User')
}

if ($Auto) {
    # -Auto (used by Install-G14Pilot.bat): fetch whatever is missing, build, then run the installer.
    if (-not (Get-Command winget -ErrorAction SilentlyContinue)) { throw "winget not found. Install 'App Installer' from the Microsoft Store, or install the .NET 8 SDK and Inno Setup 6 by hand." }
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        Write-Host "Installing the .NET 8 SDK (one-off)..." -ForegroundColor Cyan
        winget install -e --id Microsoft.DotNet.SDK.8 --accept-source-agreements --accept-package-agreements
        Refresh-Path
    }
    $haveIscc = (Get-Command iscc -ErrorAction SilentlyContinue) -or
        (@("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe", "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ })
    if (-not $haveIscc) {
        Write-Host "Installing Inno Setup (one-off)..." -ForegroundColor Cyan
        winget install -e --id JRSoftware.InnoSetup --accept-source-agreements --accept-package-agreements
        Refresh-Path
    }
    # an already-running copy would lock files; --quit makes it put the fans and power limits back first
    $installed = "$env:ProgramFiles\G14 Pilot\G14Pilot.exe"
    if (Test-Path $installed) { & $installed --quit | Out-Null; Start-Sleep -Seconds 3 }
    Get-Process G14Pilot -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw ".NET SDK not found. Install it with: winget install Microsoft.DotNet.SDK.8"
}

Remove-Item publish, dist -Recurse -Force -ErrorAction SilentlyContinue

# Self-contained single file: the installed app needs no .NET install and opens no console window.
dotnet publish G14Pilot.csproj -c Release -r win-x64 --self-contained true `
    -p:PilotGui=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# Frame capture: Intel PresentMon console app (MIT licence), bundled into tools\. Optional: without it the app runs with fps capture shown as unavailable.
if (-not (Get-ChildItem tools\PresentMon*.exe -ErrorAction SilentlyContinue)) {
    try {
        New-Item -ItemType Directory -Force tools | Out-Null
        $rels = Invoke-RestMethod "https://api.github.com/repos/GameTechDev/PresentMon/releases?per_page=30" -Headers @{ "User-Agent" = "G14Pilot-build" }
        $asset = $rels | ForEach-Object { $_.assets } | Where-Object { $_.name -match '^PresentMon-[0-9.]+-x64\.exe$' } | Select-Object -First 1
        if ($asset) {
            Invoke-WebRequest $asset.browser_download_url -OutFile "tools\PresentMon.exe" -Headers @{ "User-Agent" = "G14Pilot-build" }
            Invoke-WebRequest "https://raw.githubusercontent.com/GameTechDev/PresentMon/main/LICENSE.txt" -OutFile "tools\PresentMon-LICENSE.txt" -ErrorAction SilentlyContinue
            Write-Host "Bundled $($asset.name) for frame capture." -ForegroundColor Green
        } else { Write-Warning "No PresentMon console download found; frame capture will show as unavailable." }
    } catch { Write-Warning "Couldn't download PresentMon ($_); frame capture will show as unavailable." }
}
Write-Host "Built publish\G14Pilot.exe" -ForegroundColor Cyan

if ($SkipInstaller) { exit 0 }

$iscc = $null
$cmd = Get-Command iscc -ErrorAction SilentlyContinue
if ($cmd) { $iscc = $cmd.Source }
if (-not $iscc) {
    $candidates = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    )
    $iscc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $iscc) {
    Write-Warning "Inno Setup not found, so no installer was made. Install it with: winget install JRSoftware.InnoSetup  (then re-run)"
    exit 0
}

$version = ([xml](Get-Content G14Pilot.csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
& $iscc "/DAppVersion=$version" "installer\G14Pilot.iss"
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed" }
Write-Host "Installer: dist\G14Pilot-Setup.exe" -ForegroundColor Green

if ($Auto) {
    Write-Host "Starting the installer..." -ForegroundColor Cyan
    Start-Process "dist\G14Pilot-Setup.exe" -Wait
}
