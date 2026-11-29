using System.Data;
using System.Text.RegularExpressions;

namespace AutoMation.MdiFormMock;

/// <summary>실제 DB에 연결하지 않고 고정된 샘플 행만 제공하는 Mock 저장소입니다.</summary>
public static partial class MockDataStore
{
    private static readonly Dictionary<string, DataTable> Tables = BuildTables();

    public static IReadOnlyList<string> TableNames => Tables.Keys.OrderBy(name => name, StringComparer.Ordinal).ToArray();

    public static DataTable ExecuteSelect(string sql)
    {
        var match = SelectTablePattern().Match(sql.Trim());
        if (!match.Success)
            throw new InvalidOperationException("Mock은 TB_TR_HEADER, TB_TR_ITEM, TB_TR_TDR의 SELECT * 조회만 허용합니다.");
        return Tables[match.Groups[1].Value.ToUpperInvariant()].Copy();
    }

    public static DataTable SearchTransactions(string storeName, string transactionNo, string posNo)
    {
        var table = Tables["TB_TR_HEADER"];
        var rows = table.AsEnumerable().Where(row =>
            row.Field<string>("StoreName")!.Contains(storeName, StringComparison.OrdinalIgnoreCase) &&
            row.Field<string>("TransactionNo") == transactionNo &&
            row.Field<string>("PosNo") == posNo);
        return rows.Any() ? rows.CopyToDataTable() : table.Clone();
    }

    private static Dictionary<string, DataTable> BuildTables()
    {
        var header = CreateTable("TB_TR_HEADER", ("StoreName", typeof(string)), ("StoreCode", typeof(string)), ("BusinessDate", typeof(string)),
            ("TransactionNo", typeof(string)), ("PosNo", typeof(string)), ("TotalAmount", typeof(decimal)), ("Status", typeof(string)));
        header.Rows.Add("목동2점", "00002", "2026-11-29", "9", "1002", 12800m, "정상");
        header.Rows.Add("목동7점", "00107", "2026-11-29", "120", "1004", 32500m, "정상");
        header.Rows.Add("강남3점", "00003", "2026-11-29", "350", "1002", 18400m, "정상");
        header.Rows.Add("안양2점", "00022", "2026-11-29", "088", "1001", 9900m, "정상");
        header.Rows.Add("목동7점", "00107", "2026-11-28", "121", "1004", 15700m, "취소");

        var item = CreateTable("TB_TR_ITEM", ("StoreCode", typeof(string)), ("TransactionNo", typeof(string)), ("PosNo", typeof(string)),
            ("LineNo", typeof(string)), ("ProductCode", typeof(string)), ("ProductName", typeof(string)), ("Quantity", typeof(decimal)), ("Amount", typeof(decimal)));
        item.Rows.Add("00107", "120", "1004", "01", "8801001", "생수", 2m, 2000m);
        item.Rows.Add("00107", "120", "1004", "02", "8801002", "도시락", 1m, 10500m);
        item.Rows.Add("00003", "350", "1002", "01", "8801003", "우유", 2m, 5800m);
        item.Rows.Add("00022", "088", "1001", "01", "8801004", "빵", 1m, 2500m);

        var tdr = CreateTable("TB_TR_TDR", ("StoreCode", typeof(string)), ("TransactionNo", typeof(string)), ("PosNo", typeof(string)),
            ("TenderSeq", typeof(string)), ("TenderType", typeof(string)), ("TenderAmount", typeof(decimal)), ("ApprovalNo", typeof(string)));
        tdr.Rows.Add("00107", "120", "1004", "01", "카드", 32500m, "MOCK000120");
        tdr.Rows.Add("00003", "350", "1002", "01", "현금", 18400m, "");
        tdr.Rows.Add("00022", "088", "1001", "01", "카드", 9900m, "MOCK000088");

        return new Dictionary<string, DataTable>(StringComparer.OrdinalIgnoreCase)
        {
            ["TB_TR_HEADER"] = header,
            ["TB_TR_ITEM"] = item,
            ["TB_TR_TDR"] = tdr
        };
    }

    private static DataTable CreateTable(string name, params (string Name, Type Type)[] columns)
    {
        var table = new DataTable(name);
        foreach (var (columnName, type) in columns) table.Columns.Add(columnName, type);
        return table;
    }

    [GeneratedRegex(@"^SELECT\s+\*\s+FROM\s+(TB_TR_HEADER|TB_TR_ITEM|TB_TR_TDR)\s*;?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SelectTablePattern();
}
