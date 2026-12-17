using AgentDock.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Color = Windows.UI.Color;
using ColorHelper = Microsoft.UI.ColorHelper;
using Colors = Microsoft.UI.Colors;

namespace AgentDock_App;

public sealed partial class TrayStatusControl : UserControl
{
    private readonly AgentDockClient _client;
    private readonly Dictionary<string, AgentViewModel> _agents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FrameworkElement> _nodes = new(StringComparer.OrdinalIgnoreCase);
    private bool _isLoaded;

    public event Action? OpenFullPanelRequested;
    public event Action? CloseRequested;

    /// <summary>内容行数变化后触发，宿主窗口据此重新按期望高度定尺寸。</summary>
    public event Action? ContentChanged;

    public TrayStatusControl(AgentDockClient client)
    {
        _client = client;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_isLoaded)
        {
            return;
        }
        _isLoaded = true;
        _client.ConnectionChanged += OnConnectionChanged;
        _client.AgentInfoReceived += OnAgentInfoReceived;
        _client.AgentStateReceived += OnAgentStateReceived;
        _client.MessageReceived += OnMessageReceived;
        _client.AgentUnregisteredReceived += OnAgentUnregistered;
        await RefreshAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_isLoaded)
        {
            return;
        }
        _isLoaded = false;
        _client.ConnectionChanged -= OnConnectionChanged;
        _client.AgentInfoReceived -= OnAgentInfoReceived;
        _client.AgentStateReceived -= OnAgentStateReceived;
        _client.MessageReceived -= OnMessageReceived;
        _client.AgentUnregisteredReceived -= OnAgentUnregistered;
    }

    private async Task RefreshAsync()
    {
        try
        {
            var agents = await _client.ConnectAsync();
            _agents.Clear();
            foreach (var pair in agents)
            {
                _agents[pair.Key] = pair.Value;
            }
            RebuildAgents();
            RebuildMessages(_client.CurrentMessages);
            SetConnection("已连接", true);
        }
        catch (Exception ex)
        {
            SetConnection("服务未启动", false);
            ToolTipService.SetToolTip(ConnectionText, new ToolTip { Content = ex.Message });
        }
    }

    private void OnConnectionChanged(string text) => _ = DispatcherQueue.TryEnqueue(() => SetConnection(text, text == "已连接"));

    private void OnAgentInfoReceived(AgentInfo info) => _ = DispatcherQueue.TryEnqueue(() => ApplyAgentInfo(info));

    private void OnAgentStateReceived(AgentState state) => _ = DispatcherQueue.TryEnqueue(() => ApplyAgentState(state));

    private void OnMessageReceived(AgentMessage message) => _ = DispatcherQueue.TryEnqueue(() => AddMessage(message));

    private void OnAgentUnregistered(string agentId) => _ = DispatcherQueue.TryEnqueue(() =>
    {
        if (_agents.Remove(agentId))
        {
            RebuildAgents();
        }
    });

    private void ApplyAgentInfo(AgentInfo info)
    {
        if (_agents.TryGetValue(info.Id, out var existing))
        {
            existing.UpdateInfo(info);
        }
        else
        {
            _agents[info.Id] = new AgentViewModel(info, new AgentState
            {
                AgentId = info.Id,
                Status = info.IsAvailable ? AgentStatus.Idle : AgentStatus.Offline
            });
        }
        RebuildAgents();
    }

    private void ApplyAgentState(AgentState state)
    {
        if (_agents.TryGetValue(state.AgentId, out var agent))
        {
            agent.UpdateState(state);
            RebuildAgents();
        }
    }

    private void SetConnection(string text, bool connected)
    {
        ConnectionText.Text = text;
        ConnectionDot.Fill = new SolidColorBrush(connected ? ColorHelper.FromArgb(255, 34, 197, 94) : ColorHelper.FromArgb(255, 148, 163, 184));
    }

    private void RebuildAgents()
    {
        AgentPanel.Children.Clear();
        _nodes.Clear();
        if (_agents.Count == 0)
        {
            AgentPanel.Children.Add(new TextBlock
            {
                Text = "暂无 Agent",
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            ContentChanged?.Invoke();
            return;
        }

        foreach (var agent in _agents.Values.OrderBy(x => x.Info.DisplayName))
        {
            var row = CreateAgentRow(agent);
            _nodes[agent.Info.Id] = row;
            AgentPanel.Children.Add(row);
            _ = LoadAgentIconAsync(agent);
        }

        ContentChanged?.Invoke();
    }

    /// <summary>异步加载 Agent 注册的图标；未提供或失败时保持字母头像。</summary>
    private async Task LoadAgentIconAsync(AgentViewModel agent)
    {
        var iconUrl = agent.Info.IconUrl;
        if (string.IsNullOrWhiteSpace(iconUrl))
        {
            return;
        }

        var source = await AgentIconCache.GetAsync(iconUrl);
        if (source is null
            || !_nodes.TryGetValue(agent.Info.Id, out var row)
            || row.Tag is not AgentRowState rowState
            || !string.Equals(rowState.LatestInfo.IconUrl, iconUrl, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        rowState.IconImage.Source = source;
        rowState.IconImage.Visibility = Visibility.Visible;
        rowState.LetterAvatar.Visibility = Visibility.Collapsed;
        // 有真实图标就不垫底色：图标自己就是头像，再套一层色块反而多余。
        rowState.Tile.Background = null;
    }

    private FrameworkElement CreateAgentRow(AgentViewModel agent)
    {
        var accent = ParseColor(agent.Info.AccentHex);
        var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(0, 2, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var avatar = new Grid
        {
            Width = 42,
            Height = 42,
            Margin = new Thickness(0, 0, 0, 4)
        };
        var tile = new Border
        {
            Width = 42,
            Height = 42,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(ColorHelper.FromArgb(38, accent.R, accent.G, accent.B))
        };
        var glyph = new TextBlock
        {
            Text = agent.Info.AvatarGlyph,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(accent),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var iconImage = new Image
        {
            Width = 32,
            Height = 32,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        tile.Child = new Grid { Children = { glyph, iconImage } };
        avatar.Children.Add(tile);
        var badge = CreateStatusBadge(agent.State.Status);
        badge.Width = 20;
        badge.Height = 20;
        badge.CornerRadius = new CornerRadius(10);
        badge.Padding = new Thickness(2);
        badge.HorizontalAlignment = HorizontalAlignment.Right;
        badge.VerticalAlignment = VerticalAlignment.Bottom;
        avatar.Children.Add(badge);
        Grid.SetColumn(avatar, 0);
        row.Children.Add(avatar);

        var textPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        textPanel.Children.Add(new TextBlock
        {
            Text = agent.Info.DisplayName,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        var activity = string.IsNullOrWhiteSpace(agent.State.Activity) ? null : agent.State.Activity;
        var statusLine = activity is null || activity == agent.StatusText
            ? agent.StatusText
            : $"{agent.StatusText} · {activity}";
        textPanel.Children.Add(new TextBlock
        {
            Text = statusLine,
            FontSize = 11,
            Foreground = new SolidColorBrush(ParseColor(agent.StatusColor)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2
        });
        Grid.SetColumn(textPanel, 1);
        row.Children.Add(textPanel);

        row.Tag = new AgentRowState { LatestInfo = agent.Info, LetterAvatar = glyph, IconImage = iconImage, Tile = tile };

        ToolTipService.SetToolTip(row, new ToolTip
        {
            Content = $"{agent.Info.DisplayName}\n{agent.StatusText}\n{agent.State.Activity ?? "当前没有正在执行的任务。"}"
        });
        return row;
    }

    private sealed class AgentRowState
    {
        public AgentInfo LatestInfo { get; init; } = null!;
        public TextBlock LetterAvatar { get; init; } = null!;
        public Image IconImage { get; init; } = null!;
        public Border Tile { get; init; } = null!;
    }

    private void RebuildMessages(IReadOnlyCollection<AgentMessage> messages)
    {
        MessagePanel.Children.Clear();
        var recent = messages.OrderByDescending(x => x.CreatedAt).Take(3).ToArray();
        if (recent.Length == 0)
        {
            MessagePanel.Children.Add(new TextBlock
            {
                Text = "暂无消息",
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            return;
        }

        foreach (var message in recent)
        {
            MessagePanel.Children.Add(new TextBlock
            {
                Text = $"{message.FromAgentId} → {message.ToAgentId}  {message.Content}",
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 2
            });
        }

        ContentChanged?.Invoke();
    }

    private void AddMessage(AgentMessage message)
    {
        RebuildMessages(_client.CurrentMessages);
    }

    private Border CreateStatusBadge(AgentStatus status)
    {
        var color = status switch
        {
            AgentStatus.Working => Colors.Blue,
            AgentStatus.Completed => ColorHelper.FromArgb(255, 34, 197, 94),
            AgentStatus.WaitingForInput => ColorHelper.FromArgb(255, 245, 158, 11),
            AgentStatus.AwaitingApproval or AgentStatus.Error => ColorHelper.FromArgb(255, 239, 68, 68),
            AgentStatus.Offline => ColorHelper.FromArgb(255, 107, 114, 128),
            _ => ColorHelper.FromArgb(255, 148, 163, 184)
        };
        var border = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(color),
            BorderThickness = new Thickness(1.5),
            BorderBrush = new SolidColorBrush(Colors.White),
            Padding = new Thickness(2)
        };
        var icon = status switch
        {
            AgentStatus.Completed => "check",
            AgentStatus.Working => "working",
            AgentStatus.WaitingForInput => "question",
            AgentStatus.AwaitingApproval or AgentStatus.Error => "alert",
            _ => "working"
        };
        border.Child = new Image
        {
            Source = new SvgImageSource(new Uri($"ms-appx:///Assets/status-{icon}.svg")),
            Width = 14,
            Height = 14
        };
        return border;
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshButton.IsEnabled = false;
        try
        {
            await RefreshAsync();
        }
        finally
        {
            RefreshButton.IsEnabled = true;
        }
    }

    private void OpenFullButton_Click(object sender, RoutedEventArgs e) => OpenFullPanelRequested?.Invoke();

    private void CloseButton_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private static Color ParseColor(string hex)
    {
        var value = hex.TrimStart('#');
        if (value.Length == 6)
        {
            return ColorHelper.FromArgb(255, Convert.ToByte(value[..2], 16), Convert.ToByte(value[2..4], 16), Convert.ToByte(value[4..6], 16));
        }
        return Colors.SlateGray;
    }
}
