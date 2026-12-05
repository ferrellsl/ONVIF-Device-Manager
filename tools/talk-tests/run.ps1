# Runs ODM's push-to-talk tests: G.711 against Python's audioop, SDP/RTP unit checks, and the ONVIF
# backchannel and HiChip talk clients against mock cameras on localhost. Needs Python 3.12 (audioop)
# and Visual Studio 2019's C# compiler.
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$core = Join-Path $here '..\..\odm\odm.ui.views\core'
$out = Join-Path $env:TEMP 'odm-talk-tests'
New-Item -ItemType Directory -Force $out | Out-Null
$csc = 'C:\Program Files (x86)\Microsoft Visual Studio\2019\Enterprise\MSBuild\Current\Bin\Roslyn\csc.exe'
$exe = Join-Path $out 'TalkTests.exe'
& $csc /nologo /out:$exe /platform:x64 (Join-Path $here 'TalkTests.cs') (Join-Path $core 'TalkAudio.cs') (Join-Path $core 'OnvifBackchannelTalk.cs') (Join-Path $core 'CamHiTalk.cs')
if ($LASTEXITCODE) { exit 1 }
$failed = 0
$env:PYTHONWARNINGS = 'ignore::DeprecationWarning'

Write-Output 'G.711 encoders vs audioop'
& $exe g711 (Join-Path $out 'g711.bin'); & python -I (Join-Path $here 'check_g711.py') (Join-Path $out 'g711.bin'); $failed += [int]($LASTEXITCODE -ne 0)

Write-Output 'SDP, Digest and RTP checks'
& $exe sdp; $failed += [int]($LASTEXITCODE -ne 0)

foreach ($case in @(@('PCMU', 0, 8000), @('PCMA', 97, 8000), @('PCMU', 98, 16000), @('L16', 99, 8000))) {
    Write-Output "ONVIF backchannel against a mock camera: $($case[0]) payload $($case[1]) at $($case[2]) Hz"
    $mock = Start-Process python -ArgumentList @('-I', (Join-Path $here 'mock_cameras.py'), 'onvif', '18554', $case[0], $case[1], $case[2]) -NoNewWindow -PassThru -RedirectStandardOutput (Join-Path $out 'mock.txt')
    Start-Sleep -Milliseconds 700
    & $exe onvif 'rtsp://127.0.0.1:18554/stream' test secret; $failed += [int]($LASTEXITCODE -ne 0)
    $mock.WaitForExit(30000) | Out-Null
    Get-Content (Join-Path $out 'mock.txt'); $failed += [int]($mock.ExitCode -ne 0)
}

Write-Output 'HiChip talk against a mock camera'
$mock = Start-Process python -ArgumentList @('-I', (Join-Path $here 'mock_cameras.py'), 'camhi', '18080') -NoNewWindow -PassThru -RedirectStandardOutput (Join-Path $out 'mock.txt')
Start-Sleep -Milliseconds 700
& $exe camhi 127.0.0.1 18080 test secret; $failed += [int]($LASTEXITCODE -ne 0)
$mock.WaitForExit(30000) | Out-Null
Get-Content (Join-Path $out 'mock.txt'); $failed += [int]($mock.ExitCode -ne 0)

if ($failed) { Write-Output "$failed test group(s) FAILED"; exit 1 }
Write-Output 'ALL PASSED'
