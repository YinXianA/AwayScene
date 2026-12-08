param([string]$OutputPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'VideoGuard.exe'))
$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
$wpf = Join-Path (Split-Path -Parent $compiler) 'WPF'
$references = @('PresentationFramework.dll','PresentationCore.dll','WindowsBase.dll','WindowsFormsIntegration.dll') | ForEach-Object { '/r:' + (Join-Path $wpf $_) }
$sources = Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs' -File | Select-Object -ExpandProperty FullName
$manifest = Join-Path $PSScriptRoot 'VideoGuard.manifest'
$xaml = Join-Path $PSScriptRoot 'SettingsWindow.xaml'
$icon = Join-Path $PSScriptRoot 'VideoGuard.ico'
& $compiler /nologo /target:winexe /platform:x86 /optimize+ /codepage:65001 /warn:4 /warnaserror+ /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Xaml.dll @references "/win32manifest:$manifest" "/win32icon:$icon" "/resource:$xaml,VideoGuard.Settings.xaml" "/out:$OutputPath" @sources
if ($LASTEXITCODE -ne 0) { throw "Compilation failed ($LASTEXITCODE)." }
# The bundled VLC is 32-bit. Several 4K decoders can exceed the default 2 GiB
# address space on 64-bit Windows. Set the PE flag used by /LARGEADDRESSAWARE.
$imagePath = (Get-Item -LiteralPath $OutputPath).FullName
$image = [IO.File]::ReadAllBytes($imagePath)
$peHeader = [BitConverter]::ToInt32($image, 0x3c)
$characteristics = $peHeader + 22
$image[$characteristics] = $image[$characteristics] -bor 0x20
[IO.File]::WriteAllBytes($imagePath, $image)
Get-Item -LiteralPath $OutputPath | Select-Object FullName, Length
