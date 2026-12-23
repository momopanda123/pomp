# 메신저 원격 제어

VS 밖에서 메신저로 POMP 대화를 이어 가는 기능이다. Telegram, Discord, Slack, Mattermost, Matrix를 내장하고, 사내 메신저·Teams·LINE·잔디·두레이·n8n 같은 나머지는 외부 어댑터로 잇는다.

메신저 메시지는 자동화와 같은 경로인 파트너 릴레이로 대화 탭에 들어간다. 그래서 VS에서 보낸 메시지와 똑같이 큐, 승인, 권한, 한도가 적용된다.

```mermaid
flowchart LR
  M[메신저] <--> A[어댑터<br/>내장 · 외부]
  A <--> H[RemoteChannelHub<br/>인증 · 라우팅 · 명령 · 렌더링]
  H <--> C[PompConversationHost<br/>릴레이 · 탭 · 승인]
  C <--> S[대화 세션]
  H <--> U[원격 탭]
```

- **연결 방향.** 모든 연결은 바깥으로 나간다(롱 폴링, WebSocket). 받는 포트를 여는 것은 웹훅 어댑터뿐이고, 이 포트는 `127.0.0.1`에만 묶인다.
- **연결 단위.** 연결은 사용자 단위 설정이다. 한 연결은 한 번에 한 VS 창만 연다(§5.5 리스).
- **화면.** 원격 탭 › 메신저에서 만들고 고친다. 화면 설명은 [화면 가이드](screen-guide.md#메신저)에 있다.
- **코드 위치.** `src/Pomp.Core/Features/RemoteChannels/`

| 파일 | 내용 |
| --- | --- |
| `RemoteChannelContracts.cs` | 어댑터 계약 |
| `RemoteChannelHostContracts.cs` | 허브와 호스트 사이 계약 |
| `RemoteChannelHub*.cs` | 허브: 수명, 받기, 보내기, 원격 탭 |
| `RemoteChannelStore.cs`, `RemoteChannelLease.cs` | 연결 저장, 리스 |
| `Adapters/` | 내장 어댑터와 외부 어댑터 런타임 |
| `src/Pomp.Core/Hosting/PompConversationHost.Remote.cs` | 호스트 쪽 구현([아키텍처 §8.14](architecture.md#814-메신저-원격-제어-허브와-호스트)) |

## 1. 용어

| 용어 | 뜻 |
| --- | --- |
| 종류(type) | 어댑터 구현: `telegram`, `discord`, `slack`, `mattermost`, `matrix`, `stdio`, `websocket`, `webhook` |
| 연결(connector) | 종류, 설정, 정책 한 벌. id는 `c-` 뒤에 소문자와 숫자 8자 |
| 방(room) | 메신저의 채팅, 채널 또는 룸 |
| 스레드(thread) | 방 안의 스레드나 토픽 |
| 대상(target) | `main`(설정된 기본 에이전트), `agent`(역할 id), `team`(팀 id) |
| 매핑 | (연결, 방[, 스레드]) → POMP 대화(sessionId)와 대상 |

## 2. 정규화 프로토콜

허브는 메신저를 모른다. 어댑터는 `IRemoteChannelFactory`로 종류 정보(`ChannelTypeInfo`)를 내고, 연결마다 `IRemoteChannelAdapter`를 만든다.

어댑터 찾기는 `RemoteChannelRegistry`가 한다. 네임스페이스가 정확히 `Pomp.Features.RemoteChannels.Adapters`이고 매개변수 없는 생성자가 있는 public 팩터리를 리플렉션으로 찾는다. 하위 네임스페이스는 찾지 않는다.

### 2.1 들어오는 것(`ChannelInbound`)

- **`message`**: 텍스트와 첨부
- **`action`**: 버튼 누름. 어댑터가 플랫폼에 먼저 응답한다(Telegram `answerCallbackQuery`, Discord deferred update, Slack ack).

| 필드 | 뜻 |
| --- | --- |
| `MessageId` | 메시지 id. 액션이면 버튼이 달린 메시지의 id |
| `RoomId`, `RoomName` | 방 |
| `ThreadId` | 스레드(없으면 null) |
| `UserId`, `UserName` | 보낸 사람 |
| `Direct` | 봇과의 1:1 대화 |
| `Addressed` | 봇에게 한 말. DM, 봇 멘션, 봇 메시지에 대한 답장, `/`·`!` 명령이 해당한다. 공유 방에서는 이것만 처리한다. |
| `Text` | 봇 멘션을 뺀 텍스트 |
| `ActionId` | 누른 버튼의 id. 허브가 정한 그대로 돌아온다. |
| `At` | 플랫폼이 기록한 보낸 시각 |
| `Files` | 첨부. 허브가 메시지를 받아들일 때만 `Open`으로 내려받는다. |

모든 어댑터는 봇 자신이 쓴 메시지를 버린다.

### 2.2 나가는 것

- **`SendAsync`**: 메시지를 보내고 메시지 id를 돌려준다.
- **`EditAsync`**: 보낸 메시지를 고친다(`Edit` 능력일 때만).
- **`AskAsync`**: 승인이나 선택을 어댑터가 직접 그린다(`Approvals` 능력일 때만).

`ChannelOutbound`는 허브가 능력에 맞춘 뒤 넘긴다. 길이는 `MaxMessageLength` 이하이고, 서식은 `Markup` 하나다. 버튼은 `Buttons` 능력일 때만, 파일은 `Attachments` 능력일 때만 붙는다. 버튼 id는 ASCII 60자 이하다(Telegram callback data 64바이트).

`StartAsync`가 실패하면 허브는 백오프로 다시 시작한다. 다시 해도 소용없는 실패(거부된 토큰, 플랫폼이 다시 접속하지 말라고 한 종료)는 어댑터가 `RemoteChannelFatalException`으로 알리고, 허브는 설정이 바뀌거나 연결을 껐다 켤 때까지 다시 시작하지 않는다. 시작한 뒤의 끊김은 어댑터가 스스로 다시 연결한다.

### 2.3 능력과 폴백

| 능력 | 뜻 |
| --- | --- |
| `Buttons` | 메시지에 버튼을 달고 누름을 받는다. |
| `Edit` | 보낸 메시지를 고친다. |
| `Threads` | 방 안 스레드를 구분한다. |
| `Attachments` | 파일을 보낸다. |
| `Approvals` | 승인 화면을 어댑터가 직접 그린다(외부 어댑터). |
| `MaxMessageLength` | 메시지 하나의 최대 길이(UTF-16) |
| `Markup` | `plain`, `markdown`, `html`(Telegram HTML), `slack`(mrkdwn) |

| 상황 | 능력이 있을 때 | 없을 때 |
| --- | --- | --- |
| 승인 | `Approvals`면 어댑터가 그린다. `Buttons`면 [허용][거부] 버튼을 단다. | "1 = 허용, 2 = 거부" 텍스트로 묻는다. `1`·`허용`·`allow`·`y`, `2`·`거부`·`deny`·`n`을 받는다. |
| 선택 질문 | 버튼(최대 8개) | 번호 목록. 번호나 선택지 글자로 답한다. |
| 확인 질문 | [예][아니요] 버튼 | "1 = 예, 2 = 아니요" |
| 입력 질문 | 다음 텍스트 메시지가 답이다. | 같음 |
| 진행 상태 | 상태 메시지 하나를 3초 넘는 간격으로 고친다. 작업 중에는 10초마다 경과 시간을 고친다. | 접수 메시지 한 번, 끝나면 답 |
| 긴 답 | `MaxMessageLength`로 나눠 최대 4개를 보낸다. 더 길면 `Attachments`일 때 첫 조각과 `answer.md` 첨부를 보낸다. | 4개까지 보내고 "전체 내용은 VS에서 확인하세요"를 붙인다. |
| 서식 | `markdown`은 그대로, `html`은 Telegram HTML로 바꾼다(`&<>` 이스케이프, 코드 블록 → `<pre><code>`, 인라인 코드 → `<code>`). `slack`은 mrkdwn으로 바꾼다(`**굵게**` → `*굵게*`, `&<>` 이스케이프). | `plain`은 그대로 보낸다. |

- **나누기.** 문단 경계를 먼저, 다음으로 줄 경계에서 나눈다. 코드 블록이 잘리면 조각마다 닫고 다시 연다. 태그 중간에서는 자르지 않는다.
- **버튼 id.** 허브가 정하는 버튼 id는 `p:<토큰>:<선택지 번호>`다. 토큰은 base32 10자이고, 허브 메모리에서 (연결, 방, 전달, 질문)을 가리킨다.

### 2.4 설정 스키마

종류마다 `ChannelConfigField` 목록을 낸다. 원격 탭은 이 목록으로 같은 폼을 그린다.

| 필드 | 뜻 |
| --- | --- |
| `Key` | 영문, 숫자, `-`, `_`로 된 40자 이하 키 |
| `Label`, `LabelKo` | 표시 이름(영어, 한국어) |
| `Type` | `text`, `secret`, `url`, `number`, `bool`, `select`, `textarea`, `secretTextarea` |
| `Required`, `Default`, `Placeholder` | 필수 여부, 빈 값일 때 쓰는 값, 입력 예시 |
| `Options` | `select`의 선택지 |
| `Advanced` | "고급"에 접어 둔다(자체 서버 주소, 테스트 서버 등). |

- **설명.** 항목마다 설명 문장은 두지 않는다. 설정 방법은 종류의 도움말(`ChannelTypeInfo.Help`, `HelpKo`)에 쓰고, 종류를 고를 때 한 번 보인다.
- **값.** 화면과 어댑터는 모든 값을 문자열로 주고받는다(`"true"`, `"47620"`). 허브가 필드 종류에 맞는지 검사한다.
- **비밀 값.** `secret`·`secretTextarea` 값은 화면에 다시 보내지 않는다. 화면은 저장 여부만 받는다.
- **비밀 값 저장.** DPAPI(현재 사용자, purpose `POMP.RemoteChannels.v1`)로 암호화해 저장한다. 로그, 상태 문구, 활동 기록에도 넣지 않는다. 어댑터가 낸 오류와 상태 문구에서도 허브가 비밀 값을 지운다. 여러 줄 비밀 값(stdio 환경 변수)은 통째로, 줄마다, `=` 뒤의 값마다 지운다.

## 3. 허브와 호스트

허브(`RemoteChannelHub`)는 창(`PompConversationHost`)마다 하나다. 호스트는 `IRemoteChannelHost`를 구현하고, 원격 탭 명령(`remote/command`)을 허브에 넘긴다. `remote/state`는 호출한 스레드에서 만들지 않고 허브의 큐에서 순서대로 만든다.

`remote-channels` 폴더가 없으면 허브는 타이머도 폴더도 만들지 않고 데이터 폴더만 지켜본다.

**자동 시작.** 켜진 연결이 하나라도 있으면, 솔루션이 열릴 때 POMP가 백그라운드로 시작해 메신저를 연결한다. 채팅 창을 열지 않아도 된다([아키텍처 §2](architecture.md#패키지-로드와-도구-창)). 켜진 연결이 없으면 VS 시작에 아무 영향이 없다.

### 3.1 전달

1. 허브가 `RemoteDelivery`를 만들어 `DeliverAsync`를 부른다. 담는 것은 id, 작업 영역, 이어 갈 대화, 대상, 새 대화 이름, 메신저 종류와 이름, 권한, 토큰 예산, 텍스트, 첨부 경로다.
2. 호스트는 자동화처럼 동작한다.
   - 대화를 연다. 이어 갈 대화가 없거나 상대가 다르면 새 대화를 추가 탭으로 연다. 보이는 탭은 바뀌지 않는다.
   - `PartnerRelay`(출처 `remote`)로 큐에 넣고 대화 id를 돌려준다. `/`로 시작하는 텍스트는 받지 않는다. 허브는 항상 맥락 줄을 앞에 붙이므로, 메신저에서 대화 명령을 실행하는 길은 없다.
   - 권한과 예산은 그 메시지의 턴이 시작될 때 걸리고, 턴이 끝나면 풀린다. 이미 돌고 있는 VS 턴에는 걸리지 않는다.
3. 진행은 `DeliveryChanged`로 온다.

| 상태 | 뜻 |
| --- | --- |
| `delivered` | 큐에 들어감 |
| `working` | 답을 만드는 중 |
| `waiting` | 큐가 멈췄거나, 메신저로 답할 수 없는 질문을 기다림(`Detail`) |
| `prompt` | 메신저로 답할 수 있는 승인이나 질문을 기다림(`Prompt`) |
| `done` | 끝남. `Text`가 최종 답(Markdown)이고, `Truncated`면 VS에 전체가 있다. |
| `failed` | 실패(`Error`) |
| `stopped` | 중지됨. 예산 초과도 여기에 들어간다. |

모든 업데이트에는 지금까지 쓴 토큰(`Tokens`)이 들어간다.

### 3.2 질문에 답하기

`AnswerPrompt(deliveryId, promptId, answer)`로 답한다.

| 종류 | `answer` |
| --- | --- |
| 승인 | `allow` 또는 `deny` |
| 선택 | 선택지 id |
| 확인 | `yes` 또는 `no` |
| 입력 | 텍스트 |

- VS에서 먼저 답했으면 `"stale"`이 돌아온다. 허브는 메신저의 질문 메시지를 "VS에서 처리했어요"로 고친다.
- 메신저에서 답하면 VS의 카드는 닫힌다(`dialog/dismiss`, `permission/dismiss`의 `reason: "answered"`).
- 아래 질문은 메신저로 답할 수 없다. 상태는 `waiting`이고 "VS에서 답이 필요해요"로 알린다. 호스트는 메신저에서 온 답도 거절한다.
  - 폼, 여러 선택, 계획 승인, 편집기 대화 상자
  - 승인처럼 보이는 질문: 제목이나 내용이 "Allow tool:"로 시작하거나, 선택지가 "Deny"이거나 "Approve"·"Always "로 시작하는 것, 컴퓨터 사용 확인
  - 읽기 전용 메시지가 만든 모든 질문

### 3.3 그 밖의 호스트 기능

| 기능 | 쓰는 곳 |
| --- | --- |
| `StopAsync` | `/stop` |
| `Status` | `/status` |
| `RecentSessions` | `/sessions` |
| `Targets` | `/agent`, `/team` |
| `ModelsAsync`, `SetModelAsync` | `/model`. 1분 안에 받은 목록은 그대로 쓰고, 없거나 오래됐으면 엔진에 물어 15초까지 기다린다. 계정·키·모델 서버가 바뀌면 목록을 버린다. 빈 목록은 기억하지 않고, 다른 작업 영역의 목록은 쓰지 않는다. |
| `ResumeAsync` | `/resume`. VS의 대기열 다시 시작과 같은 길로 멈춘 대기열을 푼다. `Status`의 `Paused`는 멈춘 대기열에 메시지가 남아 있을 때만 참이다. 멈춘 빈 대기열에 새 메시지가 오면 저절로 다시 시작한다. |
| `MarkRemoteSessions` | 대화 탭 배지 |
| `PostToPage` | `remote/state` |
| `Notify` | 채팅 알림(페어링 완료, 연결 실패). 연결 실패는 실패가 이어지는 동안 한 번만 알린다. |

## 4. 메시지 처리

1. **받기.** 연결마다 들어온 순서대로 하나씩 처리한다. 같은 메시지가 다시 오면 한 번만 처리한다.
2. **인증.** 허용 사용자와 허용 방을 확인한다(§5.2). 공유 방에서는 `Addressed`인 메시지만 처리한다.
3. **오래된 메시지.** 보낸 시각이 `staleMinutes`보다 오래되면 실행하지 않는다. 방마다 한 번 "VS가 꺼져 있는 동안 받은 메시지 N개는 실행하지 않았어요. 필요하면 다시 보내 주세요."라고 알린다.
4. **질문의 답.** 같은 방, 같은 스레드에 기다리는 질문이 있으면 텍스트나 버튼을 그 질문의 답으로 받는다. 다른 스레드의 텍스트는 그 질문의 답이 되지 않는다. 승인·확인·선택 질문에 맞지 않는 텍스트가 오면 답하는 방법을 다시 알리고 전달하지 않는다. 명령은 그대로 처리한다.
5. **명령.** `/`나 `!`로 시작하면 명령이다(§7). Telegram의 `/cmd@봇이름`도 받는다. 모르는 명령에는 "/help를 보세요"(Slack·Mattermost는 `!help`)로 답한다. `/path/to/x`처럼 명령 모양이 아닌 텍스트는 명령으로 보지 않는다.
6. **한도.** 시간당 메시지 수와 하루 토큰을 넘으면 이유를 답하고 실행하지 않는다.
7. **첨부.** 최대 5개, 개당 20 MB까지 `inbox/`에 내려받는다.
8. **전달.** 대상과 대화를 정하고(§6) 전달한다. 텍스트 앞에 영어 맥락 한 줄을 붙인다. 내용은 메신저 종류, 보낸 사람, DM 여부, "답은 메신저로 전달되니 짧게", 읽기 전용이면 그 사실이다.
9. **상태.** "📨 접수 · {대상}" 메시지를 보낸다. `Edit` 능력이 있으면 그 메시지를 고쳐 가며 진행을 보인다.
   - `⚙️ 작업 중 · 12초`
   - `⏸ 대기 중 · 이유`
   - `🔐 승인 대기`
   - `✅ 완료 · 48초`
   - `⚠️ 실패 · 이유`
   - `⏹ 중지됨`
10. **답.** 최종 답은 처음 메시지에 대한 답장(reply)으로 보낸다. 나누기와 첨부는 §2.3을 따른다.

## 5. 보안

### 5.1 비밀 값

- 토큰, 앱 키, 웹훅 서명 키, 환경 변수 줄은 DPAPI로 저장한다(§2.4).
- 화면, 로그, 상태 문구, 활동 기록에는 넣지 않는다.

### 5.2 페어링과 허용 목록

새 연결에는 허용 사용자가 없다.

1. 원격 탭에서 **페어링**을 누르면 8자 코드가 나온다(`ABCD-EFGH`, base32, 10분, 한 번만).
2. 메신저에서 봇에게 `/pair ABCD-EFGH`를 보낸다(Slack·Mattermost는 `!pair`). 원격 탭의 안내와 복사 단추도 그 종류의 접두사를 쓴다. DM을 권한다.
3. 성공하면 보낸 사람이 허용 사용자에 들어간다. 방에서 보냈으면 그 방도 허용 방에 들어간다.

규칙은 아래와 같다.

- **코드 저장.** `connectors.json`에는 코드의 SHA-256 해시, 만료 시각, 시도 횟수만 둔다. 그래서 리스를 가진 창이 어디든 코드를 확인한다. 코드 글자는 페어링을 누른 창에만 보인다.
- **틀린 코드.** 빈 코드를 포함해 틀린 코드는 시도 한 번으로 센다. 5번 틀리면 코드를 버린다. 페어링 중이 아닐 때 `/pair`는 무시한다. 그래서 시도를 쓰지 않고는 페어링 중인지 알 수 없다.
- **허용되지 않은 사용자.** 메시지는 실행하지 않는다. DM이면 사용자마다 하루 한 번 "페어링이 필요해요. VS의 POMP 원격 탭에서 코드를 받아 `/pair 코드`를 보내세요."라고 알린다(이 기억은 VS를 다시 열면 지워진다). 방에서는 답하지 않는다. 허용되지 않은 사용자가 누른 버튼도 무시한다.
- **DM.** `allowDirect`(기본 켬)가 켜져 있으면 허용 사용자의 DM을 받는다.
- **방.** `allowRooms`(기본 켬)가 켜져 있고, 방이 허용 방이며, 보낸 사람이 허용 사용자일 때만 받는다.
- **목록 관리.** 원격 탭에서 사용자와 방을 지울 수 있다.

### 5.3 권한

연결마다 권한을 정한다. 라우트 규칙에서 따로 정할 수도 있다.

| 권한 | 뜻 |
| --- | --- |
| `ask` 승인 필요(기본) | 메신저 메시지를 실행하는 동안 모든 도구 승인을 묻는다. 권한 모드, "항상 허용" 목록, "이 세션 동안 허용"이 대신 답하지 않는다. 선택지는 "이번만 허용"과 거부뿐이고 VS 카드도 같다. 메신저와 VS 어느 쪽에서든 답할 수 있다. |
| `readOnly` 읽기 전용 | 파일을 바꾸거나 명령을 실행하는 도구를 막는다(읽기 전용 자동화와 같음). |
| `mode` POMP 설정 따름 | 그 대화의 권한 모드를 그대로 쓴다. |

메신저에서는 아래를 할 수 없다.

- "항상 허용"이나 "이 세션 동안 허용"을 주는 것
- yolo, 컴퓨터 사용, Persistent·Ultra를 켜는 것

VS에서 그 탭에 직접 입력하면 VS 사용자가 이어받고, 그 실행의 권한 제한이 풀린다. 다음 메신저 메시지에는 다시 권한이 걸린다.

대기열에 있는 메신저 메시지는 VS에서 **지금 보내기**를 할 수 없다. 돌고 있는 다른 턴에 끼어들면 그 메시지의 권한과 예산이 적용되지 않기 때문이다. 차례가 되면 자기 권한으로 실행된다.

### 5.4 한도

| 한도 | 기본값 | 뜻 |
| --- | --- | --- |
| `tokensPerMessage` | 200000 | 메시지 하나의 실행 예산. 넘으면 멈춘다. |
| `tokensPerDay` | 2000000 | 연결의 하루 토큰(로컬 날짜). 실행마다 남은 양이 그 실행의 예산 상한이 된다. |
| `messagesPerHour` | 30 | 연결의 시간당 실행 메시지 수 |
| `staleMinutes` | 10 | 이보다 오래된 메시지는 실행하지 않는다. 1440(하루)까지이고, 더 크면 1440으로 저장한다. |

모든 한도는 `0`이면 제한하지 않는다. 하루 토큰은 끝난 실행만 세므로, 동시에 돈 실행들은 합쳐서 조금 넘을 수 있다.

### 5.5 리스

한 연결은 한 창만 연다.

- **리스 파일.** `leases/<연결 id>.json`에 `{ pid, window, label, since, heartbeat, takeover }`를 쓴다. `window`는 창마다 만든 GUID, `label`은 창 이름(솔루션 이름)이다. 파일은 배타적으로 열어서 읽고 고친다.
- **갱신.** 소유 창이 10초마다 갱신한다. 30초 넘게 갱신이 없으면 다른 창이 가져갈 수 있다.
- **이 창으로 가져오기.** 리스 파일에 가져가기 요청(`takeover`)을 쓴다. 소유 창이 다음 갱신 때 연결을 닫고 리스를 놓으면 요청한 창만 가져간다. 요청이 걸려 있는 동안에는 2초마다 확인한다.
- **작업 영역 고정.** 연결에 작업 영역을 지정하면 그 작업 영역을 연 창만 리스를 잡는다. 지정하지 않으면 지금 작업 영역을 쓴다. 솔루션이 없는 창은 잡지 않는다.
- **다른 창의 설정 변경.** 허브가 `connectors.json`을 지켜보다가 다른 창이 바꾸면 바로 반영한다. 알림을 놓쳐도 15초마다 파일을 확인한다.
- **설정 파일 잠금.** 다른 창이 잠금을 3초 넘게 쥐고 있으면 원격 탭의 변경은 "다른 VS 창이 원격 연결 설정을 쓰고 있어요. 잠시 뒤에 다시 해 보세요." 오류로 끝난다. 잠금 없이 쓰지 않는다.
- **VS 닫기.** 메신저 연결이 닫히기를 2.5초까지만 기다린다. 그 사이 놓지 못한 리스는 30초 뒤 다른 창이 가져간다.

## 6. 라우팅과 대화 매핑

- **대상 정하기.** 위에서부터 먼저 맞는 것을 쓴다.
  1. 그 키에 `/agent`·`/team`·`/main`으로 정한 대상
  2. 방과 스레드가 맞는 라우트 규칙
  3. 방이 맞는 라우트 규칙
  4. 연결의 기본 대상
- **라우트 규칙.** 방, 스레드(선택), 대상, 권한(선택), 이름표를 정한다. 예를 들면 아래와 같다.
  - `#bug-triage` → `@debugger` 읽기 전용
  - DM → POMP 승인 필요
  - `#plan` → 팀
- **대화 정책.** 연결마다 정한다.
  - `room`(기본): 방마다 한 대화
  - `thread`: 스레드마다 한 대화. 스레드 밖 메시지는 방 대화로 간다.
  - `shared`: 연결 전체가 한 대화
- **매핑 저장.** `sessions/<연결 id>/<sha256(작업 영역 경로)>.json`에 키별 `{ sessionId, target, title, updatedAt }`를 쓴다.
- **새 대화.** 매핑된 대화가 없어졌거나 대상이 바뀌었으면 새 대화를 추가 탭으로 연다. 이름은 `{연결 이름} · {보낸 사람 또는 방 이름}`이다.
- **탭 배지.** 매핑된 대화의 탭에는 메신저 배지가 붙는다(`conversation/tabsState`의 `tabs[].remote`). 메신저 대화는 같은 에이전트의 다른 대화가 열려 있어도 자기 탭으로 열린다.

## 7. 메신저 명령

| 명령 | 동작 |
| --- | --- |
| `/help` | 명령 목록. `/start`도 같다(Telegram이 첫 DM에 보낸다). |
| `/pair 코드` | 페어링(§5.2) |
| `/new` | 이 방(또는 스레드)에서 새 대화를 시작한다. |
| `/sessions` | 이 대상의 최근 대화 10개를 번호와 함께 보인다. `/sessions 3`은 그 대화로 바꾼다. |
| `/agent` | 역할 목록. `/agent 이름`은 그 역할과 대화한다. |
| `/team` | 팀 목록. `/team 이름`은 그 팀과 대화한다. |
| `/main` | 설정된 기본 에이전트를 사용한다. |
| `/stop` | 이 방 대화의 진행 중인 답을 멈춘다. |
| `/resume` | 멈춘 대기열을 다시 시작한다(`/stop`이나 오류 뒤). |
| `/status` | 연결, 대상, 대화, 모델, 진행 상태(답하는 중·승인이나 답 기다리는 중·쉬는 중), 오늘 사용량. 멈춘 대기열에 메시지가 있으면 진행 상태 옆에 `일시정지됨 · /resume`을 함께 보인다. |
| `/model` | 지금 모델과 고를 수 있는 모델. `/model 공급자/id`는 이 대화의 모델을 바꾼다. 목록을 15초까지 기다리고, 그래도 없으면 잠시 뒤에 다시 하라고 답한다. |

- 이름은 id나 표시 이름으로 찾는다(대소문자 무시).
- `/agent`·`/team`·`/main`으로 대상을 바꾸면 다음 메시지부터 그 대상과 새 대화를 한다. 그때까지 `/status`·`/model`·`/stop`·`/resume`은 "아직 대화가 없어요"로 답한다.
- 대기열이 멈춰 메시지가 기다리면 상태 메시지에 `/resume` 안내가 붙는다.
- 모든 명령은 `!`로도 쓴다. Slack과 Mattermost는 `/`를 자기 명령으로 가로채므로 `!help`처럼 `!`를 쓴다. POMP의 답과 안내도 그 종류의 접두사(`ChannelTypeInfo.CommandPrefix`)로 명령을 적는다.

## 8. 외부 어댑터 프로토콜 v1

내장되지 않은 메신저를 잇는다. 세 가지 방식이 같은 메시지 집합을 쓴다.

| 방식 | 연결 |
| --- | --- |
| `stdio` | POMP가 프로그램을 띄워 표준 입출력으로 주고받는다(MCP stdio 방식). |
| `websocket` | POMP가 중계 서버에 WebSocket으로 접속한다. |
| `webhook` | POMP가 `127.0.0.1` 포트로 받고, 지정한 URL로 POST한다. |

메시지는 `type` 필드가 있는 JSON 객체다. UTF-8 기준 한 메시지는 1 MB를 넘지 않는다. 시각은 ISO 8601 문자열이나 Unix 밀리초다.

### 8.1 어댑터 → POMP

| `type` | 필드 |
| --- | --- |
| `hello` | `protocol: 1`, `name`, `capabilities { buttons, edit, threads, attachments, approvals, maxMessageLength, markup }`. stdio·websocket에서 첫 메시지이고 15초 안에 보내야 한다. |
| `message.in` | `id`, `room`, `roomName?`, `thread?`, `user`, `userName?`, `direct`, `addressed?`, `text`, `at`, `files?` |
| `action.in` | `id?`, `room`, `thread?`, `user`, `userName?`, `direct?`, `action`(버튼 id), `messageId`, `at` |
| `result` | `re`, `ok`, `messageId?`, `error?`: POMP 요청 하나에 대한 답 |
| `state` | `state`(`connecting`, `connected`, `reconnecting`, `error`), `detail?` |
| `identity` | `identity`(봇 표시 이름) |
| `log` | `level`(`debug`, `info`, `warn`, `error`), `message` |

- **`files`.** 항목마다 `{ name, mediaType?, size?, url? | path? | base64? }` 중 하나의 출처를 쓴다. 파일은 20 MB까지 받고, 규칙에 맞지 않는 파일은 메시지에서 빼고 로그에 남긴다.
  - `path`는 stdio 어댑터에서만 받는다. 로컬 드라이브의 전체 경로(`C:\…`)인 일반 파일만 열고, UNC(`\\서버\…`, `//서버`), 장치 경로(`\\?\`, `\\.\`), 상대 경로, 네트워크 드라이브는 거절한다. 웹훅과 WebSocket이 보낸 `path`는 늘 거절한다.
  - `url`은 http·https만 인증 없이 GET한다. 리디렉션은 3번까지 따라가고 단계마다 다시 검사한다. 이 PC(루프백), 링크 로컬(클라우드 메타데이터 `169.254.169.254` 포함), 멀티캐스트·브로드캐스트 주소는 늘 거절한다. 사설망(10/8, 172.16/12, 192.168/16, 100.64/10, fc00::/7)은 고급 설정 **사내망 파일 허용**(`privateFileHosts`, 기본 꺼짐)을 켰을 때만 받는다. 이름은 POMP가 직접 확인한 주소로만 접속한다.
- **`addressed`.** 빼면 `direct`이거나 텍스트가 `/`·`!`로 시작할 때 참으로 본다. `action.in`은 늘 참이다.
- **`hello` 기본값.** `protocol`이 없으면 1, `markup`이 없으면 `plain`, `maxMessageLength`가 없으면 4000이다. 길이는 100~100000으로 자른다.
- **`hello` 전.** `log` 말고는 기록만 하고 버린다.

### 8.2 POMP → 어댑터

| `type` | 필드 |
| --- | --- |
| `init` | `protocol: 1`, `connector { id, name }`, `test?`. 비밀 값은 넣지 않는다. `test: true`는 원격 탭의 연결 테스트다. 어댑터는 `hello`만 답하고 아무것도 받지 않으며(폴링, 업데이트 소비 없음), POMP가 곧 `shutdown`을 보낸다. |
| `message.send` | `re`, `room`, `thread?`, `text`, `markup`, `buttons?[{ id, label, style }]`, `replyTo?`, `file?{ name, mediaType, base64 }` |
| `message.edit` | `re`, `messageId`, `room`, `thread?`, `text`, `markup`, `buttons?` |
| `approval.ask` | `re`, `promptId`, `room`, `thread?`, `title`, `detail?`, `options[{ id, label, style }]`. `capabilities.approvals`일 때만 보낸다. 답은 `action.in`의 `action`에 선택지 id를 넣어 보낸다. |
| `shutdown` | 없음 |
| `ping` | 없음. 웹훅의 연결 테스트에서만 `outboundUrl`로 보낸다(`re` 없음). 15초 안에 `2xx`면 통과하고 본문은 보지 않는다. |

`re`가 있는 요청에는 30초 안에 같은 `re`의 `result`가 하나 와야 한다. 보내기와 답 기다리기가 이 30초를 함께 쓴다. 어댑터가 입력을 읽지 않아 보내기가 막혀도 30초가 지나면 연결을 끊고(stdio는 프로세스 트리를 끝내고) 다시 연결한다. 연결이 끊기면 기다리던 요청은 바로 실패한다.

### 8.3 stdio

| 설정 | 뜻 |
| --- | --- |
| `command` | 실행 파일. 이름만 쓰면 PATH와 PATHEXT로 찾는다(`env`의 `PATH` 줄이 우선). `.cmd`·`.bat`은 cmd.exe로 띄운다. |
| `args` | 인수. 한 줄에 하나씩 쓴다(입력란의 예시도 그렇게 보인다). |
| `workingDirectory` | 작업 폴더(고급). 비우면 그 연결의 상태 폴더다. |
| `env` | 비밀 값. 한 줄에 `KEY=VALUE` 하나씩 쓴다. 값을 감싼 짝 맞는 따옴표 한 쌍(`"…"`, `'…'`)은 뗀다. |

- **입출력.** 표준 입출력에 한 줄에 JSON 하나(NDJSON, BOM 없는 UTF-8)를 쓴다. 표준 출력은 프로토콜 전용이고 진단은 표준 오류에 쓴다. 표준 오류는 POMP 로그로 간다.
- **시작.** 프로그램을 띄워 `init`을 보내고 `hello`를 기다린다. 처음 연결이 실패하면 켜기가 오류로 끝난다.
- **끝내기.** `shutdown`을 보내고 약 1.5초 뒤 프로세스 트리를 끝낸다. job object가 없으면 시스템 폴더의 `taskkill /T /F`를 쓰고, 끝날 때까지 프로세스 핸들을 쥐어 PID가 재사용되지 않게 한다.
- **비정상 종료.** 다시 연결 중으로 바뀌고 백오프(1초에서 60초까지 두 배씩) 뒤 다시 띄운다. 60초 넘게 살아 있었으면 백오프를 처음부터 센다.

### 8.4 WebSocket

| 설정 | 뜻 |
| --- | --- |
| `url` | `ws://` 또는 `wss://` |
| `token` | 비밀 값. `Authorization: Bearer <token>`으로 보낸다. |

- **메시지.** 텍스트 프레임 하나가 JSON 메시지 하나다. 바이너리 프레임은 버린다.
- **접속.** 접속하면 POMP가 `init`을 보내고 중계 서버가 `hello`로 답한다. 접속 제한 시간은 15초다.
- **끊김.** 끊기면 백오프 뒤 다시 접속한다.
- **WebSocket이 없는 시스템.** Windows 7처럼 WebSocket 클라이언트가 없으면 "Windows 8 이상 필요" 오류로 끝나고 다시 시도하지 않는다.

### 8.5 웹훅

| 설정 | 뜻 |
| --- | --- |
| `listenPort` | 받는 포트(기본 47620) |
| `outboundUrl` | POMP가 보내는 주소 |
| `secret` | 비밀 값. 서명 키다. |
| `buttons`, `edit`, `maxMessageLength`, `markup` | 능력(고급). 스레드는 늘 켜져 있고 첨부와 `approvals`는 없다. |

- **받기.** `POST http://127.0.0.1:<listenPort>/pomp/<연결 id>`로 받는다. `[::1]`(`localhost`)에서도 받는다. 원격 탭의 개요에 이 수신 주소가 복사 단추와 함께 나온다. 본문은 §8.1 메시지 하나이고 `hello`는 쓰지 않는다(`hello`·`result`는 받기만 하고 무시한다). 본문은 `Content-Length`나 `chunked`로 1 MB까지 받는다. 성공하면 `202`다.
- **재전송 막기.** 같은 서명은 한 번만 받는다. 중계 쪽이 다시 보낼 때는 새 시각으로 다시 서명한다.
- **헤더 먼저.** 본문을 읽거나 `100 Continue`를 보내기 전에 헤더만으로 거른다. 순서는 경로(`404`), 메서드(`405`), 길이(`411` 길이도 chunked도 없음, `400` 잘못된 `Transfer-Encoding`, `413` `Content-Length` 1 MB 초과)다. 그다음 연결 id, 시각(±5분), 서명 형식(`sha256=` + 16진수 64자), 이미 받은 서명을 보고 하나라도 틀리면 `401`이다.
- **본문.** 헤더를 통과해야 `100 Continue`를 보내고 본문을 읽는다. HMAC이 틀리면 `401`, chunked 본문이 1 MB를 넘으면 `413`, JSON이 아니거나 `type`이 없으면 `400`이다.
- **그 밖의 응답.** 멈춘 뒤에는 `503`이다. 헤더가 16 KB를 넘으면 응답 없이 연결을 닫는다. 응답마다 연결을 닫는다.
- **연결 테스트.** 포트를 잠깐 열어 보고(이미 쓰는 중이면 오류), `outboundUrl`로 서명한 `ping`을 보내 `2xx`인지 본다.
- **보내기.** `outboundUrl`로 §8.2 메시지 하나를 POST한다. `init`과 `shutdown`은 보내지 않는다. 리디렉션은 따라가지 않는다.
  - 응답 본문이 JSON이면 `{ ok, messageId?, error? }`로 읽는다.
  - 빈 `2xx`는 성공이다. `2xx`가 아니면 상태 코드만 담은 오류다.
  - 응답 제한 시간은 15초다.
- **서명.** 양방향 모두 아래 헤더를 쓴다. 비교는 상수 시간이다.
  - `X-Pomp-Connector: <연결 id>`
  - `X-Pomp-Timestamp: <Unix 초>`
  - `X-Pomp-Signature: sha256=<hex(HMAC-SHA256(secret, timestamp + "." + 본문))>`
- **외부 노출.** `127.0.0.1` 포트를 밖으로 열려면 사용자가 터널(ngrok, cloudflared 등)을 따로 쓴다.

### 8.6 예제 어댑터

[`remote-channels-sample-adapter.mjs`](remote-channels-sample-adapter.mjs)는 브라우저 채팅 페이지 하나를 메신저로 쓰는 stdio 어댑터다. Node 18 이상이면 의존성 없이 돈다.

1. 원격 탭 › 메신저 › 추가에서 종류 "외부 프로그램 (stdio)"를 고른다.
2. 명령에 `node`, 인수에 이 파일의 전체 경로를 쓴다. 환경 변수(선택)로 포트 `SAMPLE_PORT=8787`과 접속 토큰 `SAMPLE_TOKEN=<값>`을 정할 수 있다.
3. 켜면 POMP가 스크립트를 띄우고, 스크립트는 `hello`로 버튼과 수정 능력을 알린다. 원격 탭의 봇 이름은 `POMP (http://127.0.0.1:8787)`이다.
4. 토큰이 붙은 주소를 찾는다. 출력 창의 Pomp 로그에 `Sample chat: http://127.0.0.1:8787/?t=<토큰>`으로 나온다. 토큰은 켤 때마다 새로 만든다. `SAMPLE_TOKEN`을 정했으면 로그에는 `?t=***`로 가려지므로 정한 값을 직접 붙인다.
5. 같은 PC의 브라우저에서 그 주소를 열고 `/pair 코드`를 보낸 뒤 질문한다. 승인 버튼은 페이지 버튼으로 보이고, 상태 메시지는 그 자리에서 고쳐진다.

- **보호.** 페이지는 토큰이 맞고, Host가 `127.0.0.1`·`localhost`이고, 다른 사이트에서 온 요청이 아닐 때만 받는다(아니면 `403`). POST는 `application/json`만 받는다. 다른 웹 페이지가 이 어댑터로 프롬프트를 보내거나 승인을 누를 수 없다.
- **실제 메신저로 바꾸기.** 페이지 부분을 메신저 API(봇 폴링, 웹훅, SDK)로 바꾼다. 표준 출력은 프로토콜 전용이고 진단은 표준 오류에 쓴다.

## 9. 내장 어댑터

| 종류 | 받기 | 버튼 | 수정 | 스레드 | 첨부 | 최대 길이 | 서식 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Telegram | 롱 폴링(`getUpdates`) | 예 | 예 | 포럼 토픽 | 예 | 4096 | html |
| Discord | Gateway WebSocket | 예 | 예 | 예(스레드 채널을 부모 채널의 스레드로) | 예 | 2000 | markdown |
| Slack | Socket Mode | 예 | 예 | 예(`thread_ts`) | 예 | 3000 | slack |
| Mattermost | WebSocket | 아니요 | 예 | 예(`root_id`) | 예 | 4000 | markdown |
| Matrix | `/sync` 롱 폴링 | 아니요 | 예(`m.replace`) | 예(`m.thread`) | 예 | 8000 | markdown(HTML로 보냄) |

내장 어댑터에 공통인 규칙은 아래와 같다.

- **토큰 확인.** 시작할 때 토큰을 확인한다. 거부되면 오류로 표시하고, 설정을 바꾸거나 연결을 껐다 켤 때까지 다시 시도하지 않는다. 실행 중에 토큰이 취소되거나 만료돼도 같다. Discord가 다시 접속하지 말라는 종료 코드(4004, 4010~4014)를 보낼 때도 같다. 오류 문구에 토큰은 없다.
- **시작 확인.** Discord의 READY나 Slack의 hello가 15초 안에 오지 않으면 시작 실패로 보고 다시 시도한다. 연결됨으로 잘못 보이지 않는다.
- **연결 테스트.** 원격 탭의 연결 테스트는 토큰과 주소만 확인하고 메시지를 받지 않는다(Telegram `getMe`·웹훅 확인, Discord 토큰·Gateway 주소, Slack 봇 토큰·앱 토큰, Mattermost `users/me`, Matrix `whoami`). 그래서 밀린 메시지를 가져가거나 다른 연결과 부딪치지 않는다.
- **네트워크 오류.** 백오프(1초에서 60초까지 두 배씩)로 다시 연결한다.
- **첨부.** 메신저가 알려 준 크기나 `Content-Length`가 20 MB를 넘는 파일은 내려받지 않는다. 내려받는 동안에도 메모리에 다 올리지 않고 흘려 보내며 20 MB에서 끊는다.
- **429.** 기다리라는 시간이 30초 이하일 때만 두 번까지 다시 보낸다.
- **전체 알림 막기.** 답에 `@everyone`, `@here`, `@channel`, `@all`, `@room`이 들어 있어도 알림을 울리지 않는다. Discord는 `allowed_mentions`를 비우고, Slack은 `<!channel>` 같은 표기를 이스케이프하고, Mattermost는 `disable_group_highlight`를, Matrix는 빈 `m.mentions`를 보낸다.
- **서버 주소.** 자체 서버나 테스트 서버를 쓰려면 고급의 API 주소를 바꾼다(Mattermost·Matrix는 서버 주소 자체).

### 9.1 Telegram

1. Telegram에서 @BotFather에게 `/newbot`을 보내 이름과 사용자 이름을 정하고 봇 토큰을 복사한다.
2. 원격 탭에서 Telegram 연결을 만들고 토큰을 넣은 뒤 켠다. 봇에 웹훅이 걸려 있으면 롱 폴링을 쓸 수 없어 연결되지 않는다. POMP는 웹훅을 지우지 않으니 `deleteWebhook`으로 직접 지운다. 지우면 다음 재시도 때 연결된다.
3. 봇에게 DM을 보내거나, 그룹에 넣고 `@봇` 멘션, 봇 메시지에 대한 답장, `/명령`으로 부른다.
4. 그룹의 모든 메시지를 봇이 보게 하려면 @BotFather의 `/setprivacy`로 프라이버시 모드를 끈다. 멘션과 명령은 켜 둔 채로도 받는다.
5. DM에서 `/pair 코드`로 페어링한다.

- 받은 업데이트 위치는 연결의 상태 폴더에 봇마다 저장해서, 다시 켜도 같은 메시지를 다시 받지 않는다. 파일을 통째로 바꿔 쓰므로 쓰는 도중에 꺼져도 깨지지 않는다.
- 실행 중에 토큰이 거부되면(401·404) 오류로 표시하고 받기를 멈춘다.
- 다른 곳에서 같은 봇으로 `getUpdates`를 하면(409) 오류로 표시하고 백오프로 다시 시도한다.
- 첨부 설명은 1024자까지라서, 더 긴 글과 파일은 글 메시지 다음에 파일을 보낸다.
- Telegram이 HTML을 받아들이지 않으면(400 "can't parse entities") 서식 없는 글로 한 번 다시 보낸다. 답과 승인 요청이 사라지지 않는다.

### 9.2 Discord

1. Discord Developer Portal › New Application › Bot에서 토큰을 재발급(Reset Token)해 복사한다.
2. OAuth2 › URL Generator에서 scope `bot`, 권한 View Channels·Send Messages·Read Message History·Attach Files로 서버에 초대한다.
3. 원격 탭에 토큰을 넣고 켠다. DM, 멘션, 봇 메시지에 대한 답장, `!명령`을 받는다.
4. 서버 채널의 모든 메시지를 읽으려면 Bot 페이지에서 Message Content Intent를 켜고 POMP에서 "서버 메시지 읽기"를 켠다. 포털에서 켜지 않고 이 옵션만 켜면 연결이 오류(4014)로 멈춘다.
5. 봇에게 DM으로 `!pair 코드`를 보낸다.

- Message Content intent가 없으면 서버 채널에서는 봇을 멘션해서 보낸다(`@봇 !pair 코드`). 봇을 호출(ping)하지 않는 답장은 봇에게 보이지 않는다.
- 스레드는 그 채널의 스레드로 이어진다. 허용한 채널 안의 스레드는 따로 허용하지 않아도 되고, 답은 그 스레드에 보낸다.
- DM은 봇과 같은 서버에 있는 사용자만 보낼 수 있다.
- 다른 봇의 메시지는 모두 버린다.

### 9.3 Slack

1. api.slack.com/apps › Create New App. Socket Mode를 켜고 `connections:write` 범위의 앱 수준 토큰(`xapp-`)을 만든다.
2. OAuth & Permissions의 봇 범위: `chat:write`, `app_mentions:read`, `im:history`, `channels:history`, `groups:history`, `files:read`, `files:write`, `users:read`.
3. Event Subscriptions의 봇 이벤트로 `message.im`, `app_mention`을 넣는다(스레드를 따라가려면 `message.channels`·`message.groups`도). Interactivity를 켜고, App Home에서 Messages 탭의 메시지를 허용한다.
4. 앱을 설치하고 봇 토큰(`xoxb-`)과 앱 토큰을 원격 탭에 넣은 뒤, 채널에 봇을 초대한다(`/invite @봇`).
5. Slack은 `/`를 앱 명령으로 가로채므로 `!pair 코드`, `!help`, `!new`, `!stop`처럼 `!`를 쓴다.

- 보낸 사람 이름은 `users:read`가 있어야 보인다.
- Slack의 답장은 스레드뿐이라, 스레드 밖 메시지에 대한 답은 같은 채널에 보낸다.
- 채널에서 봇이 시작했거나 글을 쓴 스레드의 답글은 멘션 없이도 봇에게 한 말로 본다.
- 다른 봇과 앱의 메시지는 모두 버린다. 봇끼리 주고받는 고리가 생기지 않는다.
- 실행 중에 봇 토큰이나 앱 토큰이 취소·만료되면(`token_revoked`, `invalid_auth` 등) 오류로 표시하고 받기를 멈춘다. Slack이 Socket Mode 연결을 끄거나 앱이 지워져도(`link_disabled`) 같다.

### 9.4 Mattermost

1. 시스템 콘솔 › 통합 › 봇 계정에서 봇을 만들고 토큰을 복사한다. 봇 계정을 쓸 수 없으면 프로필 › 보안 › 개인 액세스 토큰을 만든다.
2. 원격 탭에서 Mattermost 연결을 만들고, 서버 주소(하위 경로 포함)와 토큰을 넣는다.
3. 봇이 읽을 채널에 봇을 추가한다. DM은 추가하지 않아도 받는다.
4. 봇에게 DM으로 `!pair 코드`를 보낸다. Mattermost는 `/`를 자기 명령으로 쓰므로 POMP 명령은 `!`로 시작한다(`!help`, `!new`).
5. 채널에서는 `@봇이름` 멘션, 봇이 쓴 글의 스레드, `!` 명령에만 답한다. 승인과 선택은 번호로 답한다.

- 버튼은 Mattermost 서버가 접속할 수 있는 콜백 주소가 있어야 해서 쓰지 않는다.
- 끊긴 연결은 30초 간격 핑으로 늦어도 약 75초 안에 알아채고, 놓친 이벤트를 이어 받는다.
- 봇에게 한 말이 아닌 글은 첨부 정보를 조회하지 않는다. 느린 파일 API가 연결을 붙잡지 않는다.

### 9.5 Matrix

1. 홈서버에 봇으로 쓸 사용자를 만든다.
2. 그 사용자로 한 번 로그인해 액세스 토큰을 받는다. Element에서는 설정 › 도움말 및 정보 › 고급 › 액세스 토큰에 있고, 그 세션은 로그아웃하지 않는다. 로그인 API(`POST /_matrix/client/v3/login`)로 받아도 된다.
3. 원격 탭에서 Matrix 연결을 만들고, 홈서버의 클라이언트 API 주소와 토큰을 넣는다.
4. 봇에게 DM 초대를 보낸 뒤 `/pair 코드`를 보낸다. 방에서 쓰려면 **초대 수락**을 `all`로 바꾼 뒤 초대하거나, 봇을 직접 방에 넣는다.
5. 종단 간 암호화된 방은 읽을 수 없다. 암호화하지 않은 방이나 DM을 쓴다.

- **초대 수락**(`autoJoin`)은 `direct`(기본, DM 초대만), `all`, `off` 중 하나다.
- DM은 봇의 `m.direct`에 있거나 `is_direct` 초대로 들어간 방에서 그 상대가 보낸 메시지뿐이다. 두 명만 있는 일반 방도 방으로 보고, 방 허용 목록을 따른다.
- 처음 켤 때는 지난 기록을 건너뛰고 그 뒤 메시지부터 받는다. sync 위치와 DM 목록은 상태 폴더에 계정·홈서버별로 저장한다.
- 답은 Markdown을 HTML로 바꾼 `formatted_body`와 서식 없는 `body`를 함께 보낸다. 깔끔하게 바꿀 수 없는 표기는 글자 그대로 두고, `formatted_body`에서는 제어 문자를 뺀다.
- 미디어가 다른 주소(CDN)로 리디렉션되면 그쪽에는 액세스 토큰을 보내지 않는다.

## 10. UI 프로토콜

### 10.1 `remote/state` (호스트 → UI)

`ui/ready` 때, 상태가 바뀔 때, `remote/command`에 답할 때 보낸다.

```jsonc
{
  "requestId": "…",          // remote/command에 대한 답일 때
  "ok": true,                // 답일 때
  "error": null,             // 답일 때 실패 이유
  "message": null,           // 답일 때 알림(예: 연결 시험 결과)
  "createdId": null,         // create의 답일 때 새 연결 id
  "window": "PompTestbed",
  "workspace": "C:\\Project\\PompTestbed",
  "types": [{
    "id": "telegram", "name": "Telegram", "nameKo": null, "builtIn": true, "order": 10, "commandPrefix": "/",
    "help": "…", "helpKo": "…",
    "capabilities": { "buttons": true, "edit": true, "threads": true, "attachments": true, "approvals": false, "maxMessageLength": 4096, "markup": "html" },
    "fields": [{ "key": "token", "label": "Bot token", "labelKo": "봇 토큰", "type": "secret", "required": true,
                 "default": null, "placeholder": null, "options": null, "advanced": false }]
  }],
  "targets": [{ "kind": "agent", "id": "debugger", "title": "Debugger" }, { "kind": "team", "id": "dev", "title": "개발팀" }],
  "connectors": [{
    "id": "c-a1b2c3d4", "type": "telegram", "name": "내 Telegram", "enabled": true,
    "values": { "apiBaseUrl": "" },          // 비밀이 아닌 값(문자열)
    "secrets": { "token": true },            // 비밀 값이 저장되어 있는지
    "workspace": null,                       // 고정한 작업 영역 또는 null
    "state": "connected",                    // off | connecting | connected | reconnecting | error | elsewhere | waiting
    "detail": null,                          // 상태 설명(오류 이유, 기다리는 이유)
    "identity": "@pomp_bot",
    "inboundUrl": null,                      // 받는 주소가 있는 종류(웹훅)만: "http://127.0.0.1:47620/pomp/c-a1b2c3d4"
    "lease": { "owner": "this", "label": "PompTestbed", "since": "2026-05-01T09:00:00Z", "takeoverPending": false }, // owner: this | other | none
    "access": "ask",                         // ask | readOnly | mode
    "sessionPolicy": "room",                 // room | thread | shared
    "defaultTarget": { "kind": "main", "id": null },
    "routes": [{ "id": "r-1", "room": "-100123", "thread": null, "label": "#bug-triage",
                 "target": { "kind": "agent", "id": "debugger" }, "access": "readOnly" }],
    "allowDirect": true, "allowRooms": true,
    "users": [{ "id": "12345", "name": "홍길동", "pairedAt": "…" }],
    "rooms": [{ "id": "-100123", "name": "bug-triage", "addedAt": "…" }],
    "limits": { "tokensPerMessage": 200000, "tokensPerDay": 2000000, "messagesPerHour": 30, "staleMinutes": 10 },
    "usage": { "day": "2026-05-01", "tokens": 12345, "messages": 7, "lastAt": "…" },
    "pairing": { "code": "ABCD-EFGH", "expiresAt": "…" },   // 페어링 중이 아니면 null. 코드는 페어링을 누른 창에만 있고 다른 창에는 null
    "capabilities": { "buttons": true, "edit": true, "threads": true, "attachments": true, "approvals": false, "maxMessageLength": 4096, "markup": "html" }
  }],
  "activity": [{ "id": "…", "at": "…", "connector": "c-a1b2c3d4", "level": "info", "kind": "message", "user": "홍길동", "room": "DM", "text": "…" }]
}
```

- **`builtIn`.** `order`가 100보다 작은 종류(내장 메신저)다. 원격 탭의 추가 화면은 이것으로 메신저와 직접 연동을 나눈다.
- **`nameKo`.** 한국어 화면의 종류 이름이다(외부 프로그램 (stdio), WebSocket 중계, 웹훅). `null`이면 `name`을 쓴다.
- **`commandPrefix`.** 메신저에서 POMP 명령 앞에 쓰는 글자다. Slack과 Mattermost는 `!`, 나머지는 `/`다. 페어링 안내와 복사 단추가 이것을 쓴다.
- **`inboundUrl`.** 종류의 `InboundUrl` 틀에서 `{id}`를 연결 id로, `{필드}`를 그 값(없으면 기본값)으로 채운다. 비밀 값은 채우지 않는다.
- **`state`.**

  | 값 | 뜻 |
  | --- | --- |
  | `off` | 꺼짐 |
  | `connecting` | 연결 중 |
  | `connected` | 연결됨 |
  | `reconnecting` | 다시 연결 중 |
  | `error` | 오류 |
  | `elsewhere` | 다른 창이 리스를 가짐 |
  | `waiting` | 켜져 있지만 이 창에서 시작할 수 없음: 작업 영역 없음, 다른 작업 영역에 고정, 필수 비밀 값 없음 |

- **`activity`.** 최신 100개를 최신 순으로 보낸다.
  - `kind`: `message`, `command`, `approval`, `pair`, `state`, `limit`, `stale`, `denied`
  - `text`: 메시지 앞부분 80자까지만 넣는다.

### 10.2 `remote/command` (UI → 호스트)

`{ requestId, action, ... }` 형식이고, 답은 같은 `requestId`를 단 `remote/state`다.

| `action` | 필드 |
| --- | --- |
| `refresh` | 없음 |
| `create` | `type`, `name`, `values`, `secrets { key: 값 }`, 정책 필드(`update`와 같음). 답에 `createdId`가 온다. |
| `update` | `id`와 바꿀 것만: `name`, `values`, `secrets`, `workspace`, `access`, `sessionPolicy`, `defaultTarget`, `allowDirect`, `allowRooms`, `limits`. `secrets`의 값이 문자열이면 바꾸고 `null`이면 지운다. 빠진 키는 그대로 둔다. |
| `delete` | `id` |
| `setEnabled` | `id`, `enabled` |
| `pair` | `id`. 코드는 상태의 `pairing`에 온다. |
| `cancelPairing` | `id` |
| `removeUser` | `id`, `user` |
| `removeRoom` | `id`, `room` |
| `setRoutes` | `id`, `routes`(전체 목록, `id`가 없으면 새로 만든다) |
| `takeLease` | `id` |
| `test` | `id`. 연결 테스트. 이 창이 연결을 쓰는 중이면 지금 상태를, 다른 창이 리스를 가졌으면 그 창을 알린다. 그 밖에는 임시 어댑터로 설정만 확인하고(`IRemoteChannelTester`: 메시지를 받지 않음) 결과를 `message`나 `error`로 답한다. |
| `clearActivity` | 기록 탭은 `ids` 배열에 지정한 활동만 삭제한다. 메신저에서 `ids`를 생략하면 전체 활동을 지운다. |

## 11. 저장 위치

`<POMP 데이터>/remote-channels/` 아래에 저장한다.

| 경로 | 내용 |
| --- | --- |
| `connectors.json` | 연결 목록(`version: 1`). 비밀 값은 DPAPI 암호문(base64)이다. 여러 창이 함께 쓰므로 잠금 파일로 고친다. |
| `leases/<id>.json` | 리스 |
| `state/<id>/` | 어댑터 상태(Telegram 업데이트 위치, Matrix sync 위치 등) |
| `sessions/<id>/<sha256(root)>.json` | 대화 매핑과 방별 대상 |
| `usage/<id>.json` | 하루 토큰, 시간당 메시지 |
| `activity.jsonl` | 활동 기록. 50줄마다 최근 500줄로 줄인다. |
| `inbox/<id>/<yyyyMMdd>/` | 받은 첨부. 7일 뒤 지운다. |

## 12. 제한

- **실제 계정 검증.** 내장 어댑터는 각 플랫폼 API 형식을 흉내 낸 로컬 서버로 검증했다. 실제 계정과 서버에서는 확인하지 않았다.
- **Matrix.** 암호화된 방의 메시지와 첨부는 읽지 못한다.
- **Mattermost, Matrix.** 버튼이 없어 승인과 선택을 텍스트로 받는다.
- **Discord.** 서버 채널의 메시지를 모두 읽으려면 Message Content intent가 있어야 한다. 없으면 멘션과 DM만 받는다.
- **Slack, Mattermost.** `/` 명령은 메신저가 가로채므로 `!`를 쓴다.
- **VS가 꺼져 있을 때.** 그동안 받은 메시지는 VS가 켜진 뒤 `staleMinutes` 규칙에 따라 버리거나 실행한다.
- **페어링 코드.** 코드 글자는 페어링을 누른 창에서만 볼 수 있다.
