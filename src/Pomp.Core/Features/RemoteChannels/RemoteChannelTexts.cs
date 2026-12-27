using System.Globalization;
using Pomp.Hosting;

namespace Pomp.Features.RemoteChannels
{
    /// <summary>The hub's user-facing texts (Remote tab errors and messenger replies), Korean or English as POMP's UI language.</summary>
    internal static class RemoteChannelTexts
    {
        private static string P(string korean, string english) => PompLanguage.Pick(korean, english);

        private static string P(string korean, string english, params object?[] values) => PompLanguage.Pick(korean, english, values);

        private static string N(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

        // Remote tab

        public static string StoreUnreadable => P("원격 연결 설정 파일을 읽을 수 없어요. 파일을 확인하세요.", "The remote connections file cannot be read. Check the file.");
        public static string ConnectorNotFound => P("연결을 찾을 수 없어요.", "The connection was not found.");
        public static string StoreBusy => P("다른 VS 창이 원격 연결 설정을 쓰고 있어요. 잠시 뒤에 다시 해 보세요.", "Another VS window is writing the remote connections. Try again shortly.");
        public static string UnknownType => P("알 수 없는 메신저 종류예요.", "Unknown messenger type.");
        public static string NameRequired => P("이름을 입력하세요(80자 이하).", "Enter a name (80 characters at most).");
        public static string Required(string label) => P("{0}을(를) 입력하세요.", "Enter {0}.", label);
        public static string InvalidNumber(string label) => P("{0}에는 정수를 입력하세요.", "{0} must be a whole number.", label);
        public static string InvalidUrl(string label) => P("{0}이(가) 올바른 주소가 아니에요.", "{0} is not a valid address.", label);
        public static string InvalidOption(string label) => P("{0}에서 목록의 값을 고르세요.", "Choose one of the listed values for {0}.", label);
        public static string InvalidBool(string label) => P("{0} 값이 올바르지 않아요.", "{0} must be on or off.", label);
        public static string InvalidWorkspace => P("작업 영역은 전체 폴더 경로로 입력하세요.", "Enter the workspace as a full folder path.");
        public static string InvalidAccess => P("권한 값이 올바르지 않아요.", "Invalid access.");
        public static string InvalidSessionPolicy => P("대화 정책 값이 올바르지 않아요.", "Invalid conversation policy.");
        public static string InvalidTarget => P("대상이 올바르지 않아요. 역할이나 팀을 고르세요.", "Invalid target. Choose a role or a team.");
        public static string InvalidLimit => P("한도에는 0 이상의 정수를 입력하세요(0 = 제한 없음).", "Limits must be whole numbers of 0 or more (0 = unlimited).");
        public static string InvalidRoute => P("라우트 규칙에는 방과 대상이 필요해요.", "Every route needs a room and a target.");
        public static string CommandFailed => P("요청을 처리하지 못했어요. 로그를 확인하세요.", "The request failed. See the log.");
        public static string UnknownAction => P("알 수 없는 요청이에요.", "Unknown request.");
        public static string TestConnected(string who) => P("연결돼 있어요 · {0}", "Connected · {0}", who);
        public static string TestOk(string who) => P("연결에 성공했어요 · {0}", "Connection succeeded · {0}", who);
        public static string TestTimeout => P("연결 시험 시간이 지났어요.", "The connection test timed out.");
        public static string TestElsewhere(string label) => P("다른 창({0})에서 연결돼 있어요.", "Connected in another window ({0}).", label);
        public static string SecretUnreadable => P("저장된 비밀 값을 읽을 수 없어요. 다시 입력하세요.", "A saved secret cannot be read. Enter it again.");
        public static string WaitingNoWorkspace => P("작업 영역을 열면 시작해요.", "Starts when a workspace is open.");
        public static string WaitingPinned(string pin) => P("고정한 작업 영역({0})을 연 창에서만 시작해요.", "Starts only in the window with its workspace ({0}).", pin);
        public static string WaitingSecret(string label) => P("{0}이(가) 필요해요.", "{0} is required.", label);
        public static string ElsewhereFree => P("다른 창이 가져가는 중이에요.", "Another window is taking it over.");
        public static string NotifyPaired(string connector, string user) => P("{0}: {1} 님이 페어링했어요.", "{0}: {1} paired.", connector, user);
        public static string NotifyFailed(string connector, string detail) => P("{0} 연결 실패: {1}", "{0} failed to connect: {1}", connector, detail);

        // Messenger replies

        public static string PairingHint(string prefix) => P(
            "페어링이 필요해요. VS의 POMP 원격 탭에서 코드를 받아 {0}pair 코드를 보내세요.",
            "Pairing is required. Get a code in POMP's Remote tab in VS and send {0}pair CODE.",
            prefix);
        public static string PairOk => P("페어링했어요. 이제 메시지를 보내면 POMP가 답해요.", "Paired. Send a message and POMP will answer.");
        public static string PairWrong => P("코드가 맞지 않아요.", "Wrong code.");
        public static string PairExhausted => P("코드를 5번 틀려서 버렸어요. VS에서 새 코드를 받으세요.", "Five wrong tries: the code was dropped. Get a new one in VS.");
        public static string Stale(int count) => P("VS가 꺼져 있는 동안 받은 메시지 {0}개는 실행하지 않았어요. 필요하면 다시 보내 주세요.", "{0} message(s) received while VS was off were not run. Send them again if needed.", count);
        public static string NoWorkspace => P("VS에 열린 작업 영역이 없어요.", "VS has no workspace open.");
        public static string UnknownCommand(string prefix) => P("모르는 명령이에요. {0}help로 목록을 보세요.", "Unknown command. See {0}help.", prefix);
        public static string Help(string p) => P(
            "{0}new 새 대화\n{0}sessions [번호] 최근 대화 보기·바꾸기\n{0}agent [이름] 역할과 대화\n{0}team [이름] 팀과 대화\n{0}main POMP 기본 대화\n{0}stop 진행 중인 답 멈추기\n{0}resume 일시정지된 대화 다시 시작\n{0}status 상태\n{0}model [공급자/id] 모델 보기·바꾸기\n{0}pair 코드 페어링",
            "{0}new new conversation\n{0}sessions [n] recent conversations / switch\n{0}agent [name] talk to a role\n{0}team [name] talk to a team\n{0}main POMP's own conversation\n{0}stop stop the running answer\n{0}resume resume a paused conversation\n{0}status status\n{0}model [provider/id] show / switch the model\n{0}pair CODE pair",
            p);
        public static string Resumed => P("대화를 다시 시작했어요.", "The conversation resumed.");
        public static string NothingPaused => P("일시정지된 대화가 없어요.", "Nothing is paused.");
        public static string ProgressPaused(string prefix) => P("일시정지됨 · {0}resume", "paused · {0}resume", prefix);
        public static string PausedHint(string prefix) => P("{0}resume으로 다시 시작해요", "{0}resume to continue", prefix);
        public static string ModelsUnavailable => P("모델 목록을 아직 받지 못했어요. 잠시 뒤에 다시 해 보세요.", "The model list is not loaded yet. Try again shortly.");
        public static string TestState(string state, string? detail) => string.IsNullOrWhiteSpace(detail)
            ? P("이 창에서 실행 중이에요 · {0}", "Running in this window · {0}", state)
            : P("이 창에서 실행 중이에요 · {0} · {1}", "Running in this window · {0} · {1}", state, detail);
        public static string NewConversation(string target) => P("새 대화를 시작해요 · {0}", "Starting a new conversation · {0}", target);
        public static string NoSessions => P("최근 대화가 없어요.", "No recent conversations.");
        public static string SessionsHint(string prefix) => P("{0}sessions 번호로 그 대화로 바꿔요.", "{0}sessions N switches to that conversation.", prefix);
        public static string SessionSwitched(string title) => P("이 방은 이제 '{0}' 대화로 이어져요.", "This room now continues '{0}'.", title);
        public static string SessionNumberInvalid => P("그 번호의 대화가 없어요.", "No conversation with that number.");
        public static string NoTargets(bool team) => team ? P("팀이 없어요.", "No teams.") : P("역할이 없어요.", "No roles.");
        public static string TargetsHint(string prefix, bool team) => team
            ? P("{0}team 이름으로 그 팀과 대화해요.", "{0}team NAME talks to that team.", prefix)
            : P("{0}agent 이름으로 그 역할과 대화해요.", "{0}agent NAME talks to that role.", prefix);
        public static string TargetSet(string title) => P("이제 {0}와(과) 대화해요.", "Now talking to {0}.", title);
        public static string TargetNotFound(string name) => P("'{0}'을(를) 찾을 수 없어요.", "'{0}' was not found.", name);
        public static string StopDone => P("멈췄어요.", "Stopped.");
        public static string NothingRunning => P("진행 중인 답이 없어요.", "Nothing is running.");
        public static string NoConversation => P("아직 대화가 없어요. 먼저 메시지를 보내세요.", "No conversation yet. Send a message first.");
        public static string ModelCurrent(string model) => P("모델: {0}", "Model: {0}", model);
        public static string ModelHint(string prefix) => P("{0}model 공급자/id로 바꿔요.", "{0}model provider/id switches it.", prefix);
        public static string ModelSet(string model) => P("모델을 {0}(으)로 바꿨어요.", "Model switched to {0}.", model);
        public static string ModelNotFound(string model) => P("모델 '{0}'을(를) 찾을 수 없어요.", "Model '{0}' was not found.", model);
        public static string StatusText(string connector, string target, string? conversation, string? model, string progress, long tokens, long messages) => P(
            "연결: {0}\n대상: {1}\n대화: {2}\n모델: {3}\n진행: {4}\n오늘: {5} 토큰 · 메시지 {6}개",
            "Connection: {0}\nTarget: {1}\nConversation: {2}\nModel: {3}\nProgress: {4}\nToday: {5} tokens · {6} messages",
            connector, target, conversation ?? P("없음", "none"), model ?? "-", progress, N(tokens), N(messages));
        public static string ProgressIdle => P("쉬는 중", "idle");
        public static string ProgressRunning(int queued) => queued > 0 ? P("답하는 중 · 대기 {0}개", "answering · {0} queued", queued) : P("답하는 중", "answering");
        public static string ProgressWaiting => P("승인이나 답을 기다리는 중", "waiting for an approval or answer");
        public static string LimitHour(long limit) => P("시간당 메시지 한도({0}개)를 넘었어요. 잠시 뒤에 다시 보내 주세요.", "The hourly message limit ({0}) is reached. Try again later.", N(limit));
        public static string LimitDay(long limit) => P("오늘 토큰 한도({0})를 넘었어요. 내일 다시 보내 주세요.", "Today's token limit ({0}) is reached. Try again tomorrow.", N(limit));
        public static string AttachmentsSkipped(int count) => P("첨부 {0}개는 받지 않았어요(최대 5개, 개당 20 MB).", "{0} attachment(s) were not taken (5 at most, 20 MB each).", count);
        public static string DeliverFailed => P("메시지를 전달하지 못했어요.", "The message could not be delivered.");
        public static string EmptyMessage => P("(첨부)", "(attachments)");

        // Activity (Remote tab)

        public static string ActivityConnected(string? identity) => identity == null ? P("연결됨", "Connected") : P("연결됨 · {0}", "Connected · {0}", identity);
        public static string ActivityError => P("오류", "Error");
        public static string ActivityPaired => P("페어링됨", "Paired");
        public static string ActivityWrongCode => P("틀린 페어링 코드", "Wrong pairing code");
        public static string ActivityCodeDropped => P("5번 틀려 페어링 코드를 버림", "Pairing code dropped after 5 wrong tries");
        public static string ActivityButton => P("버튼 누름", "Button press");
        public static string ActivityAnswer(string title, string answer) => $"{title} → {answer}";
        public static string ActivityTextAnswer => P("(입력)", "(text)");

        // Progress

        public static string Received(string target) => P("📨 접수 · {0}", "📨 Received · {0}", target);
        public static string Working(int seconds) => P("⚙️ 작업 중 · {0}초", "⚙️ Working · {0}s", seconds);
        public static string Waiting(string? detail) => string.IsNullOrWhiteSpace(detail) ? P("⏸ 대기 중", "⏸ Waiting") : P("⏸ 대기 중 · {0}", "⏸ Waiting · {0}", detail);
        public static string WaitingApproval => P("🔐 승인 대기", "🔐 Waiting for approval");
        public static string WaitingAnswer => P("❓ 답 대기", "❓ Waiting for an answer");
        public static string Done(int seconds) => P("✅ 완료 · {0}초", "✅ Done · {0}s", seconds);
        public static string Failed(string? reason) => string.IsNullOrWhiteSpace(reason) ? P("⚠️ 실패", "⚠️ Failed") : P("⚠️ 실패 · {0}", "⚠️ Failed · {0}", reason);
        public static string Stopped(string? reason) => string.IsNullOrWhiteSpace(reason) ? P("⏹ 중지됨", "⏹ Stopped") : P("⏹ 중지됨 · {0}", "⏹ Stopped · {0}", reason);
        public static string EmptyAnswer => P("(빈 답)", "(empty answer)");
        public static string SeeVs => P("전체 내용은 VS에서 확인하세요.", "See VS for the full answer.");

        // Prompts

        public static string Allow => P("허용", "Allow");
        public static string Deny => P("거부", "Deny");
        public static string Yes => P("예", "Yes");
        public static string No => P("아니요", "No");
        public static string ApprovalHeader(string title) => P("🔐 승인이 필요해요 · {0}", "🔐 Approval needed · {0}", title);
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
