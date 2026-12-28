[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^(win|linux|osx)-(x64|arm64)$')]
    [string] $RuntimeIdentifier,

    [string] $OutputDirectory,

    [ValidatePattern('^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-(alpha|beta|rc)\.(0|[1-9][0-9]*))?$')]
    [string] $Version
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $projectRoot 'src/Relaydo.Desktop/Relaydo.Desktop.fsproj'
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $projectRoot "artifacts/desktop/$RuntimeIdentifier"
}
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)

$publishArguments = @('publish', $project, '-c', 'Release', '-r', $RuntimeIdentifier, '-o', $destination)
if ($RuntimeIdentifier -eq 'win-x64' -and $IsWindows) {
    & (Join-Path $PSScriptRoot 'Build-Video.ps1')
    $publishArguments += '-p:RelaydoVideo=true'
}
if ($Version) {
    $publishArguments += "-p:Version=$Version"
}
dotnet @publishArguments
if ($LASTEXITCODE -ne 0) {
    throw "Relaydo publish failed ($LASTEXITCODE)."
}

$fileName = if ($RuntimeIdentifier.StartsWith('win-')) { 'Relaydo.exe' } else { 'Relaydo' }
$executable = Join-Path $destination $fileName
if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
    throw "Relaydo executable was not published: $executable"
}

Write-Host "Relaydo package: $executable"
