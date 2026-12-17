$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
New-Item -ItemType Directory dist -Force | Out-Null
$version = 'v26.11.9'
$zip = "$PSScriptRoot/dist/$version.zip"
if (!(Test-Path $zip)) {
    Invoke-WebRequest -UseBasicParsing "https://github.com/XTLS/Xray-core/releases/download/$version/Xray-windows-64.zip" -OutFile $zip
}
if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne '1262522266337b824f07beb8e1375786b437683b3890105469088f8e17e0a69d') { throw 'Xray checksum mismatch' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    foreach ($name in 'xray.exe','LICENSE') {
        [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry($name), "$PSScriptRoot/dist/$name", $true)
    }
} finally { $archive.Dispose() }
& ./Build.ps1
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
& "$framework/csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /main:ClaudeLink.Setup /out:dist/AI-Link-Setup.exe /win32icon:AI-Link-sticker-v1.ico /r:System.Security.dll /r:System.Web.Extensions.dll /r:System.Web.dll /r:System.Xaml.dll /r:System.Net.Http.dll /r:Microsoft.CSharp.dll "/r:$framework/WPF/PresentationFramework.dll" "/r:$framework/WPF/PresentationCore.dll" "/r:$framework/WPF/WindowsBase.dll" '/resource:AI Link.exe,app' /resource:Panel.xaml,panel /resource:dist/xray.exe,engine /resource:dist/LICENSE,license /resource:Setup.xaml,wizard Setup.cs CoreSession.cs
if ($LASTEXITCODE) { throw 'Setup build failed' }
