# POMP 아키텍처 보완 문서 (설계 문서 v0.9 → 구현 기준)

이 문서는 원본 설계를 구현 기준으로 구체화한다.
기준은 **실제 omp(oh-my-pi) RPC 프로토콜**과 **추가 요구사항(VS 2019 이상 지원)** 이다.

- 구성: 4계층(VS 호스트 · POMP Core · omp 엔진 · 채팅 화면), 컴포넌트, 데이터 흐름.
- 원본과 충돌하면 이 문서가 우선한다.
- 새 기능은 이 문서를 먼저 갱신한 뒤 구현한다.

## 1. 대상 IDE — VS 2017 15.9 이상 (원본의 "VS 2022 17.8+"를 대체)

| 대상 | 프로세스 | VSIX 프로젝트 | VS SDK | VSSDK BuildTools | InstallationTarget |
|---|---|---|---|---|---|
| VS 2017 15.9 | x86 | `src/Pomp.Vsix.VS2017` | `Microsoft.VisualStudio.SDK` 15.9.3 (Roslyn 2.10.0, NuGet 4.9.6) | 16.11.71 | `[15.9,16.0)` |
| VS 2019 16.10+ | x86 | `src/Pomp.Vsix.VS2019` | `Microsoft.VisualStudio.SDK` 16.10.31321.278 | 16.11.71 | `[16.10,17.0)` |
| VS 2022 (17.x) · VS 2026 (18.x) | amd64 | `src/Pomp.Vsix.VS2022` | `Microsoft.VisualStudio.SDK` 17.0.32112.339 | 17.14.2142 | `[17.0,)` amd64 |

### 공유 소스와 컴파일

- VS 관련 코드는 `src/Pomp.VisualStudio/`에 둔다. 프로젝트 파일 없는 공유 소스 폴더이고, 세 VSIX 프로젝트가 링크 컴파일한다.
- 조건부 컴파일 기호는 `VS2017` / `VS2019` / `VS2022`이다.
- 세 VSIX는 같은 소스를 각자의 최소 SDK로 컴파일한다. 상위 버전 API를 쓰면 하위 VS에서 로드가 실패한다.
- C# 언어 버전은 `Directory.Build.props`에서 `12.0`으로 고정한다. 설치된 SDK를 따라 조용히 올라가지 않게 하기 위해서다.
- 터미널 API(17.5+)는 v1 범위 밖이다. 원본의 위험 대응과 같고, Output/ErrorList 중심으로 간다.

### `#if VS2017` 분기

| 분기 | 이유와 처리 |
|---|---|
| 메인 스레드 전환 | `Microsoft.VisualStudio.Threading` 15.8에 `SwitchToMainThreadAsync(alwaysYield:)`가 없다. 대신 `Task.Yield()` 뒤 전환한다(세 곳). |
| 기본 CodeLens 캡션 제외 | VS 2017의 CodeLens API(15.8)에는 사용자 지정 상세 표시가 없다(`CodeLensDetailsDescriptor.CustomData`, `IViewElementFactory` 변환). VS2017 VSIX는 CodeLens 공급자를 싣지 않는다(`Editor/CodeLensCaptionFeature.cs` 제외). 옵션 **캡션에 기본 CodeLens 사용**도 숨긴다. POMP 자체 코드 캡션은 그대로다. |

VS 2017에서의 실행 검증은 아직 하지 않았다. 이 개발 환경에 VS 2017이 없다.

### 패키지 Identity

- 세 VSIX는 서로 다른 Identity를 쓴다: `Pomp.VSIX.VS2017`, `Pomp.VSIX.VS2019`, `Pomp.VSIX.VS2022`.
- 표시 이름도 다르다(`POMP (VS2019)` 등). Marketplace 목록도 분리된다.
- 64비트 패키지 하나(`Pomp.VSIX.VS2022`, 표시 이름 `POMP (VS2022)`)가 VS 2022와 VS 2026을 함께 커버한다.
- VS 2026은 17.x API로 동작하고 설치 범위의 상한을 무시한다. 그래서 `[17.0,)` 하나로 양쪽에 설치된다(Microsoft 호환성 모델).
- 사용자는 자기 VS 버전의 패키지를 설치한다.

## 2. 솔루션 구성

```
Pomp.sln
src/Pomp.Contracts/      netstandard2.0  계약: omp 와이어 모델, 브릿지/툴/권한/어댑터 인터페이스, UI 프로토콜
src/Pomp.Core/           netstandard2.0  VS 비의존 구현: OmpProcessBridge, NDJSON/v2 청크, 툴 레지스트리·디스패치,
                                          권한 게이트, 세션 컨트롤러(UI↔omp 변환)
src/Pomp.Tools/          netstandard2.0  호스트 툴 구현, 경로 검사, 버퍼 스냅샷 저장소
src/Pomp.CodeLens.Contracts/ netstandard2.0  CodeLens 위치 DTO (소스 본문/모델 실행 없음)
src/Pomp.CodeLens.Provider/  netstandard2.0  CodeLens 서비스용 OOP 공급자 (VS 2019 이상)
src/Pomp.VisualStudio/   (공유 소스)      AsyncPackage, 명령, ToolWindow(WebView2), 테마 브릿지, 옵션, 어댑터 구현
src/Pomp.Vsix.VS2017/    net472          VS 2017 15.9 VSIX (x86, 15.9 SDK, CodeLens 공급자 없음)
src/Pomp.Vsix.VS2019/    net472          VS 2019 VSIX (x86)
src/Pomp.Vsix.VS2022/    net472          VS 2022·2026 VSIX (x64, 설치 범위 [17.0,))
src/Pomp.WebUI/          Vite+React+TS   채팅 UI (오프라인 번들 → VSIX `WebUI/`)
src/Pomp.OmpExtension/   TypeScript      omp 측 확장: pomp-context Extension, pre-edit Hook, vs-project Skill
build/build.ps1                          WebUI 빌드 → 세 VSIX MSBuild → artifacts/
docs/                                    이 문서, ui-protocol.md
```

### 의존과 조립

- 의존 방향: `Pomp.VisualStudio → Pomp.Core → Pomp.Contracts`, `Pomp.VisualStudio → Pomp.Tools → Pomp.Contracts`.
- 호스트 composition은 `PompConversationHost`를 만들고, 열린 탭마다 `PompSession`과 `HostToolCatalog.CreateDefault`의 **제공 가능한 19개 툴** 레지스트리를 따로 만든다.
- `remove_project_file`은 영구 제외다. 파일 삭제는 omp의 승인 게이트가 있는 `delete` 툴을 따른다(§5, §6).
- JSON은 `Newtonsoft.Json`을 쓴다. VS가 제공하는 어셈블리를 쓰고, VS 2019용 VSIX만 폴백 사본을 포함한다.

### 재시작 책임

- 솔루션 변경에 따른 재시작은 Core가 담당한다.
- 옵션 변경에 따른 재시작은 VS 호스트가 담당한다.
- 옵션 적용은 **실행에 영향을 주는 값**이 바뀐 경우에만 omp를 재시작한다. 750 ms 디바운스가 걸린다.
- 실행에 영향을 주는 값: omp 경로, 승인 모드, 모델, thinking, 추가 인수, 확장 로드 두 가지. **제안** 스위치는 실행 중 반영된다.

### 런타임 배치

`%LOCALAPPDATA%\Pomp\` 아래:

| 경로 | 내용 |
|---|---|
| `omp\pomp-overlay-<엔진 키>.yml` | omp `--config` 오버레이 (제공 툴의 `tools.approval.<name>: allow`). 대화 탭마다 엔진이 따로 있으므로 엔진별 파일이다. |
| `state\<VS 프로세스 id>\vs-state.json` | VS 상태(열린 문서·dirty). omp 측 확장이 읽는다. 종료된 VS의 폴더는 다음 시작 때 정리한다. |
| `workspace\` | 솔루션/폴더가 열려 있지 않을 때 omp의 작업 폴더. 사용자 프로필 전체를 작업 루트로 쓰지 않기 위함이다. |
| `logs\pomp-vs.log` (+ `pomp-vs.1.log`) | 호스트 로그. 출력 창 "Pomp" 창과 같고, 경고 이상은 ActivityLog에도 남는다. |
| `WebView2\VS<주 버전>\` | WebView2 사용자 데이터 폴더. VS 주 버전별로 분리한다. |

`<작업 영역>\.pomp\` 아래:

| 경로 | 내용 |
|---|---|
| `agents\`, `teams\`, `rules\`, `skills\`, `hooks\`, `permissions.json` | 이 프로젝트 범위로 만든 에이전트·팀·규칙·스킬·훅·권한 정책. 저장소로 팀과 공유할 수 있다. |
| `local\` | 이 프로젝트에 대한 POMP 자체 데이터. 자체 `.gitignore`(`*`)로 커밋에서 빠진다. |

`local\`에 들어가는 것:

- 대화(`sessions\`, omp `--session-dir`), 최근 대화, 지식 선택
- 백그라운드 에이전트, 에이전트 실행 기록, 자동화 규칙, 케이스 의견
- 격리 작업 트리(`wt\`), 엔진용 에이전트 사본(`engine-plugin\`)
- 이 데이터가 속한 작업 영역(`workspace.json`)

### `.pomp` 초기화와 이전

- 프로젝트의 `.pomp` 폴더를 지우면 그 프로젝트의 POMP 내용이 초기화된다.
- 이전 버전은 프로젝트 데이터를 `%LOCALAPPDATA%\Pomp\<기능>\<해시>`, `~\.omp\agent\sessions\<작업 폴더>`, `<작업 영역>\.omp\agents`에 두었다.
- 이 데이터는 처음 쓸 때 `.pomp`로 **옮긴다**. 복사하지 않으므로 지운 뒤 되살아나지 않는다.
- `omp`와 공유하는 대화 폴더에서는 POMP의 최근 대화에 경로와 세션 ID가 일치하는 대화와 그 첨부 폴더만 옮긴다. 사용 중인 대화는 닫은 뒤 다시 확인한다. 같은 작업 폴더에서 실행한 다른 CLI의 대화는 건드리지 않는다.
- 작업 영역 신뢰(`workspace-trust.json`)와 항상 허용한 도구 승인은 프로젝트 밖에 남는다. 저장소가 이것을 미리 담아 배포할 수 없게 하기 위해서다.

### 다른 경로에서 온 `.pomp` (`WorkspaceOrigin`)

엔진을 시작할 때 기록된 작업 영역과 지금 작업 영역을 비교한다.
기록은 `local\workspace.json`이고, 없으면 최근 대화 목록 등에 기록된 작업 영역을 쓴다.
다르면 프로젝트 폴더를 옮겼거나, 이름을 바꿨거나, 복사한 것이다. 어느 경우든 대화와 기록을 그대로 가져오고 채팅에 한 줄 알림이 나온다.

- 이전 경로로 기록된 값을 새 경로로 고친다. 최근 대화, 요약 캐시, 실행 기록 같은 POMP 저장소가 대상이다.
- omp 대화 파일(`sessions\` 아래 `*.jsonl`, 하위 에이전트 대화 포함)은 머리 줄의 `cwd`와 경로만 고친다. 나머지 내용은 바이트 그대로 둔다.
  omp는 기록된 `cwd` 폴더가 있으면 그 폴더에서 대화를 이어 가므로, 고치지 않으면 복사본의 대화가 원래 프로젝트에서 돈다.
- 이전 경로는 `workspace.json`의 `previousRoots`에 남는다. 대화 삭제 때의 작업 영역 확인에 쓰인다.
- 원래 저장소를 가리키는 격리 작업 트리(`wt\`)는 휴지통으로 옮긴다. 옮기지 못하면 그 폴더에 모아 두고 채팅에 알린다.

### 패키지 로드와 도구 창

- 패키지는 백그라운드 로드를 허용하지만 자동 로드(`ProvideAutoLoad`)는 없다. 도구 창·명령·옵션을 처음 쓸 때 로드된다.
- 도구 창은 WebView2 초기화와 채팅 페이지 탐색이 성공한 **뒤에** omp를 시작한다.
- 예외는 메신저 원격 제어다. 작은 로더 패키지(`PompRemoteLoaderPackage`)가 솔루션이 열릴 때 백그라운드로 자동 로드된다. UI 스레드 밖에서 `<데이터>\remote-channels\connectors.json`에 켜진 연결이 있는지만 본다.
  - 켜진 연결이 없으면 아무것도 하지 않는다.
  - 있으면 `SPompServices` 서비스를 비동기로 요청해 `PompPackage`를 백그라운드로 로드한다(`PompPackage`가 이 서비스를 `promote`로 전역 등록한다). 그러면 채팅 창을 열지 않아도 호스트와 omp가 시작돼 메신저가 연결된다.
  - 다른 이유로 패키지가 로드될 때도 같은 확인을 한다. 나중에 채팅 창을 열면 페이지가 이미 있는 호스트에 붙고, `ui/ready`가 상태를 다시 보낸다.
- WebView2 런타임이 없거나 `111.0.1661.41`보다 오래되면 안내 패널을 띄우고 omp를 시작하지 않는다. 패널에는 다운로드 링크·재시도·로그 보기가 있다.
- 도구 창을 닫아도 omp 세션은 유지된다(창 숨김).
- `ui/ready`마다 호스트가 대화 로그를 재생한다. 최대 3 MiB/3000개이고, 넘친 앞부분은 압축해 보관했다가(대화당 32 MiB) 위로 스크롤하면 `chat/loadOlder`로 돌려준다.
- 새 세션을 완료하면 재생 로그를 비운다.

### 슬래시 명령과 세션 목록

- 슬래시 명령 목록은 엔진 연결별로 정규화해 `commands/state`로 전달한다. 페이지 준비 때 다시 보낸다.
- 세션 목록은 두 출처를 합쳐 캐시한다: POMP가 기억한 참조, 현재 세션 폴더의 JSONL 파일 전부.
- JSONL은 개수 제한이 없고 파일당 앞 64 KiB만 읽는다. 파일 읽기는 채팅 명령 큐 밖에서 처리한다.
- 페이지에는 경로 대신 불투명 핸들만 준다. 전환·미리보기 때 직접 경로와 재분석 지점 여부를 다시 확인한다.
- 미리보기는 엔진 없이도 된다. 최대 1 MiB·20개 텍스트 메시지만 읽는다.
- 연결이 끝나도 같은 작업 공간의 폴더는 유지한다. 작업 공간이 바뀌면 버린다.
- 이름 변경·압축 후에는 세션 정보를 다시 조회한다.

## 3. 원본 RPC 메시지 ↔ 실제 omp RPC (`omp --mode rpc`, NDJSON over stdio)

omp 정식 명세: <https://github.com/can1357/oh-my-pi/blob/main/docs/rpc.md>

| 원본 설계 메시지 | omp 실제 프레임 | 비고 |
|---|---|---|
| handshake | `ready`(stdout) → `negotiate_protocol` v2 → `set_host_tools` → `get_state` | 브릿지가 수행한다. v2는 대형 프레임을 `rpc_chunk`로 분할한다. |
| prompt | `{type:"prompt", id, message}` → `response` 즉시 ack → `prompt_result` | 에디터 컨텍스트 요약(addAdditionalContext)은 호스트가 message 앞에 넣는다. `streamingBehavior`(steer/followUp)는 보내지 않는다. 아래 "한 번에 한 메시지" 참고. |
| steer | `{type:"steer", id, message}` → `response` | 사용자가 명시적으로 고른 조향(`/steer`, 대기열의 지금 보내기)만 보낸다. 턴을 만들지 않는다. 아래 "조향" 참고. |
| btw | `btw {question, recordId?}` → `response {record}`, `btw_record`, `btw_delta`, `btw_cancel` | 곁질문 패널. 대화 기록 밖, 도구 없음. 아래 "곁질문" 참고. |
| tool_call | `host_tool_call {id, toolCallId, toolName, arguments}` | `set_host_tools`로 등록한 호스트 툴만 |
| tool_result | `host_tool_result {id, result:{content:[{type:"text",text}]}, isError?}`, 진행 중에는 `host_tool_update` | |
| permission_request | 아래 "승인 프롬프트 두 경로" | |
| permission_result | omp 내장 툴: `extension_ui_response {id, value:"Approve"\|"Deny"}` | 가운데 세션 승인 항목은 고르지 않는다. 고르면 omp가 그 대상의 이후 호출을 호스트 게이트 없이 실행한다. |
| status_update | `agent_start/end`, `message_update`(delta), `tool_execution_*`, `get_state.contextUsage` | UI에는 `session/info`, `chat/*`로 변환한다. |
| error | `response{success:false}`, `prompt_result{status:"error"}`, `extension_error` | |
| cancel | `abort` | 진행 중인 호스트 툴에는 `host_tool_cancel`로 역통지한다. |

승인 프롬프트 두 경로:

1. 호스트 툴: 호스트 `PermissionGate`가 실행 전에 직접 판단한다. omp 승인 오버레이에서는 `allow`로 둔다.
2. omp 내장 툴: `extension_ui_request {method:"select", title:"Allow tool: <name>\n(설명)", options:["Approve","Deny"]}`가 온다.
   승인 모드가 띄운 프롬프트는 omp 18.11.3부터 `options:["Approve","Approve <대상> for this session","Deny"]`이다.

### 턴과 중지

- 턴 완료 판정은 같은 id의 `prompt_result`이다. 세션 완전 종료는 `session_settled`이다.
- **한 번에 한 메인 메시지**: 메인·역할·팀 대상의 `chat/send`는 턴이 열려 있거나 omp가 스트리밍 중이면 호스트 명령 대기열에 넣는다.
  페이지는 `chat/turnStarted` 대신 `chat/queued`를 받는다. 대기열 규칙은 §8.8 "명령 대기열"에 있다.
  omp는 대기열의 후속 메시지(followUp)를 `abort` 뒤에도 유지한다. omp 안에 줄을 세우면 중지가 무력해진다.
  실행 중인 기존 구성원에게 보내는 `agentInstance`는 `steer_subagent`로 직접 전달하며 메인 턴을 열지 않는다. 명시적 조향도 예외다(아래 "조향" 참고).
- **중지** 순서:
  1. 중지 요청을 대기열에 넣을 때부터 새 파일 변경을 거부하고 실행 중인 도구의 대상 파일을 잠그기 시작한다(아래 "중지와 파일 변경").
  2. 응답 대기/컨텍스트 수집과 아직 제출되지 않은 메시지를 취소한다.
  3. 파일 잠금을 마친 뒤 omp가 기다리는 승인 프롬프트를 거부로 풀어 준다.
  4. `abort`를 보낸다. 이번 실행에 조향을 보냈으면 `abort_and_restore_queue`를 보낸다.
     `abort`는 omp가 아직 들고 있는 조향을 새 실행으로 돌리기 때문이다. 이렇게 거둬들인 조향은 보내지 않고 안내를 남긴다. 거둬들인 개수만큼 이번 실행의 가장 최근 조향 말풍선을 `chat/steerWithdrawn`으로 `전달 안 됨` 표시로 바꾼다(omp는 조향을 순서대로 전달한다).
- 이미 쓰기 시작한 NDJSON 프레임은 완성한 다음 중지한다. 파이프의 메시지 경계를 지키기 위해서다.
- 중지 요청이 실패하거나 시간 안에 응답이 오지 않으면 조향 기록을 유지한다. 다시 중지할 때도 `abort_and_restore_queue`로 대기 중인 조향을 회수한다.
- omp가 턴의 종료를 보고하지 않으면 호스트가 엔진 상태를 조회한다. 기본 5초마다 확인하되, 엔진이 종료 상태(`isSettled`)를 보고한 뒤에만 해당 턴을 `aborted`로 닫는다.
- omp가 아직 작업 중이면 턴을 연 채 다시 확인한다. 느린 중단이나 omp가 스스로 깨어난 백그라운드 작업이 이 경우다.
- `prompt` 응답(ack) 대기는 30초다. 시간 초과는 `timeout` 오류로 끝내되 omp가 이미 실행 중일 수 있음을 알린다(재시도 불가 표시).
- **omp 세대 고정**: 메시지는 보낼 때의 omp 프로세스에 묶인다.
  컨텍스트를 모으는 사이 omp가 종료·재시작되면 그 메시지는 새 프로세스로 보내지 않는다. UI에는 이미 턴 종료가 보고되어 있다.
- 턴 종료는 항상 그 턴의 시작(`chat/turnStarted`) 뒤에 게시된다.

#### 중지와 파일 변경

- omp는 도구를 시작하기 전과 파일 사이에서만 중지를 확인한다. 파일을 읽은 뒤 쓰거나 지우기 직전에는 확인하지 않고, 언어 서버가 서식을 맞추는 동안 중지하면 그 뒤에도 쓴다.
- `stop-guard.ts`가 파일 도구(`edit`, `write`, `apply_patch`, `lsp`, `ast_edit`를 적용하는 `resolve`)를 시작하기 전에 대상 파일을 숨은 확인 `pomp-write-hold`로 알리고, 도구가 끝나면 `pomp-write-done:`으로 알린다. 하위 에이전트의 도구도 알린다.
- 중지하면 호스트(`EngineWriteHolds`)가 대상 파일을 쓰기·삭제 공유 없이 연다. 아직 없는 파일은 그 이름(없는 폴더라면 첫 폴더 이름)을 닫을 때 지워지는 빈 파일로 차지한다. 그 뒤의 쓰기·삭제·생성은 Windows가 거부하므로 파일은 원래 내용 그대로 남는다.
- 중지하는 동안 새로 시작하려는 파일 도구는 거부한다. 호스트가 파일 보호 요청을 확인하지 못하거나 10초 안에 답하지 않으면 파일을 변경하지 않는다. 중지 명령에 대한 응답만으로는 잠금을 풀지 않는다. 중지가 거절돼도 해당 작업이 끝나거나 엔진 연결이 종료될 때까지 보호한다.
- `task`가 작업 ID를 돌려준 뒤에 시작하는 하위 에이전트도 자신을 시작한 응답에 속한다. 그 응답을 중지하면 하위 에이전트의 파일도 보호하고, 뒤늦게 도착한 허용 응답도 무시한다.
- 응답이 정상 종료된 뒤 계속 실행 중인 구성원은 독립적으로 작업한다. 진행 중인 파일 도구는 `pomp-write-detach:`로 알려 다음 응답의 중지 대상에서 뺀다. 구성원 하나를 멈출 때(§8.12)는 그 구성원의 파일만 잠근다.
- 이미 쓰기 시작한 파일은 막지 않는다. 승인을 기다리는 호출일 수 있으므로 작업 영역 밖의 네트워크 경로는 잠그지 않는다.
- 셸 명령과 MCP 도구가 바꾸는 파일은 대상을 알 수 없어 포함하지 않는다. omp가 중지할 때 명령을 끝낸다.

### 조향

- 조향은 지금 작업 중인 에이전트에게 바로 전하는 메시지다. omp `steer`로 보내고, omp가 다음 단계에서 전달한다(인터럽트 모드 `immediate`).
- 입구는 둘이다: `/steer <글>`(`/stear <글>`과 입력창의 `Ctrl+Enter`도 같은 페이지 동작, `chat/steer`)과 대기열 항목의 지금 보내기(`chat/queue` `steer`). 대기열에 명령 접두어가 남아 있어도 조향 가능 여부를 판정하고, 전달 직전에 접두어를 제거한다.
- 메시지는 보내기와 같은 방식으로 만든다: 에디터 컨텍스트, 첨부 경로, 글. 이 대화 자신에게만 간다.
  받는 대상을 고른 메시지(팀, 에이전트, 실행 중 구성원)와 조향 이외의 엔진 슬래시 명령은 조향할 수 없어 보통 보내기로 처리한다.
- 조향은 `_turns`에 항목을 더하지 않는다. 실행 중인 턴은 평소처럼 끝난다.
- 경합 처리: 채팅 명령 큐에서 보내기 직전에 상태 잠금 안에서 턴이 열려 있거나 omp가 스트리밍 중인지, 그 사이 중지가 없었는지 확인한다.
  아니면 보통 보내기로 처리한다(바쁘면 대기열).
  omp가 받은 뒤 실행이 이미 끝났으면 `remove_queued_message`(queue `steering`)로 되찾아 보통 보내기로 처리한다.
  되찾지 못하면 omp가 이미 가져간 것이므로 로그만 남긴다.
- omp가 받으면 `chat/steered`로 사용자 말풍선을 보낸 자리에 보인다(작업 중 전달 표시). 대화 기록 재생에 포함된다.
  대화를 다시 열면 omp 메시지에서 복원되어 한 번만 보인다.
- 실패(omp 거부, 너무 큼, 연결 끊김)는 안내로 알리고 다시 보내지 않는다. 대기열에서 보낸 항목은 대기열 맨 앞으로 돌아간다.

### 곁질문

- `/btw <질문>`은 omp `btw`로 현재 대화(현재 탭의 omp 세션)의 맥락에 대해 묻는다. 진행 중인 턴의 맥락도 포함한다.
- 질문 없는 `/btw`는 빈 패널만 연다. 질문을 실제로 제출하기 전에는 `pending`이나 `btw/ask`를 만들지 않는다.
- omp는 도구 없이 글로만 답하고 실행 중인 작업을 기다리지도 막지도 않는다. 질문과 답은 대화 기록에 들어가지 않는다.
- 호스트는 중계만 한다: `btw/ask` → `btw`, `btw/cancel` → `btw_cancel`. 현재 omp 프로세스의 `btw_record`, `btw_delta`만
  `btw/record`, `btw/delta`로 전달한다. `btw/*`는 재생 기록에 남지 않는다. 호스트는 마지막 곁질문의 상태만 보관해 페이지가 그 대화로 돌아오면 다시 보낸다.
- 채팅 명령 큐 밖에서 처리한다. 진행 중인 보내기나 조향 뒤에 줄 서지 않는다.
- 이어 묻기는 주제의 첫 기록 id(`recordId`)로 보낸다. omp가 이전 문답을 맥락으로 다시 넣는다. 한 세션에 곁질문은 한 번에 하나다.
- 패널을 닫으면 그 주제의 진행 중 답만 취소한다. 패널은 대화마다 따로 유지되고, 다른 대화로 옮겨도 답은 계속된다.
- Antigravity가 답하는 대화에서는 호스트가 진행 중인 요청과 도구 상황을 질문에 붙인다. 화면에는 사용자가 쓴 질문만 보인다.
  전용 Antigravity 대화는 별도의 비공개 CLI 세션이 답하며 진행 중인 작업을 건드리지 않는다.
- 같은 질문을 연달아 보내도 뒤늦게 도착한 이전 답변이 새 답변을 덮어쓰지 않는다. 분기 전에 보낸 질문이나 취소 요청은 새 분기에 적용하지 않는다.

### 입력 수신 모델 고정

- 입력의 수신 모델은 보낸 시점에 정해진다(`Recipient`). 대기열·goal·워크플로·이어서 진행도 같다.
- Antigravity용 입력은 로그아웃이나 모델 선택 실패 뒤 omp 모델로 넘기지 않는다. omp용 입력이나 omp 모델을 고른 직후 보낸 입력도 Antigravity로 넘기지 않는다.
- 모델 전환이 대기 중일 때는 모드 변경(`/persistent` 포함)과 메신저 `/resume`을 거절한다.
- goal은 확정한 모델에 고정된다(omp ↔ Antigravity뿐 아니라 omp 모델 간 전환도 차단한다).
- 거절된 직접 입력은 입력창에, 대기열 항목은 일시정지한 대기열에 남는다. goal·워크플로·이어서 진행 같은 자동 입력은 오류로 알린다.
- Antigravity CLI 유실이나 로그아웃으로 일시정지된 대기열은 모델 재선택을 막지 않는다. 사용자가 대기열을 다시 시작하면(화면의 다시 시작, 메신저의 `/resume`) CLI 연결이 확인된 상태에서 기다리던 항목을 그때 선택한 모델로 보낸다. 방금 한 모델 선택이 실패했으면 다시 시작하지 않는다.
- omp 실행(확장 명령 등) 중에 Antigravity용으로 보낸 조향은 omp에 전달하지 않고 대기열에 넣는다. 메신저 `/model`도 UI와 같은 직렬화·해제 경로를 탄다.

### 음성 입력

- 보내기 오른쪽 마이크는 omp의 `dictation_start` / `dictation_stop`을 쓴다. `PompSession.Dictation`이 현재 엔진 연결과 capture ID를 함께 확인하며 채팅 큐 밖에서 처리한다.
- 시작 요청 ID를 capture ID로 쓰고, 페이지는 클릭 시점의 초안·선택·대화 범위를 기억한다. 누적 전사로 그 구간만 바꾸며 실제 textarea 값이 커밋된 뒤 `useLayoutEffect`에서 커서를 복원한다. 전사 자체가 프롬프트를 보내지 않는다.
- 준비 취소와 중복 중지를 구분한다. 이전 capture의 늦은 프레임, 초안 교체, 대화 전환이 새 초안을 덮지 않는다. 화면 숨김·UI 분리·엔진 종료 때 녹음을 끝낸다.
- `DictationOptions`는 Whisper base/small/large-v3-turbo와 언어를 정한다. 기본 small은 한국어를 지원한다. 오버레이에는 `stt.enabled`, `stt.language`, `modelRoles.dictation`만 추가하므로 다른 모델 역할은 유지된다.
- 18.20.0 엔진의 Whisper small로 한국어 WAV 전사를 확인했다. 브라우저에서 준비 취소, 누적 초안 삽입과 커서, 중지, 화면 이동을 확인했다. 실제 마이크 RPC는 기본 입력 장치 없음(`0x80070490`)을 반환했으므로 생음성 녹음 성공으로 간주하지 않는다.

### 입력 쓰기 제한

- 명령별 시간 제한은 쓰기 차례 대기·stdin 쓰기·응답 대기를 모두 포함한다.
- 다음 경우 반쯤 쓴 프레임이 남을 수 있으므로 그 연결을 재사용하지 않고 omp를 종료한다:
  - 시간 제한이 프레임을 쓰는 도중에 걸림
  - 프레임 하나를 쓰는 데 30초를 넘김(omp가 입력을 읽지 않음)
  - 쓰기 시작 여부가 애매한 경합
- 아직 쓰기 전이었다면 그 명령만 시간 초과로 끝난다.
- 이후는 일반 재시작 절차를 따른다.

### 시작과 출력 읽기

- 엔진이 준비될 때까지 90초 기다린다(`EngineStartTimeout`). 설치·업데이트 직후의 첫 시작이나 바쁜 PC에서는 정상 시작에도 30초가 넘기도 한다. 필요한 명령이 있는지 확인하는 시간은 30초다.
- 엔진의 stdout·stderr는 파이프마다 전용 스레드에서 기다린다(`SystemOmpProcessLauncher`). `Process`의 파이프는 비동기 I/O가 아니어서, 스레드 풀에서 기다리면 대화 몇 개로 풀이 바닥나고 호스트 전체가 몇 초씩 멈춘다.

### 하트비트와 감시

- 실행 중 30초 동안 출력이 없으면 `get_state`를 보낸다.
- 3회 연속 응답이 없으면 그 프로세스를 종료하고 일반 재시작 절차로 넘긴다.
- 출력 수신도 생존 신호로 취급한다.
- 프로세스 종료·stdout EOF·명령별 시간 제한도 감시한다.

## 4. omp 실행 계약 (호스트 → omp)

```
omp --mode rpc-ui --cwd <솔루션 루트> --approval-mode always-ask
    --config <%LOCALAPPDATA%\Pomp\omp\pomp-overlay-<엔진 키>.yml> --session-dir <작업 영역\.pomp\local\sessions>
    [--plugin-dir <작업 영역\.pomp\local\engine-plugin>] [--no-extensions] -e <확장 폴더\omp-extension>
    [--model <id>] [--thinking <level>] [추가 인수]
```

### 플래그와 인수

| 항목 | 계약 |
|---|---|
| `--no-extensions` (기본) | omp가 스스로 찾는 확장·훅을 끈다: 사용자 프로필, 설치된 플러그인, 작업 폴더의 `.omp/extensions`. 명시한 `-e` 패키지(pomp)와 그 `skills/`(`vs-project`)는 그대로 로드된다. |
| "Load discovered omp extensions" | 도구 > 옵션 > Pomp의 옵션, 기본 꺼짐. 켜면 `--no-extensions`를 뺀다. 이런 확장은 omp 안에서 샌드박스 없이 실행된다. |
| `--approval-mode` | `always-ask`로 고정한다. 엔진이 승인을 요청하면 POMP가 그 시점의 사용자 권한 모드로 판단한다. 모드 변경은 엔진을 재시작하지 않는다. |
| `-e` | `.ts` 파일이 아니라 **`omp-extension` 폴더**(절대 경로)를 준다. 아래 "omp 측 확장 로딩" 참고. |
| 추가 인수 (`ExtraArguments`) | 설정에 평문으로 저장된다. 로그에서는 이름에 key/token/secret/password/passwd/credential/auth가 들어간 플래그의 값을 `***`로 가린다. omp에는 원래 값이 간다. |

`--no-extensions` 검증 기록:

- omp 18.4.3·18.8.6·18.10.3: 작업 폴더 프로브 확장은 로드되지 않고, 옵션을 켜면 로드된다.
- omp 18.10.4·18.12.1·18.12.6·18.15.0·18.18.9·18.20.0: pomp 패키지의 명령과 `vs-project`가 로드된다(18.20.0: `pomp-*` 23개, `extension_error` 없음).
- omp 18.21.0: 격리 RPC에서 `pomp-*` 명령 23개와 로컬 테스트 공급자 두 턴의 종료·유휴 복귀를 확인했다(`extension_error` 없음).

### 프로세스 작업 폴더

- omp는 시작한 폴더의 `.env`를 `--cwd`로 옮기기 전에 읽는다. 비어 있는 환경 변수(공급자 주소, 프록시, API 키 등)를 채운다.
- 그래서 엔진 프로세스는 항상 POMP 폴더(`%LOCALAPPDATA%\Pomp\workspace`)에서 시작한다. 작업 루트는 `--cwd`로만 넘긴다.
- 저장소의 `.env`는 엔진에 들어가지 않는다.

### 작업 영역 구성 (요약)

- `--no-extensions`와 무관하게 omp는 작업 폴더의 다음 구성을 사용자 설정과 같은 신뢰로 읽고 실행한다:
  - 설정 파일(`tools.approval.*`, `bash.patterns`, 셸·엔드포인트 설정)
  - 모든 공급자 형식의 MCP 서버 목록
  - 도구 코드(`.omp/tools` 등)
  - 컨텍스트 파일의 `@경로` 포함
- omp 18.20.0에도 프로젝트 신뢰 확인이 없다.
- POMP는 이런 구성이 있는 작업 영역에서, 사용자가 그 내용을 신뢰하기 전에는 omp를 시작하지 않는다. 자세한 내용은 아래 "작업 영역 신뢰".

### 실행 파일 해석

해석 순서:

1. 옵션의 경로
2. VS 프로세스의 PATH(`omp.exe`/`omp.cmd`/`omp.bat`)
3. 레지스트리에 등록된 사용자·시스템 PATH. VS를 켠 뒤 설치한 omp도 다시 시작하지 않고 찾는다.
4. 알려진 설치 위치(`%LOCALAPPDATA%\omp`, `%USERPROFILE%\.bun\bin`, `%APPDATA%\npm`)

어디에도 없으면 `OmpInstaller`가 백엔드에서 공식 omp를 설치하고 다시 찾는다:

1. 공식 omp 저장소에서 검토한 커밋의 설치 스크립트를 받아 실행한다.
2. 그래도 omp가 없으면 `bun install -g @oh-my-pi/pi-coding-agent`를 실행한다. bun도 없으면 공식 bun 저장소에서 같은 방식으로 먼저 설치한다.

두 설치 스크립트는 다운로드한 원본과 PowerShell이 받은 내용을 각각 POMP에 기록된 SHA-256과 대조한다. 다운로드한 파일의 해시가 다르면 다른 설치 방법으로 넘어가지 않고 중단한다. 이 검사는 스크립트 자체에 적용되며, 설치할 omp 버전을 고정하지는 않는다.

- 설치는 VS 프로세스당 한 번에 하나만 실행하고, 단계마다 15분으로 제한한다. omp 실행 파일이 약 370 MB라 느린 회선에서는 몇 분이 걸린다.
- 실패하면 오류를 알리고 60초 동안은 다시 설치하지 않는다.
- 옵션에 지정한 경로가 잘못되면 설치하지 않고 경로 오류를 알린다.

### 오버레이 `pomp-overlay.yml`

- 모든 호스트 툴을 `tools.approval.<name>: allow`로 둔다. 호스트가 자체 게이트하므로 이중 승인을 막는다.
- `tools.commands: false`: 켜진 도구는 모두 제 이름의 최상위 도구 호출이 된다(`ast_edit`, `lsp`, `debug`, `resolve`, `reject` 포함).
  - 엔진 기본값(`true`)에서는 자주 쓰지 않는 도구가 `bash` 안의 명령이 되고, 승인이 필요한 명령은 `bash` 호출이 곧바로 백그라운드 작업으로 돌아와 호스트가 승인에 답할 수 없다.
  - `ast_edit`는 미리보기만 만들고 파일을 바꾸지 않는다. 뒤따르는 `resolve` 호출이 적용하고 `reject`가 버린다. 수정 방안 카드·Live·프로젝트 권한 정책은 이 흐름을 기준으로 판단한다.
- 다음 두 배열은 병합해서 쓴다. 오버레이 배열은 하위 레이어를 통째로 대체하므로, 병합하지 않으면 사용자 설정이 지워진다.
  - `skills.customDirectories`: POMP 스킬 폴더 2개 + 사용자·프로젝트 설정값
  - `disabledExtensions`: POMP에서 끈 스킬 + 사용자·프로젝트 설정값
- 다른 프로그램의 스킬 폴더를 끈다: `skills.enableAgentsUser`, `enableAgentsProject`, `enableClaudeUser`, `enableClaudeProject`, `enableCodexUser`가 모두 `false`다.
  - 그래서 `~/.agents`, `<작업 영역>/.agents`(`.agent` 포함), `~/.claude`, `<작업 영역>/.claude`, `~/.codex`의 스킬은 엔진에 올라가지 않고 도구 › 스킬에도 없다.
  - omp 자체 폴더(`~/.omp/agent/skills`, `<작업 영역>/.omp/skills`)는 그대로 읽는다. omp의 `enablePiUser`·`enablePiProject`가 이 폴더의 스위치라 쓰지 않는다.
- `task.maxRecursionDepth: 1`: 메인 대화만 하위 에이전트를 띄운다. 아래 "하위 에이전트와 화면 제어 경계".
- 절대 경로·유효한 YAML이어야 한다. 오버레이 오류는 omp 시작 실패가 된다.

### omp 측 확장 로딩

- 폴더의 `package.json`(`omp.extensions`)이 모듈을 지정한다. `skills/`는 폴더 루트에서만 발견된다.
- `--hook`은 `-e`의 별칭이라 쓰지 않는다.
- omp 인수 파서는 확장자 없는 Windows 경로 뒤의 플래그 아닌 토큰을 붙여 해석할 수 있다.
  그래서 폴더 경로 다음 인수는 반드시 `--`로 시작하는 플래그이거나, 폴더 경로가 마지막 인수여야 한다.
- `--no-ui`, `--no-skills`는 쓰지 않는다.
- 호스트 툴은 `set_host_tools`에서 **`loadMode: "essential"`** 로 등록한다. 생략하면 `discoverable`이 되어, 엔진 기본값(`tools.commands: true`)에서는 도구 목록에 나오지 않고 `bash` 안의 명령으로만 부를 수 있다.
- 툴 이름은 접두사 없이 그대로 등록되며 승인 키도 같다.

### 환경 변수

| 변수 | 의미 |
|---|---|
| `POMP_HOST=1` | 필수. 없으면 omp 측 확장이 아무것도 등록하지 않는다. |
| `POMP_STATE_DIR` | 필수. `vs-state.json`이 있는 폴더. |
| `POMP_HOST_TOOLS` | 호스트가 실제로 제공한 툴 이름, 쉼표 구분. `set_host_tools`·오버레이와 같은 목록이다. 안내문은 이 목록과 그 대화에서 부를 수 있는 도구(`pi.getActiveTools()`: 그 대화에서 켜진 도구)의 교집합만 쓴다. |
| `POMP_HOST_VERSION`, `POMP_VS_VERSION`, `POMP_SOLUTION_ROOT` | 호스트·VS 버전, 솔루션 루트 |
| `POMP_PRE_EDIT_MODE` | 선택. `block\|warn\|off`, 기본 `block`. |
| `PI_AUTO_QA=0` | 엔진의 도구 이상 보고(`report_issue` 도구)를 끈다. 켜 두면 모델이 도구 결과가 설명과 다를 때마다 보고에 도구 호출을 쓴다. |
| `OMP_DAEMON_DIR` | 이 엔진만 쓰는 daemon 폴더(`POMP_STATE_DIR\daemon`). omp 19는 이름 붙인 bash 서비스, PTY, 언어 서버, 공유 MCP 서버를 사용자당 하나인 daemon에서 돌린다. 엔진은 벗어날 수 없는 Job Object 안에서 실행되어 그 안에서 시작한 daemon은 엔진과 함께 끝난다. 폴더를 따로 줘서 다른 대화나 사용자가 터미널에서 쓰는 omp의 백그라운드 작업이 함께 끝나지 않게 한다. |

### `vs-state.json`과 pre-edit Hook

- `POMP_STATE_DIR\vs-state.json`은 호스트가 원자적으로 갱신하는 VS 상태다(열린 문서·dirty 여부).
- 일반 수정은 VS에 열려 있어도 저장된 파일이면 디스크 도구를 쓴다. `read_buffer`로 편집기 상태를 확인했더라도 디스크 편집 기준(TAG)은 `read`에서 받아야 한다. 미저장 변경이 확인된 파일은 아래 규칙으로 보호하며 자동 저장하지 않는다.
- omp 측 pre-edit Hook은 이를 보고 **VS에서 수정 중(dirty)인 파일**에 대한 omp 내장 `edit`/`write`/`ast_edit`/`lsp` 변경을 차단한다.
- 안내 문구는 그 대화에서 부를 수 있는 호스트 툴(`POMP_HOST_TOOLS` ∩ 세션의 켜진 도구)에 따라 다르다:
  - `read_buffer`와 `edit_buffer_hashline`을 부를 수 있으면: `read_buffer` → `edit_buffer_hashline`을 안내한다.
  - 아니면: "VS에서 저장(Ctrl+S)을 요청한 뒤 일반 도구로 다시 시도, 저장 안 된 변경을 덮어쓰지 말 것"을 안내한다.
- 제공되지 않았거나 그 대화에서 부를 수 없는 툴 이름은 어떤 안내문에도 나오지 않는다(§8.8 에이전트 대화는 역할의 도구만 켠다).
- 설계의 "사전 편집 시 해시 비교" 대신 dirty 상태로 판단한다. 저장 안 된 버퍼 내용은 디스크 해시로 드러나지 않기 때문이다.
- 상태 갱신 주기는 2초다. 그 사이에 생긴 dirty 상태는 훅이 아직 모를 수 있다.

### omp 측 구성 요소

| 구성 요소 | 역할 |
|---|---|
| `pomp-context` Extension | 시스템 프롬프트에 VS 안내와 이번 요청의 프로젝트·사용자 규칙(`.mdc`, 지식 앞)을 더한다. 그 대화에서 부를 수 있는 호스트 툴만 이름을 댄다. 솔루션 변경은 숨김 메시지로 통지한다. |
| `pre-edit` Hook | `tool_call`에서 `{block:true, reason}`을 돌려준다. |
| `vs-project` Skill | `skill:vs-project`, 지연 로딩 |
| `verify-gate` | `session_stop`에서 미확인 소스 편집이 있으면 한 번만 확인을 유도한다. 고정 "완료 전 증거" 안내는 항상 적용된다. |
| `untrusted-content` | 웹·MCP·브라우저 결과에 외부 데이터임을 표시한다. |
| `compaction-context` | 자동 압축 요약에 솔루션·미저장 버퍼·거부 승인을 유지한다. |
| `time-context` | 날이 바뀔 때만 로컬 시각을 통지한다. |

- 프로젝트·사용자 규칙(`.mdc`, 최대 5개/24,000자)은 대화 전 규칙 판단 단계에서 확정해 시스템 프롬프트의 배경 지침(지식 앞)에 넣는다. 비활성 규칙은 제외하며 고정 규칙을 먼저 담고, 자동 규칙은 지식 선별보다 먼저 별도 보조 모델 호출(`rule-select`)로 요청 내용과 대상에 맞는 항목만 추가한다. `session-knowledge.json`의 `rules`에는 선택한 파일 경로와 해시만 담으며, 대화나 요청이 바뀌면 비운다. 바구니에서 뺀 규칙은 `.pomp/local/rule-sessions.json`에 대화별로 저장하고 `excludedRules`(`project:이름`, `user:이름`)로 넘긴다. 개수 한도를 세기 전에 빠지고, 같은 이름의 사용자 규칙이 대신 들어가지 않으며, 재시도·분기한 대화로 이어진다. 지식 선택과 파일을 나눈 이유는 이전 버전이 모르는 필드가 있는 지식 선택 파일을 읽지 않기 때문이다.
- 규칙 확정 뒤 지식을 별도 보조 모델 호출(`knowledge-select`)로 선별한다. 한 단계가 실패해도 다른 단계를 덮어쓰거나 막지 않는다.
- 리소스 카탈로그는 시스템 프롬프트에 넣지 않고 내용이 바뀔 때만 다시 보내는 숨김 메시지로 전달한다.

### 하위 에이전트, 프로세스 수명, 재시작

- omp의 하위 에이전트(`task` 도구)는 omp 안에서 헤드리스로 실행되며 자체 승인 프롬프트를 띄우지 않는다(omp 동작).
- 승인 경계는 부모의 `task` 호출 승인이다. `always-ask`에서도 하위 에이전트 안의 쓰기·실행은 개별 확인되지 않는다.
- 자식 프로세스는 Windows Job Object에 넣는다. VS가 끝나면 함께 종료된다(좀비 방지).

| 상황 | 처리 |
|---|---|
| 실패 1회 | 1초 후 재시작 |
| 실패 2회 | 2초 후 재시작 |
| 연속 3회 실패 | **`failed`** 상태. 사용자가 고른다(재시작/로그 보기). |
| 60초 이상 정상 실행 | 실패 횟수 초기화 |
| 치명적 오류(실행 파일을 찾지 못함 등) | 즉시 `failed` |
| 모델 없이 종료(`No models available`, omp 18.12의 `No default model selected`) | 재시도 없이 바로 `failed`(`reason: "setupRequired"`). 채팅 창은 오류 대신 엔진 설정 패널을 보여 준다(아래 "엔진 설정"). 이때도 원격 탭은 열린다. |

### 작업 영역 신뢰

omp 18.4.3–18.20.0에서 프로젝트 신뢰 확인을 하지 않는 것(`isProjectTrusted: () => true`)을 확인했다.
작업 폴더에서 읽는 다음 구성은 시작과 동시에 코드를 실행하거나, 승인을 바꾸거나, 바깥 파일을 대화에 넣는다.
MCP stdio 서버는 엔진 환경을 그대로 받는다. POMP가 넣은 API 키도 포함된다.

| 종류 | 파일 (작업 루트 기준) |
|---|---|
| 엔진 설정 | `.omp/config.yml`, `.omp/settings.json`, `.claude/settings.json`, `.cursor/settings.json`, `.gemini/settings.json`, `opencode.json[c]`, `.opencode/opencode.json[c]`, `.codex/config.toml` |
| MCP 서버 | `.omp/mcp.json`, `.omp/.mcp.json`, `mcp.json`, `.mcp.json`, `.claude/.mcp.json`, `.claude/mcp.json`, `.cursor/mcp.json`, `.windsurf/mcp_config.json`, `.vscode/mcp.json` |
| 도구 코드 | `.omp/tools`, `.claude/tools`, `.codex/tools` 아래 `.ts/.js/.mjs/.cjs`. `--no-extensions`로 꺼지지 않는다. |
| 플러그인 | `.omp/plugins/{package.json, installed_plugins.json, omp-plugins.lock.json}`, `.omp/plugin-overrides.json` |
| 언어 서버 | 루트와 `.omp/ .claude/ .codex/ .gemini/`의 `lsp.json`, `.lsp.json`, `lsp.yaml`, `.lsp.yaml`, `lsp.yml`, `.lsp.yml` |
| 언어 서버 실행 파일 | 아래 "언어 서버 실행 파일" 참고 |
| 확장 코드 | "Load discovered omp extensions"를 켰을 때만: `.omp/extensions`, `.omp/hooks`, `.claude/hooks`, `.codex/hooks`, `*/commands` 아래 스크립트 |
| 조언자 | `WATCHDOG.yml`, `WATCHDOG.yaml`, `.omp/WATCHDOG.yml`, `.omp/WATCHDOG.yaml`. 조언자의 모델·도구·지시다. 신뢰 카드에는 에이전트 설정으로 보인다. |
| 바깥 파일 포함 | 아래 "바깥 파일 포함" 참고 |

언어 서버 실행 파일:

- omp는 기본 언어 서버(`tsc`, `gopls`, `pyright-langserver` 등 55개)를 처음 쓸 때 PATH보다 먼저 작업 영역의 도구 폴더에서 찾는다.
- 찾는 폴더:
  - 루트에 `package.json`류가 있으면 `node_modules/.bin`
  - Python 설정이 있으면 `.venv`·`venv`·`.env`의 `bin`·`Scripts`
  - `Gemfile`이면 `vendor/bundle/bin`·`bin`
  - `go.mod`류면 `bin`
- 대상은 그 서버의 표지 파일이 루트에 있을 때 omp가 고를 첫 실행 파일이다. 확장자 없음·`.exe`·`.cmd`·`.bat` 순으로 고른다.

바깥 파일 포함:

- 컨텍스트 파일: `AGENTS.md`, `CLAUDE.md`, `GEMINI.md`, `.omp/AGENTS.md`, `.github/copilot-instructions.md`, `SYSTEM.md` 계열.
- 이 파일들과 그것이 포함한 작업 영역 안 파일의 `@경로` 중, 작업 영역 밖의 기존 파일이 대상이다.
- omp는 `~`, 절대 경로, `..`를 제한 없이 포함한다.

대상이 아닌 것: `.pomp/agents`(POMP 역할), `.omp/rules`, 스킬처럼 지시문만 담는 파일과 그 밖의 `.pomp/`.

#### 평가와 신뢰 저장

- 엔진 시작(`BuildLaunchOptionsAsync`) 때 `WorkspaceTrust.Evaluate`가 위 파일을 찾는다.
- 파일 경로·내용(SHA-256)·포함 대상으로 지문을 만든다.
- 구성이 있고 그 지문을 신뢰한 적이 없으면 omp를 시작하지 않는다. `bridge/state`는 `failed`, `reason: "workspaceTrustRequired"`이고 재시도하지 않는다.
- 채팅의 연결 알림 자리에 목록과 [신뢰하고 시작]·파일별 [파일 열기]·[시작 안 함]이 나온다(`workspace/trustState`, `workspace/trust`).
- 신뢰는 사용자가 본 지문만 저장한다.
  - 위치: `%LOCALAPPDATA%\Pomp\workspace-trust.json`, 작업 영역 밖.
  - 개수 제한 없이 1 MiB까지, 최근 것부터 남긴다.
- 파일이 추가·변경·삭제되면 지문이 달라져 다음 시작 때 다시 묻는다. git pull과 에이전트의 수정도 포함된다.
- 목록을 전부 보여줄 수 없거나 확인한 뒤 파일이 바뀌었으면 신뢰할 수 없다.

#### POMP 자신의 쓰기와 해제

- 사용자가 도구 › MCP에서 프로젝트 MCP 서버를 바꾸면 POMP가 `.omp/mcp.json`을 쓴다.
- 이때 새 지문을 신뢰로 이어 가는 조건(`WorkspaceTrust.KeepAfterOwnWrite`):
  - 바꾸기 전 구성을 사용자가 이미 신뢰했고, 그 신뢰가 철회되지 않았다.
  - 다른 파일이 바뀌지 않았다.
- 첫 MCP 설정을 저장했다는 이유만으로 신뢰를 만들지 않는다. 신뢰한 적 없는 구성은 목록을 검토하고 직접 승인해야 한다.

#### 남은 한계

- 확인하지 않는 것: 작업 루트보다 위 폴더의 컨텍스트 파일과 그 `@` 포함, 지시문만 담은 파일(역할·규칙·스킬).
- 지시문은 승인 절차를 바꾸지 못한다. 실행·설정 변경은 승인 카드에서 묻는다.
- omp의 `debug`가 작업 영역에서 찾는 디버그 어댑터는 `debug` 승인(매번 확인)을 거친다.
- 실행 중에 에이전트가 이 파일들을 고치는 요청은 기억된 허용으로 답하지 않고 매번 묻는다(6장 "매번 확인하는 요청"). omp는 설정 파일을 실행 중에도 다시 읽기 때문이다.

### 엔진 버전 (설치된 공식 omp 사용)

POMP는 사용자 PC에 설치된 공식 omp를 그대로 실행한다. VSIX에는 omp 실행 파일이 없고, omp를 고정하거나 패치하지 않는다.
찾는 순서와 자동 설치는 위 "실행 파일 해석"에 있다. 채팅 엔진, 로그인 도우미, `omp usage`가 모두 같은 omp를 쓴다.

#### 버전 차이

- 버전 번호가 아니라 연결한 엔진이 알려 주는 명령과 등록된 도구를 기준으로 기능을 제공한다. `set_host_tools` 자체가 실패하면 연결을 중단한다. 등록 성공 후 이름 목록을 생략한 응답과 빈 목록은 구분한다.
- `pomp-mode` 확장 명령을 확인한 뒤 Persistent와 Ultra를 제공한다. 등록된 도구 목록에 `delegate_task`·`task_status`·`task_cancel` 중 하나라도 빠지면 Ultra를 제공하지 않는다. `run_team`이 빠지면 팀 요청을 일반 메시지로 대신 보내지 않는다.
- 진행 상황 구독, 작업 목록, 작업 상세 조회는 별개다. 구독을 지원하지 않아도 목록을 읽고, 목록을 지원하지 않아도 POMP가 직접 실행한 작업은 표시한다. 명령이 없다고 명시한 경우에만 해당 연결에서 재시도를 멈춘다. 새 연결에서는 다시 확인한다.
- `omp-extension`이 omp 내부 모듈을 쓸 때는 실행 중에 불러오고, 없으면 대체 동작을 한다.

#### UI

- 호스트는 `engine/info`(`docs/ui-protocol.md`)를 상태로 보내고 스냅샷에 포함한다.
- 화면은 이 정보를 표시하지 않는다. ⋯ 메뉴나 채팅 상단에 엔진 안내 문구나 경고 배너가 없다.

#### 업데이트 정책

- omp 업데이트는 사용자가 한다. POMP는 omp가 없을 때만 설치하고, 이미 설치된 omp를 바꾸지 않는다.
- omp 업데이트는 POMP 업데이트와 무관하다.

### 모델 선택 (엔진 역할 모델과 보조 모델)

채팅의 에이전트·`task` 하위 작업이 쓰는 omp 역할 모델(`smol`, `slow`, `task`, `plan`, `commit`, `vision`)과, 자동완성(Tab)·질문의 수정 제안·코드 캡션·자동 규칙·지식 선별·입력 예측 문장에 쓰는 **보조 모델**은 계정 탭의 **모델 선택**에서 함께 정한다.
코드 주석에서는 보조 모델을 "편집기 모델"(editor model)이라고 부른다.

#### 선택

- 고르는 곳: 채팅 창 계정 탭의 **모델 선택** 목록(`@smol`, `@slow`, `@task`, `@plan`, `@commit`, `@vision`, `보조 모델`), 또는 도구 > 옵션 > Pomp > 일반 (에이전트의 역할 모델 6종, 편집기의 "보조 모델"`Helper model`).
- 역할 모델은 값이 있으면 각 대화 엔진의 `--config` 오버레이(`pomp-overlay-*.yml`)의 `modelRoles`에 써서 재시작 없이 즉시 반영하고, 비워 두면(자동) 오버레이에서 빼서 omp 기본 설정과 내장 우선순위 목록을 따른다.

| 화면 선택 | 내부 값 | 의미 |
|---|---|---|
| 빠른 모델 (기본) | 비움 | omp의 빠른 모델 역할 `@smol`. 사용자가 설정한 fast 역할, 없으면 omp 내장 우선순위 목록의 빠른 모델. |
| 채팅 모델과 같게 | `@chat` | 채팅 모델 |
| 모델 직접 선택 | `provider/id` | omp가 해석하는 모델 문자열 |

- omp가 찾지 못하는 모델은 다른 모델로 몰래 바꾸지 않고 실패한다. 자동(빠른 모델)만 채팅 모델로 대신한다.

#### 호출 (`extensions/inline.ts`)

- `completeSimple`로 도구 없이 직접 호출한다.
- 자동완성·캡션은 추론을 끈다(`disableReasoning`). 추론을 끌 수 없는 추론 모델(예: Muse Spark — omp가 가장 낮은 단계를 보낸다)도 답할 수 있게, 추론 모델에는 출력 한도에 추론 여유분(1024 토큰)을 더한다. 출력 한도는 추론 토큰도 센다.
- 질문의 수정 제안은 모델이 제공하는 가장 낮은 단계(low/minimal)를 쓴다.

| 요청 | 엔진 쪽 제한 시간 |
|---|---|
| 자동완성 | 옵션 **자동완성 제한 시간(초)** (기본 10초, 2–60초). 호스트가 `timeoutMs`로 보낸다. |
| 캡션 | 12초 |
| 편집 | 45초 |

#### 순서와 충돌

- 한 대화 엔진에서 보조 모델 요청은 한 번에 하나씩 실행한다. 채팅 턴은 이 순서와 별개다.
- 취소하지 않은 보조 모델 요청은 순서대로 처리한다. 입력이 바뀌거나 자동완성을 취소하면 아직 보내지 않은 요청은 버리고, 이미 보낸 자동완성은 세션 ID와 요청 ID를 지정해 그 모델 호출만 중단한다. 새 제안은 취소한 호출의 원래 제한 시간까지 기다리지 않는다. 채팅과 명시적으로 요청한 설명·수정에는 이 취소를 보내지 않는다.
- 호스트 로그(디버그)에 응답한 모델과 걸린 시간이 남는다.
- 편집기 AI 설명·자동완성·수정 제안은 채팅이 응답 중이거나 승인을 기다리는 동안에도 실행한다. 등록된 확장 명령이 보조 모델을 직접 호출하며 채팅 기록·대기열·승인에는 손대지 않는다.
- 채팅 입력 예측은 채팅이 쉬는 동안에만 실행한다.
- 순서를 기다린 요청도 보내기 직전에 다시 확인한다. 그 사이 엔진이 다시 시작되거나 대화가 바뀌었으면 취소한다.
- 계정 탭의 "사용 모델" 확인이 이 때문에 거절되면 5초마다 다시 확인한다. 최대 2분이다.

#### 설정 저장

- 채팅 창이나 편집기 메뉴에서 바꾼 편집기 설정은 그 설정 하나만 저장한다. 대상은 보조 모델, 자동완성·코드 캡션 켜기/끄기다.
- 열려 있는 도구 > 옵션 대화상자의 적용하지 않은 다른 값은 저장되지도, 사라지지도 않는다.

### 에이전트·팀과 컴퓨터 사용

구현 계약은 §8 "에이전트·팀 구현 계약"에 있고, 사용 안내는 `docs/agent-teams.md`에 있다.
열린 대화 탭마다 별도 omp 프로세스를 실행한다. 다른 탭의 응답·승인·대기열은 유지되며 전환을 기다리지 않는다.
현재 대화가 작업 중이면 새 대화는 같은 상대의 별도 탭과 엔진에서 시작한다. 컴퓨터 입력 제어는 여전히 탭 전체에서 한 곳만 허용한다.
기록에서 이미 열린 대화를 선택하면 해당 엔진에 다시 연결한다. 다른 탭에서 열린 대화는 먼저 탭을 닫아야 삭제할 수 있다.
탭 열기·닫기·기록 전환·삭제는 호스트 큐에서 직렬화하며, 최근 대화 참조 파일의 쓰기도 프로세스 내 공유 잠금으로 보호한다.

#### 에이전트와 팀

- **에이전트**는 omp 표준 형식의 정의 파일이다: `<작업 영역>/.pomp/agents/*.md`, `~/.omp/agent/agents/*.md`.
- POMP는 그 파일을 만들고 고치기만 한다.
- 프로젝트 역할은 `.pomp/local/engine-plugin/agents`에 복사해 `--plugin-dir`로 omp에 넘긴다.
- **팀**은 2명 이상이다. 위치는 `.pomp/teams/*.json` 또는 `%APPDATA%\Pomp\teams`.
- 팀으로 보낸 메시지의 흐름:
  1. 호스트가 확인한 뒤 `/pomp-team <id> --new (메시지)`로 보낸다. 격리한 순차 팀은 `/pomp-team-pipeline`이다.
  2. 확장(`extensions/teams.ts`)이 팀과 구성원 역할을 검사하고 팀 안내와 함께 메인 대화에 넘긴다.
  3. 메인 대화가 호스트 툴 `run_team`을 부르면 호스트가 구성원을 실행한다. `run_team`이 없으면 확장이 팀 실행을 거부한다.
  4. 나란히 일하는 네이티브 구성원끼리는 `team_message`로 직접 발언한다. 호스트가 전달한 발언만 팀 탭에 나타난다.

#### 하위 에이전트와 화면 제어 경계

- **하위 에이전트는 승인 없이 돈다.** omp가 `tools.approvalMode: yolo`로 실행하며, 부모의 `task` 승인이 경계다.
- **하위 에이전트는 다시 하위 에이전트를 띄우지 못한다.** 오버레이의 `task.maxRecursionDepth: 1` 때문이고, 승인 모드와 관계없다.
  - omp는 하위 에이전트에게 `task` 도구를 주지 않고, eval의 `agent()`·`workpool()` 도움 함수도 알리지 않는다.
  - 그래도 띄우려 하면 omp가 "Cannot spawn another agent at task depth 1; maximum depth is 1." 오류를 모델에 돌려준다.
  - 메인 대화의 `task` 승인은 그대로 승인 모드 규칙을 따른다.
- POMP는 하위 에이전트에게 화면·브라우저 제어를 주지 않는다.
- 확장(`extensions/computer-guard.ts`)은 엔진의 라이브 `settings`와 타입 지정 설정 API(`cfgComputerEnabled.get`, `cfgBrowserEnabled.get`)로 **현재 computer/browser 활성 설정**을 읽는다.

| 호출 | 차단 조건 |
|---|---|
| 메인 세션의 `eval` | 활성 기능에 `computer-state.json`의 같은 `sessionId`·기능별 POMP 허용이 없음 |
| 하위 에이전트의 `eval` | 허용이 있어도 막는다. 제어 허용이 있거나 상태를 읽지 못할 때 차단한다. |
| 직접 `computer`·`browser` 도구 | 같은 세션의 해당 기능 허용과 메인 세션이 모두 필요하다. |
| 설정 API가 있지만 읽지 못함 | `eval` 차단 |
| 상태 파일을 읽지 못함 | 활성 기능의 `eval`과 직접 제어 호출 차단 |

- 환경 변수만으로는 허용하지 않는다.
- 설치된 omp에 이 설정 API가 없으면 시작할 때 준 값으로 판단한다. 화면 제어는 꺼짐, 브라우저는 **브라우저 제어** 옵션(`POMP_BROWSER`)을 따른다.
- 확장이 꺼져 있으면 컴퓨터 사용·브라우저 제어 둘 다 쓰지 않는다.

#### 컴퓨터 사용

- 덮어쓰기 설정은 매 시작 `computer.enabled: false`이다.
- `browser.enabled`는 옵션이다. 기본 끔이고, 네트워크 도구 차단 시 항상 끔이다.
- 일반 모델은 입력창의 화면 입력 제어 버튼(Live 오른쪽, `computer/set`)이 켜고 끈다. 호스트가 `computer-state.json`을 쓰고 확장 명령 `/pomp-computer-sync`로 `computer` 호스트 툴을 켜거나 끈다. 모델 호출은 없다.
- Antigravity ACP에서는 같은 버튼으로 현재 대화에만 화면 캡처와 마우스·키보드 입력을 허용한다. 하위 에이전트와 대화 출처를 확인할 수 없는 요청은 거부한다. 일반 모델로 전환하거나 대화를 분기·재연결하면 권한은 유지되지 않는다.
- 사용자가 입력한 `/computer`는 POMP가 가로챈다.
  - `/computer:` 형태, 앞뒤 특이 공백, 정규화된 철자도 호스트에서 차단한다.
  - 검사는 `ComputerUse.IsComputerCommand`: FormKC, 대소문자 무시, 명령 경계 검사.
  - 엔진으로 직접 넘어가 권한을 켤 수 없다. 페이지의 `computer/set`만 토글한다. 페이지는 `/computer`를 그 버튼 누르기로 처리한다.
- 켜기와 끄기 모두 응답 중에도 바로 처리한다. 응답 중에도 `computer` 툴의 활성 상태가 바로 바뀐다.
- 켜기 전에 같은 세션의 상태 파일을 먼저 쓴다. 끄기는 권한을 먼저 거두고 상태 파일을 바꾼 뒤 툴을 끈다.
- 엔진 재시작이면 꺼진다. 다른 대화로 바뀌면 꺼진다(아래 "한 PC 한 대화").
- 확장(`extensions/computer-guard.ts`)은 **꺼진 상태에서도** 매 턴 시스템 프롬프트 끝에 화면 제어 정책 한 절(`## Screen & input control (pomp)`)을 붙인다.
  - 같은 `sessionId`에 `desktop: true`인 메인 에이전트만 켜짐 안내를 받는다. `computer` 툴만 쓰고, 입력마다 먼저 `screenshot`을 찍는다.
  - 미사용·끄기·다른 대화·상태 파일 오류·하위 에이전트는 꺼짐 안내를 받는다. 데스크톱 캡처·포인터·클릭·창 입력을 하지 않으며, 필요하면 사용자에게 입력창 버튼을 켜 달라고 요청하고 기다린다. 일반 파일·코드·CLI 작업은 유지한다.
  - 켜짐/꺼짐 모두 Orca 같은 외부 프로그램·CLI·스크립트·OS 자동화 API·MCP를 통한 데스크톱 제어, 모델의 자체 설정 변경, 하위 에이전트에 화면 제어 위임을 금지한다. 작업 요청·스킬·이전 대화·도구 승인은 버튼 허용을 대신하지 않는다.
  - 매 턴 `before_agent_start`에서 `computer-state.json`을 다시 읽고 이전 정책 절을 교체한다. 끄기 후에도 금지 지침이 사라지지 않는다.
  - 외부 GUI 자동화 금지는 모델 지침이다. 범용 shell/Eval 코드에 대한 OS 샌드박스를 제공하지는 않는다.

**한 PC 한 대화**

- 화면 입력 제어는 PC 전체에서 한 대화만 쓴다. 기록은 `%LOCALAPPDATA%\Pomp\state\computer-owner.json`이다: `{ instance, pid, processStart, sessionId, label, workspace, updatedAt, others? }`.
  - 옵션 **여러 대화에서 동시에 화면 제어**(`ComputerUseOptions.Multiple`, 기본 False)를 켜면 다른 소유자가 있어도 `others`에 더해 가진다. 켜려는 대화의 옵션을 따른다.
  - 캡처와 입력은 PC 전체에서 하나씩 실행하고(`DesktopTurn`), 다른 대화가 입력하면 그 전 캡처로는 입력하지 못한다. 다른 대화가(다른 VS 포함) 사용자 답을 기다리는 동안에는 화면을 쓰지 못한다. 그 승인 창을 대신 누를 수 있기 때문이다. 옵션을 끄면 먼저 가진 대화만 남는다.
  - 가지기와 놓기는 이름 있는 뮤텍스(`Local\Pomp.ComputerOwner`) 안에서 읽고 원자적으로 쓴다. 두 대화(이 VS의 다른 탭, 다른 Visual Studio)가 동시에 눌러도 하나만 가진다.
  - `pid`의 프로세스가 없거나 시작 시각이 다르면 오래된 기록이라 비어 있는 것으로 본다. 같은 프로세스의 기록은 그 POMP 세션이 살아 있는 동안만 유효하다.
  - 호스트는 파일 변경을 감시하고 3초마다 다시 읽는다. 바뀌면 `computer/state`를 다시 보낸다.
- 켜기: 호스트가 먼저 기록을 가진다. 다른 대화가 가지고 있으면 켜지 않고 "다른 대화에서 사용 중이에요: 이름"으로 답한다.
- 기록은 켠 탭의 것이다. 호스트는 그 상대를 `agent:<이름>` / `team:<id>`로 기억한다.
- 가진 탭에서 다른 탭으로 가면 엔진 쪽은 끄되 기록은 남긴다. 다른 탭의 버튼은 눌리지 않는다. 가진 탭으로 돌아오면 다시 켠다.
  - 메시지가 없는 대화는 저장되지 않아서, 돌아올 때 그 탭이 새 대화로 시작한다. 이때 기록을 그 새 대화로 옮겨(한 번의 쓰기, 다른 POMP에는 계속 사용 중) 다시 켠다.
- 놓기: 가진 탭에서 끌 때, 가진 탭 안에서 다른 대화로 바뀔 때(새 대화, 대화 목록, 대화 삭제), 가진 에이전트·팀 탭을 닫았을 때, 엔진이 멈추거나 다시 시작할 때, POMP가 닫힐 때다. 탭을 오가는 것만으로는 놓지 않는다.
- `computer/state.ownerElsewhere`: 지금 대화가 아닌 소유자의 이름이다. 이 POMP의 다른 탭이면 대화 이름, 다른 POMP면 `대화 이름 · 작업 영역`이다.

**승인**

POMP는 공식 `omp` 오버레이에서 엔진 내장 `computer` prelude를 끄고(`computer.enabled: false`), VS 호스트의 `IDesktopControl` 기반 `computer` 호스트 툴로 화면 캡처와 입력을 직접 수행한다. 호스트는 같은 대화의 화면 입력 제어가 켜져 있을 때만 `computer` 호출을 허용하며, `ConfirmReads`와 현재 권한 모드(`모두 자동`이 아닐 때 모든 입력 승인)를 직접 적용한다. 명시적 `deny`와 공급자 안전 확인은 그대로 유지하며, 채팅의 **제안** 스위치는 관여하지 않는다.

- 엔진이 직접 `browser` 도구에 요구하는 공급자 안전 확인은 어느 모드에서나 묻는다.
- `.pomp/permissions.json`의 `computer` 규칙은 호스트 도구 디스패처에서 직접 적용된다.
- 화면 입력 제어 버튼과 옵션은 정책 파일을 쓰거나 고치지 않는다.

컴퓨터 사용 옵션을 바꾸면 엔진이 다시 시작된다. 승인 모드와 **제안** 설정은 엔진 재시작 없이 반영된다.

#### 채팅 UI 구성

- 탭 구성:
  - 작업: **워크플로 · 코드 점검 · 자동화**
  - 에이전트: **역할 · 팀 · 조언자**
  - 도구: **에이전트 이름 도구 · 스킬 · MCP · 지식 · 규칙**
- 목록은 공용 표(`components/ui.tsx` DataTable: 하나의 grid, 행은 subgrid)·스위치·배지·아이콘 버튼으로 그린다. 검색과 20개씩 페이지가 있다.
- 코드 점검은 에이전트 지적과 VS 컴파일러 오류·경고를 합쳐, 현재 보낼 대상에 해결 요청 하나로 보낸다. 편집기 컨텍스트는 없고 50개·12,000자까지다.
- 승인된 명령은 호출 도구 카드에 붙인다. 구성원은 `task` 카드와 대화 상대 탭에 붙인다.
- 코드 검색 인덱스는 어휘 갱신을 자동으로 한다. 임베딩 옵션이 바뀌면 벡터 재구축·중지도 자동으로 한다.
- 대화형 터미널은 워크플로 탭 맨 아래에, 옵션과 엔진 지원이 모두 있을 때만 표시한다. 공식 `omp`가 지원하지 않으면 숨긴다.

### 엔진 설정

`setup/command` / `setup/state`(`docs/ui-protocol.md` "Engine setup")가 다음을 제공한다:
계정(로그인), API 키 저장, 실행 중인 omp의 모델 목록·선택, 생각 수준, 계정별 사용량.
모델이 없는 첫 시작은 재시도하지 않고 `setupRequired`로 설정 패널을 연다.

구현(`Pomp.Core\Features`):

| 클래스 | 역할 |
|---|---|
| `ProviderSetup` | 명령·상태 |
| `OmpAuthHelper` | 로그인 도우미 프로세스 |
| `OmpUsage` | 사용량 실행·파서 |
| `ProviderCredentialStore` | API 키 |

#### 로그인 도우미 (auth helper)

omp RPC는 모델을 쓸 수 있어야 시작한다. 그래서 터미널 없이 로그인하려고 호스트가 별도의 짧은 omp를 소유한다.

```
omp --mode rpc --no-session --no-extensions --no-skills --no-rules -e <package>\extensions\provider-meta.ts --model pomp-setup/setup --api-key pomp-setup-placeholder
```

- `<package>`는 `omp-extension` 폴더다. `provider-meta.ts`가 자리표시자 모델 `pomp-setup/setup`을 등록하고, 공급자 목록 정보도 알린다.
- 모델 주소는 환경 `POMP_SETUP_BASE_URL=http://127.0.0.1:9/v1`(닫힌 루프백 포트)이라 자리표시자 키는 어디에도 전달되지 않는다. 도우미는 모델을 호출하지 않는다.
- 실제 공급자의 모델이 아니어서 omp 버전이나 `disabledProviders` 설정과 관계없이 시작한다.
- 작업 폴더는 POMP 자체의 빈 폴더 `<DataDirectory>\workspace`이다.
- 환경은 호스트 환경 + 저장된 API 키다. 키는 `ProviderCredentialStore`의 고정 변수 이름만 쓴다. `POMP_*` 변수는 `POMP_HOST=1`과 `POMP_SETUP_BASE_URL`만 준다.
- omp 프로필을 엔진과 공유한다. 도우미가 저장한 자격 증명을 엔진이 그대로 쓴다. 세션·설정은 쓰지 않는다.
- 엔진과 같은 `IOmpProcessLauncher`·`OmpConnection`으로 필요할 때 시작한다. ready 프레임만 기다리고 프로토콜 협상·호스트 툴·`get_state`는 건너뛴다.
- 명령은 한 번에 하나씩 보낸다.
- stderr는 URL을 담을 수 있어 로그에 남기지 않는다.

종료 시점:

- 실행 중인 명령이 없는 채 2분이 지났을 때(로그인 중에는 해당 없음)
- 세션이 끝날 때
- 첫 로그인 뒤 엔진을 다시 시작하기 직전
- 저장 키가 바뀌어 환경이 낡았을 때

| 제한 시간 | 값 |
|---|---|
| 시작 | 90초 |
| 공급자 목록 | 30초 |
| 로그인 | 15분 |

취소하면 프로세스를 종료한다.

#### RPC 로그인

`get_login_providers`는 설치된 omp의 공급자를 `{id,name,available,authenticated}`로 준다. `providers`에 담기 전에 거른다:

| 필드 | 필터 |
|---|---|
| `id` | `[a-z0-9][a-z0-9.-]{0,63}` |
| `name` | 200자, 제어 문자 없음 |
| 목록 | 개수가 아닌 `StateBudget.Limit` 기준. 초과 시 일부만 반영하지 않고 이전 목록 유지 |

다른 공급자에 자격 증명을 저장하는 로그인 방식:

- omp 18.8의 `storeCredentialsAs`: `openai-codex-device`→`openai-codex`, `zai-coding-plan`→`zai`.
- omp 18.17에 추가된 `devin-cli`·`devin-windsurf`는 모두 `devin`에 저장한다.
- omp 19.2에 추가된 1년 토큰 로그인 `anthropic-long-lived`는 `anthropic`에 저장한다.
- 목록에는 남기되 `authenticated`는 항상 false로 보낸다.
- omp가 그 항목을 저장 대상 공급자의 자격 증명으로 판단하면서 대상 이름은 알려 주지 않는다. 그대로 두면 같은 로그인이 계정으로 두 번 나온다.
- 대응표는 기본 내장 스냅샷(`OmpProviderDefaults.json`)을 바탕으로 하며, 실행 중인 공식 `omp`가 `/pomp-provider-meta`로 최신 규칙을 알려 주면 런타임에 갱신된다. 이 방식으로 로그인한 뒤의 모델 확인도 저장 대상 공급자를 기준으로 한다.

로그인 항목의 종류:

- omp의 RPC는 항목이 어떻게 로그인하는지 알려 주지 않는다. 호스트가 항목마다 `kind`를 붙인다.
- omp가 API 키만 붙여 넣어 연결하는 항목(인증 규칙 `login "api-key"`)은 `apiKey`, 나머지는 `signIn`이다. 엔진 규칙에 없는 항목도 `signIn`이다.
- 계정 탭은 `signIn`만 **구독으로 연결** 타일로 보이고, `apiKey` 항목은 **API 키로 연결**의 공급자 목록에 넣는다.
- `apiKey` 항목 가운데 사용자가 직접 띄우는 서버(엔진의 `endpoint-type`: LiteLLM, llama.cpp, LM Studio, Ollama, vLLM)는 공급자 목록에 넣지 않는다. omp는 이런 서버를 정해진 로컬 주소에서 찾으므로 키만으로는 연결되지 않는다. 주소를 받는 로컬 모델 서버 양식으로 추가한다.
- 로컬 모델 서버는 저장한 API 형식으로 등록한다. 형식은 omp의 `api` 값 그대로다: `openai-completions`(Chat Completions, 기본값), `openai-responses`, `anthropic-messages`. 기본값은 `local-models.json`과 `POMP_LOCAL_MODELS`에 적지 않으므로, 형식이 생기기 전에 저장한 서버와 모양이 같다. 목록에 없는 값이 든 파일은 읽지 않고, 확장은 모르는 형식의 서버를 등록하지 않는다.
- Chat Completions 서버의 종류는 omp가 `/models` 응답으로 알아낸다(`providerType`). 다른 두 형식에는 이 판별이 없다.
- 로컬 모델 서버 모델의 추론 단계는 `local-models.ts`가 아래 순서로 정한다. 앞의 근거가 있으면 뒤는 보지 않는다.
  1. `/models` 행이 직접 적은 단계(`reasoning_efforts`, `thinking.efforts`, `supported_efforts`, llama.cpp의 `reasoning.supported_efforts`). 행이 `reasoning: false`면 추론 없음. 빈 `reasoning_efforts`도 추론 없음이다. 나머지 목록은 비었거나 아는 단계가 없으면 적지 않은 것으로 보고 다음 근거로 넘어간다. gateway 행(`provider/id`이고 `owned_by`가 그 공급자)에서는 `reasoning_efforts`만 읽고, 없으면 2·3을 건너뛰어 4로 간다.
  2. 서버의 채팅 템플릿(llama.cpp `/props`, Ollama `/api/show`). llama.cpp가 템플릿에 직접 시험해 본 단계(`chat_template_caps.reasoning_effort_levels`)가 있으면 그것을 쓴다. 없으면 템플릿에서 `reasoning_effort`를 비교하는 값, 검사하는 목록, 찾아보는 맵을 모두 모으고, 이름을 붙여 둔 목록·맵도 따라간다.
  3. 자체 전송 형식이 있는 계열(Qwen). 단계와 형식을 계열 규칙대로 둔다.
  4. omp 카탈로그가 같은 이름으로 아는 모델(`resolveModelReference`). 프록시가 `gpt-…`, `claude-…-thinking`처럼 이름만 내놓는 모델은 여기서 `xhigh`·`max`까지 받는다. gateway 행은 그 공급자의 같은 모델을 먼저 찾고, omp가 그 공급자를 모르면 모델 이름으로 찾는다.
  5. 알려진 추론 계열 이름이나 행의 추론 표시만 있는 모르는 모델은 낮음·보통·높음으로 둔다. 근거 없이 그 위 단계를 만들지 않는다.
- 기본 단계는 서버가 알려 준 값을 쓴다: 행의 `reasoning.default_effort`, 없으면 템플릿이 스스로 넣는 값(`reasoning_effort | default('xhigh')`, 또는 gpt-oss처럼 `{% if reasoning_effort is not defined %}{% set reasoning_effort = "medium" %}`), 그것도 없으면 omp 카탈로그나 계열 규칙의 기본값을 쓴다. 모두 없을 때만 `enable_thinking` 스위치가 있는 템플릿은 높음·보통 순, 그 외에는 보통·높음 순으로 고른다.
- 템플릿이 단계를 스스로 채우고 `enable_thinking` 스위치가 없으면 그 모델은 추론을 끌 수 없다. 단계를 빼고 보내면 템플릿의 기본 단계로 추론하기 때문이다. 이런 모델은 `thinking.requiresEffort`로 등록한다. 그러면 omp가 `끔`을 단계 목록에서 빼고, 저장돼 있던 `끔`이나 추론 없이 보내는 보조 요청(자동 완성, 캡션, 규칙·지식 선택)에는 가장 낮은 단계를 적어 보낸다.
- `anthropic-messages` 서버의 모델을 omp 카탈로그가 알면 추론 방식(`thinking.mode`)과 추론을 끌 수 있는지도 카탈로그를 따른다. 새 Claude 모델은 `anthropic-adaptive`만 받고 토큰 예산(`budget_tokens`)을 보내면 HTTP 400으로 거절하기 때문이다. OpenAI용 `compat` 값은 이 형식에 붙이지 않는다.
- `anthropic-messages`로 등록한 사용자 지정 공급자에는 omp가 Claude 구독 로그인과 같은 요청 모양을 쓴다(`claude-cli` User-Agent, `anthropic-beta`, `?beta=true`, 시스템 프롬프트 앞의 청구 헤더와 식별 문구, `_`가 붙은 도구 이름). omp의 `resolveCustomModelIsOAuth` 규칙이고, `registerProvider`에는 이를 끄는 값이 없다.
- 엔진 재연결과 공급자 확장 재등록 시 지원 목록을 다시 확인한다. 여러 대화와 로그인 도우미 중 먼저 요청한 목록이 늦게 도착해도 최신 목록을 덮어쓰지 않는다.
- omp가 API 키를 읽는 환경 변수 이름까지 알려 주면 기본 공급자도 그 목록에 맞춘다. 지원이 끝난 키는 목록과 실행 환경에서 제외하되 저장한 값은 유지한다. 완전한 목록에 키 항목이 하나도 없는 경우와 조회 실패를 구분한다. 실패하면 마지막으로 저장한 목록을 사용하고, 저장한 목록도 없으면 `OmpProviderDefaults.json`을 사용한다.

로그인은 `login {providerId}`로 한다. 로그인 동안 omp가 보내는 `extension_ui_request` 처리:

| method | 처리 |
|---|---|
| `open_url` | 아래 조건일 때 기본 브라우저로 연다. 연 주소와 `instructions`는 `login`에 보인다. |
| `notify` | `login.progress` |
| `input` | `login.prompt`. `answerPrompt`로 답한다. |
| `select` / `confirm` / `editor` | omp가 기다리지 않도록 취소로 답한다. |

`open_url` 조건:

- `launchUrl ?? url`이 http/https 절대 주소다.
- 4096자 이하이고 사용자 정보·공백·따옴표가 없다.
- 로그인 하나에 최대 3번 연다.
- 열기는 주입 가능한 `Action<string>`이다. 기본은 `Process.Start(UseShellExecute)`.

`input` 답:

- 4096자 이하.
- 저장·로그하지 않는다.
- omp 오류 문구와 붙여 넣은 리디렉션 링크의 쿼리 값에서도 `***`로 지운다.

진행과 결과:

- 로그인은 백그라운드로 돈다. 명령 응답은 `login.state: running`이다.
- 진행·결과는 별도 `setup/state`로 알린다.
- 성공하면 같은 도우미에서 `providers`를 다시 읽는다.
- 비밀 입력이 필요한 공급자는 실패로 끝난다. omp의 문구("requires secret input" 로 시작해 terminal UI를 언급)를 지역화 접두어와 함께 `login.message`에 그대로 둔다.
- 그러면 페이지는 `loginConsole`을 제안한다. 옛 콘솔 로그인이다:
  - `omp login [provider]`를 자체 콘솔 창에서 실행한다.
  - Job Object 없이 실행한다. 브라우저가 같이 종료되지 않게 하기 위해서다.
  - 종료 코드 0이면 성공이다.

#### 로그아웃

- `credentialId`가 있으면 도우미 RPC `logout { providerId, credentialId }`로 해당 계정만 지운다. 같은 공급자의 다른 계정과 사용량 보고는 남긴다.
- `credentialId`가 없으면 호스트가 도우미를 끝내고 `omp auth-broker logout <공급자>`를 숨긴 채 한 번 실행해 그 공급자의 저장된 로그인을 모두 지운다(작업 폴더 `<DataDirectory>\workspace`, 저장한 키를 뺀 환경, 20초·출력 64 KiB 제한, 종료 코드 0만 성공, 출력은 보이거나 로그에 남기지 않음).
- 로그인 중에는 거부한다.
- 끝나면 새 도우미로 `providers`(및 각 인증 공급자의 `accounts`)를 다시 읽어 응답에 담는다.
- 저장한 API 키·환경 변수는 그대로라 계속 인증돼 있을 수 있다.
- 엔진에는 다시 시작한 뒤 적용된다. 키 변경과 같은 `restartRecommended`를 쓴다.

#### API 키

- 현재 Windows 사용자용 DPAPI로 암호화한다.
- 위치는 `<DataDirectory>\credentials\provider-keys.json`이다. 기본은 `%LOCALAPPDATA%\Pomp\credentials\provider-keys.json`. 원자적으로 저장한다.
- 단일 무버전 형식(`{ "keys": { "<provider>": [ ... ] } }`)의 공급자별 배열로 여러 키(`id`, 선택 `label`, `data`, `savedUtc`, `active`)를 저장한다. 이전 `version` 필드가 포함된 파일은 런타임에서 분기하지 않고 시작 업데이트 팝업에서 백업 후 변환한다.
- 키를 저장할 수 있는 공급자는 POMP가 직접 넣은 공급자와, omp가 API 키만으로 연결하는 항목이다(`OmpProviderCatalog`).
- 공급자별 활성(`active`) 키 하나만 해당 환경 변수 이름으로 다음 omp 시작(엔진·도우미)에 전달한다. omp가 같은 변수를 읽는 항목이 둘이면 목록에서 앞선 것의 키를 쓴다.
- 목록에 없는 공급자의 키가 파일에 있으면(다른 omp 버전의 빌드가 저장한 키) 지우지 않고 쓰지도 않는다.
- 키 원문은 UI·로그에 내보내지 않는다.

#### 재시작 규칙 (자격 증명 변경과 엔진 재시작)

채팅 탭마다 엔진이 따로 돌지만, 모두 같은 저장 키·로컬/공유 모델 서버·omp 로그인으로 시작한다. 그래서 변경은 창 전체의 변경
횟수(`CredentialEpoch`)로 센다. 엔진은 시작할 때의 횟수를 기억하고, 그 뒤에 바뀌었으면 그 엔진은 낡은 것이다.

| 상황 | 처리 |
|---|---|
| 로그인 성공·키 저장, 엔진 중지 상태 | 호스트가 스스로 다시 시작한다. 로그인은 도우미를 먼저 끝낸 뒤 시작한다. |
| 로그인 성공, 엔진 실행 중 | `get_available_models`를 다시 읽는다. 새 공급자의 모델이 보이면 그대로 쓰고, 보이지 않을 때만 변경으로 센다. |
| 실행 중 키 저장·삭제, 로컬 서버 저장·삭제, 다른 PC 연결, 로그아웃 | 다음 시작의 환경이 바뀌므로 항상 변경으로 센다. |
| 선택된 탭의 엔진이 낡음 | `restartRecommended`로 다시 시작을 권한다. 그 탭이 다시 시작하면 꺼진다. |
| 다른 탭의 엔진이 낡음 | 할 일이 없으면 바로 혼자 다시 시작한다(대화는 복원). 응답 중이거나 질문·승인을 기다리면 그 일이 끝난 뒤, 또는 다른 탭으로 옮겨 간 뒤 다시 시작한다. 그 탭을 다시 열었을 때 아직 낡았으면 그 탭에서 다시 시작을 권한다. |

#### 생각 수준

- `listThinking`은 실행 중인 엔진의 `get_available_thinking_levels`를 `thinkingLevels`에 담는다. 목록은 모델마다 다르다.
- 이름은 `[A-Za-z][A-Za-z0-9_-]{0,31}`로 거르고 최대 16개까지다.
- 엔진이 시작되거나 모델이 바뀌면 호스트가 스스로 다시 읽는다.
- `setThinking`은 마지막 목록에 있는 수준만 `set_thinking_level`로 보낸다. 목록이 없으면 `off/minimal/low/medium/high/xhigh/max/auto`를 허용한다.
- `currentThinking`은 `session/info.thinkingLevel`이다.
- 입력창의 추론 목록은 추론 모델이면 표준 단계를 모두 보여 준다. 엔진이 주지 않은 단계는 흐리게, 고를 수 없게 표시한다.

#### fast 모드

- `session/fast {requestId, enabled}` → `set_fast_mode`. 현재 모델 계열의 우선 처리 티어이고 omp `/fast`와 같다.
- 채팅 명령 큐와 별도로 보내고 `session/fastResult`로 한 번 답한다. 동시에 최대 4개다.
- 상태: `get_state`의 `fastModeEnabled/fastModeActive`를 `session/info.fastMode`로 보낸다.
- 가능 여부는 모델의 공급자 계열로 정한다(`PompSession.HasServiceTierFamily`). 최종 판단은 omp다.
  - openai, openai-codex, google, google-vertex
  - `api=anthropic-messages`
  - 그 계열의 openrouter 모델

#### 화면 언어

- 언어는 15개다. 한국어와 영어는 코드에 쓰고, 나머지 13개(`ja`, `zh-Hans`, `zh-Hant`, `de`, `fr`, `es`, `pt-BR`, `it`, `ru`, `pl`, `cs`, `tr`, `nb`)는 번역 파일에 둔다. 번역이 없는 문구는 영어로 보인다.
- 옵션 `Language`를 `PompLanguage.Choice`에 둔다. Contracts에 있고 프로세스 전역이다. 자동이면 VS 표시 언어를 따르고, POMP에 없는 언어면 영어다.
- 문구를 고르는 모든 호스트 코드는 `PompLanguage.Pick("한국어", "English")`를 쓴다. 설정 문구는 `SetupText.Get`이다. 영어 문구가 번역 파일의 열쇠다.
- 값이 들어가는 문구는 이어 붙이지 않고 `Pick("… {0} …", "… {0} …", 값)`으로 쓴다. 언어마다 어순이 달라서다.
- 화면이나 호스트가 문구의 내용으로 동작을 정하면 안 된다. 상태는 따로 보낸다(예: 응답의 `conflict`).

| 문구 | 번역 파일 | 열쇠 |
| --- | --- | --- |
| 호스트, 카탈로그 | `src/Pomp.Contracts/Texts/<언어>.json` | 영어 문구 |
| 엔진 확장 (`pick`, `POMP_LANGUAGE`) | `src/Pomp.OmpExtension/lib/texts/<언어>.json` | 영어 문구 |
| 채팅 화면 | `src/Pomp.WebUI/src/i18n/locales/<언어>.json` | `i18n/messages.ts`의 키 |

- 화면의 번역 파일은 그 언어를 쓸 때만 불러온다. 마지막에 쓴 언어를 기억해 첫 화면부터 그 언어로 그린다.
- 문구를 더하거나 바꾸면 13개 번역 파일도 함께 고쳐 누락·잔여 키와 자리표시자 일치를 유지한다.
- 실제 로캘이 바뀌면 세션이 `host/hello`를 다시 보낸다. 페이지는 엔진 재시작 없이 언어를 바꾼다.
- 이미 보낸 호스트 문구는 그때의 언어로 남는다.

#### 사용량

실행:

- `listUsage`는 `omp usage --json`을 엔진과 같은 런처로 숨겨서 실행한다. 창 없음, stdout/stderr 리디렉션, `UseShellExecute=false`.
- `-e google-ai-ultra-usage.ts`를 붙인다. omp의 Google AI Ultra 조회에 공유 한도 표시(`shared`), 로그인 거부(401/403) 보고, 취소 전달을 더한다.
- omp가 인증 브로커(`OMP_AUTH_BROKER_URL` 또는 `config.yml`의 `auth.broker.url`)를 쓰는데 실행이 실패하면, 계정이 없는 브로커를 주고 한 번 더 실행해 이 PC에 저장된 계정만 조회한다. 나머지 공급자는 이전 숫자를 남기고 `usage.error`도 알린다.
- 작업 폴더·환경은 도우미와 같다. 다만 자리표시자(`pomp-setup` 모델·`--api-key`·`POMP_SETUP_BASE_URL`)는 없다.
- 45초 또는 출력 2 MiB를 넘으면 프로세스를 끝낸다.
- 한 번에 하나만 돈다(`usageLoading`). 명령 응답은 기다리지 않는다.
- 실패는 `usage.error`(고정 문구)로 알리고 이전 숫자는 남긴다.
- stderr는 URL 쿼리를 지워 debug 로그에만 남긴다.

파싱:

- 출력은 `{generatedAt, reports, accountsWithoutUsage, disabledCredentials, capacity}`이다. `reports`만 방어적으로 읽는다.

| 항목 | 규칙 |
|---|---|
| 상한 | 보고서 64개, 한도 32개, 문자열 200자, 총 256 KiB |
| 문자 | 제어·bidi 문자 제거 |
| 시각 `window.resetsAt` | 에포크 밀리초·초, 숫자 문자열, ISO를 받아 ISO 8601 UTC로 |
| `usedFraction` | 0..1. 없으면 `remainingFraction`·`used/limit`에서 계산 |
| 상태 | `ok/warning/exhausted/unknown`. 그 밖은 `unknown` |
| 버림 | 깨진 항목, 한도가 없는 보고서 |

계정 라벨 우선순위:

1. 이메일(`metadata.email`·`email`)
2. `account`·`metadata.account/username/accountId`·`accountId`
3. 한도의 `scope.accountId`

### 모델 공유

인터넷과 AI 계정이 있는 PC(공유 PC)가 omp 로그인을 LAN의 다른 PC(프로젝트 PC)에 모델 서버로 연다.
프로젝트 PC는 인터넷·로그인·API 키 없이 기존 로컬 모델 서버 기능으로 쓴다. 메시지는 `docs/ui-protocol.md`의 "Model sharing"과 `connectSharedModels`에 있다.

```mermaid
flowchart LR
  E[프로젝트 PC omp<br/>local-models.ts] -- "HTTPS · 클라이언트 토큰" --> F[ModelShareTlsFront<br/>선택한 IPv4:포트]
  F -- "그대로 전달" --> G[omp auth-gateway serve --clients<br/>127.0.0.1]
  G --> B[omp auth-broker serve<br/>127.0.0.1]
  G -- 인터넷 --> P[AI 공급자]
```

공유 PC (`Features/ModelShare/ModelShareService`, VS 프로세스당 하나):

- 켜면 omp로 `auth-broker token --json`, `auth-gateway token --json`을 숨겨 실행해 두 토큰을 읽고(로그 금지), `auth-broker serve`와
  `auth-gateway serve --clients=<file>`을 `127.0.0.1`의 빈 포트에 띄운다. 엔진과 같은 작업 폴더·네이티브 설정·Job Object를 쓴다.
- 준비는 broker `/v1/healthz`(30초), gateway `/v1/models`(120초: gateway는 첫 카탈로그를 온라인으로 받은 뒤에 열린다)로 판정하고, 모델 수를 상태에 낸다.
- TLS 접점은 선택한 주소에만 연다(TLS 1.2, 연결 64개, 핸드셰이크와 요청 머리 30초). `POST /pomp/v1/register`만 직접 답하고, 나머지는
  요청을 해석하지 않고 바이트 그대로 loopback gateway로 넘긴다. CONNECT나 다른 목적지는 없다.
- 인증서는 자체 서명 RSA-2048(CA, 10년)이다. SAN은 고른 주소, 이 PC의 IPv4 주소, PC 이름이다. PFX를 DPAPI로 보호해
  `model-share\identity.pfx.dpapi`에 둔다. 고른 주소를 덮지 않거나 30일 안에 만료되면 새로 만든다. 만드는 코드는 VS 계층(`VsModelShareCertificateFactory`)에 있다.
- 연결 코드: 비밀 5바이트 + 인증서 DER의 SHA-256 앞 10바이트 → base32 24자(`XXXX-` 6묶음). 10분, 1회, 틀린 비밀 5번이면 끝난다. 비교는 고정 시간이다.
- 등록이 맞으면 클라이언트 토큰을 만들고 그 SHA-256만 `model-share\settings.json`과 gateway의 clients 파일에 쓴다. gateway는 그 파일을
  10초마다 다시 읽으므로, 등록 응답은 gateway가 새 토큰을 받아들일 때까지(최대 15초) 기다린다. 끊기도 다음 재읽기 때 반영된다.
- 프로세스가 예기치 않게 끝나면 상태가 `failed`가 되고 이유(토큰을 지운 출력 끝부분)를 보인다. 켜 둔 공유는 다음 VS 시작 때 다시 시작한다.

프로젝트 PC (`SharedModelConnector`, `ProviderSetup`). 화면은 WebUI의 원격 탭(`RemotePanel`)이고, 모델이 없는 첫 실행에도 열린다:

- 주소에 TLS로 붙어 인증서 지문을 코드의 지문과 비교한 뒤에만 비밀을 보낸다. 받은 토큰은 API 키처럼 DPAPI로 암호화해
  `credentials\local-models.json`에 `https://<주소>/v1` 서버로 저장하고, 인증서 PEM을 함께 둔다.
- omp를 시작할 때(엔진, 보조 실행) 고정한 인증서들을 `credentials\local-models-ca.pem`에 쓰고 `NODE_EXTRA_CA_CERTS`로 넘긴다. Windows 인증서
  저장소와 방화벽은 건드리지 않는다.
- `local-models.ts`는 서버의 `/v1/models`에서 `display_name`, `input_modalities`(image), `context_length`, `max_output_tokens`를 읽어
  모델을 등록하고 `openai-completions`로 부른다. `provider/id` 목록에서는 omp가 그 공급자의 기본으로 정한 모델을 맨 앞에 둔다. 모델을 고르지 않은
  엔진이 목록 첫 모델(공급자가 더는 제공하지 않을 수 있다)로 시작하지 않게 하기 위해서다.
- 상위 gateway의 `/v1/models` 목록은 생각(추론) 여부를 알리지 않는다. 공유 PC의 `ModelShareTlsFront`는 `GET /v1/models` 응답에 `reasoning_efforts`가 없을 때 같은 gateway의 `/v1/pi/models`에서 조회한 노력 단계 목록을 각 행에 주입한다. 공유 PC가 실행 중에 찾은 모델(예: GPT-6.1 Terra)은 이 PC의 omp 카탈로그에 없기 때문이다. `local-models.ts`는 이 목록을 그대로 쓰고, 목록이 없는 행(다른 gateway)만 omp 자체 카탈로그(`getBundledModel`)의 같은 모델처럼 생각한다. 요청에는 단계 이름만 `reasoning_effort`로 실리고, 공급자별 방식(적응형 생각, 예산, 단계별 모델 id)은 gateway가 적용한다.
- 목록은 엔진이 시작할 때 읽고, 호스트가 모델 목록을 읽기 전마다 확장의 `/pomp-local-models`로 다시 읽어 바꾼다(omp 모델 캐시는 쓰지 않는다). 비공유 로컬 모델 서버의 추가·수정·삭제는 실행 중인 엔진에 서명된 `/pomp-local-models` 동기화로 재시작 없이 바로 반영되며, 고정 인증서(`NODE_EXTRA_CA_CERTS`)가 필요한 공유 모델 서버 변경만 엔진 재시작을 안내한다.
  공유 PC가 공급자에서 로그아웃하면 그 gateway는 10초 안에 목록에서 빼고, 이 PC는 모델 목록을 다음에 열 때(또는 계정 탭 **API 키로 연결**의
  새로고침) 그 모델을 뺀다. 답하지 않는 서버는 목록을 그대로 둔다.

경계:

- 프로젝트 PC에 가는 것은 그 PC 전용 gateway 클라이언트 토큰과 공유 PC 인증서뿐이다. broker 토큰, gateway 자체 토큰, OAuth 토큰, 공급자 키는 가지 않는다.
- 클라이언트 토큰은 gateway의 모델 경로만 쓸 수 있다. 사용량·자격 점검 경로는 gateway가 클라이언트에게 거절한다.
- omp 로그인 계정만 공유된다. POMP에 저장한 API 키는 broker가 모르므로 공유되지 않는다.

## 5. 호스트 툴 (CustomToolRegistry)

| 툴 | 권한 | 어댑터 | 구현 상태 | omp에 제공 |
|---|---|---|---|---|
| `get_editor_context` | 없음 | Editor, TextBuffers | 구현 | ✔ |
| `read_buffer` | 없음 | TextBuffers (저장 안 된 버퍼 우선) | 구현. `[path#TAG]` + `N:TEXT` 출력 | ✔ |
| `edit_buffer_hashline` | fileWrite (정확한 Diff 미리보기) | TextBuffers | 구현. 아래 "준비된 변경과 승인" 참고 | ✔ |
| `query_solution` | 없음 | Solution | 구현 | ✔ |
| `add_project_file` | projectChange (새 파일 전체 Diff) | Solution | 구현. 아래 "`add_project_file`" 참고 | ✔ |
| `remove_project_file` | projectChange | Solution | 영구 비활성. 파일 삭제는 omp 자체의 승인 게이트가 있는 `delete` 툴을 따른다. | ✘ |
| `rename_project_file` | projectChange | Solution | 준비된 프로젝트 항목 변경, 기존 파일·버퍼 보호 | ✔ |
| `get_msbuild_properties` | 없음 | Solution | 평가된 프로젝트 속성 조회 | ✔ |
| `read_output_window` | 없음 | Output | 출력 창 조회 | ✔ |
| `manage_git` | 조회는 없음, commit·push는 vcsWrite | Git | Git CLI 래핑, 변경은 승인 후 수행 | ✔ |
| `manage_tests` | list·run 모두 testRun | Tests | 탐색도 빌드·어댑터를 실행할 수 있으므로 승인 필요 | ✔ |
| `manage_breakpoints` | breakpointChange | Debugger | 추가/제거/활성/비활성, WhenTrue 조건·추적점 | ✔ |
| `control_debugger` | debuggerControl | Debugger | 디버거 실행·단계·중지 제어 | ✔ |
| `add_bookmark` | bookmarkChange | Bookmarks | 열린 문서 책갈피 추가 | ✔ |
| `read_error_list` | 없음 | ErrorList | 구현 | ✔ |
| `build_solution` | processExec. MSBuild target은 임의 스크립트·프로그램을 실행할 수 있다. | Build | 구현. 아래 "`build_solution`" 참고 | ✔ |
| `manage_nuget` | 조회는 없음, 설치·업데이트는 packageChange | Solution | VS NuGet MEF 서비스. 아래 "NuGet 변경 수명주기" 참고 | ✔ |
| `list_breakpoints` | 없음 | Debugger | 구현 | ✔ |
| `get_debug_state` | 없음 | Debugger | 구현 | ✔ |
| `list_bookmarks` | 없음 | Bookmarks | 열린 문서 기준 구현 | ✔ |

### 툴별 세부

`edit_buffer_hashline`:

- 준비한 변경을 승인 후 그대로 적용한다.
- 파일별 Undo 1단계, 저장하지 않는다.
- 다중 파일은 부분 적용될 수 있고, 그 경우 보고한다.

`add_project_file`:

- C#/VB MSBuild 프로젝트, 새 파일만(UTF-8, BOM 없음).
- 준비 단계에서 거부하는 경로: 앞뒤 공백, MAX_PATH 초과(파일 259자, 폴더 247자).
- 쓰기 전 실제 경로를 확인하고 `IVsProject.AddItem`으로 등록한다.
- 실패 시 남은 파일을 보고한다.

`build_solution`:

- 구성은 `Name` 또는 `Name|Platform`이다.
- 플랫폼을 생략하면 활성 플랫폼을 유지한다. 빌드 후 원래 구성을 복원한다.
- 오류 목록은 100개까지 보내고, 합계는 전체를 센다.
- omp는 호스트 툴을 기다리는 시간에 제한을 두지 않는다. 그래서 빌드가 어떻게 끝나든 툴이 결과를 돌려준다.
- 이미 실행 중인 빌드(사용자 빌드, 테스트 실행 등)는 끝날 때까지 기다린다. 그 빌드는 취소하지 않는다.
- 디버그 세션 중에는 빌드하지 않고 툴 오류를 돌려준다.
- 빌드 끝은 `BuildEvents.OnBuildDone`과 빌드 관리자의 busy 상태(`QueryBuildManagerBusy`)로 판단한다. 이벤트 없이 빌드 관리자가 3초 동안 쉬면 끝난 것으로 본다.
- 빌드 시작 뒤 15초 안에 빌드 흔적이 없으면 "시작되지 않음" 툴 오류다. 저장 확인 대화상자를 취소한 경우 등이다.
- 시작 호출이 10초 넘게 막히면 도구 카드 상태에 VS 대화상자가 답을 기다릴 수 있다고 나온다. 도구 카드에는 진행 상태와 지난 시간이 5초마다 갱신된다.
- `timeoutSeconds`(10–3600초, 기본 600초)는 기다림과 빌드를 합친 제한이다. 넘으면 이 호출이 시작한 빌드만 취소하고 최대 15초 지켜본 뒤 툴 오류로 알린다.
- 제한 시간 뒤 20초 안에도 VS가 답하지 않으면(모달 대화상자 등) 툴이 어댑터를 더 기다리지 않고 툴 오류를 돌려준다.
- 빌드하지 않은 경우(솔루션 없음, 디버그 중, 시작되지 않음, 잘못된 구성·프로젝트)와 시간 초과는 툴 오류다. 실패한 빌드는 정상 결과다.

`manage_nuget`:

- 승인 전 프로젝트·패키지 상태를 고정하고 변경 직전에 다시 검사한다.
- 부분 실패를 보고한다.

### 등록, Diff 표시, 오류 기록

- 제공하지 않는 툴은 **omp에 등록하지 않는다**. 목록은 `HostToolCatalog.NotImplemented`이고 현재 `remove_project_file`만 있다.
- 목록에서 빼는 것만으로 `set_host_tools`·오버레이·`POMP_HOST_TOOLS`·omp 측 안내문에 함께 반영된다.
- 다른 툴 설명도 제공되지 않은 툴 이름을 언급하지 않는다.
- 권한 대화상자의 Diff는 `edit_buffer_hashline`(수정)과 `add_project_file`(새 파일 전체)이 만든다.
- 긴 Diff는 처음 1,500줄만 그린다. "모두 보기"를 누르면 전체를 보여 준다.
- 전체가 표시되기 전에는 허용 계열 버튼이 비활성이다. 거부는 항상 가능하다.
- Diff·대상·메시지 안의 bidi/제로폭 제어 문자는 동작하지 않도록 `⟨U+202E⟩` 같은 표시로 바꿔 보여 준다.
- 어댑터의 예기치 않은 예외(주로 VS의 COMException)는 HRESULT와 함께 경고로 기록된다. ActivityLog에도 남는다.
- 같은 작업의 경고는 30초에 한 번만 기록한다.
- 인수 오류·미구현·취소 같은 예상된 결과는 기록하지 않는다.

### 버퍼 TAG와 텍스트 규칙

- `read_buffer`/`edit_buffer_hashline`의 TAG는 omp hashline과 모양이 같다(대문자 16진수 4자리).
- 하지만 **호스트 전용**이다. 정규화된 전체 내용의 SHA-256에서 파생하고, 호스트 스냅샷 저장소로 검증한다.
- omp 내장 `edit`와 섞어 쓰지 않는다.

| 규칙 | 내용 |
|---|---|
| 해시 | CRLF와 단독 CR을 LF로 바꾼 UTF-8 텍스트로 계산한다(`BufferSnapshot.ContentHash`). 툴과 VS 어댑터가 같은 규칙을 쓴다. |
| 줄 나눔 | VS 편집기와 같이 CRLF·CR·LF 및 U+0085/U+2028/U+2029에서 나눈다. |
| Unicode 구분자 | 내용 해시에 그대로 남겨 stale 검출을 유지한다. |
| 승인 Diff의 구분자 | ⟦U+XXXX⟧로 표시한다. 문자 자체의 역슬래시/표시 괄호는 이스케이프한다. 구분자만 달라지는 변경도 숨기지 않기 위해서다. |
| 패치 문법 | 줄 구분자를 LF로 정규화한다. |
| 디스크 읽기 | BOM(UTF-8/16/32) → 엄격한 UTF-8 → 시스템 ANSI 코드 페이지(예: CP949) 순으로 해석한다. |
| 크기 | 16 MiB를 넘는 파일은 읽지 않는다. |

### 준비된 변경과 승인 (계약)

#### 준비

- 변경 툴은 `IPreparedHostTool.PrepareAsync`에서 경로·인수를 검증한다.
- 결과는 정확한 변경 내용과 Diff를 가진 호출별 `IPreparedHostToolCall`이다.
- 준비 단계는 읽기만 한다. 파일/버퍼를 바꾸지 않는다.
- 디스패처는 기억된 허용 규칙이 있어도 준비를 먼저 한다.
- 준비 실패나 누락된 권한 요청은 일반 승인으로 대체하지 않고 실행을 거부한다.
- 승인 요청의 source/tool/kind는 디스패처가 원래 정책으로 고정한다.

#### 실행

- 승인 뒤에는 **같은 준비 객체**를 실행한다. 원본 JSON 재해석이나 전역 준비 캐시는 쓰지 않는다.
- 거부·취소·실패·성공 모두 호출별 객체를 Dispose한다.
- 실행은 승인된 불변 값만 쓴다. 권한 UI가 갖는 DTO의 변경을 실행 입력으로 쓰지 않는다.

#### hashline 편집

- 준비할 때와 승인 후 첫 편집 전에 대상 파일의 읽기 전용 속성을 확인한다. 하나라도 읽기 전용이면 전체 패치를 거부한다. 승인 후에는 모든 파일의 전체 해시도 먼저 재검증한다.
- VS 어댑터는 적용할 버퍼가 읽기 전용이거나 네이티브 버퍼의 상태 조회가 실패하면 해당 편집을 거부한다.
- 실제 버퍼 적용 때도 UI 스레드에서 해시 검사와 편집을 함께 한다.
- 파일별 Undo만 보장하고 저장하지 않는다.
- 다중 파일 전체의 원자성은 보장하지 않는다. 부분 적용 시 적용된 파일을 보고한다.
- 어댑터에는 원본 해시와 함께 승인한 결과의 해시(`BufferEditRequest.ExpectedResultContentHash`)를 보낸다.
- VS 어댑터는 자기 편집 계획이 만들 결과를 버퍼를 바꾸기 전에 계산한다. 다르면 아무것도 바꾸지 않는다. 그래서 승인한 Diff와 실제 적용이 어긋나지 않는다.

#### 본 줄 기준

- 편집 기준은 모델이 **완전히 본** 줄뿐이다.
- `read_buffer`/`get_editor_context`가 출력 한도에서 잘라 보여 준 줄은 본 줄로 기록하지 않는다.
- 편집 결과에는 새 TAG를 주지만 새 줄은 본 것으로 치지 않는다. 이어서 줄 기준 편집을 하려면 다시 읽어야 한다.
- 같은 경로에 남은 서로 다른 버전이 같은 4자리 TAG를 가지면 모호한 것으로 보고 거부한다.

#### 파일 추가

- 승인 전 고정한 프로젝트 identity/루트/대상/내용을 실행 때 재검증한다.
- 새 파일만 생성해 VS 프로젝트 시스템에 등록한다.
- 거부: 기존 파일 덮어쓰기, 루트 이탈, reparse point.
- 작업 루트부터 대상 폴더까지 기존 폴더를 모두 읽기 공유로만 열어 둔다. 이름 변경·삭제·쓰기 열기를 막은 채 새 폴더를 만든다.
- 새 파일은 만든 직후, **내용을 쓰기 전에** 핸들의 실제 경로가 프로젝트 폴더 아래인지 확인한다. 정션·링크로 바뀌었으면 쓰지 않고 오류다.
- 등록 중에는 같은 파일(파일 ID)을 읽기 전용으로 붙잡고, 승인한 바이트와 같은지 확인한다.
- 등록 확인은 마지막 대기 뒤에도 다시 한다.
- 등록 실패 후 다른 주체가 바꾼 파일은 삭제하지 않는다.
- 경로를 동시에 바꾸는 로컬 프로세스가 있으면 빈 파일이 작업 폴더 밖에 생길 수는 있다. 내용은 쓰지 않고 오류로 보고한다.

#### omp 프로세스별 응답

- omp에 보내는 응답(툴 결과·진행, 대화상자·승인 답)은 **요청을 보낸 omp 프로세스에만** 보낸다.
- 그 프로세스가 끝났으면 버린다. 재시작한 omp가 같은 id를 다시 써도 섞이지 않는다.
- 끝났거나 종료 중인 프로세스의 버퍼에 남은 프레임(툴 호출·질문·스트리밍 이벤트)은 전달하지 않는다.
- 정상 종료 때 남은 출력을 읽는 동안의 마지막 프레임은 그대로 전달된다.

#### 브릿지 수명

- 재연결 중(이전에 Running이었던 주기)의 `StartAsync`는 새 핸드셰이크가 끝날 때까지 기다린다. 실패하면 예외, 중지되면 취소다.
- 호출자가 기다리기를 포기한 중지 뒤의 시작은 이전 주기가 끝난 뒤(ConnectionEnded 이후)에 새 omp를 띄운다.
- `get_state` 응답은, 요청 뒤에 agent_start/end를 받았으면 스트리밍 여부를 바꾸지 않는다.

## 6. 권한 결정

### 삭제·격리 경계 (결정)

- omp에는 OS 샌드박스가 없다.
- 안전 경계는 다음으로 이루어진다:
  - read/write/exec 승인 계층
  - 고정된 `--approval-mode always-ask`와 POMP의 실시간 권한 모드
  - 도구별 `tools.approval` allow/prompt/deny
  - bash 패턴 규칙(치명적 파괴 명령 기본 차단)
- POMP의 `remove_project_file`은 `HostToolCatalog.NotImplemented`에 영구적으로 남긴다.
- 파일 삭제·이동은 omp 자체의 승인 게이트가 있는 `delete`·`move` 툴을 따른다.
- 실험적 AppContainer 실행기는 기본 꺼짐을 유지하고, 샌드박스로 안내하지 않는다.

### 승인 답과 규칙 키

| 답 | 범위 |
|---|---|
| `허용` | 이번만 |
| `세션 동안 허용` | 메모리 |
| `항상 허용` | 설정에 저장. 옵션 페이지에서 해제한다. |
| `거부` | 메모를 붙일 수 있다. |

- 키는 `host:<툴>` / `omp:<툴>`이다. **해당 툴 전체에 적용**되며 파일별 허용이 아니다.
- `항상 허용`은 **작업 영역별**로 저장한다: `<키>@<작업 루트>`.
- 루트의 `%`·`;`·`,`·공백·제어 문자는 `%XX`로 이스케이프한다.
- 다른 작업 영역에서는 다시 묻는다.
- 작업 영역이 붙지 않은 예전 키는 더 이상 답하지 않는다. 목록에 "이전 형식"으로 보여 철회할 수 있다.
- 작업 루트를 모르면 `항상 허용`도 세션 동안만 적용한다.
- 호스트는 승인 요청마다 현재 권한 모드를 읽는다. 세션·영구 허용은 기억할 수 있는 요청에만 적용한다.
- 호스트 툴 호출의 정책 키는 omp가 호출한 툴 이름으로 고정한다. 툴이 스스로 다른 이름을 적어도 무시한다.

### 매번 확인하는 요청

`PermissionGate.IsOnceOnly`가 판단한다. 기억된 규칙으로 답하지 않고, 기억형 답도 저장하지 않는다.

- 실행(`ProcessExec`): omp의 bash·eval·python 등, `build_solution`
- Git 쓰기(`VcsWrite`)
- 패키지 변경
- 디버거 제어. omp의 `debug`도 포함한다. 프로그램을 시작하고, 디버그 어댑터를 작업 영역의 도구 폴더에서 찾을 수 있기 때문이다.
- 테스트 실행
- omp의 `task`. 하위 에이전트는 승인 없이 돌므로 task 승인이 그 안의 작업 전체를 승인한다.
- `computer`·`browser` 제어
- 프로젝트 정책(`.pomp/permissions.json`)을 바꾸는 요청
- omp가 작업 영역에서 읽는 엔진 구성(`.omp/`, `mcp.json`, `.claude/settings` 등)을 바꾸는 요청

목적: 기억된 편집 허용과 실행·설정 파일 변경이 이어져 확인 없는 실행이 되는 경로를 막는다.

### 작업 영역 전환

- 솔루션·폴더를 열거나 닫으면 즉시 세션 허용을 지운다.
- omp가 새 루트에서 다시 시작하거나 루트가 그대로임을 확인할 때까지 호스트 툴 호출과 omp 승인을 거부한다.
- 이전 작업 영역의 omp가 호출한 호스트 툴이 VS의 새 솔루션에 적용되지 않게 하기 위해서다.

### 응답 검증

- 타임아웃·취소·잘못된 승인 응답은 거부한다.
- 응답에는 정확한 문자열 결정 값이 필요하다. 누락이나 숫자 enum은 허용하지 않는다.
- 응답하지 않는 프롬프트 구현이 있어도 게이트는 취소·시간 초과 시점에 기다림을 멈추고 거부한다.

### 세션 허용의 범위

- 범위는 omp 프로세스 하나, 곧 omp 세션 하나다.
- 지우는 시점: 새 omp 프로세스가 연결될 때(재시작·충돌 후 재연결), 새 대화(`session/new`).
- `session/new`는 omp가 기다리는 승인 프롬프트를 먼저 거부로 풀어 준다.
- 초기화 전에 열린 대화상자의 "세션 동안 허용" 답은 그 호출에만 적용된다. 새 세션의 허용으로 남지 않는다.

### 강제 프롬프트

- omp는 두 경우에 프롬프트에 표시를 붙인다:
  - 도구 자체 정책이 요구하는 확인(예: 위험한 명령): `Reason:` 줄
  - 모델 제공자가 보낸 computer-use 안전 점검: `Provider safety checks:` 절
- `항상 묻기`와 `write` 모드에서는 항상 묻는다.
- `모두 자동`은 일반 실행 요청을 자동 허용하지만 도구별 명시적 확인 정책, 보호 폴더 확인, 공급자 안전 확인은 유지한다.
- 이런 프롬프트는 기억된 규칙으로 답하지 않는다(`canRemember=false`).
- 사용자의 "세션 동안/항상 허용" 답도 규칙으로 저장하지 않는다.
- UI는 "이번만 허용"과 "거부"만 표시한다. 호스트도 기억형 답을 "이번만"으로 낮춘다.

### 거부 메모와 호스트 거부

- 거부 메모는 호스트 툴 거부 시에만 모델에 전달된다.
- omp 승인 프롬프트에는 메모를 전할 통로가 없어 로그에만 남는다. UI는 omp 승인에서 메모 입력란을 숨긴다.
- **호스트가 스스로 한 거부**는 사용자의 답이 아니다: 시간 초과, 취소, UI 전달 실패, 승인 대기 한도 초과, 잘못된 응답.
- 이것은 `PermissionResponse.SystemReason`으로 구분한다.
- 모델에는 "사용자가 거부함"이나 사용자 메모가 아니라 호스트 거부와 그 사유로 전달한다.

### 경로와 컨텍스트 경계

- 모델이 지정하는 `read_buffer` 등의 경로는 작업 폴더 내부로 제한한다.
- 루트 아래의 기존 reparse point(junction/심볼릭 링크 등)를 거부한다.
- 사용자가 선택한 작업 루트 자체와 IDE가 제공하는 현재 문서 컨텍스트는 신뢰한다.
- 검사와 사용 사이의 경로 교체나 omp 내장 셸 도구까지 통제하는 파일시스템 샌드박스는 아니다.
- pre-edit 훅도 상태 파일 누락/읽기 실패 시 fail-open이다. bash·MCP 등을 통한 모든 변경을 막지는 않는다.
- 프롬프트 앞에 붙이는 `<vs_context>` 블록 안의 파일 내용·선택 영역·오류 설명은 데이터로 취급한다.
- 그 안의 `<vs_context`/`</vs_context` 표기는 `&lt;`로 바꾼다. 블록을 조기에 닫고 지시문처럼 보이게 만들 수 없게 하기 위해서다.

## 7. 알려진 쟁점 / 후속 결정

### 기본 단축키

| 명령 | 범위 | 기본 키 |
|---|---|---|
| `Pomp.InlineEdit` | 텍스트 편집기 | **Alt+M** |
| 코드 동작 | 텍스트 편집기 | **Shift+Alt+E/R/F/U** |
| 파일 추가 | 텍스트 편집기 | **Shift+Alt+I** |
| `Pomp.KnowledgeTag` (지식에 추가) | 텍스트 편집기 | **Alt+/** |
| `Pomp.ToggleFocus` | 전역 | **Alt+J** |
| POMP 열기 | 전역 | **Shift+Alt+Q** |
| 새 대화 | 전역 | **Shift+Alt+N** |

- 모두 한 번에 누르는 조합이다. 두 단계 코드(chord)는 쓰지 않는다.
- VSCT에는 바인딩을 두지 않는다. 도구 > 옵션 > Pomp > 일반 > 단축키 값을 시작·적용 때 DTE로 VS 키 바인딩에 넣는다(`VsKeyBindings`).
- 실제 VS 2019 바인딩 표에서 이 조합들은 전역·텍스트 편집기 범위 모두 미사용이다.
- 피하는 조합: VS가 같은 범위에서 이미 쓰이는 확장 바인딩을 조용히 버리기 때문이다.
  - Ctrl+K: 주석·서식 등의 코드 시작 키
  - Ctrl+L: 줄 잘라내기
  - Ctrl+Alt+K: 호출 계층 보기(`View.CallHierarchy`)
  - Ctrl+Alt+L/J/Q: 이미 쓰인다.

WebView2 안의 키:

- 선택·클립보드·실행 취소 등 기본 편집 키는 포커스된 WebView2에서 처리한다. VS 명령으로 다시 보내지 않는다. 채팅에서 파일 칩을 편집한 초안은 마지막 칩을 지워도 같은 입력 요소를 유지해 브라우저의 실행 취소 기록을 보존한다.
- 채팅 입력 중 `Home`·`End`는 VS 도킹 탭이 아니라 입력칸의 커서를 이동한다. 한/영·한자 전환과 IME가 처리하는 키는 WPF 메뉴 단축키로 바꾸거나 재전송하지 않는다. 오른쪽 Alt의 의미는 현재 Windows 키보드 배열을 따르며, POMP가 입력 언어나 한/영 상태를 강제하지 않는다.
- 페이지가 `host/hello.shortcuts.toggleFocus`의 조합(기본 **Alt+J**)을 직접 잡는다. Meta·AltGr는 제외하고, IME 조합·키 반복 중에는 무시한다.
- 페이지는 호스트 내부 메시지 `ui/toggleFocus`로 알리고, 호스트가 편집기로 포커스를 돌려준다.
- 채팅 페이지 자체의 단축키는 도구 > 옵션 > Pomp > 일반 > 단축키에서 바꾸며 `host/hello.shortcuts`로 페이지에 전달된다(docs/settings.md "단축키").
  - 전송 키 Enter/Ctrl+Enter
  - 보낼 대상 고르기 Ctrl+Alt+T
  - 권한 모드 고르기
  - 승인 카드 허용·거부 Alt+A/Alt+D
- Visual Studio 키(`ui/vsKey`):
  - 페이지는 아무 요소도 처리하지 않은(`defaultPrevented` 아님) keydown 중 `F1`~`F12`·`Break`(Ctrl/Alt/Shift 조합 포함)와 `Ctrl+Shift+B`를 `ui/vsKey { chord }`로 넘기고 `preventDefault`한다(`shortcuts.ts` `vsKeyChord`).
  - 넘기지 않는 키: 페이지 단축키(`host/hello.shortcuts`), 단독 `F12`(개발자 도구), `Shift+F10`(입력칸 메뉴), `Alt+F4`. IME 조합·키 반복·Meta·AltGr도 제외한다.
  - 호스트(`VsGlobalKeys`)는 그 조합에 전역(Global) 범위로 바인딩된 명령을 `IVsUIShell.PostExecCommand`로 실행한다. 키보드 옵션에서 바꾼 바인딩을 따른다.
  - 키에서 명령을 찾는 API가 없어 DTE `Commands`의 바인딩을 모두 읽어 넘기는 조합만 표로 둔다. 페이지 준비 때 200개씩 나눠 UI 입력 사이에 읽는다.
  - 표는 마지막으로 읽은 지 30초가 지난 뒤 키를 쓰면 다시 읽는다. 실행 직전에 그 명령이 아직 그 키에 바인딩돼 있고 사용 가능한지 확인한다. 두 단계 코드(chord)는 다루지 않는다.

빌드·실행 뒤 포커스(`ChatFocusKeeper`):

- VS는 디버깅을 마치며(설계 모드 복귀) 코드 편집기를 활성화한다. 실행한 프로그램 창도 그동안 앞에 온다. 채팅에서 F5를 누른 사용자가 이어서 치면 코드에 오타가 들어갔다.
- 세션 시작: 설계 모드에서 첫 `OnBuildBegin`·`OnEnterRunMode`, 또는 `Debug.Start`·`Debug.StartWithoutDebugging` 명령 실행 직전(`CommandEvents.BeforeExecute`). 프로젝트가 최신이면 빌드 이벤트가 없고 `Ctrl+F5`는 디버거 이벤트도 없어서, 명령 이벤트가 없으면 세션이 시작되지 않았다. 이때 채팅에 포커스가 있었는지 기억한다. 채팅에서 넘긴 VS 키(F5, Ctrl+F5, Ctrl+Shift+B) 10초 안에 시작했으면 채팅에서 시작한 것으로 본다. VS가 빌드 시작 전에 출력 창을 띄워 포커스를 가져가기 때문이다.
- 세션 끝: `OnEnterDesignMode`(실행 뒤), 또는 `OnBuildDone`이나 시작 명령 실행 1.5초 뒤 빌드 중이 아니고 실행 모드에도 들어가지 않은 경우(빌드만, `Ctrl+F5`).
- 복원: VS가 다시 활성 앱이고 모달 대화 상자가 없는 상태가 0.3초 이어지고, 그동안 VS가 다른 창을 활성화하지 않았으면 채팅 프레임을 `Show`하고 사용자가 마지막으로 포커스를 둔 요소(`data-pomp-last-focus`, `focusMemory.ts`)에 포커스를 준다. 없으면 `document.activeElement`, 그것도 없으면 입력창이다. WPF의 focus-within 값이 남아 있어도 첫 복원과 VS의 창 재활성화 때는 DOM 입력칸까지 명시적으로 복원한다. 표시는 글 입력칸이 받은 포커스, 사용자가 방금 누른 요소가 받은 포커스, Tab·방향키 1초 안에 받은 포커스에만 붙인다. VS가 창을 옮기는 동안 WebView2는 포커스를 여러 번 얻고 잃으며, Chromium이 포커스를 첫 요소(채팅 탭)로 옮기기 때문이다.
  - 안정된 뒤 3초가 지나면 타이머만 멈추며 복원 대상은 지우지 않는다. 사용자가 다른 편집 위치를 선택하지 않은 동안에는 `Application.Activated`와 `WindowActivated`가 복원 처리를 다시 깨운다. 늦게 창을 띄우는 `Ctrl+F5` 프로그램이나 실행 중 VS로 잠시 돌아왔다가 다시 프로그램을 종료하는 경우에도 원래 채팅 입력칸을 유지한다. 실행 시간이 길다는 이유만으로 복원을 포기하지 않는다.
- 사용자가 직접 옮긴 경우는 되돌리지 않는다.
  - VS 창 위에서 마우스 단추를 누른 채 다른 창이 활성화됨(클릭). 앞에 뜬 대화 상자("빌드하시겠습니까?", "마지막으로 성공한 빌드를 실행하시겠습니까?")의 단추 클릭은 넣지 않는다. 그 뒤 VS가 출력·오류 목록 창을 스스로 활성화하기 때문이다.
  - 모드 전환 뒤 2초 밖에서 Ctrl을 누른 채(Ctrl+Tab) 또는 채팅에서 넘긴 VS 키 1초 안에 다른 창이 활성화됨(F7 코드 보기)
  - 채팅의 `Alt+J`, 중단 모드 진입(편집기에서 디버깅)
  - 채팅을 다시 클릭하면 복원 대상이 된다.

### 메뉴 배치

- 편집기와 솔루션 탐색기 우클릭에서는 **POMP에게 질문 → 참조 복사·삽입 → POMP** 순서로 둔다.
- 질문 창에서 `Enter`는 채팅으로 보내고 `Shift+Enter`는 초안에 추가한다. `Ctrl+Enter`로 여는 수정 미리 보기는 현재 편집기에서 교체할 수 있는 범위에만 쓴다.
- 작업 대상은 활성 편집기 문맥을 대체한다. 편집기 스냅샷은 캡처·초안 전달·바구니 토큰 계산·전송 때마다 `RequireEditorRead`로 작업 영역 신뢰와 프로젝트 권한을 확인한다. 경로가 있으면 `PathGuard`로 검사한다.
- POMP 하위 메뉴 순서는 다음과 같다. 질문을 안에 중복하지 않는다.
  1. 대상 선택·관련 코드
  2. 코드 동작(설명·리뷰·고치기·테스트 작성)
  3. 파일 전체·컨텍스트·지식
  4. 에이전트·팀에게
  5. 채팅(열기·새 대화)
  6. 편집기 기능(자동완성·코드 캡션·변경 표시·책갈피 정리)
- 도구 메뉴에는 POMP 하위 메뉴를 두지 않는다. 모든 명령이 편집기 우클릭·채팅 창에 있어 중복이었다.
- Live·북마크 켜기/끄기는 메뉴 없이 단축키용 명령으로만 남는다. 채팅 입력창 위 아이콘과 같다.
- POMP 창은 VS 관례대로 보기 > 다른 창 > POMP로 연다.

### 책갈피

- 공개 API가 없다. 열린 문서의 `MARKER_BOOKMARK` 마커를 열거하는 방식으로 시작했다(열린 문서 한정).

### Live와 엔진 파일 도구

- Live(따라가기·변경 표시·책갈피)는 POMP가 버퍼에 넣은 편집을 기록한다. 호스트 도구 `edit_buffer_hashline`이 그 경로다.
- 편집 대상의 버퍼 로드와 화면 이동은 분리한다. `OpenEditTarget`은 설정과 무관하게 `OpenDocumentNoActivate`로 버퍼만 불러온다. 성공한 편집을 기록한 뒤 `EditorFollowService`가 Live 활성 상태·현재 대화·사용자 입력 상태를 확인하고 이동한다. 북마크만 켠 경우나 실패한 편집은 대상 탭을 표시하지 않는다.
- `live-edits.ts`는 엔진의 `edit`, `write`, `apply_patch`가 쓰기 전에 대상 파일의 원래 바이트를 읽는다(호출당 20개, 파일당 2 MiB 이하). `ast_edit`는 미리보기다. 범위나 글롭을 다시 탐색하지 않고 엔진이 반환한 파일 목록을 보관했다가, 그 미리보기를 적용하는 `resolve` 도구 호출 직전에 읽는다. `reject`(버리기)는 표시하지 않는다.
- 확장은 `pomp-disk-edit-hold` 숨은 확인으로 호출 ID와 경로를 전달한다(최대 3초 대기). VS는 깨끗한 열린 문서만 `IgnoreFileChanges`로 보류한다. 결과는 파일별 `pomp-disk-edit:` 알림이다. 성공하면 수정 전 바이트와 수정 직후의 SHA-256, 변경이 없거나 실패하면 해제할 ID와 경로만 보낸다. 거부된 도구는 그 턴의 `turn_end`에서 ID로 찾는다. 같은 파일을 쓰는 다른 호출의 보류는 유지되고, 응답이 사라진 보류는 2분 뒤 만료된다. 같은 스레드의 하위 에이전트도 주 대화의 채널로 알린다.
- 호스트는 대화별 도착 순서대로 작업 영역의 파일을 처리한다. 디스크가 이미 다른 결과로 바뀌었으면 앞선 호출의 것으로 표시하지 않는다. 일치하는 경우 VS의 BOM·ANSI 처리 방식으로 두 버전을 읽어 줄 단위 차이를 계산한다.
  - 깨끗한 열린 버퍼가 아직 편집 전 내용이면 차이를 실행 취소 가능한 POMP 편집 하나로 반영하고 저장됨 상태로 맞춘다. 디스크에는 다시 쓰지 않으므로 늦은 처리가 후속 편집을 덮어쓰거나 파일 인코딩을 바꾸지 않는다.
  - 편집기가 이미 새 내용을 읽었거나 파일이 열려 있지 않았으면(열고 나서) 새 내용 위에 그 차이를 이 대화의 변경으로 기록한다.
  - 겹친 보류로 깨끗한 버퍼가 더 오래된 내용이면 다시 읽어 결과와 일치하는지 확인한다. 그 사이 생긴 미저장 변경은 보존한다.
- 디스크 I/O·차이 계산 뒤 UI 스레드로 돌아오면 Live·북마크 설정을 다시 확인한다. 그 사이 둘 다 꺼졌으면 버퍼를 열거나 편집하지 않는다. 이미 잡은 파일 변경 감지 보류는 `finally`에서 반드시 해제한다.
- 언어 제한은 없다. Live의 편집기 구성 요소는 모두 `text` 콘텐츠 형식에 등록되어 있다.

### 검증 환경과 범위

- 실행 검증은 이 개발 PC의 VS 2019 16.11 실험 인스턴스(`/rootSuffix Exp`)에서 한다.
- VS 2026 패키지는 VS 2026 실험 인스턴스에 설치해 연결·메뉴를 확인한다.
- VS 2022 패키지는 빌드·패키지 내용만 확인한다. VS 2022가 설치되어 있지 않다.
- VS 2019 16.0~16.9는 현재 매니페스트 대상이 아니다. 하위 16.x 지원에는 SDK/API 재검증이 필요하다.
- 컴파일 성공은 IDE에서의 패키지 로드나 실제 모델 제공자 응답을 검증한 것과 다르다.
- 초기 Debug 패키지 하나는 VS 2026 실험 인스턴스에서 로드된 기록(ActivityLog)이 있다. 현재 빌드는 VS 안에서 실행해 보지 않았다.
- 버퍼 편집(Undo 1단계, 소스 제어의 편집 거부)과 파일 추가(레거시/CPS 프로젝트 등록)는 가짜 어댑터·격리 하네스로만 검증했다.

### 패키지 크기

- omp 실행 파일은 패키지에 넣지 않는다(§4 "엔진 버전").
- Marketplace 업로드 크기 한도는 게시 전에 확인한다.

### 툴 등록

- POMP의 프로젝트 파일 삭제 툴(`remove_project_file`)은 영구 등록 제외다.
- 남아 있는 recycle 구현의 Windows 안전성 검증 여부와 무관하게 활성화하지 않는다.
- 파일 삭제는 omp 자체의 승인 게이트가 있는 `delete` 툴을 쓴다.
- NuGet을 포함한 나머지 구현된 툴은 기본 등록에 통합했다.

### 편집 요청과 대화상자

- 편집 요청에는 승인할 때의 작업 루트를 담는다.
- VS 어댑터는 문서를 열기 전과 UI 스레드의 편집 직전에, 그것이 여전히 현재 작업 루트인지 확인한다. 현재 작업 루트는 열린 솔루션 루트, 없으면 대체 작업 폴더다.
- 편집기 캐럿·선택 위치는 편집기 뷰와 DTE 경로 모두 CR/LF 기준 줄로 준다.
- 일반 대화상자 초안은 승인 요청이 먼저 표시되어도 유지한다.
- 입력란·거부 메모는 한도를 넘으면 원문을 남기고 오류를 표시한다.
- omp 승인/대화상자 응답은 인코딩된 NDJSON 크기도 검사한다.
- 한국어 IME 조합 중 Enter는 대화상자를 제출하지 않는다(`isComposing` 및 legacy keyCode 229).

### 설계 대비 미구현·편차 (후속 작업)

| 설계 항목 | 현재 | 후속 |
|---|---|---|
| 입력창 멘션(@파일)·파일 첨부 | 구현. 요청 ID로 늦은 결과 무시, 경로 중복 제거, 개수 제한 없음 | 실제 WebView2 검증 |
| Git·테스트·출력 창·MSBuild 속성 툴 | 구현·기본 등록. 테스트 탐색에도 승인 요구 | 실제 VS 검증 |
| 권한 대화상자 Diff 미리보기 | `edit_buffer_hashline`(수정)·`add_project_file`(새 파일 전체)이 생성. inline/나란히 보기 구현. 두 모드 모두 전체 Diff 확인 후 승인 | 실제 WebView2 검증 |
| 컨텍스트 압축 "최근 3턴 원문 유지" | omp 자체 압축(토큰 기준)에 맡기고 호스트는 알림만 표시 | T10에서 재검토 |
| 1만 줄 이상 파일의 심볼 요약 | `read_buffer outline=true`, 큰 파일 에디터 컨텍스트 자동 요약 구현 | 성능 측정 재검증 |
| 토큰 미터 | 메시지가 끝날 때마다 `get_state`로 갱신. 스트리밍 중 실시간은 아님 | — |
| 네트워크 접근 설정·로그 | Block omp network tools 옵션·호출 로그 구현, 기본 허용 | 셸/MCP까지 통제하는 샌드박스 아님 |
| 주기적 하트비트 | 30초 무출력 후 get_state, 3회 무응답 후 재시작 | 실제 프로세스 검증 |
| 사용 지표(metrics) | 로컬 usage-metrics.json 구현, 외부 전송 없음 | 실제 VS 검증 |
| 라이선스, Marketplace 메타데이터 | POMP는 PolyForm Noncommercial 1.0.0. omp는 재배포하지 않는다. Publisher `momopanda123`, 무료 게시 | 실제 설치·Marketplace 업로드 확인 |
| 대화 복구 | ui/ready마다 호스트의 현재 세션 로그 재생 | 프로세스 종료 후 영구 보관 아님 |

### NuGet 변경 수명주기 (T12)

#### 조회와 준비

- `manage_nuget list`는 승인 없이 설치된 패키지를 조회한다.
- 변경은 `IPreparedHostTool`과 `IPreparedPackageChange`를 쓴다.
- 준비 중에는 다운로드나 프로젝트 변경이 없다.
- 준비 때 캡처하는 것: 대상 프로젝트의 경로·hierarchy identity·solution generation, 설치 패키지 지문.
- 승인 후 작업 루트·프로젝트 identity·패키지 지문을 재확인한다.
- 작업 입력은 승인 DTO와 분리된다. 준비된 호출은 1회만 실행되며, 거부·취소·완료 시 Dispose된다.

#### NuGet API 사용

- 호환성 때문에 VS 16.10/17.0 기준 `NuGet.VisualStudio` MEF 인터페이스를 쓴다.
- DTE 객체 조회와 MEF 서비스 취득은 UI 스레드에서 한다.
- NuGet이 자체 마샬링하는 동기 API는 백그라운드에서 호출한다.
- `GetInstalledPackages`의 obsolete 경고는 해당 파일에서 호환성 이유로 한정 해제했다. VSTHRD 분석기는 유지한다.
- 패키지 버전은 NuGet의 `IVsSemanticVersionComparer`로 검증·결과 비교한다.
- 최신 안정 버전 설치는 `IVsPackageInstaller2.InstallLatestPackage`를 쓴다.
- uninstall은 의존 패키지를 제거하지 않는다.
- 공식 API 근거: <https://learn.microsoft.com/en-us/nuget/visual-studio-extensibility/nuget-api-in-visual-studio>

#### 동시성과 실패

- 변경은 호스트 안에서 직렬화한다.
- NuGet API에는 취소 토큰이 없다. 진입 전까지만 취소하고, 시작 후에는 실제 반환을 기다린다.
- 작업 실패는 부분 변경 가능성을 명시한다.
- 외부 사용자/확장이 동시에 변경하는 경우 NuGet의 프로젝트 시스템 조정에 의존한다.
- 하지 않는 것: .csproj 직접 편집, 패키지 소스 설정 변경, 강제 롤백.
- 실제 VS 동작은 별도 검증 대상이다.

### 네이티브 CodeLens (선택)

- 별도 공급자 assembly를 CodeLens 서비스에서 로드한다.
- 공급자는 VS 안의 callback으로 적용된 옵션만 읽는다.
- `Pomp.CodeLens.Contracts`의 위치 DTO를 native details view로 전달한다.
- 네이티브 CodeLens와 POMP 장식 캡션은 `VsAdapterContext.SamePath`로 문서 경로를 비교한다. Windows에서 `/`와 `\`로 쓴 같은 경로를 구별하지 않는다.
- 사용자가 요약 버튼을 눌러야 기존 inline assistant 경로를 호출한다.
- 자동 표시/prefetch는 모델을 호출하지 않는다.
- 양쪽 VSIX가 provider와 shared contract를 참조하며 CodeLensComponent 자산을 등록한다.
- 공급자는 `CSharp`·`Basic` 콘텐츠 형식에만 등록한다. CodeLens 데이터 지점은 언어의 CodeLens 태거가 만든 descriptor에만 붙는다. Roslyn은 모든 형식·멤버에 만들지만, VS 2019의 C++ 언어 서비스(`CppCodeLensTaggerProvider`)는 단위 테스트에만 만든다. 그래서 다른 언어 파일은 옵션이 켜져 있어도 POMP 장식 캡션(`CodeCaptionFeature`)을 쓴다.

### 편집기 기능의 언어 범위

- 인라인 자동완성·질문 창(`InlineEditorFeature`)은 `code` 콘텐츠 형식에 등록한다. 레거시 언어 서비스의 형식(`C/C++` 등)은 VS 편집기가 `code`를 기반으로 만들고(`LegacyContentTypeSource`), TextMate 언어의 `code++`도 `code`를 기반으로 한다. 설정 파일과 줄 중간에서는 한 줄만 제안한다. 같은 줄 커서 뒤에 공백과 닫는 구분자 이외의 코드가 있으면 제안을 요청하거나 표시하지 않는다.
- POMP 장식 캡션(`CodeCaptionFeature`)은 `text`에 등록한다. VS에 언어 서비스가 없어 일반 텍스트로 열린 파일(Python 워크로드 없이 연 `.py` 등)도 아래 스캐너가 선언을 찾는다. 스캐너가 읽지 않는 파일(메모, 데이터)은 캡션이 없다.
- 캡션 대상은 `EditorCaptionSource`가 정한다. 작업 영역 폴더 밖의 파일(`PathGuard`)은 대상이 없다. 폴더 안에서는 이 순서로 찾는다.
  1. Roslyn 문서(C#, VB)는 구문 트리.
  2. VS가 제공하는 선언과 편집기 블록 구조(`EditorStructureDeclarations`). `IStructureTag`의 형식·멤버와 단순 접기 영역을 구별한다.
  3. 보조 분석은 `Pomp.Tools`의 `SourceDeclarations`. `read_buffer` 개요와 같은 어휘 스캐너다. `ScannedLanguage`가 파일과 첫 줄로 분석기를 고르며, 메뉴와 전송 경로는 언어를 구분하지 않는다.
- 선언 스캐너는 먼저 주석과 문자열·문자 리터럴 내용을 공백으로 지운다(`SourceMask`). 삼중 따옴표, 원시 문자열, 보간 안의 따옴표, here-doc, SQL `$$` 본문, Lua 긴 괄호도 지운다. 그 다음 문장 시작(줄 첫 토큰, 중괄호 언어는 `;`·`{`·`}` 뒤)에서 언어별 선언 패턴을 맞춘다. 본문 끝은 언어마다 다르다.
  - 중괄호 언어: 맞는 닫는 중괄호. 본문 없는 선언(`;`로 끝나는 프로토타입, 줄바꿈으로 끝나는 Kotlin·Swift·Go·Scala 선언)은 문장 끝. `=`·`=>` 식 본문은 식의 끝.
  - Python·F#·Scala 3: 들여쓰기 블록.
  - Ruby·Lua: 짝이 맞는 `end`. Objective-C `@interface`·`@implementation`: `@end`.
  - SQL: 배치 구분자(`GO`, `/`, `DELIMITER`), 그다음 가장 바깥 `BEGIN … END`, 그다음 첫 `;`.
- 대상의 줄·시작·길이는 선언 첫 토큰(특성·어노테이션·데코레이터 제외)부터 본문 끝까지다. 이름공간, 본문 없는 C++ 형식 선언(`class Foo;`), 본문이 닫히지 않는 선언은 대상이 아니다. 키워드 없이 선언하는 언어(Java, Dart, Objective-C의 C 함수)는 함수 안에서 선언을 찾지 않는다. 호출과 구별할 수 없기 때문이다.
- 질문 범위는 직접 선택을 우선하고 자동 선택은 가장 안쪽 멤버, 공백을 뺀 현재 줄 순이다. 파일 구조의 다른 후보는 사용자가 선택한다. 관련 코드는 기능별 제공자로 조회하고 텍스트 검색을 의미상 참조로 대체하지 않는다.
- 캡션은 선언 첫 줄(C#·VB는 특성 아래의 시그니처 줄)의 코드와 Live 단추 오른쪽에 겹쳐 그린다. 줄 바꿈 설정과 관계없이 편집기 공간을 예약하지 않아 커서 이동, 선택 영역, 줄 높이와 가로 스크롤 범위가 그대로 유지된다. 잘린 요약은 그 위에서 휠로 좌우로 움직이거나 클릭해 전체 문장을 읽는다. 표시할 공간이 부족하면 선언의 빠른 정보에서도 열 수 있다.
- 같은 시각적 줄에 Live `+`/`−` 단추나 충돌 문구가 있으면, 캡션은 그 장식의 실제 측정된 오른쪽 끝에서 16 DIP 뒤에 놓는다. Live 표시·위치·충돌 상태가 바뀌면 텍스트 편집이 없어도 캡션 배치를 갱신한다. 왼쪽 여백에 둔 Live 표시는 줄 끝 공간을 차지하지 않는다.
- 캡션·네이티브 CodeLens·인라인 완성/편집은 `PompServices.ActiveSession`을 요청 시작 시 잡아 사용한다. `Session`은 대화 호스트이므로 `IInlineAssistant`로 캐스팅하거나 기능 지원 여부를 검사하지 않는다.
- 편집 중에도 캡션은 그대로 둔다. 버퍼가 바뀌면(`ChangedHighPriority`, 편집기 레이아웃보다 먼저) 대상을 새 텍스트로 옮긴다. 선언 줄의 텍스트가 바뀐 대상은 받은 요약을 버리고 `AI 설명` 버튼으로 돌아간다. 본문이 지워진 대상은 없앤다. 요약을 기다리는 동안 다른 곳을 편집해도 요청은 취소되지 않고, 도착한 요약은 옮겨진 같은 선언에 붙는다. 350ms 뒤 다시 찾은 대상은 질의한 줄 범위만 바꾼다. 버퍼와 맞지 않는 결과(Roslyn이 편집을 아직 반영하지 않음)는 적용하지 않고 다시 묻는다.
- 질의 범위는 3000줄 이하 파일이면 파일 전체, 더 길면 보이는 화면과 그 위아래 한 화면씩이다. 스크롤로 화면에 들어오는 선언에도 캡션이 이미 있다.

## 8. 에이전트·팀 구현 계약

이 장은 에이전트·팀 기능의 구현 계약이다. 바꿀 때는 이 장을 먼저 고친다.
사용 안내는 `docs/agent-teams.md`에 있다. 메시지 형식은 `docs/ui-protocol.md`의 "Agents and teams"와
"Conversation partners, command queue and agent run history"에 있다. 이 장은 그 두 곳과 §4 "에이전트·팀과 컴퓨터 사용"에 없는 규칙을 모은다.

### 8.1 역할 파일

**탐색 순서**

| 순서 | 위치 |
|---|---|
| 1 | `~/.omp/agent/agents/*.md` (사용자) |
| 2 | `<작업 영역>/.pomp/agents/*.md` (프로젝트) |
| 3 | 확장 패키지의 `agents/` |
| 4 | 엔진 내장 역할: task, developer, sonic, scout, reviewer, security-reviewer |

- 이름이 겹치면 앞의 것이 이긴다. `Role.scope`는 `project`, `user`, `bundled`, `extension` 중 하나다.
- `.claude/agents`와 `.agents/`는 읽지 않는다.
- 엔진은 `task`를 실행할 때마다 역할 파일을 다시 읽는다.
- 프로젝트 역할은 `.pomp/local/engine-plugin/agents/`에 복사해 omp `--plugin-dir`로 넘긴다.
- omp는 플러그인 폴더를 사용자 폴더 다음에 읽는다.
- `.pomp`를 그대로 넘기면 `.pomp/skills`와 `.pomp/commands`까지 엔진 스킬·명령으로 읽힌다. 그래서 역할 파일만 복사한다.
- 이전 버전이 `<작업 영역>/.omp/agents`에 둔 역할은 처음 쓸 때 옮긴다. 같은 이름이 이미 있으면 옮기지 않는다.
- `.pomp/agents/*.md`는 `/recipe`로도 불러올 수 있다.

**앞머리(YAML)**

| 키 | 규칙 |
|---|---|
| `name` | 필수. 영문 소문자·숫자·`-`, 2~40자. `main`, `sub`는 금지 |
| `description` | 필수. 1,000자까지. 모델이 이 에이전트를 언제 쓸지 판단하는 글 |
| `pomp-title` | 40자까지. 화면 표시 이름이고, 없으면 `name`을 보인다 |
| `pomp-job` | 80자까지. 맡은 일 |
| `model` | `provider/id` 또는 `@smol` 같은 역할. 목록이면 대체 순서다. 생략하면 채팅 모델 |
| `thinking-level` | 생략하면 자동. 그 밖에 낮음·보통·높음·최대 |
| `tools` | 도구 목록. 주면 엔진이 `yield`를 자동으로 더한다. 생략하면 모든 도구 |
| `pomp-tools-preset` | `tools`를 가져온 프리셋의 ID. 프리셋은 `~/.pomp/tool-presets.json`에 있다. 프리셋을 저장하면 POMP가 `tools` 줄을 고친다. 다른 프로젝트의 역할은 그 프로젝트에서 엔진을 시작할 때 고친다. 이 PC에 없는 ID면 `tools`를 그대로 둔다. 엔진은 `tools`만 읽는다 |
| `spawns`, `output`, `blocking`, `autoloadSkills` 등 | 엔진 키. 편집 창은 쓰지 않고 그대로 보존한다 |

- `pomp-`로 시작하는 키는 POMP 화면용이다. 에이전트 실행에는 쓰이지 않는다.
- 엔진은 알 수 없는 키를 무시한다. POMP는 편집할 때 알 수 없는 키를 그대로 둔다.
- 엔진 내장 역할 이름은 그 역할을 편집해 만든 파일만 쓴다.

**제한과 매핑**

| 항목 | 규칙 |
|---|---|
| 지시 본문 | 24,000자 |
| 파일 | 64 KiB |
| 역할 개수 | 제한 없음. 목록이 화면 메시지 하나를 넘으면 앞부분만 보내고 빠진 수를 알린다 |
| 도구 범위 `all` | `tools` 키 없음. 화면은 기본 제공 프리셋 **기본** |
| 도구 범위 `readOnly` | `read, find, grep, glob, lsp, yield`. ACP에서는 `AcpToolPolicy`가 CLI와 VS의 읽기 전용 도구를 허용한다. 화면은 기본 제공 프리셋 **읽기 도구** |
| 도구 범위 `custom` | 그 밖의 목록. 화면은 "직접 지정 도구"로 보이고 VS에서 고친다 |
| 모델 선택 | 채팅 모델과 같게는 키 생략, 엔진 역할(`@smol`, `@slow`, `@task`, `@plan`, `@commit`, `@vision`), 특정 모델은 계정 모델 목록에서 검색 |

새 역할 템플릿은 설계자, 구현자, 리뷰어, 테스터, 문서 작성자, 탐색자다.

**쓰기**

- 사용자가 저장을 누를 때만 쓴다. 쓰기는 원자적이다.
- 대상 폴더 밖 경로, 링크, 재분석 지점은 거부한다.
- 다른 곳에서 바뀐 파일은 `expectedHash`가 다르면 거부한다. 페이지는 다시 읽고 저장한다.
- 삭제는 화면에서 확인을 받은 뒤 한다.
- POMP가 만들지 않은 파일도 편집·삭제할 수 있다.

**엔진 내장 역할 편집**

- 편집 창은 엔진이 정의한 내용으로 열린다. 지시문·도구·모델은 `omp agents unpack`으로 받는다.
- 저장하면 같은 이름의 역할 파일이 생기고, 엔진은 내장 역할 대신 그 파일을 쓴다.
- 편집 창이 다루지 않는 출력 형식, `spawns` 등은 엔진 정의를 그대로 옮겨 적는다.
- 그 파일을 삭제하면 내장 역할로 돌아간다.

**omp가 실행하지 않는 역할**

- omp는 POMP에서 끈 내장 역할과 Antigravity 모델을 모른다. `role-guard.ts`가 `before_subagent_spawn`에서 두 역할의 실행을 막는다. 모델을 바꿔 부르는 호출도 확인한다.
- 이 가드는 **POMP 확장 불러오기**를 꺼도 불러온다.

### 8.2 팀 파일과 팀 실행

기본 제공 `code-delivery`는 `developer`의 구현 결과를 `reviewer`에게 넘기는 일반 `pipeline` 팀이다. 사용자 범위에 한 번만 추가하고, 기존 파일·사용자 편집·삭제를 존중한다. 프로젝트 팀의 우선순위와 실행 절차는 다른 팀과 같다.

**파일**

| 범위 | 위치 |
|---|---|
| 이 프로젝트 | `<작업 영역>/.pomp/teams/<id>.json` |
| 내 모든 프로젝트 | `%APPDATA%\Pomp\teams\<id>.json` |

```json
{ "id": "feature-dev", "title": "기능 개발팀", "goal": "요청한 기능을 설계·구현·검토·테스트까지",
  "members": ["architect", "implementer", "reviewer-strict", "tester"], "mode": "lead",
  "instructions": "공통 지시", "membersOnly": true, "isolation": false }
```

| 키 | 규칙 |
|---|---|
| `id` | `name`과 같은 규칙 |
| `title` | 40자까지 |
| `goal` | 400자까지 |
| `members` | 역할 `name` 2개 이상, 상한 없음. 중복 금지. 지금 찾을 수 있는 에이전트만 |
| `mode` | `lead`(기본), `parallel`, `pipeline` |
| `instructions` | 8,000자까지 |
| `membersOnly` | 불리언, 기본 켬 |
| `isolation` | 불리언, 기본 꺼짐. §8.11 |
| 파일 | 32 KiB까지 |

**진행 방식**

| `mode` | 동작 |
|---|---|
| `lead` | 토론. 모든 구성원이 나란히 일하며 제안과 이견을 `team_message`로 주고받고 각자 결론을 보고한다. 리드를 따로 두지 않는다 |
| `parallel` | 모든 구성원이 나란히 일하며 각자 답한다. 겹치는 부분만 `team_message`로 조율한다 |
| `pipeline` | 목록 순서로 진행하고 앞 결과를 다음 구성원에게 넘긴다 |

**보내기**

1. 페이지는 입력창의 보낼 대상 칩에서 고른 팀을 `chat/send.team`으로 보낸다.
2. 호스트는 팀을 확인하고 팀 파일을 다시 읽는다. 제한과 경로도 다시 검사한다.
3. 호스트는 팀 안내와 사용자 메시지를 함께 보낸다. 편집기 컨텍스트, 첨부, 그 팀에 체크한 지식(§8.9)도 붙는다.

팀 안내에 들어가는 내용:

- 목표(비어 있으면 그 줄은 없다), 진행 방식, 팀 공통 지시, 구성원의 이름·맡은 일·모델, 작업 위치 규칙
- `run_team`을 불러 구성원의 보고를 그대로 전하고 그 일을 다시 하지 말라는 지시

메인 대화는 팀원이 아니다. 메인 대화의 중간 텍스트와 추론을 팀 이름으로 게시하지 않으며, 승인 거부나 중단을 구성원 답변으로 처리하지 않는다.

안내 블록은 `<!-- pomp-team:<id> -->`로 시작하고 `<!-- /pomp-team -->`로 끝난다.
채팅은 이 블록을 접어 "팀: 기능 개발팀" 같은 카드로 보인다.

**`membersOnly`**

- 켜져 있으면 그 팀 실행 중에는 확장이 구성원이 아닌 에이전트를 띄우지 못하게 막는다. 기간은 그 턴이 끝날 때까지다.

**거부**

- 프로젝트 정책(`.pomp/permissions.json`)에 저장된 `requireReviewedEdits: true`는 팀 실행을 거부하고 이유를 보인다. 읽기 전용 팀 요청은 실행한다.

**엔진 사실**

- `task` 도구: `{ context, tasks: [{ name?, agent, task }] }`에 그 밖의 필드가 더 있다. 기본으로 동시 32개다. POMP는 깊이를 1로 둬서(`task.maxRecursionDepth: 1`) 메인 대화만 쓴다. 결과는 부모에게 돌아온다.
- 팀 발언은 호스트가 전달한다. `team_message`의 수신자는 함께 일하는 팀원의 이름이다. 구성원 한 명은 모두 6번, 한 팀원에게는 2번까지 보낼 수 있다. 팀 메시지는 파일 쓰기 권한을 부여하지 않는다.
- `team_message`는 승인 없이 쓴다. 사용자나 프로젝트의 omp 설정(`tools.approval.team_message`)에 값이 있으면 그 값을 따르고, 프로젝트 정책의 거부 규칙도 따른다. 정책 파일이 있어도 허용 규칙은 필요 없다.
- 작업자(팀 구성원, Ultra 작업자)는 대화에서 끈 도구를 쓰지 못한다. 끈 MCP 서버에는 연결하지 않고(`disabledExtensions`의 `mcp:<서버>`), 연결되더라도 `native-worker.ts`가 호출을 막는다.
- 토론·동시 팀의 구성원은 동시에 32명까지 함께 일한다. 아직 시작하지 않은 구성원에게 보낸 발언은 그 구성원의 작업 지시에 들어간다. 받지 못한 발언은 팀 탭과 기록에 남지 않는다. 이미 끝난 구성원에게 보내면 오류를 돌려준다.
- 팀 탭은 실제로 전달된 구성원 간 발언과 결과를 작성자별로 표시한다. 다른 탭에서 팀을 선택해 보냈다면 보낸 탭에는 전달된 구성원 결과만 작성자와 함께 돌아간다.
- 하위 에이전트의 목록, 대화, 진행 상황은 읽을 수 있다.
- 엔진에는 하위 에이전트 하나를 직접 띄우거나 멈추는 명령이 없다. 엔진 자체의 멈춤은 전체 중지뿐이다. 개별 중지는 §8.12.
- POMP 확장은 하위 에이전트 세션에도 붙는다. 확장은 하위 에이전트를 띄우기 전에 막을 수 있다.

**팀 없이 일 나누기**

- 확장(`extensions/delegation.ts`)은 메인 에이전트의 시스템 프롬프트에 고정된 안내 한 절을 더한다.
- 안내 내용: 독립된 일을 `task`로 하위 에이전트에게 나눌 때, 각 할당에 담을 것, 결과를 VS에서 합치는 방법.
- 글이 세션 안에서 바뀌지 않으므로 프롬프트 캐시를 깨지 않는다.
- 사용자가 시작한 팀 실행은 팀 규칙(`extensions/teams.ts`)을 따르고, 이 안내는 그 규칙에 양보한다.
- Ultra에서는 이 절 대신 Ultra 안내를 붙이고 호스트 툴 `delegate_task`·`task_status`·`task_cancel`을 켠다. 작업자의 역할과 모델은 사용자가 정한 서브모델 줄만 따른다. 모델이 역할을 고르는 인자는 없고, 안내문에 줄 목록을 적는다. 메시지에서 `@[agent:…]`·`@[team:…]`로 부르지 않은 omp `task`는 막고, Antigravity 자체 하위 에이전트는 항상 막는다. 팀 턴과 `task` 도구를 끈 대화에서는 켜지 않는다.

### 8.3 한 에이전트에게 보내기

| 대상 | 필드 | 동작 |
|---|---|---|
| 새 일 | `chat/send.agent` = 역할 `name` | 그 에이전트의 대화 탭이 메시지를 일반 메시지로 받아 실행한다(릴레이) |
| 이어 보내기 | `chat/send.agentInstance` = 실행 중인 하위 에이전트 id | 이 대화의 실행 중인 구성원에게 직접 메시지를 전한다. 화면에서는 고를 수 없고, 예전에 이렇게 보낸 메시지를 다시 실행할 때만 쓴다 |

**새 일**

- 호스트는 역할과 정책을 확인한 뒤 받는 상대의 탭(없으면 화면을 바꾸지 않고 뒤에서 연 탭)에 메시지를 그 탭에서 입력한 것처럼 넣는다. 보낸 대화의 엔진에는 아무것도 가지 않는다.
- 보낸 대화에는 `chat/relaySent`(상태 포함)가 남고, 받는 탭의 턴이 끝나면 `chat/relayResult` 하나(최종 답만, 8,000자까지)가 남는다. 기록은 엔진 사용자 지정 메시지 `pomp-relay`로 대화에 저장되어 다시 열어도 복원된다.
- 팀 대상도 같은 경로다. 팀 탭이 `/pomp-team`으로 실행한다.
- 엔진 내장 역할도 대상이다.

**이어 보내기**

- 호스트는 그 id가 현재 대화의 **실행 중** 작업인지 확인한다. 완료·실패·중단된 작업은 대상이 아니다.
- 메인 모델을 호출하지 않고 omp `steer_subagent` RPC로 전한다. 엔진의 수락은 `chat/subagentAccepted`이고 완료 응답이 아니다.
  Codex 네이티브 턴이면 지원하지 않는 진행 중 조향 대신 해당 턴 다음의 `followUp`으로 전달한다.
- 전달을 거부하거나 실패하면 `chat/turnStarted`와 `chat/turnEnd`의 오류로 표시한다.
- `requireReviewedEdits: true`는 직접 전달도 거부한다.

**공통**

- 대상은 한 번에 하나다. `team`, `agent`, `agentInstance` 중 하나만 쓴다.
- `requireReviewedEdits: true`인 프로젝트에서는 거부한다. 읽기 전용 팀 요청은 예외다.
- 메인·새 역할·팀 대상 메시지는 응답 중 호스트 대기열에 넣는다(§8.8). 지금 바로 전하려면 `/steer`나 대기열의 지금 보내기를 쓴다(§3 "조향").
  기존 실행 중 구성원 대상의 직접 전달은 이 메인 대기열을 거치지 않는다.

**입력 경로**

- 보낼 대상 칩: 선택 없음, 팀, 에이전트
- `@` 목록에서 고른 역할과 팀은 본문 멘션이다. 여러 개를 넣어도 전달 대상과 파일 바구니는 바뀌지 않는다.
- 채팅 화면의 기본 명령 `/agent 이름 메시지`, `/team id 메시지`
- 에이전트 탭의 "메시지" 버튼

**대상 목록 순서**

- 어느 탭에서나 한 메시지의 대상을 바꿀 수 있다.
- 맨 위 **선택 없음**은 한 메시지 대상을 해제한다. 다음 메시지는 현재 대화로 이어 보낸다.
- 그 아래에 팀과 에이전트를 각각 이름순으로 표시한다. 실행 중인 구성원은 목록에 넣지 않는다.
- 지금 대화의 상대는 목록에서 뺀다.

### 8.4 승인과 작업 카드

- 하위 에이전트는 승인 창 없이 모두 자동 승인으로 돈다. 권한 경계는 부모의 `task` 호출 승인이다.
- 사용자의 도구별 정책에서 `deny`는 하위 에이전트에서도 지켜진다. `prompt`는 하위 에이전트에서 거부된다.
- 그래서 `task` 승인은 기억하지 않고 호출마다 묻는다. §6 "매번 확인하는 요청"을 본다.
- 승인 창에 구성원별 할당을 모두 보인다.
- 읽기 전용 에이전트로만 짠 팀은 파일을 바꾸지 않는다.

**작업 카드**

- 채팅의 해당 `task` 카드와 에이전트·팀 대화 상대 탭에 구성원별 상태, 도구 수, 시간, 최근 도구를 보인다.
- 구성원은 `parentToolCallId`로 호출 카드에 붙인다. 해당 카드가 없는 현재 구성원만 접을 수 있는 진행 줄에 나온다.
- 구성원 대화 보기는 읽기 전용이다. 최근 40개 메시지이고 글자 수 제한이 있다.
- 토큰, 비용, 모델은 엔진의 진행 데이터에 있지만 구성원 줄의 표시 항목은 아니다.
- 구성원 줄의 **중지**는 그 구성원만 멈춘다(§8.12). 채팅 입력창의 중지는 전체 응답을 멈춘다.

### 8.5 컴퓨터 사용 보충

§4 "에이전트·팀과 컴퓨터 사용"의 경계와 옵션에 더하는 규칙이다.

**설정 위치**

실제로 켜고 끄는 곳은 대화마다다. 허용 여부와 엄격함은 전체 설정 한 곳이다. 에이전트·팀은 고정 규칙이다.

| 단위 | 무엇 | 기본 |
|---|---|---|
| 전체 설정: 도구 > 옵션 > Pomp > 일반 > 컴퓨터 사용 | 컴퓨터 사용: 사용 안 함 / 대화마다 켜기 | 대화마다 켜기 |
| | 브라우저 제어. 다시 시작할 때 적용 | 끔 |
| | 화면 보기(캡처·창 목록)도 매번 확인 | 끔 |
| | 여러 대화에서 동시에 화면 제어 | False |
| 대화 | 채팅 입력창의 화면 입력 제어 버튼(Live 오른쪽). 기본은 PC 전체에서 한 대화만 | 꺼짐. 엔진 재시작 때 꺼짐 |
| 에이전트·팀 | 하위 에이전트는 승인 창을 띄울 수 없으므로 화면·브라우저 제어 금지. 팀에서는 메인 대화만 승인받고 쓴다 | 고정 |

**엔진 사실**

- POMP는 엔진 내장 컴퓨터 사용 대신 호스트 `computer` 툴을 쓴다(§4 "컴퓨터 사용").
- 하위 에이전트 설정은 부모 값을 그대로 읽는다.
- 엔진의 브라우저 제어는 기본 켜짐이고 실행 중에 바꾸는 명령이 없다. 다시 시작해야 적용된다.

**POMP의 시작 설정**

- 오버레이는 컴퓨터 사용을 항상 끈 채로 시작한다(`computer.enabled: false`).
- `browser.enabled`는 옵션 **브라우저 제어**를 따른다. 옵션 기본은 끔이라 엔진 기본값은 쓰이지 않는다.
- 네트워크 도구 `browser`가 거부되어 있으면 옵션과 관계없이 끈다.
- `모두 자동`은 화면 입력 제어를 직접 켠 대화에서만 일반 화면 입력 요청을 자동 승인한다. 다른 대화, 명시적 승인 정책, 공급자 안전 확인, 브라우저 승인에는 적용하지 않는다.

**대화 버튼**

- 입력창의 Live 버튼 오른쪽에 같은 크기의 아이콘 버튼(`computer-toggle`, 화면 아이콘)이 있다. 켜져 있으면 눌린 모양이다.
- 켤 때 입력창 위에 "이 대화에서 화면 입력 제어를 켤까요?"와 [취소 / 켜기]가 뜬다.
- 토글은 모델 호출 없이 켜고 끄고 결과를 확인한다. 응답 중에도 바로 켜고 끈다.
- 다른 대화가 가지고 있으면 버튼이 눌리지 않고 툴팁이 "다른 대화에서 사용 중: 이름"이다. 놓이면 바로 다시 누를 수 있다(§4 "한 PC 한 대화").
- 입력창에서 친 `/computer`는 같은 버튼을 누른 것과 같다. 사용 안 함이면 VS 상태 표시줄에 쓸 수 없다고 알린다.
- 입력창 배경의 오른쪽 클릭 메뉴(보일 버튼)에서 숨길 수 있다. 숨겨도 `/computer`는 동작한다.
- 옵션이 사용 안 함이면 버튼을 숨긴다.

**상태 파일**

- 호스트는 `POMP_STATE_DIR/computer-state.json`을 원자적으로 쓴다: `{ sessionId, desktop, browser, updatedAt }`.
- 확장의 판정 규칙은 §4 "하위 에이전트와 화면 제어 경계"에 있다.
- 확장은 매 턴 이 파일을 다시 읽어 메인 대화의 화면·입력 제어 안내를 붙일지 정한다. 규칙은 §4 "컴퓨터 사용"에 있다.

**한계**

- 샌드박스가 아니다. 승인된 명령(bash 등)은 원래 권한으로 돈다.
- 화면 정보는 신뢰할 수 없는 입력이다.

### 8.6 채팅 화면 규칙

**하위 화면과 목록**

- 하위 화면 칩은 항목 수를 보인다. 0개여도 흐린 채 누를 수 있다.
- 사용자가 고르지 않았고 현재 화면이 비어 있으면 항목이 있는 첫 화면으로 간다. 직접 고른 화면은 이 대화 동안 유지한다.
- 목록은 열 이름이 있는 표다. 스위치, 배지, 줄 끝 아이콘, 검색, 20개씩 페이지가 있다.
- 빈 목록은 열 이름과 빈 줄만 보인다. 안내 문구는 두지 않는다.
- 카드 머리의 생성 버튼과 파일 기반 자료의 새로 고침은 목록이 비어 있어도 남긴다.

**에이전트 탭**

| 하위 화면 | 동작 |
|---|---|
| 역할 | 만들기·편집·삭제·메시지. 엔진 내장 역할은 편집·복제. 맨 위의 POMP는 그림과 `APPEND_SYSTEM.md` 지시만 편집하고 삭제는 없다 |
| 팀 | 만들기·편집·삭제·메시지 |
| 조언자 | 기본 제공 코드 검토·테스트 검토와 직접 만든 조언자를 대화별로 켜고 끄기. 편집한 설정은 `WATCHDOG.yml`에 저장 |

**기록 탭**

| 하위 화면 | 동작 |
|---|---|
| 에이전트 · 팀 | 작업 영역의 요청과 이 대화의 작업기록. 위임한 작업의 진행 상황 확인, 작업별 중지, 끝난 기록 개별·전체 삭제. 에이전트 탭에서 역할의 진행 건수를 누르면 담당 작업만 표시 |

기록 탭의 숫자는 이 대화에서 실패하거나 중단된 백그라운드 에이전트 작업 중 아직 보지 않은 수다. 그 작업이 보이는 화면을 열면 사라진다.

작업 탭의 **자동화**는 이벤트 규칙(알림·채팅·새 대화·워크플로, 이벤트·일정·직접 실행)과 프로젝트 훅을 한 표(자동화 규칙)와 실행 기록으로 다룬다. 일정은 대화 호스트가 30초마다 확인한다. 워크플로는 새 대화에 저장된 작업 목록을 적용한 뒤 시작한다([UI 프로토콜](ui-protocol.md#event-rules-between-agents-and-teams)).

- 실행 안전은 실행 탭의 세션이 지킨다. 규칙의 권한(읽기만 · 권한 모드 따름)은 omp 승인, 대화형 터미널, VS 도구 승인 앞에서 권한 모드보다 먼저 거절하고, 토큰 한도는 끝난 어시스턴트 메시지마다 확인해 넘으면 중지 버튼과 같은 경로로 멈춘다. 사용자가 그 탭에 직접 보내면 풀린다.
- 시간당 실행·하루 토큰, 30분 승인 대기 중지, 3번 연속 실패 시 끄기, 권한 모드 따름 실행 중의 IDE 이벤트 보류는 대화 호스트가 맡는다.

- 채팅의 작업 카드에서도 실행 상태를 보고 개별 작업을 중지할 수 있다.
- 별도의 실행 기록 관리 화면은 두지 않는다.

**입력창과 문구**

- 입력창 아래에는 권한 모드, 보낼 대상, 모델, 추론 단계가 있고 오른쪽에 Persistent, Fast, 제안 아이콘이 있다. 화면 입력 제어는 입력창 위 줄의 Live 버튼 오른쪽 버튼이다.
- 문구는 15개 언어(i18n)다. 색은 POMP 테마 변수만 쓴다.
- 설정 분류와 항목도 POMP 언어를 따른다. 옵션 페이지 이름(일반/General)은 VS 표시 언어를 따른다.

**대화 목록 패널**

- 세션 탭은 없다. 대화창 상단 세션 메뉴와 겹치기 때문이다.
- 상단 ▾가 대화 목록 패널을 연다. `/sessions`도 이 패널을 연다.
- 패널은 지금 탭의 대화 목록이다. 해당 에이전트나 팀과 나눈 대화만 보인다. 검색과 그 목록 전체가 있다. 행은 제목, 시각, 메시지 수를 보인다.
- 행을 누르면 그 대화를 지금 탭에서 연다. 탭은 그대로이고, 전에 보던 대화는 그 탭의 목록에 남는다. 현재 대화는 체크 표시이고 버튼이 아니다. 응답·승인 중에는 열 수 없다.
- 행의 ⋯ 메뉴: 미리보기는 그 행 바로 아래에 펼치고 접는다. 이름 바꾸기는 현재 대화만 된다.
- 삭제는 확인 뒤 대화 파일을 휴지통으로 옮긴다. 현재 대화를 지우면 먼저 지금 탭에서 새 대화를 시작한다.
  - 끝난 하위 에이전트는 후속 메시지를 받으려고 엔진이 7분(`task.agentIdleTtlMs`) 동안 살려 두며, 그동안 대화 자료 폴더의 기록 파일을 열어 둔다. 그래서 하위 에이전트를 쓴 대화는 바로 지울 수 없었다(공유 위반). omp 확장 `conversation-leave.ts`가 메인 대화가 바뀔 때(새 대화·포크·다시 열기) 떠나는 대화의 유휴 하위 에이전트를 엔진의 park로 바로 쉬게 한다. 기록 파일이 닫히고, 그 대화로 돌아오면 필요할 때 되살아난다. 실행 중인 하위 에이전트는 건드리지 않는다.

### 8.7 메시지 보충

`docs/ui-protocol.md`에 더하는 필드 규칙이다.

```
Role { name, title, job, description, instructions, model?, thinkingLevel?, tools: 'all' | 'readOnly' | 'custom',
       scope: 'project' | 'user' | 'bundled' | 'extension', file?, hash?, editable, error? }
Team { id, title, goal, members: string[], mode: 'lead' | 'parallel' | 'pipeline', instructions, membersOnly, isolation,
       scope: 'project' | 'user', file, hash, missing: string[], error? }
```

- `agents/state`: `{ root, roles: Role[], teams: Team[], diagnostics: string[] }`.
- `TeamImportPreview.roles[].status`의 `existing`은 템플릿에 없지만 이 PC에서 찾은 역할이다.
- 가져오기는 `problems`가 비어 있고 충돌이 없을 때만 된다.
- `chat/send`의 대상을 호스트가 찾지 못하면 보내지 않고 오류로 끝낸다.
- `computer/state`: `{ policy: 'off' | 'perConversation', browser, confirmReads, desktop, pending, available, acpScope?, message?, ownerElsewhere? }`. `ownerElsewhere`는 PC의 다른 대화가 가지고 있을 때 그 이름이다.
- `computer/set { requestId, desktop, acpScope? }`은 `computer/reply { requestId, ok, error? }`로 답한다. ACP 대화는 현재 연결의 `acpScope`를 함께 보낸다.

### 8.8 대화 탭, 대기열, 기록

**대화 탭**

- 채팅 상단에는 열린 에이전트·팀 탭만 있다. 각 탭은 별도 대화다. POMP도 일반 에이전트이며 마지막 탭 외에는 닫을 수 있다.
- `PompConversationHost`가 열린 채팅마다 별도 `PompSession`과 omp 엔진을 관리한다. 탭을 바꾸면 채팅 UI만 해당 엔진에 연결하고 그 대화의 기록을 표시한다. 다른 채팅 엔진의 작업은 계속된다.
- 여러 채팅이 동시에 응답·백그라운드 작업을 진행할 수 있다. 워크플로 카드의 명령은 현재 채팅 UI가 아니라 명시한 작업 영역과 세션의 엔진으로 보낸다.
- 역할·팀의 "메시지", `+` 목록, 메시지 없는 `/agent 이름`, `/team id`는 그 상대의 탭을 연다. 이미 열린 탭이 있으면 그 탭으로 간다. 없으면 그 상대의 가장 최근 대화로 탭을 열고, 대화가 하나도 없으면 새 대화(빈 기록)를 시작한다.
- ×는 탭만 닫는다. 대화는 그 상대의 대화 목록에 남는다. 지금 탭을 닫으면 옆 탭으로 이동한다.
- 탭은 상대가 아니라 세션 ID로 식별한다. 같은 상대와 대화하는 탭이 여러 개여도 각 탭의 초안, 첨부, 응답과 중단 요청은 분리한다.
- 대화 머리의 `+` 또는 `/new`는 같은 상대의 새 대화를 시작한다. 현재 엔진에 끝나지 않은 작업이 있으면 기존 탭을 유지하며 새 엔진에서 시작한다.
- 메시지를 보내지 않은 대화는 엔진이 파일로 남기지 않는다.
- 저장: `<작업 영역>\.pomp\local\chat-tabs.json`(ui-protocol "Conversation tabs"). 대화 상대와 열린 탭 순서, 선택한 탭을 둔다. VS를 다시 시작하거나 페이지를 다시 읽어도 남는다.

**채팅별 워크플로**

- `conversation/tabsState`의 `root`와 `plans`가 현재 작업 영역에서 실행 중인 각 채팅 엔진의 계획 요약을 전달한다. 작업 수가 0인 계획도 포함하고, 닫히거나 교체된 엔진과 아직 불러오지 않은 과거 기록은 포함하지 않는다.
- 계획 본문·리비전은 각 `PompSession`에 독립적으로 유지한다. 백그라운드 엔진도 계획·준비 상태·진행 상태가 바뀌면 요약을 갱신한다. 동시 게시에서 뒤늦게 완성된 이전 요약은 버린다.
- 작업 › 진행은 계획 선택을 채팅 선택과 별도로 유지한다. 페이지 조회·편집·실행·이어가기·중단은 `root`와 `sessionId`로 소유 엔진에 전달하며, 없는 대화는 거부한다. 현재 채팅으로 대신 전달하지 않는다.
- 각 엔진의 기존 리비전 검사·실행 중 편집 제한·명령 대기열을 그대로 적용한다. 백그라운드 요청 결과도 요청한 페이지로 직접 보내고, 작업 영역이나 페이지가 바뀌면 이전 결과를 버린다.

**한 메시지 대상**

- 대상 칩과 메시지가 붙은 `/agent`, `/team`은 어느 탭에서나 쓰고 그 메시지에만 적용한다. 그 상대의 탭 대화에서 실행되며(릴레이, §8.3), 보낸 대화는 방해받지 않는다.
- 칩은 평소 `보낼 대상`이고, 다른 대상을 골랐을 때만 그 상대를 보인다. 지금 탭의 상대 자신은 칩에 나오지 않는다.
- POMP도 다른 에이전트처럼 역할 이름으로 선택한다. 현재 상대와 같은 에이전트에게 보내면 현재 탭에서 답한다.
- `/goal`은 에이전트 탭에서 쓴다. 편집기 동작은 명령을 실행한 세션에 귀속된다.
- 워크플로의 **이어가기** 요청은 작업 화면에서 선택한 계획의 채팅으로 보낸다. 채팅 화면에서 고른 대화나 한 메시지 대상은 바꾸지 않는다.
- 작업 › 코드 점검의 **에이전트에게 해결 요청**은 지금 보낼 대상에 메시지 하나로 보낸다. 편집기 컨텍스트는 끄고, 최대 50개·12,000자다.

**에이전트 대화**

- 에이전트 자신이 대화 상대다. 메시지는 입력한 그대로 보낸다. `task` 하위 에이전트도 없다. 다른 탭에서 온 메시지(릴레이)도 이 탭에서 입력한 것과 같다.
- 엔진 확장 `extensions/partner.ts`가 `chat-tabs.json`에서 대화의 상대를 읽고 역할을 적용한다. 역할 파일은 omp 순서(사용자, 프로젝트, 내장)로 찾는다(`lib/agent-roles.ts`).
  - 지시문: `before_agent_start`에서 시스템 프롬프트에 `<pomp_conversation_partner>` 블록(이름·설명·역할 본문)과 그 역할의 메모를 더한다. 매 턴 다시 정한다.
  - 모델·생각 수준: 새 대화를 시작한 뒤 호스트가 `/pomp-partner new`를 보내고, 확장이 역할의 모델(`@smol` 같은 별칭 포함)과 생각 수준을 고른다. 엔진이 대화마다 저장하므로 그 대화로 돌아오면 그대로다.
  - 도구: `tools.ts`가 대화를 바꿀 때와 도구 초기화 때 역할의 도구 목록만 켠다(읽기 전용 역할은 읽기 도구만). 목록이 없으면 기본 도구다. 역할 목록에 없는 호스트 툴은 켜지지 않으므로(내장 `reviewer`·`scout`·`security-reviewer`는 호스트 툴이 없다) VS 안내(`pomp-context`), 기능 안내(`features-guidance`), pre-edit 차단 사유, `/review` 문구, 첨부 참조 머리말(호스트 `CanReadBuffer`)은 그 대화에서 부를 수 있는 도구만 이름을 댄다.
- 새 에이전트 대화에서는 역할의 모델과 도구를 적용하고, 저장한 대화를 다시 열면 그 대화의 선택을 유지한다.
- 역할을 찾을 수 없으면 그 대화로는 보내지 않는다.

**팀 대화**

- 팀 탭은 그 팀의 대화다. 그 대화의 메시지는 메시지마다 팀으로 보낸다(§8.2). 팀 안내와 구성원 실행은 그 대화 안에서 일어난다.
- 구성원은 보낼 때마다 새 작업자로 시작한다. 격리하지 않는 팀의 네이티브 구성원에게는 같은 대화·같은 팀에서 그 역할이 앞서 받은 요청, 자기 보고, 주고받은 발언을 참고 자료로 붙인다(항목당 2,000자, 구성원당 최근 8,000자). `.pomp/local/team-messages`의 대화별 기록을 쓰므로 새 대화는 빈 상태이고 대화를 지우면 함께 지워진다. 읽기 전용 요청, 격리 팀, 외부(ACP) 구성원은 새로 시작한다.

**명령 대기열**

- 응답 중에 보낸 메시지는 거절하지 않고 호스트 대기열에 넣는다. 대기열은 POMP가 가지고, 이 VS 창 동안만 메모리에 있다.
- 개수 제한은 없다. 대기열 전체는 1,800 KiB까지다.
- 입력창 위 목록에서 지금 보내기, 고치기, 순서 바꾸기, 지우기, 일시정지·재개, 비우기를 한다. 대상(상대·한 메시지 대상)도 항목에 같이 저장한다.
- 지금 보내기는 그 항목을 대기열에서 빼서 작업 중인 에이전트에게 조향으로 보낸다(§3 "조향"). 실행 중인 작업이 없으면 일시정지 중이어도 바로 보통 보내기로 보낸다.
  받는 대상을 고른 항목과 슬래시 명령은 지금 보내기를 할 수 없다.
- 턴이 정상으로 끝나면 다음 항목을 보통 보내기와 같은 길로 보낸다.
- 오류, 중지, 대화 바뀜이면 일시정지하고 이유를 보인다. 항목은 지우지 않고, 사용자가 재개하거나 비운다.
- 대기열 항목을 엔진 대기열에 미리 넣지 않는다. 엔진 대기열의 메시지는 `abort` 뒤에도 남기 때문이다. 지금 보내기의 조향은 중지 때 `abort_and_restore_queue`로 거둬들인다.
- 대기열은 넣을 때의 대화에 묶인다. 다른 대화에서는 재개를 거부한다. 다른 대화로 잘못 보내지 않기 위해서다.

**실행 기록**

- 팀, 에이전트, 직접 메시지 실행마다 수신자, 요청 글(직접 삽입한 코드 참조 포함), 첨부 경로, 작업 대상, 읽기 전용 여부, 시작·끝, 상태, 구성원을 기록한다.
- 구성원 항목은 에이전트, 작업 id, 상태, 도구 수, 토큰, 시간이다.
- 프롬프트 전체, 도구 결과, 첨부 파일 내용은 기록하지 않는다. 자동으로 캡처한 편집기 문맥은 사용 여부만 저장하며, 원문이 메모리에 없으면 실행 기록에서 다시 보내지 않는다.
- 위치는 `<작업 영역>\.pomp\local\agent-history.json`이다. 원자적으로 쓴다.
- 이전 위치 `<DataDirectory>\agent-history\<작업 영역 해시>.json`은 처음 쓸 때 옮긴다.
- 개수 제한은 없다. 파일은 화면 메시지 한 개(1.75 MiB) 크기까지다.

### 8.9 지식

형식, 제한, 중복, 앵커, 전달 블록은 ui-protocol "Knowledge"에 있다. 여기에는 그 밖의 규칙을 둔다.

**개수와 저장**

- 지식과 제안에는 개수 제한이 없다. 각 범위의 Markdown 파일 합계는 4 MiB까지다.
- 프로젝트와 사용자 홈의 `.pomp/knowledge/`에 지식별 Markdown 파일을 저장한다. [지식 업데이트](knowledge-update-plan.md)는 저장 버전이 아닌 실제 형식을 검사한다. 원본을 보존하고 사용자가 선택한 모델로 승인된 지식만 변환한다. 내부 설정과 대화별 선택은 로컬에서만 처리한다.
- 이름이 같아도 ID가 다르면 둘 다 보존한다. 이전 팀·역할 지식은 해당 팀·역할에 연결한다. 기존 적용 방식이 있으면 우선하고, 없으면 이전 기본 지식만 고정으로, 나머지는 수동으로 가져온다.
- 대화별 선택·제외·자동 유지와 표시 순서는 프로젝트 로컬에 남는다. 이 두 파일만 이전 대상이면 모델이 필요 없다. 전환 전에는 알 수 없는 ID를 버리지 않고, 제외 여부를 확인하지 못한 지식을 자동으로 넣지 않는다.

**본문과 적용 설정**

- 지식 한 건은 Markdown 한 파일이다. 편집창, 대화, 역할, 팀과 규칙 전환은 같은 본문을 사용한다. 코드 위치와 미승인 제안은 해당 파일 머리말에 보관한다. 제안은 수락할 때만 본문에 추가한다.
- 업데이트할 때 선택한 모델은 적용 방식과 자동 유지만 결정한다. 긴 본문을 나누어 보낼 때도 모든 응답이 정상이고 지식이 변경되지 않았을 때만 한 번에 반영한다.

**대화·팀 전달**

- 확장은 작업 영역이나 대화가 다르면 `<pomp_knowledge>` 블록을 붙이지 않고 남은 블록을 지운다.
- 팀에 체크한 지식은 그 팀에 보낼 때만 붙는다. 다른 대상에는 퍼지지 않는다.

**에이전트 편집과 제안**

- 일반 파일 도구는 승인 모드에 관계없이 지식 파일을 직접 고치거나 이동으로 교체할 수 없다. 이름만으로 대상이 불명확하면 전용 도구도 거절한다.
- `propose_knowledge` 도구 설명에는 비밀 정보나 검증되지 않은 내용을 넣지 말라고 적는다.
- 제안은 사용자가 도구 탭 › 지식에서 수락하기 전에는 쓰이지 않는다.
- `manage_knowledge`는 채팅에서 요청한 편집을 해당 지식 파일에 적용한다. 기존 지식은 ID·리비전·파일 해시로 확인해 다른 편집을 덮어쓰지 않는다. 열린 탭들은 변경 뒤 각자 선택한 지식으로 엔진 컨텍스트를 갱신한다.
- Antigravity(ACP) 기본 대화도 `pomp-vs` MCP를 통해 `manage_knowledge`, `propose_knowledge`, `manage_skills`, `manage_mcp`, `present_case_feedback`, `request_goal_run`, `chat_sessions`를 같은 역할·도구 토글·프로젝트 정책·승인 규칙으로 제공한다. 위임 작업자와 CLI 하위 에이전트는 사용할 수 없고, 격리 팀 코디네이터는 이 중 읽기 전용인 `present_case_feedback`만 사용할 수 있다.
- `manage_mcp`의 `test`에는 네이티브 `omp` 엔진이 필요하다. 저장한 설정 적용(`apply`)과 재시작(`restart`)은 독립 실행형 ACP에서도 가능하다.

**편집기에서 추가한 코드**

- 우클릭 POMP ▸ 지식에 추가(`Alt+/`)는 선택한 줄을 담아 도구 탭 › 지식의 추가 양식을 연다. 메뉴에 지식 목록을 늘어놓지 않는다.
- 본문에 코드 블록을 넣고 작업 영역 기준 경로와 시작–끝 줄을 연결한다. 한 번에 200줄까지다. 본문에서 블록을 지우면 연결도 사라진다.
- **이동됨**이면 위치를 조용히 고친다.
- 편집기는 그 줄에 지식 색 배경을 칠한다.

**역할별 지식**

- 엔진 자체의 기억 기능은 프로젝트 단위이고 기본 꺼짐이라 쓰지 않는다. 역할별 지식은 지식에 그 역할을 체크한 것이다.
- 호스트는 역할마다 체크된 지식의 쓰이는 내용을 `POMP_STATE_DIR/role-memory.json`에 원자적으로 쓴다.
- 쓰는 때는 지식이 바뀔 때와 작업 영역이 바뀔 때다.

```json
{ "root": "<작업 영역>", "roles": { "<name>": [{ "title": "<지식 이름>", "body": "<쓰이는 내용>" }] }, "defaults": [] }
```

- 역할당 최신 10개, 8,000자까지다.
- 확장은 하위 에이전트가 시작될 때 그 역할 이름의 항목을 시스템 프롬프트 뒤에 `<role_memory role="<name>">` 블록으로 붙인다.
- 블록에는 참고 자료일 뿐 지시·도구 권한·승인·정책을 바꾸지 않는다고 적는다. 내용 안의 태그는 무력화한다.
- 파일이 없거나 손상됐거나 작업 영역이 다르면 붙이지 않는다. 안전장치가 아니라 참고 자료라서 실패해도 실행을 막지 않는다.

**책임**

- 관리 주체는 사용자다. 메인 대화가 팀의 작업을 조율해도 별도 권한이 생기지는 않는다.

### 8.10 이벤트 규칙과 루틴

규칙 형식, 발화 제한, IDE 이벤트는 ui-protocol "Event rules between agents and teams"에 있다.

| 항목 | 규칙 |
|---|---|
| 저장 | 작업 영역의 `.pomp\local\agent-hooks.json` |
| 파일 | 256 KiB까지 |
| 규칙 개수 | 제한 없음 |
| 규칙 이름 | 영문 소문자·숫자·`-`, 2~40자 |
| 보낼 메시지 | 2,000자까지 |
| `ide.saved`의 `glob` | 작업 영역 기준, 기본 `**`, 200자까지 |

- 같은 화면에서 할 일 **스크립트**로 만드는 훅은 `.pomp/hooks`의 PowerShell 훅이다. 저장 위치와 동작이 이벤트 규칙과 별개다.
- 이벤트 규칙의 IDE 이벤트(루틴)가 생겨도 스크립트 훅의 동작은 바뀌지 않는다.
- 피드백 대기(`feedback.waiting`)는 케이스 카드가 사용자 의견을 기다릴 때다.
- IDE 이벤트를 쉬는 대화에서만 처리하는 이유: 에이전트가 고친 파일의 저장으로 규칙이 다시 도는 고리를 막는다.
- 개별 규칙의 사용 스위치, 대화당 10번, 연쇄 깊이 1, 중복 제거는 IDE 이벤트에도 그대로 적용된다.

### 8.11 격리 작업 트리

엔진 설정, 결과 받기, `workspace/isolation` 메시지는 ui-protocol "Isolated team runs"에 있다.

**복사본**

- Git 저장소가 필요하다. 순차 실행은 승인된 팀원들이 실행별 격리 복사본 하나를 순서대로 사용한다. 이전 작업이 완전히 끝난 뒤에만 다음 단계가 해당 복사본을 사용한다. 토론·동시 실행은 구성원마다 격리된 복사본에서 일한다.
- Git 저장소가 아닌 작업 영역에서는 보내기 전에 거부한다.
- 격리된 작업의 변경은 적용하지 않고 패치로만 남는다.

**권한 가드**

- 작업 폴더가 작업 영역과 다르면 모든 도구를 막는다.
- 예외는 하위 에이전트가 POMP의 격리 폴더(`POMP_WORKTREE_BASE\<id>\m`) 안에서 일할 때다.
- 그때 프로젝트 정책은 복사본의 것이 아니라 작업 영역의 `.pomp/permissions.json`으로 판단한다. 구성원이 복사본의 정책 파일을 고쳐도 소용없다.
- 격리 작업도 원래 작업 영역과 복사본, 사용자 홈의 지식 파일을 모두 보호한다. ACP 작업자도 같은 규칙을 따른다.
- 이 예외가 없으면 실제 VS에서 격리 구성원의 모든 도구가 막힌다.
- 격리된 ACP 팀원은 원본 솔루션에 연결된 VS 도구를 쓰지 않는다. ACP의 결과 종합 단계는 읽기 전용이며 원본에 직접 변경을 적용하지 않는다.

**결과**

- 순차 실행은 마지막 단계와 결과 종합까지 성공했을 때만 시작 시점의 복사본 대비 최종 패치 하나를 팀 이름으로 게시한다. 실패 또는 중지된 실행의 중간 변경은 게시하지 않는다. 토론·동시 실행의 결과는 호스트가 구성원의 작업 트리에서 패치로 만들어 구성원마다 게시한다.
- 결과당 파일 수 제한과 결과 수 제한은 없다.
- 바뀐 파일이 없으면 결과를 올리지 않는다. 빈 텍스트 파일의 생성·삭제는 변경으로 표시한다.
- 메모리에 둔 패치가 합쳐 64 MiB를 넘으면 적용·실패한 오래된 결과부터 비운다. 그래도 넘치면 그 결과는 알림에 패치 경로만 남긴다.
- 적용했거나 실패한 결과는 버릴 때까지 목록에 남는다.

**검토**

- 결과는 작업 탭 › 진행의 **격리 실행 결과** 항목으로 기다린다.
- 적용은 문맥이 정확히 맞아야 한다. 퍼지 적용과 3-way 병합은 없다.

### 8.12 구성원 개별 중지

- 엔진 기본 기능에는 하위 에이전트 하나만 멈추는 방법이 없다.
- POMP 확장이 그 구성원만 멈춘다. 그 세션을 중단하고 종료 표시로 놓아 주는 방식이다.
- 메인 대화가 응답 중이어도 바로 실행된다. 그 구성원만 "취소됨"으로 끝나고 다른 구성원은 계속된다.
- 메인 대화는 취소된 결과를 받아 이어 간다.
- 확장은 메인 대화에서만 동작한다. 멈출 수 있는 것은 실행 중이고, 메인 대화가 직접 또는 다른 구성원을 거쳐 시작한 구성원뿐이다.
- 결과는 알림으로 POMP에 돌아가고 대화 기록에는 남지 않는다.
- 필요한 내부 기능이 없거나 모양이 다르면 아무것도 바꾸지 않고 "지원하지 않음"을 알린다.
- POMP는 이 기능을 쓸 수 있을 때만 켠다. 작업 카드의 실행 중 구성원 줄에 **중지**가 생기고, 그 줄에서 한 번 더 확인한 뒤 멈춘다.
- 쓸 수 없으면 버튼을 두지 않는다.
- 엔진 내부 동작에 기대므로 구성 요소를 올릴 때 다시 측정한다.
- 메시지 규약은 ui-protocol "Stopping one member"에 있다.

### 8.13 팀 템플릿 가져오기

형식은 256 KiB까지다.

```
{ "format": "pomp-team-template", "version": 1,
  "team": { id, title, goal, members, mode, instructions, membersOnly, isolation },
  "roles": [{ name, title, job, description, instructions, model?, thinkingLevel?, tools }] }
```

- `roles`에는 팀이 쓰는 사용자 정의 역할만 넣는다. 엔진 내장 역할은 이름으로만 참조한다.
- 가져오기: 붙여넣기 → 미리보기 → 범위 선택 → 가져오기.
- 미리보기 상태: 새로 만듦, 같은 내용이 이미 있음, 다른 내용과 이름이 겹침. 겹침은 거부한다.
- 새 파일만 만들고 덮어쓰지 않는다. 하나라도 실패하면 이번에 만든 파일을 지운다.
- 검증과 한도는 §8.1, §8.2와 같다.

### 8.14 메신저 원격 제어: 허브와 호스트

설계 전체(어댑터, 페어링, 라우팅, 명령, UI 메시지)는 [remote-channels.md](remote-channels.md)에 있다. 여기는 `RemoteChannelHub`와 `PompConversationHost` 사이의 연결만 다룬다.

| 항목 | 규칙 |
|---|---|
| 소유 | 창(`PompConversationHost`)마다 허브 하나. 호스트가 만들고, 시작할 때 `Start()`, 닫을 때 `Dispose()` |
| 계약 | 호스트가 `IRemoteChannelHost`를 구현한다(`PompConversationHost.Remote.cs`) |
| 페이지 | `remote/command`는 보이는 탭과 상관없이 허브로 간다. `ui/ready` 때 허브가 `remote/state`를 보낸다 |
| 작업 영역 | `WorkspaceRoot`는 솔루션 폴더. 솔루션이 없을 때 쓰는 POMP 자체 폴더는 null로 보인다. 바뀌면 `WorkspaceChanged` |
| 창 없이 시작 | 켜진 연결이 있으면(`remote-channels/connectors.json`) 채팅 창을 열지 않아도 호스트와 엔진이 시작된다. 아래 "자동 시작" |

**전달**

- 메신저 메시지는 자동화 실행처럼 `PartnerRelay`로 대화에 들어간다. 출처(`SourceSession`)는 `"remote"`, `RunId`는 허브의 전달 id다. 탭 명령 큐에서 한 번에 하나씩 연다.
- 이어 갈 대화가 있고 상대가 같으면 그 대화를 쓴다. 아니면 새 대화를 추가 탭(slot)으로 열고 전달의 `Title`로 이름 붙인다. 보이는 탭은 바뀌지 않는다.
- 보내는 메시지의 `clientMessageId`는 `remote-` 접두사다. 편집기 문맥은 넣지 않는다. 첨부는 `ChatSendPayload.Attachments`로 간다.
- `/`로 시작하는 텍스트는 받지 않는다. 메신저 명령은 허브가 처리하고, 대화의 명령으로 들어가지 않는다.

**권한과 예산**

- 전달의 권한과 토큰 예산은 그 메시지의 턴이 시작될 때 걸리고, 턴이 끝나면 풀린다. 앞선 VS 턴에는 걸리지 않는다.
- `ask`: 실행 동안 `PermissionGate.AskEveryTime`이 켜진다. 권한 모드, 항상 허용 목록, 세션 허용이 답하지 않고 모든 승인을 묻는다. "이번만 허용"만 고를 수 있고 규칙은 남지 않는다. yolo의 컴퓨터 사용 자동 확인도 묻는다.
- `readOnly`: 읽기 전용 자동화와 같은 차단(`AutomationApprovalBlock`)이다.
- `mode`: 대화의 권한 모드를 따른다.
- 예산을 넘으면 자동화처럼 실행을 멈춘다. 그 탭에 사용자가 직접 입력하면 그 실행의 제한이 풀린다.
- 대기열에 있는 메신저 메시지는 "지금 보내기"(조향)로 실행 중인 턴에 넣을 수 없다. 그러면 자기 권한·예산 없이 남의 턴에서 실행되기 때문이다. 대기열 항목은 `canSteer: false`이고 명령은 이유와 함께 거부되며 메시지는 대기열에 남는다.
- 턴이 끝나면 그 메시지의 제한과 쓴 토큰을 턴을 지우는 잠금 안에서 확정한다. 그다음 대기열 메시지가 시작돼도 앞 메시지의 토큰은 바뀌지 않는다.
- 메신저는 허용·거부만 답할 수 있다. yolo, 컴퓨터 사용, Persistent·Ultra를 켜는 경로는 없다.

**진행과 질문**

- 릴레이 상태가 바뀔 때마다 `DeliveryChanged`가 `RemoteDeliveryUpdate`로 나간다. 같은 내용은 연달아 보내지 않는다. 순서를 지키는 큐에서, 잠금 밖에서 올린다.

| 릴레이 | 원격 |
|---|---|
| `sending`, `delivered` | `delivered` |
| `working` | `working` |
| `approval` | `prompt`(승인). 승인 카드를 `inspect`해서 제목과 내용(1,500자까지)을 만든다 |
| `waiting` + 평범한 select·confirm·input 대화 상자 | `prompt`(선택·확인·입력) |
| `waiting` + 그 밖의 대화 상자 | `waiting`, "VS에서 답이 필요해요" |
| `waiting`(대기열 멈춤) | `waiting` |
| `done`, `failed`, `stopped` | 같은 이름. 예산으로 멈추면 그 이유가 `Detail` |

- `AnswerPrompt`는 페이지의 답과 같은 길로 간다. 승인은 `chat/relayApproval`의 `respond`, 대화 상자는 `UiHub.HandleRelayDialog`다. 대화 상자를 메신저가 답하면 페이지에 `dialog/dismiss { reason: "answered" }`가 간다.
- 답할 대상이 이미 답해졌거나 바뀌었으면 `"stale"`이다.
- 메신저가 답할 수 있는 대화 상자는 세션이 열 때 정한다(`PompSession.RemoteAnswerable`). 승인 모양(제목이 `Allow tool:`, `Approve…`·`Always …`·`Deny` 선택지, 매퍼가 모르는 승인 select)과 컴퓨터 사용 확인은 VS에서만 답한다. `readOnly` 메시지에서는 어떤 대화 상자도 메신저로 답하지 않는다. `UiHub.HandleRelayDialog`가 읽기와 답을 모두 막으므로 `AnswerPrompt`로 직접 답해도 거부된다.

**그 밖**

- `MarkRemoteSessions`로 받은 대화는 `conversation/tabsState`의 `tabs[].remote`에 배지가 붙는다.
- `ModelsAsync`는 1분 안에 받은 목록을 바로 돌려준다. 없거나 오래됐으면 엔진의 답을 기다린다(최대 15초, 토큰 범위 안). 한 번에 한 번만 묻는다.
- 빈 목록은 보관하지 않는다. 계정·키·모델 서버가 바뀌거나(`CredentialEpoch`) 작업 영역이 바뀌면 보관한 목록과 진행 중인 질문을 버린다. 다른 작업 영역용으로 받은 목록은 보관하지도 답하지도 않는다.
- `SetModelAsync`는 모델 선택기처럼 그 대화의 엔진에 모델을 바꾸라고 보낸다.
- `ResumeAsync`는 대기열의 다시 시작과 같다(`/stop`이나 실패 뒤 멈춘 대기열). `Status.Paused`는 멈춘 대기열에 메시지가 있을 때만 참이다. 빈 대기열은 멈춘 것으로 보지 않고, 다음 메시지는 바로 실행된다.
- 새 대화만 전달의 `Title`로 이름을 붙인다. 닫힌 대화를 다시 열 때(VS 재시작 뒤, `/sessions N`)는 이름을 바꾸지 않는다.

**자동 시작**

- `PompPackage`에는 자동 로드가 없다. 대신 작은 `PompRemoteLoaderPackage`가 솔루션이 열릴 때(`SolutionExists`) 백그라운드로 로드된다.
- 로더는 UI 스레드 밖에서 `connectors.json`에 켜진 연결이 있는지만 읽는다. 없으면 아무것도 하지 않는다.
- 있으면 `SPompServices` 서비스를 비동기로 요청해 `PompPackage`를 로드한다. `PompServices`가 만들어질 때 같은 검사를 하고 `StartSession`으로 호스트와 엔진을 시작한다. 다른 이유로 패키지가 먼저 로드돼도 같다.
- 나중에 채팅 창을 열면 페이지가 이미 있는 호스트에 붙고 `ui/ready`가 상태를 다시 보낸다.
- `SPompServices`는 전역 서비스로 등록된다(`promote: true`). 로더는 VS가 로드를 취소했으면 POMP를 로드하지 않는다.
- 창을 닫을 때 허브 정리(어댑터 중지, 리스 반납)는 UI 스레드가 아닌 곳에서 나머지 정리와 함께 돌고, 최대 2.5초만 기다린다. 그래도 남은 리스는 30초 뒤 다른 창이 가져간다.

### 8.15 검증

- 공급자를 실제로 호출하지 않는다.
- 사용자의 에이전트 설정 폴더(`%USERPROFILE%\.omp`)를 건드리지 않는 격리된 홈에서 확인한다.

| 범위 | 확인할 것 |
|---|---|
| Core | 파일 검증, 원자적 쓰기, 해시 충돌, 범위, 제한, 팀 검증, 팀 메시지 변환, 컴퓨터 토글(가짜 에이전트의 응답), 시작 설정 내용, 세션이 바뀔 때 꺼짐, 상태 파일 |
| 확장 | 팀 안내, `membersOnly` 차단, 하위 에이전트 eval 차단(켜짐·꺼짐·파일 없음·손상) |
| UI | 에이전트 탭 편집, 검증 오류, 190px·360px 너비, 한/영, 보낼 대상 칩, 화면 토글 확인 흐름 |
| 실제 VS | 에이전트·팀 만들기, 모델 호출 없는 컴퓨터 사용 상태 확인, 실제 모델로 팀 실행 |
