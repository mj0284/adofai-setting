# PC 를 켤 때(로그온) 작업 스케줄러가 창 없이 실행하는 자동 업데이트.
# 지금 PC 의 모드·맵을 최신 릴리스와 비교해서, 바뀐 파일만 최신 릴리스에서 교체합니다 (새 버전 번호는 만들지 않음).
#
# - 알림 없음. 결과는 로그에만: %USERPROFILE%\adofai-setting-build\auto\auto_update.log
# - 가장 낮은 우선순위로 돌고, 얼불춤이 켜져 있으면 꺼질 때까지 기다립니다.
# - 올리기 전에 실제 설치 테스트를 하고, 모드·맵이 갑자기 크게 줄었거나 로그인 정보로 보이는 내용이 있으면 올리지 않습니다.
# - 설치기 exe 는 바꾸지 않습니다. 설치기 코드 변경은 /업데이트 로 새 버전을 올릴 때만 나갑니다.
#
# 사용법:  powershell -ExecutionPolicy Bypass -File tools\auto_update.ps1 [-DryRun]

param(
    [string]$Repo = 'mj0284/adofai-setting',
    [string]$BuildDir = "$env:USERPROFILE\adofai-setting-build",
    [string]$MapsDir = (Join-Path ([Environment]::GetFolderPath('MyDocuments')) '[ADOFAI CUSTOM]'),
    # 빌드와 테스트까지만 하고 올리지 않음
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false } catch { }
$OutputEncoding = New-Object Text.UTF8Encoding $false
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
(Get-Process -Id $PID).PriorityClass = 'Idle'   # 자식 프로세스에도 이어짐

$source = Split-Path $PSScriptRoot
$auto = Join-Path $BuildDir 'auto'
$release = Join-Path $BuildDir 'release'
$stateFile = Join-Path $auto 'state.json'
$log = Join-Path $auto 'auto_update.log'
New-Item -ItemType Directory -Force $auto, $release | Out-Null
if ((Test-Path $log) -and (Get-Item $log).Length -gt 1MB) { Move-Item $log "$log.old" -Force }

function Log([string]$s) {
    $line = '{0:yyyy-MM-dd HH:mm:ss}  {1}' -f (Get-Date), $s
    [IO.File]::AppendAllText($log, $line + "`r`n", (New-Object Text.UTF8Encoding $false))
    Write-Host $line
}

# 외부 프로그램 실행. 실패하면 예외 (PowerShell 5.1 은 stderr 를 오류로 취급하므로 여기서만 풀어 줌)
function Run([string]$exe, [string[]]$arguments) {
    $ErrorActionPreference = 'Continue'
    $err = Join-Path $auto 'stderr.txt'
    $out = & $exe @arguments 2> $err
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        $ErrorActionPreference = 'Stop'
        $tail = (@($out) + @(Get-Content -LiteralPath $err -ErrorAction SilentlyContinue) | Select-Object -Last 8) -join ' / '
        throw "$exe $($arguments[0..2] -join ' ') 실패 ($code): $tail"
    }
    return $out
}
function Retry([scriptblock]$what, [int]$times = 5) {
    for ($i = 1; ; $i++) {
        try { return & $what } catch { if ($i -ge $times) { throw }; Start-Sleep (10 * $i) }
    }
}

function Test-Game { [bool](Get-Process -Name 'A Dance of Fire and Ice' -ErrorAction SilentlyContinue) }
function Wait-NoGame {
    if (-not (Test-Game)) { return }
    Log '얼불춤이 켜져 있어서 꺼질 때까지 기다립니다.'
    while (Test-Game) { Start-Sleep 60 }
    Start-Sleep 15   # 종료하면서 설정을 저장할 시간
}

function Get-Sha([string]$path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLower() }

# 맵 폴더의 파일 목록·크기·수정 시각 지문
function Get-MapsPrint {
    $sb = New-Object Text.StringBuilder
    foreach ($f in Get-ChildItem -LiteralPath $MapsDir -Recurse -File -Force) {
        [void]$sb.Append($f.FullName).Append('|').Append($f.Length).Append('|').Append($f.LastWriteTimeUtc.Ticks).Append("`n")
    }
    $sha = [Security.Cryptography.SHA256]::Create()
    return [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($sb.ToString()))).Replace('-', '')
}
function Get-MapZipsPrint {
    (Get-ChildItem -LiteralPath $release -Filter 'maps-*.zip' | Sort-Object Name | ForEach-Object { "$($_.Name)|$($_.Length)|$($_.LastWriteTimeUtc.Ticks)" }) -join "`n"
}

# 공개 릴리스에 올라가면 안 되는 로그인 정보가 있는지
function Find-Secret([string]$zipPath) {
    $z = [IO.Compression.ZipFile]::OpenRead($zipPath)
    try {
        foreach ($e in $z.Entries) {
            if ($e.FullName -match '\.(credentials|key|pem|pfx)$|(^|/)(cookies?|\.env)$') { return $e.FullName }
            if ($e.Length -gt 3MB -or $e.Name -notmatch '\.(json|txt|xml|ini|cfg|bak|config|ya?ml|toml|log)$') { continue }
            $r = New-Object IO.StreamReader($e.Open())
            try { $t = $r.ReadToEnd() } finally { $r.Dispose() }
            if ($t -cmatch 'gh[pousr]_\w{30}|github_pat_\w{20}|eyJ[\w-]{15,}\.[\w-]{15,}\.|AIza[\w-]{35}|mfa\.[\w-]{60}|[MNO][\w-]{23,25}\.[\w-]{6}\.[\w-]{27,}' -or
                ($e.FullName -notmatch '/(Lang|localization|Languages?|Locales?)/' -and $t -match '"\w*(password|access_?token|refresh_?token|client_?secret)"\s*:\s*"[^"]{4,}"')) { return $e.FullName }
        }
    }
    finally { $z.Dispose() }
    return $null
}

# ── GitHub 릴리스 파일 바꿔치기 ──
# new-X 로 올린 뒤 X → old-X, new-X → X 로 이름만 바꿔서, 받을 수 없는 시간이 거의 없게 합니다.
# files.txt 를 마지막에 바꾸고 old-files.txt 를 마지막에 지우므로, 중간에 PC 가 꺼져도 다음 실행 때 어느 쪽인지 알 수 있습니다.
function Get-Latest { (Run 'gh' @('api', "repos/$Repo/releases/latest")) -join "`n" | ConvertFrom-Json }
function Rename-Asset($id, [string]$name) { [void](Retry { Run 'gh' @('api', '-X', 'PATCH', "repos/$Repo/releases/assets/$id", '-f', "name=$name") }) }
function Remove-Asset($id) { [void](Retry { Run 'gh' @('api', '-X', 'DELETE', "repos/$Repo/releases/assets/$id") }) }

function Repair-Release {
    $rel = Get-Latest
    $by = @{}; foreach ($a in $rel.assets) { $by[$a.name] = $a }
    $left = @($rel.assets | Where-Object { $_.name -match '^(old|new)-' })
    if ($left.Count -eq 0) { return $rel }
    Log ('지난번에 중단된 교체를 정리합니다: ' + (($left | ForEach-Object { $_.name }) -join ', '))
    $finished = $by.ContainsKey('old-files.txt') -and $by.ContainsKey('files.txt')
    if (-not $finished) {
        # 교체 도중에 멈춤 → 원래 파일로 되돌리기
        foreach ($a in $left | Where-Object { $_.name -like 'old-*' }) {
            $name = $a.name.Substring(4)
            if ($by.ContainsKey($name)) { Remove-Asset $by[$name].id }
            Rename-Asset $a.id $name
        }
        foreach ($a in $left | Where-Object { $_.name -like 'new-*' }) { Remove-Asset $a.id }
    }
    else {
        foreach ($a in $left | Sort-Object { $_.name -eq 'old-files.txt' }) { Remove-Asset $a.id }
    }
    return Get-Latest
}

function Publish($rel, [string[]]$names) {
    $tag = $rel.tag_name
    $up = Join-Path $auto 'upload'
    if (Test-Path $up) { Remove-Item $up -Recurse -Force }
    New-Item -ItemType Directory $up | Out-Null
    try {
        foreach ($n in $names) {
            $link = Join-Path $up "new-$n"
            New-Item -ItemType HardLink -Path $link -Value (Join-Path $release $n) | Out-Null
            [void](Retry { Run 'gh' @('release', 'upload', $tag, $link, '--clobber', '-R', $Repo) } 3)
        }
    }
    finally { Remove-Item $up -Recurse -Force }

    $now = Get-Latest
    if ($now.tag_name -ne $tag) { throw "올리는 동안 새 릴리스($($now.tag_name))가 나와서 중단합니다." }
    $by = @{}; foreach ($a in $now.assets) { $by[$a.name] = $a }
    foreach ($n in $names) {
        $a = $by["new-$n"]
        if (-not $a -or $a.state -ne 'uploaded' -or $a.digest -ne ('sha256:' + (Get-Sha (Join-Path $release $n)))) { throw "올린 파일이 로컬과 다릅니다: $n" }
    }
    $ordered = @($names | Where-Object { $_ -ne 'files.txt' }) + 'files.txt'
    foreach ($n in $ordered) {
        if ($by.ContainsKey($n)) { Rename-Asset $by[$n].id "old-$n" }
        Rename-Asset $by["new-$n"].id $n
    }
    # 여기부터는 새 파일로 바뀐 상태: 옛 파일과 이제 안 쓰는 maps-N.zip 정리
    foreach ($a in $now.assets | Where-Object { $_.name -match '^maps-\d+\.zip$' -and -not (Test-Path (Join-Path $release $_.name)) }) { Remove-Asset $a.id }
    foreach ($n in $ordered) { if ($by.ContainsKey($n)) { Remove-Asset $by[$n].id } }
}

function Main {
    # 부팅 직후에는 인터넷이 아직 안 될 수 있음
    $rel = Retry { Repair-Release } 10
    $tag = $rel.tag_name

    # 커밋된 코드만 사용 (작업 폴더에 고치는 중인 내용이 있어도 섞이지 않게)
    $code = Join-Path $auto 'code'
    if (Test-Path $code) { Remove-Item $code -Recurse -Force }
    [void](Run 'git' @('-C', $source, 'archive', '--format=zip', '-o', "$code.zip", 'HEAD'))
    Expand-Archive -LiteralPath "$code.zip" -DestinationPath $code
    Remove-Item "$code.zip"

    if ((Get-PSDrive (Split-Path $BuildDir -Qualifier).TrimEnd(':')).Free -lt 16GB) { throw '디스크 여유 공간이 16GB 보다 적어서 건너뜁니다.' }

    $state = if (Test-Path $stateFile) { Get-Content -LiteralPath $stateFile -Raw | ConvertFrom-Json } else { $null }
    for ($try = 1; ; $try++) {
        if ($try -gt 5) { throw '빌드하는 동안 파일이 계속 바뀌어서 이번에는 건너뜁니다.' }
        Wait-NoGame
        $print = Get-MapsPrint
        $keep = $state -and $state.maps -eq $print -and $state.zips -eq (Get-MapZipsPrint)
        $buildArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "$code\build.ps1", '-Release', '-ReleaseDir', $release, '-MapsDir', $MapsDir)
        if ($keep) { $buildArgs += '-KeepMaps' }
        try { [void](Run 'powershell' $buildArgs) }
        catch { if (Test-Game) { continue }; throw }
        if ((Test-Game) -or (Get-MapsPrint) -ne $print) { continue }
        break
    }
    $state = [pscustomobject]@{ maps = $print; zips = (Get-MapZipsPrint) }
    [IO.File]::WriteAllText($stateFile, ($state | ConvertTo-Json), (New-Object Text.UTF8Encoding $false))

    # 최신 릴리스와 비교
    $remote = @{}; foreach ($a in $rel.assets) { $remote[$a.name] = $a }
    $zips = @(Get-ChildItem -LiteralPath $release -File | Where-Object { $_.Name -match '^(mods|maps-\d+)\.zip$' })
    $changed = @($zips | Where-Object { -not $remote.ContainsKey($_.Name) -or $remote[$_.Name].digest -ne ('sha256:' + (Get-Sha $_.FullName)) } | ForEach-Object { $_.Name })
    $gone = @($rel.assets | Where-Object { $_.name -match '^maps-\d+\.zip$' -and $zips.Name -notcontains $_.name })
    if ($changed.Count -eq 0 -and $gone.Count -eq 0) { Log "바뀐 것이 없습니다 ($tag)."; return }

    # 안전장치: 폴더가 비었거나 동기화가 덜 된 상태를 올리지 않기
    $oldMaps = ($rel.assets | Where-Object { $_.name -like 'maps-*.zip' } | Measure-Object size -Sum).Sum
    $newMaps = ($zips | Where-Object { $_.Name -like 'maps-*.zip' } | Measure-Object Length -Sum).Sum
    if ($newMaps -lt $oldMaps * 0.9) { throw ('맵이 10% 넘게 줄어서 올리지 않습니다 ({0:N0} MB → {1:N0} MB). 일부러 지운 거라면 /업데이트 로 올리세요.' -f ($oldMaps / 1MB), ($newMaps / 1MB)) }
    $oldMods = $remote['mods.zip'].size; $newMods = (Get-Item (Join-Path $release 'mods.zip')).Length
    if ($newMods -lt $oldMods * 0.7) { throw ('모드가 30% 넘게 줄어서 올리지 않습니다 ({0:N0} MB → {1:N0} MB). 일부러 지운 거라면 /업데이트 로 올리세요.' -f ($oldMods / 1MB), ($newMods / 1MB)) }
    $secret = Find-Secret (Join-Path $release 'mods.zip')
    if ($secret) { throw "로그인 정보로 보이는 내용이 있어서 올리지 않습니다: $secret" }

    # 공개된 설치기 exe 로 테스트 (새로 빌드된 exe 는 쓰지 않음)
    [void](Retry { Run 'gh' @('release', 'download', $tag, '-p', 'ADOFAI_Setting.exe', '-D', $release, '--clobber', '-R', $Repo) })
    Wait-NoGame
    $testArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "$code\tools\test_release.ps1", '-ReleaseDir', $release, '-TestDir', (Join-Path $auto 'test'))
    if (-not ($changed -like 'maps-*') -and $gone.Count -eq 0) { $testArgs += '-NoMaps' }
    [void](Run 'powershell' $testArgs)

    if ($DryRun) { Log "[연습] 올릴 파일: $($changed -join ', ') ($tag)"; return }
    try { Publish $rel (@($changed) + 'files.txt') }
    catch { $why = $_; try { [void](Repair-Release) } catch { Log "  (되돌리기 실패, 다음 부팅 때 다시 시도: $_)" }; throw $why }
    Log "업데이트 완료 ($tag): $($changed -join ', ')"

    # 릴리스 설명에 날짜 표시
    try {
        $body = ("$($rel.body)" -replace '(?s)\r?\n*_마지막 자동 업데이트:[^\n]*', '').TrimEnd()
        $note = Join-Path $auto 'notes.md'
        [IO.File]::WriteAllText($note, $body + ("`n`n_마지막 자동 업데이트: {0:yyyy-MM-dd HH:mm}_`n" -f (Get-Date)), (New-Object Text.UTF8Encoding $false))
        [void](Run 'gh' @('release', 'edit', $tag, '--notes-file', $note, '-R', $Repo))
    }
    catch { Log "  (릴리스 설명은 못 바꿈: $_)" }
}

$mutex = New-Object Threading.Mutex($false, 'Local\AdofaiSettingAutoUpdate')
if (-not $mutex.WaitOne(0)) { Log '이미 실행 중이라 끝냅니다.'; exit 0 }
try { Log '시작'; Main; exit 0 }
catch { Log "중단: $_"; exit 1 }
finally { $mutex.ReleaseMutex() }
