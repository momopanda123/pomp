/** Labels of the shared page controls (components/ui.tsx) and the reworked Work/Agents/Tools/Accounts layouts. */
const ko = {
  'ui.search': '검색', 'ui.pager.previous': '이전 페이지', 'ui.pager.next': '다음 페이지',
  'ui.edit': '편집', 'ui.delete': '삭제', 'ui.open': 'VS에서 열기', 'ui.copy': '복제', 'ui.message': '메시지', 'ui.more': '더 보기',
  'ui.cancel': '취소', 'ui.save': '저장', 'ui.on': '켜짐', 'ui.off': '꺼짐', 'ui.use': '사용',
  'bubble.actions': '메시지 작업', 'bubble.retry': '다시', 'bubble.fork': '세션 분기',
  'bubble.cancelTip': '이 메시지의 진행 중인 응답 중지', 'bubble.retryTip': '새 세션에서 이 요청 다시 실행', 'bubble.forkTip': '이 메시지까지 포함한 새 세션 열기',
  'bubble.failed': '메시지 작업을 완료하지 못했어요.',
  'ui.col.name': '이름', 'ui.col.scope': '범위', 'ui.col.status': '상태', 'ui.col.model': '모델', 'ui.col.time': '시각', 'ui.col.file': '파일',
  'ui.scope.project': '프로젝트', 'ui.scope.user': '사용자',
  'ui.sub': '구독', 'ui.apiKey': 'API 키',
} as const;

const en: Record<keyof typeof ko, string> = {
  'ui.search': 'Search', 'ui.pager.previous': 'Previous page', 'ui.pager.next': 'Next page',
  'ui.edit': 'Edit', 'ui.delete': 'Delete', 'ui.open': 'Open in VS', 'ui.copy': 'Duplicate', 'ui.message': 'Message', 'ui.more': 'More',
  'ui.cancel': 'Cancel', 'ui.save': 'Save', 'ui.on': 'On', 'ui.off': 'Off', 'ui.use': 'Use',
  'bubble.actions': 'Message actions', 'bubble.retry': 'Retry', 'bubble.fork': 'Fork session',
  'bubble.cancelTip': 'Stop the running reply for this message', 'bubble.retryTip': 'Retry this request in a new session', 'bubble.forkTip': 'Open a new session through this message',
  'bubble.failed': 'The message action could not be completed.',
  'ui.col.name': 'Name', 'ui.col.scope': 'Scope', 'ui.col.status': 'Status', 'ui.col.model': 'Model', 'ui.col.time': 'Time', 'ui.col.file': 'File',
  'ui.scope.project': 'Project', 'ui.scope.user': 'User',
  'ui.sub': 'Subscription', 'ui.apiKey': 'API key',
};

export const uiStrings = { ko, en };
