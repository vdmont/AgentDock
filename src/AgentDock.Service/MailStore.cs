using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentDock.Core;

namespace AgentDock.Service;

/// <summary>一封 Agent 邮件。CommitSha 是它在 git 邮箱里的提交号。</summary>
public sealed record MailMessage(
    string Id,
    string CommitSha,
    string From,
    string To,
    string Subject,
    string Body,
    string? InReplyTo,
    DateTimeOffset CreatedAt,
    bool Acked);

/// <summary>邮箱信封：写入 git blob 的 JSON 载荷。</summary>
public sealed record MailEnvelope(
    string Id,
    string From,
    string To,
    string Subject,
    string Body,
    string? InReplyTo,
    DateTimeOffset CreatedAt);

/// <summary>
/// 基于"裸 git 仓库 + 每收件人一个分支"的持久 Agent 邮箱。
///
/// 布局（全部用 git plumbing 操作，无工作区）：
///   refs/heads/mail/&lt;agentId&gt;        收件箱分支：每封邮件一个 commit，
///                                       文件路径 messages/&lt;mailId&gt;.json（追加式）
///   refs/heads/mail-cursor/&lt;agentId&gt;  已读游标：指向最后确认的 commit
///
/// 服务进程是唯一写者（内部串行锁），彻底规避多写者 push 竞争；
/// 换来 git 的全部好处：提交级审计、天然持久、可离线、可整仓打包迁移。
/// </summary>
public sealed class MailStore
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly System.Text.RegularExpressions.Regex AgentIdPattern =
        new("^[a-z0-9][a-z0-9._-]{1,63}$", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _repoPath;
    private readonly string _tempDir;
    private readonly AgentHub _hub;
    private readonly ILogger<MailStore> _logger;
    private readonly EventStore? _callLog;

    public MailStore(IConfiguration configuration, AgentHub hub, ILogger<MailStore> logger, EventStore? eventStore = null)
    {
        var dataPath = configuration["AgentDock:DataPath"]
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDock", "agentdock.db");
        var dataDir = Path.GetDirectoryName(dataPath)
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDock");
        _repoPath = configuration["AgentDock:MailRepoPath"]
            ?? Path.Combine(dataDir, "mailbox.git");
        // 临时 index 文件放在服务自己的数据目录，而不是 Path.GetTempPath()：
        // 服务可能运行在受限环境（沙箱/服务账户）里，系统 TEMP 未必可写，
        // 一旦 git 无法创建 .idx.lock，邮件投递就会直接失败。
        _tempDir = Path.Combine(dataDir, "tmp");
        Directory.CreateDirectory(_tempDir);
        _hub = hub;
        _logger = logger;
        _callLog = eventStore;
    }

    private static string? Digest(string? text) =>
        string.IsNullOrEmpty(text) ? null : text.Length <= 160 ? text : text[..160] + "…";

    public string RepoPath => _repoPath;

    /// <summary>发信：写一个 commit 到收件人邮箱分支，并广播 mail.received 事件。</summary>
    public async Task<MailMessage> SendAsync(
        string fromAgentId, string toAgentId, string subject, string body, string? inReplyTo = null,
        CancellationToken cancellationToken = default)
    {
        fromAgentId = NormalizeAgentId(fromAgentId);
        toAgentId = NormalizeAgentId(toAgentId);
        if (!AgentIdPattern.IsMatch(fromAgentId)) throw new InvalidOperationException("发件人 Agent ID 非法。");
        if (!AgentIdPattern.IsMatch(toAgentId)) throw new InvalidOperationException("收件人 Agent ID 非法。");
        subject = (subject ?? string.Empty).Trim();
        if (subject.Length == 0) throw new InvalidOperationException("邮件主题不能为空。");
        body = body ?? string.Empty;

        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureRepoAsync(cancellationToken).ConfigureAwait(false);

            var mailId = Guid.NewGuid().ToString("N");
            var createdAt = DateTimeOffset.UtcNow;
            var envelope = new MailEnvelope(mailId, fromAgentId, toAgentId, subject, body, inReplyTo, createdAt);
            var blob = await GitAsync(
                ["hash-object", "-w", "-t", "blob", "--stdin"],
                stdin: JsonSerializer.Serialize(envelope, JsonOptions),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var branch = $"refs/heads/mail/{toAgentId}";
            var baseCommit = await ResolveRefAsync(branch).ConfigureAwait(false);
            var baseTree = baseCommit is null
                ? await GitAsync(["mktree"], stdin: string.Empty, cancellationToken: cancellationToken).ConfigureAwait(false)
                : await GitAsync(["rev-parse", $"{baseCommit}^{{tree}}"], cancellationToken: cancellationToken).ConfigureAwait(false);

            var indexPath = Path.Combine(_tempDir, $"mail-index-{Guid.NewGuid():N}.idx");
            try
            {
                await GitAsync(["read-tree", baseTree],
                    env: [("GIT_INDEX_FILE", indexPath)], cancellationToken: cancellationToken).ConfigureAwait(false);
                await GitAsync(["update-index", "--add", "--cacheinfo", $"100644,{blob},messages/{mailId}.json"],
                    env: [("GIT_INDEX_FILE", indexPath)], cancellationToken: cancellationToken).ConfigureAwait(false);
                var tree = await GitAsync(["write-tree"],
                    env: [("GIT_INDEX_FILE", indexPath)], cancellationToken: cancellationToken).ConfigureAwait(false);

                var commitArgs = new List<string> { "commit-tree", tree, "-m", $"mail {mailId} from {fromAgentId}: {subject}" };
                if (baseCommit is not null) commitArgs.InsertRange(2, new[] { "-p", baseCommit });
                var env = new[]
                {
                    ("GIT_AUTHOR_NAME", fromAgentId),
                    ("GIT_AUTHOR_EMAIL", $"{fromAgentId}@agents.agentdock.local"),
                    ("GIT_COMMITTER_NAME", "AgentDock.Service"),
                    ("GIT_COMMITTER_EMAIL", "service@agentdock.local"),
                };
                var commit = await GitAsync(commitArgs.ToArray(),
                    env: env, cancellationToken: cancellationToken).ConfigureAwait(false);

                await GitAsync(["update-ref", branch, commit], cancellationToken: cancellationToken).ConfigureAwait(false);
                var message = new MailMessage(mailId, commit, fromAgentId, toAgentId, subject, body, inReplyTo, createdAt, Acked: false);
                _hub.Publish(new AgentDock.Core.HubEvent("mail.received",
                    new AgentDock.Core.MailReceived(mailId, fromAgentId, toAgentId, subject, commit)));
                _hub.SendMessage(fromAgentId, toAgentId, AgentDock.Core.AgentMessageKind.System,
                    $"[mail] {subject}", null);
                if (_callLog is not null)
                {
                    try
                    {
                        await _callLog.AppendCallLogAsync(
                            new AgentDock.Core.CallLogEntry(
                                Guid.NewGuid().ToString("N"), createdAt, "mail.send",
                                fromAgentId, toAgentId, mailId, Digest(subject), Digest(body), null),
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception logEx)
                    {
                        _logger.LogWarning(logEx, "写入调用链记录失败。");
                    }
                }
                _logger.LogInformation("邮件 {MailId} 已投递给 {To}（commit {Commit}）。", mailId, toAgentId, commit);
                return message;
            }
            finally
            {
                try { File.Delete(indexPath); } catch { }
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>列出某 Agent 的邮件。默认只给未读（游标之后的），includeAcked=true 给全部。</summary>
    public async Task<IReadOnlyList<MailMessage>> ListAsync(
        string agentId, bool includeAcked = false, CancellationToken cancellationToken = default)
    {
        agentId = NormalizeAgentId(agentId);
        var head = await ResolveRefAsync($"refs/heads/mail/{agentId}").ConfigureAwait(false);
        if (head is null) return Array.Empty<MailMessage>();
        var cursor = await ResolveRefAsync($"refs/heads/mail-cursor/{agentId}").ConfigureAwait(false);

        var revArgs = new List<string> { "rev-list", head };
        if (!includeAcked && cursor is not null) revArgs.Add($"^{cursor}");
        var shas = (await GitAsync(revArgs.ToArray(), cancellationToken: cancellationToken).ConfigureAwait(false))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Reverse() // rev-list 新到旧；这里转成时间正序
            .ToArray();

        var ackedShas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (includeAcked && cursor is not null)
        {
            var acked = (await GitAsync(["rev-list", cursor], cancellationToken: cancellationToken).ConfigureAwait(false))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var sha in acked) ackedShas.Add(sha);
        }

        var result = new List<MailMessage>();
        foreach (var sha in shas)
        {
            var message = await ReadMailCommitAsync(sha, cancellationToken).ConfigureAwait(false);
            if (message is null) continue;
            result.Add(message with { Acked = ackedShas.Contains(sha) });
        }
        return result;
    }

    /// <summary>
    /// 阻塞唤醒：等待该 Agent 收到新邮件（最长 timeout）。
    /// 先注册等待者、再查未读，避免丢唤醒窗口；已有时立即返回。
    /// </summary>
    public async Task<IReadOnlyList<MailMessage>> WaitForMailAsync(
        string agentId, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        agentId = NormalizeAgentId(agentId);
        var waitTask = _hub.WaitForEventAsync(
            "mail.received",
            payload => payload is AgentDock.Core.MailReceived m
                && string.Equals(m.To, agentId, StringComparison.OrdinalIgnoreCase),
            timeout,
            cancellationToken);

        var unread = await ListAsync(agentId, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (unread.Count > 0)
        {
            return unread;
        }

        await waitTask.ConfigureAwait(false);
        return await ListAsync(agentId, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>确认已读：把游标推进到指定 commit（缺省推到当前邮箱头）。</summary>
    public async Task<(string Cursor, int Remaining)> AckAsync(
        string agentId, string? upToCommit = null, CancellationToken cancellationToken = default)
    {
        agentId = NormalizeAgentId(agentId);
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var head = await ResolveRefAsync($"refs/heads/mail/{agentId}").ConfigureAwait(false);
            if (head is null) return (string.Empty, 0);
            var target = upToCommit ?? head;
            var exitCode = await GitExitAsync(
                ["merge-base", "--is-ancestor", target, head],
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (exitCode != 0)
            {
                throw new InvalidOperationException("upTo 不是该邮箱的祖先提交。");
            }
            await GitAsync(["update-ref", $"refs/heads/mail-cursor/{agentId}", target],
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var remaining = await ListAsync(agentId, cancellationToken: cancellationToken).ConfigureAwait(false);
            return (target, remaining.Count);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>整仓导出路径（迁移/审计用）：直接打包 RepoPath 即可。</summary>
    public bool RepoExists() => Directory.Exists(Path.Combine(_repoPath, "objects"));

    private async Task EnsureRepoAsync(CancellationToken cancellationToken)
    {
        if (Directory.Exists(Path.Combine(_repoPath, "objects"))) return;
        Directory.CreateDirectory(_repoPath);
        await GitAsync(["init", "--bare", "--quiet"], cancellationToken: cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("邮件仓库已初始化：{RepoPath}", _repoPath);
    }

    private async Task<string?> ResolveRefAsync(string refName)
    {
        var output = await GitAsync(["rev-parse", "--verify", "-q", refName],
            allowFail: true).ConfigureAwait(false);
        return output.Length > 0 ? output : null;
    }

    private async Task<MailMessage?> ReadMailCommitAsync(string commit, CancellationToken cancellationToken)
    {
        try
        {
            var meta = await GitAsync(
                ["show", "-s", $"--format=%H%x1f%an%x1f%cI%x1f%s", commit],
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var parts = meta.Split('\x1f');
            if (parts.Length < 4) return null;
            var file = (await GitAsync(["diff-tree", "--no-commit-id", "--name-only", "-r", "--root", commit],
                cancellationToken: cancellationToken).ConfigureAwait(false))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            if (string.IsNullOrEmpty(file)) return null;
            var json = await GitAsync(["show", $"{commit}:{file}"], cancellationToken: cancellationToken).ConfigureAwait(false);
            var envelope = JsonSerializer.Deserialize<MailEnvelope>(json, JsonOptions);
            if (envelope is null) return null;
            return new MailMessage(envelope.Id, parts[0], envelope.From, envelope.To,
                envelope.Subject, envelope.Body, envelope.InReplyTo, envelope.CreatedAt, Acked: false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取邮件提交 {Commit} 失败。", commit);
            return null;
        }
    }

    private static string NormalizeAgentId(string agentId) => (agentId ?? string.Empty).Trim().ToLowerInvariant();

    private async Task<string> GitAsync(
        string[] args,
        string? stdin = null,
        (string Key, string Value)[]? env = null,
        bool allowFail = false,
        CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo("git")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin is not null,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--git-dir");
        psi.ArgumentList.Add(_repoPath);
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        if (env is not null)
        {
            foreach (var (key, value) in env) psi.EnvironmentVariables[key] = value;
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("git 不可用：请确认本机已安装 git。");
        if (stdin is not null)
        {
            await process.StandardInput.WriteAsync(stdin).ConfigureAwait(false);
            await process.StandardInput.FlushAsync().ConfigureAwait(false);
            process.StandardInput.Close();
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0 && !allowFail)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} 失败（exit {process.ExitCode}）：{stderr.Trim()}");
        }
        return stdout.Trim();
    }

    private async Task<int> GitExitAsync(string[] args, CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo("git")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--git-dir");
        psi.ArgumentList.Add(_repoPath);
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("git 不可用：请确认本机已安装 git。");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        await stdoutTask.ConfigureAwait(false);
        await stderrTask.ConfigureAwait(false);
        return process.ExitCode;
    }
}
