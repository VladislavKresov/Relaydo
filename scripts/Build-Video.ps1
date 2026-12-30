[CmdletBinding()]
param([string]$Destination = (Join-Path $PSScriptRoot '../artifacts/video'))
$ErrorActionPreference = 'Stop'
$vswhere = "${env:ProgramFiles(x86)}/Microsoft Visual Studio/Installer/vswhere.exe"
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Install Visual Studio C++ x64 build tools and Windows SDK.' }
Import-Module "$vs/Common7/Tools/Microsoft.VisualStudio.DevShell.dll"
Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null
$out = New-Item -ItemType Directory -Force $Destination
$src = Join-Path $PSScriptRoot '../src/Relaydo.Platform.Desktop/Windows/Video.cpp'
$audio = Join-Path $PSScriptRoot '../src/Relaydo.Platform.Desktop/Windows/Audio.cpp'
Push-Location $out.FullName
try {
    & cl.exe /nologo /std:c++17 /EHsc /O2 /MT /LD /guard:cf $src $audio /link /out:Relaydo.Video.dll mfplat.lib mfuuid.lib wmcodecdspuuid.lib ole32.lib oleaut32.lib uuid.lib
    if ($LASTEXITCODE) { throw 'Windows video bridge compilation failed.' }
} finally { Pop-Location }
