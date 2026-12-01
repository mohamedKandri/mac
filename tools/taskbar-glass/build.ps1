# Builds TaskbarGlass.dll (the part of the glass taskbar that runs inside Explorer) into ..\..\Native\TaskbarGlass.dll,
# which MacShell.csproj embeds in the exe. Needs the Visual Studio C++ Build Tools (x64) and the Windows SDK.
# The built DLL is committed, so a PC without the C++ tools can still publish MacShell.
# -Test <path>: a test build (also treats an element named "TaskbarBackgroundTest" as a taskbar background) to <path>.
param([string]$Test)
$ErrorActionPreference = 'Stop'
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'Visual Studio C++ Build Tools (x64) not found.' }
$env:PATH = "$(Split-Path $vswhere);$env:PATH"   # vcvars64.bat calls vswhere itself
$obj = "$PSScriptRoot\obj"
New-Item -ItemType Directory -Force $obj | Out-Null
$out = if ($Test) { $Test } else { (Resolve-Path "$PSScriptRoot\..\..\Native").Path + '\TaskbarGlass.dll' }
$define = if ($Test) { '/DGLASS_TEST' } else { '' }

# /MT: the C runtime is linked in, so Explorer needs nothing extra. /EHsc: C++ exceptions (none are thrown on purpose).
$cmd = "`"$vs\VC\Auxiliary\Build\vcvars64.bat`" >nul && cl /nologo /O2 /MT /EHsc /std:c++17 /W4 /LD $define " +
    "/Fo`"$obj\\`" `"$PSScriptRoot\TaskbarGlass.cpp`" /link /DEF:`"$PSScriptRoot\TaskbarGlass.def`" " +
    "/OUT:`"$out`" /IMPLIB:`"$obj\TaskbarGlass.lib`" runtimeobject.lib ole32.lib oleaut32.lib user32.lib"
# Through a .bat file: cmd's quote handling mangles a long quoted /c line, and this way the errors are printed.
Set-Content "$obj\build.bat" "@$cmd 2>&1" -Encoding ascii
& cmd /c "$obj\build.bat" | ForEach-Object { Write-Host $_ }
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
Write-Host "Done: $out"
