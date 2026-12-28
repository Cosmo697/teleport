param(
    [switch]$Release,
    [switch]$Test,
    [switch]$Run
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$CoreManifest = Join-Path $RepoRoot "core\Cargo.toml"
$Solution = Join-Path $RepoRoot "desktop\Teleport.sln"
$NativeDir = Join-Path $RepoRoot "desktop\Teleport.CoreBridge\runtimes\win-x64\native"

$Profile = if ($Release) { "release" } else { "debug" }
$CargoArgs = @("build", "--manifest-path", $CoreManifest, "--workspace")
if ($Release) {
    $CargoArgs += "--release"
}

Write-Host "==> Building Rust core workspace ($Profile)..." -ForegroundColor Cyan
& cargo @CargoArgs
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$DllSrc = Join-Path $RepoRoot "core\target\$Profile\teleport_core.dll"
if (-not (Test-Path $DllSrc)) {
    throw "Expected native DLL not found at $DllSrc"
}

New-Item -ItemType Directory -Force -Path $NativeDir | Out-Null
$DllDst = Join-Path $NativeDir "teleport_core.dll"
Copy-Item -Path $DllSrc -Destination $DllDst -Force
Write-Host "==> Staged teleport_core.dll -> $DllDst" -ForegroundColor Green

$DotnetConfig = if ($Release) { "Release" } else { "Debug" }
Write-Host "==> Building .NET solution ($DotnetConfig)..." -ForegroundColor Cyan
& dotnet build $Solution -c $DotnetConfig
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

if ($Test) {
    Write-Host "==> Running Rust tests..." -ForegroundColor Cyan
    & cargo test --manifest-path $CoreManifest --workspace
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }

    Write-Host "==> Running .NET tests..." -ForegroundColor Cyan
    & dotnet test $Solution -c $DotnetConfig --no-build
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}

if ($Run) {
    $AppProj = Join-Path $RepoRoot "desktop\Teleport.App\Teleport.App.csproj"
    Write-Host "==> Launching Teleport.App..." -ForegroundColor Cyan
    & dotnet run --project $AppProj -c $DotnetConfig --no-build
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}

Write-Host "==> Done." -ForegroundColor Green
