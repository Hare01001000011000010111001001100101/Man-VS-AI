# Man VS AI 0.3.1

슬레이 더 스파이어 2에서 AI와 같은 시드, 캐릭터, 승천으로 시작해 각자 경로와 행동을 고르는 대결 모드입니다. Windows 64비트에서 게임 v0.114.0과 v0.115.0을 지원합니다.

## 실행

창작마당 항목을 구독하고 게임의 모드를 활성화한 뒤 메인 메뉴에서 **Man VS AI → 일반**을 선택합니다. AI 진행은 **AI 관전**으로 볼 수 있고, **조언받기**를 누르면 현재 고를 행동을 안내합니다. 일반 싱글플레이에서 조언을 쓰려면 모드 설정에서 켭니다. [Steam 창작마당](https://steamcommunity.com/sharedfiles/filedetails/?id=3853895536)

대결을 저장하고 이어 하거나 결과 화면에서 내가 사망한 층을 AI에게 맡기고, AI가 사망한 층에 직접 도전할 수 있습니다. 결과 화면에는 AI 추천과 다르게 골랐을 때 예상 승률이 가장 크게 오른 순간과 떨어진 순간이 표시됩니다.

## 소스 빌드

PowerShell 7과 로컬에 설치된 슬레이 더 스파이어 2가 필요합니다. Steam 설치 경로에 맞춰 아래 경로를 바꿔 실행합니다.

~~~powershell
$game = 'C:/Program Files (x86)/Steam/steamapps/common/Slay the Spire 2'
./Build.ps1 -GamePath $game -Release
~~~

빌드 결과는 `build/release/SpireDuel.dll`입니다. 배포판을 구성할 때는 빌드한 DLL과 `Start-Duel.ps1`, 모드 설정 파일, `THIRD_PARTY_NOTICES.txt`를 사용합니다. 실행에는 배포판에 들어 있는 `SpireDuel.AI-v1.zip`도 필요하며, 게임 v0.115.0에서는 `assets/SpireAdvisor-v0.115.0.bin`을 사용합니다.

호환 파일을 다시 빌드할 때는 [SpireAdvisor 커밋 66b1322](https://github.com/YuuLuo/spire-advisor/tree/66b1322b3075e1e424f16dd48362c735d384dc7e)에 `advisor-compatibility/SpireAdvisor-v0.115.0.patch`를 적용합니다. `advisor-compatibility/Build-AdvisorCompatibility.ps1`에 게임 폴더, 패치를 적용한 소스 폴더, Mono.Cecil DLL과 출력 파일 경로를 전달합니다.

## 크레딧

대결에 사용하는 SpireAdvisor와 SpireNet은 YuuLuo의 프로젝트입니다. 제3자 구성 요소의 출처와 라이선스는 [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt)에 있습니다.

이 모드는 제작에 AI 도구를 사용했습니다.
