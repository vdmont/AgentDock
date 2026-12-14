namespace AgentDock.Core;

public sealed record AgentLaunchSpec(
    string Command,
    string[] Args,
    string? WorkingDirectory = null,
    string Mode = "stdin-json");

public sealed record AgentRegistrationRequest(
    AgentInfo Agent,
    string? CallbackUrl,
    int HeartbeatSeconds = 30,
    int ExecutionTimeoutSeconds = 1800,
    AgentLaunchSpec? Launch = null);

public sealed record AgentRegistration(
    AgentInfo Agent,
    string? CallbackUrl,
    int HeartbeatSeconds,
    int ExecutionTimeoutSeconds,
    DateTimeOffset LastHeartbeat,
    bool IsAvailable,
    AgentLaunchSpec? Launch = null,
    DateTimeOffset? LastMountAt = null);

public sealed record RemoteTaskPayload(
    string TaskId,
    string AgentId,
    string Prompt,
    string RepositoryPath,
    string WorkspacePath,
    string BranchName,
    AgentRole Role,
    string LeaderAgentId,
    string? ParentTaskId,
    Uri McpEndpoint,
    string ServiceBaseUrl,
    string ProgressUrl,
    string CompleteUrl,
    string FailureUrl,
    bool AllowNoChanges,
    string? CorrelationId = null);

public sealed record TaskProgressRequest(string AgentId, string Text);

public sealed record TaskCompletionRequest(
    string AgentId,
    string Summary,
    string? OutputsJson = null,
    string? SelfCheck = null);

public sealed record TaskFailureRequest(string AgentId, string Error);

public static class AgentRegistrationPolicy
{
    public static void Validate(AgentRegistrationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Agent);

        var agent = request.Agent;
        if (!System.Text.RegularExpressions.Regex.IsMatch(agent.Id ?? string.Empty, "^[a-z0-9][a-z0-9._-]{1,63}$"))
        {
            throw new InvalidOperationException("Agent ID 只能包含小写字母、数字、点、下划线和连字符，长度须为 2–64。");
        }
        if (string.IsNullOrWhiteSpace(agent.DisplayName) || agent.DisplayName.Length > 80)
        {
            throw new InvalidOperationException("Agent 显示名称不能为空且不能超过 80 个字符。");
        }
        if (string.IsNullOrWhiteSpace(agent.Kind) || agent.Kind.Length > 80)
        {
            throw new InvalidOperationException("Agent 类型不能为空且不能超过 80 个字符。");
        }
        if (string.IsNullOrWhiteSpace(agent.AvatarGlyph) || agent.AvatarGlyph.Length > 8)
        {
            throw new InvalidOperationException("Agent 头像标识不能为空且不能超过 8 个字符。");
        }
        if (!System.Text.RegularExpressions.Regex.IsMatch(agent.AccentHex ?? string.Empty, "^#?[0-9a-fA-F]{6}$"))
        {
            throw new InvalidOperationException("Agent 强调色必须是六位十六进制颜色值。");
        }
        if (agent.IconUrl is not null
            && (!Uri.TryCreate(agent.IconUrl, UriKind.Absolute, out var iconUri)
                || (iconUri.Scheme != Uri.UriSchemeHttp && iconUri.Scheme != Uri.UriSchemeHttps && iconUri.Scheme != Uri.UriSchemeFile)))
        {
            throw new InvalidOperationException("Agent 图标必须是 http(s) 或 file 绝对地址。");
        }
        if (string.IsNullOrWhiteSpace(request.CallbackUrl) && request.Launch is null)
        {
            throw new InvalidOperationException("注册时必须提供任务回调地址或离线启动规格。");
        }
        if (!string.IsNullOrWhiteSpace(request.CallbackUrl)
            && (!Uri.TryCreate(request.CallbackUrl, UriKind.Absolute, out var callback)
                || (callback.Scheme != Uri.UriSchemeHttp && callback.Scheme != Uri.UriSchemeHttps)
                || !callback.IsLoopback
                || callback.UserInfo.Length != 0))
        {
            throw new InvalidOperationException("任务回调地址必须是本机 HTTP/HTTPS 回环地址。");
        }
        if (request.Launch is not null)
        {
            if (string.IsNullOrWhiteSpace(request.Launch.Command))
            {
                throw new InvalidOperationException("离线启动规格的命令不能为空。");
            }
            if (request.Launch.Args is null || request.Launch.Args.Length > 128
                || request.Launch.Args.Any(string.IsNullOrWhiteSpace)
                || request.Launch.Args.Sum(x => x.Length) > 16384)
            {
                throw new InvalidOperationException("离线启动规格的参数无效或过长。");
            }
            if (!string.Equals(request.Launch.Mode, "stdin-json", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("离线启动规格目前只支持 stdin-json 模式。");
            }
        }
        if (request.HeartbeatSeconds is < 5 or > 300)
        {
            throw new InvalidOperationException("心跳间隔必须在 5–300 秒之间。");
        }
        if (request.ExecutionTimeoutSeconds is < 30 or > 86400)
        {
            throw new InvalidOperationException("执行超时必须在 30–86400 秒之间。");
        }
    }
}
