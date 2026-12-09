param(
    [string]$OutputRoot = "",
    [string]$Runtime = "win-x64",
    [string]$Configuration = "Release",
    [string]$DotNetRuntimeVersion = ""
)

$ErrorActionPreference = "Stop"
if ($Runtime -ne "win-x64") {
    throw "Ruse packages currently support win-x64 only."
}

$repo = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $packageParent = Split-Path -Parent $repo
    if ((Split-Path -Leaf $packageParent) -eq 'wt') {
        $packageParent = Split-Path -Parent $packageParent
    }
    $OutputRoot = Join-Path $packageParent "Ruse-package"
}

$project = Join-Path $repo "src\Ruse.App\Ruse.App.csproj"
$propsPath = Join-Path $repo "Directory.Build.props"

[xml]$propsXml = Get-Content -LiteralPath $propsPath
$version = @($propsXml.Project.PropertyGroup.RuseVersion | Where-Object { $_ }) | Select-Object -First 1
if ([string]::IsNullOrWhiteSpace($version)) {
    throw "Could not read RuseVersion from Directory.Build.props."
}

# The app and the TTS host share one private .NET installation instead of
# shipping two self-contained runtimes. The apphost looks for it relative to
# its own folder, so the package does not depend on a system-wide install.
$dotnetRoot = Split-Path -Parent (Get-Command dotnet -ErrorAction Stop).Source
$sharedRoot = Join-Path $dotnetRoot "shared"
if (-not (Test-Path -LiteralPath $sharedRoot)) {
    throw "The .NET shared framework folder was not found at $sharedRoot."
}

function Get-Framework([string]$name, [string]$version) {
    $directory = Join-Path $sharedRoot $name
    if (-not (Test-Path -LiteralPath $directory)) {
        throw "The $name shared framework was not found at $directory."
    }

    if ([string]::IsNullOrWhiteSpace($version)) {
        $framework = Get-ChildItem -LiteralPath $directory -Directory |
            Where-Object { $_.Name -match '^10\.\d+\.\d+$' } |
            Sort-Object { [version]$_.Name } -Descending |
            Select-Object -First 1
    }
    else {
        $framework = Get-ChildItem -LiteralPath $directory -Directory |
            Where-Object { $_.Name -eq $version } |
            Select-Object -First 1
    }

    if ($null -eq $framework) {
        $wanted = if ([string]::IsNullOrWhiteSpace($version)) { ".NET 10" } else { $version }
        throw "The $name shared framework for $wanted was not found at $directory."
    }

    return $framework
}

$stage = Join-Path $env:TEMP ("ruse-package-" + [Guid]::NewGuid().ToString("N"))
$appDir = Join-Path $stage "Ruse"
$localizationDir = Join-Path $appDir "Localization"
$zipName = "Ruse-$version-$Runtime.zip"
$zipPath = Join-Path $OutputRoot $zipName
$shaPath = Join-Path $OutputRoot ($zipName -replace '\.zip$', '.sha256')

try {
    New-Item -ItemType Directory -Force -Path $OutputRoot | Out-Null
    New-Item -ItemType Directory -Force -Path $appDir | Out-Null

    # A cached apphost from an earlier publish would keep the old runtime
    # search settings, so remove it before the private-runtime publish.
    Get-ChildItem (Join-Path $repo "src") -Recurse -File -Filter "apphost_publish.exe" -ErrorAction SilentlyContinue |
        Remove-Item -Force -ErrorAction SilentlyContinue

    Write-Host "Publishing $version ($Runtime, $Configuration)..." -ForegroundColor Cyan
    $env:AppHostRelativeDotNet = "dotnet"
    try {
        dotnet publish $project -c $Configuration -r $Runtime --self-contained false `
            -o $appDir --nologo -v q
    }
    finally {
        Remove-Item Env:AppHostRelativeDotNet -ErrorAction SilentlyContinue
    }
    if ($LASTEXITCODE -ne 0) {
        throw "Publish failed."
    }

    Write-Host "Bundling the private .NET runtime..." -ForegroundColor Cyan
    $runtimeConfigPath = Join-Path $appDir "Ruse.runtimeconfig.json"
    if (-not (Test-Path -LiteralPath $runtimeConfigPath)) {
        throw "Ruse.runtimeconfig.json was not produced by the publish."
    }

    $runtimeConfig = Get-Content -LiteralPath $runtimeConfigPath -Raw | ConvertFrom-Json
    $frameworks = @($runtimeConfig.runtimeOptions.frameworks | Where-Object { $_.name })
    if ($frameworks.Count -eq 0) {
        throw "The published runtimeconfig does not list a shared framework."
    }

    if ([string]::IsNullOrWhiteSpace($DotNetRuntimeVersion)) {
        Write-Host "No -DotNetRuntimeVersion supplied; using the newest installed .NET 10 runtime." -ForegroundColor Yellow
    }

    $privateRuntime = Join-Path $appDir "dotnet"
    foreach ($framework in $frameworks) {
        $source = Get-Framework $framework.name $DotNetRuntimeVersion
        try {
            $requested = [version]$framework.version
        }
        catch {
            throw "The runtimeconfig requests an invalid $($framework.name) version '$($framework.version)'."
        }

        $selected = [version]$source.Name
        if ($selected -lt $requested) {
            throw "The installed $($framework.name) $selected is older than the $requested required by Ruse."
        }

        Write-Host "Bundling $($framework.name) $selected." -ForegroundColor Cyan
        $target = Join-Path $privateRuntime "shared\$($framework.name)\$($source.Name)"
        New-Item -ItemType Directory -Force -Path $target | Out-Null
        Copy-Item -Path (Join-Path $source.FullName "*") -Destination $target -Recurse -Force
    }

    $fxrRoot = Join-Path $dotnetRoot "host\fxr"
    if ([string]::IsNullOrWhiteSpace($DotNetRuntimeVersion)) {
        $fxr = Get-ChildItem -LiteralPath $fxrRoot -Directory |
            Where-Object { $_.Name -match '^10\.\d+\.\d+$' } |
            Sort-Object { [version]$_.Name } -Descending |
            Select-Object -First 1
    }
    else {
        $fxr = Get-ChildItem -LiteralPath $fxrRoot -Directory |
            Where-Object { $_.Name -eq $DotNetRuntimeVersion } |
            Select-Object -First 1
    }
    if ($null -eq $fxr) {
        throw "hostfxr for the requested .NET runtime was not found under $fxrRoot."
    }

    $fxrTarget = Join-Path $privateRuntime "host\fxr\$($fxr.Name)"
    New-Item -ItemType Directory -Force -Path $fxrTarget | Out-Null
    Copy-Item -LiteralPath (Join-Path $fxr.FullName "hostfxr.dll") -Destination $fxrTarget -Force

    foreach ($notice in @("LICENSE.txt", "ThirdPartyNotices.txt")) {
        $source = Join-Path $dotnetRoot $notice
        if (Test-Path -LiteralPath $source) {
            Copy-Item -LiteralPath $source -Destination (Join-Path $privateRuntime $notice) -Force
        }
    }

    Write-Host "Auditing third-party licenses..." -ForegroundColor Cyan
    powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot "audit-licenses.ps1") -Repo $repo
    if ($LASTEXITCODE -ne 0) {
        throw "Third-party license audit failed."
    }

    $vstNative = Join-Path $repo "src\Ruse.App\bin\$Configuration\net10.0-windows\$Runtime\ownvst3.dll"
    if (-not (Test-Path -LiteralPath $vstNative)) {
        $vstNative = Join-Path $repo "src\Ruse.App\bin\$Configuration\net10.0-windows\runtimes\$Runtime\native\ownvst3.dll"
    }

    if (-not (Test-Path -LiteralPath $vstNative)) {
        throw "ownvst3.dll was not found in the publish output."
    }

    Copy-Item -LiteralPath $vstNative -Destination (Join-Path $appDir "ownvst3.dll") -Force

    # Native inference and VST3 DLLs depend on the Visual C++ runtime. Windows
    # does not always ship the redistributable on older or clean machines, so
    # deploy the app-local CRT next to Ruse.exe.
    $vcFiles = @(
        "concrt140.dll", "msvcp140.dll", "msvcp140_1.dll", "msvcp140_2.dll",
        "msvcp140_atomic_wait.dll", "msvcp140_codecvt_ids.dll", "vccorlib140.dll",
        "vcruntime140.dll", "vcruntime140_1.dll", "vcruntime140_threads.dll"
    )
    $vcSource = $null
    function Find-VcCrtSource([string]$root) {
        if ([string]::IsNullOrWhiteSpace($root) -or -not (Test-Path -LiteralPath $root)) {
            return $null
        }

        $direct = Join-Path $root "x64"
        if (Test-Path -LiteralPath $direct) {
            $hit = Get-ChildItem -LiteralPath $direct -Directory -Filter "Microsoft.VC*.CRT" |
                Select-Object -First 1
            if ($hit) { return $hit.FullName }
        }

        $msvc = Join-Path $root "MSVC"
        if (Test-Path -LiteralPath $msvc) { $root = $msvc }

        return Get-ChildItem -LiteralPath $root -Directory |
            Sort-Object Name -Descending |
            ForEach-Object {
                $x64 = Join-Path $_.FullName "x64"
                if (Test-Path -LiteralPath $x64) {
                    Get-ChildItem -LiteralPath $x64 -Directory -Filter "Microsoft.VC*.CRT" |
                        Select-Object -First 1 -ExpandProperty FullName
                }
            } |
            Where-Object { $_ } |
            Select-Object -First 1
    }

    if (-not [string]::IsNullOrWhiteSpace($env:VCToolsRedistDir)) {
        $vcSource = Find-VcCrtSource $env:VCToolsRedistDir
    }

    if ($null -eq $vcSource) {
        $vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
        if (Test-Path -LiteralPath $vswhere) {
            $vsInstall = @(& $vswhere -latest -products * -property installationPath |
                Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
                Select-Object -First 1)
            if ($vsInstall.Count -gt 0) {
                $vcSource = Find-VcCrtSource (Join-Path $vsInstall[0] "VC\Redist\MSVC")
            }
        }
    }

    if ($null -eq $vcSource) {
        $vcSource = Find-VcCrtSource "C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\VC\Redist\MSVC"
    }

    if ($null -eq $vcSource) {
        $vcSource = Join-Path $env:WINDIR "System32"
    }

    $vcCopied = 0
    foreach ($file in $vcFiles) {
        $source = Join-Path $vcSource $file
        if (Test-Path -LiteralPath $source) {
            Copy-Item -LiteralPath $source -Destination (Join-Path $appDir $file) -Force
            $vcCopied++
        }
    }

    if ($vcCopied -eq 0) {
        throw "The Visual C++ runtime DLLs were not found."
    }

    Write-Host "Bundled Visual C++ runtime: $vcCopied file(s)." -ForegroundColor Cyan
    $linuxVulkan = Join-Path $appDir "runtimes\vulkan\linux-x64"
    if (Test-Path -LiteralPath $linuxVulkan) {
        Remove-Item -LiteralPath $linuxVulkan -Recurse -Force
    }

    $runtimes = Join-Path $appDir "runtimes"
    if (Test-Path -LiteralPath $runtimes) {
        Get-ChildItem -LiteralPath $runtimes -Directory -Recurse |
            Sort-Object { $_.FullName.Length } -Descending |
            ForEach-Object {
                if (-not (Get-ChildItem -LiteralPath $_.FullName -Force)) {
                    Remove-Item -LiteralPath $_.FullName -Force
                }
            }

        if (-not (Get-ChildItem -LiteralPath $runtimes -Force)) {
            Remove-Item -LiteralPath $runtimes -Force
        }
    }

    $ttsProject = Join-Path $repo "src\Ruse.TtsHost\Ruse.TtsHost.csproj"
    if (Test-Path -LiteralPath $ttsProject) {
        $ttsDir = Join-Path $appDir "tts-host"
        $env:AppHostRelativeDotNet = "..\dotnet"
        try {
            dotnet restore $ttsProject -r $Runtime --nologo -v q
            if ($LASTEXITCODE -ne 0) {
                throw "TTS host restore failed."
            }

            dotnet publish $ttsProject -c $Configuration -r $Runtime --self-contained false -o $ttsDir --nologo -v q
        }
        finally {
            Remove-Item Env:AppHostRelativeDotNet -ErrorAction SilentlyContinue
        }
        if ($LASTEXITCODE -ne 0) {
            throw "TTS host publish failed."
        }
    }

    New-Item -ItemType Directory -Force -Path $localizationDir | Out-Null
    $cultureDirs = Get-ChildItem -LiteralPath $appDir -Directory | Where-Object {
        $_.Name -match '^[a-z]{2}(-[A-Za-z]+)?$' -and
        (Get-ChildItem -LiteralPath $_.FullName -Filter "*.resources.dll" -File -ErrorAction SilentlyContinue |
            Select-Object -First 1)
    }

    foreach ($culture in $cultureDirs) {
        Move-Item -LiteralPath $culture.FullName -Destination (Join-Path $localizationDir $culture.Name)
    }

    foreach ($document in @("README.md", "README.pt-BR.md", "LICENSE", "THIRD-PARTY-NOTICES.md", "PRIVACY.md")) {
        $source = Join-Path $repo $document
        if (Test-Path -LiteralPath $source) {
            Copy-Item -LiteralPath $source -Destination (Join-Path $stage $document)
        }
    }

    $docsDir = Join-Path $stage "docs"
    New-Item -ItemType Directory -Force -Path $docsDir | Out-Null
    foreach ($document in @("BACKLOG.md", "CONTROL-API.md", "CODE-SIGNING.md", "KARAOKE-SCORING.md")) {
        $source = Join-Path $repo "docs\$document"
        if (Test-Path -LiteralPath $source) {
            Copy-Item -LiteralPath $source -Destination (Join-Path $docsDir $document)
        }
    }

    $licenseDir = Join-Path $repo "LICENSES"
    if (Test-Path -LiteralPath $licenseDir) {
        Copy-Item -LiteralPath $licenseDir -Destination (Join-Path $stage "LICENSES") -Recurse
    }

    $vcLicense = "C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\Licenses\1033\Redist.txt"
    if (Test-Path -LiteralPath $vcLicense) {
        Copy-Item -LiteralPath $vcLicense `
            -Destination (Join-Path $stage "LICENSES\Microsoft-VC-Runtime-Redist.txt") -Force
    }

    Remove-Item -LiteralPath $zipPath -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $shaPath -Force -ErrorAction SilentlyContinue
    Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zipPath -CompressionLevel Optimal

    $hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $zipName" | Set-Content -LiteralPath $shaPath -Encoding ascii

    Write-Host ""
    Write-Host "Package: $zipPath" -ForegroundColor Green
    Write-Host "SHA-256: $hash" -ForegroundColor Green
    Write-Host "Layout:  Ruse\Ruse.exe, Ruse\dotnet\<shared frameworks>, Ruse\Localization\<culture>, README.md, LICENSE, THIRD-PARTY-NOTICES.md, PRIVACY.md, LICENSES\, docs\"
}
finally {
    Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
}
