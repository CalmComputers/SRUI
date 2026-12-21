# Builds every native DLL the .NET projects need, into native/out/:
#
#   cosmos.dll  — miniaudio + cosmos DSP + opus stack (CMake, MSVC cl)
#   prism.dll   — speech/braille via Prism (CMake, clang-cl: needs C23/C++23,
#                 which MSVC cl cannot compile; MinGW lacks the ATL and
#                 C++/WinRT headers the Windows backends need)
#   phonon.dll  — Steam Audio, shipped as a prebuilt binary
#   SDL3.dll    — prebuilt (native/prebuilt/); replace from an official
#                 SDL release to upgrade
#
# The DLLs are optimized C/C++ regardless of the .NET configuration, so
# there is one output directory, not a debug/release pair.
#
# Needs Visual Studio (any edition, or Build Tools) with the C++ workload
# and its "C++ Clang tools for Windows" component, and a Windows 10/11 SDK.
# Each tool is found in this order: its env var, then for cmake and ninja
# the PATH, then the newest Visual Studio that vswhere reports (which
# carries all four, CMake and Ninja with its CMake component). A cmake
# older than 4.1 is passed over: prism asks clang-cl for C23, and 3.31,
# the one Visual Studio 2022 carries, does not know how; MSYS2's or
# Kitware's current release does.
#   SRUI_CMAKE    — cmake.exe (4.1+)
#   SRUI_NINJA    — ninja.exe
#   SRUI_CLANG_CL — clang-cl.exe (Visual Studio's own; the PATH is not
#                   searched, since MSYS2's would pass for it)
#   SRUI_VCVARS   — vcvars64.bat
#   PRISM_MIDL    — midl.exe (default: newest Windows Kits 10 x64 midl,
#                   which vcvars lets find cl.exe for the NVDA stub)

$ErrorActionPreference = 'Stop'

$native = $PSScriptRoot

# The newest Visual Studio with the x64 C++ tools, Build Tools included.
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = $null
if (Test-Path $vswhere) {
    $vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath |
        Select-Object -First 1
}

# The first candidate that is set and exists, else a refusal that says
# what to install or which variable to set.
function Find-Tool($name, $variable, [string[]]$candidates) {
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path $candidate)) { return $candidate }
    }
    throw "$name not found: install Visual Studio's C++ workload with its Clang tools, or set $variable"
}

function On-Path($exe) { (Get-Command $exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source }

function In-Vs($relative) { if ($vs) { Join-Path $vs $relative } }

$vsCMake = 'Common7\IDE\CommonExtensions\Microsoft\CMake'
function CMake-Version($exe) {
    $line = & $exe --version 2>$null | Select-Object -First 1
    if ($line -match '(\d+\.\d+(\.\d+)?)') { [version]$Matches[1] }
}

$cmakeCandidates = @($env:SRUI_CMAKE, (On-Path 'cmake.exe'), (In-Vs "$vsCMake\CMake\bin\cmake.exe")) |
    Where-Object { $_ -and (Test-Path $_) }
$cmake = $cmakeCandidates | Where-Object { (CMake-Version $_) -ge [version]'4.1' } | Select-Object -First 1
if (-not $cmake) {
    $seen = ($cmakeCandidates | ForEach-Object { "$_ ($(CMake-Version $_))" }) -join ', '
    throw "cmake 4.1 or later not found (seen: $(if ($seen) { $seen } else { 'none' })): install a current CMake or set SRUI_CMAKE"
}
$ninja = Find-Tool 'ninja.exe' 'SRUI_NINJA' @($env:SRUI_NINJA, (On-Path 'ninja.exe'), (In-Vs "$vsCMake\Ninja\ninja.exe"))
$clangCl = Find-Tool 'clang-cl.exe' 'SRUI_CLANG_CL' @($env:SRUI_CLANG_CL, (In-Vs 'VC\Tools\Llvm\x64\bin\clang-cl.exe'))
$vcvars = Find-Tool 'vcvars64.bat' 'SRUI_VCVARS' @($env:SRUI_VCVARS, (In-Vs 'VC\Auxiliary\Build\vcvars64.bat'))
Write-Host "cmake:    $cmake"
Write-Host "ninja:    $ninja"
Write-Host "clang-cl: $clangCl"
Write-Host "vcvars:   $vcvars"

# Newest installed Windows Kits 10 x64 midl.exe unless overridden.
$midl = $env:PRISM_MIDL
if (-not $midl) {
    $kits = 'C:\Program Files (x86)\Windows Kits\10\bin'
    $midl = Get-ChildItem $kits -Directory |
        Where-Object { $_.Name -like '10.*' } |
        Sort-Object Name -Descending |
        ForEach-Object { Join-Path $_.FullName 'x64\midl.exe' } |
        Where-Object { Test-Path $_ } |
        Select-Object -First 1
    if (-not $midl) { throw 'midl.exe not found; install a Windows 10/11 SDK or set PRISM_MIDL' }
}

# Sources — siblings of this script.
$cosmosSrc = Join-Path $native 'cosmos'
$phononDir = Join-Path $native 'phonon'
$prismSrc = Join-Path $native 'prism'

$out = Join-Path $native 'out'
$buildRoot = Join-Path $native 'build'
New-Item -ItemType Directory -Force $out | Out-Null
New-Item -ItemType Directory -Force $buildRoot | Out-Null

# CMake wants forward slashes in cache paths; cmd wants scripts quoted.
# A batch file keeps the vcvars environment across every step.
function Fwd($path) { "$path" -replace '\\', '/' }

$lldLink = Join-Path (Split-Path -Parent $clangCl) 'lld-link.exe'
$cosmosBuild = Join-Path $buildRoot 'cosmos'
$prismBuild = Join-Path $buildRoot 'prism'

$bat = Join-Path $buildRoot 'build-native.bat'
$lines = @(
    '@echo off'
    ':: vcvars calls vswhere by name, and says so when it is not on the PATH'
    "set `"PATH=%PATH%;$(Split-Path -Parent $vswhere)`""
    "call `"$vcvars`" >nul || exit /b 1"
    ':: cosmos — MSVC cl via Ninja'
    "`"$cmake`" -S `"$(Fwd $cosmosSrc)`" -B `"$(Fwd $cosmosBuild)`" -G Ninja -DCMAKE_BUILD_TYPE=Release `"-DCMAKE_MAKE_PROGRAM=$(Fwd $ninja)`" || exit /b 1"
    "`"$cmake`" --build `"$(Fwd $cosmosBuild)`" || exit /b 1"
    ':: prism — clang-cl (MSVC ABI, real SDK headers)'
    "`"$cmake`" -S `"$(Fwd $prismSrc)`" -B `"$(Fwd $prismBuild)`" -G Ninja -DCMAKE_BUILD_TYPE=Release `"-DCMAKE_C_COMPILER=$(Fwd $clangCl)`" `"-DCMAKE_CXX_COMPILER=$(Fwd $clangCl)`" `"-DCMAKE_LINKER=$(Fwd $lldLink)`" `"-DCMAKE_CXX_FLAGS=/EHsc`" `"-DCMAKE_MAKE_PROGRAM=$(Fwd $ninja)`" -DPRISM_ENABLE_TESTS=OFF -DPRISM_ENABLE_DEMOS=OFF -DPRISM_ENABLE_GDEXTENSION=OFF `"-DMIDL_COMPILER=$(Fwd $midl)`" || exit /b 1"
    "`"$cmake`" --build `"$(Fwd $prismBuild)`" || exit /b 1"
)
Set-Content -Path $bat -Value ($lines -join "`r`n") -Encoding ascii

& cmd /C $bat
if ($LASTEXITCODE -ne 0) { throw "native build failed (exit $LASTEXITCODE)" }

# Stage everything into out/.
Copy-Item (Join-Path $cosmosBuild 'cosmos.dll') $out -Force

$prismDll = @('prism.dll', 'libprism.dll') |
    ForEach-Object { Join-Path $prismBuild $_ } |
    Where-Object { Test-Path $_ } |
    Select-Object -First 1
if (-not $prismDll) { throw 'built prism DLL not found in build dir' }
Copy-Item $prismDll (Join-Path $out 'prism.dll') -Force

Copy-Item (Join-Path $phononDir 'phonon.dll') $out -Force
Copy-Item (Join-Path $native 'prebuilt\SDL3.dll') $out -Force

Write-Host "native DLLs staged in $out"
