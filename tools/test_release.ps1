# 빌드한 릴리스 파일로 설치기를 --silent 모드로 돌려서 가짜 게임 폴더에 설치해보고,
# 들어간 파일이 zip 과 똑같은지(CRC) 확인합니다.
# 테스트 폴더는 %TEMP%·AppData 밖에 둡니다 (임시 파일 정리가 오래된 날짜 파일을 지우고,
# Claude 앱 안에서 실행하면 AppData 가 앱 전용 공간이 되어 Python 이 파일을 못 봄).
#
# 사용법:  powershell -ExecutionPolicy Bypass -File tools\test_release.ps1 [-NoMaps] [-NoDrive] [-Keep]

param(
    [string]$ReleaseDir = "$env:USERPROFILE\adofai-setting-build\release",
    [string]$TestDir = "$env:USERPROFILE\adofai-setting-build\test",
    [switch]$NoMaps,
    # 드라이브 대신 GitHub 맵 백업(maps-N.zip) 쪽을 테스트
    [switch]$NoDrive,
    # 끝나도 테스트 폴더를 지우지 않음
    [switch]$Keep
)

$ErrorActionPreference = 'Stop'
$verify = Join-Path $PSScriptRoot 'verify_install.py'
$exe = Join-Path $ReleaseDir 'ADOFAI_Setting.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "설치기가 없습니다: $exe" }

if (Test-Path -LiteralPath $TestDir) { Remove-Item -LiteralPath $TestDir -Recurse -Force }
$game = Join-Path $TestDir 'game'
$docs = Join-Path $TestDir 'docs'
New-Item -ItemType Directory -Force (Join-Path $game 'A Dance of Fire and Ice_Data\Managed') | Out-Null
New-Item -ItemType Directory -Force $docs | Out-Null
Set-Content -LiteralPath (Join-Path $game 'A Dance of Fire and Ice.exe') -Value '' -Encoding Ascii
$log = Join-Path $TestDir 'install.log'

$installArgs = @('--silent', "`"$game`"", "`"$log`"", '--docs', "`"$docs`"", '--source', "`"$ReleaseDir`"")
if ($NoMaps) { $installArgs += '--no-maps' }
if ($NoDrive) { $installArgs += '--no-drive' }
$sw = [Diagnostics.Stopwatch]::StartNew()
$p = Start-Process -FilePath $exe -ArgumentList $installArgs -Wait -PassThru
Write-Host ("설치 끝: exit {0}, {1:N0}초" -f $p.ExitCode, $sw.Elapsed.TotalSeconds)
Get-Content -LiteralPath $log -Encoding UTF8 | Select-String -Pattern '오류|실패|✖|드라이브|GitHub|Doorstop|Latest|bit$|완료' | ForEach-Object { Write-Host "  $_" }

$fail = 0
$logText = Get-Content -LiteralPath $log -Raw -Encoding UTF8
if ($logText -notmatch '설치 완료!' -or $logText -match '^ERROR:') { Write-Host '  설치 로그에 실패가 있습니다'; $fail++ }
# winhttp.dll(Doorstop)은 설치기가 GitHub 최신판을 받아서 넣으므로 있는지만 확인
$checks = @(
    @('mods.zip', 'Mods/', (Join-Path $game 'Mods'), ''),
    @('mods.zip', 'Game/', $game, '^Game/winhttp\.dll$')
)
if (-not $NoMaps) {
    foreach ($m in Get-ChildItem -LiteralPath $ReleaseDir -Filter 'maps-*.zip' | Sort-Object Name) {
        $checks += , @($m.Name, '[ADOFAI CUSTOM]/', (Join-Path $docs '[ADOFAI CUSTOM]'), '')
    }
}
foreach ($c in $checks) {
    & python -I $verify (Join-Path $ReleaseDir $c[0]) $c[1] $c[2] $c[3] | Select-Object -Last 5 | ForEach-Object { Write-Host "  $_" }
    if ($LASTEXITCODE -ne 0) { $fail++ }
}

if (-not $Keep) { Remove-Item -LiteralPath $TestDir -Recurse -Force }
if ($fail -or $p.ExitCode -ne 0) { Write-Host "테스트 실패 ($fail)"; exit 1 }
Write-Host '테스트 통과'
