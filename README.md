# ADOFAI setting

얼불춤(A Dance of Fire and Ice) 모드와 맵을 PC방 같은 새 PC에 한 번에 설치하는 프로그램입니다.

## 사용법

1. 얼불춤을 끈 상태에서 **[ADOFAI_Setting.exe 받기](https://github.com/mj0284/adofai-setting/releases/latest/download/ADOFAI_Setting.exe)**
2. 실행하면 최신 릴리스에서 모드 데이터를 받아 옵니다.
   서명 안 된 exe 라서 Windows 경고가 뜨면 **추가 정보 → 실행** 을 누르세요.
3. 얼불춤 폴더가 맞는지 확인하고 **설치**
   - 모드 → 게임 폴더 (Doorstop · Unity Mod Manager · 필요한 모드(JALib 등) 자동 설치)
   - 타법 매크로(TabeopMacro) → [mj0284/Adofai-macro](https://github.com/mj0284/Adofai-macro/releases) 최신 릴리스 (내장 버전보다 새 버전이 있으면 받아서 덮어씀)
   - 맵 → `문서\[ADOFAI CUSTOM]`
   - 다 끝나면 설치 완료 창만 뜨고, 확인을 누르면 설치기가 자동으로 꺼집니다.
4. 게임 실행 후 `Ctrl+F10` 으로 모드 매니저를 열 수 있습니다.

## 릴리스 파일

| 파일 | 내용 |
|---|---|
| `ADOFAI_Setting.exe` | 설치기 (실행하면 아래 파일을 받아서 설치) |
| `files.txt` | 설치기가 읽는 파일 목록 (`이름<TAB>크기`) |
| `mods.zip` | `Mods/…` 모드 폴더 + `Game/…` Doorstop · Unity Mod Manager |
| `maps-1.zip`, `maps-2.zip`, … | `[ADOFAI CUSTOM]/…` 맵 (GitHub 파일 크기 제한 때문에 나눠 담음) |

설치기는 GitHub API 대신 `releases/latest/download/` 링크로 받기 때문에, 한 IP 를 여러 PC 가 같이 쓰는 PC방에서도 요청 수 제한에 걸리지 않습니다.

## 빌드 (집 PC에서)

얼불춤을 끈 상태에서:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1 -Release
```

`%USERPROFILE%\adofai-setting-build\release` 에 릴리스 파일이 만들어집니다. 새 릴리스로 올리면 설치기는 항상 최신 릴리스를 받습니다.

올리기 전에 실제로 설치가 되는지 확인 (가짜 게임 폴더에 설치하고 zip 과 CRC 비교, Python 필요):

```powershell
powershell -ExecutionPolicy Bypass -File tools\test_release.ps1
```

### 자동 업데이트

`tools\auto_update.ps1` 은 지금 PC 의 모드·맵을 최신 릴리스와 비교해서 바뀐 파일만 교체합니다 (설치기 exe 와 버전 번호는 그대로). 작업 스케줄러에 로그온 작업으로 등록해 두면 PC 를 켤 때마다 창 없이 돕니다. 얼불춤이 켜져 있으면 꺼질 때까지 기다리고, 결과는 `%USERPROFILE%\adofai-setting-build\auto\auto_update.log` 에만 남깁니다.

### 빌드 옵션

| 옵션 | 설명 |
|---|---|
| `-Release` | GitHub 릴리스용 파일 만들기 (없으면 모드를 exe 에 통째로 넣은 오프라인 설치기) |
| `-SkipMods A,B` | 넣지 않을 모드 폴더 (기본: `TUFReplay`) |
| `-MapsDir` | 맵 폴더 (기본: `문서\[ADOFAI CUSTOM]`) |
| `-ModsDir` | 넣을 모드 폴더 (기본: 게임 폴더의 `Mods`, Doorstop · UMM 은 항상 게임 폴더에서) |
| `-Repo` | 설치기가 받아올 저장소 (기본: `mj0284/adofai-setting`, 다른 저장소용 설치기를 만들 때) |
| `-MapsDrive` | 맵을 받아올 구글 드라이브 공개 폴더 주소. 주면 설치기가 맵을 드라이브에서 받고, `maps-N.zip` 은 드라이브가 막혔을 때 쓰는 백업이 됨 |
| `-KeepMaps` | 맵을 다시 압축하지 않고 기존 `maps-N.zip` 을 그대로 쓰기 |
| `-ReleaseDir` | 릴리스 파일을 만들 폴더 |
| `-IncludeSecrets` | Quartz 의 Discord 로그인 파일도 넣기 (공개 릴리스면 누구나 받을 수 있으니 주의) |
| `-Lite` | 개인 데이터·캐시를 빼고 가볍게 |

## 참고

- 다른 사람이 만든 모드를 그대로 담아 배포합니다. 각 모드의 저작권은 제작자에게 있습니다.
- 공개 저장소라 링크를 아는 사람은 누구나 받을 수 있습니다.
