# iPazzPort KP-M5 에어마우스 리모컨 리매퍼

2.4G / Bluetooth 겸용 에어마우스 리모컨의 버튼을 **원하는 동작으로 바꿔 쓰기 위한 Windows 도구**입니다.
스크롤 가속, 탭 전환, 우클릭 유지, 음성 입력, **Caps Lock 레이어(F1~F12)** 같은 기능을 넣었습니다.

- 대상 하드웨어: **iPazzPort Gyroscope Air Mouse KP-M5 계열** (USB `VID_620A&PID_0407`)
- 방식: [Interception](https://github.com/oblitum/Interception) 커널 필터 드라이버 + **리모컨 장치에만** 거는 선택적 필터
- 플랫폼: Windows 10/11 x64, .NET 8

> ⚠️ 이 도구는 **키보드 클래스 필터 드라이버**를 사용합니다. 잘못 설정하면 키보드 입력이 막힐 수 있어서
> "리모컨 장치에만 필터" + "예외 시 자동 해제"로 설계했고, 복구 절차를 아래에 정리했습니다.

---

## 이미지

| | |
|---|---|
| ![전면](docs/images/front.jpg) | ![전면/후면](docs/images/back.jpg) |
| **전면** — 전원, 방향/OK, 홈, 뒤로, 메뉴(≡), 볼륨±, 마우스 토글 | **전면 + 후면 미니 키보드** — 안드로이드 TV 박스, PC, 폰(OTG) 등 |
| ![듀얼모드](docs/images/bt.jpg) | ![제원](docs/images/side.jpg) |
| **2.4G + BT 5.2 듀얼 모드** (2.4G는 동글, BT는 페어링) | **제원** — 155×45×9 mm, 58키, 250 mAh, 2.4~2.4835 GHz GFSK |
| ![백라이트](docs/images/keys.jpg) | ![7색 백라이트](docs/images/box.jpg) |
| **7색 백라이트(옵션 모델)** — `Fn+Space` | 백라이트/마이크는 **옵션 사양**이라 없는 개체도 있음 |

---

## 버튼 → PC 신호 (실측)

| 버튼 | 신호 | 리매핑 |
|---|---|---|
| ↑ ↓ ← → | `key:26 / 28 / 25 / 27` (키보드) | ✅ |
| OK | `mouse:1` (왼쪽 클릭, 에어마우스 모드) / 모드에 따라 `key:0D` | ✅ |
| 메뉴(≡) | `key:5D` (Apps) | ✅ |
| 뒤로 / 홈 / 볼륨± | Consumer HID `0x0224 / 0x0223 / 0x00E9 / 0x00EA` | ❌ (Interception 범위 밖) |
| 전원 | HID System Control | ❌ (PC 절전) |
| 에어마우스 토글 | **신호 없음** (펌웨어 내부) | ❌ |
| Fn | **신호 없음** (토글, 펌웨어 내부) | ❌ |

> Consumer(뒤로/홈/볼륨)와 전원은 키보드/마우스 클래스가 아니라서 Interception이 잡지 못합니다.
> Fn·에어마우스 토글은 애초에 HID 리포트를 보내지 않습니다.

---

## 현재 기본 매핑

| 버튼 | 동작 |
|---|---|
| ↑ / ↓ | 휠 스크롤 (짧게 = 1칸, 길게 = S자 가속) |
| ↑↑ / ↓↓ (더블탭) | **자동 스크롤 토글** (웹툰용 저속) — 한 번 탭하면 정지 |
| ← | 이전 탭 (`Ctrl+Shift+Tab`) |
| ← 길게 (0.6s) | **음성 입력** (`Win+H`) |
| → | 다음 탭 (`Ctrl+Tab`) |
| 메뉴 | **우클릭** (누르고 있으면 버튼 유지) |
| Caps + Q~P | **F1~F10** |
| Caps + Delete / Backspace | **F11 / F12** |
| Caps 단독 | 원래 Caps Lock 토글 |

### Caps Lock 레이어
미니 키보드에 F1~F12가 없어서, **Caps Lock을 누른 채** Q W E R T Y U I O P / Delete / Backspace를 누르면
F1~F12가 나갑니다. Caps를 그냥 탭하면 기존 Caps Lock으로 동작합니다.

> `Fn + Caps = ~` 는 펌웨어가 `~` 키를 보내므로 이 레이어와 충돌하지 않습니다.

---

## 제조사 단축키 (하드웨어)

| 기능 | 조합 |
|---|---|
| 블루투스 페어링 | `OK` + `Back` 길게 (LED 빠르게 깜빡) |
| 커서 속도 올리기 | `OK` + `볼륨+` 3초 |
| 커서 속도 내리기 | `OK` + `볼륨-` 3초 |
| 백라이트 색 변경 (옵션) | `Fn` + `Space` |
| 절전/깨우기 | 자동 슬립, 아무 키나 누르면 깨어남 |

### 2.4G ↔ BT 전환
하드웨어 스위치가 없습니다. **동글을 꽂으면 2.4G**, 빼면 BT로 붙는 식이라
"동글 꽂기/빼기"가 사실상 모드 스위치입니다. 둘 다 살아 있으면 입력이 중복됩니다.

---

## 설치

### 1) Interception 드라이버
1. <https://github.com/oblitum/Interception/releases> 에서 `Interception.zip` 다운로드
2. 관리자 권한으로 `install-interception.exe /install`
3. **재부팅**
4. `library/x64/interception.dll` 을 빌드 출력(exe 옆)에 복사

> 이 저장소에는 드라이버/ DLL을 포함하지 않습니다 (라이선스).

### 2) 빌드
```powershell
dotnet build -c Release
```

### 3) 실행
```powershell
.\bin\Release\net8.0-windows\remote-mapper.exe
```

- 트레이 아이콘 / `Ctrl+Alt+R` : 일시중지·재개
- 트레이 → `설정 다시 읽기`, `로그 열기`
- 로그: `%LOCALAPPDATA%\RemoteMapper\mapper.log`

### 4) 자동 시작
```powershell
powershell -ExecutionPolicy Bypass -File scripts/install-startup.ps1
```

---

## 설정 `config.json`

exe 옆에 두고, 수정 후 트레이 → **설정 다시 읽기**.

```json
{
  "device": { "vid": "620A", "pid": "0407" },
  "enabled": true,
  "debug": false,

  "capsLayer": {
    "enabled": true,
    "map": { "51": "F1", "57": "F2", "45": "F3", "52": "F4", "54": "F5",
             "59": "F6", "55": "F7", "49": "F8", "4F": "F9", "50": "F10",
             "2E": "F11", "08": "F12" }
  },

  "bindings": [
    { "name": "위", "match": "key:26",
      "action": { "type": "scroll", "step": 45, "maxStep": 100,
                  "startIntervalMs": 170, "minIntervalMs": 85, "rampMs": 1100,
                  "doubleTapAuto": true, "autoStep": 6, "autoIntervalMs": 20 } },

    { "name": "왼쪽 길게(음성)", "match": "key:25hold",
      "action": { "type": "send", "keys": "Win+H", "holdMs": 600 } },

    { "name": "메뉴(우클릭)", "match": "key:5D",
      "action": { "type": "mousebutton", "button": "right" } },

    { "name": "OK(마우스)", "match": "mouse:1", "action": { "type": "none" } }
  ]
}
```

### match
| 형식 | 의미 |
|---|---|
| `key:XX` | 키보드 vkey(16진). `26`↑ `28`↓ `25`← `27`→ `0D`Enter `5D`Menu |
| `key:XXhold` | 같은 키를 길게 눌렀을 때 (짧게 = 원래 바인딩) |
| `mouse:N` | 마우스 버튼. `1`왼쪽 `2`오른쪽 `3`가운데 |

### action
| type | 필드 | 설명 |
|---|---|---|
| `send` | `keys` | 키 조합 주입 (`"Ctrl+Alt+Left"`, `"MediaPlayPause"`, `"F5"`, `"Win+H"` …) |
| `run` | `path`, `args` | 프로그램 실행 |
| `scroll` | `step`, `maxStep`, `startIntervalMs`, `minIntervalMs`, `rampMs`, `doubleTapAuto`, `autoStep`, `autoIntervalMs` | 휠 스크롤/자동 스크롤 |
| `mousebutton` | `button` | 마우스 버튼 down/up (누르고 있으면 유지) |
| `none` | | 그대로 통과 |

`send`에 `"repeat": true`를 주면 누르고 있는 동안 반복합니다.

---

## 안전 설계

1. **리모컨 장치에만 필터**: predicate가 하드웨어 ID `VID_620A&PID_0407` 인 장치에만 1을 반환.
   물리 키보드/마우스는 드라이버를 거치지 않습니다.
2. **예외 시 자동 해제**: 캡처 루프에서 예외가 나면 즉시 `interception_destroy_context()`.
3. **프로세스 종료 시 해제**: 앱을 끄면 필터가 풀립니다.
4. 일시중지(`Ctrl+Alt+R`) 지원.

---

## 복구 / 제거

### 정상 제거
1. 트레이 → **종료**
2. 자동 시작 제거: `scripts/uninstall-startup.ps1`
3. Interception 제거(관리자):
   ```
   "C:\...\Interception\command line installer\install-interception.exe" /uninstall
   ```
4. **재부팅**

### 키보드가 먹통이 되었을 때
1. 작업 관리자에서 `remote-mapper.exe` 종료 → 필터가 풀립니다.
2. 그래도 안 되면 Interception 제거 후 **재부팅**.
3. 부팅 후에도 문제가 있으면 `UpperFilters` 확인:
   ```
   reg query "HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e96b-e325-11ce-bfc1-08002be10318}" /v UpperFilters
   ```
   값이 `kbdclass` 만 남아야 정상입니다.

> 필터는 부팅 시 로드되므로, **제거 후 재부팅**이 가장 확실합니다.

---

## 파일 구조

```
remote-mapper/
├─ Program.cs            # 트레이 앱 (Interception 캡처, 매핑)
├─ remote-mapper.csproj
├─ app.manifest
├─ config.sample.json
├─ scripts/
│  ├─ install-startup.ps1
│  └─ uninstall-startup.ps1
├─ docs/images/          # 제품 사진
└─ backup/               # 원본 캡처 로그/매핑표
```

---

## 한계

- **Consumer HID**(뒤로/홈/볼륨)는 Interception이 다루지 못해 리매핑 불가.
- **Fn, 에어마우스 토글, 전원**은 HID 이벤트가 없어 감지 불가.
- **BT 모드**는 하드웨어 ID가 `BTHENUM\...` 로 달라서 현재 필터에 걸리지 않습니다.
  (원하면 `device`에 BT 장치 ID를 추가로 매칭하도록 확장 가능)
- 백라이트/마이크는 **옵션 사양**으로, 없는 개체가 있습니다.

---

## 라이선스 / 크레딧

- 이 저장소의 코드: **MIT** (아래 LICENSE)
- [Interception](https://github.com/oblitum/Interception) 드라이버/라이브러리: **LGPL 3.0 (비상업용 무료)**,
  상업적 사용은 별도 라이선스가 필요합니다. 드라이버 바이너리는 이 저장소에 포함하지 않습니다.
- 제품 사진: iPazzPort 제품 페이지 이미지 (문서화 목적)
