using System.Data;

namespace AutoMation.MdiFormMock;

/// <summary>세 개의 고정 Mock 테이블만 조회할 수 있는 SQL 입력 화면입니다.</summary>
public sealed class SqlQueryForm : Form
{
    private readonly TextBox _sql = new();
    private readonly Button _run = new();
    private readonly DataGridView _grid = new();
    private readonly Label _status = new();

    public SqlQueryForm()
    {
        Text = "SQL 조회 · Mock Data";
        Name = "SqlQueryForm";
        AccessibleName = "SqlQueryForm";
        Width = 1000;
        Height = 620;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(8) };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 72));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var description = new Label { Text = "허용 테이블: TB_TR_HEADER, TB_TR_ITEM, TB_TR_TDR · 실제 DB가 아닌 고정 Mock 데이터", Dock = DockStyle.Fill, Name = "MockSqlDescription", AccessibleName = "MockSqlDescription" };
        _sql.Name = "SqlTextBox";
        _sql.AccessibleName = "SqlTextBox";
        _sql.Multiline = true;
        _sql.ScrollBars = ScrollBars.Vertical;
        _sql.Dock = DockStyle.Fill;
        _sql.Text = "SELECT * FROM TB_TR_HEADER";
        _run.Name = "QueryButton";
        _run.AccessibleName = "QueryButton";
        _run.Text = "조회";
        _run.Width = 120;
        _run.Height = 30;
        _run.Click += (_, _) => RunQuery();
        var commandRow = new FlowLayoutPanel { Dock = DockStyle.Fill };
        commandRow.Controls.Add(_run);
        _status.Name = "QueryStatus";
        _status.AccessibleName = "QueryStatus";
        _status.AutoSize = true;
        _status.Padding = new Padding(12, 8, 0, 0);
        commandRow.Controls.Add(_status);
        _grid.Name = "QueryResultGrid";
        _grid.AccessibleName = "QueryResultGrid";
        _grid.Dock = DockStyle.Fill;
        _grid.ReadOnly = true;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.DisplayedCells;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        layout.Controls.Add(description, 0, 0);
        layout.Controls.Add(_sql, 0, 1);
        layout.Controls.Add(commandRow, 0, 2);
        layout.Controls.Add(_grid, 0, 3);
        Controls.Add(layout);
    }

    public void SetQuery(string query) => _sql.Text = query;

    public DataTable RunQuery()
    {
        try
        {
            var data = MockDataStore.ExecuteSelect(_sql.Text);
            _grid.DataSource = data;
            _status.Text = $"{data.Rows.Count}행 · {data.Columns.Count}열 · Mock";
            return data;
        }
        catch (Exception ex)
        {
            _grid.DataSource = null;
            _status.Text = ex.Message;
            throw;
        }
    }
}
