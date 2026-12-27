param(
    [switch]$SelfContained
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $root "dist\Plant3DViewer"
$desktopProj = Join-Path $root "src\Plant3DtoHTML.Desktop\Plant3DtoHTML.Desktop.csproj"

Write-Host "=== Packaging Air-Gapped Plant3DViewer.exe ===" -ForegroundColor Cyan
if (Test-Path $outDir) {
    Remove-Item -Recurse -Force $outDir
}
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$scFlag = if ($SelfContained) { "true" } else { "false" }
dotnet publish $desktopProj -c Release -r win-x64 --self-contained $scFlag -o $outDir
if ($LASTEXITCODE -ne 0) { throw "Publishing Plant3DtoHTML.Desktop failed." }

# Remove debug symbol files from distribution folder for a clean teammate package
Get-ChildItem -Path $outDir -Filter "*.pdb" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

$readmePath = Join-Path $outDir "README.txt"
@"
Plant 3D Offline Secure Desktop Viewer (Plant3DViewer.exe)
==========================================================

1. Copy this entire folder anywhere on your Windows 10/11 PC (no Admin rights needed).
2. Double-click Plant3DViewer.exe to open .p3dview (plain or AES-256 encrypted),
   legacy .html, or .p3dweb plant models 100% offline.
3. Click "Register .p3dview" in the top toolbar once to associate .p3dview files
   with Plant3DViewer.exe under your user account (HKCU, no Admin required).

Security Guarantees:
- 100% Air-Gapped: Serves viewer code only from in-memory embedded resources on
  https://p3d.local/ and blocks all external network requests (403 Forbidden).
- Hardened WebView2 sandbox: DevTools, browser extensions, sync, and popups disabled.
- Direct 0-dialog Save (Ctrl+S) with conflict detection & ~10 ms shared-folder Sync.
"@ | Set-Content -Path $readmePath -Encoding UTF8

$exePath = Join-Path $outDir "Plant3DViewer.exe"
if (-not (Test-Path $exePath)) {
    throw "Expected Plant3DViewer.exe was not produced at $exePath"
}

$hash = (Get-FileHash -Path $exePath -Algorithm SHA256).Hash
Write-Host "=== Standalone Plant3DViewer packaged at: $outDir ===" -ForegroundColor Green
Write-Host " Plant3DViewer.exe SHA-256: $hash" -ForegroundColor Gray
Get-ChildItem -Recurse $outDir | Where-Object { -not $_.PSIsContainer } | Select-Object FullName, Length | Format-Table -AutoSize
