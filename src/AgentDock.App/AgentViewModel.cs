using System.ComponentModel;
using AgentDock.Core;

namespace AgentDock_App;

public sealed class AgentViewModel : INotifyPropertyChanged
{
    private AgentInfo _info;
    private AgentState _state;

    public AgentViewModel(AgentInfo info, AgentState state)
    {
        _info = info;
        _state = state;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public AgentInfo Info => _info;
    public AgentState State => _state;
    public bool IsAvailable => _info.IsAvailable;

    public string StatusText => _state.Status switch
    {
        AgentStatus.Offline => _info.CanLaunchOffline ? "离线 · 可唤醒" : "离线",
        AgentStatus.Idle => "空闲",
        AgentStatus.Working => "工作中",
        AgentStatus.WaitingForInput => "等待回答",
        AgentStatus.AwaitingApproval => "等待审批",
        AgentStatus.Completed => "已完成",
        AgentStatus.Error => "出错",
        _ => "未知"
    };

    public string StatusColor => _state.Status switch
    {
        AgentStatus.Working => "#3B82F6",
        AgentStatus.Completed => "#22C55E",
        AgentStatus.WaitingForInput => "#F59E0B",
        AgentStatus.AwaitingApproval => "#EF4444",
        AgentStatus.Error => "#EF4444",
        AgentStatus.Offline => "#6B7280",
        _ => "#94A3B8"
    };

    public void UpdateInfo(AgentInfo info)
    {
        _info = info;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Info)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsAvailable)));
    }

    public void UpdateState(AgentState state)
    {
        _state = state;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(State)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusColor)));
    }
}
