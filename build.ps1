param(
    [string]$OutputPath = (Join-Path $PSScriptRoot 'SnakeSchedulerToolbox.exe'),
    [string]$SdkRoot
)
$ErrorActionPreference = 'Stop'
$sdkVersion = '1.0.4314.35'
$compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $compiler)) { throw 'The x64 .NET Framework C# compiler was not found.' }
$cache = Join-Path $PSScriptRoot '.build-cache'
if (!$SdkRoot) {
    $package = Join-Path $cache ('webview2-' + $sdkVersion)
    if (!(Test-Path -LiteralPath (Join-Path $package 'runtimes\win-x64\native\WebView2Loader.dll'))) {
        New-Item -ItemType Directory -Path $cache -Force | Out-Null
        $zip = Join-Path $cache ('webview2-' + $sdkVersion + '.zip')
        $url = "https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/$sdkVersion/microsoft.web.webview2.$sdkVersion.nupkg"
        Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 90 -OutFile $zip
        Expand-Archive -LiteralPath $zip -DestinationPath $package -Force
    }
    $managed = Join-Path $package 'lib\net462'
    $native = Join-Path $package 'runtimes\win-x64\native'
} else {
    $managed = $native = (Resolve-Path -LiteralPath $SdkRoot).Path
}
$target = [IO.Path]::GetFullPath($OutputPath)
New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
$options = @('/nologo','/target:winexe','/platform:x64','/optimize+','/codepage:65001',('/out:'+$target),
    ('/win32icon:'+(Join-Path $PSScriptRoot 'snake.ico')),
    '/reference:System.dll','/reference:System.Core.dll','/reference:System.Drawing.dll',
    '/reference:System.Windows.Forms.dll','/reference:System.Web.Extensions.dll')
foreach ($file in 'index.html','style.css','app.js','snake.png') {
    $options += '/resource:'+(Join-Path $PSScriptRoot $file)+',Pack.'+$file
}
foreach ($file in 'Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','WebView2Loader.dll') {
    $loader = $file -eq 'WebView2Loader.dll'
    $path = Join-Path $(if ($loader) {$native} else {$managed}) $file
    if (!(Test-Path -LiteralPath $path)) { throw "Missing WebView2 SDK file: $file" }
    $options += '/resource:'+$path+',Pack.'+$file
    if (!$loader) { $options += '/reference:'+$path }
}
foreach ($file in 'App.cs','AppSettings.cs','GlassWindow.cs','StartupSurface.cs','Scheduling.cs','SystemTools.cs','OptimizationTools.cs','NvidiaPreset.cs') {
    $options += Join-Path $PSScriptRoot $file
}
& $compiler @options
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
Get-Item -LiteralPath $target
