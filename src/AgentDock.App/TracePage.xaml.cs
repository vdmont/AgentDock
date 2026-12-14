using AgentDock.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Color = Windows.UI.Color;
using ColorHelper = Microsoft.UI.ColorHelper;

namespace AgentDock_App;

/// <summary>
/// 调度拓扑：按 ParentTaskId 把任务排成层次图，一眼看清谁委派给谁、谁在干活、谁卡住了。
/// 布局用 Canvas 手工算坐标，不依赖任何图形库。
/// </summary>
public sealed partial class TracePage : Page
{
    private const double NodeWidth = 200;
    private const double NodeHeight = 78;
    private const double HorizontalGap = 24;
    private const double LayerHeight = 110;
    private const double SlotWidth = NodeWidth + HorizontalGap;

    private readonly AgentDockClient _client;
    private readonly Dictionary<string, string> _agentNames = new(StringComparer.OrdinalIgnoreCase);
    private bool _loading;

    public TracePage()
    {
        _client = ((App)Application.Current).Client;
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await LoadAsync();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await LoadAsync();
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        if (Frame?.CanGoBack == true)
        {
            Frame.GoBack();
        }
    }

    private async Task LoadAsync()
    {
        if (_loading)
        {
            return;
        }

        _loading = true;
        TraceRefreshButton.IsEnabled = false;
        try
        {
            // 先刷新 Agent 缓存（拿到显示名），再拉任务列表。两次都是 GET /api/state。
            await _client.RefreshAsync();
            _agentNames.Clear();
            foreach (var agent in _client.CurrentAgents)
            {
                _agentNames[agent.Info.Id] = agent.Info.DisplayName;
            }

            var tasks = await _client.FetchTasksAsync();
            Rebuild(tasks);
        }
        catch (Exception ex)
        {
            AgentDockLog.Write($"TracePage.LoadAsync failed: {ex}");
            GraphCanvas.Children.Clear();
            GraphCanvas.Width = 0;
            GraphCanvas.Height = 0;
            GraphCanvas.Visibility = Visibility.Collapsed;
            SummaryText.Text = "无法读取任务列表：本地服务未响应。";
            EmptyHint.Text = "读取任务列表失败。请确认本地服务已启动，然后点右上角「刷新」重试。";
            EmptyHint.Visibility = Visibility.Visible;
        }
        finally
        {
            _loading = false;
            TraceRefreshButton.IsEnabled = true;
        }
    }

    /// <summary>层级布局：根任务在第 0 层，子任务深度 +1；同层按 DFS 顺序从左到右，整层水平居中。</summary>
    private void Rebuild(IReadOnlyList<DockTask> tasks)
    {
        GraphCanvas.Children.Clear();

        var running = tasks.Count(x => x.Status is DockTaskStatus.Running or DockTaskStatus.Merging);
        var stuck = tasks.Count(IsStuck);
        SummaryText.Text = $"{tasks.Count} 个任务 · {running} 运行中 · {stuck} 卡住";

        if (tasks.Count == 0)
        {
            GraphCanvas.Width = 0;
            GraphCanvas.Height = 0;
            GraphCanvas.Visibility = Visibility.Collapsed;
            EmptyHint.Text = "还没有任务。Agent 之间开始委派后，这里会显示调用关系。";
            EmptyHint.Visibility = Visibility.Visible;
            return;
        }

        EmptyHint.Visibility = Visibility.Collapsed;
        GraphCanvas.Visibility = Visibility.Visible;

        var byId = new Dictionary<string, DockTask>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in tasks)
        {
            byId[task.Id] = task;
        }

        var childrenOf = new Dictionary<string, List<DockTask>>(StringComparer.OrdinalIgnoreCase);
        var roots = new List<DockTask>();
        foreach (var task in tasks.OrderBy(x => x.CreatedAt))
        {
            var parentId = task.ParentTaskId;
            var hasParent = !string.IsNullOrWhiteSpace(parentId)
                && !string.Equals(parentId, task.Id, StringComparison.OrdinalIgnoreCase)
                && byId.ContainsKey(parentId!);
            if (!hasParent)
            {
                roots.Add(task);
                continue;
            }

            if (!childrenOf.TryGetValue(parentId!, out var siblings))
            {
                siblings = new List<DockTask>();
                childrenOf[parentId!] = siblings;
            }
            siblings.Add(task);
        }

        var levels = new SortedDictionary<int, List<DockTask>>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Walk(DockTask task, int depth)
        {
            if (!visited.Add(task.Id))
            {
                return; // 防御环状 ParentTaskId
            }

            if (!levels.TryGetValue(depth, out var levelTasks))
            {
                levelTasks = new List<DockTask>();
                levels[depth] = levelTasks;
            }
            levelTasks.Add(task);

            if (childrenOf.TryGetValue(task.Id, out var children))
            {
                foreach (var child in children.OrderBy(x => x.CreatedAt))
                {
                    Walk(child, depth + 1);
                }
            }
        }

        foreach (var root in roots.OrderBy(x => x.CreatedAt))
        {
            Walk(root, 0);
        }

        // 父任务缺失/成环导致没被遍历到的任务，按根处理，保证所有任务都能出现。
        foreach (var task in tasks.OrderBy(x => x.CreatedAt))
        {
            if (!visited.Contains(task.Id))
            {
                Walk(task, 0);
            }
        }

        var maxLevelWidth = levels.Values.Max(x => x.Count * SlotWidth - HorizontalGap);
        var maxDepth = levels.Keys.Max();

        var positions = new Dictionary<string, (double X, double Y)>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in levels)
        {
            var level = pair.Value;
            var levelWidth = level.Count * SlotWidth - HorizontalGap;
            var offset = (maxLevelWidth - levelWidth) / 2;
            for (var i = 0; i < level.Count; i++)
            {
                positions[level[i].Id] = (offset + i * SlotWidth, pair.Key * LayerHeight);
            }
        }

        // 先画连线（压在节点下面）：父节点底部中点 → 子节点顶部中点。
        var lineBrush = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        foreach (var task in tasks)
        {
            var parentId = task.ParentTaskId;
            if (string.IsNullOrWhiteSpace(parentId)
                || !positions.TryGetValue(parentId!, out var parentPosition)
                || !positions.TryGetValue(task.Id, out var childPosition))
            {
                continue;
            }

            GraphCanvas.Children.Add(new Line
            {
                X1 = parentPosition.X + NodeWidth / 2,
                Y1 = parentPosition.Y + NodeHeight,
                X2 = childPosition.X + NodeWidth / 2,
                Y2 = childPosition.Y,
                Stroke = lineBrush,
                StrokeThickness = 1
            });
        }

        foreach (var task in tasks)
        {
            if (positions.TryGetValue(task.Id, out var position))
            {
                AddNode(task, position.X, position.Y);
            }
        }

        GraphCanvas.Width = maxLevelWidth;
        GraphCanvas.Height = maxDepth * LayerHeight + NodeHeight + 8;
    }

    private void AddNode(DockTask task, double x, double y)
    {
        var statusBrush = new SolidColorBrush(StatusColor(task.Status));
        var stuck = IsStuck(task);
        var warnColor = task.Status == DockTaskStatus.Failed ? "#EF4444" : "#F59E0B";

        var card = new Border
        {
            Width = NodeWidth,
            Height = NodeHeight,
            Padding = new Thickness(10),
            CornerRadius = new CornerRadius(10),
            Background = (Brush)Application.Current.Resources["ControlFillColorDefaultBrush"],
            BorderBrush = stuck
                ? new SolidColorBrush(ParseColor(warnColor))
                : (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(stuck ? 2 : 1),
            Tag = task.Id
        };

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var colorBar = new Border
        {
            Width = 3,
            CornerRadius = new CornerRadius(2),
            Background = statusBrush,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetColumn(colorBar, 0);
        grid.Children.Add(colorBar);

        var textPanel = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock
        {
            Text = ResolveAgentName(task),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });

        if (stuck)
        {
            var warn = new TextBlock
            {
                Text = "⚠",
                FontSize = 12,
                Foreground = new SolidColorBrush(ParseColor(warnColor)),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(warn, 1);
            header.Children.Add(warn);
        }
        textPanel.Children.Add(header);

        textPanel.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(task.Title) ? task.Prompt : task.Title,
            FontSize = 11,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            MaxLines = 1
        });

        textPanel.Children.Add(new TextBlock
        {
            Text = ElapsedText(task),
            FontSize = 10,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });

        Grid.SetColumn(textPanel, 1);
        grid.Children.Add(textPanel);
        card.Child = grid;

        ToolTipService.SetToolTip(card, BuildToolTip(task));
        Canvas.SetLeft(card, x);
        Canvas.SetTop(card, y);
        GraphCanvas.Children.Add(card);
    }

    private ToolTip BuildToolTip(DockTask task)
    {
        var panel = new StackPanel { Spacing = 4, MaxWidth = 320 };
        panel.Children.Add(new TextBlock
        {
            Text = ResolveAgentName(task),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"{StatusText(task.Status)} · {ElapsedText(task)}",
            FontSize = 12,
            Foreground = new SolidColorBrush(StatusColor(task.Status))
        });
        panel.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(task.Title) ? task.Prompt : task.Title,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        if (!string.IsNullOrWhiteSpace(task.Error))
        {
            panel.Children.Add(new TextBlock
            {
                Text = "错误：" + task.Error,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(ParseColor("#EF4444"))
            });
        }
        if (!string.IsNullOrWhiteSpace(task.ParentTaskId))
        {
            panel.Children.Add(new TextBlock
            {
                Text = "父任务：" + task.ParentTaskId,
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
        }
        return new ToolTip { Content = panel };
    }

    private string ResolveAgentName(DockTask task)
    {
        var agentId = string.IsNullOrWhiteSpace(task.AssignedAgentId) ? task.LeaderAgentId : task.AssignedAgentId;
        if (string.IsNullOrWhiteSpace(agentId))
        {
            return "未指派";
        }
        return _agentNames.TryGetValue(agentId, out var displayName) ? displayName : agentId;
    }

    private static string ElapsedText(DockTask task)
    {
        var now = DateTimeOffset.UtcNow;
        var finished = task.Status is DockTaskStatus.Completed
            or DockTaskStatus.Failed
            or DockTaskStatus.Cancelled
            or DockTaskStatus.NoChanges
            or DockTaskStatus.InvalidCompletion;
        var start = task.StartedAt ?? task.CreatedAt;
        var end = finished ? task.CompletedAt ?? now : now;
        var span = end - start;
        if (span < TimeSpan.Zero)
        {
            span = TimeSpan.Zero;
        }

        var clock = $"{(int)span.TotalMinutes:00}:{span.Seconds:00}";
        return task.Status switch
        {
            DockTaskStatus.Queued => $"排队中 · {clock}",
            DockTaskStatus.Completed or DockTaskStatus.NoChanges or DockTaskStatus.Failed
                or DockTaskStatus.Cancelled or DockTaskStatus.InvalidCompletion => $"总耗时 {clock}",
            _ => $"已运行 {clock}"
        };
    }

    private static bool IsStuck(DockTask task) => task.Status is DockTaskStatus.WaitingForInput
        or DockTaskStatus.WaitingForApproval
        or DockTaskStatus.Failed;

    /// <summary>与 AgentViewModel.StatusColor 同一套配色语义。</summary>
    private static Color StatusColor(DockTaskStatus status) => status switch
    {
        DockTaskStatus.Running or DockTaskStatus.Merging => ColorHelper.FromArgb(255, 59, 130, 246),
        DockTaskStatus.Completed or DockTaskStatus.NoChanges => ColorHelper.FromArgb(255, 34, 197, 94),
        DockTaskStatus.WaitingForInput => ColorHelper.FromArgb(255, 245, 158, 11),
        DockTaskStatus.WaitingForApproval => ColorHelper.FromArgb(255, 239, 68, 68),
        DockTaskStatus.Failed or DockTaskStatus.InvalidCompletion => ColorHelper.FromArgb(255, 239, 68, 68),
        DockTaskStatus.Cancelled => ColorHelper.FromArgb(255, 107, 114, 128),
        _ => ColorHelper.FromArgb(255, 148, 163, 184)
    };

    private static string StatusText(DockTaskStatus status) => status switch
    {
        DockTaskStatus.Queued => "排队中",
        DockTaskStatus.Running => "运行中",
        DockTaskStatus.WaitingForInput => "等待回答",
        DockTaskStatus.WaitingForApproval => "等待审批",
        DockTaskStatus.Merging => "合并中",
        DockTaskStatus.Completed => "已完成",
        DockTaskStatus.Failed => "失败",
        DockTaskStatus.Cancelled => "已取消",
        DockTaskStatus.NoChanges => "无变更",
        DockTaskStatus.InvalidCompletion => "完成校验未通过",
        _ => "未知"
    };

    private static Color ParseColor(string hex)
    {
        var value = hex.TrimStart('#');
        if (value.Length == 6)
        {
            return ColorHelper.FromArgb(
                255,
                Convert.ToByte(value[..2], 16),
                Convert.ToByte(value[2..4], 16),
                Convert.ToByte(value[4..6], 16));
        }
        return ColorHelper.FromArgb(255, 148, 163, 184);
    }
}
