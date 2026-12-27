# 입력창 아래의 공급자 사용 한도

공식 **omp** 기준입니다. 모델을 호출하며 센 토큰 수와, 공급자가 알려 준 계정의 잔여 한도는 다른 값입니다. 키로 대화할 수 있어도 그 키로 잔액을 조회할 수 있다는 뜻은 아닙니다. 공급자가 답하지 않은 값은 0%가 아닙니다.

새로 고칠 때 길이가 0 이하인 사용 구간은 표시하지 않습니다. 실제 사용량이 0%인 구간, 기간이 정해지지 않은 모델별 한도와 잔액은 그대로 표시합니다.

## 어떤 계정에 한도가 있는가

다음 23개 조회 경로는 조건이 맞으면 수치를 돌려줍니다. 여러 로그인 방법이 같은 계정으로 저장될 때는 한 줄에 묶었습니다. **수치**는 백분율뿐 아니라 금액·남은 크레딧·요청 수일 수 있습니다. 전체 한도가 없어 계산할 수 없는 백분율은 추정하지 않습니다.

| 공급자 ID (같은 계정으로 저장되는 로그인 ID) | 필요한 자격 증명과 확인 가능한 값 |
|---|---|
| `google-ai-ultra` | 플랜 OAuth 전용. `/v1alpha:getUsagePerUserQuota`가 알려 주는 계정의 월간 잔여율과 초기화 시각. [지원 앱과 모델이 한 한도를 공유](https://aistudio.google.com/docs/google-ai-plan-in-other-apps)하며 Gemini API 키·Antigravity 한도와는 별개. 로그인이 거부되면(401/403) 다시 로그인하라고 표시. omp가 인증 브로커를 쓰는데 브로커가 응답하지 않아도 이 PC에 저장된 계정이므로 따로 조회. |
| `openai-codex` (`openai-codex-device`) | ChatGPT OAuth 전용. `wham/usage`의 구간별 한도. 활성 OAuth 응답 헤더도 반영. `openai` API 키와 별개. |
| `anthropic` (`anthropic-long-lived`) | Claude OAuth 또는 OAuth 형식 토큰. `/api/oauth/usage` 및 활성 OAuth 응답 헤더. 일반 Anthropic API 키는 제외. |
| `zai` (`zai-coding-plan`) | 플랜 키 또는 로그인으로 발급된 키. 할당량과 사용 구간. 중국 `zhipu-coding-plan`은 별도 ID. |
| `kimi-code` | 중국 Kimi Code OAuth 또는 구독 키. 코딩 사용량 구간. Moonshot 일반 API와 별개. |
| `kimi-code-global` | 글로벌 Kimi Code OAuth 또는 구독 키. 중국과 별도 계정 및 엔드포인트. |
| `github-copilot` | GitHub OAuth 또는 적합한 토큰. Copilot 내부 계정·청구 API가 반환한 크레딧 또는 프리미엄 요청량. |
| `cursor` | 로그인 토큰 또는 키. 요청 수 또는 요금제별 금액. 공식 OAuth 경로는 대시보드 정보도 사용. |
| `devin` (`devin-cli`, `devin-windsurf`) | 로그인 또는 키. 좌석 요금제에 따라 일간·주간 비율 또는 크레딧. |
| `xai-oauth` | xAI OAuth 전용. SuperGrok 주간 크레딧 또는 통합 월간 한도. `XAI_API_KEY`는 조회하지 않음. |
| `kiro` | 지역을 알 수 있는 OAuth 또는 지원하는 Kiro 키. 관리 API의 월간·추가 크레딧. 지역 없는 키는 조회하지 않음. |
| `alibaba-token-plan` | QwenCloud/Bailian 콘솔 쿠키를 포함한 묶음 키. 추론용 키 하나만으로는 조회하지 않음. |
| `minimax-code` | 국제 Token Plan 키. 모델 그룹·구간별 잔여량. 중국용 `minimax-code-cn`은 제외. |
| `stencil` | omp pass 로그인. 5시간·주간 한도와 초기화 시각. 사용량 API와 응답 헤더를 반영. |
| `muse-code` | Muse Code 구조화 OAuth 자격 증명. 구독 사용 구간. `meta`의 종량제 키와 별개. |
| `cline-pass` | ClinePass 키. 플랜 구간별 한도. |
| `commandcode` | Command Code 키. 5시간·주간 한도와 잔여 크레딧. |
| `charm-hyper` | Charm 키. 남은 크레딧만 제공하며 백분율의 분모는 없음. |
| `venice` | Venice 키. USD·DIEM·번들 크레딧 잔액. 잔액에 한도가 없을 수 있음. |
| `synthetic` | Synthetic 키. 주간 크레딧 비율과 다음 충전 시각(전체 초기화 시각과 다를 수 있음). |
| `umans` | Umans 플랜 키. 요청량과 동시 사용량. 권고 한도와 실제 최대 한도는 다름. |
| `opencode-go` | Go 구독 키. 5시간·주간·월간 구간. `opencode-zen`과 환경 변수는 같지만 조회 결과는 Go에만 속함. |
| `litellm` | 엔진의 LiteLLM 관리 URL과 실제 요청 키. 키/사용자 예산 또는 상한 없는 지출. 일반 로컬 서버 추가 양식과 다름. |

**POMP에 저장한 일반 키**는 엔진의 환경 변수로 전달됩니다. 위 표에서 일반 키 양식으로 수치를 받을 수 있는 항목은 `zai`, `umans`, `minimax-code`, `cline-pass`, `commandcode`, `charm-hyper`, `venice`, `synthetic`, `opencode-go`입니다. 요금제와 권한이 맞아야 합니다. Anthropic 키 칸에 실제 Claude OAuth 토큰을 넣은 경우는 별도이며 일반 API 키에는 해당하지 않습니다. OpenCode Go와 Console 키를 모두 저장하면 먼저 등록된 Go 값이 공통 변수에 들어갑니다. 이것이 Console 계정의 한도를 입증하지는 않습니다.

## 기본 조회 경로가 없는 항목

아래 ID에는 공급자 잔액을 주기적으로 읽는 기본 기능이 없습니다. 엔진에 저장된 자격 증명에 **사용 제한에 따른 대기**가 기록된 동안에는 예외적으로 제한 상태를 받을 수 있습니다. 예를 들어 Gemini 키가 한 모델에서 제한된 경우, 그 키에는 해제 시각이 표시될 수 있습니다. 같은 공급자의 다른 저장 계정이 제한되지 않았다면 그 계정이 쓸 수 있다는 뜻일 뿐, 잔여량을 측정했다는 뜻이 아닙니다. 인증 실패만으로는 사용 한도가 생기지 않습니다. POMP 키 양식이나 환경 변수로만 넘긴 키는 엔진의 저장 계정 행이 아니므로, 이런 대기 보고도 만들어지지 않습니다.

| 연결 방식 | 공급자 ID |
|---|---|
| 엔진 로그인/별도 설정 | `openrouter`, `gitlab-duo`, `gitlab-duo-agent`, `alibaba-coding-plan`, `xiaomi`, `perplexity`, `cloudflare-ai-gateway`, `cloudflare-workers-ai`, `snowflake`, `kilo`, `mistral`, `otari` |
| 엔진의 키 항목 | `google`, `zhipu-coding-plan`, `moonshot`, `xai`, `qwen-portal`, `aiand`, `abliteration`, `arkanecloud`, `refuseless`, `sakana`, `sambanova`, `minimax-code-cn`, `xiaomi-token-plan-sgp`, `xiaomi-token-plan-ams`, `xiaomi-token-plan-cn`, `firepass`, `fireworks`, `deepseek`, `stepfun`, `meta`, `inception`, `cerebras`, `chutes`, `baseten`, `helmcode`, `together`, `nvidia`, `novita`, `deepinfra`, `huggingface`, `modal`, `qianfan`, `siliconflow`, `siliconflow-cn`, `nanogpt`, `wafer-serverless`, `coreweave`, `vercel-ai-gateway`, `bifrost`, `zenmux`, `opencode-zen`, `tavily`, `kagi`, `exa`, `parallel`, `typesafe`, `liquid`, `nace`, `gmi-cloud`, `singularityapi-dev`, `singularityapi-tech`, `coralbricks`, `coralbricks-subscription`, `modular`, `scaleway`, `verda`, `subq` |
| 엔진에 직접 등록한 서버 | `lm-studio`, `llama.cpp`, `vllm` |

**Antigravity ACP**에 연결하면 공식 CLI(`agy usage --json`)에서 제공하는 Gemini 및 Claude/GPT 그룹별 5시간·주간 한도와 초기화 시각을 **구독별 사용량**과 **계정**에서 확인할 수 있습니다. 같은 그룹의 모델들은 한도를 공유합니다. Google AI Ultra의 월간 한도나 대화 컨텍스트 사용량과는 별개입니다. 조회에 실패하면 터미널에서 `agy usage --json`으로 로그인 상태와 명령 지원 여부를 확인하세요.

* **OpenAI, Groq** (`openai`, `groq`): 엔진 로그인 목록에는 없지만 POMP에서 키를 저장할 수 있습니다. 이 경로는 한도나 저장 계정의 대기 상태를 보고하지 않습니다.
* **Ollama, Ollama Cloud** (`ollama`, `ollama-cloud`): 엔진에 사용량 처리기는 있지만 한도 목록을 비워 둡니다. 요청별 토큰 수가 계정 잔여량을 대신하지 않으며, 일반 대기 보고로도 대체되지 않습니다.
* **직접 추가한 로컬 모델 서버**: POMP는 주소, API 형식, 선택적 키로 `local-…` ID를 만듭니다. 이름을 LiteLLM으로 지어도 예산 조회가 켜지지 않습니다. 엔진의 `litellm` ID 또는 명시적인 `discovery.type: litellm` 설정과 구분하세요.
* **확장과 사용자 설정**: 확장이 해당 ID에 사용량 처리기를 등록하거나, 인증 브로커가 보고서를 제공하면 기본 목록 밖에서도 수치를 받을 수 있습니다. 사용자 정의 게이트웨이에 설정한 키를 같은 이름의 공용 공급자 한도 API로 자동 전송하지 않습니다.

## 기준

사용자 PC에 설치된 공식 `omp` 엔진의 로그인 목록과 POMP에서 별도로 저장하는 키를 기준으로 합니다. 같은 회사라도 지역·플랜·인증 방식이 다른 항목은 위 목록에서 별개입니다. 확인 근거: [POMP 키 목록](../src/Pomp.Core/Features/ProviderCredentialStore.cs), [기본 공급자 분류](../src/Pomp.Core/Features/OmpProviderDefaults.json), [런타임 공급자 조회](../src/Pomp.OmpExtension/extensions/provider-meta.ts), [기본 사용량 처리기 목록](https://github.com/can1357/oh-my-pi/blob/3d15822d37f008300c4512b7f279aa3894829b45/packages/ai/src/usage/registry.ts), [엔진의 사용량 수집 및 제한 대기 처리](https://github.com/can1357/oh-my-pi/blob/3d15822d37f008300c4512b7f279aa3894829b45/packages/ai/src/auth/usage.ts). 실제 계정의 구독이나 현재 공급자 서버 상태를 검증한 목록은 아닙니다.
