# Builds MetroCIM Release and packages dist\Export-Setup.exe with NSIS.
$ErrorActionPreference = 'Stop'

function Expand-LongPath {
    param([Parameter(Mandatory)][string]$Path)

    $full = [System.IO.Path]::GetFullPath($Path)
    $missing = New-Object System.Collections.Generic.List[string]
    $probe = $full
    while (-not [System.IO.Directory]::Exists($probe) -and -not [System.IO.File]::Exists($probe)) {
        $name = [System.IO.Path]::GetFileName($probe)
        if ([string]::IsNullOrEmpty($name)) {
            return $full
        }

        $missing.Insert(0, $name)
        $parent = [System.IO.Path]::GetDirectoryName($probe)
        if ([string]::IsNullOrEmpty($parent) -or $parent -eq $probe) {
            return $full
        }

        $probe = $parent
    }

    if (-not ('MetroCimLongPath' -as [type])) {
        Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
using System.Text;
public static class MetroCimLongPath {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetLongPathName(string shortPath, StringBuilder buffer, uint bufferSize);
    public static string Expand(string path) {
        var buffer = new StringBuilder(1024);
        uint length = GetLongPathName(path, buffer, (uint)buffer.Capacity);
        return length == 0 ? path : buffer.ToString();
    }
}
'@
    }

    $long = [MetroCimLongPath]::Expand($probe)
    foreach ($part in $missing) {
        $long = [System.IO.Path]::Combine($long, $part)
    }

    return $long
}

$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src\MetroCIM\MetroCIM.csproj'
$releaseDir = Join-Path $repo 'src\MetroCIM\bin\Release'
$dist = Join-Path $repo 'dist'
$tempRoot = Expand-LongPath ([System.IO.Path]::GetTempPath())
$stage = Join-Path $tempRoot 'MetroCIM-Setup-Staging'
$setupBuilt = Join-Path $tempRoot 'MetroCIM-Setup.exe'
$setupExe = Join-Path $dist 'Export-Setup.exe'

Write-Host "Building MetroCIM Release..."
& dotnet build $project -c Release --nologo
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

if (-not (Test-Path -LiteralPath (Join-Path $releaseDir 'MetroCIM.dll'))) {
    throw "Release build did not produce $releaseDir\MetroCIM.dll."
}

if (Test-Path -LiteralPath $stage) {
    Remove-Item -LiteralPath $stage -Recurse -Force
}

New-Item -ItemType Directory -Force -Path $stage | Out-Null
New-Item -ItemType Directory -Force -Path $dist | Out-Null

Copy-Item -LiteralPath (Join-Path $releaseDir 'MetroCIM.addin') -Destination (Join-Path $stage 'MetroCIM.addin') -Force

$payload = @(Get-ChildItem -LiteralPath $releaseDir -File | Where-Object {
    $_.Extension -in '.dll', '.json' -and $_.Name -notlike 'RevitAPI*'
})
foreach ($file in $payload) {
    Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $stage $file.Name) -Force
}

$dll = Join-Path $stage 'MetroCIM.dll'
$version = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($dll).FileVersion
if ([string]::IsNullOrWhiteSpace($version)) {
    $version = '1.0.0.0'
}

$parts = @($version.Split('.') | Where-Object { $_ -match '^\d+$' })
while ($parts.Count -lt 4) {
    $parts += '0'
}

$version = ($parts | Select-Object -First 4) -join '.'
$includeJson = @(Get-ChildItem -LiteralPath $stage -Filter '*.json' -File).Count -gt 0

$makensis = @(
    (Join-Path ${env:ProgramFiles(x86)} 'NSIS\makensis.exe')
    (Join-Path $env:ProgramFiles 'NSIS\makensis.exe')
    (Join-Path $env:LOCALAPPDATA 'NSIS\makensis.exe')
) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1

if (-not $makensis) {
    $command = Get-Command makensis -ErrorAction SilentlyContinue
    if ($command) {
        $makensis = $command.Source
    }
}

if (-not $makensis) {
    throw "NSIS was not found. Install NSIS, then run this script again."
}

if (Test-Path -LiteralPath $setupBuilt) {
    Remove-Item -LiteralPath $setupBuilt -Force
}

$nsi = Join-Path $PSScriptRoot 'Export.nsi'
$nsisArgs = @(
    "/DPRODUCT_VERSION=$version"
    "/DSTAGE=$stage"
    "/DOUTFILE=$setupBuilt"
)
if ($includeJson) {
    $nsisArgs += '/DINCLUDE_JSON'
}

$nsisArgs += $nsi
Write-Host "Packaging $setupExe..."
& $makensis @nsisArgs
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

if (-not (Test-Path -LiteralPath $setupBuilt)) {
    throw "NSIS did not write $setupBuilt."
}

Copy-Item -LiteralPath $setupBuilt -Destination $setupExe -Force
$previousSetup = Join-Path $dist 'MetroCIM-Setup.exe'
if (Test-Path -LiteralPath $previousSetup) {
    Remove-Item -LiteralPath $previousSetup -Force
}

$item = Get-Item -LiteralPath $setupExe
Write-Host ("Setup written: {0} ({1:N0} KB)" -f $item.FullName, ($item.Length / 1KB))
