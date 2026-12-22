param(
    [string]$OutDir = "$PSScriptRoot\bin\x64"
)

$ErrorActionPreference = "Stop"

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) {
    throw "vswhere.exe not found; Visual Studio 2022 Build Tools required to build FluentMonitor.TaskbarTap.dll"
}

$vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vsPath) {
    throw "MSVC x64 toolset not found in Visual Studio installation"
}

$vcvars = Join-Path $vsPath "VC\Auxiliary\Build\vcvars64.bat"
if (-not (Test-Path $vcvars)) {
    throw "vcvars64.bat not found at $vcvars"
}

New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
$srcMain = Join-Path $PSScriptRoot "TaskbarTap.cpp"
$srcClock = Join-Path $PSScriptRoot "TapClock.cpp"
$srcSep = Join-Path $PSScriptRoot "TapSeparators.cpp"
$def = Join-Path $PSScriptRoot "TaskbarTap.def"
$outDll = Join-Path $OutDir "FluentMonitor.TaskbarTap.dll"
$objDir = Join-Path $OutDir "obj"
New-Item -ItemType Directory -Path $objDir -Force | Out-Null

$cmd = "`"$vcvars`" >nul && cl /nologo /O2 /MT /EHsc /std:c++20 /utf-8 /bigobj /W3 /LD `"$srcMain`" `"$srcClock`" `"$srcSep`" /Fo`"$objDir\\`" /Fe`"$outDll`" /link /DEF:`"$def`" ole32.lib oleaut32.lib runtimeobject.lib advapi32.lib user32.lib shell32.lib shlwapi.lib propsys.lib"
cmd /c $cmd
if ($LASTEXITCODE -ne 0) {
    throw "cl.exe failed with exit code $LASTEXITCODE"
}

Get-Item $outDll | Select-Object FullName, Length, LastWriteTime
