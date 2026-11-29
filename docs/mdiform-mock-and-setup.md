# MDIForm Mock 테스트 앱

`AutoMation.MdiFormMock`은 실제 DB에 연결하지 않는 테스트용 MDI WinForms 앱입니다. SQL 화면은 `TB_TR_HEADER`, `TB_TR_ITEM`, `TB_TR_TDR`의 고정 샘플 행만 허용합니다. 그 밖의 SQL 및 테이블은 거부합니다.

MCP 서버가 실제 회사 MDIForm을 조작하려면 화면에서 확인한 창 식별자와 UI Automation Selector를 `%LOCALAPPDATA%\AutoMation\MdiFormSelectors.json`에 등록해야 합니다. 예시 파일은 `docs/mdiform-selectors.example.json`입니다. 이 파일의 빈 값은 회사 프로그램에서 확인한 값으로 채우고 `enabled`를 `true`로 설정하세요. 확인 전에는 MCP 서버가 Mock 상태를 반환하며 실제 업무 조회 성공으로 표시하지 않습니다.

## 자동 테스트

저장소 루트에서 실행합니다.

```powershell
dotnet build AI.slnx -c Release
dotnet run --project AutoMation.MdiFormSmokeTest\AutoMation.MdiFormSmokeTest.csproj -c Release -- $PWD
```

테스트는 Mock MDIForm을 실행한 뒤 실제 MCP Stdio Tool을 호출하고 FlaUI로 SQL 입력, 조회 버튼, DataGridView, 거래 조건 입력 및 결과 행 검증을 수행합니다. 결과에는 `isMock: true`가 기록됩니다.
