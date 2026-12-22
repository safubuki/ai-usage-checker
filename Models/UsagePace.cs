namespace AIUsageChecker.Models;

/// <summary>
/// 残量の履歴1件。同じ値が続く間は1件にまとめ、最初と最後に確認した時刻だけを持つ。
/// </summary>
public sealed record UsageSample(
    DateTime FirstAt,
    DateTime LastAt,
    double? FiveHour,
    double? LongTerm,
    DateTime? FiveHourResetAt,
    DateTime? LongTermResetAt);

/// <summary>
/// 履歴から推定した、そのAIの消費のしかた。信頼度は 0 (履歴なし) ～ 1 で、おすすめ計算への効き方を決める。
/// </summary>
public sealed record UsagePaceProfile
{
    /// <summary>作業中に5時間枠が1時間あたり何%減るか</summary>
    public double? FiveHourPerHour { get; init; }
    public double FiveHourConfidence { get; init; }
    /// <summary>直近の数十分だけで見た今の速度。使っていなければ null</summary>
    public double? FiveHourCurrentPerHour { get; init; }

    /// <summary>作業中に週次・月次枠が1時間あたり何%減るか</summary>
    public double? LongTermPerHour { get; init; }
    public double LongTermConfidence { get; init; }
    public double? LongTermCurrentPerHour { get; init; }

    /// <summary>5時間枠を1%使うと週次枠が何%減るか (プラン固有の比率で、作業内容によらずほぼ一定)</summary>
    public double? LongTermPerFiveHour { get; init; }
    public double RatioConfidence { get; init; }

    /// <summary>休憩や使わない日も含めた、普段の1日あたりの週次・月次枠の消費 (%)</summary>
    public double? LongTermPerDay { get; init; }
    public double DailyConfidence { get; init; }
}
