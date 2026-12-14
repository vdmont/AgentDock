namespace AgentDock.Core;

/// <summary>完成判定的结果（只表达"是否满足声明的完成语义"，不含内容判断）。</summary>
public enum CompletionOutcome
{
    /// <summary>总结为空 → InvalidCompletion。</summary>
    Invalid,

    /// <summary>满足声明，可以（或已经）标记为已完成。</summary>
    Completed,

    /// <summary>FileChanges 模式且没有文件变更、也未允许无变更 → NoChanges。</summary>
    NoChanges,

    /// <summary>LeaderConfirmed 模式：等待主 Agent 确认，暂不完成。</summary>
    AwaitLeaderConfirmation
}

/// <summary>
/// 完成判定的纯函数层：给定"模式 + 总结 + 是否有真实变更 + 是否允许无变更"，返回判定结果。
/// 抽出纯函数的目的是让判定逻辑不依赖 git 工作区即可测试，也便于以后加模式。
/// </summary>
public static class CompletionPolicy
{
    public static CompletionOutcome Evaluate(
        CompletionMode mode,
        string? summary,
        bool hasChanges,
        bool allowNoChanges)
    {
        // 三个模式共同的前置约束：必须给出非空总结。
        if (string.IsNullOrWhiteSpace(summary))
        {
            return CompletionOutcome.Invalid;
        }

        return mode switch
        {
            // 只要求非空总结，不要求文件变更（也不触发合并）。
            CompletionMode.SummaryOnly => CompletionOutcome.Completed,
            // 非空总结后进入等待主 Agent 确认。
            CompletionMode.LeaderConfirmed => CompletionOutcome.AwaitLeaderConfirmation,
            // 默认模式：保持原有行为（有变更或显式允许无变更 → 完成，否则 NoChanges）。
            _ => hasChanges || allowNoChanges ? CompletionOutcome.Completed : CompletionOutcome.NoChanges
        };
    }
}

/// <summary>MCP 参数里的 completionMode 字符串 → <see cref="CompletionMode"/>（大小写不敏感，缺省 FileChanges）。</summary>
public static class CompletionModeParser
{
    public static CompletionMode Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return CompletionMode.FileChanges;
        }

        var candidateText = value.Trim();
        foreach (var candidate in Enum.GetValues<CompletionMode>())
        {
            if (string.Equals(candidate.ToString(), candidateText, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException(
            $"未知的 completionMode：{value}。可选值：fileChanges、summaryOnly、leaderConfirmed。");
    }
}
