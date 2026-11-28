$ErrorActionPreference = "Stop"
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $dir "src"
$assets = Join-Path $dir "assets"
$outExe = Join-Path $dir "声拍 SyncBeat.exe"

$fw = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
$csc = Join-Path $fw "csc.exe"
$wpf = Join-Path $fw "WPF"
$winmd = "C:\Windows\System32\WinMetadata"

$argsList = @(
    "/nologo",
    "/target:winexe",
    "/platform:x64",
    "/optimize+",
    "/utf8output",
    "/win32manifest:`"$(Join-Path $src 'app.manifest')`"",
    "/win32icon:`"$(Join-Path $assets 'syncbeat.ico')`"",
    "/resource:`"$(Join-Path $assets 'logo.png')`",SyncBeat.logo.png",
    "/out:`"$outExe`"",
    "/r:`"$(Join-Path $fw 'System.dll')`"",
    "/r:`"$(Join-Path $fw 'System.Core.dll')`"",
    "/r:`"$(Join-Path $fw 'System.Runtime.dll')`"",
    "/r:`"$(Join-Path $fw 'System.Runtime.WindowsRuntime.dll')`"",
    "/r:`"$(Join-Path $fw 'System.Net.Http.dll')`"",
    "/r:`"$(Join-Path $fw 'System.Web.Extensions.dll')`"",
    "/r:`"$(Join-Path $fw 'System.Xaml.dll')`"",
    "/r:`"$(Join-Path $wpf 'WindowsBase.dll')`"",
    "/r:`"$(Join-Path $wpf 'PresentationCore.dll')`"",
    "/r:`"$(Join-Path $wpf 'PresentationFramework.dll')`"",
    "/r:`"$(Join-Path $winmd 'Windows.Foundation.winmd')`"",
    "/r:`"$(Join-Path $winmd 'Windows.Media.winmd')`"",
    "`"$(Join-Path $src 'AssemblyInfo.cs')`"",
    "`"$(Join-Path $src 'KtvConfig.cs')`"",
    "`"$(Join-Path $src 'MediaSessionTracker.cs')`"",
    "`"$(Join-Path $src 'LyricsService.cs')`"",
    "`"$(Join-Path $src 'ScrcpyManager.cs')`"",
    "`"$(Join-Path $src 'AudioSyncEngine.cs')`"",
    "`"$(Join-Path $src 'Program.cs')`""
)

Write-Host "正在编译 声拍 SyncBeat.exe (x64 WPF + 管理员清单 + 自定义图标)..."
& $csc @argsList
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$fi = Get-Item $outExe
Write-Host ("编译成功: {0} ({1:F1} KB)" -f $fi.FullName, ($fi.Length / 1024.0))
