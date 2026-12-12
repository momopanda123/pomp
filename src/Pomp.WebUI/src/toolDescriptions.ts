import { localeFromHost } from './i18n';
import type { ConversationTool } from './toolsProtocol';

// Engine and host descriptions are instructions for the model, not help text for the user.
const help: Record<string, readonly [string, string]> = {
  goal: ['모델이 목표를 만들고 진행 상태와 남은 토큰을 확인해요.', 'Create goals and check progress and remaining tokens.'],
  request_goal_run: ['채팅에서 목표 실행을 제안해요. 사용자가 확인해야 시작해요.', 'Offer to start a goal in chat. You confirm before it starts.'],
  todo: ['워크플로의 할 일을 단계별로 정리하고 진행 상태를 갱신해요.', 'Organize workflow tasks into steps and update their status.'],
  enter_plan_only: ['이번 응답에서는 파일을 수정하지 않고 계획만 세워요.', 'Plan without editing files for the rest of this turn.'],
  choose_edit_plan: ['편집 전에 채팅에서 수정 방법을 선택하거나 거절하게 해요.', 'Ask you to choose or decline an approach before editing.'],
  read: ['파일 내용, 이미지 또는 폴더 목록을 읽어요.', 'Read files, images or directory listings.'],
  find: ['이름이나 경로 패턴으로 파일과 폴더를 찾아요.', 'Find files and folders by name or path pattern.'],
  grep: ['텍스트나 정규식으로 여러 파일의 내용을 검색해요.', 'Search file contents for text or a regular expression.'],
  ls: ['폴더 안의 파일과 하위 폴더를 나열해요.', 'List files and subfolders in a directory.'],
  glob: ['와일드카드 패턴에 맞는 파일 경로를 찾아요.', 'Match file paths using wildcard patterns.'],
  search: ['검색어에 맞는 파일과 내용을 찾아요.', 'Find files and text matching a query.'],
  code_search: ['프로젝트 코드에서 관련 구현을 찾아요.', 'Search the project for relevant code.'],
  lsp: ['언어 서버로 정의·참조·진단을 찾고 이름 변경 등을 실행해요.', 'Use a language server for definitions, references, diagnostics and renames.'],
  ast_grep: ['문자열 대신 코드의 구문 구조로 일치하는 곳을 찾아요.', 'Find code by syntax structure rather than text.'],
  ast_edit: ['코드 구조를 기준으로 여러 곳을 찾아 한꺼번에 수정해요.', 'Find and edit matching code by syntax structure.'],
  edit: ['기존 파일에서 지정한 부분만 교체하거나 삽입해요.', 'Replace or insert selected parts of existing files.'],
  write: ['파일을 새로 만들거나 전체 내용을 덮어써요.', 'Create files or replace their entire contents.'],
  apply_patch: ['패치에 따라 파일을 추가·수정·삭제해요.', 'Add, modify or remove files using a patch.'],
  notebook: ['노트북의 셀을 읽거나 수정해요.', 'Read or edit notebook cells.'],
  bash: ['셸 명령을 실행하고 출력과 종료 상태를 확인해요.', 'Run shell commands and read their output and exit status.'],
  exec: ['외부 프로그램이나 명령을 실행해요.', 'Run a program or command.'],
  eval: ['코드를 실행해 데이터를 처리하거나 도구를 조합해요.', 'Run code to process data or combine tools.'],
  python: ['Python 코드를 실행하고 결과를 읽어요.', 'Run Python code and read the result.'],
  terminal: ['터미널에서 명령을 실행하고 출력을 확인해요.', 'Run commands in a terminal and inspect their output.'],
  debug: ['디버거로 실행을 멈추고 변수와 호출 스택을 확인해요.', 'Pause in a debugger to inspect variables and the call stack.'],
  web_search: ['웹에서 관련 자료와 출처 링크를 검색해요.', 'Search the web for information and source links.'],
  fetch: ['URL로 웹 문서나 데이터를 가져와요.', 'Retrieve a web page or data from a URL.'],
  browser: ['브라우저에서 페이지를 열고 화면과 동작을 확인해요.', 'Open and interact with pages in a browser.'],
  github: ['GitHub에서 저장소와 이슈, PR 정보를 조회해요.', 'Look up repositories, issues and pull requests on GitHub.'],
  task: ['하위 에이전트에게 작업을 나눠 맡기고 결과를 받아요.', 'Delegate work to subagents and collect the results.'],
  send_message: ['다른 에이전트에게 지시나 정보를 보내요.', 'Send instructions or information to another agent.'],
  wait: ['진행 중인 작업이나 에이전트의 응답을 기다려요.', 'Wait for a running task or agent response.'],
  ask: ['채팅에서 질문이나 선택지를 보여 주고 답을 기다려요.', 'Ask a question or show choices in chat and wait for your answer.'],
  init_experiment: ['최적화 목표와 측정 지표, 비교 기준을 정해요.', 'Set the optimization target, metric and baseline.'],
  run_experiment: ['autoresearch.sh를 실행해 벤치마크를 반복할 수 있어요.', 'Run autoresearch.sh to benchmark changes, potentially multiple times.'],
  log_experiment: ['결과를 기록하고 변경 사항을 Git에 자동 커밋하거나 되돌려요.', 'Record results and automatically commit changes to Git or revert them.'],
  update_notes: ['다음 실험에 쓸 메모와 아이디어를 저장해요.', 'Save notes and ideas for the next experiment.'],
  get_editor_context: ['VS에서 열린 파일과 커서 위치, 선택 영역을 확인해요.', 'Inspect the active VS file, cursor and selection.'],
  read_buffer: ['저장 전 수정 사항까지 포함해 VS 편집기의 파일 내용을 읽어요.', 'Read the VS editor buffer, including unsaved changes.'],
  edit_buffer_hashline: ['읽었던 줄이 바뀌지 않았는지 확인한 뒤 VS 편집기에서 수정해요.', 'Check line hashes for conflicts before editing the VS buffer.'],
  query_solution: ['VS 솔루션의 프로젝트, 폴더와 소스 파일을 찾아요.', 'Explore projects, folders and source files in the VS solution.'],
  add_project_file: ['VS 프로젝트에 파일을 추가해요.', 'Add a file to a VS project.'],
  rename_project_file: ['VS 프로젝트 파일의 이름을 바꿔요.', 'Rename a file in a VS project.'],
  get_msbuild_properties: ['프로젝트에 적용된 MSBuild 속성 값을 읽어요.', 'Read the evaluated MSBuild properties of a project.'],
  read_error_list: ['C++ 등 VS 오류 목록의 기존 오류와 경고를 읽어요. 빌드하지 않아요.', 'Read existing VS errors and warnings, including C++. Does not build.'],
  read_output_window: ['VS 출력 창에서 빌드·디버그 등의 로그를 읽어요.', 'Read build, debug and other logs from the VS Output window.'],
  build_solution: ['VS에서 C++ 등 솔루션이나 프로젝트를 빌드해 컴파일 결과를 확인해요.', 'Build the VS solution or project, including C++, and check compiler results.'],
  manage_nuget: ['프로젝트의 NuGet 패키지를 조회하거나 변경해요.', 'Inspect or change NuGet packages in a project.'],
  manage_tests: ['테스트를 찾고 실행해 통과·실패 결과를 확인해요.', 'Find and run tests and inspect pass or failure results.'],
  manage_git: ['Git 상태와 변경 내용을 조회하거나 저장소 작업을 실행해요.', 'Inspect Git status and diffs or perform repository operations.'],
  list_breakpoints: ['VS 디버거에 설정된 중단점을 나열해요.', 'List breakpoints in the VS debugger.'],
  manage_breakpoints: ['디버거 중단점을 추가하거나 설정을 바꿔요.', 'Add or change debugger breakpoints.'],
  get_debug_state: ['디버거 실행 상태와 중단된 위치를 확인해요.', 'Inspect debugger state and the current stop location.'],
  control_debugger: ['VS 디버거를 시작·중지하거나 한 단계씩 실행해요.', 'Start, stop or step through the VS debugger.'],
  list_bookmarks: ['VS 코드 북마크 목록과 파일 위치를 확인해요.', 'List VS code bookmarks and their locations.'],
  add_bookmark: ['나중에 돌아올 코드 위치에 VS 북마크를 추가해요.', 'Bookmark a code location in VS.'],
  search_codebase: ['열린 프로젝트의 코드 색인에서 관련 파일과 심볼을 검색해요.', 'Search the project index for related files and symbols.'],
  build_codebase_context: ['관련 코드와 프로젝트 구조를 모아 요약해요. 컴파일하지 않아요.', 'Collect related code and project structure without compiling.'],
  remember_code_summary: ['소스와 연결된 코드 요약을 저장해 다음 탐색에 활용해요.', 'Save a source-linked code summary for later searches.'],
  review_source: ['C#·VB 구문과 VS 진단을 점검해요. C++은 기존 VS 진단을 사용하며 빌드하지 않아요.', 'Check C# and VB syntax and VS diagnostics. C++ uses existing VS diagnostics, not a new build.'],
  report_review_findings: ['에이전트가 찾은 문제의 근거를 실제 소스와 대조한 뒤 코드 점검에 표시해요.', 'Match reported evidence against source before adding it to Code check.'],
  run_terminal: ['POMP에서 터미널 명령을 실행하고 작업을 추적해요.', 'Run a terminal command as a tracked POMP job.'],
  terminal_status: ['터미널 작업의 실행 상태와 출력을 읽어요.', 'Read the status and output of terminal jobs.'],
  interactive_terminal: ['대화형 터미널에 입력을 보내고 출력을 읽어요.', 'Send input to an interactive terminal and read its output.'],
  run_sandboxed_command: ['실험용 Windows AppContainer의 격리된 복사본에서 명령을 실행해요.', 'Run a command on an isolated copy in an experimental Windows AppContainer.'],
  pomp_settings: ['POMP 설정 위치와 현재 옵션, 단축키를 조회해요.', 'Look up POMP options, settings locations and shortcuts.'],
  present_case_feedback: ['채팅에서 여러 사례를 보여 주고 항목별 의견을 받아요.', 'Present examples in chat and collect feedback on each one.'],
  installed_skills: ['VS 확장에 설치된 스킬의 목록과 내용을 읽어요.', 'Read the skills installed with VS extensions.'],
  manage_skills: ['POMP 스킬을 조회·등록하거나 사용 여부를 변경해요.', 'Inspect, register or enable and disable POMP skills.'],
  manage_mcp: ['MCP 서버 연결 설정을 조회하거나 추가·변경해요.', 'Inspect, add or change MCP server connections.'],
  manage_knowledge: ['프로젝트 지식과 자료를 조회하거나 관리해요.', 'Find and manage project knowledge and reference material.'],
  propose_knowledge: ['다시 쓸 만한 정보를 지식 후보로 제안해요. 사용자가 채택해야 반영돼요.', 'Suggest knowledge for you to accept before it is added.'],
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
    return ko ? `${tool.server ?? 'MCP'} 서버에서 제공하는 도구예요. 서버가 설명을 보내지 않았어요.` : `Provided by ${tool.server ?? 'MCP'}. The server supplied no description.`;
  }
  const key = Object.hasOwn(equivalent, tool.name) ? equivalent[tool.name] : tool.name;
  if (Object.hasOwn(help, key)) return help[key][ko ? 0 : 1];
  return ko ? '등록된 도구 설명이 없어요.' : 'No description is registered for this tool.';
}
