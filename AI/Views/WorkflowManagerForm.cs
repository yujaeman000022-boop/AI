using System.Text.Json;
using AI.Models;

namespace AI.Views;

/// <summary>업무 Workflow와 자연어 매핑 메타데이터를 JSON으로 관리합니다.</summary>
public sealed class WorkflowManagerForm : Form
{
    private static readonly string StoragePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoMation", "Workflows");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private readonly ListBox _workflows = new() { Dock = DockStyle.Fill };
    private readonly TextBox _id = new() { Dock = DockStyle.Fill };
    private readonly TextBox _name = new() { Dock = DockStyle.Fill };
    private readonly TextBox _description = new() { Dock = DockStyle.Fill };
    private readonly TextBox _aliases = new() { Dock = DockStyle.Fill };
    private readonly DataGridView _parameters = new() { Dock = DockStyle.Fill, AllowUserToAddRows = true, AllowUserToDeleteRows = true, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill };
    private readonly TextBox _steps = new() { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Both, AcceptsReturn = true, AcceptsTab = true, Font = new Font("Consolas", 9) };

    public WorkflowManagerForm()
    {
        Text = "Workflow Manager";
        Width = 1180;
        Height = 820;
        StartPosition = FormStartPosition.CenterParent;
        BuildLayout();
        _workflows.SelectedIndexChanged += (_, _) => { if (_workflows.SelectedItem is WorkflowDefinition item) LoadDefinition(item); };
        RefreshList();
    }

    private void BuildLayout()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(8) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 240));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var left = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1 };
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var leftButtons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var newButton = new Button { Text = "새 Workflow", AutoSize = true };
        var deleteButton = new Button { Text = "삭제", AutoSize = true };
        leftButtons.Controls.Add(newButton);
        leftButtons.Controls.Add(deleteButton);
        left.Controls.Add(leftButtons, 0, 0);
        left.Controls.Add(_workflows, 0, 1);
        newButton.Click += (_, _) => LoadDefinition(new WorkflowDefinition { Id = Guid.NewGuid().ToString("N"), Name = "새 업무 Workflow" });
        deleteButton.Click += (_, _) => DeleteSelected();

        var editor = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 7, Padding = new Padding(8, 0, 0, 0) };
        editor.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
        editor.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        editor.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        editor.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        editor.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
        editor.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        editor.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        editor.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        editor.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        AddRow(editor, 0, "Workflow ID", _id);
        AddRow(editor, 1, "이름", _name);
        AddRow(editor, 2, "설명", _description);
        AddRow(editor, 3, "별칭 (; 구분)", _aliases);
        editor.Controls.Add(new Label { Text = "입력 파라미터", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 4);
        ConfigureParameterGrid();
        editor.Controls.Add(_parameters, 1, 4);
        editor.Controls.Add(new Label { Text = "단계 JSON", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 5);
        editor.Controls.Add(_steps, 1, 6);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var saveButton = new Button { Text = "저장", AutoSize = true };
        saveButton.Click += (_, _) => SaveDefinition();
        buttons.Controls.Add(saveButton);
        editor.Controls.Add(buttons, 1, 5);
        root.Controls.Add(left, 0, 0);
        root.Controls.Add(editor, 1, 0);
        Controls.Add(root);
    }

    private static void AddRow(TableLayoutPanel panel, int row, string label, Control control)
    {
        panel.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
        panel.Controls.Add(control, 1, row);
    }

    private void ConfigureParameterGrid()
    {
        _parameters.Columns.Add(new DataGridViewTextBoxColumn { Name = "Name", HeaderText = "파라미터 이름" });
        _parameters.Columns.Add(new DataGridViewTextBoxColumn { Name = "Description", HeaderText = "설명" });
        var type = new DataGridViewComboBoxColumn { Name = "Type", HeaderText = "데이터 타입" };
        type.Items.AddRange("string", "identifier", "date", "number", "integer", "boolean");
        _parameters.Columns.Add(type);
        _parameters.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Required", HeaderText = "필수" });
        _parameters.Columns.Add(new DataGridViewTextBoxColumn { Name = "DefaultValue", HeaderText = "기본값" });
        _parameters.Columns.Add(new DataGridViewTextBoxColumn { Name = "Aliases", HeaderText = "별칭 (; 구분)" });
        _parameters.Columns.Add(new DataGridViewTextBoxColumn { Name = "BusinessTerms", HeaderText = "업무 용어 (; 구분)" });
        _parameters.Columns.Add(new DataGridViewTextBoxColumn { Name = "LookupWorkflowId", HeaderText = "마스터 Lookup Workflow ID" });
        _parameters.Columns.Add(new DataGridViewTextBoxColumn { Name = "LookupInputParameter", HeaderText = "Lookup 입력 파라미터" });
        _parameters.Columns.Add(new DataGridViewTextBoxColumn { Name = "LookupOutputPath", HeaderText = "Lookup 출력 경로" });
    }

    private void RefreshList(string? selectId = null)
    {
        Directory.CreateDirectory(StoragePath);
        var definitions = new List<WorkflowDefinition>();
        foreach (var file in Directory.EnumerateFiles(StoragePath, "*.json"))
        {
            try
            {
                var item = JsonSerializer.Deserialize<WorkflowDefinition>(File.ReadAllText(file), JsonOptions);
                if (item is not null) definitions.Add(item);
            }
            catch { }
        }
        _workflows.DataSource = definitions;
        _workflows.DisplayMember = nameof(WorkflowDefinition.Name);
        if (!string.IsNullOrWhiteSpace(selectId)) _workflows.SelectedItem = definitions.FirstOrDefault(item => item.Id == selectId);
    }

    private void LoadDefinition(WorkflowDefinition definition)
    {
        _id.Text = definition.Id;
        _name.Text = definition.Name;
        _description.Text = definition.Description;
        _aliases.Text = string.Join("; ", definition.Aliases);
        _parameters.Rows.Clear();
        foreach (var parameter in definition.Parameters)
            _parameters.Rows.Add(parameter.Name, parameter.Description, parameter.Type, parameter.Required, parameter.DefaultValue,
                string.Join("; ", parameter.Aliases), string.Join("; ", parameter.BusinessTerms), parameter.LookupWorkflowId,
                parameter.LookupInputParameter, parameter.LookupOutputPath);
        _steps.Text = JsonSerializer.Serialize(definition.Steps, JsonOptions);
    }

    private void SaveDefinition()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_id.Text) || string.IsNullOrWhiteSpace(_name.Text)) throw new InvalidDataException("Workflow ID와 이름을 입력하세요.");
            if (_id.Text.Length > 80 || _id.Text.Any(character => !char.IsLetterOrDigit(character) && character is not ('_' or '-')))
                throw new InvalidDataException("Workflow ID는 영문/숫자/밑줄/하이픈 80자 이내로 입력하세요.");
            var definition = new WorkflowDefinition
            {
                Id = _id.Text.Trim(), Name = _name.Text.Trim(), Description = _description.Text.Trim(),
                Aliases = Split(_aliases.Text),
                Steps = JsonSerializer.Deserialize<List<WorkflowStep>>(_steps.Text, JsonOptions) ?? []
            };
            foreach (DataGridViewRow row in _parameters.Rows)
            {
                if (row.IsNewRow || string.IsNullOrWhiteSpace(Convert.ToString(row.Cells["Name"].Value))) continue;
                definition.Parameters.Add(new WorkflowParameter
                {
                    Name = Convert.ToString(row.Cells["Name"].Value)!.Trim(),
                    Description = Convert.ToString(row.Cells["Description"].Value) ?? "",
                    Type = Convert.ToString(row.Cells["Type"].Value) ?? "string",
                    Required = Convert.ToBoolean(row.Cells["Required"].Value ?? false),
                    DefaultValue = Convert.ToString(row.Cells["DefaultValue"].Value),
                    Aliases = Split(Convert.ToString(row.Cells["Aliases"].Value)),
                    BusinessTerms = Split(Convert.ToString(row.Cells["BusinessTerms"].Value)),
                    LookupWorkflowId = Convert.ToString(row.Cells["LookupWorkflowId"].Value),
                    LookupInputParameter = Convert.ToString(row.Cells["LookupInputParameter"].Value),
                    LookupOutputPath = Convert.ToString(row.Cells["LookupOutputPath"].Value)
                });
            }
            if (definition.Parameters.GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
                throw new InvalidDataException("파라미터 이름은 중복될 수 없습니다.");
            var fileName = Path.Combine(StoragePath, definition.Id + ".json");
            File.WriteAllText(fileName, JsonSerializer.Serialize(definition, JsonOptions));
            RefreshList(definition.Id);
            MessageBox.Show("Workflow를 저장했습니다. 다음 Agent 요청부터 해당 파라미터 Tool Schema를 사용합니다.", "Workflow", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Workflow 저장 오류", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    private void DeleteSelected()
    {
        if (_workflows.SelectedItem is not WorkflowDefinition item) return;
        var path = Path.Combine(StoragePath, item.Id + ".json");
        if (File.Exists(path)) File.Delete(path);
        RefreshList();
    }

    private static List<string> Split(string? value) => (value ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
