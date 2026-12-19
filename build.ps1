# ADOFAI 모드·맵 설치기 빌드 스크립트
#
# 기본:       현재 얼불춤 폴더의 Mods / Doorstop / Unity Mod Manager 를 payload.zip 으로 묶어 exe 끝에 덧붙입니다.
#             (dist\AdofaiModInstaller.exe, 인터넷 없이 모드 설치 가능)
# -Release:   GitHub 릴리스용 파일을 %USERPROFILE%\adofai-setting-build\release 에 만듭니다.
#             ADOFAI_Setting.exe (작은 설치기, 실행하면 릴리스에서 받아 설치)
#             mods.zip, maps-1.zip ... (문서\[ADOFAI CUSTOM] 을 1.7GB 단위로 나눔), files.txt (파일 목록)
#
# 사용법:  powershell -ExecutionPolicy Bypass -File build.ps1 [-Release] [-GameDir "..."] [-MapsDir "..."]

param(
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\A Dance of Fire and Ice",
    [string]$Out = "$PSScriptRoot\dist\AdofaiModInstaller.exe",
    # GitHub 릴리스용 파일 만들기
    [switch]$Release,
    # OneDrive 폴더 밖에 만듭니다 (수 GB 짜리 zip 이 OneDrive 에 올라가지 않도록).
    # AppData 도 피함: Claude 앱 안에서 실행하면 AppData 가 앱 전용 공간이 되어 다른 프로그램(Python 등)이 못 봄
    [string]$ReleaseDir = "$env:USERPROFILE\adofai-setting-build\release",
    # 맵 폴더 (zip 안에는 "[ADOFAI CUSTOM]/..." 로 들어가고, 설치기는 문서 폴더에 풉니다)
    [string]$MapsDir = (Join-Path ([Environment]::GetFolderPath('MyDocuments')) '[ADOFAI CUSTOM]'),
    # 맵 zip 하나에 넣을 원본 크기 상한 (GitHub 릴리스 파일은 2GB 미만이어야 함)
    [long]$MapPartLimit = 1700MB,
    # -Release 에서도 Discord 로그인 파일을 넣기 (공개 릴리스면 누구나 받을 수 있음!)
    [switch]$IncludeSecrets,
    # -Lite: 개인 데이터(리플레이 DB, 다운로드 레벨, Discord 로그인 파일)와 캐시를 빼고 가볍게 빌드
    [switch]$Lite,
    # 게임이 켜져 있어도 빌드 (테스트용; 쓰이는 중인 파일은 깨진 사본이 될 수 있음)
    [switch]$AllowRunning,
    # 맵은 다시 압축하지 않고 -ReleaseDir 에 있는 maps-N.zip 을 그대로 씀 (맵이 안 바뀌었을 때, tools/auto_update.ps1 이 사용)
    [switch]$KeepMaps,
    # 설치기에 넣지 않을 모드 폴더 이름
    [string[]]$SkipMods = @('TUFReplay'),
    # 넣을 모드 폴더 (기본: 게임 폴더의 Mods). Doorstop / UMM 은 항상 -GameDir 에서 가져옴
    [string]$ModsDir = '',
    # 설치기가 받아올 GitHub 저장소 (다른 저장소용 설치기를 만들 때)
    [string]$Repo = 'mj0284/adofai-setting',
    # 맵을 받아올 구글 드라이브 공개 폴더 (주소 또는 ID). 주면 설치기가 맵을 여기서 받고, maps-N.zip 은 드라이브가 막혔을 때 쓰는 백업이 됨
    [string]$MapsDrive = ''
)
if ($MapsDrive -match '/folders/([\w-]+)') { $MapsDrive = $Matches[1] }
if ($MapsDrive -and $MapsDrive -notmatch '^[\w-]+$') { throw "드라이브 폴더 주소가 이상합니다: $MapsDrive" }
if (-not $ModsDir) { $ModsDir = Join-Path $GameDir 'Mods' }

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem

# ── 제외 규칙 (경로는 '/' 구분, 대소문자 무시) ──
if ($Lite) {
    # 개인 데이터/인증 정보, 캐시/백업 (게임이 다시 만듦)
    $exclude = @(
        '\.\d+\.cache(\.pdb)?$',
        '\.bak($|[-.])',
        '\.sqlite(-wal|-shm|-journal)?$',
        '(^|/)Log\.txt$',
        '(^|/)Discord\.credentials$',
        '(^|/)Discord\.master\.key$',
        '(^|/)Screenshot[^/]*\.png$',
        '^Mods/TUFReplay/Data/',
        '^Mods/TUFHelperLite/Downloads/'
    ) -join '|'
}
else {
    # 전체: Mods 폴더는 통째로. UMM 폴더의 Log.txt(게임 로그)만 제외
    # StutterFix 의 session.lock(실행 중 표시)이 들어가면 설치한 PC 에서 '지난번 비정상 종료'로 오인하므로 제외
    $exclude = '^Game/.*/Log\.txt$|^Mods/StutterFix/session\.lock$'
    if ($Release -and -not $IncludeSecrets) {
        # 공개 릴리스에는 Quartz 의 Discord 로그인 파일을 넣지 않습니다
        $exclude += '|(^|/)Discord\.credentials$|(^|/)Discord\.master\.key$'
    }
}
Write-Host ("빌드 모드: " + $(if ($Release) { 'GitHub 릴리스용' } elseif ($Lite) { '가벼운 버전 (-Lite)' } else { '전체 (Mods 폴더 통째로)' }))

# 게임이 켜져 있으면 모드 데이터 파일이 쓰이는 중이라 깨진 사본이 들어갈 수 있습니다
if (-not $AllowRunning -and (Get-Process -Name 'A Dance of Fire and Ice' -ErrorAction SilentlyContinue)) {
    throw "얼불춤이 실행 중입니다. 게임을 끄고 다시 빌드하세요."
}

# ── zip 도우미 ──
function New-Zip([string]$path) {
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
    $fs = [IO.File]::Open($path, 'CreateNew')
    return @{ Stream = $fs; Zip = (New-Object IO.Compression.ZipArchive($fs, [IO.Compression.ZipArchiveMode]::Create)) }
}
function Close-Zip($z) { $z.Zip.Dispose(); $z.Stream.Dispose() }

function Add-File($z, [string]$path, [string]$rel) {
    $entry = $z.Zip.CreateEntry($rel, [IO.Compression.CompressionLevel]::Optimal)
    $entry.LastWriteTime = (Get-Item -LiteralPath $path -Force).LastWriteTime
    $in = [IO.File]::Open($path, 'Open', 'Read', 'ReadWrite')
    $outS = $entry.Open()
    try { $in.CopyTo($outS, 1MB) } finally { $outS.Dispose(); $in.Dispose() }
}

$script:added = 0; $script:skipped = 0; $script:bytes = 0
function Add-Tree($z, [string]$src, [string]$prefix) {
    foreach ($f in Get-ChildItem -LiteralPath $src -Recurse -File -Force) {
        $rel = $prefix + $f.FullName.Substring($src.TrimEnd('\').Length + 1).Replace('\', '/')
        if ($rel -match $exclude) { $script:skipped++; continue }
        Add-File $z $f.FullName $rel
        $script:added++; $script:bytes += $f.Length
    }
}

# ── GitHub 릴리스에서 가져오는 모드 ──
# 로컬 폴더(개발용 소스·백업 포함) 대신 저장소의 최신 릴리스 zip 을 넣고, 내 설정 파일만 로컬에서 가져옵니다.
# 설치기도 설치할 때 같은 저장소의 최신 릴리스를 확인해서 더 새 버전이면 덮어씁니다 (src/ModInstaller.cs 의 GitHubMods).
# Info.json 의 Id → 저장소, 릴리스 파일 이름 형식 ({0} = 버전)
$GitHubMods = @{
    'TabeopMacro' = @('mj0284/Adofai-macro', 'TabeopMacro-{0}.zip')
}

function Get-LatestTag([string]$repo) {
    # releases/latest 가 넘겨주는 주소(.../releases/tag/v1.2.3)에서 태그를 읽음 (API 요청 수 제한 없음)
    $req = [Net.HttpWebRequest]::Create("https://github.com/$repo/releases/latest")
    $req.Method = 'HEAD'; $req.AllowAutoRedirect = $false; $req.UserAgent = 'AdofaiSetting-build'
    $resp = $req.GetResponse()
    try { $loc = $resp.Headers['Location'] } finally { $resp.Close() }
    if ($loc -notmatch '/releases/tag/([A-Za-z0-9._-]+)$') { throw "최신 릴리스를 찾지 못했습니다: $repo" }
    return $Matches[1]
}

function Add-GitHubMod($z, $dir, [string]$repo, [string]$assetFormat) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072
    $tag = Get-LatestTag $repo
    $name = $assetFormat -f $tag.TrimStart('v', 'V')
    $tmp = Join-Path $env:TEMP "adofai_gh_$PID.zip"
    $wc = New-Object Net.WebClient
    $wc.Headers['User-Agent'] = 'AdofaiSetting-build'
    try { $wc.DownloadFile("https://github.com/$repo/releases/download/$tag/$name", $tmp) } finally { $wc.Dispose() }
    $src = [IO.Compression.ZipFile]::OpenRead($tmp)
    try {
        $info = $src.Entries | Where-Object { $_.Name -ieq 'Info.json' } |
            Sort-Object { ($_.FullName -split '/').Count } | Select-Object -First 1
        if (-not $info) { throw "$name 안에 Info.json 이 없습니다" }
        $root = $info.FullName.Substring(0, $info.FullName.Length - $info.Name.Length)
        foreach ($e in $src.Entries) {
            if (-not $e.FullName.StartsWith($root) -or $e.FullName.EndsWith('/')) { continue }
            $entry = $z.Zip.CreateEntry("Mods/$($dir.Name)/" + $e.FullName.Substring($root.Length), [IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = $e.LastWriteTime
            $in = $e.Open(); $outS = $entry.Open()
            try { $in.CopyTo($outS) } finally { $outS.Dispose(); $in.Dispose() }
            $script:added++; $script:bytes += $e.Length
        }
    }
    finally { $src.Dispose(); Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue }
    # 내 설정 파일 (Settings.txt 등) 은 로컬 폴더에서
    $settings = @(Get-ChildItem -LiteralPath $dir.FullName -File -Force | Where-Object { $_.Name -match '^Settings\.(txt|json|xml)$' })
    foreach ($f in $settings) {
        Add-File $z $f.FullName "Mods/$($dir.Name)/$($f.Name)"
        $script:added++; $script:bytes += $f.Length
    }
    Write-Host ("  + {0}  (GitHub {1} {2}, 설정 파일 {3}개)" -f $dir.Name, $repo, $tag, $settings.Count)
}

# ── 모드 데이터 (Mods + Doorstop + UMM) ──
function Build-ModsZip([string]$path) {
    $z = New-Zip $path
    try {
        Write-Host "모드 수집: $ModsDir"
        foreach ($d in Get-ChildItem -LiteralPath $ModsDir -Directory) {
            $info = Get-ChildItem -LiteralPath $d.FullName -File | Where-Object { $_.Name -ieq 'Info.json' }
            if (-not $info) { Write-Host "  (건너뜀: Info.json 없음) $($d.Name)"; continue }
            if ($SkipMods -contains $d.Name) { Write-Host "  (건너뜀: 제외 목록) $($d.Name)"; continue }
            $id = $null
            try { $id = (Get-Content -LiteralPath $info.FullName -Raw -Encoding UTF8 | ConvertFrom-Json).Id } catch { }
            if ($id -and $GitHubMods.ContainsKey($id)) {
                Add-GitHubMod $z $d $GitHubMods[$id][0] $GitHubMods[$id][1]
                continue
            }
            Write-Host "  + $($d.Name)"
            Add-Tree $z $d.FullName "Mods/$($d.Name)/"
        }
        Write-Host "Doorstop / Unity Mod Manager 수집"
        foreach ($f in 'winhttp.dll', 'doorstop_config.ini') { Add-File $z "$GameDir\$f" "Game/$f"; $script:added++ }
        Add-Tree $z "$GameDir\A Dance of Fire and Ice_Data\Managed\UnityModManager" "Game/A Dance of Fire and Ice_Data/Managed/UnityModManager/"
    }
    finally { Close-Zip $z }
    Write-Host ("모드 데이터: 파일 {0}개 ({1:N1} MB 원본 → {2:N1} MB 압축), 제외 {3}개" -f $script:added, ($script:bytes / 1MB), ((Get-Item -LiteralPath $path).Length / 1MB), $script:skipped)
}

# ── 설치기 exe 컴파일 ──
function Build-Exe([string]$path) {
    $csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
    if (-not (Test-Path $csc)) { $csc = "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe" }
    New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
    $source = "$PSScriptRoot\src\ModInstaller.cs"
    $default = 'const string ReleaseRepo = "mj0284/adofai-setting";'
    if ($Repo -ne 'mj0284/adofai-setting') {
        # 다른 저장소용: 소스 사본에서 저장소 이름만 바꿔서 컴파일
        $text = [IO.File]::ReadAllText($source)
        if (-not $text.Contains($default)) { throw "ModInstaller.cs 에서 ReleaseRepo 줄을 찾지 못했습니다" }
        $source = Join-Path $env:TEMP "ModInstaller_$PID.cs"
        [IO.File]::WriteAllText($source, $text.Replace($default, "const string ReleaseRepo = `"$Repo`";"), (New-Object Text.UTF8Encoding $true))
        Write-Host "설치기 저장소: $Repo"
    }
    try {
        & $csc /nologo /target:winexe /optimize+ /platform:anycpu /codepage:65001 `
            "/out:$path" `
            "/win32manifest:$PSScriptRoot\src\app.manifest" `
            /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll `
            /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll `
            $source
        if ($LASTEXITCODE -ne 0) { throw "컴파일 실패 ($LASTEXITCODE)" }
    }
    finally { if ($source -ne "$PSScriptRoot\src\ModInstaller.cs") { Remove-Item -LiteralPath $source -Force -ErrorAction SilentlyContinue } }
}

if (-not $Release) {
    # ── 오프라인 exe: exe 끝에 payload.zip + [길이 8바이트][ADOFAIPK] ──
    $payload = Join-Path $env:TEMP "adofai_payload_$PID.zip"
    try {
        Build-ModsZip $payload
        Build-Exe $Out
        Write-Host "exe 에 설치 데이터 붙이는 중..."
        $len = (Get-Item $payload).Length
        $o = [IO.File]::Open($Out, 'Append', 'Write')
        $i = [IO.File]::OpenRead($payload)
        try {
            $i.CopyTo($o, 4MB)
            [byte[]]$tail = [BitConverter]::GetBytes([long]$len) + [Text.Encoding]::ASCII.GetBytes('ADOFAIPK')
            $o.Write($tail, 0, 16)
        }
        finally { $i.Dispose(); $o.Dispose() }
    }
    finally { if (Test-Path $payload) { Remove-Item $payload -Force } }
    Write-Host ("완료: {0} ({1:N1} MB)" -f $Out, ((Get-Item $Out).Length / 1MB))
    return
}

# ── GitHub 릴리스용 ──
New-Item -ItemType Directory -Force $ReleaseDir | Out-Null
$old = if ($KeepMaps) { '^(mods\.zip|files\.txt|ADOFAI_Setting\.exe)$' } else { '^(maps(-\d+)?\.zip|mods\.zip|files\.txt|ADOFAI_Setting\.exe)$' }
Get-ChildItem -LiteralPath $ReleaseDir -File | Where-Object { $_.Name -match $old } | Remove-Item -Force

Build-Exe (Join-Path $ReleaseDir 'ADOFAI_Setting.exe')
Build-ModsZip (Join-Path $ReleaseDir 'mods.zip')

# 맵: [ADOFAI CUSTOM]\[ADOFAI CUSTOM]\ 안의 맵 폴더 하나하나와, 그 밖의 항목([map], html 등)을 단위로
#     원본 크기 기준 $MapPartLimit 이하가 되도록 maps-1.zip, maps-2.zip ... 에 나눠 담습니다.
if ($KeepMaps) { Write-Host '맵: 기존 maps-N.zip 그대로 사용' }
else {
if (-not (Test-Path -LiteralPath $MapsDir)) { throw "맵 폴더가 없습니다: $MapsDir" }
Write-Host "맵 수집: $MapsDir"
$mapSkip = '(^|/)\.tmp\.drive[^/]*/|(^|/)desktop\.ini$'
$units = New-Object System.Collections.Generic.List[object]
foreach ($top in Get-ChildItem -LiteralPath $MapsDir -Force) {
    if ($top.Name -like '.tmp.drive*') { continue }
    $children = if ($top.PSIsContainer -and $top.Name -eq '[ADOFAI CUSTOM]') { Get-ChildItem -LiteralPath $top.FullName -Force } else { @($top) }
    foreach ($item in $children) {
        $files = if ($item.PSIsContainer) { @(Get-ChildItem -LiteralPath $item.FullName -Recurse -File -Force) } else { @($item) }
        $files = @($files | Where-Object { ($_.FullName.Substring($MapsDir.TrimEnd('\').Length + 1).Replace('\', '/')) -notmatch $mapSkip })
        if ($files.Count -eq 0) { continue }
        $size = ($files | Measure-Object Length -Sum).Sum
        $units.Add([pscustomobject]@{ Name = $item.Name; Files = $files; Size = [long]$size })
    }
}
$parts = New-Object System.Collections.Generic.List[object]
$cur = $null
foreach ($u in $units) {
    if ($u.Size -gt $MapPartLimit) { throw "맵 하나가 너무 큽니다 ($([math]::Round($u.Size/1MB)) MB): $($u.Name)" }
    if ($cur -eq $null -or $cur.Size + $u.Size -gt $MapPartLimit) {
        $cur = [pscustomobject]@{ Units = New-Object System.Collections.Generic.List[object]; Size = [long]0 }
        $parts.Add($cur)
    }
    $cur.Units.Add($u); $cur.Size += $u.Size
}
$n = 0
foreach ($p in $parts) {
    $n++
    $zipPath = Join-Path $ReleaseDir "maps-$n.zip"
    Write-Host ("  maps-{0}.zip : 항목 {1}개, {2:N0} MB 원본" -f $n, $p.Units.Count, ($p.Size / 1MB))
    $z = New-Zip $zipPath
    try {
        foreach ($u in $p.Units) {
            foreach ($f in $u.Files) {
                $rel = '[ADOFAI CUSTOM]/' + $f.FullName.Substring($MapsDir.TrimEnd('\').Length + 1).Replace('\', '/')
                Add-File $z $f.FullName $rel
            }
        }
    }
    finally { Close-Zip $z }
    $zs = (Get-Item -LiteralPath $zipPath).Length
    if ($zs -ge 2GB) { throw "maps-$n.zip 이 2GB 를 넘었습니다. -MapPartLimit 를 줄여서 다시 빌드하세요." }
}
}

# files.txt: 이름<TAB>크기 (설치기가 이 목록을 보고 받습니다)
$lines = @('# ADOFAI setting release files: name<TAB>size')
if ($MapsDrive) { $lines += "# maps-drive`t$MapsDrive" }
foreach ($f in Get-ChildItem -LiteralPath $ReleaseDir -File | Where-Object { $_.Name -match '^(mods|maps-\d+)\.zip$' } | Sort-Object { if ($_.Name -eq 'mods.zip') { 0 } else { [int]($_.BaseName -replace '\D', '') } }) {
    $lines += "$($f.Name)`t$($f.Length)"
}
[IO.File]::WriteAllText((Join-Path $ReleaseDir 'files.txt'), (($lines -join "`n") + "`n"), (New-Object Text.UTF8Encoding($false)))

Write-Host "완료: $ReleaseDir"
Get-ChildItem -LiteralPath $ReleaseDir -File | ForEach-Object { Write-Host ("  {0,-22} {1,10:N1} MB" -f $_.Name, ($_.Length / 1MB)) }
