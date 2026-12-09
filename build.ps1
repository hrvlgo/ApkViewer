param([string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
[xml]$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'app.manifest') -Raw
[version]$version = $manifest.assembly.assemblyIdentity.version
if ($version.Revision -lt 0) { throw 'app.manifest must contain a four-part assembly version.' }
$releaseVersion = if ($version.Revision -eq 0) { $version.ToString(3) } else { $version.ToString() }
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path (Join-Path $PSScriptRoot 'release') $releaseVersion
}

$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (!(Test-Path "$framework\csc.exe")) { $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
New-Item -Path $OutputDirectory -ItemType Directory -Force | Out-Null
$target = Join-Path (Resolve-Path $OutputDirectory) 'ApkViewer.exe'
$stage = Join-Path (Resolve-Path $OutputDirectory) ([Guid]::NewGuid().ToString('N'))
Push-Location $PSScriptRoot
try {
    New-Item -Path $stage -ItemType Directory | Out-Null
    $versionSource = Join-Path $stage 'BuildVersion.cs'
    @"
using System.Reflection;
[assembly: AssemblyVersion("$version")]
[assembly: AssemblyFileVersion("$version")]
[assembly: AssemblyInformationalVersion("$releaseVersion")]
"@ | Set-Content -LiteralPath $versionSource -Encoding ASCII
    $built = Join-Path $stage 'ApkViewer.exe'
    & "$framework\csc.exe" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 "/out:$built" /win32manifest:app.manifest /win32icon:ApkViewer.ico /resource:ApkViewer.ico,ApkViewer.ico /resource:MainWindow.xaml,MainWindow.xaml /resource:third_party\libwebp\dwebp.exe,dwebp.exe /resource:third_party\libwebp\COPYING,libwebp.COPYING /resource:third_party\libwebp\PATENTS,libwebp.PATENTS "/r:$framework\WPF\WindowsBase.dll" "/r:$framework\WPF\PresentationCore.dll" "/r:$framework\WPF\PresentationFramework.dll" "/r:$framework\System.Xaml.dll" "/r:$framework\System.IO.Compression.dll" "/r:$framework\System.IO.Compression.FileSystem.dll" "/r:$framework\System.Xml.Linq.dll" Program.cs AndroidTools.cs ApkIcon.cs $versionSource
    if ($LASTEXITCODE -ne 0) { throw "C# compiler exited with code $LASTEXITCODE" }
    Move-Item -LiteralPath $built -Destination $target -Force
    Write-Output $target
} finally {
    Pop-Location
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}

