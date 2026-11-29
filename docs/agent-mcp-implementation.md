# 범용 Windows Agent 및 MCP 변경 내역

## 기존 문제

기존 MCP 서버는 `Program.cs`의 `WindowsProcessTools.StartChrome` 하나만 `[McpServerTool]`로 등록했습니다. Client는 MCP `ListToolsAsync` 결과를 그대로 Ollama tool schema로 변환했으므로 필터링 누락은 없었고, 서버 자체에 `start_chrome` 외 Tool이 없었던 것이 원인이었습니다. 또한 Agent는 도구 호출 인자가 비어 있지 않으면 실행을 거부하고, 최대 5회만 반복했습니다.

## 구현 구조

- `AutoMation.McpServer`는 .NET 8 Windows Stdio MCP 서버입니다. 앱 빌드 결과의 `McpServer` 디렉터리에도 서버 DLL과 종속 파일을 복사합니다.
- 공식 `ModelContextProtocol 2.4.0` SDK의 Attribute 기반 Tool 등록 및 Client `ListToolsAsync`/`CallToolAsync`를 사용합니다.
- Ollama 응답에서 `content`와 `tool_calls`만 사용합니다. `thinking`은 Agent 대화창과 로그로 전달하지 않습니다.
- MCP Tool schema와 description을 매 요청의 Ollama `/api/chat` Tool 목록으로 변환합니다.
- Agent Loop는 최대 15회, 120초, 같은 도구/인자 조합 2회, 실제 Tool 실패 3회를 제한하고 취소를 전달합니다. 각 호출 전후 이름, 파라미터, 결과를 WinForms Execution Log에 기록합니다.
- WinForms 세션은 대화 내역과 마지막 Workflow ID/파라미터를 메모리에 유지합니다. 별도 `WorkflowManagerForm`에서 Workflow와 파라미터를 편집하면 다음 Agent 요청에서 정의를 다시 읽습니다.

## 등록된 MCP 도구

`validate_powershell`, `execute_powershell`, `get_installed_programs`, `find_program`, `start_program`, `get_running_processes`, `get_window_list`, `get_system_info`, `get_ui_tree`, `activate_window`, `click_element`, `set_element_text`, `get_element_text`, `wait_for_element`, `wait_for_window`, `read_grid_data`, `capture_window`, `press_key`, `type_text`, `open_windows_settings`, `get_workflow_list`, `execute_workflow`.

브라우저/메신저/편집기 전용 Tool은 두지 않습니다. `start_program`은 실제로 발견된 설치 프로그램 경로만 실행하며 후보가 여러 개면 거부합니다. 프로그램 검색은 App Paths, 32/64-bit Uninstall 레지스트리, PATH/System32, 사용자/전체 시작 메뉴 바로가기를 사용합니다.

## PowerShell 보안 정책

`System.Management.Automation 7.4.21`의 AST Parser로 구문을 분석한 뒤 한 개의 직접 명령만 허용합니다. 허용 cmdlet과 각 파라미터를 제한하며 변수, 식, script block, 파이프라인, 문장 연결, 리다이렉션, 파일/레지스트리 변경, 관리자 실행을 차단합니다. `Get-CimInstance`는 지정된 Windows 정보 클래스만 조회하고 `Start-Process`는 설치 검색으로 확인된 실행 파일 하나만 허용합니다. 검증을 통과한 명령의 실행 결과는 Success, Command, ExitCode, StandardOutput, StandardError, ElapsedMilliseconds, ErrorMessage로 반환합니다.

## Workflow 파라미터

Workflow는 `%LOCALAPPDATA%\\AutoMation\\Workflows\\*.json`에 저장됩니다. 관리 화면에서 파라미터 이름/설명/데이터 타입/필수 여부/기본값/별칭/업무 용어를 설정할 수 있습니다. 식별자 기본 형식은 문자열이며 앞자리 0을 보존합니다. 각 Workflow마다 aliases와 입력 정의로 Ollama function Tool Schema를 생성합니다. Agent는 형식과 필수값을 확인하고 `execute_workflow`에 실제 `{ workflowId, parameters }` JSON을 전달합니다.

성공한 Workflow 파라미터는 UI 세션에 보존합니다. 다음 메시지에서 일부 필드만 변경하면 기존 값을 합쳐 실행합니다. 값이 없으면 질문하고 임의로 코드나 날짜 예시를 만들지 않습니다. 점포명→점포코드처럼 실제 마스터 조회가 필요한 필드는 Parameter의 Lookup Workflow ID/Input/Output 경로를 설정해야 합니다. 현재 솔루션에는 POS 점포 마스터나 업무 프로그램 연결정보가 없으므로 임의의 매핑을 생성하지 않습니다.

Workflow 단계는 등록된 Windows MCP Tool만 호출할 수 있으며, JSON 변수와 이전 단계 결과를 단계 인자에 주입할 수 있습니다. MDIForm의 실제 메뉴, AutomationId, DB 조회 규칙이 제공되면 해당 업무 절차를 Workflow JSON으로 등록할 수 있습니다. 현재 샘플 MDIForm/SQL 연결은 없습니다.

## 테스트 결과

- `dotnet build AI.slnx`: 통과, 경고 0 / 오류 0.
- 빌드 출력의 별도 `McpServer` 디렉터리에서 MCP 프로세스를 직접 시작해도 SDK Tool 목록과 종속 DLL을 읽는 것을 확인.
- MCP Tool 목록에서 위 22개 Tool 조회 확인.
- AST 검증: `Start-Process chrome` 허용, `Remove-Item` 및 pipeline 명령 거부.
- PowerShell 실행: `Get-PSDrive -PSProvider FileSystem` 검증/실행 성공, 구조화된 JSON 결과 반환.
- `크롬 켜줘`: AI가 `get_installed_programs(nameFilter="chrome")`와 `start_program(programName="chrome")`를 순서대로 호출하고 실행 프로세스 확인 후 한국어 응답.
- `카카오톡 켜줘`: 설치 레지스트리에서 `KakaoTalk.exe` 경로를 찾아 `start_program` 실행 및 한국어 응답.
- 디스크 공간, IP, RAM 질의: `get_system_info`/시스템 Tool로 실제 값 반환.
- `네트워크 설정 열어줘`: AI가 `open_windows_settings(page="network")` 선택. UWP 설정은 `Process.Start`가 null일 수 있어 실행 후 `SystemSettings` 프로세스 존재를 확인하도록 수정.
- Workflow 임시 fixture로 StoreCode `01234`, TransactionNo `120`, PosNo `01004` 추출과 MCP 호출 JSON 검증. 다음 AgentService 인스턴스에서 PosNo만 `01005`로 바꿔 StoreCode/TransactionNo 유지 확인. 테스트 fixture 파일은 삭제했습니다.
- 필수 Workflow 입력 누락 시 alias가 일치하면 사용 가능한 입력 이름을 안내하고, 값 예시를 만들어내지 않는 것을 확인.
- 메모장 열기/텍스트 입력은 환경에 기존 메모장 창이 여러 개 있어 Agent가 임의 선택하지 않고 사용자에게 창 선택을 요청했습니다. 실행 성공 테스트로 간주하지 않습니다.

## 추가된 파일 및 패키지

- `AutoMation.McpServer/WindowsTools.cs`, `PowerShellPolicy.cs`, `ProgramCatalog.cs`, `WorkflowEngine.cs`
- `AI/Services/AgentService.cs`, `McpToolClient.cs`, `OllamaProvider.cs`, `IAIProvider.cs`
- `AI/Models/AgentSession.cs`, `WorkflowDefinition.cs`; `AI/Views/WorkflowManagerForm.cs`
- `System.Management.Automation 7.4.21`, `FlaUI.UIA3 5.0.0`, 공식 `ModelContextProtocol 2.4.0`

## 현재 제약

- MDIForm이 제공되지 않아 실제 SQL 화면 탐색/조회 및 결과 DataGridView 표시는 검증할 수 없습니다.
- 점포 마스터/업무일자 규칙이 없으므로 Lookup Workflow를 등록하기 전까지 점포명→코드 또는 업무 기본 날짜를 자동 결정하지 않습니다.
- OCR, OpenCV, Vision AI, 데이터베이스 직접 연결과 읽기 전용 SQL은 저장소에 기존 구현이 없고 이 변경에도 추가하지 않았습니다.
- 메모장 여러 창 선택 시나리오는 안전하게 질문하도록 확인했지만, 단일 창 자동 입력의 완전한 UI 테스트는 완료하지 않았습니다.
- 개발 빌드 MCP 서버 배포는 준비됐으나 정식 installer/publish profile은 없습니다.
