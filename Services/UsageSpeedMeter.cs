using System;
using System.Collections.Generic;
using AIUsageChecker.Models;

namespace AIUsageChecker.Services;

/// <summary>
/// 直近の消費と学習したペースを、カードの速度計に変換する。
/// 針は「今」の速度、残り時間は変動しにくい「普段」の速度から求める (車の速度計と航続可能距離の関係)。
/// 残り時間はおすすめ計算と同じ見積もりだが、こちらは温存ラインではなく 0% になるまでの時間を示す。
/// </summary>
internal static class UsageSpeedMeter
{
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
        string longLabel = target.CycleDays >= 28.0 ? "月次枠" : "週次枠";
        string label = fiveHour.HasValue ? "5時間枠" : longLabel;
        bool isExhausted = fiveHour is <= 0 || longTerm is <= 0;

        double current = isExhausted ? 0 : (fiveHour.HasValue ? pace.FiveHourCurrentPerHour : pace.LongTermCurrentPerHour) ?? 0;
        double? daysLeft = AiRecommendationService.ResolveDaysRemaining(target.LongTermLimit, target.CycleDays, now);
        var sub = SpeedReadout.Empty;
        string subLine = "";
        if (longTerm.HasValue)
        {
            string perDay = FormatDailyAverage(100.0 - longTerm.Value, target.CycleDays, daysLeft);
            sub = new($"{longLabel[..2]}平均", perDay, "%/日");
            subLine = perDay == UnknownValue ? "" : $"{longLabel}: 今回のリセットから1日平均{perDay}%使用";
            if (subLine.Length > 0 && longTerm > 0 && daysLeft >= 1.0)
                subLine += $"。残り{daysLeft.Value:F1}日で使い切るなら1日約{FormatRate(longTerm.Value / daysLeft.Value)}%";
        }
        double? typical = fiveHour.HasValue ? pace.FiveHourPerHour : pace.LongTermPerHour;
        if ((fiveHour.HasValue ? pace.FiveHourConfidence : pace.LongTermConfidence) < MinConfidence) typical = null;

        var lines = new List<string>
        {
            current > 0
                ? $"今の消費速度: {label}が1時間に約{FormatRate(current)}%減る速さ（{GetLevelText(current)}）"
                : $"今は使っていません。使うと、{label}が1時間に何%減るかを針で示します。"
        };
        if (current > 0)
        {
            var window = (fiveHour.HasValue ? UsagePaceEstimator.FiveHourSpeed : UsagePaceEstimator.LongTermSpeed).Window;
            lines.Add($"使うのをやめると、約{window.TotalMinutes:F0}分で0に戻ります。");
        }
        if (typical.HasValue)
        {
            lines.Add($"普段の使用中の速さ: 約{FormatRate(typical.Value)}%/h（メーターの白い印）");
        }

        double? fiveHourReset = AiRecommendationService.ResolveHoursRemaining(target.FiveHourLimit, now);
        double? longTermReset = AiRecommendationService.ResolveHoursRemaining(target.LongTermLimit, now);
        SpeedReadout range;
        if (isExhausted)
        {
            // 両方枯渇していれば、使えるようになるのは遅い方の週次・月次枠が回復した時。
            range = CreateRecovery(longTerm is <= 0 ? longTermReset : fiveHourReset) ?? new("回復待ち", "枯渇");
            lines.Add("使い切っています。");
        }
        else if (typical.HasValue)
        {
            var forecast = UsageForecast.Create(pace, fiveHour, longTerm, 0, 0, 0, fiveHourReset,
                daysLeft);
            if (forecast.LastsUntilReset)
            {
                range = new("回復まで", "余裕");
                lines.Add("普段の速さなら、なくなる前に回復する見込みです。");
            }
            else
            {
                string runway = AiRecommendationService.FormatRunway(forecast.RunwayHours!.Value);
                range = CreateDuration("残り", runway);
                lines.Add($"普段の速さで使い続けると、約{runway}で{(forecast.IsLimitedByLongTerm ? longLabel : "5時間枠")}がなくなる見込みです。");
            }
        }

        else
        {
            // 普段の速さが分かるまでは、データがなくても確かな情報を示す。
            range = (fiveHour ?? longTerm) >= 99.95
                ? new("残量", "満タン")
                : CreateRecovery(fiveHour.HasValue ? fiveHourReset : longTermReset) ?? SpeedReadout.Empty;
        }

        if (subLine.Length > 0) lines.Add(subLine);
        return new UsageSpeed(current, FormatRate(current), label, typical, sub, range, string.Join("\n", lines));
    }

    /// <summary>週次・月次枠の1日平均。リセットからの使用量と日数だけで求まるため、消費の記録がなくても分かる。</summary>
    private static string FormatDailyAverage(double used, double cycleDays, double? daysLeft)
    {
        if (used <= 0) return FormatRate(0);
        if (!daysLeft.HasValue) return UnknownValue;
        // リセットから1日未満は「今日使った量」とし、数時間の使用を1日分に引き延ばさない。
        return FormatRate(used / Math.Max(1.0, cycleDays - daysLeft.Value));
    }

    private static SpeedReadout? CreateRecovery(double? hours) => hours switch
    {
        null => null,
        >= 48.0 => CreateDuration("回復まで", $"{hours.Value / 24.0:F1}日"),
        _ => CreateDuration("回復まで", AiRecommendationService.FormatRunway(hours.Value))
    };

    /// <summary>「3.8時間」を数字と単位に分け、数字だけを大きく見せる。</summary>
    private static SpeedReadout CreateDuration(string label, string duration)
    {
        string number = duration.TrimEnd('分', '時', '間', '日');
        return new SpeedReadout(label, number, duration[number.Length..]);
    }

    private static string GetLevelText(double perHour) => perHour switch
    {
        >= UsageGaugeScale.FastPerHour => "速い",
        >= UsageGaugeScale.MediumPerHour => "標準",
        _ => "ゆるやか"
    };

    private static string FormatRate(double perHour) => perHour switch
    {
        <= 0 => "0",
        < 9.95 => $"{Math.Max(0.1, perHour):F1}",
        _ => $"{perHour:F0}"
    };
}
