param([switch]$Preview)

$ErrorActionPreference = 'Stop'
$dotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$sdkVersion = (& $dotnet --version).Trim()
$sdkLine = & $dotnet --list-sdks | Where-Object { $_.StartsWith($sdkVersion + ' [') } | Select-Object -First 1
if ($sdkLine -notmatch '\[(.+)\]$') { throw 'Install the .NET SDK for Windows x64 before building.' }
$sdk = Join-Path (Join-Path $Matches[1] $sdkVersion) 'Roslyn\bincore\csc.dll'

$webViewDirectory = Join-Path $PSScriptRoot 'sdk'
$webViewFiles = @('lib\net462\Microsoft.Web.WebView2.Core.dll',
    'lib\net462\Microsoft.Web.WebView2.WinForms.dll',
    'runtimes\win-x64\native\WebView2Loader.dll', 'LICENSE.txt')
if ($webViewFiles | Where-Object { !(Test-Path -LiteralPath (Join-Path $webViewDirectory $_) -PathType Leaf) }) {
    $package = Join-Path $PSScriptRoot 'webview2-sdk.nupkg'
    $expected = 'EF128016DD1E51C59178C827ED5B8AA3322C57AFA8675D930F8109505542AD74'
    if (!(Test-Path -LiteralPath $package) -or (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -ne $expected) {
        Invoke-WebRequest -UseBasicParsing -Uri 'https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/1.0.2903.40/microsoft.web.webview2.1.0.2903.40.nupkg' -OutFile $package
    }
    if ((Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -ne $expected) { throw 'WebView2 SDK package hash mismatch.' }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($package)
    try {
        foreach ($file in $webViewFiles) {
            $entry = $archive.GetEntry($file.Replace('\', '/'))
            if ($null -eq $entry) { throw "WebView2 SDK package is missing $file." }
            $destination = Join-Path $webViewDirectory $file
            New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $destination, $true)
        }
    } finally {
        $archive.Dispose()
    }
}
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$refs = @('mscorlib','System','System.Core','System.Drawing','System.Windows.Forms','System.Net.Http','System.Web.Extensions','System.IO.Compression','System.IO.Compression.FileSystem','System.ServiceProcess')
$arguments = @('/nologo','/nostdlib+','/target:winexe','/platform:x64','/optimize+','/langversion:latest','/warn:4','/warnaserror+')
$arguments += $refs | ForEach-Object { '/reference:' + (Join-Path $framework ($_ + '.dll')) }
$arguments += @('Store.cs','Engine.cs','Ports.cs','Discovery.cs','PeerExchange.cs','PublicReachability.cs','Diagnostics.cs','OfflineRuntime.cs','Repair.cs','RoomRecovery.cs','WebApp.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
foreach ($module in @('Core','WinForms')) {
    $dllName = "Microsoft.Web.WebView2.$module.dll"
    $dll = Join-Path $PSScriptRoot "sdk\lib\net462\$dllName"
    $arguments += '/reference:' + $dll
    $arguments += '/resource:' + $dll + ',' + $dllName
}
$arguments += '/resource:' + (Join-Path $PSScriptRoot 'sdk\runtimes\win-x64\native\WebView2Loader.dll') + ',WebView2Loader.dll'
$arguments += '/resource:' + (Join-Path $PSScriptRoot 'sdk\LICENSE.txt') + ',WebView2-LICENSE.txt'
$arguments += '/resource:' + (Join-Path $PSScriptRoot 'Workbench.html') + ',Workbench.html'
$arguments += '/win32icon:' + (Join-Path $PSScriptRoot 'GameLink.ico')
if ($Preview) {
    $arguments += '/main:GameLink.WebSmoke'
    $arguments += '/out:' + (Join-Path $PSScriptRoot 'WebSmoke.exe')
    $arguments += Join-Path $PSScriptRoot 'WebSmoke.cs'
} else {
    $arguments += '/main:GameLink.Desktop'
    $arguments += '/win32manifest:' + (Join-Path $PSScriptRoot 'GameLink.manifest')
    $output = Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'outputs'
    New-Item -ItemType Directory -Path $output -Force | Out-Null
    $arguments += '/out:' + (Join-Path $output 'GameLink-14.exe')
}
& $dotnet $sdk @arguments
exit $LASTEXITCODE
