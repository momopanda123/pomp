using System.Globalization;
using Pomp.Hosting;

namespace Pomp.Features.RemoteChannels
{
    /// <summary>The hub's user-facing texts (Remote tab errors and messenger replies), Korean or English as POMP's UI language.</summary>
    internal static class RemoteChannelTexts
    {
        private static string P(string korean, string english) => PompLanguage.Pick(korean, english);

        private static string N(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

        // Remote tab

        public static string StoreUnreadable => P("원격 연결 설정 파일을 읽을 수 없어요. 파일을 확인하세요.", "The remote connections file cannot be read. Check the file.");
        public static string ConnectorNotFound => P("연결을 찾을 수 없어요.", "The connection was not found.");
        public static string StoreBusy => P("다른 VS 창이 원격 연결 설정을 쓰고 있어요. 잠시 뒤에 다시 해 보세요.", "Another VS window is writing the remote connections. Try again shortly.");
        public static string UnknownType => P("알 수 없는 메신저 종류예요.", "Unknown messenger type.");
        public static string NameRequired => P("이름을 입력하세요(80자 이하).", "Enter a name (80 characters at most).");
        public static string Required(string label) => P($"{label}을(를) 입력하세요.", $"Enter {label}.");
        public static string InvalidNumber(string label) => P($"{label}에는 정수를 입력하세요.", $"{label} must be a whole number.");
        public static string InvalidUrl(string label) => P($"{label}이(가) 올바른 주소가 아니에요.", $"{label} is not a valid address.");
        public static string InvalidOption(string label) => P($"{label}에서 목록의 값을 고르세요.", $"Choose one of the listed values for {label}.");
        public static string InvalidBool(string label) => P($"{label} 값이 올바르지 않아요.", $"{label} must be on or off.");
        public static string InvalidWorkspace => P("작업 영역은 전체 폴더 경로로 입력하세요.", "Enter the workspace as a full folder path.");
        public static string InvalidAccess => P("권한 값이 올바르지 않아요.", "Invalid access.");
        public static string InvalidSessionPolicy => P("대화 정책 값이 올바르지 않아요.", "Invalid conversation policy.");
        public static string InvalidTarget => P("대상이 올바르지 않아요. 역할이나 팀을 고르세요.", "Invalid target. Choose a role or a team.");
        public static string InvalidLimit => P("한도에는 0 이상의 정수를 입력하세요(0 = 제한 없음).", "Limits must be whole numbers of 0 or more (0 = unlimited).");
        public static string InvalidRoute => P("라우트 규칙에는 방과 대상이 필요해요.", "Every route needs a room and a target.");
        public static string CommandFailed => P("요청을 처리하지 못했어요. 로그를 확인하세요.", "The request failed. See the log.");
        public static string UnknownAction => P("알 수 없는 요청이에요.", "Unknown request.");
        public static string TestConnected(string who) => P($"연결돼 있어요 · {who}", $"Connected · {who}");
        public static string TestOk(string who) => P($"연결에 성공했어요 · {who}", $"Connection succeeded · {who}");
        public static string TestTimeout => P("연결 시험 시간이 지났어요.", "The connection test timed out.");
        public static string TestElsewhere(string label) => P($"다른 창({label})에서 연결돼 있어요.", $"Connected in another window ({label}).");
        public static string SecretUnreadable => P("저장된 비밀 값을 읽을 수 없어요. 다시 입력하세요.", "A saved secret cannot be read. Enter it again.");
        public static string WaitingNoWorkspace => P("작업 영역을 열면 시작해요.", "Starts when a workspace is open.");
        public static string WaitingPinned(string pin) => P($"고정한 작업 영역({pin})을 연 창에서만 시작해요.", $"Starts only in the window with its workspace ({pin}).");
        public static string WaitingSecret(string label) => P($"{label}이(가) 필요해요.", $"{label} is required.");
        public static string ElsewhereFree => P("다른 창이 가져가는 중이에요.", "Another window is taking it over.");
        public static string NotifyPaired(string connector, string user) => P($"{connector}: {user} 님이 페어링했어요.", $"{connector}: {user} paired.");
        public static string NotifyFailed(string connector, string detail) => P($"{connector} 연결 실패: {detail}", $"{connector} failed to connect: {detail}");

        // Messenger replies

        public static string PairingHint(string prefix) => P(
            $"페어링이 필요해요. VS의 POMP 원격 탭에서 코드를 받아 {prefix}pair 코드를 보내세요.",
            $"Pairing is required. Get a code in POMP's Remote tab in VS and send {prefix}pair CODE.");
        public static string PairOk => P("페어링했어요. 이제 메시지를 보내면 POMP가 답해요.", "Paired. Send a message and POMP will answer.");
        public static string PairWrong => P("코드가 맞지 않아요.", "Wrong code.");
        public static string PairExhausted => P("코드를 5번 틀려서 버렸어요. VS에서 새 코드를 받으세요.", "Five wrong tries: the code was dropped. Get a new one in VS.");
        public static string Stale(int count) => P(
            $"VS가 꺼져 있는 동안 받은 메시지 {count}개는 실행하지 않았어요. 필요하면 다시 보내 주세요.",
            $"{count} message(s) received while VS was off were not run. Send them again if needed.");
        public static string NoWorkspace => P("VS에 열린 작업 영역이 없어요.", "VS has no workspace open.");
        public static string UnknownCommand(string prefix) => P($"모르는 명령이에요. {prefix}help로 목록을 보세요.", $"Unknown command. See {prefix}help.");
        public static string Help(string p) => P(
            $"{p}new 새 대화\n{p}sessions [번호] 최근 대화 보기·바꾸기\n{p}agent [이름] 역할과 대화\n{p}team [이름] 팀과 대화\n{p}main POMP 기본 대화\n{p}stop 진행 중인 답 멈추기\n{p}resume 일시정지된 대화 다시 시작\n{p}status 상태\n{p}model [공급자/id] 모델 보기·바꾸기\n{p}pair 코드 페어링",
            $"{p}new new conversation\n{p}sessions [n] recent conversations / switch\n{p}agent [name] talk to a role\n{p}team [name] talk to a team\n{p}main POMP's own conversation\n{p}stop stop the running answer\n{p}resume resume a paused conversation\n{p}status status\n{p}model [provider/id] show / switch the model\n{p}pair CODE pair");
        public static string Resumed => P("대화를 다시 시작했어요.", "The conversation resumed.");
        public static string NothingPaused => P("일시정지된 대화가 없어요.", "Nothing is paused.");
        public static string ProgressPaused(string prefix) => P($"일시정지됨 · {prefix}resume", $"paused · {prefix}resume");
        public static string PausedHint(string prefix) => P($"{prefix}resume으로 다시 시작해요", $"{prefix}resume to continue");
        public static string ModelsUnavailable => P("모델 목록을 아직 받지 못했어요. 잠시 뒤에 다시 해 보세요.", "The model list is not loaded yet. Try again shortly.");
        public static string TestState(string state, string? detail) => string.IsNullOrWhiteSpace(detail)
            ? P($"이 창에서 실행 중이에요 · {state}", $"Running in this window · {state}")
            : P($"이 창에서 실행 중이에요 · {state} · {detail}", $"Running in this window · {state} · {detail}");
        public static string NewConversation(string target) => P($"새 대화를 시작해요 · {target}", $"Starting a new conversation · {target}");
        public static string NoSessions => P("최근 대화가 없어요.", "No recent conversations.");
        public static string SessionsHint(string prefix) => P($"{prefix}sessions 번호로 그 대화로 바꿔요.", $"{prefix}sessions N switches to that conversation.");
        public static string SessionSwitched(string title) => P($"이 방은 이제 '{title}' 대화로 이어져요.", $"This room now continues '{title}'.");
        public static string SessionNumberInvalid => P("그 번호의 대화가 없어요.", "No conversation with that number.");
        public static string NoTargets(bool team) => team ? P("팀이 없어요.", "No teams.") : P("역할이 없어요.", "No roles.");
        public static string TargetsHint(string prefix, bool team) => team
            ? P($"{prefix}team 이름으로 그 팀과 대화해요.", $"{prefix}team NAME talks to that team.")
            : P($"{prefix}agent 이름으로 그 역할과 대화해요.", $"{prefix}agent NAME talks to that role.");
        public static string TargetSet(string title) => P($"이제 {title}와(과) 대화해요.", $"Now talking to {title}.");
        public static string TargetNotFound(string name) => P($"'{name}'을(를) 찾을 수 없어요.", $"'{name}' was not found.");
        public static string StopDone => P("멈췄어요.", "Stopped.");
        public static string NothingRunning => P("진행 중인 답이 없어요.", "Nothing is running.");
        public static string NoConversation => P("아직 대화가 없어요. 먼저 메시지를 보내세요.", "No conversation yet. Send a message first.");
        public static string ModelCurrent(string model) => P($"모델: {model}", $"Model: {model}");
        public static string ModelHint(string prefix) => P($"{prefix}model 공급자/id로 바꿔요.", $"{prefix}model provider/id switches it.");
        public static string ModelSet(string model) => P($"모델을 {model}(으)로 바꿨어요.", $"Model switched to {model}.");
        public static string ModelNotFound(string model) => P($"모델 '{model}'을(를) 찾을 수 없어요.", $"Model '{model}' was not found.");
        public static string StatusText(string connector, string target, string? conversation, string? model, string progress, long tokens, long messages) => P(
            $"연결: {connector}\n대상: {target}\n대화: {conversation ?? "없음"}\n모델: {model ?? "-"}\n진행: {progress}\n오늘: {N(tokens)} 토큰 · 메시지 {N(messages)}개",
            $"Connection: {connector}\nTarget: {target}\nConversation: {conversation ?? "none"}\nModel: {model ?? "-"}\nProgress: {progress}\nToday: {N(tokens)} tokens · {N(messages)} messages");
        public static string ProgressIdle => P("쉬는 중", "idle");
        public static string ProgressRunning(int queued) => queued > 0 ? P($"답하는 중 · 대기 {queued}개", $"answering · {queued} queued") : P("답하는 중", "answering");
        public static string ProgressWaiting => P("승인이나 답을 기다리는 중", "waiting for an approval or answer");
        public static string LimitHour(long limit) => P($"시간당 메시지 한도({N(limit)}개)를 넘었어요. 잠시 뒤에 다시 보내 주세요.", $"The hourly message limit ({N(limit)}) is reached. Try again later.");
        public static string LimitDay(long limit) => P($"오늘 토큰 한도({N(limit)})를 넘었어요. 내일 다시 보내 주세요.", $"Today's token limit ({N(limit)}) is reached. Try again tomorrow.");
        public static string AttachmentsSkipped(int count) => P($"첨부 {count}개는 받지 않았어요(최대 5개, 개당 20 MB).", $"{count} attachment(s) were not taken (5 at most, 20 MB each).");
        public static string DeliverFailed => P("메시지를 전달하지 못했어요.", "The message could not be delivered.");
        public static string EmptyMessage => P("(첨부)", "(attachments)");

        // Activity (Remote tab)

        public static string ActivityConnected(string? identity) => identity == null ? P("연결됨", "Connected") : P($"연결됨 · {identity}", $"Connected · {identity}");
        public static string ActivityError => P("오류", "Error");
        public static string ActivityPaired => P("페어링됨", "Paired");
        public static string ActivityWrongCode => P("틀린 페어링 코드", "Wrong pairing code");
        public static string ActivityCodeDropped => P("5번 틀려 페어링 코드를 버림", "Pairing code dropped after 5 wrong tries");
        public static string ActivityButton => P("버튼 누름", "Button press");
        public static string ActivityAnswer(string title, string answer) => $"{title} → {answer}";
        public static string ActivityTextAnswer => P("(입력)", "(text)");

        // Progress

        public static string Received(string target) => P($"📨 접수 · {target}", $"📨 Received · {target}");
        public static string Working(int seconds) => P($"⚙️ 작업 중 · {seconds}초", $"⚙️ Working · {seconds}s");
        public static string Waiting(string? detail) => string.IsNullOrWhiteSpace(detail) ? P("⏸ 대기 중", "⏸ Waiting") : P($"⏸ 대기 중 · {detail}", $"⏸ Waiting · {detail}");
        public static string WaitingApproval => P("🔐 승인 대기", "🔐 Waiting for approval");
        public static string WaitingAnswer => P("❓ 답 대기", "❓ Waiting for an answer");
        public static string Done(int seconds) => P($"✅ 완료 · {seconds}초", $"✅ Done · {seconds}s");
        public static string Failed(string? reason) => string.IsNullOrWhiteSpace(reason) ? P("⚠️ 실패", "⚠️ Failed") : P($"⚠️ 실패 · {reason}", $"⚠️ Failed · {reason}");
        public static string Stopped(string? reason) => string.IsNullOrWhiteSpace(reason) ? P("⏹ 중지됨", "⏹ Stopped") : P($"⏹ 중지됨 · {reason}", $"⏹ Stopped · {reason}");
        public static string EmptyAnswer => P("(빈 답)", "(empty answer)");
        public static string SeeVs => P("전체 내용은 VS에서 확인하세요.", "See VS for the full answer.");

        // Prompts

        public static string Allow => P("허용", "Allow");
        public static string Deny => P("거부", "Deny");
        public static string Yes => P("예", "Yes");
        public static string No => P("아니요", "No");
        public static string ApprovalHeader(string title) => P($"🔐 승인이 필요해요 · {title}", $"🔐 Approval needed · {title}");
        public static string QuestionHeader(string title) => $"❓ {title}";
        public static string ApprovalInstructions => P("1 = 허용, 2 = 거부", "1 = allow, 2 = deny");
        public static string ConfirmInstructions => P("1 = 예, 2 = 아니요", "1 = yes, 2 = no");
        public static string SelectInstructions => P("번호나 선택지로 답하세요.", "Answer with a number or a choice.");
        public static string InputInstructions => P("다음 메시지가 답이 돼요.", "Your next message is the answer.");
        public static string Answered(string label, string user) => P($"→ {label} · {user}", $"→ {label} · {user}");
        public static string HandledInVs => P("VS에서 처리했어요.", "Handled in VS.");
        public static string PromptGone => P("이 질문은 이미 끝났어요.", "This question is already closed.");
    }
}
