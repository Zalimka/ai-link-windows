param([string]$Out = 'AI Link.exe')
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$response = Join-Path $PSScriptRoot 'compiler.rsp'
$lines = @(
    '/nologo', '/target:winexe', '/platform:x64', '/optimize+',
    ('/out:"' + (Join-Path $PSScriptRoot $Out) + '"'),
    ('/win32icon:"' + (Join-Path $PSScriptRoot 'AI-Link-sticker-v1.ico') + '"'),
    ('/reference:"' + (Join-Path $framework 'WPF/PresentationFramework.dll') + '"'),
    ('/reference:"' + (Join-Path $framework 'WPF/PresentationCore.dll') + '"'),
    ('/reference:"' + (Join-Path $framework 'WPF/WindowsBase.dll') + '"'),
    '/reference:System.Management.dll', '/reference:System.Xaml.dll', '/reference:System.Net.Http.dll',
    '/reference:System.Web.Extensions.dll', '/reference:System.Windows.Forms.dll',
    '/reference:System.Drawing.dll',
    '/reference:System.Security.dll'
)
foreach ($source in 'ClaudeLink.cs', 'CoreSession.cs', 'AppLauncher.cs', 'ChromeSession.cs', 'Agents.cs', 'ViewModels.cs', 'Stage.cs', 'Takeover.cs') {
    $lines += ('"' + (Join-Path $PSScriptRoot $source) + '"')
}
[IO.File]::WriteAllLines($response, $lines, [Text.UTF8Encoding]::new($true))
try {
    & (Join-Path $framework 'csc.exe') ('@' + $response)
    if ($LASTEXITCODE -ne 0) { throw 'Compilation failed' }
} finally {
    Remove-Item -LiteralPath $response -Force
}
