# POMP

**한국어** | [English](README.en.md)

**Visual Studio 안의 AI 코딩 파트너.** 편집기 옆 창에서 AI 에이전트에게 코드 읽기·수정·빌드·테스트·디버깅을 맡긴다.
Visual Studio 2017(15.9) · 2019(16.10+) · 2022 · 2026을 지원한다.

| 구성 요소 | 버전 | 맡는 일 |
|---|---|---|
| POMP | 0.7.10 | Visual Studio 확장: 채팅 화면, VS 도구, 승인 카드, 에이전트·팀 관리 |
| omp | 19.8.14 | [oh-my-pi](https://github.com/can1357/oh-my-pi)(MIT) 대화·에이전트 엔진. Codex 계정에서 제공하는 경우 GPT-6.3 Astra도 선택 가능 |

![POMP 소개](docs/media/pomp-intro.gif)

<!-- howto-videos -->
## 기능별 영상

**편집기 코드 블록 연동** — 코드를 선택하고 우클릭 아이콘으로 `파일:줄` 코드 참조를 입력창에 바로 넣거나 `Alt+M`으로 그 자리에서 질문·수정 미리 보기·입력창 이동까지 처리한다.

![편집기 코드 블록 연동](docs/media/howto-code-ref.gif)

**솔루션 탐색기 연동** — 프로젝트·폴더·파일을 여러 개 선택하고 우클릭해 경로 참조를 넣거나 POMP에게 질문하고, 원하는 에이전트·팀에게 바로 보낸다.

![솔루션 탐색기 연동](docs/media/howto-explorer.gif)

**코드 수정 제안 승인** — 고칠 내용을 승인 카드의 Diff로 검토하고 허용하면 편집기 버퍼에 바로 반영된다. 저장은 사용자가 결정한다.

![코드 수정 제안 승인](docs/media/howto-fix.gif)

**Live 추적 · 변경 표시 · POMP 책갈피** — Live(`Alt+L`)와 책갈피(`Alt+K`)를 켜면 편집기가 수정 위치를 자동 추적하고 바뀐 줄에 `+`/`−` 표시를 붙인다. 표시를 누르면 이전·이후 비교와 되돌리기, 책갈피 창에는 대화별 `[POMP]` 폴더가 생긴다.

![Live 추적 · 변경 표시 · POMP 책갈피](docs/media/howto-live.gif)

<table>
  <tr>
    <td align="center" valign="top" width="50%"><b>인라인 자동완성 · AI 설명 캡션</b><br>편집 중 인라인 고스트 제안을 <code>Tab</code>으로 수락하고, 선언 줄의 AI 설명 캡션으로 메서드 동작을 바로 확인한다.</td>
    <td align="center" valign="top" width="50%"><b>지식 추가</b><br>선택한 코드 줄을 지식에 저장하고, 대화나 에이전트 요청에 함께 전달한다.</td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-editor-ai.gif" width="100%" alt="인라인 자동완성 · AI 설명 캡션"></td>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-knowledge.gif" width="100%" alt="지식 추가"></td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><b>컨텍스트 바구니 · 구성 막대</b><br><code>@</code> 멘션으로 파일과 지식을 바구니에 담고, 컨텍스트 구성 막대에서 항목별 토큰 비중을 한눈에 확인한다.</td>
    <td align="center" valign="top" width="50%"><b>작업 중 지시 · <code>/btw</code></b><br>작업이 도는 동안 대기열의 메시지를 지금 보내기로 바로 전달하고, <code>/btw</code>로 진행 중인 작업을 건드리지 않고 곁다리 질문을 한다.</td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-basket.gif" width="100%" alt="컨텍스트 바구니 · 구성 막대"></td>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-steer.gif" width="100%" alt="작업 중 지시 · /btw"></td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><b>추론 모드 (<code>Ultra</code> · <code>Persistent</code>)</b><br><code>Ultra</code>에서 서브모델과 추론 수준을 고르거나 <code>Persistent</code>(∞)로 실행 시간 한도를 정해 긴 작업을 이어간다.</td>
    <td align="center" valign="top" width="50%"><b>화면 제어 (Computer Use)</b><br>대화별로 화면·입력 제어를 켜고 승인 카드 확인 후 데스크톱 화면을 읽어 클릭·입력 작업을 수행한다.</td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-modes.gif" width="100%" alt="추론 모드 (Ultra · Persistent)"></td>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-computer.gif" width="100%" alt="화면 제어 (Computer Use)"></td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><b>에이전트·팀 탭 · 되돌리기/재실행/분기</b><br>역할 에이전트나 팀을 전용 아이콘 탭으로 열어 대화하고, 각 답변에서 복사·되돌리기·다시 실행·분기를 바로 실행한다.</td>
    <td align="center" valign="top" width="50%"><b>조언자 (Advisor)</b><br>조언자를 켜두면 주 에이전트의 변경을 지켜보고 리뷰 메모와 이력을 남긴다.</td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-partner.gif" width="100%" alt="에이전트·팀 탭 · 되돌리기/재실행/분기"></td>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-advisor.gif" width="100%" alt="조언자 (Advisor)"></td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><b>역할 · 팀 구성 및 실행</b><br>역할마다 아이콘과 모델을 지정하고 여러 역할을 팀으로 묶어 멀티 에이전트 협업을 실행한다.</td>
    <td align="center" valign="top" width="50%"><b>작업 탭 (워크플로 · 코드 점검)</b><br>대화별 워크플로와 저장된 워크플로를 관리하고, 코드 점검에서 컴파일 오류와 에이전트 지적 항목을 한 번에 수정 요청한다.</td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-team.gif" width="100%" alt="역할 · 팀 구성 및 실행"></td>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-work.gif" width="100%" alt="작업 탭 (워크플로 · 코드 점검)"></td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><b>자동화 규칙</b><br>빌드 실패·파일 저장·일정 같은 신호에 알림, 채팅 전달, 워크플로, 스크립트 실행을 연결한다.</td>
    <td align="center" valign="top" width="50%"><b>도구 탭 (대화 · 스킬 · MCP · 규칙)</b><br>대화별 도구 스위치, 스킬, MCP 서버, 지식, 규칙을 한 화면에서 관리한다.</td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-automation.gif" width="100%" alt="자동화 규칙"></td>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-tools.gif" width="100%" alt="도구 탭 (대화 · 스킬 · MCP · 규칙)"></td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><b>계정 · 모델 선택 · 사용량</b><br>구독 계정(Antigravity ACP 포함)을 연결하고 역할별·보조 모델을 직접 고르며, 입력창 아래에서 실시간 사용량을 확인한다.</td>
    <td align="center" valign="top" width="50%"><b>원격 모델 공유 · 연결</b><br>공유 PC의 주소와 일회용 연결 코드로 다른 PC에서 모델을 연결해 사용한다. 연결 정보는 시연용이다.</td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-accounts.gif" width="100%" alt="계정 · 모델 선택 · 사용량"></td>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-remote.gif" width="100%" alt="원격 모델 공유 · 연결"></td>
  </tr>
</table>
<!-- /howto-videos -->

## POMP와 omp

- **omp**는 모델 호출, 도구 호출 반복, 하위 에이전트, 스킬·MCP, 대화 기록을 맡는 엔진이다. VSIX에 들어 있어 따로 설치하지 않는다.
- **POMP**는 omp를 Visual Studio에 연결한다. 편집기·솔루션·빌드·테스트·디버거·Git·NuGet을 에이전트 도구로 주고, 변경과 실행은 승인 카드로 묻는다.
- POMP 릴리스마다 omp 버전 하나를 고정해 함께 배포한다(위 표). 자세한 구조는 [아키텍처](docs/architecture.md).

## 주요 기능

| 기능 | 설명 |
|---|---|
| 편집기에서 바로 | 선택한 코드를 우클릭 **POMP** 메뉴나 단축키로 설명·리뷰·수정·테스트 작성. **POMP에게 질문**으로 그 자리에서 묻는다. |
| 승인한 것만 적용 | 변경은 Diff로 보여 주고, 허용한 것만 편집기 버퍼에 넣는다. 저장은 사용자가 한다. |
| Live 표시 | 에이전트가 고친 위치로 편집기가 따라가고, 바뀐 줄에 `+`/`−` 표시가 붙는다. 언어와 관계없다. 누르면 이전·이후 비교와 **원복**. |
| POMP 책갈피 | 요청마다 바뀐 파일의 첫 줄을 VS 책갈피 창의 대화별 폴더에 남긴다. |
| 컨텍스트 바구니 · 지식 | 파일·폴더·심볼을 담아 질문 범위로 쓰고, 선택한 줄은 지식으로 저장해 함께 보낸다. |
| 작업 중 지시 · BTW | 작업 중에 대기열 메시지의 **지금 보내기**(또는 `/steer`)로 하던 작업에 바로 전하고, `/btw`로 작업과 별도로 잠깐 묻는다. |
| 에이전트 · 팀 · 조언자 | 역할 에이전트와 팀에게 일을 맡기고, 조언자가 작업을 지켜보며 의견을 낸다. |
| 작업 탭 · 도구 탭 | 대화별·저장된 워크플로, 격리 실행 결과, 코드 점검과 자동화. 대화 설정·스킬·MCP·지식·규칙 관리. |
| 계정 · 모델 | 구독 로그인, API 키, 직접 띄운 모델 서버. 채팅·에이전트마다 모델을 고르고 사용량을 본다. |
| 원격 탭 | 인터넷 없는 PC가 같은 네트워크에서 로그인한 PC의 모델을 연결 코드로 빌려 쓴다. 편집·빌드는 그 PC의 VS에서 그대로 한다. |
| 메신저 원격 제어 | Telegram·Discord·Slack·Mattermost·Matrix·사내 메신저에서 대화를 이어 가고, 승인에 답하고, 방마다 에이전트·팀을 정한다. |
| 15개 언어 | 한국어, 영어, 일본어, 중국어(간체·번체), 독일어, 프랑스어, 스페인어, 포르투갈어(브라질), 이탈리아어, 러시아어, 폴란드어, 체코어, 튀르키예어, 노르웨이어. VS 표시 언어를 따르며 옵션에서 바꿀 수 있다. |
| `.pomp` 폴더 | 프로젝트용 에이전트·규칙·스킬·정책은 저장소와 함께, 대화 기록은 `.pomp\local\`(커밋 제외)에 둔다. |

## 화면

<table>
  <tr>
    <td align="center"><img src="docs/media/chat-explain.png" width="260" alt="선택한 코드 설명"><br>선택한 코드 설명</td>
    <td align="center"><img src="docs/media/approval-card.png" width="260" alt="승인 카드"><br>실행 전 승인</td>
    <td align="center"><img src="docs/media/partner-delegation.png" width="260" alt="에이전트 위임"><br>에이전트에게 위임</td>
  </tr>
</table>

![Visual Studio 안의 POMP](docs/media/vs-overview.png)

화면별 설명은 [화면 가이드](docs/screen-guide.md)에 있다.

## 설치

필요한 것
- Windows 10/11, Visual Studio 2017 15.9, 2019 16.10 이상, 2022, 2026 (Community · Professional · Enterprise)
- Microsoft Edge WebView2 Runtime 111 이상 (Windows 11과 최신 VS에는 이미 들어 있다)
- AI 모델 공급자 계정(구독 로그인) 또는 API 키

VS 2017·2019는 32비트, 2022·2026은 64비트 프로그램이어서 패키지를 나눠 배포한다. 64비트 패키지 하나가 2022와 2026을 함께 커버한다.

| 패키지 | 확장 관리에 보이는 이름 | 설치되는 VS |
|---|---|---|
| `Pomp.VS2017-<버전>.vsix` | POMP (VS2017) | Visual Studio 2017 15.9 (기본 CodeLens 캡션 없음) |
| `Pomp.VS2019-<버전>.vsix` | POMP (VS2019) | Visual Studio 2019 16.10 – 16.11 |
| `Pomp.VS2022-<버전>.vsix` | POMP (VS2022) | Visual Studio 2022 (17.x) · 2026 (18.x) |

설치
1. **Visual Studio Marketplace** (등록 준비 중): VS의 **확장 > 확장 관리**에서 `POMP`를 검색해 설치한다.
2. **VSIX 파일**: VS 버전에 맞는 VSIX를 고르고(위 표), Visual Studio를 모두 닫은 뒤 더블클릭해 설치한다.
   직접 빌드하려면 [개발 문서](docs/development.md#빌드)를 따른다(`build\build.ps1` → `artifacts\`).
3. VS를 다시 열고 **보기 > 다른 창 > POMP**(또는 `Shift+Alt+Q`)로 연다. 처음에는 계정 탭이 열린다 — 로그인하거나 API 키를 넣으면
   바로 시작한다. 인터넷이 없는 PC는 원격 탭에서 같은 네트워크의 다른 PC 모델에 연결한다.

처음 쓰는 순서는 [빠른 시작](docs/quick-start.md)에 단계별로 정리했다.

## 단축키

| 키 | 동작 |
|---|---|
| `Shift+Alt+Q` | POMP 열기 |
| `Shift+Alt+N` | 새 대화 |
| `Shift+Alt+E` / `R` / `F` / `U` | 이 코드 설명 / 리뷰 / 고치기 / 테스트 작성 |
| `Shift+Alt+I` | 현재 파일을 컨텍스트 바구니에 추가 |
| `Alt+M` | POMP에게 질문 |
| `Alt+/` | 선택한 줄을 지식에 추가 |
| `Alt+J` | 편집기 ↔ 채팅 포커스 전환 |
| `Alt+;` / `Alt+'` | 컨텍스트 바구니 열기 / 편집기 컨텍스트 포함 켜고 끄기 |
| `Alt+L` / `Alt+K` | Live 수정 따라가기 / POMP 변경 책갈피 켜고 끄기 |
| `Ctrl+Alt+T`, `Alt+,` / `Alt+.` | 보낼 대상(에이전트·팀) 목록 / 이전·다음 대상 |
| `Alt+Q` | 권한 모드 고르기 |
| `Alt+A` / `Alt+D` | 승인 카드 허용 / 거부 |

모든 키는 도구 › 옵션 › Pomp › 일반 › 단축키에서 바꾼다(채팅 창 안의 키도 같은 곳). 채팅 입력창에서는 `Enter` 전송, `Ctrl+Enter` 작업 중 바로 전달, `Shift+Enter` 줄바꿈, `@` 파일 멘션, `/` 명령.

## 문서

| 문서 | 내용 |
|---|---|
| [개요](docs/overview.md) | POMP가 무엇이고 어떻게 동작하는지, 할 수 있는 일, 안전 모델 |
| [빠른 시작](docs/quick-start.md) | 설치부터 첫 질문·첫 변경·에이전트 위임까지 |
| [화면 가이드](docs/screen-guide.md) | 실제 화면으로 보는 탭·버튼 설명 |
| [설정 안내](docs/settings.md) | 도구 > 옵션 > Pomp의 각 설정이 하는 일·기본값·재시작 여부 |
| [에이전트·팀](docs/agent-teams.md) | 에이전트·팀 만들기와 쓰기, 구성원 중지, 자동화 |
| [메신저 원격 제어](docs/remote-channels.md) | Telegram·Discord·Slack·Mattermost·Matrix·사내 메신저에서 POMP 대화 이어 가기 |
| [개발 문서](docs/development.md) | 빌드, 디버깅, 구성, 구현 범위 |
| [아키텍처](docs/architecture.md) · [UI 프로토콜](docs/ui-protocol.md) | 구현 기준과 내부 메시지 규약 |

## 안전에 관해

- 기본 승인 모드는 매번 묻기(`Always ask`)다. 파일·프로젝트 변경, 빌드·테스트·셸 실행, Git·NuGet·디버거 조작은 승인 뒤에만 한다.
  "이 세션 동안 허용"·"항상 허용"을 고르면 그 도구는 다시 묻지 않는다.
- 하위 에이전트 실행(`task`)을 허용하면 그 에이전트는 작업이 끝날 때까지 도구별로 다시 묻지 않는다 — 승인 카드가 이를 알려 준다.
- POMP는 OS 샌드박스가 아니다. 신뢰할 수 없는 저장소의 도구 규칙·MCP 설정 같은 실행 설정은 시작 전 신뢰 카드에서 검토한다.
- 메신저 원격 제어는 페어링한 사용자만 쓸 수 있고, 기본으로 모든 도구 승인을 묻는다. 메신저에서는 "항상 허용"을 줄 수 없다.
- 네트워크 도구(웹 검색·URL 읽기·GitHub·브라우저)는 기본으로 허용되고 모두 기록된다. 옵션 **네트워크 도구 차단**으로 끈다.
- 사용 통계는 이 PC의 `%LOCALAPPDATA%\Pomp\usage-metrics.json`에만 남고 어디로도 보내지 않는다.

자세한 내용은 [개요의 안전 모델](docs/overview.md#안전-모델)과 [개발 문서의 보안 주의](docs/development.md#보안-주의).

## 라이선스

**POMP**(이 저장소의 코드·문서·화면)는 **momopanda123**이 만들고 배포하는 소스 공개(source-available) 소프트웨어로,
**PolyForm Noncommercial License 1.0.0**을 따른다. 개인·비상업적 사용은 무료이며 상업적 사용은 허용하지 않는다.
전체 조건은 [`LICENSE.txt`](LICENSE.txt). Marketplace Publisher ID는 **momopanda123**이다.

POMP의 대화·에이전트 엔진 **omp**는 [oh-my-pi](https://github.com/can1357/oh-my-pi)의 **MIT 라이선스** 소스에
POMP의 [로컬 패치](engines/omp/pomp-v19.8.14.patch)를 적용해 빌드한다.
상위 코드의 MIT 권리와 `omp.exe` 안에 포함된 오픈 소스 구성 요소(MPL-2.0의 `axe-core`·`uluru`, 그리고 `bun build --compile`로
내장된 Bun 런타임(MIT) 및 정적 링크된 WebKit/JavaScriptCore(LGPL-2.0/2.1) 등)의 라이선스 권리는 POMP의 PolyForm 라이선스로
제한되거나 바뀌지 않는다. POMP가 작성한 패치는 이 저장소의 라이선스를 따르며, 사용자는 저장소의 패치·빌드 스크립트(`build/build-omp.ps1`)로
직접 빌드한 `omp.exe`를 POMP 옵션의 `omp` 경로 재정의로 교체 실행할 수 있다. 전체 제3자 고지와 출처 안내는
[`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt), [`engines/omp/NOTICE.txt`](engines/omp/NOTICE.txt), 그리고 VSIX 내부의
`omp/LICENSE.txt`·`omp/NOTICE.txt`·`omp/THIRD-PARTY-NOTICES.txt`·`WebUI/THIRD-PARTY-NOTICES.txt`에 들어 있다.

이 문서와 화면에 나오는 다른 회사의 제품·서비스 이름은 각 소유자의 상표다. POMP는 그 회사들과 관계가 없고, 그 이름은 연동·호환 대상을
가리키는 데만 쓴다.
