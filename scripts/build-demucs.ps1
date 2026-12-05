# Builds the bundled demucs.cpp stem separator (MIT).
#
# The source is pinned and patched only for MSVC: static CRT, AVX2, no
# OpenBLAS/OpenMP, and a std::filesystem/std::string fix in the driver.
# Output: src/Ruse.App/Assets/StemHost/demucs_mt.exe
param(
    [switch]$Force
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$pin = "4edae497a114de1ccb17ac9b4a2b8fc0144714d7"
$source = Join-Path $repoRoot "third_party\demucs.cpp"
$build = Join-Path $repoRoot "third_party\demucs-build"
$patch = Join-Path $PSScriptRoot "demucs-cpp-msvc.patch"
$output = Join-Path $repoRoot "src\Ruse.App\Assets\StemHost\demucs_mt.exe"

if ($Force -and (Test-Path $build)) {
    Write-Host "Removing the previous demucs.cpp build..."
    Remove-Item -LiteralPath $build -Recurse -Force
}

if (-not (Get-Command git -ErrorAction SilentlyContinue)) {
    throw "git is required to fetch demucs.cpp."
}

if (-not (Test-Path (Join-Path $source ".git"))) {
    Write-Host "Fetching demucs.cpp..."
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $source) | Out-Null
    git clone https://github.com/sevagh/demucs.cpp.git $source
    if ($LASTEXITCODE -ne 0) { throw "git clone failed." }
}

$head = (git -C $source rev-parse HEAD).Trim()
if ($head -ne $pin) {
    Write-Host "Checking out $pin..."
    git -C $source fetch origin $pin
    if ($LASTEXITCODE -ne 0) { throw "Could not fetch demucs.cpp $pin." }
    git -C $source checkout --detach $pin
    if ($LASTEXITCODE -ne 0) { throw "Could not check out demucs.cpp $pin." }
}

if (-not (Test-Path (Join-Path $source "vendor\eigen\Eigen\Core"))) {
    Write-Host "Fetching submodules..."
    git -C $source submodule update --init --recursive --depth 1
    if ($LASTEXITCODE -ne 0) { throw "Could not fetch demucs.cpp submodules." }
}

cmd /c "git -C `"$source`" apply --reverse --check `"$patch`" 2>nul"
if ($LASTEXITCODE -ne 0) {
    cmd /c "git -C `"$source`" apply --check `"$patch`" 2>nul"
    if ($LASTEXITCODE -ne 0) {
        throw "The MSVC patch does not apply to demucs.cpp $pin."
    }

    cmd /c "git -C `"$source`" apply `"$patch`" 2>&1"
    if ($LASTEXITCODE -ne 0) { throw "Could not apply the MSVC patch." }
}

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) {
    throw "Visual Studio Build Tools with the C++ workload are required."
}

$installation = (& $vswhere -latest -products * -property installationPath | Select-Object -First 1)
if (-not $installation) {
    throw "Visual Studio Build Tools were not found."
}

$vsDevCmd = Join-Path $installation "Common7\Tools\VsDevCmd.bat"
$cmake = Join-Path $installation "Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe"
if (-not (Test-Path $cmake)) {
    $cmakeCommand = Get-Command cmake -ErrorAction SilentlyContinue | Select-Object -First 1
    $cmake = if ($cmakeCommand) { $cmakeCommand.Source } else { $null }
}

if (-not (Test-Path $vsDevCmd) -or -not $cmake) {
    throw "MsDevCmd/CMake were not found. Install the Visual Studio C++ CMake tools."
}

$batch = Join-Path $env:TEMP ("ruse-demucs-" + [guid]::NewGuid().ToString("N") + ".bat")
try {
    $lines = @(
        "@echo off",
        "call `"$vsDevCmd`" -arch=x64 -host_arch=x64",
        "if errorlevel 1 exit /b 1",
        "if not exist `"$build`" mkdir `"$build`"",
        "`"$cmake`" -S `"$source`" -B `"$build`" -G Ninja -DCMAKE_BUILD_TYPE=Release -DUSE_OPENBLAS=OFF -DCMAKE_POLICY_VERSION_MINIMUM=3.5",
        "if errorlevel 1 exit /b 2",
        "`"$cmake`" --build `"$build`" --target demucs_mt.cpp.main -j $([Environment]::ProcessorCount)",
        "exit /b %errorlevel%"
    )
    Set-Content -Path $batch -Value $lines -Encoding ASCII
    & cmd.exe /c $batch
    if ($LASTEXITCODE -ne 0) { throw "demucs.cpp build failed." }
}
finally {
    Remove-Item -LiteralPath $batch -ErrorAction SilentlyContinue
}

$built = Join-Path $build "demucs_mt.cpp.main.exe"
if (-not (Test-Path $built)) {
    throw "demucs.cpp built without producing demucs_mt.cpp.main.exe."
}

New-Item -ItemType Directory -Force -Path (Split-Path -Parent $output) | Out-Null
Copy-Item -LiteralPath $built -Destination $output -Force
$hash = (Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash
Write-Host "Stem host written to $output"
Write-Host "SHA-256 $hash"
exit 0
