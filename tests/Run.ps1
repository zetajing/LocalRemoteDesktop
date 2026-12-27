param([int]$StressSeconds = 0, [int]$Sessions = 25)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$release = Join-Path $root 'LocalRemoteDesktop\bin\Release\net462'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$output = Join-Path $PSScriptRoot ("bin\run-" + $PID)
New-Item -ItemType Directory -Force -Path $output | Out-Null
Copy-Item "$release\LocalRemoteDesktop.exe", "$release\*.dll" -Destination $output
$test = Join-Path $output 'SessionTests.exe'
& "$framework\csc.exe" /nologo /reference:System.Xaml.dll /codepage:65001 "/out:$test" "/reference:$release\LocalRemoteDesktop.exe" `
    "/reference:$framework\WPF\WindowsBase.dll" "/reference:$framework\WPF\PresentationCore.dll" `
    "/reference:$framework\WPF\PresentationFramework.dll" "$PSScriptRoot\SessionTests.cs" "$PSScriptRoot\Stress.cs"
if ($LASTEXITCODE -ne 0) { throw 'Test compilation failed' }
& $test $StressSeconds $Sessions
if ($LASTEXITCODE -ne 0) { throw 'Session tests failed' }
