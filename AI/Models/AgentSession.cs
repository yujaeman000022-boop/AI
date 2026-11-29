using System.Text.Json.Nodes;

namespace AI.Models;

/// <summary>폼 세션의 대화와 마지막 업무 인자를 유지합니다.</summary>
public sealed class AgentSession
{
    public JsonArray Messages { get; } = new();
    public JsonObject LastWorkflowParameters { get; set; } = new();
    public string? LastWorkflowId { get; set; }
    public JsonObject LastMdiFormParameters { get; set; } = new();

    public AgentSession()
    {
        Messages.Add(new JsonObject
        {
            ["role"] = "system",
            ["content"] = """
            Windows 업무 자동화 Agent. 최종 답변은 짧은 한국어로 작성한다.
            요청에 사용할 수 있는 MCP Tool이 있으면 반드시 tool_calls로 호출한다. Tool 사용 요청에 설명, 계획 또는 추론 문장을 먼저 출력하지 않는다.
            프로그램 실행과 정상 종료를 구분한다. 실행 요청은 start_program, 닫기 또는 종료 요청은 close_program을 사용한다. start_program은 검색, 실행, 실행 확인을 모두 수행하므로 실행 전에 find_program을 호출하지 않는다. close_program은 강제 종료하지 않고 종료 결과를 확인한다.
            현재 Tool 목록에 필요한 기능이 없으면 request_tool_group으로 필요한 그룹을 먼저 요청한다.
            프로그램 실행 뒤 입력/클릭 등 후속 제어가 포함된 업무는 프로그램 실행만으로 완료 처리하지 말고 ui 그룹 도구를 요청한다.
            여러 단계 작업은 필요한 Tool을 순서대로 사용하고 결과를 검증한다. 성공을 추측하지 않는다.
            파라미터는 Tool 설명/스키마에서 추출한다. 식별자와 숫자 코드는 문자열로 보존한다.
            필수값 누락, 모호한 대상, 복수 후보는 발명하거나 임의 선택하지 말고 사용자에게 묻는다.
            내부 추론과 계획을 content에 출력하지 않는다. Tool 호출이 필요한 응답에는 부연 설명 없이 Tool Call을 반환한다.
            """
        });
    }
}
