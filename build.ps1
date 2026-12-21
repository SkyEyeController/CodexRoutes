param([switch]$Test, [switch]$RebuildIcon)
$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
    if (-not (Test-Path -LiteralPath $framework)) {
        $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
    }
    $csc = Join-Path $framework 'csc.exe'
    $core = @('/nologo', '/utf8output', '/codepage:65001', '/optimize+', '/r:System.Web.Extensions.dll',
        '/r:System.Net.Http.dll', 'src\AssemblyInfo.cs', 'src\Requests.cs', 'src\Rollouts.cs', 'src\Monitor.cs', 'src\Performance.cs',
        'src\WireParser.cs', 'src\WireSession.cs', 'src\WireHttp.cs', 'src\WireSocket.cs', 'src\WireProxy.cs')
    $wpf = @("/r:$framework\WPF\WindowsBase.dll", "/r:$framework\WPF\PresentationCore.dll",
        "/r:$framework\WPF\PresentationFramework.dll", '/r:System.Xaml.dll')
    $view = $wpf + @('/resource:assets\RouteIcon.xaml,RouteIcon.xaml',
        '/resource:src\View.xaml,View.xaml', '/resource:src\BenchmarkView.xaml,BenchmarkView.xaml',
        '/resource:src\WireView.xaml,WireView.xaml', 'src\WireWindow.cs',
        'src\Desktop.cs', 'src\DesktopAccess.cs', 'src\DesktopLink.cs',
        'src\Benchmarks.cs', 'src\TrendWindow.cs', 'src\BenchmarkWindow.cs')
    New-Item -ItemType Directory -Path build -Force | Out-Null
    if ($RebuildIcon -or !(Test-Path -LiteralPath 'assets\CodexRoutes.ico')) {
        & $csc /nologo /out:build\BuildIcon.exe @wpf tools\BuildIcon.cs
        if ($LASTEXITCODE -ne 0) { throw 'Icon generator build failed.' }
        & .\build\BuildIcon.exe
        if ($LASTEXITCODE -ne 0) { throw 'Icon generation failed.' }
    }
    & $csc /target:winexe /win32icon:assets\CodexRoutes.ico /out:CodexRoutes.exe @core @view
    if ($LASTEXITCODE -ne 0) { throw 'Desktop build failed.' }
    & $csc /out:build\RouteCli.exe @core src\Console.cs
    if ($LASTEXITCODE -ne 0) { throw 'Console build failed.' }
    if ($Test) {
        & $csc /main:CodexRoutes.TestRunner /out:build\Tests.exe @core @view tests\RequestTests.cs tests\RolloutTests.cs tests\TestRunner.cs tests\PerformanceTests.cs tests\BenchmarkTests.cs tests\WireParserTests.cs tests\WireTests.cs tests\WireViewTests.cs tests\WireSocketTests.cs tests\WireHistoryTests.cs tests\DesktopLinkTests.cs tests\IntegratedTests.cs
        if ($LASTEXITCODE -ne 0) { throw 'Test build failed.' }
        & .\build\Tests.exe
        if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
    }
    Write-Output 'Built CodexRoutes.exe and build\RouteCli.exe.'
}
finally { Pop-Location }
