using AI.Models;
using AI.Services;
using AI.Views;

namespace AI;

/// <summary>간단한 Phase 1 채팅 화면입니다.</summary>
public partial class Form1 : Form
{
    private readonly SettingsService _settingsService = new();
    private readonly ComboBox _providerBox = new() { Width = 190, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _urlBox = new() { Width = 220 };
    private readonly ComboBox _modelBox = new() { Width = 180, DropDownStyle = ComboBoxStyle.DropDown };
    private readonly TextBox _apiKeyBox = new() { Width = 170, UseSystemPasswordChar = true };
    private readonly Label _apiKeyLabel = new() { Text = "API Key (미저장)", AutoSize = true, Padding = new Padding(8, 7, 0, 0) };
    private readonly Button _connectionButton = new() { Text = "연결 확인 및 모델 새로고침", AutoSize = true };
    private readonly Button _workflowButton = new() { Text = "Workflow Manager", AutoSize = true };
    private readonly TextBox _conversation = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill };
    private readonly TextBox _executionLog = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill };
    private readonly TextBox _prompt = new() { Dock = DockStyle.Fill };
    private readonly Button _sendButton = new() { Text = "전송", AutoSize = true };
    private readonly Button _cancelButton = new() { Text = "취소", AutoSize = true, Enabled = false };
    private readonly Label _status = new() { Text = "설정 불러오는 중...", AutoSize = true };
    private readonly ToolTip _providerToolTip = new();
    private CancellationTokenSource? _requestCancellation;
    private AgentService? _agent;
    private string? _agentConfigFingerprint;
    private string _selectedProvider = AIProviderFactory.Ollama;
    private bool _loadingSettings;
    private AppSettings _settings = new();
    private readonly AgentSession _session = new();

    public Form1()
    {
        InitializeComponent();
        Text = "AutoMation Manager – Windows AI Agent";
        Width = 920;
        Height = 650;
        BuildLayout();
        Shown += async (_, _) => await LoadSettingsAsync();
        _connectionButton.Click += async (_, _) => await CheckConnectionAsync();
        _providerBox.Items.Add(new ProviderChoice("Ollama · 로컬", AIProviderFactory.Ollama));
        _providerBox.Items.Add(new ProviderChoice("OpenAI 호환 · 클라우드/사내", AIProviderFactory.OpenAICompatible));
        _providerBox.SelectedIndex = 0;
        _selectedProvider = AIProviderFactory.Ollama;
        _providerBox.SelectedIndexChanged += ProviderSelectionChanged;
        _providerToolTip.SetToolTip(_providerBox, "원격 Provider 사용 시 대화 내용과 AI에 전달되는 Tool 결과가 설정한 원격 서버로 전송됩니다.");
        _apiKeyBox.Enabled = false;
        _apiKeyLabel.Enabled = false;
        _workflowButton.Click += async (_, _) =>
        {
            using var manager = new WorkflowManagerForm();
            manager.ShowDialog(this);
            if (_agent is not null)
            {
                try
                {
                    await _agent.RefreshWorkflowToolsAsync(CancellationToken.None, LogExecution);
                }
                catch (Exception ex) { LogExecution($"Workflow 목록 갱신 오류: {ex.Message}"); }
            }
        };
        _sendButton.Click += async (_, _) => await SendAsync();
        _cancelButton.Click += (_, _) => _requestCancellation?.Cancel();
        _prompt.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && !e.Shift)
            {
                e.SuppressKeyPress = true;
                await SendAsync();
            }
        };
        FormClosing += (_, _) => _requestCancellation?.Cancel();
        FormClosed += async (_, _) =>
        {
            if (_agent is not null) await _agent.DisposeAsync();
        };
    }

    private void BuildLayout()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(10) };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 62));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 38));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var settingsPanel = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        settingsPanel.Controls.Add(new Label { Text = "AI Provider", AutoSize = true, Padding = new Padding(0, 7, 0, 0) });
        settingsPanel.Controls.Add(_providerBox);
        settingsPanel.Controls.Add(new Label { Text = "서버 주소", AutoSize = true, Padding = new Padding(8, 7, 0, 0) });
        settingsPanel.Controls.Add(_urlBox);
        settingsPanel.Controls.Add(new Label { Text = "모델", AutoSize = true, Padding = new Padding(8, 7, 0, 0) });
        settingsPanel.Controls.Add(_modelBox);
        settingsPanel.Controls.Add(_apiKeyLabel);
        settingsPanel.Controls.Add(_apiKeyBox);
        settingsPanel.Controls.Add(_connectionButton);
        settingsPanel.Controls.Add(_workflowButton);
        settingsPanel.Controls.Add(_status);
        var inputPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, AutoSize = true };
        inputPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        inputPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        inputPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        inputPanel.Controls.Add(_prompt, 0, 0);
        inputPanel.Controls.Add(_sendButton, 1, 0);
        inputPanel.Controls.Add(_cancelButton, 2, 0);
        root.Controls.Add(settingsPanel, 0, 0);
        root.Controls.Add(_conversation, 0, 1);
        root.Controls.Add(new Label { Text = "Execution Log · Tool 호출 / 인자 / 실행 결과", AutoSize = true }, 0, 2);
        root.Controls.Add(_executionLog, 0, 3);
        root.Controls.Add(inputPanel, 0, 4);
        Controls.Add(root);
    }

    private async Task LoadSettingsAsync()
    {
        try
        {
            _settings = await _settingsService.LoadAsync();
            _loadingSettings = true;
            var configuredProvider = NormalizeProvider(_settings.AI.Provider);
            _providerBox.SelectedItem = _providerBox.Items.OfType<ProviderChoice>().First(item => item.Value == configuredProvider);
            _selectedProvider = configuredProvider;
            _urlBox.Text = _settings.AI.BaseUrl;
            _modelBox.Text = _settings.AI.Model;
            _loadingSettings = false;
            _apiKeyBox.Enabled = configuredProvider == AIProviderFactory.OpenAICompatible;
            _apiKeyLabel.Enabled = _apiKeyBox.Enabled;
            _status.Text = "AI Provider와 서버를 선택한 뒤 연결을 확인하세요.";
            await CheckConnectionAsync();
        }
        catch (Exception ex) { _status.Text = $"설정 오류: {ex.Message}"; }
    }

    private async Task CheckConnectionAsync()
    {
        _connectionButton.Enabled = false;
        try
        {
            _settings.AI.BaseUrl = _urlBox.Text.Trim();
            _settings.AI.Model = _modelBox.Text.Trim();
            _settings.AI.Provider = GetSelectedProvider();
            using var provider = AIProviderFactory.Create(_settings.AI, _apiKeyBox.Text);
            if (!await provider.CheckConnectionAsync(CancellationToken.None))
                throw new HttpRequestException("Ollama 서버가 연결을 거부했습니다.");
            var models = await provider.GetModelsAsync(CancellationToken.None);
            _modelBox.Items.Clear();
            _modelBox.Items.AddRange(models.Cast<object>().ToArray());
            var selectedModelIndex = Array.FindIndex(models.ToArray(), model =>
                string.Equals(model, _settings.AI.Model, StringComparison.OrdinalIgnoreCase));
            if (selectedModelIndex >= 0)
            {
                _modelBox.SelectedIndex = selectedModelIndex;
            }
            else if (string.IsNullOrWhiteSpace(_settings.AI.Model) && models.Count > 0)
            {
                _modelBox.SelectedIndex = 0;
                _settings.AI.Model = models[0];
            }
            else
            {
                _modelBox.Text = _settings.AI.Model;
            }
            await _settingsService.SaveAsync(_settings);
            _status.Text = models.Contains(_settings.AI.Model) ? $"연결됨 · {models.Count}개 모델" : $"연결됨 · {models.Count}개 모델. 목록에서 선택하세요.";
        }
        catch (Exception ex) { _status.Text = $"연결 실패: {ex.Message}"; }
        finally { _connectionButton.Enabled = true; }
    }

    private async Task SendAsync()
    {
        var prompt = _prompt.Text.Trim();
        if (prompt.Length == 0 || _requestCancellation is not null) return;
        _settings.AI.BaseUrl = _urlBox.Text.Trim();
        _settings.AI.Model = _modelBox.Text.Trim();
        _settings.AI.Provider = GetSelectedProvider();
        _prompt.Clear();
        _conversation.AppendText($"사용자: {prompt}{Environment.NewLine}");
        _requestCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Clamp(_settings.AI.TimeoutSeconds, 5, 600)));
        _sendButton.Enabled = false;
        _cancelButton.Enabled = true;
        _status.Text = "Agent 연결 확인 중...";
        try
        {
            var currentConfigFingerprint = GetAgentConfigFingerprint();
            if (_agent is null || !string.Equals(_agentConfigFingerprint, currentConfigFingerprint, StringComparison.Ordinal))
            {
                if (_agent is not null)
                {
                    await _agent.DisposeAsync();
                    _agent = null;
                    _agentConfigFingerprint = null;
                }
                _agent = await AgentService.CreateAsync(_settings.AI, _requestCancellation.Token, LogExecution, _apiKeyBox.Text);
                _agentConfigFingerprint = currentConfigFingerprint;
            }
            else
            {
                LogExecution("기존 AI HttpClient 및 MCP 연결 재사용");
            }

            _status.Text = "AI 판단 및 도구 실행 중...";
            _conversation.AppendText("AI: ");
            var responseStart = _conversation.TextLength;
            var streamed = new System.Text.StringBuilder();
            var answer = await _agent.AskAsync(prompt, _session, step =>
            {
                _status.Text = step;
                LogExecution(step);
            }, text =>
            {
                streamed.Append(text);
                _conversation.AppendText(text);
            }, _requestCancellation.Token);
            if (streamed.Length == 0) _conversation.AppendText(answer);
            else if (!streamed.ToString().Equals(answer, StringComparison.Ordinal))
            {
                _conversation.Select(responseStart, _conversation.TextLength - responseStart);
                _conversation.SelectedText = answer;
                _conversation.SelectionStart = _conversation.TextLength;
            }
            _conversation.AppendText($"{Environment.NewLine}{Environment.NewLine}");
            _status.Text = "완료";
            await _settingsService.SaveAsync(_settings);
        }
        catch (OperationCanceledException) { _status.Text = "작업이 취소되었습니다."; }
        catch (Exception ex)
        {
            _status.Text = "오류";
            _executionLog.AppendText($"{DateTime.Now:HH:mm:ss} 오류: {ex.Message}{Environment.NewLine}");
            _conversation.AppendText($"작업 오류: {ex.Message}{Environment.NewLine}{Environment.NewLine}");
        }
        finally
        {
            _requestCancellation.Dispose();
            _requestCancellation = null;
            _sendButton.Enabled = true;
            _cancelButton.Enabled = false;
        }
    }

    private void LogExecution(string message) =>
        _executionLog.AppendText($"{DateTime.Now:HH:mm:ss} {message}{Environment.NewLine}");

    private async void ProviderSelectionChanged(object? sender, EventArgs e)
    {
        var selected = GetSelectedProvider();
        if (_loadingSettings || selected == _selectedProvider) return;

        var currentUrl = _urlBox.Text.Trim().TrimEnd('/');
        if (string.Equals(currentUrl, GetDefaultBaseUrl(_selectedProvider), StringComparison.OrdinalIgnoreCase))
            _urlBox.Text = GetDefaultBaseUrl(selected);
        _selectedProvider = selected;
        _modelBox.Items.Clear();
        _modelBox.Text = "";
        _settings.AI.Model = "";
        _apiKeyBox.Enabled = selected == AIProviderFactory.OpenAICompatible;
        _apiKeyLabel.Enabled = _apiKeyBox.Enabled;
        _status.Text = "서버 주소를 확인하고 모델 목록을 새로고침하세요.";
        await CheckConnectionAsync();
    }

    private string GetAgentConfigFingerprint()
    {
        var raw = $"{_settings.AI.Provider}\n{_settings.AI.BaseUrl.Trim().TrimEnd('/')}\n{_apiKeyBox.Text}";
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw)));
    }

    private string GetSelectedProvider() => (_providerBox.SelectedItem as ProviderChoice)?.Value ?? AIProviderFactory.Ollama;

    private static string NormalizeProvider(string? provider) => provider == AIProviderFactory.OpenAICompatible
        ? AIProviderFactory.OpenAICompatible
        : AIProviderFactory.Ollama;

    private static string GetDefaultBaseUrl(string provider) => provider == AIProviderFactory.OpenAICompatible
        ? "https://api.openai.com/v1"
        : "http://localhost:11434";

    private sealed record ProviderChoice(string Label, string Value)
    {
        public override string ToString() => Label;
    }
}
