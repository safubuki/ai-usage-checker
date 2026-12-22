using System;

namespace AIUsageChecker.Models;

/// <summary>
/// カードの計器盤に表示する内容。使っていない間は、停車中の車と同じく速度 0 とする。
/// </summary>
/// <param name="PerHour">針が示す今の速度。1時間あたり何%減るか</param>
/// <param name="RateText">針が示す速度の数字 (単位なし)</param>
/// <param name="WindowLabel">針がどの枠の速度か (5時間枠 / 週次枠 / 月次枠)</param>
/// <param name="TypicalPerHour">普段の使用中の速さ。記録が少なければ null</param>
/// <param name="Sub">左の副表示。週次・月次枠を1日平均で何%使っているか。長い枠は1時間あたりでは実感しにくいため</param>
/// <param name="Range">右の副表示。車の航続可能距離にあたる残り時間。普段の速さが分からない間は、回復までの時間などで代える</param>
public sealed record UsageSpeed(
    double PerHour,
    string RateText,
    string WindowLabel,
    double? TypicalPerHour,
    SpeedReadout Sub,
    SpeedReadout Range,
    string ToolTip)
{
    public bool IsInUse => PerHour > 0;
    public double GaugeValue => UsageGaugeScale.ToGauge(PerHour);
    public double? TypicalGaugeValue => TypicalPerHour.HasValue ? UsageGaugeScale.ToGauge(TypicalPerHour.Value) : null;
}

/// <summary>計器盤の左右に置く、見出し・値・単位の組</summary>
public sealed record SpeedReadout(string Label, string Value, string Unit = "")
{
    public static readonly SpeedReadout Empty = new("", "");
}

/// <summary>速度 (%/時) と、メーターの目盛り (0～100) の対応</summary>
public static class UsageGaugeScale
{
    /// <summary>100% を使い切るまで5時間。これより遅ければ「ゆるやか」</summary>
    public const double MediumPerHour = 20.0;
    /// <summary>100% を使い切るまで2時間。これ以上なら「速い」</summary>
    public const double FastPerHour = 50.0;

    /// <summary>ゆるやかな速度の違いも見えるよう低速側を広く取り、100%/時で振り切る (20%/時で約45、50%/時で約71)。</summary>
    public static double ToGauge(double perHour) => Math.Sqrt(Math.Clamp(perHour, 0.0, 100.0) / 100.0) * 100.0;
}
