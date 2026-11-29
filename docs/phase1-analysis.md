# AutoMation Local AI Agent: 솔루션 분석 및 Phase 1

> 이 문서는 첫 Chrome 목표 구현 직후의 Phase 1 기록입니다. 범용 MCP 도구, AST PowerShell, UI Automation, Workflow 파라미터 엔진은 [최신 구현 분석](agent-mcp-implementation.md)을 기준으로 확인하세요.

## 기존 솔루션 분석

- 솔루션: `AI.slnx`에 WinForms 프로젝트 하나가 등록되어 있습니다.
- 앱: `AI/AI.csproj`, .NET 8 (`net8.0-windows`), nullable 및 implicit usings 사용.
- 시작 구조: `Program.cs`에서 `Application.Run(new Form1())`; 기존 `Form1`은 빈 디자이너 폼입니다.
- 기존 MVVM, CommunityToolkit.Mvvm, Model/ViewModel, Service/Interface, DI, FlaUI, OpenCvSharp, OCR, 설정, DataGridView 기능은 없습니다.
- 기존 NuGet 패키지는 없었습니다. 기존 자동화 동작을 삭제하거나 교체하지 않았습니다.

## Phase 1 변경

- `AutoMation.McpServer`: .NET 8 콘솔 MCP Stdio 서버. 처음에는 인자 없이 Chrome만 실행하는 제한된 도구를 제공합니다.
- `AI/Services/IAIProvider.cs`, `OllamaProvider.cs`: Provider 계약과 Ollama `/api/tags`, `/api/chat` 구현.
- `AI/Services/McpToolClient.cs`: 공식 ModelContextProtocol C# SDK로 서버 실행, 도구 조회 및 호출.
- `AI/Services/AgentService.cs`: 모델 tool call을 MCP 목록과 대조하고 호출 횟수/인자를 제한한 뒤 결과를 모델 대화에 반환.
- `AI/Services/SettingsService.cs`, `AI/Models/AppSettings.cs`: 사용자 LocalAppData JSON 설정.
- `AI/Form1.cs`: WinForms 채팅, Enter 전송, 취소, Ollama 연결/모델 목록 확인.

## 패키지와 참조

- `AI`: `ModelContextProtocol 2.4.0` (공식 C# SDK). MCP Stdio 클라이언트.
- `AutoMation.McpServer`: `ModelContextProtocol 2.4.0`, `Microsoft.Extensions.Hosting 8.0.1`. SDK 기반 Stdio 서버.
- 앱은 서버 프로젝트를 빌드 의존성으로 참조합니다. Phase 1은 별도 Core/AI/Workflow 프로젝트를 만들지 않아 현재 작은 앱에 불필요한 프로젝트 분리를 추가하지 않았습니다.
- .NET 8 WinForms의 기존 타깃을 유지했습니다.

## 실행 및 안전 흐름

1. 입력을 Ollama `/api/chat`으로 보내고, MCP 서버에서 동적으로 조회한 도구와 JSON Schema를 함께 전달합니다.
2. 모델이 반환한 도구 이름을 MCP에서 조회한 도구와 대조하고, 미등록 도구 및 이 단계에서 지원하지 않는 인자를 차단합니다.
3. 승인된 `start_chrome`만 Stdio MCP를 통해 호출합니다. PowerShell, 임의 프로세스 경로, 관리자 실행 도구는 아직 등록하지 않았습니다.
4. MCP 결과를 tool 메시지로 대화에 추가하고 최종 응답을 생성합니다. 모델의 텍스트만으로 성공을 판정하지 않습니다.

## 향후 구조 방향

- `IAIProvider`는 현재 채팅 요청/응답을 Provider 공통 계약으로 분리했습니다. Ollama 이외 구현과 이미지 요청 DTO는 다음 Phase에서 확장합니다.
- MCP 서버를 여러 개 등록하는 Client Manager, Agent Loop 정책/승인, 실행 감사 로그는 Phase 2에서 분리합니다.
- Workflow는 AI 호출 및 WinForms UI에서 분리된 JSON 기반 실행기와 검증 가능한 Selector 모델로 추가합니다.
- FlaUI, OCR, OpenCV, Database, SQL 결과 화면은 현재 저장소에 기반 구현이 없으므로 각 후속 Phase에서 패키지/API와 실제 대상 환경을 확인한 뒤 추가합니다.

## Phase 1 확인 결과 및 제약

- `dotnet build AI.slnx`: 통과 (0 경고, 0 오류).
- SDK smoke check에서 Stdio MCP 서버 도구 목록에 `start_chrome`이 표시됨.
- 로컬 Ollama에 `qwen3:4b` (2.5 GB)를 내려받고 Chrome 실행 요청에 `start_chrome` tool-call을 반환하는 것을 확인함.
- Ollama NDJSON 응답을 두 개 이상의 chunk로 받아 UI callback에 전달하는 provider smoke check 통과.
- AgentService end-to-end smoke check에서 정확한 입력 `크롬 켜줘`가 `start_chrome` 선택, MCP 실행, Chrome 프로세스 확인, 한국어 완료 응답으로 이어짐.
- Chrome은 테스트 전부터 실행 중이었으므로 새 창이 표시되는 사용자 화면 검증은 하지 않았습니다. WinForms UI 상호작용도 직접 수동 검증하지 않았습니다.
- 회사 배포를 위해 MCP 서버 DLL 및 종속 파일을 설치 패키지에 포함하는 배포 경로도 후속 작업에서 구성해야 합니다.
- 아직 미구현: AI Provider 대체 구현, 이미지 요청 DTO, 승인 UI, 일반 허용 프로세스 실행, Agent 실패 제한/감사 로그, 실행 기록/Workflow, UI Automation, MDIForm SQL, OCR/Vision.
