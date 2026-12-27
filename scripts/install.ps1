param(
    [switch]$Uninstall
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$srcBundle = Join-Path $root "dist\Plant3DtoHTML.bundle"
$pluginsRoot = Join-Path $env:APPDATA "Autodesk\ApplicationPlugins"
$destBundle = Join-Path $pluginsRoot "Plant3DtoHTML.bundle"
$viewerInstallDir = Join-Path $env:LOCALAPPDATA "Plant3DViewer"
$viewerExe = Join-Path $viewerInstallDir "Plant3DViewer.exe"

function Register-P3dViewAssociation {
    param([Parameter(Mandatory = $true)][string]$ExePath)

    $extKey = "HKCU:\Software\Classes\.p3dview"
    $progId = "Plant3DViewer.Document"
    $progKey = "HKCU:\Software\Classes\$progId"
    $iconKey = "$progKey\DefaultIcon"
    $openKey = "$progKey\shell\open"
    $cmdKey  = "$openKey\command"

    New-Item -Path $extKey -Force | Out-Null
    Set-ItemProperty -Path $extKey -Name "(Default)" -Value $progId
    Set-ItemProperty -Path $extKey -Name "Content Type" -Value "application/vnd.plant3d.view"

    New-Item -Path $progKey -Force | Out-Null
    Set-ItemProperty -Path $progKey -Name "(Default)" -Value "Plant 3D Offline Secure Model (.p3dview)"

    New-Item -Path $iconKey -Force | Out-Null
    Set-ItemProperty -Path $iconKey -Name "(Default)" -Value "`"$ExePath`",0"

    New-Item -Path $openKey -Force | Out-Null
    Set-ItemProperty -Path $openKey -Name "(Default)" -Value "Open with Plant 3D Offline Viewer"

    New-Item -Path $cmdKey -Force | Out-Null
    Set-ItemProperty -Path $cmdKey -Name "(Default)" -Value "`"$ExePath`" `"%1`""
}

function Unregister-P3dViewAssociation {
    foreach ($k in @("HKCU:\Software\Classes\.p3dview", "HKCU:\Software\Classes\Plant3DViewer.Document")) {
        if (Test-Path $k) {
            Remove-Item -Path $k -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

if ($Uninstall) {
    if (Test-Path $destBundle) {
        Remove-Item -Recurse -Force $destBundle
        Write-Host "Uninstalled Plant3DtoHTML.bundle from $destBundle" -ForegroundColor Yellow
    } else {
        Write-Host "Plant3DtoHTML.bundle is not installed." -ForegroundColor Gray
    }

    if (Test-Path $viewerInstallDir) {
        # Preserve WebView2Data only? No, full clean uninstall removes viewer installation cleanly
        Remove-Item -Recurse -Force $viewerInstallDir
        Write-Host "Removed Plant3DViewer from $viewerInstallDir" -ForegroundColor Yellow
    }

    Unregister-P3dViewAssociation
    Write-Host "Removed HKCU .p3dview file association." -ForegroundColor Yellow
    exit 0
}

if (-not (Test-Path $srcBundle) -or -not (Test-Path (Join-Path $srcBundle "Contents\ViewerApp\Plant3DViewer.exe"))) {
    Write-Host "Bundle or Plant3DViewer.exe not found in dist\. Building bundle first..." -ForegroundColor Cyan
    & "$PSScriptRoot\build-bundle.ps1"
}

New-Item -ItemType Directory -Force -Path $pluginsRoot | Out-Null
if (Test-Path $destBundle) {
    Remove-Item -Recurse -Force $destBundle
}
Copy-Item -Recurse -Force $srcBundle $destBundle

# Install standalone Plant3DViewer.exe to %LOCALAPPDATA%\Plant3DViewer (preserving WebView2Data if present)
New-Item -ItemType Directory -Force -Path $viewerInstallDir | Out-Null
Get-ChildItem -Path $viewerInstallDir -Force -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -ne "WebView2Data" } |
    Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
Copy-Item -Recurse -Force (Join-Path $srcBundle "Contents\ViewerApp\*") $viewerInstallDir

# Register HKCU .p3dview double-click file association (no Admin required)
Register-P3dViewAssociation -ExePath $viewerExe

Write-Host ""
Write-Host "========================================================================" -ForegroundColor Green
Write-Host " Plant3DtoHTML & Plant3DViewer installed successfully (No Admin needed)!" -ForegroundColor Green
Write-Host " Plugin Bundle : $destBundle" -ForegroundColor Green
Write-Host " Desktop Viewer: $viewerExe" -ForegroundColor Green
Write-Host " Association   : .p3dview -> Plant3DViewer.exe (HKCU)" -ForegroundColor Green
Write-Host " Supported CAD : AutoCAD Plant 3D 2026 & 2027" -ForegroundColor Green
Write-Host " Ribbon Tab    : P3D HTML" -ForegroundColor Green
Write-Host " Commands      : P3D2HTML, P3D2HTMLSEL, P3D2HTMLAREA, P3D2HTMLQUICK" -ForegroundColor Green
Write-Host "========================================================================" -ForegroundColor Green
