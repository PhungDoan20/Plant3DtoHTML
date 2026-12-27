$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$bundleDir = Join-Path $root "dist\Plant3DtoHTML.bundle"

Write-Host "=== Cleaning $bundleDir ===" -ForegroundColor Cyan
if (Test-Path $bundleDir) {
    Remove-Item -Recurse -Force $bundleDir
}

$dir2026 = Join-Path $bundleDir "Contents\2026"
$dir2027 = Join-Path $bundleDir "Contents\2027"
$dirViewer = Join-Path $bundleDir "Contents\Viewer"
$dirViewerApp = Join-Path $bundleDir "Contents\ViewerApp"

New-Item -ItemType Directory -Force -Path $dir2026, $dir2027, $dirViewer, $dirViewerApp | Out-Null

Write-Host "=== Building Plant3DtoHTML for AutoCAD Plant 3D 2026 (R25.1) ===" -ForegroundColor Cyan
dotnet build "$root\src\Plant3DtoHTML.Plugin\Plant3DtoHTML.Plugin.csproj" -c Release -p:AcadVersion=2026 -o $dir2026
if ($LASTEXITCODE -ne 0) { throw "Build for AutoCAD 2026 failed." }

Write-Host "=== Building Plant3DtoHTML for AutoCAD Plant 3D 2027 (R26.0) ===" -ForegroundColor Cyan
dotnet build "$root\src\Plant3DtoHTML.Plugin\Plant3DtoHTML.Plugin.csproj" -c Release -p:AcadVersion=2027 -o $dir2027
if ($LASTEXITCODE -ne 0) { throw "Build for AutoCAD 2027 failed." }

Write-Host "=== Building Standalone Offline Desktop Viewer (Plant3DViewer.exe) ===" -ForegroundColor Cyan
& "$PSScriptRoot\package-viewer.ps1"
if ($LASTEXITCODE -ne 0) { throw "Packaging Plant3DViewer.exe failed." }

$packagedViewerDir = Join-Path $root "dist\Plant3DViewer"
Copy-Item -Recurse -Force "$packagedViewerDir\*" $dirViewerApp

Write-Host "=== Copying Offline Viewer Assets & PackageContents.xml ===" -ForegroundColor Cyan
Copy-Item -Recurse -Force "$root\src\Viewer\*" $dirViewer
Copy-Item -Force "$PSScriptRoot\PackageContents.xml" (Join-Path $bundleDir "PackageContents.xml")

Write-Host "=== Bundle built successfully at: $bundleDir ===" -ForegroundColor Green
Get-ChildItem -Recurse $bundleDir | Where-Object { -not $_.PSIsContainer } | Select-Object FullName, Length | Format-Table -AutoSize
