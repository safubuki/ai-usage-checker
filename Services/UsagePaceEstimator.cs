using System;
using System.Collections.Generic;
using System.Linq;
using AIUsageChecker.Models;

namespace AIUsageChecker.Services;

/// <summary>
/// 残量の履歴から消費ペースを推定する。
/// 使うモデルや作業内容で消費は大きく変わるため、1回の急な消費に振り回されないよう次の順で均す。
/// 1) 連続した作業を1つのまとまりにして速度を出す → 2) 新しいまとまりを重く見た中央値を取る
/// → 3) 今まさに使っている速度は、普段の値から最大約1.4倍までしか動かさない。
/// </summary>
internal static class UsagePaceEstimator
{
    // これより長く空いた区間は、アプリ停止やスリープの可能性があり速度が分からない。
    private static readonly TimeSpan MaxMeasuredGap = TimeSpan.FromMinutes(30);
    // 残量がこの時間変わらなければ、作業が途切れたとみなす。
    private static readonly TimeSpan IdleBreak = TimeSpan.FromMinutes(20);
    // 数分で一気に減った場合に速度を過大評価しないための下限。
    private static readonly TimeSpan MinBurstDuration = TimeSpan.FromMinutes(15);
    private const double RecencyHalfLifeDays = 5.0;

    // 今の速度として見る範囲 (Window) と、1%の丸めを急加速と見せないための最短の時間 (MinDuration)。
    // 使い終わると Window の時間をかけて 0 まで下がる。週次・月次枠は減り方が細かいため長めに均す。
    internal static readonly (TimeSpan Window, TimeSpan MinDuration) FiveHourSpeed = (TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(5));
    internal static readonly (TimeSpan Window, TimeSpan MinDuration) LongTermSpeed = (TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(20));

    // 1回分の十分な観測とみなす消費量 (%)。これ未満は重みを下げ、これ以上でも重みは増やさない。
    private const double SubstantialFiveHour = 20.0;
    private const double SubstantialLongTerm = 3.0;

    private sealed class Burst
    {
        public DateTime Start { get; init; }
        public DateTime End { get; set; }
        public double Used { get; set; }
        public double PerHour => Used / Math.Max((End - Start).TotalHours, MinBurstDuration.TotalHours);
    }

    public static UsagePaceProfile Estimate(IReadOnlyList<UsageSample> samples, DateTime now)
    {
        var (fiveHourRate, fiveHourConfidence) = EstimateActiveRate(samples, x => x.FiveHour, x => x.FiveHourResetAt, SubstantialFiveHour, now);
        var (ratio, ratioConfidence) = EstimateRatio(samples, now);
        var (longRate, longConfidence) = EstimateActiveRate(samples, x => x.LongTerm, x => x.LongTermResetAt, SubstantialLongTerm, now);
        if (fiveHourRate.HasValue && ratio.HasValue)
        {
            // 週次は1%刻みで粗いため、5時間枠があるAIでは5時間枠の速度と比率から求める方が正確。
            longRate = fiveHourRate * ratio;
            longConfidence = Math.Min(fiveHourConfidence, ratioConfidence);
        }
        var (perDay, dailyConfidence) = EstimateDailyUse(samples, now);

        return new UsagePaceProfile
        {
            FiveHourPerHour = fiveHourRate,
            FiveHourConfidence = fiveHourConfidence,
            FiveHourCurrentPerHour = MeasureCurrentSpeed(samples, x => x.FiveHour, x => x.FiveHourResetAt, FiveHourSpeed, now),
            LongTermPerHour = longRate,
            LongTermConfidence = longConfidence,
            LongTermCurrentPerHour = MeasureCurrentSpeed(samples, x => x.LongTerm, x => x.LongTermResetAt, LongTermSpeed, now),
            LongTermPerFiveHour = ratio,
            RatioConfidence = ratioConfidence,
            LongTermPerDay = perDay,
            DailyConfidence = dailyConfidence
        };
    }

    private static (double? PerHour, double Confidence) EstimateActiveRate(IReadOnlyList<UsageSample> samples,
        Func<UsageSample, double?> value, Func<UsageSample, DateTime?> resetAt, double substantial, DateTime now)
    {
        var bursts = FindBursts(samples, value, resetAt);
        if (bursts.Count == 0) return (null, 0);

        var weighted = bursts
            .Select(x => (x.PerHour, Weight: Math.Min(1.0, x.Used / substantial) * Recency(x.End, now)))
            .OrderBy(x => x.PerHour)
            .ToList();
        double total = weighted.Sum(x => x.Weight);
        if (total <= 0) return (null, 0);

        double typical = weighted[^1].PerHour;
        double accumulated = 0;
        foreach (var (perHour, weight) in weighted)
        {
            accumulated += weight;
            if (accumulated < total / 2) continue;
            typical = perHour;
            break;
        }

        var latest = bursts[^1];
        if (now - latest.End <= IdleBreak && latest.Used >= substantial / 4)
        {
            typical *= Math.Sqrt(Math.Clamp(latest.PerHour / typical, 0.5, 2.0));
        }
        return (typical, total / (total + 1.0));
    }

    /// <summary>最後の取得までの短い範囲で実際に減った量から、今の速度を出す。学習を待たず使い始めから分かる。</summary>
    private static double? MeasureCurrentSpeed(IReadOnlyList<UsageSample> samples,
        Func<UsageSample, double?> value, Func<UsageSample, DateTime?> resetAt, (TimeSpan Window, TimeSpan MinDuration) range, DateTime now)
    {
        if (samples.Count < 2) return null;
        var end = samples[^1].LastAt;
        // 取得が止まっている間は、今の速度が分からない。
        if (now - end > MaxMeasuredGap) return null;

        double used = 0;
        var start = end;
        for (int i = samples.Count - 1; i > 0 && samples[i].FirstAt > end - range.Window; i--)
        {
            var before = samples[i - 1];
            if (samples[i].FirstAt - before.LastAt > MaxMeasuredGap) break;
            used += Consumed(value(before), value(samples[i]), resetAt(before), samples[i].FirstAt).Used;
            start = before.LastAt;
        }
        if (used <= 0) return null;
        return used / Math.Max((end - start).TotalHours, range.MinDuration.TotalHours);
    }

    private static List<Burst> FindBursts(IReadOnlyList<UsageSample> samples,
        Func<UsageSample, double?> value, Func<UsageSample, DateTime?> resetAt)
    {
        var bursts = new List<Burst>();
        Burst? current = null;
        for (int i = 1; i < samples.Count; i++)
        {
            var before = samples[i - 1];
            var after = samples[i];
            if (before.LastAt - before.FirstAt > IdleBreak) current = null;
            if (after.FirstAt - before.LastAt > MaxMeasuredGap)
            {
                current = null;
                continue;
            }

            var (used, _) = Consumed(value(before), value(after), resetAt(before), after.FirstAt);
            if (used <= 0) continue;
            if (current == null) bursts.Add(current = new Burst { Start = before.LastAt });
            current.End = after.FirstAt;
            current.Used += used;
        }
        return bursts;
    }

    private static (double? Ratio, double Confidence) EstimateRatio(IReadOnlyList<UsageSample> samples, DateTime now)
    {
        double fiveHourUsed = 0, longTermUsed = 0;
        for (int i = 1; i < samples.Count; i++)
        {
            var before = samples[i - 1];
            var after = samples[i];
            var fiveHour = Consumed(before.FiveHour, after.FiveHour, before.FiveHourResetAt, after.FirstAt);
            var longTerm = Consumed(before.LongTerm, after.LongTerm, before.LongTermResetAt, after.FirstAt);
            // リセットをまたいだ区間は前の枠の消費量が分からず、比率が狂う。
            if (fiveHour.CrossedReset || longTerm.CrossedReset) continue;
            double weight = Recency(after.FirstAt, now);
            fiveHourUsed += fiveHour.Used * weight;
            longTermUsed += longTerm.Used * weight;
        }
        if (fiveHourUsed < 10 || longTermUsed <= 0) return (null, 0);
        return (Math.Clamp(longTermUsed / fiveHourUsed, 0.005, 1.0), fiveHourUsed / (fiveHourUsed + 40.0));
    }

    private static (double? PerDay, double Confidence) EstimateDailyUse(IReadOnlyList<UsageSample> samples, DateTime now)
    {
        if (samples.Count == 0) return (null, 0);
        var start = samples[0].FirstAt > now.AddDays(-7) ? samples[0].FirstAt : now.AddDays(-7);
        double days = (now - start).TotalDays;
        if (days < 1.0) return (null, 0);

        double used = 0;
        for (int i = 1; i < samples.Count; i++)
        {
            if (samples[i].FirstAt <= start) continue;
            used += Consumed(samples[i - 1].LongTerm, samples[i].LongTerm, samples[i - 1].LongTermResetAt, samples[i].FirstAt).Used;
        }
        // 来週も同じ使い方をするとは限らないため、1週間分そろっても従来の均等ペースを3割残す。
        return (used / days, 0.7 * Math.Min(1.0, days / 7.0));
    }

    internal static (double Used, bool CrossedReset) Consumed(double? before, double? after, DateTime? resetAt, DateTime afterAt)
    {
        if (!before.HasValue || !after.HasValue) return (0, false);
        bool resetPassed = resetAt.HasValue && resetAt.Value <= afterAt && before.Value < 100;
        // サーバー側の丸めや補正で1～2%戻ることがあるため、小さな増加だけではリセットとみなさない。
        if (resetPassed || after.Value - before.Value >= 5) return (100 - after.Value, true);
        return (Math.Max(0, before.Value - after.Value), false);
    }

    private static double Recency(DateTime at, DateTime now) =>
        Math.Pow(0.5, Math.Max(0, (now - at).TotalDays) / RecencyHalfLifeDays);
}
