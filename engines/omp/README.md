# POMP의 omp 엔진

VSIX에는 [oh-my-pi](https://github.com/can1357/oh-my-pi) **v19.8.14** 소스(커밋 `b5d5c0788df0edc83b960a1765eae2158de9b53e`)에
[`pomp-v19.8.14.patch`](pomp-v19.8.14.patch)를 적용해 빌드한 Windows x64 `omp.exe`가 들어간다. 기존 POMP 패치는 새 Win32 창을 여는
`takeover` 클릭과, 다른 앱이 앞에 있을 때의 첫 `takeover`·`raise` 창 활성화를 고친다(Windows는 마지막 입력을 보낸 프로세스에만
포그라운드를 넘기므로, 활성화 직전 이동 거리 0인 마우스 입력 하나로 그 권한을 얻는다). 또 모델 공유용 auth gateway의 `/v1/models`
행마다 그 모델의 노력 단계(`reasoning_efforts`)를 넣는다. 공유 PC가 실행 중에 찾은 모델은 연결한 PC의 카탈로그에 없어서, 이 목록이
없으면 그 모델의 추론 단계를 고를 수 없다. 18.12.6 패치에 있던 Codex 하위 에이전트의 진행 중 메시지 처리는 상위가 고쳐서 뺐다(GPT
실시간 조정은 기본 꺼짐, 다음 도구 경계까지 기다림). 공식 릴리스 실행 파일을 대신 담으면 안 된다.
`engine.props`의 크기·SHA-256을 VSIX 빌드와 POMP 시작 시 모두 검증한다. MIT `LICENSE.upstream`과 함께, 태그에서 만든 고지
파일 `THIRD-PARTY-NOTICES.txt`(`omp --license`가 출력하는 내용: OMP 라이선스, CLI와 네이티브 애드온의 고지)도 별도 해시로
검증해 패키지에 넣는다. 18.13부터 릴리스에 고지 파일이 따로 없다. 정책은 `docs/architecture.md` §4 "엔진 버전" 참조.

깨끗한 작업 트리에서 `build/build-omp.ps1`을 실행하려면 Git, Bun 1.4.4+, Rust/Cargo(MSVC x64), Visual Studio C++
빌드 도구가 필요하다. 스크립트가 고정 커밋을 가져와 패치를 적용하고 네이티브 애드온과 실행 파일을 만든 뒤
`artifacts/engines/omp/19.8.14/`에 보관한다. `build/build.ps1`도 캐시가 없거나 해시가 다르면 이 스크립트를 실행한다.
버전을 올릴 때는 소스 커밋·패치·빌드 스크립트·`engine.props`의 크기/해시/출처를 함께 갱신하고 실제 동작을 검증한다.

18.21.0에서는 격리된 홈의 `--version`·`--smoke-test`와 내장 고지 일치를 확인했다. POMP 확장 명령 23개를 로드한
로컬 테스트 공급자 RPC 두 턴에서 `agent_end`·`prompt_result`·`session_settled`와 유휴 상태를 확인했다.
MCP 권한 우회 거부·오래된 편집 기준 보호·명령 취소 후 재사용·연결 종료 정리 검사 4개와 공유 모델 추론 단계 검사를 통과했다.
이 초기 엔진 검증에는 실계정 모델 요청이나 VS 설치·로그인을 사용하지 않았다. GPT-6.2 수정 후 실계정 검증은 아래에 별도로 기록한다.

기존 18.20.0 엔진 업데이트 검증에서는 상위 CI처럼 `HOME`·`USERPROFILE`·`LOCALAPPDATA`·`XDG_DATA_HOME`을 임시 폴더로 격리한
`omp --smoke-test`를 통과했다. POMP 확장을 로드한 격리 RPC에서도 `pomp-*` 명령 23개, 읽기·승인 후 bash 실행,
생각 수준 선택, 미지원 모델의 빠른 모드 거부, 네 상태의 계획 저장, `/context`의 지시 파일 행과 사용량 출력을 확인했다.
공유 모델 목록의 노력 단계와 실행 파일 내 고지도 확인했다. 계획·컨텍스트 호스트 검사 61개와 계획 UI 검사 3개를 통과했고,
실제 웹 화면에서 작업 추가·저장을 확인했다. 당시 VS 설치·로그인이나 실제 공급자 호출은 다시 시험하지 않았다.

POMP는 엔진이 광고하는 경우에만 쓰는 선택 기능(`pompControlVersion`, `pomp_terminal` 등)을 지원하지만,
이 패치는 해당 기능을 추가하지 않으므로 번들 엔진에서는 꺼져 있다.

## 19.8.14로 올릴 때

- [상위 변경 기록](https://github.com/can1357/oh-my-pi/compare/v19.8.10...v19.8.14)의 호환성 변경:
  - 모델이 글(텍스트)로 쓴 도구 호출과 편집은 기본으로 실행하지 않는다(19.8.12). 처음 한 번 실행 여부를 묻는 선택 요청이 오고, POMP는 다른 엔진 선택 요청처럼 채팅 카드로 보여 준다. 5분 안에 답하지 않으면 거절로 처리된다. 한 번의 편집 호출은 한 저장소 안의 파일만 바꿀 수 있다.
  - eval 도구 결과의 오류 필드가 `hasError`에서 `isError`로 바뀌었다(19.8.13). POMP는 이 필드를 읽지 않는다. `splitPathAndSel` 등의 가져오기 경로 변경도 POMP 확장과 무관하다.
  - 엔진 명령에 `/text-tools`·`/dose`·`/goal`·`/guided-goal`·`/loop`가 생겼다. POMP 명령 목록에는 나오지 않고, `/goal`은 계속 POMP의 목표 카드를 연다.
  - OpenAI API 키의 기본 모델이 GPT-6.1 Sol로 바뀌었다(19.8.14). POMP는 사용자가 고른 모델을 엔진에 넘긴다.
- 패치 이식: 67개 파일은 그대로 적용됐고, 상위가 같은 줄을 고친 4개 파일 5곳은 손으로 합쳤다.
  - Codex 요청: 계정이 제공하지 않는 서비스 등급을 뺀 다음, 상위가 새로 넣은 전송 내용 기록을 한다(기록이 실제로 보낸 요청과 같도록).
  - Responses 요청: 상위가 나눈 요청 직전 처리(`capturePendingLiveRoot`)를 유지하고 POMP 고정 추론 적용을 그 앞에 둔다.
  - 모델 카탈로그 지문: 상위의 새 계산 방식에 POMP의 GPT-6.3 Astra 보충 행을 포함한다. SDK 가져오기는 양쪽을 합쳤다.
- 19.8.10과 비교해 RPC 로그인 공급자 106개는 순서와 내용이 같다. 생성된 공급자 카탈로그는 버전 표기만 바뀌었고, 고지 파일 해시도 같다.
- 검증: 격리 프로필에서 `--version`(19.8.14)·`--smoke-test`를 통과했고 `--license` 출력이 고지 파일과 SHA-256이 같았다. 패치가 고친 상위 패키지 테스트(ai 826개, catalog 48개, coding-agent 모델 탐색 169개)를 통과했다. 모델 탐색 테스트는 실행마다 시간 제한에 걸리는 항목이 하나씩 바뀌어 나와, 단독 실행에서 모두 통과한 결과를 적었다. 컴퓨터 제어 테스트 중 Python 커널이 필요한 9개는 이 PC에 Python이 없어 실행하지 못했다. 로컬 모의 공급자로 실엔진 테스트 15개 파일을 실행해 12개가 통과했다. 새 엔진 명령을 반영한 `native-slash-commands.mjs`도 통과했다. 나머지 2개(`local-server-api.mjs`의 llama.cpp 추론 단계 기대값, `ultra-plan-quota.mjs`의 `hybrid-outage`)는 19.8.10 엔진에서도 같은 이유로 실패한다. 실계정 모델은 호출하지 않았다.

## 19.8.10으로 올릴 때

- [상위 변경 기록](https://github.com/can1357/oh-my-pi/compare/v19.8.8...v19.8.10): Claude Opus 5.6·Sonnet 5.6의 긴 추론 타임아웃과 도구 스키마 검증 실패 재시도를 개선했다.
- 로컬 패치의 다중 Ultra 작업자, Responses 지속 추론 요청과 정착 신호를 유지한다.

## 19.8.8로 올릴 때

- [상위 변경 기록](https://github.com/can1357/oh-my-pi/compare/v19.8.6...v19.8.8): Anthropic API 키·OAuth와 Stencil Cloud에서 Claude Opus 5.6·Sonnet 5.6을 지원한다. 두 모델은 추론을 끌 수 없다.
- 상위 RPC의 반복 실행·목표 이어가기와 정착 신호를 유지하면서 POMP의 추론 모드와 팀 요청을 이식했고, RPC 와이어와 SDK를 다시 생성했다.

## 19.8.6으로 올릴 때

- [상위 변경 기록](https://github.com/can1357/oh-my-pi/compare/v19.7.1...v19.8.6): Factory Droid 공급자가 제거됐고, 하위 에이전트의 추론 수준은 부모의 유효 수준을 넘지 않는다. POMP의 역할별 추론 설정과 Ultra의 명시적 추론 설정에도 엔진의 상한이 적용된다.
- 상위 Responses 캐시와 재시도 동작을 유지하면서 POMP 추론 옵션과 팀 요청의 승인 경로를 이식했다. RPC 와이어와 SDK를 새 태그의 스키마에서 다시 생성했다.
- 격리 프로필의 로그인 조회에서 `subq`가 추가되고 `factory-droid`가 빠졌다. `Stencil (invite only)`는 `Stencil`로 바뀌었다. API 키 항목은 68개이며, 직접 실행한 서버 5개와 다른 공급자에 인증을 저장하는 항목 5개는 변하지 않았다.

## 19.7.1로 올릴 때

- [상위 호환성 변경](https://github.com/can1357/oh-my-pi/releases/tag/v19.7.1): `/reload-plugins` 대신 `/reload keep`으로 스킬을 다시 읽는다. POMP가 자동으로 다시 읽을 때는 프롬프트 캐시를 초기화하지 않는다. `/refresh`는 `/reload` 별칭이다.
- `splitBtwInject`의 가져오기 경로도 바뀌었지만 POMP 확장은 그 함수에 의존하지 않는다. 갱신한 패치는 승인 요청을 해당 도구 호출과 연결하는 상위 RPC 필드를 유지한다.
- 새 엔진의 격리 프로필 `--version`·`--smoke-test`와 내장 고지 해시를 확인했다. Windows에서 스모크 테스트 종료 직후 임시 폴더가 잠겨 있으면 해제되기를 짧게 기다린다.
- `get_login_providers` 비교에서 로그인 ID 104개의 순서가 같았고 추가·삭제는 없었다. `SingularityAPI Reserved Lanes` 표시 이름만 `SingularityAPI Lanes`로 바뀌었다. 자격 증명을 저장하는 공급자 매핑은 같다.

## 19.7.0으로 올릴 때

- [상위 변경 기록](https://github.com/can1357/oh-my-pi/blob/v19.7.0/packages/coding-agent/CHANGELOG.md)의 호환성 변경 두 가지: `provider.appendOnlyContext` 설정은 사라지고 프롬프트와 도구 정의를 안정적으로 유지하는 동작이 기본이다. 편집은 `@@:open`으로 시작한다. `@@:begin`·`@@:end` 등 알 수 없는 머리글은 거부하며 마지막 `*** End Patch` 줄은 허용한다.
- 상위의 점진적 도구 추가를 지원하면서 Persistent의 기존 요청과 응답을 이어 쓴다. Responses WebSocket에서는 캐시용 입력 차이와 실제 전송한 요청 전체를 별도로 관찰한다.
- 화면 제어의 전경 전환 확인은 로컬 VS의 주 대화에만 전달한다. 별도의 로컬 확인이 필요한 화면 연속 캡처나 시스템 오디오 녹음에는 이 동의를 적용하지 않는다.
- 에이전트 역할과 Ultra 작업자에 Antigravity ACP 모델을 지정할 수 있다. POMP가 작업을 위임하고 공식 CLI가 독립적으로 실행한다. ACP는 omp의 로그인 공급자나 모델 공유용 API가 아니다.
- 19.6.1과 비교해 RPC 로그인 공급자 104개의 순서와 내용은 동일하다. API 키 67개·자체 호스팅 서버 5개·다른 공급자에 인증을 저장하는 항목 5개도 같다.

## 19.6.1로 올릴 때

- [상위 19.6.1](https://github.com/can1357/oh-my-pi/releases/tag/v19.6.1)·[19.6.0](https://github.com/can1357/oh-my-pi/releases/tag/v19.6.0) 릴리스와 [변경 기록](https://github.com/can1357/oh-my-pi/blob/v19.6.1/packages/coding-agent/CHANGELOG.md)에서 POMP 사용자에게 닿는 변경:
  - `/modelpreset switch`는 `modelRoles`를 고쳐 쓰지 않고 새 세션의 기본 프리셋(`modelPreset`)만 정한다(호환성 변경). POMP가 `--config` 오버레이로 넘기는 역할 모델이 프리셋보다 우선한다.
  - 상위에도 `/effort persistent`(`--thinking persistent`)가 생겨, 지원하는 Codex 모델의 추론 단계 목록에 `persistent`가 나올 수 있다. POMP의 Persistent 모드와는 별개라서 POMP 채팅의 추론 단계 목록에는 표시하지 않는다. Ultra 작업자 추론 단계는 계속 일반 단계만 받는다.
  - GPT-6.2 이후 OpenAI Responses 모델은 시스템 프롬프트를 최상위 `instructions` 대신 맨 앞 `developer` 입력으로 보낸다. `/fast`를 거부할 때의 문구는 `Fast is unavailable for <모델 ID>.`로 바뀌었고, `/ultrafast`는 Ultrafast가 없는 모델(GPT-6.3 Astra 등)에서 Fast로 대신한다.
  - `read` 도구의 `rev` 인자(대신 `git://show/<rev>:<path>`)와 `out://` 응답 채널(`out.enabled`)이 없어졌다. Google AI Ultra 사용량은 계정의 월 한도 하나와 모델별 비중으로 표시된다.
- 패치 이식: 기존 패치는 15개 파일에서 바로 적용되지 않았다. 상위 v19.5.1을 기준으로 3-way 병합한 뒤 충돌을 손으로 풀었다.
  - Codex 요청 변환은 상위의 `persistent`→`disabled` 매핑과 요약만 보내는 요청을 유지하고, POMP 모드가 실행 중일 때만 POMP가 정한 노력값을 보낸다. Codex 모델 목록은 상위의 `supportsPersistentThinking`·`persistentTurnBudget`에 POMP의 `pompModes`를 더해 읽는다.
  - 상위의 영상 읽기 도구 인자, `developer` 시스템 프롬프트 경로, 대화 요청 준비(`requestContext`)에 POMP의 Persistent 시계 도구·이어쓰기 접두사·캐시 예열 제한을 맞췄다.
  - Google AI Ultra 공유 월 한도는 상위가 같은 동작을 넣어 POMP 구현과 broker 테스트 변경을 뺐다. 인증 거부(401/403) 오류 전달, 취소 전달, `shared` 범위 표시만 남겼다.
  - RPC 와이어 생성 파일과 Python·Rust·Go SDK 와이어는 상위 `gen:rpc`로 다시 만들었다(직접 합친 내용과 같음).
- 19.5.1과 비교해 RPC 로그인 공급자 104개는 순서와 내용이 같다. 생성된 카탈로그의 API 키 항목 67개, 자체 호스팅 서버 5개, 다른 공급자에 인증을 저장하는 항목 5개도 변하지 않았다(버전 표기만 바뀜).
- 검증: 임시 `HOME`·`USERPROFILE`·`LOCALAPPDATA`·`APPDATA`·`XDG_*` 프로필에서 `--version`(19.6.1)·`--smoke-test`를 통과했고 `--license` 출력이 번들 고지와 바이트 단위로 일치했다. 패치가 고친 상위 패키지 테스트(ai·catalog·coding-agent 관련 파일)를 실행했고, Python 커널이 필요한 컴퓨터 제어 테스트 7개만 이 PC에 Python이 없어 실행하지 못했다. 로컬 모의 공급자로 실엔진 테스트 12개 파일(43개)을 실행했다. 동시 실행에서 시간 초과된 3개는 하나씩 실행해 통과했다. 시스템 프롬프트 위치와 `/fast` 거부 문구를 예전 값으로 기대하던 3개 파일은 새 위치·문구도 읽도록 고친 뒤 통과했다. 실계정·OAuth는 사용하지 않았다.

## 19.5.1로 올릴 때

- GPT-6.3 Astra(`openai-codex/gpt-6.3-astra`)는 로그인한 Codex 계정의 모델 목록에 있을 때 선택할 수 있다. 오프라인 카탈로그에 별도로 추가하지 않는다.
- Codex 구독은 계정이 광고한 Persistent·Ultra 기능을 사용한다. 공개 OpenAI Responses API 키의 `openai/gpt-6.3-astra`는 별도 모델이다. [Persistent reasoning](https://developers.openai.com/api/docs/guides/persistent-reasoning)의 24시간 서버 한도보다 짧은 제한을 POMP 옵션에서 정할 수 있다.
- Fast는 추론 모드가 아니라 서비스 등급이다. POMP는 마지막으로 전송한 등급과 서버가 반환한 등급을 따로 표시한다. Ultra의 자동 위임은 기존 역할과 도구 권한을 따른다.
- [상위 19.5.1](https://github.com/can1357/oh-my-pi/releases/tag/v19.5.1)의 CoralBricks Subscription은 종량제 CoralBricks와 다른 키를 쓴다. **API 키로 연결**에서 구독 키(`CORAL_SUBSCRIPTION_KEY`)를 등록한다.
- 상위가 추가한 일반 권한 요청 표시(`approval`)와 POMP의 컴퓨터 제어 승인 출처(`pompComputerApproval`)는 별개다. 일반 권한 요청을 컴퓨터 제어 승인으로 처리하지 않는다.

## 19.5.0으로 올릴 때

- [상위 19.5.0 릴리스](https://github.com/can1357/oh-my-pi/releases/tag/v19.5.0)에서 기본 편집 형식이 `sloppy`로 바뀌었다. POMP는 `@@:open`이 가리키는 각 파일에 기존 프로젝트 경로 정책과 편집기 보호를 적용한다.
- 19.4.11과 비교해 RPC 로그인 공급자 103개는 순서와 내용이 모두 같았다. 생성된 카탈로그의 API 키 항목 66개, 자체 호스팅 서버 5개, 다른 공급자에 인증을 저장하는 항목 5개도 변하지 않았다.
- 격리된 프로필에서 `--version`·`--smoke-test`를 통과했고 `--license` 출력이 번들 고지와 바이트 단위로 일치했다. 로컬 모델과의 RPC에서는 `@computer`·`@browser` 멘션만으로 POMP 권한이 부여되지 않음을 확인했다.
- Anthropic 구독 모델이 시간·출력 한도 또는 서버 일시정지에 도달하면 부분 답변을 반환한다. 이전 버전처럼 자동으로 계속하지 않는다.

## 19.4.11로 올릴 때

- 기존 패치를 새 태그에 그대로 적용했다. 19.4.10과 비교해 RPC 로그인 공급자 103개의 응답과 생성된 공급자 목록에는 변경이 없다.
- [상위 변경 기록](https://github.com/can1357/oh-my-pi/blob/v19.4.11/packages/coding-agent/CHANGELOG.md): 프로젝트의 `disabledExtensions`는 전역 목록에 더해진다. 새 단계 요약(`display.stepSummaries`)은 기본으로 꺼져 있다.
- 격리된 프로필에서 `--version`과 `--smoke-test`를 통과했고 `--license` 출력은 고지 파일과 SHA-256이 일치했다.

## 19.4.10으로 올릴 때

- 상위가 `xd://` 도구 장치를 없앴다(19.1). 드물게 쓰는 도구는 bash 안의 명령으로 실행되고, 그 명령이 승인을 요청하면 bash 호출이 즉시 백그라운드 작업으로 넘어간다. POMP는 엔진을 항상 `always-ask`로 실행하고 승인을 호스트가 답하므로, 오버레이에 `tools.commands: false`를 써서 모든 도구를 최상위 도구로 둔다. `ast_edit` 미리보기는 `resolve`·`reject` 도구로 적용하거나 취소한다. `resolve`·`reject`·`propose`·`report_issue`는 엔진이 스스로 켜고 끄므로 도구 목록에 표시하지 않는다.
- `ask` 도구는 RPC에서 질문을 하나씩 보내지 않고 HTML 양식 하나를 `form` 요청으로 보낸다. POMP는 양식을 채팅 카드로 그리고 `data` 또는 취소로 답한다. 답이 없으면 `ask` 호출이 끝나지 않으므로, POMP가 모르는 요청 방식에는 취소로 답한다.
- 이름 붙인 bash 서비스, PTY, 언어 서버, 공유 MCP 서버는 사용자당 하나인 daemon이 맡는다(19.0). POMP는 엔진마다 `OMP_DAEMON_DIR`을 따로 준다(`docs/architecture.md` "환경 변수").
- 네이티브 애드온 크레이트가 `crates/natives`로 옮겨졌고 파일은 `pi_natives.win32-x64.node` 하나다. Windows 호스트는 상위의 Cargo 경로로 빌드한다. `RUSTFLAGS`를 비워 상위가 배포에 쓰는 플래그(정적 CRT, x86-64-v2)를 그대로 쓴다.
- 패치를 옮기며 달라진 점은 세 가지다. 팀 대화 한도를 아직 시작하지 않은 에이전트에게 보내는 경로(`park`)에도 적용한다. 컴퓨터 승인 출처 표시를 새 승인 중개 경로(`ApprovalBroker`)에도 전달한다. 포그라운드 복원 판정에 상위의 `window::process_id`를 쓴다. 나머지 패치는 동작이 같다.
- 상위가 `google-antigravity`와 `google-gemini-cli` 공급자를 제거했다. Gemini CLI 로그인은 19.1에서, 그 전송 코드는 19.3에서 없어졌다. `antigravity-cli`는 남아 있고, RPC에서 인증 코드를 붙여 넣으려면 여전히 `paste-code` 패치가 필요하다. Google AI Ultra 요금제 로그인(`google-ai-ultra`)이 추가됐고, 로그인 목록에 Gemini API 키 항목(`google`)이 새로 나온다.
- 로그인 목록 103개 가운데 71개는 API 키만 붙여 넣는 항목이고, 그중 5개는 사용자가 직접 띄우는 서버다. RPC는 이 구분도, 다른 공급자에 저장하는 로그인 방식(`store-as`: 19.2의 1년 토큰 로그인 `anthropic-long-lived` 등 5개)도 알려 주지 않는다. `build/build-omp.ps1`이 엔진을 빌드할 때 컴파일된 규칙에서 `src/Pomp.Core/Features/OmpProviderCatalog.g.cs`를 다시 쓰고, 계정 탭은 이 파일로 **구독으로 연결** 타일(로그인 32개)과 **API 키로 연결** 공급자 목록(66개)을 나눈다. 엔진을 올릴 때는 이 파일의 diff와, 이전 엔진과 비교한 `get_login_providers` 목록을 함께 본다.
- Advisor 설정의 도구 이름 목록을 상위에 맞췄다(`ida` 제거, `gitlab` 추가).
- 격리된 프로필에서 19.4.10 실행 파일의 `--version`·`--smoke-test`·`--license`(고지 파일 해시와 일치)를 확인했다. 실제 엔진으로 도는 테스트 17개(수정 방안 카드의 모두 자동·항상 묻기, `ask` 양식 왕복, 팀 대화, Live 편집, 확장 컨텍스트, 인라인 동시성)를 통과했다. VS 2026에서는 실계정 모델로 대화, 방안 카드의 직접 입력과 편집 승인·적용, `ask` 양식 응답, 계정 목록을 확인했고, 엔진과 daemon이 번들 실행 파일로 실행되며 daemon이 엔진 전용 폴더를 쓰는 것을 확인했다. 화면 입력 제어와 Antigravity CLI·Google AI Ultra 로그인은 실행하지 않았다.
- [상위 19.4.10 릴리스](https://github.com/can1357/oh-my-pi/releases/tag/v19.4.10)와 [변경 기록](https://github.com/can1357/oh-my-pi/blob/v19.4.10/packages/coding-agent/CHANGELOG.md)에 전체 변경 사항이 있다. 19.0·19.1의 호환성 변경은 [v19.1.1 변경 기록](https://github.com/can1357/oh-my-pi/blob/v19.1.1/packages/coding-agent/CHANGELOG.md)에 있다.

## 18.22.2로 올릴 때

- GPT-6.2 Astra·Sol 지원과 Codex 클라이언트 버전 갱신이 상위에 포함되어 별도 백포트 패치를 제거했다. 기본·오프라인 Codex 버전은 `0.169.0`이며 상위 구현이 실행 중 최신 버전을 조회한다.
- 바이너리 분석은 `ida`·`ghidra` 대신 `dsm` 네임스페이스를 쓴다. MCP의 이전 `ida.enabled=false` 설정은 `disassembler.backend=none`으로 바꿨다. 실행 파일 메타데이터만 읽고 분석 백엔드 실행·자동 다운로드는 허용하지 않는다.
- 상위 RPC의 로그인 위험 확인 전달과 사용량 초과 후 `agent_end` 지연 수정이 포함된다. POMP의 RPC 계약은 유지한다.
- 네이티브 컴퓨터 기능이 승인 모드 때문에 여는 RPC 선택창(`action`)과 기본 포그라운드 제어 확인창(`foreground`)에만 `pompComputerApproval` 출처를 보낸다. 확장이나 모델이 만든 질문 문구로는 이 표시를 붙일 수 없다. 명시적 확인 정책과 제한 폴더의 승인 요청에는 표시를 보내지 않으며 선택지·거부·취소 절차도 바꾸지 않는다.
- `antigravity-cli` 공급자의 카탈로그에 `paste-code`를 선언한다. RPC는 로그인 경고에 사용자가 동의한 뒤 `open_url`과 코드 입력 요청을 보낸다. 패치를 적용한 빌드는 카탈로그를 재생성한다. 다른 공급자의 비밀 입력 정책은 바꾸지 않는다.
- POMP 팀 과제에는 파일 쓰기와 별개인 `team_message(to, message)` 도구를 제공한다. 발신자는 엔진이 정하고, 수신자는 같은 부모 아래에 있는 팀원이어야 한다. 읽기 전용 검토·탐색 역할도 네이티브 IRC로 직접 답할 수 있다.
- `/pomp-team`의 호출 대상은 조율 모델의 응답이 아니라 검증된 팀 명단에서 정한다. POMP 메인 세션만 이 경로를 쓰며, 팀원 호출·메시지 전송에는 일반 도구의 승인·취소 절차가 적용된다. 구성원의 응답은 각 구성원의 모델이 생성한다.
- 팀원끼리 보내는 메시지는 같은 엔진의 중앙 IRC 버스에서 한도를 공유한다. `team_message` 대신 `write agent://…`를 쓰거나, 구성원을 깨우거나, 여러 작업 스레드에서 동시에 보내도 한도를 우회하지 않는다. 각 팀원의 작업 결과를 반환하는 경로는 별개다.
- 격리된 프로필에서 18.22.2 실행 파일의 `--version`·`--smoke-test`·`--license`를 검증했다. 로컬 공급자와 연결한 RPC v2에서 POMP 명령 24개가 등록됐고, 두 턴 모두 확장 오류 없이 응답한 뒤 유휴 상태로 돌아왔다. 실계정 모델은 호출하지 않았다.
- [상위 18.22.2 릴리스](https://github.com/can1357/oh-my-pi/releases/tag/v18.22.2)와 [변경 기록](https://github.com/can1357/oh-my-pi/blob/v18.22.2/packages/coding-agent/CHANGELOG.md)에 전체 변경 사항이 있다.

## POMP 0.6.3의 GPT-6.2 지원

- 당시 검증된 18.21.0을 유지하고 상위 [커밋 `2dedb850`](https://github.com/can1357/oh-my-pi/commit/2dedb850ac86e73aadc385e5b9cf08eac096e475)의 GPT-6.2 Astra·Sol 지원을 백포트했다. 당시에는 18.22.0의 별도 기능 변경을 포함하지 않았다. 현재 18.22.2 빌드는 상위 지원을 직접 사용한다.
- 초기 백포트에서 누락된 선행 [커밋 `f54745ac`](https://github.com/can1357/oh-my-pi/commit/f54745ac235b89ce2775616a7f44275bbdf7b300)의 Codex 클라이언트 버전 갱신도 반영했다. 기존 `0.159.0`은 두 모델의 서버 최소 버전 `0.166.0`보다 낮아 모델 목록에서 제외됐다. 공통 `CODEX_CLIENT_VERSION`을 `0.169.0`으로 고정해 모델 조회·응답 요청·캐시 키가 함께 갱신되며, 기존 캐시를 수동 삭제하거나 다른 모델로 대체하지 않는다.
- OpenAI API 카탈로그에 `gpt-6.2-astra`·`gpt-6.2-sol` 두 행만 추가했다. 다른 모델 행은 보존하며, 컨텍스트 1,050,000·최대 출력 128,000 토큰과 272,000 입력 토큰 초과 가격 구간을 반영한다.
- Codex는 서버가 실제 제공한 모델과 `-wm` 경로에 가격·유료 플랜 자격·Fast 2배/Ultrafast 6배 사용량 배율을 적용한다. 일반 컨텍스트는 그대로 두고 확장 컨텍스트의 최대값을 922,000으로 보완하며, 서버가 더 큰 최대값을 제공하면 그 값을 유지한다.
- API Ultrafast 3배는 상위 커밋의 2027-02-28까지 설정이다. 2027-03-01 이후 6배 변경은 추가 엔진 업데이트가 필요하다. 실제 사용 가능 모델·한도·청구는 공급자와 계정 정책을 따른다.
- 당시 KDL 호환 규칙과 컴파일 결과를 함께 백포트하고 실행 파일의 크기·해시를 다시 고정했다. 이 별도 패치는 18.22.2 업데이트에서 제거했다.
- 검증: 최소 클라이언트 버전으로 모델 제공을 제한하는 서버의 회귀 사례를 포함해 Codex 테스트 25개(96개 검증)가 통과했다. 초기 백포트의 별도 스모크로 가격 경계·서비스 티어 하향 응답·유료 플랜 규칙·922,000 최대값과 더 큰 서버 한도의 우선순위를 확인했다.
- 초기 백포트 검증에서는 당시 실행 파일의 `--version`·`--smoke-test`·`--license`와 POMP 명령 23개의 등록을 확인했다. 격리 프로필·로컬 모의 Responses API로 Astra 모델 선택, 확장 컨텍스트 1,050,000, high 추론, Fast priority 요청, 스트리밍 응답과 RPC settled 상태를 검증했다. 이 단계에는 실계정 요청을 포함하지 않았다.
- 클라이언트 버전 수정 후 재빌드한 실행 파일에서 실제 Codex 계정의 모델 목록에 두 모델이 표시됨을 확인했다. `openai-codex/gpt-6.2-astra`와 `openai-codex/gpt-6.2-sol`을 각각 지정한 최소 프롬프트가 모두 `OK`를 반환하고 정상 종료했다. 도구·확장·컨텍스트 파일·세션 저장을 끈 검증이며, VS 설치·재로그인은 수행하지 않았다.

## 18.21.0으로 올릴 때

- 상위 `AgentSession` SDK는 실행 종료와 백그라운드 대기를 구분하도록 수명 주기 API를 바꿨다. RPC와 확장 스트림은 기존 루프별 `agent_end`를 유지한다. POMP가 읽는 RPC `hasPendingAsyncWork`·`isSettled`도 유지되므로 SDK API를 직접 호출하는 것으로 바꾸지 않는다.
- 알려지지 않은 커스텀·검색 모델의 추론 지원은 첫 요청 시 별도 탐색 요청으로 확인하고 결과를 기억한다. 따라서 사용자 대화 턴 수보다 공급자 요청 수가 많을 수 있다.
- 파일 변경 이력 기록과 셸 URL 쓰기 처리의 상위 변경에 맞춰 로컬 패치를 재적용했다. 편집 취소는 파일 스냅샷을 읽은 뒤 실제 변경 직전에 확인하며, 격리 셸에서는 내부 URL 파일시스템을 연결하지 않는다.
- [상위 18.21.0 릴리스](https://github.com/can1357/oh-my-pi/releases/tag/v18.21.0)에 전체 변경 사항이 있다.

## 18.20.0으로 올릴 때

- 작업 계획은 `pending`, `in_progress`, `completed`, `abandoned` 네 상태만 쓴다. 상위 엔진이 없앤 `blocked` 상태와 차단 사유 편집은 POMP에서도 제거했다. 기존 차단 작업은 엔진이 대화에서 복원할 때 대기 상태로 바꾼다.
- 사용자 `secrets.yml`의 정규식은 이제 Rust `regex` 문법이다. 전후방 탐색·역참조는 지원하지 않으며, 잘못된 규칙은 시작을 중단한다. 예를 들어 `(?<=password=)\S+`는 `password=(?P<secret>\S+)`로 바꾼다.
- 이전 대화의 `$$NAME_HASH:CASE$$` 비밀값 자리표시는 새 엔진에서 그대로인 문자열이다. 비밀값 치환이 필요한 작업은 새 대화에서 시작한다.
- 자세한 변경 사항은 [상위 18.20.0 변경 기록](https://github.com/can1357/oh-my-pi/blob/v18.20.0/packages/coding-agent/CHANGELOG.md)을 참고한다.
