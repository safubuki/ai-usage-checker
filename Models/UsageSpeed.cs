using System;

namespace AIUsageChecker.Models;

/// <summary>
/// カードの計器盤に表示する内容。針は、今回の枠が始まってからの平均ペース (使った量 ÷ 経過時間) を示す。
/// 瞬間の速さではないため、使わずにいると時間とともに少しずつ下がる。
/// </summary>
/// <param name="PaceRatio">針が示すペース。リセットまでにちょうど使い切るペースを 1 とした倍率</param>
/// <param name="RateText">針が示すペースの数字 (単位なし)</param>
/// <param name="RateUnit">数字の単位。5時間枠は %/h、週次・月次枠は1時間あたりでは小さすぎるため %/日</param>
/// <param name="WindowLabel">針がどの枠のペースか (5時間枠 / 週次枠 / 月次枠)</param>
/// <param name="Sub">左の副表示。週次枠を1日平均で何%使っているか。針が週次・月次枠のAIでは、使い切るための1日の目安</param>
/// <param name="Range">右の副表示。週次枠がリセット前になくなるか、なくなるなら何日後か。枠が1つだけのAIでは、同じペースで使える残り時間。使い切った後だけ、回復までの時間</param>
public sealed record UsageSpeed(
    double PaceRatio,
    string RateText,
    string RateUnit,
    string WindowLabel,
    SpeedReadout Sub,
    SpeedReadout Range,
    string ToolTip)
{
    public bool HasUsage => PaceRatio > 0;
    public double GaugeValue => UsageGaugeScale.ToGauge(PaceRatio);
}

/// <summary>計器盤の左右に置く、見出し・値・単位の組。Level が目安を超える時だけ、値に色を付ける</summary>
public sealed record SpeedReadout(string Label, string Value, string Unit = "", PaceLevel Level = PaceLevel.Comfortable)
{
    public static readonly SpeedReadout Empty = new("", "");
}

/// <summary>ペースの3段階。針はメーターの緑・黄・赤と同じ境目、左右の週次枠は残り期間のどこまで持つかで分ける</summary>
public enum PaceLevel
{
    /// <summary>目安以下。リセット前に使い切らない</summary>
    Comfortable,
    /// <summary>目安を超え、リセット前に使い切る</summary>
    Fast,
    /// <summary>針では目安の2倍以上 (枠の半分以下の時間で使い切る)。左右の週次枠では、リセットまでの残り期間の半分以下しか持たない</summary>
    Excessive
}

/// <summary>
/// ペースの倍率と、メーターの目盛り (0～100) の対応。
/// 倍率で表すため、5時間枠・週次枠・月次枠のどれでも目安の位置が同じになる。
/// </summary>
public static class UsageGaugeScale
{
    /// <summary>リセットまでにちょうど使い切るペース (5時間枠なら20%/h)。これ以下なら途中でなくならない</summary>
    public const double TargetRatio = 1.0;
    /// <summary>枠の半分の時間で使い切るペース (5時間枠なら40%/h)。これ以上は「使いすぎ」</summary>
    public const double FastRatio = 2.0;
    private const double MaxRatio = 5.0;

    public static PaceLevel ToLevel(double ratio) => ratio switch
    {
        >= FastRatio => PaceLevel.Excessive,
        > TargetRatio => PaceLevel.Fast,
        _ => PaceLevel.Comfortable
    };

    /// <summary>目安より遅い側の違いも見えるよう低速側を広く取り、目安の5倍で振り切る (目安で約45、2倍で約63)。</summary>
    public static double ToGauge(double ratio) => Math.Sqrt(Math.Clamp(ratio, 0.0, MaxRatio) / MaxRatio) * 100.0;
}
