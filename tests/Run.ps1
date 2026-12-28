param([int]$StressSeconds = 0, [int]$Sessions = 25, [switch]$HdrOnly)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$release = Join-Path $root 'LocalRemoteDesktop\bin\Release\net462'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$output = Join-Path $PSScriptRoot ("bin\run-" + $PID)
New-Item -ItemType Directory -Force -Path $output | Out-Null
Copy-Item "$release\LocalRemoteDesktop.exe", "$release\*.dll" -Destination $output
$test = Join-Path $output 'SessionTests.exe'
& "$framework\csc.exe" /nologo /reference:System.Xaml.dll /reference:System.Drawing.dll /codepage:65001 "/out:$test" "/reference:$release\LocalRemoteDesktop.exe" `
    "/reference:$framework\WPF\WindowsBase.dll" "/reference:$framework\WPF\PresentationCore.dll" `
    "/reference:$output\SharpDX.dll" "/reference:$output\SharpDX.DXGI.dll" "/reference:$output\SharpDX.Direct3D11.dll" `
    "/reference:$framework\WPF\PresentationFramework.dll" "$PSScriptRoot\HdrTests.cs" "$PSScriptRoot\SessionTests.cs" "$PSScriptRoot\Stress.cs" "$PSScriptRoot\StabilityTests.cs" "$PSScriptRoot\CodecTests.cs" "$PSScriptRoot\QualityTests.cs" "$PSScriptRoot\CursorTests.cs"
if ($LASTEXITCODE -ne 0) { throw 'Test compilation failed' }
& $test $StressSeconds $Sessions $HdrOnly.IsPresent
if ($LASTEXITCODE -ne 0) { throw 'Session tests failed' }
