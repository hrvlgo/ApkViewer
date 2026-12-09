param([string]$OutputDirectory = (Join-Path $PSScriptRoot 'bin'))
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (!(Test-Path "$framework\csc.exe")) { $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
New-Item -Path $OutputDirectory -ItemType Directory -Force | Out-Null
$target = Join-Path (Resolve-Path $OutputDirectory) 'ApkViewer.exe'
Push-Location $PSScriptRoot
try {
    & "$framework\csc.exe" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 "/out:$target" /win32manifest:app.manifest /win32icon:ApkViewer.ico /resource:MainWindow.xaml,MainWindow.xaml /resource:third_party\libwebp\dwebp.exe,dwebp.exe /resource:third_party\libwebp\COPYING,libwebp.COPYING /resource:third_party\libwebp\PATENTS,libwebp.PATENTS "/r:$framework\WPF\WindowsBase.dll" "/r:$framework\WPF\PresentationCore.dll" "/r:$framework\WPF\PresentationFramework.dll" "/r:$framework\System.Xaml.dll" "/r:$framework\System.IO.Compression.dll" "/r:$framework\System.IO.Compression.FileSystem.dll" "/r:$framework\System.Xml.Linq.dll" Program.cs AndroidTools.cs ApkIcon.cs
    if ($LASTEXITCODE -ne 0) { throw "C# compiler exited with code $LASTEXITCODE" }
    Write-Output $target
} finally { Pop-Location }

