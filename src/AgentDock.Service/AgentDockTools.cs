using System.ComponentModel;
using AgentDock.Core;
using ModelContextProtocol.Server;

namespace AgentDock.Service;

[McpServerToolType]
public sealed class AgentDockTools
{
    private readonly AgentHub _hub;
    private readonly AgentOrchestrator _orchestrator;
    private readonly AgentRegistry _registry;
    private readonly MailStore _mail;
    private readonly EventStore? _callLog;

    public AgentDockTools(AgentHub hub, AgentOrchestrator orchestrator, AgentRegistry registry, MailStore mail, EventStore? eventStore = null)
    {
        _hub = hub;
        _orchestrator = orchestrator;
        _registry = registry;
        _mail = mail;
        _callLog = eventStore;
    }

    [McpServerTool(Name = "agentdock_list_agents"), Description("列出 AgentDock 中所有已注册 Agent、在线状态和离线唤醒能力。")]
    public object[] ListAgents()
    {
        return _hub.Agents.ToArray();
    }

    [McpServerTool(Name = "agentdock_register"), Description("用通用自描述信息注册当前 Agent，并提供本机任务回调地址或离线启动规格。")]
    public async Task<object> RegisterAgentAsync(
        [Description("稳定的小写 Agent ID。")] string agentId,
        [Description("显示名称。")] string displayName,
        [Description("Agent 类型，例如 desktop、cli、ide-plugin。")] string kind,
        [Description("头像文字标识。")] string avatarGlyph,
        [Description("六位十六进制强调色。")] string accentHex,
        [Description("可选：Agent 图标地址（http/https/file 绝对地址，建议 256px 以上 PNG/ICO）。接入规则：必须上交宿主软件本身的图标——从安装目录的 exe 提取或官方资源获取，不要手绘或生成。")] string? iconUrl = null,
        [Description("本机 HTTP/HTTPS 回环任务回调地址；可与离线启动规格二选一。")] string? callbackUrl = null,
        [Description("是否可担任主 Agent。")] bool canLead = true,
        [Description("是否可编写代码。")] bool canCode = true,
        [Description("是否可审查代码。")] bool canReview = true,
        [Description("是否可调用工具。")] bool canUseTools = true,
        [Description("是否支持流式进展。")] bool supportsStreaming = true,
        [Description("是否支持审批。")] bool supportsApproval = true,
        [Description("心跳间隔秒数。")] int heartbeatSeconds = 30,
        [Description("任务执行超时秒数。")] int executionTimeoutSeconds = 1800,
        [Description("可选：离线一次性任务启动命令。")] string? launchCommand = null,
        [Description("可选：启动参数 JSON 数组。")] string? launchArgsJson = null,
        [Description("可选：启动工作目录。")] string? launchWorkingDirectory = null,
        [Description("启动协议模式，目前支持 stdin-json。")] string launchMode = "stdin-json",
        CancellationToken cancellationToken = default)
    {
        var agent = new AgentInfo(
            agentId,
            displayName,
            kind,
            avatarGlyph,
            accentHex,
            new AgentCapabilities(canLead, canCode, canReview, canUseTools, supportsStreaming, supportsApproval),
            string.IsNullOrWhiteSpace(iconUrl) ? null : iconUrl);
        var launch = string.IsNullOrWhiteSpace(launchCommand)
            ? null
            : new AgentLaunchSpec(
                launchCommand,
                string.IsNullOrWhiteSpace(launchArgsJson) ? Array.Empty<string>() : System.Text.Json.JsonSerializer.Deserialize<string[]>(launchArgsJson) ?? Array.Empty<string>(),
                launchWorkingDirectory,
                launchMode);
        var registered = await _registry.RegisterAsync(
            new AgentRegistrationRequest(agent, callbackUrl, heartbeatSeconds, executionTimeoutSeconds, launch),
            cancellationToken).ConfigureAwait(false);
        return registered;
    }

    [McpServerTool(Name = "agentdock_detach"), Description("将当前 Agent 标记为离线但保留挂载历史；不会删除注册记录。")]
    public async Task<object> DetachAsync(
        [Description("已注册的 Agent ID。")] string agentId,
        CancellationToken cancellationToken = default)
    {
        await _registry.DetachAsync(agentId, cancellationToken).ConfigureAwait(false);
        return new { ok = true };
    }

    [McpServerTool(Name = "agentdock_heartbeat"), Description("刷新当前 Agent 的心跳并保持在线。")]
    public async Task<object> HeartbeatAsync(
        [Description("已注册的 Agent ID。")] string agentId,
        CancellationToken cancellationToken = default)
    {
        await _registry.HeartbeatAsync(agentId, cancellationToken).ConfigureAwait(false);
        return new { ok = true };
    }

    [McpServerTool(Name = "agentdock_create_task"), Description("创建根任务并指定任意可用 Agent 为主 Agent。")]
    public async Task<object> CreateTaskAsync(
        [Description("主 Agent ID。")] string leaderAgentId,
        [Description("任务描述。")] string prompt,
        [Description("Git 仓库路径。")] string repositoryPath,
        [Description("可选标题。")] string? title = null,
        [Description("允许不产生文件变更的分析/审查任务。")] bool allowNoChanges = false,
        [Description("可选：完成判定模式（fileChanges / summaryOnly / leaderConfirmed），缺省 fileChanges。")] string? completionMode = null,
        [Description("可选：产出声明（自由 JSON 字符串，不解析不校验，仅用于 dashboard/回放）。")] string? outputsJson = null,
        [Description("可选：自检结果（自由文本，仅用于 dashboard/回放）。")] string? selfCheck = null,
        CancellationToken cancellationToken = default)
    {
        var task = await _orchestrator.SubmitTaskAsync(
            new SubmitTaskRequest(
                leaderAgentId,
                prompt,
                repositoryPath,
                title,
                allowNoChanges,
                CompletionModeParser.Parse(completionMode),
                outputsJson,
                selfCheck),
            cancellationToken).ConfigureAwait(false);
        return task;
    }

    [McpServerTool(Name = "agentdock_state"), Description("读取 Agent、状态、任务树和消息的完整快照。")]
    public object State()
    {
        return new
        {
            agents = _hub.Agents,
            states = _hub.States,
            tasks = _hub.Tasks,
            messages = _hub.Messages
        };
    }

    [McpServerTool(Name = "agentdock_delegate"), Description("把一个独立子任务派给另一个 Agent，并返回子任务 ID。")]
    public async Task<string> DelegateTaskAsync(
        [Description("发起委派的 Agent ID。")] string fromAgentId,
        [Description("当前父任务 ID。")] string parentTaskId,
        [Description("接收任务的 Agent ID。")] string toAgentId,
        [Description("要交给目标 Agent 的具体任务。")] string prompt,
        [Description("可选的任务标题。")] string? title = null,
        [Description("允许不产生文件变更的分析/审查任务。")] bool allowNoChanges = false,
        [Description("可选：完成判定模式（fileChanges / summaryOnly / leaderConfirmed），缺省 fileChanges。")] string? completionMode = null,
        [Description("可选：产出声明（自由 JSON 字符串，不解析不校验，仅用于 dashboard/回放）。")] string? outputsJson = null,
        [Description("可选：自检结果（自由文本，仅用于 dashboard/回放）。")] string? selfCheck = null,
        CancellationToken cancellationToken = default)
    {
        var task = await _orchestrator.DelegateTaskAsync(
            new DelegateTaskRequest(
                fromAgentId,
                toAgentId,
                prompt,
                parentTaskId,
                title,
                allowNoChanges,
                CompletionModeParser.Parse(completionMode),
                outputsJson,
                selfCheck),
            cancellationToken).ConfigureAwait(false);
        return task.Id;
    }

    [McpServerTool(Name = "agentdock_wait_task"), Description("等待指定任务完成，并返回任务状态和结果。")]
    public async Task<object?> WaitTaskAsync(
        [Description("要等待的任务 ID。")] string taskId,
        [Description("最长等待秒数，默认 120 秒。")] int timeoutSeconds = 120,
        CancellationToken cancellationToken = default)
    {
        var timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 600));
        var task = await _orchestrator.WaitForTaskAsync(taskId, timeout, cancellationToken).ConfigureAwait(false);
        return task is null ? null : new
        {
            task.Id,
            task.Status,
            task.Result,
            task.Error,
            task.RawOutput,
            task.MergeSummary,
            task.AssignedAgentId,
            task.WorkspacePath,
            task.BranchName
        };
    }

    [McpServerTool(Name = "agentdock_report_progress"), Description("向用户汇报当前工作进展。")]
    public void ReportProgress(
        [Description("当前 Agent ID。")] string agentId,
        [Description("当前任务 ID。")] string taskId,
        [Description("进展说明。")] string text)
    {
        _orchestrator.ReportProgress(agentId, taskId, text);
    }

    [McpServerTool(Name = "agentdock_complete_task"), Description("提交非空最终总结；调度中枢按任务的 completionMode 校验后才完成任务。可附带产出声明与自检结果（仅用于 dashboard/回放，不做内容判断）。")]
    public object CompleteTask(
        [Description("当前 Agent ID。")] string agentId,
        [Description("当前任务 ID。")] string taskId,
        [Description("最终结果总结。")] string summary,
        [Description("可选：产出声明（自由 JSON 字符串，不解析不校验，仅用于 dashboard/回放）。")] string? outputsJson = null,
        [Description("可选：自检结果（自由文本，仅用于 dashboard/回放）。")] string? selfCheck = null)
    {
        var task = _orchestrator.ReportCompletion(agentId, taskId, summary, outputsJson, selfCheck);
        return new { task.Id, task.Status, task.Result, task.CompletionMode, task.OutputsJson, task.SelfCheck };
    }

    [McpServerTool(Name = "agentdock_confirm_completion"), Description("主 Agent（或用户）确认等待审批的任务完成：leaderConfirmed 模式的任务只有在确认后才置为 Completed。")]
    public async Task<object> ConfirmCompletionAsync(
        [Description("确认方 Agent ID（主 Agent 或 user）。")] string confirmerAgentId,
        [Description("要确认完成的任务 ID。")] string taskId,
        [Description("可选：确认备注。")] string? note = null,
        CancellationToken cancellationToken = default)
    {
        var task = await _orchestrator.ConfirmCompletionAsync(confirmerAgentId, taskId, note, cancellationToken)
            .ConfigureAwait(false);
        return new { task.Id, task.Status, task.Result, task.MergeSummary, task.Error };
    }

    [McpServerTool(Name = "agentdock_fail_task"), Description("明确报告当前任务失败并给出原因。")]
    public object FailTask(
        [Description("当前 Agent ID。")] string agentId,
        [Description("当前任务 ID。")] string taskId,
        [Description("失败原因。")] string error)
    {
        var task = _orchestrator.ReportFailure(agentId, taskId, error);
        return new { task.Id, task.Status, task.Error };
    }

    [McpServerTool(Name = "agentdock_request_input"), Description("当任务需要用户补充信息或决策时调用。")]
    public void RequestInput(
        [Description("当前 Agent ID。")] string agentId,
        [Description("当前任务 ID。")] string taskId,
        [Description("需要用户回答的问题。")] string question)
    {
        _orchestrator.RequestInput(agentId, taskId, question);
    }

    [McpServerTool(Name = "agentdock_mail_send"), Description("给另一个 Agent（或给自己）投递一封持久邮件：存进塔台的 git 邮箱（每收件人一个分支，提交级审计），离线的收件人醒来后可读取。收件人在线时会收到 mail.received 推送。")]
    public async Task<object> MailSendAsync(
        [Description("发件方 Agent ID（必须已注册）。")] string fromAgentId,
        [Description("收件方 Agent ID（必须已注册）。")] string toAgentId,
        [Description("主题（不能为空）。")] string subject,
        [Description("正文。")] string body,
        [Description("可选：要回复的邮件 Id（形成回复链）。")] string? inReplyTo = null,
        CancellationToken cancellationToken = default)
    {
        var message = await _mail.SendAsync(fromAgentId, toAgentId, subject, body, inReplyTo, cancellationToken)
            .ConfigureAwait(false);
        return new { message.Id, message.CommitSha, message.From, message.To, message.Subject };
    }

    [McpServerTool(Name = "agentdock_mail_list"), Description("读取自己的邮箱：默认返回未读邮件（按时间正序），includeAcked=true 返回全部（含已确认，带 Acked 标记）。")]
    public async Task<object> MailListAsync(
        [Description("Agent ID（邮箱属主）。")] string agentId,
        [Description("true = 返回全部邮件并标记已读状态。")] bool includeAcked = false,
        CancellationToken cancellationToken = default)
    {
        var messages = await _mail.ListAsync(agentId, includeAcked, cancellationToken).ConfigureAwait(false);
        return new { agentId, count = messages.Count, messages };
    }

    [McpServerTool(Name = "agentdock_mail_ack"), Description("确认已读：把邮箱游标推进到指定提交（缺省推到最新），之后 mail_list 默认不再返回这些邮件。")]
    public async Task<object> MailAckAsync(
        [Description("Agent ID（邮箱属主）。")] string agentId,
        [Description("可选：确认到哪一个提交（缺省最新）。")] string? upToCommit = null,
        CancellationToken cancellationToken = default)
    {
        var (cursor, remaining) = await _mail.AckAsync(agentId, upToCommit, cancellationToken).ConfigureAwait(false);
        return new { agentId, cursor, remaining };
    }

    [McpServerTool(Name = "agentdock_mail_wait"), Description("阻塞等待自己的邮箱收到新邮件（长轮询）：有新邮件立即返回未读列表，没有则最多等 timeoutSeconds 秒。空闲会话用它替代反复空轮询，省 token。")]
    public async Task<object> MailWaitAsync(
        [Description("Agent ID（邮箱属主）。")] string agentId,
        [Description("最长等待秒数（1–55）。")] int timeoutSeconds = 20,
        CancellationToken cancellationToken = default)
    {
        var timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 55));
        var messages = await _mail.WaitForMailAsync(agentId, timeout, cancellationToken).ConfigureAwait(false);
        return new { agentId, count = messages.Count, messages };
    }

    [McpServerTool(Name = "agentdock_tasks_wait"), Description("阻塞等待派发给自己的新任务（长轮询）：塔台一派任务立即返回，没有则最多等 timeoutSeconds 秒。")]
    public async Task<object> TasksWaitAsync(
        [Description("Agent ID。")] string agentId,
        [Description("最长等待秒数（1–55）。")] int timeoutSeconds = 20,
        CancellationToken cancellationToken = default)
    {
        var timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 55));
        await _hub.WaitForEventAsync("task.created",
            payload => payload is DockTask t && string.Equals(t.AssignedAgentId, agentId, StringComparison.OrdinalIgnoreCase),
            timeout, cancellationToken).ConfigureAwait(false);
        var pending = _hub.Tasks
            .Where(t => string.Equals(t.AssignedAgentId, agentId, StringComparison.OrdinalIgnoreCase)
                && t.Status is DockTaskStatus.Queued or DockTaskStatus.Running
                    or DockTaskStatus.WaitingForInput or DockTaskStatus.WaitingForApproval)
            .ToArray();
        return new { agentId, count = pending.Length, tasks = pending };
    }

    [McpServerTool(Name = "agentdock_call_log"), Description("查询调用链回放记录：谁发起、谁接收、入参/结果摘要、耗时（时间倒序）。")]
    public async Task<object> CallLogAsync(
        [Description("可选：按 kind 过滤（task.submit / task.delegate / task.complete / task.fail / mail.send）。")] string? kind = null,
        [Description("可选：按 Agent 过滤（发起或接收任一匹配）。")] string? agentId = null,
        [Description("返回条数上限（1–200）。")] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        if (_callLog is null)
        {
            return new { count = 0, entries = Array.Empty<object>() };
        }
        var entries = await _callLog.QueryCallLogAsync(kind, agentId, Math.Clamp(limit, 1, 200), cancellationToken).ConfigureAwait(false);
        return new { count = entries.Count, entries };
    }

    [McpServerTool(Name = "agentdock_send_message"), Description("向另一个 Agent 或用户发送消息。")]
    public object SendMessage(
        [Description("发送方 Agent ID，可以是 user。")] string fromAgentId,
        [Description("接收方 Agent ID，可以是 user。")] string toAgentId,
        [Description("消息内容。")] string content,
        [Description("关联任务 ID。")] string? taskId = null)
    {
        var message = _hub.SendMessage(fromAgentId, toAgentId, AgentMessageKind.Progress, content, taskId);
        return new { message.Id, message.FromAgentId, message.ToAgentId, message.Content };
    }
}
