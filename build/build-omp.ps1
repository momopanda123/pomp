<#
.SYNOPSIS
    Build POMP's patched Windows x64 omp engine from the upstream v19.4.10 tag.
.DESCRIPTION
    Requires Git, Bun >= 1.4.4, Rust/Cargo (MSVC x64), and Visual Studio C++ tools
    (including the CMake/Ninja components used by upstream's native build).
    Clones the exact pinned commit into a fresh ignored work directory, applies
    engines/omp/pomp-v19.4.10.patch, installs from the pinned Bun lockfile,
    and builds the Windows native addon and release-style Windows x64 executable.
    Only after a successful build copies the executable and the tag's verified
    notices (the text `omp --license` prints: the OMP license, then the CLI's
    and the native addon's THIRD-PARTY-NOTICES.txt) as THIRD-PARTY-NOTICES.txt
    to artifacts/engines/omp/19.4.10/ by default, and rewrites
    src/Pomp.Core/Features/OmpProviderCatalog.g.cs (the sign-in entries POMP cannot
    ask the engine about) from the compiled rules the executable was built from.
    Prints the SHA-256 and size to pin in engines/omp/engine.props before VSIX
    packaging. No binary hash is assumed before the first successful build.
.PARAMETER OutputPath
    Destination for omp.exe; defaults to artifacts/engines/omp/19.4.10/omp.exe.
    Notices always go beside the executable (VSIX packaging expects the default
    directory, even when build/build.ps1 -OmpExe uses another executable path).
.PARAMETER BunPath
    Optional full path to bun.exe when Bun is not on PATH.
.PARAMETER CargoBinPath
    Optional directory containing cargo.exe and rustc.exe when not on PATH.
    If rustup was installed in a custom location, also export CARGO_HOME and
    RUSTUP_HOME in this shell before calling the recipe.
.EXAMPLE
    .\build\build-omp.ps1
.EXAMPLE
    .\build\build-omp.ps1 -BunPath C:\tools\bun.exe -CargoBinPath C:\tools\cargo\bin
#>
[CmdletBinding()]
param(
    [string]$OutputPath,
    [string]$BunPath,
    [string]$CargoBinPath
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$version = '19.4.10'
$commit = 'ef465a626f142ab7c31f812dae4a510193e31a6c'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$engineDir = Join-Path $repo 'engines\omp'
$patch = Join-Path $engineDir "pomp-v$version.patch"
$props = [xml](Get-Content -LiteralPath (Join-Path $engineDir 'engine.props') -Raw)
if ($props.Project.PropertyGroup.PompOmpVersion -ne $version) {
    throw "engine.props must pin omp $version before building this source patch."
}
if (-not (Test-Path -LiteralPath $patch -PathType Leaf)) { throw "Missing source patch: $patch" }

if ($BunPath) {
    $BunPath = (Resolve-Path -LiteralPath $BunPath).ProviderPath
    if (-not (Test-Path -LiteralPath $BunPath -PathType Leaf)) { throw "Not an executable: $BunPath" }
    $env:PATH = "$(Split-Path $BunPath -Parent);$env:PATH"
}
if ($CargoBinPath) {
    $CargoBinPath = (Resolve-Path -LiteralPath $CargoBinPath).ProviderPath
    $env:PATH = "$CargoBinPath;$env:PATH"
}
foreach ($tool in @('git', 'bun', 'cargo', 'rustc')) {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "$tool is required on PATH." }
}
if (-not (Get-Command 'bun.exe' -ErrorAction SilentlyContinue)) { throw 'Windows x64 bun.exe is required.' }
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) {
    throw 'vswhere.exe not found. Install Visual Studio with Desktop development with C++.'
}
$vsInstall = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if ($LASTEXITCODE -ne 0 -or -not $vsInstall) {
    throw 'Visual Studio C++ x64 build tools not found (Microsoft.VisualStudio.Component.VC.Tools.x86.x64).'
}

# An explicit full path avoids a different working directory changing the destination.
if (-not $OutputPath) { $OutputPath = Join-Path $repo "artifacts\engines\omp\$version\omp.exe" }
$OutputPath = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath))
$destDir = Split-Path $OutputPath -Parent
$workParent = Join-Path $repo 'artifacts\engines\omp'
New-Item -ItemType Directory -Path $workParent -Force | Out-Null
$work = Join-Path $workParent ('b-' + [Guid]::NewGuid().ToString('N').Substring(0, 12))

function Invoke-Native([string]$name, [string[]]$arguments, [string]$directory) {
    Write-Host "[$directory] $name $($arguments -join ' ')"
    Push-Location $directory
    $priorPreference = $ErrorActionPreference
    # PowerShell 5.1 can turn native stderr into terminating ErrorRecords.
    $ErrorActionPreference = 'Continue'
    try {
        & $name @arguments
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $priorPreference
        Pop-Location
    }
    if ($code -ne 0) { throw "$name exited $code" }
}

# Keep the work directory on failure for diagnostics, never package partial output.
try {
    Invoke-Native 'git' @('-c', 'core.autocrlf=false', 'clone', '--depth', '1', '--single-branch', '--branch', "v$version", 'https://github.com/can1357/oh-my-pi.git', $work) $workParent
    $actual = (& git -C $work rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $actual -ne $commit) {
        throw "Unexpected upstream commit: $actual (expected $commit)"
    }
    Invoke-Native 'git' @('-C', $work, 'apply', '--check', $patch) $repo
    Invoke-Native 'git' @('-C', $work, 'apply', $patch) $repo

    # Since 18.13 the tag has no top-level notices file: the executable embeds the OMP license and the notices of the CLI
    # and of the native addon, and `omp --license` prints them (packages/coding-agent/src/cli/license.ts). Compose the
    # same text from the tag and check it against the separately pinned digest, not the changed executable's digest.
    $notices = Join-Path $work 'THIRD-PARTY-NOTICES.txt'
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    $sections = @('packages\coding-agent\LICENSE', 'packages\coding-agent\THIRD-PARTY-NOTICES.txt', 'packages\natives\THIRD-PARTY-NOTICES.txt') |
        ForEach-Object { [IO.File]::ReadAllText((Join-Path $work $_), $utf8).TrimEnd() }
    [IO.File]::WriteAllText($notices, "OMP License and Third-Party Notices`n`n" + ($sections -join "`n`n") + "`n", $utf8)
    $noticeHash = (Get-FileHash -LiteralPath $notices -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($noticeHash -ne $props.Project.PropertyGroup.PompOmpNoticesSha256.ToLowerInvariant()) {
        throw "Composed THIRD-PARTY-NOTICES.txt SHA-256 mismatch: $noticeHash"
    }

    Invoke-Native 'bun' @('install', '--frozen-lockfile') $work
    # Since 19.x a Windows host builds its one addon through upstream's local Cargo/N-API path (Bazel only
    # cross-builds from Linux/macOS), and the file carries no ISA suffix: pi_natives.win32-x64.node. With
    # RUSTFLAGS unset, upstream's script pins the flags it ships with (static CRT, x86-64-v2 floor, so x64
    # hosts without AVX2 load the addon); a value inherited from this shell would replace them.
    $addon = Join-Path $work 'packages\natives\native\pi_natives.win32-x64.node'
    Remove-Item -LiteralPath $addon -Force -ErrorAction SilentlyContinue
    $previousProfile = $env:OMP_NATIVE_CARGO_PROFILE
    $previousRustFlags = $env:RUSTFLAGS
    $env:OMP_NATIVE_CARGO_PROFILE = 'ci'
    $env:RUSTFLAGS = $null
    try {
        Invoke-Native 'bun' @('run', 'build:native') $work
    }
    finally {
        $env:OMP_NATIVE_CARGO_PROFILE = $previousProfile
        $env:RUSTFLAGS = $previousRustFlags
    }
    if (-not (Test-Path -LiteralPath $addon -PathType Leaf)) {
        throw "Patched native addon was not built: $addon"
    }
    # The catalog compiler uses the native Windows path helpers. Regenerate its bundled OAuth rules after the addon exists.
    Invoke-Native 'bun' @('run', 'gen:compat') $work
    # What POMP has to know about the sign-in entries and cannot ask the engine, from the same compiled rules as the executable.
    $catalog = Join-Path $work 'OmpProviderCatalog.g.cs'
    Invoke-Native 'bun' @((Join-Path $repo 'build\omp-providers.mjs'), (Join-Path $work 'packages\catalog\src\compat\rules.json'), $version, $catalog) $work
    Invoke-Native 'bun' @('scripts/ci-release-build-binaries.ts', '--targets', 'win32-x64') $work
    $built = Join-Path $work 'packages\coding-agent\binaries\omp-windows-x64.exe'
    if (-not (Test-Path -LiteralPath $built -PathType Leaf)) {
        throw "Release build did not produce $built"
    }
    New-Item -ItemType Directory -Path $destDir -Force | Out-Null
    Copy-Item -LiteralPath $built -Destination $OutputPath -Force
    Copy-Item -LiteralPath $notices -Destination (Join-Path $destDir 'THIRD-PARTY-NOTICES.txt') -Force
    $catalogTarget = Join-Path $repo 'src\Pomp.Core\Features\OmpProviderCatalog.g.cs'
    $catalogText = [IO.File]::ReadAllText($catalog)
    # A checkout may have turned the line ends into CRLF: only a change of the rows counts.
    $catalogChanged = -not (Test-Path -LiteralPath $catalogTarget -PathType Leaf) -or ([IO.File]::ReadAllText($catalogTarget) -replace "`r", '') -cne ($catalogText -replace "`r", '')
    if ($catalogChanged) { [IO.File]::WriteAllText($catalogTarget, $catalogText, (New-Object System.Text.UTF8Encoding($false))) }
    $output = Get-Item -LiteralPath $OutputPath
    $hash = (Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "Built $($output.FullName)"
    Write-Host "PompOmpSize=$($output.Length)"
    Write-Host "PompOmpSha256=$hash"
    Write-Host "PompOmpNoticesSha256=$noticeHash"
    if ($catalogChanged) { Write-Host "Sign-in entries changed: review the diff of $catalogTarget (entries added, removed, or stored elsewhere)." }
}
catch {
    Write-Warning "Build failed; source and intermediate files retained at $work"
    throw
}
