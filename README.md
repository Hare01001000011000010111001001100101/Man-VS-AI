# Man VS AI

슬레이 더 스파이어 2에서 AI와 누가 더 멀리 오르는지 겨루는 모드입니다. 같은 시드, 캐릭터, 승천으로 시작하고, 맵의 경로부터 전투와 보상까지 각자 선택합니다.

**0.3.1 베타 · Windows 64비트 · 슬레이 더 스파이어 2 v0.114.0 / v0.115.0**

[Steam 창작마당](https://steamcommunity.com/sharedfiles/filedetails/?id=3853895536) · [0.3.1 설치 ZIP](https://github.com/Hare01001000011000010111001001100101/Man-VS-AI/releases/download/v0.3.1/Man-VS-AI-0.3.1-Windows-x64.zip) · [변경 내역](https://github.com/Hare01001000011000010111001001100101/Man-VS-AI/releases)

![왼쪽에 대결 진행 상황과 조언 버튼이 보이고 오른쪽에 AI 관전창이 열린 전투](screenshots/duel-and-spectator.png)

## 주요 기능

- **AI 대결과 관전** — 내 페이스대로 진행하면서 AI의 층과 체력을 비교할 수 있습니다. **AI 관전**으로 진행 화면을 열고, **창으로 빼기**로 별도 창에서도 볼 수 있습니다.
- **캐릭터별 조언** — **조언받기**를 누르면 쓸 카드와 대상, 이벤트나 상점에서 고를 선택지를 알려줍니다. 설정에서 상시 조언을 켜거나 수동 조언의 한도를 조정할 수 있습니다. 일반 싱글플레이에서도 설정을 켜면 조언을 받을 수 있습니다.
- **저장과 재도전** — 대결을 저장하고 이어 할 수 있습니다. 결과 화면에서는 내가 사망한 층을 AI에게 맡기거나, AI가 사망한 층에 직접 도전할 수 있습니다.
- **승률 복기** — AI 추천과 다르게 고른 순간 중 예상 승률이 가장 크게 오른 선택과 떨어진 선택을 하나씩 보여줍니다. 당시 추천, 실제 선택, 전후 예상 승률이 표시됩니다.

<details>
<summary>대결 결과와 승률 복기 화면 보기</summary>

![점수표 양쪽에 승률 복기와 사망 층 재도전 버튼이 표시된 화면](screenshots/results-and-review.png)

</details>

## 설치

### Steam 창작마당

[Man VS AI](https://steamcommunity.com/sharedfiles/filedetails/?id=3853895536)를 구독하고 다운로드를 기다립니다. 게임의 **설정 → 모드**에서 모드를 켜고, 게임에서 재시작을 요청하면 재시작합니다.

### GitHub에서 수동 설치

창작마당에서 0.1 베타가 내려오거나 0.3.1 업데이트가 아직 보이지 않으면 이 방법으로 설치하세요.

1. 게임을 종료합니다. 같은 모드를 창작마당에서 구독 중이면 중복 로딩을 막기 위해 먼저 구독을 취소합니다.
2. [Man-VS-AI-0.3.1-Windows-x64.zip](https://github.com/Hare01001000011000010111001001100101/Man-VS-AI/releases/download/v0.3.1/Man-VS-AI-0.3.1-Windows-x64.zip)을 내려받아 압축을 풉니다.
3. Steam 라이브러리에서 **슬레이 더 스파이어 2 → 관리 → 로컬 파일 보기**로 게임 폴더를 엽니다. 그 안의 `mods`에 압축을 풀어 나온 `SpireDuel` 폴더를 넣습니다. `mods` 폴더가 없으면 만들어 주세요.
4. 게임을 열고 **설정 → 모드**에서 **Man VS AI**를 켭니다. 재시작 안내가 나오면 게임을 다시 실행합니다.

설치가 끝나면 `Slay the Spire 2/mods/SpireDuel/SpireDuel.json` 경로에 모드 파일이 있어야 합니다. ZIP에는 AI 모델과 실행 환경이 포함되어 있어 바로 사용할 수 있습니다.

## 대결 시작

메인 메뉴에서 **Man VS AI → 일반**을 선택한 다음 캐릭터와 승천을 고릅니다. 공통 시드는 직접 입력하거나 자동으로 정할 수 있습니다. 첫 실행에는 메인 메뉴에서 AI 파일을 준비하고 캐릭터 선택 화면에서 AI를 예열합니다.

승패는 클리어한 층으로 정합니다. 둘 다 완주하면 점수를 비교하고, 점수도 같으면 무승부입니다.

<details>
<summary>소스 빌드</summary>

PowerShell 7과 Windows에 설치된 슬레이 더 스파이어 2가 필요합니다.

~~~powershell
$game = 'C:/Program Files (x86)/Steam/steamapps/common/Slay the Spire 2'
./Build.ps1 -GamePath $game -Release
~~~

결과 DLL은 `build/release/SpireDuel.dll`에 생성됩니다. 실행용 패키지에 들어가는 AI 런타임과 호환 파일은 위 설치 ZIP에서 받을 수 있습니다.

v0.115.0 호환 파일을 다시 빌드하려면 SpireAdvisor의 `66b1322` 기준 소스에 `advisor-compatibility/SpireAdvisor-v0.115.0.patch`를 적용하고 `Build-AdvisorCompatibility.ps1`에 게임 폴더, 소스 폴더, Mono.Cecil DLL, 출력 경로를 전달합니다. [SpireAdvisor 기준 커밋](https://github.com/YuuLuo/spire-advisor/tree/66b1322b3075e1e424f16dd48362c735d384dc7e)

</details>

## 크레딧

AI 플레이와 조언은 YuuLuo의 SpireAdvisor 및 SpireNet을 사용합니다. [SpireAdvisor](https://github.com/YuuLuo/spire-advisor) · [SpireNet v2.2](https://github.com/YuuLuo/spirenet/releases/tag/v2.2) · [제3자 라이선스 고지](THIRD_PARTY_NOTICES.txt)

이 모드는 제작에 AI 도구를 사용했습니다.
