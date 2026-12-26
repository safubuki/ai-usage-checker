using System;
using System.Collections.Generic;
using AIUsageChecker.Models;

namespace AIUsageChecker.Services;

/// <summary>
/// 残量とリセット日時を、カードのペースメーターに変換する。
/// 針は今回の枠が始まってからの平均ペースで、残り時間も同じペースで使い続けた場合の見込み。
/// 5時間枠と週次枠があるAIでは、中央の針を5時間枠、左右の数字を週次枠に固定する。
/// 学習した記録がなくても求まるため、どのAIも使い始めから同じ形で表示できる。
/// おすすめ計算の残り時間とは異なり、温存ラインではなく 0% になるまでの時間を示す。
/// </summary>
internal static class UsageSpeedMeter
{
    private const double FiveHourWindow = 5.0;
    // 枠が始まった直後の数%を極端なペースと見せないための、経過時間の下限。
    private const double MinElapsedHours = 0.5;
    private const double MinElapsedDays = 1.0;
    // おすすめで使える時間を案内する基準 (UsageForecast.HasReliableRunway) と同じ。
    private const double MinConfidence = 0.4;
    private const string UnknownValue = "--";

    public static void Apply(AiUsageItem item, IReadOnlyDictionary<RecommendationTargetKey, UsagePaceProfile> paces, DateTime now)
    {
        UsageSpeed? main = null, external = null;
        if (AiRecommendationService.IsItemEligible(item))
        {
            foreach (var target in AiRecommendationService.ExtractTargets(item))
            {
                var speed = Create(target, paces.GetValueOrDefault(target.TargetKey) ?? new UsagePaceProfile(), now);
                if (target.TargetKey == RecommendationTargetKey.AntigravityExternal) external = speed;
                else main = speed;
            }
        }
        item.SetSpeeds(main, external);
    }

    internal static UsageSpeed Create(AiRecommendationService.TargetLimits target, UsagePaceProfile pace, DateTime now)
    {
        double? fiveHour = target.FiveHourLimit?.RemainingPercent;
        double? longTerm = target.LongTermLimit?.RemainingPercent;
        bool isFiveHour = fiveHour.HasValue;
        string longLabel = target.CycleDays >= 28.0 ? "月次枠" : "週次枠";
        string label = isFiveHour ? "5時間枠" : longLabel;
        string perUnit = isFiveHour ? "1時間" : "1日";

        double? daysLeft = AiRecommendationService.ResolveDaysRemaining(target.LongTermLimit, target.CycleDays, now);
        double? hoursLeft = AiRecommendationService.ResolveHoursRemaining(target.FiveHourLimit, now);
        // リセット時刻を過ぎて次の取得を待つ間は、枠の終わりまで経過したとみなす。
        if (hoursLeft == null && target.FiveHourLimit?.ResetAt <= now) hoursLeft = 0;

        bool isFiveHourEmpty = fiveHour is <= 0;
        bool isLongTermEmpty = longTerm is <= 0;
        bool isExhausted = isFiveHourEmpty || isLongTermEmpty;

        double used = 100.0 - (fiveHour ?? longTerm ?? 100.0);
        double targetRate = 100.0 / (isFiveHour ? FiveHourWindow : target.CycleDays);
        // 枯渇中は時間経過だけで平均値が下がり続けて誤認を招くため、ペースの計算・点灯を止める。
        double? longRate = longTerm.HasValue && !isLongTermEmpty
            ? AverageRate(100.0 - longTerm.Value, target.CycleDays, daysLeft, MinElapsedDays)
            : null;
        double? rate = isExhausted ? null
            : isFiveHour ? AverageRate(used, FiveHourWindow, hoursLeft, MinElapsedHours) : longRate;
        double ratio = (rate ?? 0) / targetRate;
        double longTargetRate = 100.0 / target.CycleDays;
        var longLevel = GetLongTermLevel(longTerm ?? 100.0, longRate, longTargetRate, daysLeft);

        var lines = new List<string>();
        if (isExhausted)
        {
            lines.Add("残量が 0%（EMPTY）のため、使用ペースの表示を停止しています。");
        }
        else if (rate == null)
        {
            lines.Add("リセット日時が分からないため、ペースを計算できません。");
        }
        else if (rate <= 0)
        {
            lines.Add($"今回の{label}は、まだ使っていません。");
        }
        else
        {
            lines.Add($"使用ペース: {perUnit}あたり平均{FormatRate(rate.Value)}%（{GetLevelText(UsageGaugeScale.ToLevel(ratio))}）");
            lines.Add($"今回の{label}で使った{used:F0}%を、経過時間で割った値です。使わずにいると少しずつ下がります。");
        }
        if (!isExhausted)
        {
            lines.Add($"▼の目安は{perUnit}あたり{FormatRate(targetRate)}%。これ以下なら、リセット前に{label}を使い切りません。");
        }

        SpeedReadout range;
        if (isExhausted)
        {
            // 両方枯渇していれば、使えるようになるのは遅い方の週次・月次枠が回復した時。
            var recovery = AiRecommendationService.ResolveHoursRemaining(isLongTermEmpty ? target.LongTermLimit : target.FiveHourLimit, now);
            range = recovery.HasValue ? CreateDuration("回復まで", recovery.Value) : new("回復待ち", "枯渇");
            lines.Add($"{(isLongTermEmpty ? longLabel : "5時間枠")}を使い切っています。{(recovery.HasValue ? $"回復まで約{range.Value}{range.Unit}です。" : "")}");
        }
        else if (rate is > 0)
        {
            // 週次枠が先に尽きるかは、5時間枠を1%使うと週次枠が何%減るかを学習できている場合だけ分かる。
            double? longPerHour = !isFiveHour ? rate / 24.0
                : pace.RatioConfidence >= MinConfidence ? rate * pace.LongTermPerFiveHour
                : null;
            var forecast = UsageForecast.Create(
                new UsagePaceProfile { FiveHourPerHour = isFiveHour ? rate : null, LongTermPerHour = longPerHour },
                fiveHour, longTerm, 0, 0, 0, hoursLeft, daysLeft);
            if (forecast.LastsUntilReset)
            {
                range = new("残り", "余裕");
                lines.Add($"このペースなら、{label}はリセットまで持つ見込みです。");
            }
            else
            {
                range = CreateDuration("残り", forecast.RunwayHours!.Value);
                lines.Add($"このペースで使い続けると、約{range.Value}{range.Unit}で{(forecast.IsLimitedByLongTerm ? longLabel : "5時間枠")}がなくなる見込みです。");
            }
        }
        else
        {
            range = new("残り", rate == null ? UnknownValue : "満タン");
        }

        // 5時間枠は数時間ごとに満タンへ戻る。右側に混ぜると、リセットのたびに内容が入れ替わり、週次枠まで回復したように見える。
        // 週次枠が残っている間は、右側を週次枠だけで決める。5時間枠の見込みは、上で詳細に加えた文で示す。
        if (isFiveHour && longTerm is > 0)
            range = CreateLongTermRunout(longLabel, longTerm.Value, longRate, longLevel, lines);

        var sub = SpeedReadout.Empty;
        if (longTerm.HasValue)
        {
            if (isLongTermEmpty)
            {
                sub = isFiveHour ? new($"{longLabel[..2]}平均", UnknownValue) : new("1日目安", UnknownValue);
            }
            else
            {
                // リセットまで1日未満なら、残りをその日のうちに使い切る量とする。
                string budget = daysLeft.HasValue ? FormatRate(longTerm.Value / Math.Max(1.0, daysLeft.Value)) : UnknownValue;
                string average = longRate.HasValue ? FormatRate(longRate.Value) : UnknownValue;
                sub = isFiveHour ? new($"{longLabel[..2]}平均", average, "%/日", longLevel) : new("1日目安", budget, "%/日");
                if (isFiveHour && longRate.HasValue) lines.Add($"{longLabel}: 今回のリセットから1日平均{average}%使用（{GetLevelText(longLevel)}。目安は{FormatRate(longTargetRate)}%）");
                if (longTerm > 0 && daysLeft >= 1.0) lines.Add($"{longLabel}を残り{daysLeft.Value:F1}日で使い切るなら1日約{budget}%");
            }
        }

        string rateText = rate.HasValue ? FormatRate(rate.Value) : UnknownValue;
        string rateUnit = isExhausted ? "" : isFiveHour ? "%/h" : "%/日";
        string windowLabel = isExhausted ? "停止中" : label;
        return new UsageSpeed(ratio, rateText, rateUnit, windowLabel, sub, range, string.Join("\n", lines));
    }

    /// <summary>枠が始まってからの平均ペース。使った量とリセット日時だけで求まる。リセット日時が不明なら null</summary>
    private static double? AverageRate(double used, double windowLength, double? left, double minElapsed)
    {
        if (used < 0.05) return 0;
        if (!left.HasValue) return null;
        return used / Math.Max(minElapsed, windowLength - left.Value);
    }

    /// <summary>「3.8時間」を数字と単位に分け、数字だけを大きく見せる。</summary>
    private static SpeedReadout CreateDuration(string label, double hours)
    {
        if (hours >= 48.0) return new SpeedReadout(label, $"{hours / 24.0:F1}", "日");
        string duration = AiRecommendationService.FormatRunway(hours);
        string number = duration.TrimEnd('分', '時', '間');
        return new SpeedReadout(label, number, duration[number.Length..]);
    }

    /// <summary>
    /// 週次・月次枠の色。目安を超えたら黄、残り期間の半分以下しか持たなければ赤とする。
    /// 平均が目安の2倍かどうかでは、枠の後半は100%使っても届かず赤にならないため、残り日数と比べる。
    /// </summary>
    private static PaceLevel GetLongTermLevel(double remaining, double? rate, double targetRate, double? daysLeft)
    {
        if (rate is not > 0 || rate <= targetRate * UsageGaugeScale.TargetRatio) return PaceLevel.Comfortable;
        return remaining / rate.Value <= daysLeft / 2.0 ? PaceLevel.Excessive : PaceLevel.Fast;
    }

    /// <summary>
    /// 週次・月次枠が、今の平均ペースでリセット前になくなるか。5時間枠の状態には左右されない。
    /// 上のリセット日時と見比べられるよう日数で示し、1日を切ってからは時間にする。
    /// </summary>
    private static SpeedReadout CreateLongTermRunout(string longLabel, double remaining, double? rate, PaceLevel level, List<string> lines)
    {
        string label = $"{longLabel[..2]}切れ";
        if (rate == null) return new SpeedReadout(label, UnknownValue);
        if (level == PaceLevel.Comfortable)
        {
            lines.Add($"{longLabel}は今の平均ペースなら、リセットまで持つ見込みです。");
            return new SpeedReadout(label, "なし");
        }

        double days = remaining / rate.Value;
        var runout = days >= 1.0 ? new SpeedReadout(label, $"{days:F1}", "日") : CreateDuration(label, days * 24.0);
        runout = runout with { Unit = runout.Unit + "後", Level = level };
        lines.Add($"{longLabel}は今の平均ペースだと約{runout.Value}{runout.Unit}になくなり、リセットまで持ちません。");
        return runout;
    }

    private static string GetLevelText(PaceLevel level) => level switch
    {
        PaceLevel.Excessive => "使いすぎ",
        PaceLevel.Fast => "やや速い",
        _ => "余裕あり"
    };

    private static string FormatRate(double rate) => rate switch
    {
        <= 0 => "0",
        < 9.95 => $"{Math.Max(0.1, rate):F1}",
        _ => $"{rate:F0}"
    };
}
