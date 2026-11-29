using System.Data;

namespace AutoMation.MdiFormMock;

/// <summary>거래 조건과 결과를 표시하는 Mock 업무 화면입니다.</summary>
public sealed class TransactionSearchForm : Form
{
    private readonly TextBox _storeName = NewInput("StoreNameInput");
    private readonly TextBox _transactionNo = NewInput("TransactionNoInput");
    private readonly TextBox _posNo = NewInput("PosNoInput");
    private readonly DataGridView _grid = new();
    private readonly Label _status = new();

    public TransactionSearchForm(string? demoStoreName = null, string? demoTransactionNo = null, string? demoPosNo = null)
    {
        Text = "거래 조회 · Mock Data";
        Name = "TransactionSearchForm";
        AccessibleName = "TransactionSearchForm";
        Width = 1000;
        Height = 620;
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(8) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var inputs = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        inputs.Controls.Add(new Label { Text = "점포명", AutoSize = true, Padding = new Padding(0, 8, 0, 0) });
        inputs.Controls.Add(_storeName);
        inputs.Controls.Add(new Label { Text = "거래번호", AutoSize = true, Padding = new Padding(8, 8, 0, 0) });
        inputs.Controls.Add(_transactionNo);
        inputs.Controls.Add(new Label { Text = "POS 번호", AutoSize = true, Padding = new Padding(8, 8, 0, 0) });
        inputs.Controls.Add(_posNo);
        var button = new Button { Name = "TransactionSearchButton", AccessibleName = "TransactionSearchButton", Text = "조회", Width = 80 };
        button.Click += (_, _) => RunSearch();
        inputs.Controls.Add(button);
        _status.Name = "TransactionSearchStatus";
        _status.AccessibleName = "TransactionSearchStatus";
        _status.Dock = DockStyle.Fill;
        var statusPanel = new Panel { Dock = DockStyle.Fill };
        var notice = new Label { Text = "테스트 조건: 목동2점/9/1002, 목동7점/120/1004, 강남3점/350/1002, 안양2점/088/1001", AutoSize = true, Name = "MockTransactionNotice", AccessibleName = "MockTransactionNotice" };
        statusPanel.Controls.Add(notice);
        _status.Top = notice.Bottom + 2;
        statusPanel.Controls.Add(_status);
        _grid.Name = "TransactionResultGrid";
        _grid.AccessibleName = "TransactionResultGrid";
        _grid.Dock = DockStyle.Fill;
        _grid.ReadOnly = true;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.DisplayedCells;
        root.Controls.Add(inputs, 0, 0);
        root.Controls.Add(statusPanel, 0, 1);
        root.Controls.Add(_grid, 0, 2);
        Controls.Add(root);

        if (!string.IsNullOrWhiteSpace(demoStoreName) &&
            !string.IsNullOrWhiteSpace(demoTransactionNo) &&
            !string.IsNullOrWhiteSpace(demoPosNo))
        {
            Shown += (_, _) =>
            {
                _storeName.Text = demoStoreName;
                _transactionNo.Text = demoTransactionNo;
                _posNo.Text = demoPosNo;
                RunSearch();
            };
        }
    }

    public DataTable RunSearch()
    {
        if (string.IsNullOrWhiteSpace(_storeName.Text) || string.IsNullOrWhiteSpace(_transactionNo.Text) || string.IsNullOrWhiteSpace(_posNo.Text))
            throw new InvalidOperationException("점포명, 거래번호, POS 번호를 모두 입력하세요.");
        var data = MockDataStore.SearchTransactions(_storeName.Text.Trim(), _transactionNo.Text.Trim(), _posNo.Text.Trim());
        _grid.DataSource = data;
        _status.Text = $"{data.Rows.Count}행 · Mock 조회 결과";
        return data;
    }

    private static TextBox NewInput(string name) => new() { Name = name, AccessibleName = name, Width = 120 };
}
