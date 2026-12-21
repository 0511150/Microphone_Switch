$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
$compiler = Join-Path $framework 'csc.exe'
$output = Join-Path $PSScriptRoot 'MicrophoneSwitch.exe'
$audioLibrary = Join-Path $PSScriptRoot 'vendor\NAudio\lib\net35\NAudio.dll'
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 "/out:$output" /reference:System.dll /reference:System.Core.dll /reference:System.Xaml.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll "/reference:$audioLibrary" "/resource:$audioLibrary,NAudio.dll" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\PresentationFramework.dll" "/reference:$wpf\WindowsBase.dll" (Join-Path $PSScriptRoot 'MicrophoneSwitch.cs') (Join-Path $PSScriptRoot 'AudioRouting.cs')
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
Get-Item $output | Select-Object Name, Length
