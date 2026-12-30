# Windows x64, MSVC, Windows SDK, D3D11 video processor and hardware H.264 encoder.
# Run locally from PowerShell 7. Build an isolated bridge with synthetic input only.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$source = "$root/src/Relaydo.Platform.Desktop/Windows"
$tests = "$root/tests/Relaydo.Video.Native"
$work = "$root/artifacts/dx14/native"
$local = New-Item -ItemType Directory -Force "$work/src/Relaydo.Platform.Desktop/Windows"
$tools = New-Item -ItemType Directory -Force "$work/scripts"
$outDir = New-Item -ItemType Directory -Force "$work/out"

Copy-Item "$PSScriptRoot/Build-Video.ps1" -Destination $tools -Force
Copy-Item "$source/DesktopPointer.hlsl", "$tests/SyntheticSource.h" -Destination $local -Force
'// No audio in this test.' | Set-Content "$local/Audio.cpp" -Encoding UTF8

# Leave the production cursor parser, compositor, NV12 conversion and codecs intact.
# Fail if the input code has moved so that this can never silently test real capture.
$header = Get-Content "$source/DesktopCapture.h" -Raw
function Replace-CaptureRegion([string]$Start, [string]$End, [string]$Replacement) {
    $from = $script:header.IndexOf($Start, [StringComparison]::Ordinal)
    $to = $script:header.IndexOf($End, [StringComparison]::Ordinal)
    if ($from -lt 0 -or $to -le $from) { throw "Unexpected DesktopCapture.h near $Start" }
    $script:header = $script:header.Substring(0,$from) + $Replacement + [Environment]::NewLine + $script:header.Substring($to)
}
Replace-CaptureRegion '    ComPtr<IDXGIOutputDuplication>' '    ComPtr<ID3D11Texture2D> original' '#include "SyntheticSource.h"'
Replace-CaptureRegion '        ComPtr<IDXGIOutput1> output;' '        check(D3D11CreateDevice' '        check(factory->EnumAdapters1(0,&adapter));'
Replace-CaptureRegion '        check(output->DuplicateOutput' '        D3D11_TEXTURE2D_DESC desc{};' '        syntheticSize();'
Replace-CaptureRegion '        check(device->CreateBuffer(&b' '        if (!shape.Width ||' @'
        check(device->CreateBuffer(&b,nullptr,&params));
        syntheticSetup(desc);
    }

    void updateShape(UINT bytes) {
        std::vector<BYTE> buffer(bytes,255);
'@
Replace-CaptureRegion '    void update() {' '        compose();' @'
    void update() {
        if (!syntheticFrame()) return;
'@

$bridge = Get-Content "$source/Video.cpp" -Raw
if (($header + $bridge) -match 'DuplicateOutput|GetFramePointerShape|AcquireNextFrame|EnumOutputs|GetSystemMetrics|duplication->|GetDC\(|BitBlt') {
    throw 'Unexpected desktop API left in the test build'
}
$header | Set-Content "$local/DesktopCapture.h" -Encoding UTF8
$bridge += @'

API UINT video_test_rate(Codec* codec) { return codec->rate; }
API void video_test_row(BYTE* dest,const BYTE* y,const BYTE* uv,UINT width) { nv12Row(dest,y,uv,width); }
'@
$bridge | Set-Content "$local/Video.cpp" -Encoding UTF8
& "$tools/Build-Video.ps1" -Destination "$outDir"
Push-Location $outDir
try {
    & cl.exe /nologo /std:c++17 /EHsc /O2 /MT "$tests/VideoTest.cpp" /link /out:VideoTest.exe Video.lib winmm.lib
    if ($LASTEXITCODE) { throw 'Video test compilation failed' }
    & "$outDir/VideoTest.exe"
    if ($LASTEXITCODE) { throw 'Synthetic hardware video test failed' }
} finally { Pop-Location }
