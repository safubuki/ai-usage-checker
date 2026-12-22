using System;
using System.Collections.Generic;
using System.Linq;

namespace AIUsageChecker.Models;

/// <summary>
/// おすすめAI判定における優先度レベル (5段階: 高 / やや高 / 中 / やや低 / 低)。
/// settings.json には数値で保存されるため、既存の Low=0 / Medium=1 / High=2 の値は変えずに、
/// 中間段階を末尾の値で追加している (数値の大小は優先度の高低を表さない)。
/// </summary>
public enum RecommendationPriority
{
    Low = 0,
    Medium = 1,
    High = 2,
    MediumHigh = 3,
    MediumLow = 4
}

/// <summary>
/// 優先度の効き方 (優先度とリセット日の近さのどちらを重く見るか)
/// </summary>
public enum RecommendationPriorityWeight
{
    /// <summary>強め: 使いたい(優先度の高い)AIから順に使い、使い過ぎ・温存ライン到達時だけ下位へ交代する</summary>
    Strong = 0,

    /// <summary>控えめ: リセット日の近さも同程度に重視し、各枠を余らせないよう満遍なく使う</summary>
    Mild = 1
}

/// <summary>
/// おすすめAI判定の個別ターゲット識別子。
/// settings.json には数値で保存されるため、既存キーの値は変えない（1 は廃止された旧枠の欠番）。
/// </summary>
public enum RecommendationTargetKey
{
    AntigravityGemini = 0,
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
    /// カードのペースメーターを表示するか。おすすめモードのON/OFFとは独立。
    /// </summary>
    public bool ShowSpeedMeter { get; set; } = true;

    /// <summary>
    /// AIが動き始めた時に残量を取得するか。ONの間は、各AIツールの設定に開始を知らせるフックを足しておく。
    /// ほかのツールの設定を変えるため、利用者が選ぶまで (null) はOFFとして扱う。
    /// </summary>
    public bool? RefreshOnWorkStart { get; set; }

    /// <summary>
    /// 優先度の効き方。既定 (および設定ファイルに項目がない旧設定) は「強め」。
    /// </summary>
    public RecommendationPriorityWeight PriorityWeight { get; set; } = RecommendationPriorityWeight.Strong;

    /// <summary>
    /// 5時間枠の温存ライン (%)。この残量以下になったら数ターン分の予備として残し、次のAIを優先する。
    /// </summary>
    public int FiveHourReservePercent { get; set; } = 15;

    /// <summary>
    /// 週次・月次枠の温存ライン (%)。5時間枠がないモデル（Grok / Copilot等）も含め、最終予備として残す目安。
    /// </summary>
    public int WeeklyReservePercent { get; set; } = 10;

    public List<RecommendationTargetConfig> Targets { get; set; } = CreateDefaultTargets();

    /// <summary>
    /// 初回起動時・「初期設定に戻す」時の既定値。利用者の好みに依存しないよう、すべて「有効・中」から始める。
    /// (未契約・未ログインのAIは有効でもおすすめ候補にならないため、全有効にしても実害はない)
    /// (保存済みの settings.json がある場合は EnsureDefaults で既存値が優先され、ここは不足分の補完にだけ使われる)
    /// </summary>
    public static List<RecommendationTargetConfig> CreateDefaultTargets() =>
    [
        new() { Key = RecommendationTargetKey.AntigravityGemini, IsEnabled = true, Priority = RecommendationPriority.Medium },
        new() { Key = RecommendationTargetKey.AntigravityExternal, IsEnabled = true, Priority = RecommendationPriority.Medium },
        new() { Key = RecommendationTargetKey.Claude, IsEnabled = true, Priority = RecommendationPriority.Medium },
        new() { Key = RecommendationTargetKey.GPT, IsEnabled = true, Priority = RecommendationPriority.Medium },
        new() { Key = RecommendationTargetKey.Grok, IsEnabled = true, Priority = RecommendationPriority.Medium },
        new() { Key = RecommendationTargetKey.Copilot, IsEnabled = true, Priority = RecommendationPriority.Medium }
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
        RecommendationTargetKey.AntigravityExternal => "Antigravity (外部)",
        RecommendationTargetKey.Claude => "Claude",
        RecommendationTargetKey.Grok => "Grok",
        RecommendationTargetKey.GPT => "GPT/Codex",
        RecommendationTargetKey.Copilot => "Copilot",
        _ => key.ToString()
    };

    /// <summary>取得前に表示する、標準的なプランの枠の種類</summary>
    public static string GetWindowSummary(RecommendationTargetKey key) => key switch
    {
        RecommendationTargetKey.AntigravityGemini => "5h + 週次",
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
    public IReadOnlyList<RecommendationQuota> Quotas { get; init; } = [];
    public string StatusNote { get; init; } = "";
    /// <summary>StatusNote から残り日数を除いた理由。日数は ResetNote に分けて示す</summary>
    public string StatusReason { get; init; } = "";
    public string ResetNote { get; init; } = "";
    public int Rank { get; set; }
    public double Score { get; init; }
    public bool IsReserveZone { get; init; }
    public bool StopsAtReserve { get; init; }

    /// <summary>最近の消費ペースで使える時間の目安。学習できていない場合は null</summary>
    public double? RunwayHours { get; init; }
    public string ShortReason { get; init; } = "";
    public string DetailReason { get; init; } = "";
}

/// <summary>おすすめパネルの残量バー1本分</summary>
public sealed record RecommendationQuota(string Label, double Percent)
{
    public string PercentText => $"{Percent:F0}%";
}

/// <summary>おすすめパネルの次点1行分</summary>
public sealed record RecommendationNextCandidate(int Rank, string Name, string QuotaText);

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

    /// <summary>1位を使い切るまでの時間と、その次に使うAIの案内。すぐには尽きない場合や学習前は空</summary>
    public string HandoffText { get; init; } = "";
    public string NextCandidatesText { get; init; } = "";
    public IReadOnlyList<RecommendationNextCandidate> NextCandidates { get; init; } = [];
    public bool HasRecommendation => IsEnabled && TopCandidate != null;
}
