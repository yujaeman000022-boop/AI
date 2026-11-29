namespace AutoMation.MdiFormMock;

/// <summary>테스트용 MDI 업무 프로그램입니다. 표시되는 모든 행은 Mock 데이터입니다.</summary>
public sealed class MainMdiForm : Form
{
    private readonly MenuStrip _menu;

    public MainMdiForm(bool showDemoTransaction = false)
    {
        Text = "AutoMation MDIForm Mock";
        Name = "MockMdiMainWindow";
        AccessibleName = "MockMdiMainWindow";
        IsMdiContainer = true;
        Width = 1200;
        Height = 800;
        StartPosition = FormStartPosition.CenterScreen;

        _menu = new MenuStrip { Name = "MainMenu", AccessibleName = "MainMenu" };
        var sqlMenu = new ToolStripMenuItem("SQL 조회") { Name = "SqlQueryMenu", AccessibleName = "SqlQueryMenu" };
        var transactionMenu = new ToolStripMenuItem("거래 조회") { Name = "TransactionSearchMenu", AccessibleName = "TransactionSearchMenu" };
        sqlMenu.Click += (_, _) => OpenChild(new SqlQueryForm());
        transactionMenu.Click += (_, _) => OpenChild(new TransactionSearchForm());
        _menu.Items.Add(sqlMenu);
        _menu.Items.Add(transactionMenu);
        MainMenuStrip = _menu;
        Controls.Add(_menu);

        var note = new Label
        {
            Text = "Mock 전용 · 실제 DB 연결 없음 · 조회 > SQL 조회 또는 거래 조회",
            Dock = DockStyle.Top,
            Height = 32,
            TextAlign = ContentAlignment.MiddleLeft,
            Name = "MockNotice",
            AccessibleName = "MockNotice"
        };
        Controls.Add(note);
        note.BringToFront();
        if (showDemoTransaction)
            Shown += (_, _) => OpenChild(new TransactionSearchForm("목동7점", "120", "1004"));
        else
            OpenChild(new SqlQueryForm());
    }

    private void OpenChild(Form child)
    {
        foreach (var existing in MdiChildren.Where(item => item.GetType() == child.GetType()))
        {
            existing.Activate();
            child.Dispose();
            return;
        }
        child.MdiParent = this;
        child.Show();
    }
}
