# Civic Service Traffic

Cities: Skylines II에서 영구차의 건물 접근, 쓰레기·우편 차량의 배차, 긴급차량의 도로 주행을 개선합니다. 모드를 설치하고 도시를 불러오면 자동으로 작동합니다.

**English.** Civic Service Traffic adds a public service requests section to the building info panel, prioritizes delayed garbage and mail collection, and helps responding emergency vehicles pass ordinary road traffic. The panel follows the game language. It displays Korean when Korean is selected and English for other languages.

## 건물별 공공서비스 요청

게임 언어를 한국어로 설정하면 한국어로, 다른 언어로 설정하면 영어로 표시됩니다. 열린 패널에도 언어 변경이 반영됩니다.

2.2.0부터 건물 정보 창 상단의 **공공서비스 요청**에서 현재 접수된 건을 확인할 수 있습니다. 영구차·구급차는 시민별로 표시하고, 쓰레기 수거, 우편 수거·배달, 건물 화재·경찰 출동 및 순찰 요청을 함께 표시합니다. 본관에 연결된 증축 건물의 요청도 포함합니다. 우체통을 선택하면 해당 우체통의 수거 요청을 확인할 수 있습니다.

- **요청 최초 관측**은 모드가 게임 요청을 처음 발견한 게임 시각입니다. 게임의 일반 서비스 요청은 접수 시각을 보관하지 않습니다. 이전 버전의 세이브에서 진행 중이던 요청은 업데이트 후 첫 관측부터 기록하고, 이후에는 저장·불러오기를 거쳐도 이력을 이어갑니다. 우편은 발송물 수거와 수신물 배달의 적체 시간이 별도로 표시됩니다.
- **배차 대기**, **담당 시설 배정**, **차량 배정**을 구분합니다. 차량을 식별하면 현재 지도 좌표와 건물까지의 직선거리를 표시합니다. **차량 따라가기**를 누르면 게임 카메라가 해당 차량으로 이동합니다.
- 우편차와 쓰레기차가 한 요청으로 여러 건물을 도는 경우에는 **순회 요청**으로 표시합니다. 게임이 건물에 기록한 순회 예약 번호와 요청 번호가 일치하는지 확인합니다. 본관과 증축 건물이 같은 요청을 가리키면 한 번만 표시합니다. 순회 요청의 시각·실패 기록과 이 건물에서 별도로 관측한 적체 시각을 구분합니다. 해당 요청이 차량의 현재 요청 또는 배차표에 있을 때 순회 차량을 표시합니다. 순회 차량의 다음 방문지는 게임이 결정합니다.
- **배차 실패**는 게임의 실패 횟수이며, 실패 횟수가 늘어난 시각과 실제 **경로 탐색 실패**가 관측된 시각은 따로 표시합니다. 이미 실패 횟수가 있는 요청을 처음 본 경우 이전 실패 시각은 미확인으로 표시합니다.
- 정보를 펼친 동안 선택한 건물의 상태와 차량 위치를 약 1초마다 갱신합니다. 요청 이력은 시뮬레이션 64틱마다 관측하므로 그 사이 생성되어 완료된 요청은 빠질 수 있습니다.

## 쓰레기와 우편

- 건물에 쓰레기 적체 경고가 뜨면 해당 건물의 수거 요청에 우선권을 줍니다.
- 우편차는 게임이 발행한 요청을 각 건물·우체통의 용량 대비 적체율과 수거·배달을 기다린 시간으로 비교합니다. 같은 시간 기다렸다면 더 많이 찬 곳이, 같은 비율로 찼다면 더 오래 기다린 곳이 앞섭니다. 게임 시간 6시간의 대기에 만재 한 번과 같은 가중치를 줍니다.
- 건물의 발송물 수거와 수신물 배달은 대기 시간을 따로 잽니다. 해당 방향의 적체량이 줄면 그 방향의 대기 시간을 다시 셉니다. 관측한 시간은 도시와 함께 저장합니다. 이전 버전의 도시에서는 처음 관측한 시점부터 계산합니다.
- 시설 출차 대기열, 차량에 들어온 요청, 빈 차량의 다음 목적지 탐색에 반영합니다. 게임의 서비스 구역, 차량 가용 여부와 실제 도로 경로도 배차에 영향을 줍니다.
- 영구차 배차가 반복해서 실패하거나 쓰레기 경고가 오래 지속되면 해당 건물의 도로 접근 지점을 추가로 확인합니다.

## 긴급 출동

긴급 주행 중인 구급차·소방차·경찰차는 일반 도로의 정지·양보 신호와 다른 도로 차량을 통과할 수 있습니다. 중증 환자를 태우고 병원으로 가는 구급차도 적용합니다. 보행자, 열차, 철도 건널목 차단기에는 게임의 통상 주행 판정을 적용합니다.

## 빌드와 검증

Windows에서 Cities: Skylines II 1.7.0f1, PowerShell 7, UI 검증용 Node.js를 사용합니다. 게임이 기본 Steam 폴더 외에 설치되어 있으면 각 PowerShell 명령에 `-GamePath`로 게임 폴더를 지정하세요.

Harmony 2.2.2 공식 릴리스의 `Harmony.2.2.2.0.zip`을 받고 안에 든 `Lib.Harmony.2.2.2.nupkg`를 ZIP 형식으로 풀어 주세요. 아래 예시는 패키지를 저장소 옆 `Lib.Harmony.2.2.2` 폴더에 풀었을 때의 명령입니다. 빌드는 해당 패키지의 `lib/net48/0Harmony.dll` 해시를 확인하고 원본 `LICENSE`를 결과물에 포함합니다. [Harmony 2.2.2 공식 릴리스](https://github.com/pardeike/Harmony/releases/tag/v2.2.2.0)

Harmony DLL에 병합된 MonoMod.Common과 Mono.Cecil의 저작권 고지도 배포 폴더에 복사됩니다. [타사 라이브러리 고지](THIRD-PARTY-NOTICES.txt)

```powershell
pwsh -File ./build.ps1 -HarmonyPackageDirectory ../Lib.Harmony.2.2.2
pwsh -File ./verify-collection.ps1
pwsh -File ./verify-emergency.ps1
pwsh -File ./verify-history.ps1
pwsh -File ./verify-status.ps1
```

빌드 결과는 `dist/CivicServiceTraffic`에 생성됩니다. Windows에서 로컬로 설치하려면 게임을 종료하고 이 폴더를 `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods` 아래로 복사하세요.
