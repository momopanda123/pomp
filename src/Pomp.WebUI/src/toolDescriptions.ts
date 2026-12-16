import { localeFromHost } from './i18n';
import type { ConversationTool } from './toolsProtocol';

// Engine and host descriptions are instructions for the model, not help text for the user.
const help: Record<string, readonly [string, string]> = {
  goal: ['목표 생성·진행 상태 및 남은 토큰 확인', 'Goal creation, progress and remaining tokens'],
  request_goal_run: ['목표 실행 제안 (확인 후 시작)', 'Goal run proposal (starts after confirmation)'],
  todo: ['워크플로 할 일 정리·상태 갱신', 'Workflow task steps and status updates'],
  enter_plan_only: ['파일 수정 없이 계획 전용 모드 전환', 'Plan-only mode without file edits'],
  choose_edit_plan: ['편집 전 수정 계획 선택 요청', 'Edit plan selection before changes'],
  read: ['파일·이미지·폴더 목록 읽기', 'Read files, images or directory listings'],
  find: ['이름·경로 패턴으로 파일 및 폴더 검색', 'Find files and folders by name or path pattern'],
  grep: ['텍스트·정규식 파일 내용 검색', 'Text and regex content search'],
  ls: ['폴더 파일·하위 폴더 목록 조회', 'Directory file and subfolder listing'],
  glob: ['와일드카드 패턴 경로 검색', 'Wildcard file path matching'],
  search: ['검색어 기반 파일·내용 검색', 'File and content search'],
  code_search: ['프로젝트 코드 구현 검색', 'Project code search'],
  lsp: ['언어 서버 정의·참조·진단·이름 변경', 'Language server definitions, references, diagnostics and renames'],
  ast_grep: ['구문 구조 기반 코드 검색', 'Syntax-structure code search'],
  ast_edit: ['구문 구조 기반 일괄 코드 수정', 'Syntax-structure batch code edits'],
  edit: ['기존 파일 부분 교체·삽입', 'Partial file replacement and insertion'],
  write: ['새 파일 생성·전체 내용 덮어쓰기', 'Create or overwrite files'],
  apply_patch: ['패치 기반 파일 추가·수정·삭제', 'Patch-based file add, edit and delete'],
  notebook: ['노트북 셀 읽기·수정', 'Read and edit notebook cells'],
  bash: ['셸 명령 실행·출력 확인', 'Shell command execution and output'],
  exec: ['외부 프로그램·명령 실행', 'External program and command execution'],
  eval: ['코드 실행·데이터 처리 및 도구 조합', 'Code execution for data processing and tool composition'],
  python: ['Python 코드 실행·결과 확인', 'Python code execution and results'],
  terminal: ['터미널 명령 실행·출력 확인', 'Terminal command execution and output'],
  debug: ['디버거 중단·변수 및 호출 스택 확인', 'Debugger pause, variables and call stack'],
  web_search: ['웹 자료·출처 링크 검색', 'Web search and source links'],
  fetch: ['URL 웹 문서·데이터 가져오기', 'Fetch web page or data from URL'],
  browser: ['브라우저 페이지 열기·화면 확인', 'Browser navigation and page inspection'],
  github: ['GitHub 저장소·이슈·PR 조회', 'GitHub repositories, issues and pull requests'],
  task: ['하위 에이전트 작업 위임·결과 수집', 'Subagent task delegation and result collection'],
  send_message: ['다른 에이전트에 지시·정보 전달', 'Send instructions or info to another agent'],
  wait: ['진행 중 작업·에이전트 응답 대기', 'Wait for running task or agent reply'],
  ask: ['채팅 질문·선택지 제시 및 응답 대기', 'Chat question or choice prompt'],
  init_experiment: ['최적화 목표·지표·비교 기준 설정', 'Optimization target, metric and baseline setup'],
  run_experiment: ['autoresearch.sh 벤치마크 실행', 'Run autoresearch.sh benchmark'],
  log_experiment: ['실험 결과 기록·Git 자동 커밋/되돌리기', 'Log results with automatic Git commit or revert'],
  update_notes: ['실험 메모·아이디어 저장', 'Save experiment notes and ideas'],
  get_editor_context: ['VS 활성 파일·커서·선택 영역 확인', 'Active VS file, cursor and selection'],
  read_buffer: ['VS 편집기 버퍼 읽기 (미저장 변경 포함)', 'Read VS editor buffer including unsaved changes'],
  edit_buffer_hashline: ['줄 해시 검증 후 VS 편집기 수정', 'Hash-verified VS editor buffer edit'],
  query_solution: ['VS 솔루션 프로젝트·폴더·소스 파일 조회', 'VS solution projects, folders and source files'],
  add_project_file: ['VS 프로젝트 파일 추가', 'Add file to VS project'],
  rename_project_file: ['VS 프로젝트 파일 이름 변경', 'Rename VS project file'],
  get_msbuild_properties: ['프로젝트 MSBuild 속성 값 조회', 'Evaluated project MSBuild properties'],
  read_error_list: ['VS 오류 목록 조회 (빌드 없음)', 'VS Error List diagnostics (no build)'],
  read_output_window: ['VS 출력 창 빌드·디버그 로그 읽기', 'VS Output window build and debug logs'],
  build_solution: ['VS 솔루션·프로젝트 빌드 및 결과 확인', 'Build VS solution or project'],
  manage_nuget: ['프로젝트 NuGet 패키지 조회·변경', 'Inspect or manage NuGet packages'],
  manage_tests: ['테스트 검색·실행 및 결과 확인', 'Discover, run and inspect tests'],
  manage_git: ['Git 상태·차이 조회 및 저장소 작업', 'Git status, diffs and repository actions'],
  list_breakpoints: ['VS 디버거 중단점 목록 조회', 'List VS debugger breakpoints'],
  manage_breakpoints: ['디버거 중단점 추가·변경', 'Add or edit debugger breakpoints'],
  get_debug_state: ['디버거 실행 상태·중단 위치 확인', 'Debugger state and stop location'],
  control_debugger: ['VS 디버거 시작·중지·단계 실행', 'Start, stop or step VS debugger'],
  list_bookmarks: ['VS 코드 북마크 목록 조회', 'List VS code bookmarks'],
  add_bookmark: ['VS 코드 북마크 추가', 'Add VS code bookmark'],
  search_codebase: ['프로젝트 코드 색인 파일·심볼 검색', 'Project code index file and symbol search'],
  build_codebase_context: ['관련 코드·프로젝트 구조 요약 (빌드 없음)', 'Related code and project structure summary (no build)'],
  remember_code_summary: ['소스 연결 코드 요약 저장', 'Save source-linked code summary'],
  review_source: ['구문·VS 진단 점검 (빌드 없음)', 'Syntax and VS diagnostics check (no build)'],
  report_review_findings: ['근거 대조 후 코드 점검 항목 등록', 'Verify evidence and add to Code check'],
  run_terminal: ['터미널 명령 실행·작업 추적', 'Run tracked terminal command'],
  terminal_status: ['터미널 작업 상태·출력 조회', 'Terminal job status and output'],
  interactive_terminal: ['대화형 터미널 입력·출력 읽기', 'Interactive terminal input and output'],
  run_sandboxed_command: ['Windows AppContainer 격리 복사본 명령 실행', 'Run command in isolated Windows AppContainer'],
  pomp_settings: ['POMP 설정 위치·옵션·단축키 조회', 'POMP settings paths, options and shortcuts'],
  present_case_feedback: ['사례 카드 제시·항목별 의견 수집', 'Case feedback cards and responses'],
  installed_skills: ['VS 확장 설치 스킬 목록·내용 조회', 'List and read VS extension skills'],
  manage_skills: ['POMP 스킬 조회·등록·활성화 관리', 'Inspect, register and toggle POMP skills'],
  manage_mcp: ['MCP 서버 연결 조회·추가·변경', 'Inspect, add or edit MCP servers'],
  manage_knowledge: ['프로젝트 지식·자료 조회 및 관리', 'Inspect and manage project knowledge'],
  propose_knowledge: ['지식 후보 제안 (채택 후 반영)', 'Knowledge proposal (applied after acceptance)'],
};

const equivalent: Record<string, string> = {
  todo_write: 'todo', ast_grep_search: 'ast_grep', web_fetch: 'fetch', agent: 'task', subagent: 'task', agent_message: 'send_message',
};

export function toolDescription(tool: ConversationTool, locale: string): string {
  const ko = localeFromHost(locale) === 'ko';
  if (tool.group === 'mcp') {
    const description = tool.description?.trim();
    const normalize = (value: string) => value.toLowerCase().replace(/[^\p{L}\p{N}]+/gu, ' ').trim();
    if (description) {
      const text = normalize(description);
      const name = normalize(tool.name);
      const server = normalize(tool.server ?? '');
      if (text && text !== name && text !== server && text !== 'mcp' && text !== `${name} mcp` && text !== `${server} ${name}` && text !== `${name} ${server}`) return description;
    }
    return ko ? `${tool.server ?? 'MCP'} 서버 제공 도구` : `Tool from ${tool.server ?? 'MCP'}`;
  }
  const key = Object.hasOwn(equivalent, tool.name) ? equivalent[tool.name] : tool.name;
  if (Object.hasOwn(help, key)) return help[key][ko ? 0 : 1];
  return ko ? '설명 없음' : 'No description';
}
