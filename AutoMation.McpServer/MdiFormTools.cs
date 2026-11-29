using ModelContextProtocol.Server;
using System.ComponentModel;

/// <summary>MDI 업무 화면 조회를 한 번의 MCP 호출로 위임합니다.</summary>
[McpServerToolType]
public sealed class MdiFormTools(IMdiFormService service)
{
    [McpServerTool(Name = "mdiform_search_transaction")]
    [Description("MDIForm의 거래 조회 화면을 열고 점포명, 거래번호, POS 번호를 입력해 조회한 뒤 Grid 행을 검증합니다. 내부에서 대상 검색부터 실행 확인까지 처리하므로 다른 일반 UI Tool을 먼저 호출하지 마세요. 회사 Selector가 미구성된 경우 실제 업무를 조회하지 않고 오류를 반환합니다.")]
    public Task<MdiFormOperationResult> SearchTransaction(
        [Description("조회할 점포의 실제 표시명. 점포코드로 임의 변환하지 않습니다.")] string storeName,
        [Description("거래 일련번호. 선행 0 보존을 위해 문자열로 전달합니다.")] string transactionNo,
        [Description("POS 단말기 번호. 선행 0 보존을 위해 문자열로 전달합니다.")] string posNo,
        CancellationToken cancellationToken) => service.SearchTransactionAsync(storeName, transactionNo, posNo, cancellationToken);

    [McpServerTool(Name = "mdiform_query_table")]
    [Description("MDIForm SQL 조회 화면에서 허용된 Mock/업무 테이블 전체 조회를 실행합니다. tableName은 TB_TR_HEADER, TB_TR_ITEM, TB_TR_TDR 중 하나입니다. 임의 SQL은 받지 않습니다.")]
    public Task<MdiFormOperationResult> QueryTable(
        [Description("조회할 테이블 이름: TB_TR_HEADER, TB_TR_ITEM, TB_TR_TDR")] string tableName,
        CancellationToken cancellationToken) => service.QueryTableAsync(tableName, cancellationToken);
}
