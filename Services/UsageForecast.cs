using System;
using AIUsageChecker.Models;

namespace AIUsageChecker.Services;

/// <summary>
/// 消費ペースと現在の残量から、「今から何時間使えるか」と「リセットまでにどれだけ余るか」を見積もる。
/// 点数はどれも推定の信頼度を掛けるため、履歴がないAIでは 0 点となり従来の順位のまま変わらない。
/// </summary>
internal sealed record UsageForecast
{
    // これだけ続けて使えれば、途中で枠が尽きる心配なく作業を任せられるとみなす時間。
    private const double ComfortableHours = 1.5;
    private const double FiveHourWindow = 5.0;
    // 睡眠や他の作業を除き、5時間枠を実際に使えるのは1日の4割程度とみなす。
    private const double UsableWindowShare = 0.4;

    // 優先度1段階 (強め: 30点) を基準に、残り時間がごく短い時だけ1段階上を追い抜ける大きさ。
    private const double MaxContinuityPenalty = 45.0;
    private const double MaxUnusableBonus = 25.0;

    /// <summary>温存ラインに届くまで使える時間の目安。途中で5時間枠が回復する分も含む。null は未学習または制約なし</summary>
    public double? RunwayHours { get; private init; }
    /// <summary>使い切った後、次に回復するまで待つ時間</summary>
    public double WaitHours { get; private init; }
    public double RunwayConfidence { get; private init; }
    /// <summary>5時間枠より先に週次・月次枠が尽きるか</summary>
    public bool IsLimitedByLongTerm { get; private init; }
    /// <summary>使える時間が、0% ではなく温存ラインに届くまでの時間か</summary>
    public bool StopsAtReserve { get; private init; }
    /// <summary>使い続けても、尽きる前に枠が回復するか</summary>
    public bool LastsUntilReset { get; private init; }

    /// <summary>5時間枠の上限があるため、今から使ってもリセットまでに使い切れない週次枠 (%)</summary>
    public double UnusablePercent { get; private init; }
    public double RatioConfidence { get; private init; }

    /// <summary>普段どおり使った場合に、リセット時点で余る週次・月次枠 (%)。マイナスは途中で不足する量</summary>
    public double? ProjectedLeftoverPercent { get; private init; }
    public double DailyConfidence { get; private init; }

    public bool HasReliableRunway => RunwayHours.HasValue && RunwayConfidence >= 0.4;

    public static UsageForecast Create(UsagePaceProfile? pace, double? fiveHour, double? longTerm,
        double fiveHourFloor, double longTermFloor, double fiveHourReserve, double? hoursToFiveHourReset, double? daysToReset)
    {
        if (pace == null) return new UsageForecast();

        double? runway = null;
        double wait = 0, runwayConfidence = 0;
        bool limitedByLongTerm = false, lasts = false;
        if (fiveHour.HasValue && pace.FiveHourPerHour is > 0)
        {
            double rate = pace.FiveHourPerHour.Value;
            double hours = Math.Max(0, fiveHour.Value - fiveHourFloor) / rate;
            double untilReset = hoursToFiveHourReset ?? FiveHourWindow;
            runway = hours;
            wait = untilReset - hours;
            lasts = hours >= untilReset;
            if (hoursToFiveHourReset.HasValue && hours >= untilReset)
            {
                // 使い切る前に回復するため、次の5時間枠も続けて使える。
                double next = (100.0 - fiveHourReserve) / rate;
                runway = untilReset + next;
                wait = FiveHourWindow - next;
            }
            runwayConfidence = pace.FiveHourConfidence;
        }
        if (longTerm.HasValue && pace.LongTermPerHour is > 0)
        {
            double hours = Math.Max(0, longTerm.Value - longTermFloor) / pace.LongTermPerHour.Value;
            double untilReset = daysToReset * 24.0 ?? double.PositiveInfinity;
            if (hours < untilReset && (runway == null || hours < runway))
            {
                runway = hours;
                wait = untilReset - hours;
                runwayConfidence = pace.LongTermConfidence;
                limitedByLongTerm = true;
                lasts = false;
            }
            else if (runway == null)
            {
                lasts = true;
            }
        }

        double unusable = 0;
        if (fiveHour.HasValue && longTerm.HasValue && daysToReset.HasValue && pace.LongTermPerFiveHour is > 0)
        {
            double laterWindows = Math.Max(0, daysToReset.Value * 24.0 - (hoursToFiveHourReset ?? FiveHourWindow)) / FiveHourWindow;
            double usable = pace.LongTermPerFiveHour.Value * (fiveHour.Value + 100.0 * laterWindows * UsableWindowShare);
            unusable = Math.Max(0, longTerm.Value - usable);
        }

        return new UsageForecast
        {
            RunwayHours = runway,
            WaitHours = Math.Max(0, wait),
            RunwayConfidence = runwayConfidence,
            IsLimitedByLongTerm = limitedByLongTerm,
            StopsAtReserve = (limitedByLongTerm ? longTermFloor : fiveHourFloor) > 0,
            LastsUntilReset = lasts,
            UnusablePercent = unusable,
            RatioConfidence = pace.RatioConfidence,
            ProjectedLeftoverPercent = longTerm.HasValue && daysToReset.HasValue && pace.LongTermPerDay.HasValue
                ? longTerm.Value - pace.LongTermPerDay.Value * daysToReset.Value
                : null,
            DailyConfidence = pace.DailyConfidence
        };
    }

    /// <summary>すぐ使い切ってしまい、しかも回復まで待たされるAIほど大きく減点する。</summary>
    public double ContinuityPenalty => RunwayHours.HasValue
        ? MaxContinuityPenalty * (1.0 - Math.Clamp(RunwayHours.Value / ComfortableHours, 0.0, 1.0))
            * Math.Clamp(WaitHours, 0.0, 1.0) * RunwayConfidence
        : 0.0;

    /// <summary>後回しにすると5時間枠の上限で使い切れなくなる分を加点する。</summary>
    public double UnusableBonus => Math.Min(MaxUnusableBonus, UnusablePercent * 0.5) * RatioConfidence;

    /// <summary>均等ペースを基準にした従来の加減点へ、普段の使用量から見た余り・不足を信頼度の分だけ混ぜる。</summary>
    public double BlendPacePoints(double evenPacePoints, double longTerm, double daysToReset, double closeness)
    {
        if (!ProjectedLeftoverPercent.HasValue) return evenPacePoints;
        double leftover = ProjectedLeftoverPercent.Value;
        double points;
        if (leftover >= 0)
        {
            // リセットが遠いうちは挽回できるため、近づくほど余りを重く見る。
            points = Math.Min(35.0, leftover * 0.7 * closeness);
        }
        else
        {
            double lastsDays = longTerm / ((longTerm - leftover) / daysToReset);
            points = -Math.Min(30.0, (1.0 - lastsDays / daysToReset) * 35.0);
        }
        return evenPacePoints * (1.0 - DailyConfidence) + points * DailyConfidence;
    }
}
