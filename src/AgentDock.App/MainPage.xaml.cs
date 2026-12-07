using AgentDock.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Color = Windows.UI.Color;
using ColorHelper = Microsoft.UI.ColorHelper;
using Colors = Microsoft.UI.Colors;

namespace AgentDock_App;

public sealed partial class MainPage : Page
{
    private readonly AgentDockClient _client;
    private readonly Dictionary<string, AgentViewModel> _agents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Border> _nodes = new(StringComparer.OrdinalIgnoreCase);
    private int _messageCount;
    private bool _subscribed;

    public MainPage()
    {
        _client = ((App)Application.Current).Client;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed)
        {
            _client.ConnectionChanged += OnConnectionChanged;
            _client.AgentInfoReceived += OnAgentInfoReceived;
            _client.AgentStateReceived += OnAgentStateReceived;
            _client.MessageReceived += OnMessageReceived;
            _client.AgentUnregisteredReceived += OnAgentUnregistered;
            _subscribed = true;
        }
        await ConnectAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed)
        {
            return;
        }
        _client.ConnectionChanged -= OnConnectionChanged;
        _client.AgentInfoReceived -= OnAgentInfoReceived;
        _client.AgentStateReceived -= OnAgentStateReceived;
        _client.MessageReceived -= OnMessageReceived;
        _client.AgentUnregisteredReceived -= OnAgentUnregistered;
        _subscribed = false;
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
            RefreshLeaderCombo();
        }
    });

    private async Task ConnectAsync()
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
            RefreshLeaderCombo();
            RebuildMessages(_client.CurrentMessages);
            _messageCount = _client.CurrentMessages.Count;
            MessageCountText.Text = $"{_messageCount} 条消息";
        }
        catch (Exception ex)
        {
            SetConnection("本地服务未启动", false);
            ToolTipService.SetToolTip(ConnectionText, new ToolTip { Content = ex.Message });
        }
    }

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
        RefreshLeaderCombo();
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

    private void RefreshLeaderCombo()
    {
        var selectedId = LeaderComboBox.SelectedValue as string;
        LeaderComboBox.ItemsSource = _agents.Values
            .Where(x => (x.IsAvailable || x.Info.CanLaunchOffline) && x.Info.Capabilities.CanLead)
            .ToArray();
        if (selectedId is not null && _agents.Values.Any(x => x.Info.Id == selectedId && (x.IsAvailable || x.Info.CanLaunchOffline)))
        {
            LeaderComboBox.SelectedValue = selectedId;
        }
        else
        {
            LeaderComboBox.SelectedIndex = LeaderComboBox.Items.Count > 0 ? 0 : -1;
        }
    }

    private void RebuildAgents()
    {
        AgentListPanel.Children.Clear();
        _nodes.Clear();

        foreach (var agent in _agents.Values.OrderBy(x => x.Info.DisplayName))
        {
            var row = CreateAgentRow(agent);
            _nodes[agent.Info.Id] = row;
            AgentListPanel.Children.Add(row);
        }

        EmptyHint.Visibility = _agents.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Border CreateAgentRow(AgentViewModel agent)
    {
        var accent = ParseColor(agent.Info.AccentHex);
        var row = new Border
        {
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(12),
            Background = (Brush)Application.Current.Resources["ControlFillColorDefaultBrush"],
            BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(90, accent.R, accent.G, accent.B)),
            BorderThickness = new Thickness(1),
            Tag = agent.Info.Id
        };

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var avatar = new Grid
        {
            Width = 46,
            Height = 46,
            VerticalAlignment = VerticalAlignment.Center
        };
        var circle = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(23),
            BorderThickness = new Thickness(1.5),
            BorderBrush = new SolidColorBrush(accent),
            Background = new SolidColorBrush(ColorHelper.FromArgb(38, accent.R, accent.G, accent.B))
        };
        var glyph = new TextBlock
        {
            Text = agent.Info.AvatarGlyph,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(accent),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        circle.Child = glyph;
        avatar.Children.Add(circle);
        var badge = CreateStatusBadge(agent.State.Status);
        badge.Width = 20;
        badge.Height = 20;
        badge.CornerRadius = new CornerRadius(10);
        badge.Padding = new Thickness(2);
        badge.HorizontalAlignment = HorizontalAlignment.Right;
        badge.VerticalAlignment = VerticalAlignment.Bottom;
        avatar.Children.Add(badge);
        Grid.SetColumn(avatar, 0);
        grid.Children.Add(avatar);

        var textPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        textPanel.Children.Add(new TextBlock
        {
            Text = agent.Info.DisplayName,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        textPanel.Children.Add(new TextBlock
        {
            Text = agent.Info.Kind,
            FontSize = 11,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        var activity = string.IsNullOrWhiteSpace(agent.State.Activity) ? null : agent.State.Activity;
        var statusLine = activity is null || activity == agent.StatusText
            ? agent.StatusText
            : $"{agent.StatusText} · {activity}";
        textPanel.Children.Add(new TextBlock
        {
            Text = statusLine,
            FontSize = 12,
            Foreground = new SolidColorBrush(ParseColor(agent.StatusColor)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetColumn(textPanel, 1);
        grid.Children.Add(textPanel);

        row.Child = grid;
        ToolTipService.SetToolTip(row, BuildToolTip(agent));
        return row;
    }

    private ToolTip BuildToolTip(AgentViewModel agent)
    {
        var panel = new StackPanel { Spacing = 4, MaxWidth = 280 };
        panel.Children.Add(new TextBlock { Text = agent.Info.DisplayName, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = $"{agent.StatusText} · {agent.Info.Kind}", FontSize = 12, Foreground = new SolidColorBrush(ParseColor(agent.StatusColor)) });
        panel.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(agent.State.Activity) ? "当前没有正在执行的任务。" : agent.State.Activity,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        if (!string.IsNullOrWhiteSpace(agent.State.CurrentTaskId))
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"任务：{agent.State.CurrentTaskId}",
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
        }
        return new ToolTip { Content = panel };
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

    private void LeaderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LeaderComboBox.SelectedItem is AgentViewModel agent)
        {
            PromptTextBox.PlaceholderText = $"描述你想完成的任务。{agent.Info.DisplayName} 将作为主 Agent，自行判断是否调用其他 Agent。";
        }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        Frame?.Navigate(typeof(SettingsPage));
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var agents = await _client.RefreshAsync();
            _agents.Clear();
            foreach (var pair in agents)
            {
                _agents[pair.Key] = pair.Value;
            }
            RebuildAgents();
            RefreshLeaderCombo();
            RebuildMessages(_client.CurrentMessages);
            SetConnection("已刷新", true);
        }
        catch (Exception ex)
        {
            SetConnection("刷新失败", false);
            AddMessage(new AgentMessage(Guid.NewGuid().ToString("N"), "system", "user", AgentMessageKind.System, ex.Message, DateTimeOffset.UtcNow));
        }
    }

    private async void SubmitButton_Click(object sender, RoutedEventArgs e)
    {
        if (LeaderComboBox.SelectedValue is not string leaderId)
        {
            return;
        }

        var repository = RepositoryTextBox.Text.Trim();
        var prompt = PromptTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(repository) || string.IsNullOrWhiteSpace(prompt))
        {
            AddMessage(new AgentMessage(Guid.NewGuid().ToString("N"), "system", "user", AgentMessageKind.System, "请填写 Git 仓库路径和任务描述。", DateTimeOffset.UtcNow));
            return;
        }

        SubmitButton.IsEnabled = false;
        try
        {
            var task = await _client.SubmitTaskAsync(leaderId, prompt, repository, AllowNoChangesCheckBox.IsChecked == true);
            AddMessage(new AgentMessage(Guid.NewGuid().ToString("N"), "user", leaderId, AgentMessageKind.Task, prompt, DateTimeOffset.UtcNow, task.Id));
            PromptTextBox.Text = string.Empty;
            SetConnection($"任务已创建：{task.Title}", true);
        }
        catch (Exception ex)
        {
            AddMessage(new AgentMessage(Guid.NewGuid().ToString("N"), "system", "user", AgentMessageKind.System, ex.Message, DateTimeOffset.UtcNow));
        }
        finally
        {
            SubmitButton.IsEnabled = true;
        }
    }

    private void AddMessage(AgentMessage message)
    {
        _messageCount++;
        MessageCountText.Text = $"{_messageCount} 条消息";

        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12),
            Background = (Brush)Application.Current.Resources["ControlFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1)
        };
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock
        {
            Text = $"{message.FromAgentId}  →  {message.ToAgentId}",
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 100, 116, 139))
        });
        panel.Children.Add(new TextBlock
        {
            Text = message.Content,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = message.CreatedAt.ToLocalTime().ToString("HH:mm:ss"),
            FontSize = 10,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        card.Child = panel;
        MessagePanel.Children.Insert(0, card);
        while (MessagePanel.Children.Count > 30)
        {
            MessagePanel.Children.RemoveAt(MessagePanel.Children.Count - 1);
        }

        if (message.FromAgentId != "user" && message.ToAgentId != "user")
        {
            _ = AnimateMessageAsync(message.FromAgentId, message.ToAgentId);
        }
    }

    private void RebuildMessages(IReadOnlyCollection<AgentMessage> messages)
    {
        MessagePanel.Children.Clear();
        foreach (var message in messages.OrderByDescending(x => x.CreatedAt).Take(30).Reverse())
        {
            AddMessage(message);
        }
        _messageCount = messages.Count;
        MessageCountText.Text = $"{_messageCount} 条消息";
    }

    private async Task AnimateMessageAsync(string fromAgentId, string toAgentId)
    {
        if (!_nodes.TryGetValue(fromAgentId, out var fromNode) || !_nodes.TryGetValue(toAgentId, out var toNode))
        {
            return;
        }
        if (fromNode.ActualWidth <= 0 || fromNode.ActualHeight <= 0 || toNode.ActualWidth <= 0 || toNode.ActualHeight <= 0)
        {
            return;
        }

        var start = fromNode.TransformToVisual(AnimationCanvas).TransformPoint(new Point(fromNode.ActualWidth / 2, fromNode.ActualHeight / 2));
        var end = toNode.TransformToVisual(AnimationCanvas).TransformPoint(new Point(toNode.ActualWidth / 2, toNode.ActualHeight / 2));
        if (start.X < 0 || start.Y < 0 || end.X < 0 || end.Y < 0
            || start.X > AnimationCanvas.ActualWidth || start.Y > AnimationCanvas.ActualHeight
            || end.X > AnimationCanvas.ActualWidth || end.Y > AnimationCanvas.ActualHeight)
        {
            return;
        }

        var plane = new Image
        {
            Width = 28,
            Height = 28,
            Source = new SvgImageSource(new Uri("ms-appx:///Assets/paper-plane.svg")),
            Rotation = 35
        };
        Canvas.SetLeft(plane, start.X - 14);
        Canvas.SetTop(plane, start.Y - 14);
        AnimationCanvas.Children.Add(plane);

        var storyboard = new Storyboard();
        var leftAnimation = new DoubleAnimation
        {
            From = start.X - 14,
            To = end.X - 14,
            Duration = new Duration(TimeSpan.FromMilliseconds(850)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
            EnableDependentAnimation = true
        };
        var topAnimation = new DoubleAnimation
        {
            From = start.Y - 14,
            To = end.Y - 14,
            Duration = new Duration(TimeSpan.FromMilliseconds(850)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(leftAnimation, plane);
        Storyboard.SetTargetProperty(leftAnimation, "(Canvas.Left)");
        Storyboard.SetTarget(topAnimation, plane);
        Storyboard.SetTargetProperty(topAnimation, "(Canvas.Top)");
        storyboard.Children.Add(leftAnimation);
        storyboard.Children.Add(topAnimation);
        storyboard.Completed += (_, _) => AnimationCanvas.Children.Remove(plane);
        storyboard.Begin();
        await Task.Delay(900);
        AnimationCanvas.Children.Remove(plane);
    }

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
