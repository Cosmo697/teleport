param(
    [string]$Version = "0.4.0",
    [switch]$SkipTests,
    [string]$CertThumbprint = "",
    [string]$TimestampUrl = "http://timestamp.digicert.com"
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$CoreManifest = Join-Path $RepoRoot "core\Cargo.toml"
$AppProj = Join-Path $RepoRoot "desktop\Teleport.App\Teleport.App.csproj"
$NativeDir = Join-Path $RepoRoot "desktop\Teleport.CoreBridge\runtimes\win-x64\native"
$DistRoot = Join-Path $RepoRoot "dist"
$PublishDir = Join-Path $DistRoot "win-x64\Teleport"

if (-not $SkipTests) {
    Write-Host "==> Running full test suite before publishing..." -ForegroundColor Cyan
    & (Join-Path $PSScriptRoot "dev.ps1") -Test
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}

Write-Host "==> Cleaning dist/ directory..." -ForegroundColor Cyan
if (Test-Path $DistRoot) {
    Remove-Item -Recurse -Force $DistRoot
}
New-Item -ItemType Directory -Force -Path $PublishDir | Out-Null

Write-Host "==> Building Rust core & CLI (release)..." -ForegroundColor Cyan
& cargo build --manifest-path $CoreManifest --workspace --release
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$ReleaseDll = Join-Path $RepoRoot "core\target\release\teleport_core.dll"
if (-not (Test-Path $ReleaseDll)) {
    throw "Missing release DLL: $ReleaseDll"
}
New-Item -ItemType Directory -Force -Path $NativeDir | Out-Null
Copy-Item -Path $ReleaseDll -Destination (Join-Path $NativeDir "teleport_core.dll") -Force
Write-Host "==> Staged release teleport_core.dll" -ForegroundColor Green

Write-Host "==> Publishing self-contained win-x64 Teleport desktop app..." -ForegroundColor Cyan
& dotnet publish $AppProj -c Release -r win-x64 --self-contained true -o $PublishDir /p:Version=$Version
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

# Guarantee teleport_core.dll sits beside Teleport.App.exe in the publish output.
Copy-Item -Path $ReleaseDll -Destination (Join-Path $PublishDir "teleport_core.dll") -Force

$CliExe = Join-Path $RepoRoot "core\target\release\teleport-cli.exe"
if (Test-Path $CliExe) {
    Copy-Item -Path $CliExe -Destination (Join-Path $DistRoot "win-x64\teleport-cli.exe") -Force
}

$ZipPath = Join-Path $DistRoot "Teleport-$Version-win-x64-portable.zip"
Write-Host "==> Creating portable archive $ZipPath..." -ForegroundColor Cyan
Compress-Archive -Path (Join-Path $PublishDir "*") -DestinationPath $ZipPath -Force

# Optional Inno Setup installer compilation if ISCC.exe is installed.
$Iscc = $null
$IsccCmd = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
if ($IsccCmd) {
    $Iscc = $IsccCmd.Source
} else {
    $Candidates = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "$env:LocalAppData\Programs\Inno Setup 6\ISCC.exe"
    )
    foreach ($c in $Candidates) {
        if (Test-Path $c) { $Iscc = $c; break }
    }
}

$IssPath = Join-Path $RepoRoot "installer\Teleport.iss"
if ($Iscc -and (Test-Path $IssPath)) {
    Write-Host "==> Compiling Inno Setup installer via $Iscc..." -ForegroundColor Cyan
    & $Iscc "/DMyAppVersion=$Version" $IssPath
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
    if (-not [string]::IsNullOrWhiteSpace($CertThumbprint)) {
        $SetupExe = Join-Path $DistRoot "Teleport-$Version-win-x64-setup.exe"
        $Signtool = Get-Command "signtool.exe" -ErrorAction SilentlyContinue
        if ($Signtool -and (Test-Path $SetupExe)) {
            Write-Host "==> Signing $SetupExe with certificate $CertThumbprint..." -ForegroundColor Cyan
            & $Signtool.Source sign /sha1 $CertThumbprint /fd SHA256 /tr $TimestampUrl /td SHA256 $SetupExe
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        } else {
            Write-Host "==> signtool.exe not found; skipping Authenticode signing." -ForegroundColor Yellow
        }
    }
} else {
    Write-Host "==> Inno Setup (ISCC.exe) not found; skipping .exe installer build." -ForegroundColor Yellow
    Write-Host "    To compile later: winget install JRSoftware.InnoSetup; ISCC.exe /DMyAppVersion=$Version installer\Teleport.iss" -ForegroundColor Yellow
}

# Generate SHA256 checksums for all top-level release artifacts
$ChecksumFile = Join-Path $DistRoot "SHA256SUMS.txt"
$Artifacts = Get-ChildItem -Path $DistRoot -File | Where-Object { $_.Name -ne "SHA256SUMS.txt" }
$Lines = @()
foreach ($file in $Artifacts) {
    $hash = (Get-FileHash -Path $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $Lines += "$hash  $($file.Name)"
}
Set-Content -Path $ChecksumFile -Value $Lines -Encoding UTF8

Write-Host "==> Release artifacts ready in $DistRoot" -ForegroundColor Green
Get-ChildItem -Path $DistRoot -File | Format-Table Name, Length -AutoSize
