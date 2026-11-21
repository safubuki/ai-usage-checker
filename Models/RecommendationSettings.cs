using System;
using System.Collections.Generic;
using System.Linq;

namespace AIUsageChecker.Models;

/// <summary>
/// おすすめAI判定における優先度レベル
/// </summary>
public enum RecommendationPriority
{
    Low = 0,
    Medium = 1,
    High = 2
}

/// <summary>
/// おすすめAI判定の個別ターゲット識別子
/// </summary>
public enum RecommendationTargetKey
{
    AntigravityGemini = 0,
    AntigravityArgon = 1,
    AntigravityExternal = 2,
    Claude = 3,
    Grok = 4,
    GPT = 5,
    Copilot = 6
}

/// <summary>
/// 各ターゲットの有効/無効と優先度設定
/// </summary>
public class RecommendationTargetConfig
{
    public RecommendationTargetKey Key { get; set; }
    public bool IsEnabled { get; set; } = true;
    public RecommendationPriority Priority { get; set; } = RecommendationPriority.Medium;

    public RecommendationTargetConfig Clone() => new()
    {
        Key = Key,
        IsEnabled = IsEnabled,
        Priority = Priority
    };
}

/// <summary>
/// 最適AIおすすめ機能の設定（settings.json に永続化）
/// </summary>
public class RecommendationSettings
{
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// 5時間枠の温存ライン (%)。この残量以下になったら数ターン分の予備として残し、次のAIを優先する。
    /// </summary>
    public int FiveHourReservePercent { get; set; } = 15;

    /// <summary>
    /// 週次・月次枠の温存ライン (%)。5時間枠がないモデル（Grok / Argon / Copilot等）も含め、最終予備として残す目安。
    /// </summary>
    public int WeeklyReservePercent { get; set; } = 10;

    public List<RecommendationTargetConfig> Targets { get; set; } = CreateDefaultTargets();

    public static List<RecommendationTargetConfig> CreateDefaultTargets() =>
    [
        new() { Key = RecommendationTargetKey.AntigravityGemini, IsEnabled = true, Priority = RecommendationPriority.High },
        new() { Key = RecommendationTargetKey.AntigravityArgon, IsEnabled = true, Priority = RecommendationPriority.High },
        new() { Key = RecommendationTargetKey.AntigravityExternal, IsEnabled = true, Priority = RecommendationPriority.Medium },
        new() { Key = RecommendationTargetKey.Claude, IsEnabled = true, Priority = RecommendationPriority.High },
        new() { Key = RecommendationTargetKey.GPT, IsEnabled = true, Priority = RecommendationPriority.Medium },
        new() { Key = RecommendationTargetKey.Grok, IsEnabled = true, Priority = RecommendationPriority.Low },
        new() { Key = RecommendationTargetKey.Copilot, IsEnabled = false, Priority = RecommendationPriority.Low }
    ];

    /// <summary>
    /// 旧バージョンの設定ファイル読込時や項目不足時に、既定ターゲットを補完して正規化する。
    /// </summary>
    public void EnsureDefaults()
    {
        FiveHourReservePercent = Math.Clamp(FiveHourReservePercent, 0, 50);
        WeeklyReservePercent = Math.Clamp(WeeklyReservePercent, 0, 50);
        Targets ??= new List<RecommendationTargetConfig>();

        var defaults = CreateDefaultTargets();
        var existingByKey = Targets.GroupBy(t => t.Key).ToDictionary(g => g.Key, g => g.First());
        var normalized = new List<RecommendationTargetConfig>();
        foreach (var def in defaults)
        {
            if (existingByKey.TryGetValue(def.Key, out var existing))
            {
                normalized.Add(existing);
            }
            else
            {
                normalized.Add(def);
            }
        }
        Targets = normalized;
    }

    public RecommendationTargetConfig GetTargetConfig(RecommendationTargetKey key)
    {
        EnsureDefaults();
        return Targets.First(t => t.Key == key);
    }

    public static string GetDisplayName(RecommendationTargetKey key) => key switch
    {
        RecommendationTargetKey.AntigravityGemini => "Antigravity (Gemini)",
        RecommendationTargetKey.AntigravityArgon => "Antigravity (Argon)",
        RecommendationTargetKey.AntigravityExternal => "Antigravity (外部)",
        RecommendationTargetKey.Claude => "Claude",
        RecommendationTargetKey.Grok => "Grok",
        RecommendationTargetKey.GPT => "GPT/Codex",
        RecommendationTargetKey.Copilot => "Copilot",
        _ => key.ToString()
    };

    public static string GetWindowSummary(RecommendationTargetKey key) => key switch
    {
        RecommendationTargetKey.AntigravityGemini => "5h + 週次",
        RecommendationTargetKey.AntigravityArgon => "週次のみ",
        RecommendationTargetKey.AntigravityExternal => "5h + 週次",
        RecommendationTargetKey.Claude => "5h + 週次",
        RecommendationTargetKey.Grok => "週次のみ",
        RecommendationTargetKey.GPT => "5h + 週次",
        RecommendationTargetKey.Copilot => "月次",
        _ => ""
    };

    public static AiServiceType GetServiceType(RecommendationTargetKey key) => key switch
    {
        RecommendationTargetKey.AntigravityGemini or
        RecommendationTargetKey.AntigravityArgon or
        RecommendationTargetKey.AntigravityExternal => AiServiceType.Gemini,
        RecommendationTargetKey.Claude => AiServiceType.Claude,
        RecommendationTargetKey.Grok => AiServiceType.Grok,
        RecommendationTargetKey.GPT => AiServiceType.GPT,
        RecommendationTargetKey.Copilot => AiServiceType.Copilot,
        _ => AiServiceType.Settings
    };

    public static AntigravityCardMode? GetAntigravityMode(RecommendationTargetKey key) => key switch
    {
        RecommendationTargetKey.AntigravityGemini => AntigravityCardMode.Gemini,
        RecommendationTargetKey.AntigravityArgon => AntigravityCardMode.Argon,
        RecommendationTargetKey.AntigravityExternal => AntigravityCardMode.External,
        _ => null
    };
}

/// <summary>
/// 評価された1つのAI候補の順位・スコア・理由
/// </summary>
public sealed class RecommendationCandidate
{
    public RecommendationTargetKey TargetKey { get; init; }
    public AiServiceType ServiceType { get; init; }
    public AntigravityCardMode? AntigravityMode { get; init; }
    public string DisplayName { get; init; } = "";
    public string CardTitle { get; init; } = "";
    public string SubBadge { get; init; } = "";
    public string QuotaSummary { get; init; } = "";
    public string StatusNote { get; init; } = "";
    public int Rank { get; set; }
    public double Score { get; init; }
    public bool IsReserveZone { get; init; }
    public string ShortReason { get; init; } = "";
    public string DetailReason { get; init; } = "";
}

/// <summary>
/// 全AIの評価結果サマリー
/// </summary>
public sealed class RecommendationSummary
{
    public bool IsEnabled { get; init; }
    public IReadOnlyList<RecommendationCandidate> RankedCandidates { get; init; } = Array.Empty<RecommendationCandidate>();
    public RecommendationCandidate? TopCandidate => RankedCandidates.Count > 0 ? RankedCandidates[0] : null;
    public RecommendationCandidate? RunnerUpCandidate => RankedCandidates.Count > 1 ? RankedCandidates[1] : null;
    public string BannerHeadline { get; init; } = "";
    public string BannerReason { get; init; } = "";
    public string RunnerUpText { get; init; } = "";
    public string TopCardTitle { get; init; } = "";
    public string TopSubBadge { get; init; } = "";
    public string TopQuotaSummary { get; init; } = "";
    public string TopStatusNote { get; init; } = "";
    public string NextCandidatesText { get; init; } = "";
    public bool HasRecommendation => IsEnabled && TopCandidate != null;
}
