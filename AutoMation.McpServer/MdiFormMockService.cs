/// <summary>회사 MDIForm 설정이 없는 개발 PC에서 사용하는 명시적 Mock 응답입니다.</summary>
public sealed class MdiFormMockService(string configurationPath) : IMdiFormService
{
    public Task<MdiFormOperationResult> SearchTransactionAsync(string storeName, string transactionNo, string posNo, CancellationToken cancellationToken) =>
        Task.FromResult(NotConfigured("거래 조회"));

    public Task<MdiFormOperationResult> QueryTableAsync(string tableName, CancellationToken cancellationToken) =>
        Task.FromResult(NotConfigured("테이블 조회"));

    private MdiFormOperationResult NotConfigured(string operation) => new(
        false, true, true, false, operation, null, 0, [], [],
        $"실제 MDIForm Selector가 설정되지 않았습니다. 테스트용 Mock 응답이며 실제 업무 조회는 실행하지 않았습니다. 설정 파일: {configurationPath}", 0);
}
