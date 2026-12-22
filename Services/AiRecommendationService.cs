using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using AIUsageChecker.Models;

namespace AIUsageChecker.Services;

/// <summary>
/// 各AIのリセット日時（近い枠から優先・遠い枠は温存）、5時間/週次残量、温存ライン（リセット直前は自動解除して使い切り推奨）、
/// ユーザー優先度に加え、履歴から学習した消費ペース（あと何時間使えるか・リセットまでにどれだけ余るか）を総合評価し、
/// 今もっとも無駄なく使えるモデル順位と理由を算出する最適化エンジン。計算の詳細は docs/recommendation-algorithm.md を参照。
/// </summary>
public static class AiRecommendationService
{
    private static readonly Regex MonthDayTimePattern = new(
        @"(?<month>\d{1,2})/(?<day>\d{1,2})\s+(?<hour>\d{1,2}):(?<minute>\d{2})",
        RegexOptions.Compiled);

    private static readonly Regex TimeOnlyPattern = new(
        @"(?<!\d/)\b(?<hour>\d{1,2}):(?<minute>\d{2})\b",
        RegexOptions.Compiled);

    /// <summary>
    /// おすすめ順位を評価して各カードへ反映する。
    /// Antigravity カードの表示枠 (Gemini / 外部) は切り替えない。表示枠はユーザーの手動切替でだけ変わり、
    /// 順位の根拠になった枠を表示していない間は順位バッジが隠れる (欠番で気づける)。
    /// </summary>
    /// <param name="paces">履歴から学習した消費ペース。ない場合やまだ学習していないAIは、残量とリセット日時だけで評価する。</param>
    /// <param name="previousTop">直前の1位。僅差で取得のたびに1位が入れ替わるのを防ぐ。</param>
    public static RecommendationSummary EvaluateAndApply(
        IReadOnlyList<AiUsageItem> items,
        RecommendationSettings settings,
        DateTime? now = null,
        IReadOnlyDictionary<RecommendationTargetKey, UsagePaceProfile>? paces = null,
        RecommendationTargetKey? previousTop = null)
    {
        settings ??= new RecommendationSettings();
        settings.EnsureDefaults();
        var currentNow = now ?? DateTime.Now;

        foreach (var item in items)
        {
            item.ClearRecommendation();
            item.IsRecommendationModeActive = settings.IsEnabled;
        }

        if (!settings.IsEnabled)
        {
            return new RecommendationSummary
            {
                IsEnabled = false,
                BannerHeadline = "おすすめ表示はオフです",
                BannerReason = "設定から有効にできます"
            };
        }

        var scored = new List<(RecommendationCandidate Candidate, AiUsageItem Item, double LongTermDaysLeft, double LongTermPercent, double FiveHourPercent, int DisplayIndex)>();

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!IsItemEligible(item)) continue;

            foreach (var eval in ExtractTargets(item))
            {
                var config = settings.GetTargetConfig(eval.TargetKey);
                if (!config.IsEnabled) continue;

                var (candidate, ltDays) = ScoreTarget(eval, item, config, settings, currentNow,
                    paces?.GetValueOrDefault(eval.TargetKey), previousTop == eval.TargetKey);
                if (candidate == null) continue;

                scored.Add((
                    candidate,
                    item,
                    ltDays ?? eval.CycleDays,
                    eval.LongTermLimit?.RemainingPercent ?? eval.FiveHourLimit?.RemainingPercent ?? 0.0,
                    eval.FiveHourLimit?.RemainingPercent ?? 100.0,
                    i));
            }
        }

        // 同点時はリセットが近い方 → 残量が多い方 → 表示順で決定
        var ordered = scored
            .OrderByDescending(x => x.Candidate.Score)
            .ThenBy(x => x.LongTermDaysLeft)
            .ThenByDescending(x => x.LongTermPercent)
            .ThenByDescending(x => x.FiveHourPercent)
            .ThenBy(x => x.DisplayIndex)
            .ToList();

        for (int idx = 0; idx < ordered.Count; idx++)
        {
            ordered[idx].Candidate.Rank = idx + 1;
        }

        // カード単位の順位（Antigravity のように複数枠を持つカードは最上位の枠を代表にして連続順位 1, 2, 3... を付与）
        var cardRank = 1;
        var assignedItems = new HashSet<AiUsageItem>();
        foreach (var entry in ordered)
        {
            if (!assignedItems.Add(entry.Item)) continue;

            entry.Item.RecommendationRank = cardRank++;
            entry.Item.IsRecommendationReserveZone = entry.Candidate.IsReserveZone;
            entry.Item.RecommendationTargetLabel = entry.Candidate.DisplayName;
            entry.Item.RecommendedAntigravityMode = entry.Candidate.AntigravityMode;

            var sameCardCandidates = ordered
                .Where(x => ReferenceEquals(x.Item, entry.Item))
                .Select(x => x.Candidate)
                .ToList();
            if (sameCardCandidates.Count > 1)
            {
                var subSummary = string.Join(" / ", sameCardCandidates.Select(c =>
                    $"{GetShortSubName(c.TargetKey)}({(c.IsReserveZone ? "温存" : $"#{c.Rank}")})"));
                entry.Item.RecommendationReason = $"{entry.Candidate.DetailReason}\n枠内優先順: {subSummary}";
            }
            else
            {
                entry.Item.RecommendationReason = entry.Candidate.DetailReason;
            }
        }

        var rankedList = ordered.Select(x => x.Candidate).ToList();
        var top = rankedList.FirstOrDefault();
        var runnerUp = rankedList.Skip(1).FirstOrDefault(c => top == null || c.ServiceType != top.ServiceType)
            ?? rankedList.Skip(1).FirstOrDefault();

        if (top == null)
        {
            return new RecommendationSummary
            {
                IsEnabled = true,
                RankedCandidates = rankedList,
                BannerHeadline = "利用可能な候補なし",
                BannerReason = "利用枠の取得完了後または回復後に表示します",
                RunnerUpText = "",
                TopCardTitle = "候補なし",
                TopSubBadge = "",
                TopQuotaSummary = "取得または回復待ち",
                TopStatusNote = "利用可能な枠を確認中",
                NextCandidatesText = ""
            };
        }

        // 右下カード用の次点表示（別サービスの2位・3位をコンパクトに並べる）
        var distinctNext = new List<RecommendationNextCandidate>();
        var seenServices = new HashSet<AiServiceType> { top.ServiceType };
        int nextRankNum = 2;
        foreach (var cand in rankedList.Skip(1))
        {
            if (!seenServices.Add(cand.ServiceType)) continue;
            // 先に尽きやすい5時間枠を優先して示す
            var quota = cand.Quotas.Count > 0 ? cand.Quotas[0] : null;
            distinctNext.Add(new RecommendationNextCandidate(nextRankNum, GetCompactTargetLabel(cand.TargetKey),
                quota != null ? $"{(quota.Label == FiveHourLabel ? "5h" : quota.Label)} {quota.PercentText}" : ""));
            nextRankNum++;
            if (distinctNext.Count >= 2) break;
        }

        return new RecommendationSummary
        {
            IsEnabled = true,
            RankedCandidates = rankedList,
            BannerHeadline = top.DisplayName,
            BannerReason = top.ShortReason,
            RunnerUpText = runnerUp != null ? $"次点: {runnerUp.DisplayName}" : "",
            TopCardTitle = top.CardTitle,
            TopSubBadge = top.SubBadge,
            TopQuotaSummary = top.QuotaSummary,
            TopStatusNote = top.StatusNote,
            HandoffText = top.RunwayHours is < 3.0 && runnerUp != null
                ? $"今のペースなら約{FormatRunway(top.RunwayHours.Value)}で{(top.StopsAtReserve ? "温存ラインに届く" : "使い切る")}見込み → 次は {runnerUp.DisplayName}"
                : "",
            NextCandidatesText = distinctNext.Count > 0
                ? string.Join(" / ", distinctNext.Select(x => $"{x.Rank}. {x.Name}"))
                : "他の候補なし",
            NextCandidates = distinctNext
        };
    }

    internal static bool IsItemEligible(AiUsageItem item)
    {
        if (!item.IsDataLoaded) return false;
        if (!item.CliInfo.IsSubscribed || !item.CliInfo.IsLoggedIn) return false;
        if (item.ServiceType == AiServiceType.Settings) return false;
        return true;
    }

    private static bool IsLimitValid(UsageLimitInfo? limit)
    {
        return limit != null && !string.Equals(limit.CustomDisplayPercentText, "--", StringComparison.Ordinal);
    }

    internal sealed record TargetLimits(
        RecommendationTargetKey TargetKey,
        UsageLimitInfo? FiveHourLimit,
        UsageLimitInfo? LongTermLimit,
        double CycleDays);

    internal static IEnumerable<TargetLimits> ExtractTargets(AiUsageItem item)
    {
        switch (item.ServiceType)
        {
            case AiServiceType.Gemini:
            {
                if (IsLimitValid(item.PrimaryLimit))
                {
                    var (fh, lt) = SplitFiveHourAndLongTerm(item.PrimaryLimit, item.SecondaryLimit);
                    if (fh != null || lt != null)
                    {
                        yield return new TargetLimits(RecommendationTargetKey.AntigravityGemini, fh, lt, 7.0);
                    }
                }

                if (item.HasExternalLimits && (IsLimitValid(item.ExternalFiveHourLimit) || IsLimitValid(item.ExternalWeeklyLimit)))
                {
                    yield return new TargetLimits(
                        RecommendationTargetKey.AntigravityExternal,
                        IsLimitValid(item.ExternalFiveHourLimit) ? item.ExternalFiveHourLimit : null,
                        IsLimitValid(item.ExternalWeeklyLimit) ? item.ExternalWeeklyLimit : null,
                        7.0);
                }
                break;
            }
            case AiServiceType.Claude:
            {
                if (IsLimitValid(item.PrimaryLimit))
                {
                    var (fh, lt) = SplitFiveHourAndLongTerm(item.PrimaryLimit, item.SecondaryLimit);
                    yield return new TargetLimits(RecommendationTargetKey.Claude, fh, lt, 7.0);
                }
                break;
            }
            case AiServiceType.Grok:
            {
                if (IsLimitValid(item.PrimaryLimit))
                {
                    yield return new TargetLimits(RecommendationTargetKey.Grok, null, item.PrimaryLimit, 7.0);
                }
                break;
            }
            case AiServiceType.GPT:
            {
                if (IsLimitValid(item.PrimaryLimit))
                {
                    var (fh, lt) = SplitFiveHourAndLongTerm(item.PrimaryLimit, item.SecondaryLimit);
                    yield return new TargetLimits(RecommendationTargetKey.GPT, fh, lt, 7.0);
                }
                break;
            }
            case AiServiceType.Copilot:
            {
                if (IsLimitValid(item.PrimaryLimit))
                {
                    yield return new TargetLimits(RecommendationTargetKey.Copilot, null, item.PrimaryLimit, 30.0);
                }
                break;
            }
        }
    }

    private static (UsageLimitInfo? FiveHour, UsageLimitInfo? LongTerm) SplitFiveHourAndLongTerm(
        UsageLimitInfo primary, UsageLimitInfo? secondary)
    {
        UsageLimitInfo? fh = null;
        UsageLimitInfo? lt = null;

        if (primary.Title.Contains("5時間"))
        {
            fh = primary;
            if (IsLimitValid(secondary)) lt = secondary;
        }
        else if (IsLimitValid(secondary) && secondary!.Title.Contains("5時間"))
        {
            fh = secondary;
            lt = primary;
        }
        else
        {
            lt = primary;
        }

        return (fh, lt);
    }

    private static (RecommendationCandidate? Candidate, double? LongTermDaysLeft) ScoreTarget(
        TargetLimits target,
        AiUsageItem item,
        RecommendationTargetConfig config,
        RecommendationSettings settings,
        DateTime now,
        UsagePaceProfile? pace,
        bool isPreviousTop)
    {
        double? fhRemaining = target.FiveHourLimit?.RemainingPercent;
        double? ltRemaining = target.LongTermLimit?.RemainingPercent;

        // どちらかの枠が 0% (枯渇) の場合は候補外
        if ((fhRemaining.HasValue && fhRemaining.Value <= 0.0) ||
            (ltRemaining.HasValue && ltRemaining.Value <= 0.0))
        {
            return (null, null);
        }

        // リセットまでの残り時間・日数
        double? ltDaysLeft = ResolveDaysRemaining(target.LongTermLimit, target.CycleDays, now);
        double? fhHoursLeft = ResolveHoursRemaining(target.FiveHourLimit, now);

        // --- リセット間近の「温存解除（使い切りモード）」判定 ---
        // 1) 週次/月次のリセットまで24時間以内 → 週次・5hともに温存解除して使い切る
        bool isLongTermResetImminent = ltDaysLeft.HasValue && ltDaysLeft.Value <= 1.0;
        // 2) 週次/月次のリセットまで48時間以内かつ残量40%以上 → 5hを温存していると週次が余るため5h温存を解除
        bool isLongTermSurplusBurnMode = ltDaysLeft.HasValue && ltDaysLeft.Value <= 2.0 &&
            ltRemaining.HasValue && ltRemaining.Value >= 40.0;
        // 2') 学習した比率から、5時間枠の上限により週次を使い切れないと分かった場合は3日前から解除する
        var capacity = UsageForecast.Create(pace, fhRemaining, ltRemaining, 0, 0,
            settings.FiveHourReservePercent, fhHoursLeft, ltDaysLeft);
        isLongTermSurplusBurnMode |= ltDaysLeft is <= 3.0 && capacity.UnusablePercent >= 10.0 && capacity.RatioConfidence >= 0.5;
        // 3) 5時間枠のリセットまで1時間以内 → まもなく100%に戻るため5h温存を解除して使い切る
        bool isFiveHourResetImminent = fhHoursLeft.HasValue && fhHoursLeft.Value <= 1.0;

        bool wasFhBelowReserve = fhRemaining.HasValue && fhRemaining.Value <= settings.FiveHourReservePercent;
        bool wasLtBelowReserve = ltRemaining.HasValue && ltRemaining.Value <= settings.WeeklyReservePercent;

        bool fhReserveReleased = wasFhBelowReserve && (isLongTermResetImminent || isLongTermSurplusBurnMode || isFiveHourResetImminent);
        bool ltReserveReleased = wasLtBelowReserve && isLongTermResetImminent;

        bool fhReserved = wasFhBelowReserve && !fhReserveReleased;
        bool ltReserved = wasLtBelowReserve && !ltReserveReleased;
        bool isReserveZone = fhReserved || ltReserved;

        // 温存を解除した枠は 0% まで、それ以外は温存ラインまでを使える量とみなす
        var forecast = UsageForecast.Create(pace, fhRemaining, ltRemaining,
            fhReserveReleased ? 0.0 : settings.FiveHourReservePercent,
            ltReserveReleased || isLongTermResetImminent ? 0.0 : settings.WeeklyReservePercent,
            settings.FiveHourReservePercent, fhHoursLeft, ltDaysLeft);

        // 1. ステージベース点: 快適（または使い切りモードで温存解除中）なら +1000、温存ゾーンは +0
        double score = isReserveZone ? 0.0 : 1000.0;

        // 2. ユーザー優先度点（使いたいAIをまず使う。リセット日の近さより優先度を重く見るが、使い過ぎ・リセット直前の余りでは下位が追い抜ける）
        score += GetPriorityPoints(config.Priority, settings.PriorityWeight);

        // 3. リセット近接優先スコア（賞味期限が近い枠から順に使い、遠い枠は後ろに温存する中核ロジック）
        double paceRatio = 1.0;
        bool isImminentBurnUp = false;
        if (ltRemaining.HasValue)
        {
            double effectiveDays = Math.Clamp(ltDaysLeft ?? (target.CycleDays * 0.5), 0.1, target.CycleDays);

            // 経過率: 0.0 (リセット直後で一番遠い) ～ 1.0 (リセット直前で一番近い)
            double closeness = Math.Clamp(1.0 - (effectiveDays / target.CycleDays), 0.0, 1.0);
            // 残量が極端に少ない時より、しっかり残っている枠の方が「使い切る価値」が高い
            double amountFactor = Math.Clamp(ltRemaining.Value / 30.0, 0.35, 1.0);
            score += closeness * 70.0 * amountFactor;

            // リセットまでに消化すべき日次ペース vs 標準ペース（週次14.3%/日, 月次3.33%/日）
            double expectedDaily = 100.0 / target.CycleDays;
            double dailyRequired = ltRemaining.Value / Math.Max(0.25, effectiveDays);
            paceRatio = dailyRequired / expectedDaily;

            // そのままでは使い切れず余る → 強い消化ブースト (最大 +35点) / 消費ペースが速め → 少し抑えて温存 (最大 -30点)
            double pacePoints = paceRatio >= 1.0
                ? Math.Min(35.0, (paceRatio - 1.0) * 20.0)
                : -Math.Min(30.0, (1.0 - paceRatio) * 35.0);
            // 普段の使用量を学習していれば、均等ペースではなく実際の使い方から見た余り・不足で補正する
            score += forecast.BlendPacePoints(pacePoints, ltRemaining.Value, effectiveDays, closeness);
            score += forecast.UnusableBonus;

            // リセットまで24時間以内で15%以上残っている場合は「使い切り緊急ブースト」
            if (isLongTermResetImminent && ltRemaining.Value >= 15.0)
            {
                score += 20.0;
                isImminentBurnUp = true;
            }
        }

        // 4. 5時間枠の扱い
        bool isFiveHourActive = false;
        if (fhRemaining.HasValue)
        {
            // 5時間枠のリセットが1時間以内なら、回復直前の使い切りボーナス
            if (isFiveHourResetImminent && !ltReserved)
            {
                score += 25.0;
            }
            else
            {
                // 再生資源ボーナス（同条件なら5h回復枠を少し優先）
                score += 8.0;
            }

            double reserve = settings.FiveHourReservePercent;
            double fhMargin = Math.Clamp((fhRemaining.Value - reserve) / Math.Max(1.0, 100.0 - reserve), 0.0, 1.0);
            score += fhMargin * 8.0;

            // 100%未満（実際に消費が始まっている）かつ温存ライン+15%以上余裕があるなら同じ枠を優先継続
            bool timerStarted = fhRemaining.Value < 100.0;
            if (timerStarted && fhRemaining.Value >= reserve + 15.0)
            {
                score += 5.0;
                isFiveHourActive = true;
            }
        }

        // 5. リセットチケットの有効期限が間近（3日以内）なら軽く加点
        bool hasUrgentResetCredit = item.ResetCredits.Any(c => c.IsUrgent);
        if (hasUrgentResetCredit)
        {
            score += 15.0;
        }

        // 6. 消費が速くすぐ使い切ってしまうAIは、作業の途中で止まるため減点 (最大 -45点)
        if (!isReserveZone)
        {
            score -= forecast.ContinuityPenalty;
            if (isPreviousTop) score += PreviousTopBonus;
        }

        var (quotaSummary, statusNote, shortReason, detailReason) = BuildReasons(
            target, config.Priority, fhRemaining, ltRemaining, ltDaysLeft, fhHoursLeft,
            fhReserved, ltReserved, fhReserveReleased, ltReserveReleased,
            isImminentBurnUp, isLongTermSurplusBurnMode, isFiveHourResetImminent,
            isFiveHourActive, hasUrgentResetCredit, forecast);

        var (cardTitle, subBadge) = SplitTitleAndSubBadge(target.TargetKey);

        return (new RecommendationCandidate
        {
            TargetKey = target.TargetKey,
            ServiceType = RecommendationSettings.GetServiceType(target.TargetKey),
            AntigravityMode = RecommendationSettings.GetAntigravityMode(target.TargetKey),
            DisplayName = RecommendationSettings.GetDisplayName(target.TargetKey),
            CardTitle = cardTitle,
            SubBadge = subBadge,
            QuotaSummary = quotaSummary,
            Quotas = GetQuotas(target),
            StatusReason = GetStatusReason(statusNote, ltDaysLeft),
            ResetNote = ltDaysLeft.HasValue ? $"{(target.CycleDays >= 28.0 ? "月次" : "週次")}リセットまで{FormatDaysShort(ltDaysLeft.Value)}" : "",
            StatusNote = statusNote,
            Score = Math.Round(score, 2),
            IsReserveZone = isReserveZone,
            StopsAtReserve = forecast.StopsAtReserve,
            RunwayHours = forecast.HasReliableRunway && !isReserveZone ? forecast.RunwayHours : null,
            ShortReason = shortReason,
            DetailReason = detailReason
        }, ltDaysLeft);
    }

    private const string FiveHourLabel = "5時間";

    /// <summary>広いパネルではリセットまでの日数を別の行に出すため、短縮表記の「残○日」を除いた理由だけにする。</summary>
    private static string GetStatusReason(string statusNote, double? daysLeft)
    {
        if (!daysLeft.HasValue) return statusNote;
        var reason = statusNote.Replace($"残{FormatDaysShort(daysLeft.Value)}", "").Trim('・');
        return reason.Length > 0 ? reason : "バランス良好";
    }

    private static List<RecommendationQuota> GetQuotas(TargetLimits target)
    {
        var quotas = new List<RecommendationQuota>();
        if (target.FiveHourLimit != null) quotas.Add(new(FiveHourLabel, target.FiveHourLimit.RemainingPercent));
        if (target.LongTermLimit != null) quotas.Add(new(target.CycleDays >= 28.0 ? "月次" : "週次", target.LongTermLimit.RemainingPercent));
        return quotas;
    }

    // 5時間枠の稼働中ボーナスと同程度。僅差の入れ替わりだけを防ぎ、優先度1段階 (12.5点以上) の差は覆さない。
    private const double PreviousTopBonus = 6.0;

    /// <summary>
    /// 優先度による加点。優先度の効き方 (PriorityWeight) によって1段階あたりの重みが変わる。
    ///
    /// 【強め】1段階30点 (高120 / やや高90 / 中60 / やや低30 / 低0)
    /// 使いたい(優先度の高い)AIをまず使い、そのAIを使い過ぎると十分な開発を続けられなくなる時だけ下位のAIへ回す。
    /// - 1段階の差(30点)は、週次の消費ペースが速すぎる時の最大減点(-30点)と釣り合う → 使い過ぎ時は1段下と交代し始める
    /// - リセット日の近さ(最大+70点)と余りの消化ブースト(最大+35点)は残すため、リセット直前に大量に余っている下位の枠は追い抜ける
    ///
    /// 【控えめ】高60 / やや高47.5 / 中35 / やや低17.5 / 低0 (従来の配分)
    /// リセット日の近さが優先度と同程度に効くため、リセットが2日ほど早い枠は1段階上の枠を追い抜く。
    ///
    /// どちらの効き方でも、温存ライン以下は基本点(+1000)が消えるため、優先度に関係なく次のAIへ回る。
    /// </summary>
    internal static double GetPriorityPoints(RecommendationPriority priority, RecommendationPriorityWeight weight) => weight switch
    {
        RecommendationPriorityWeight.Mild => priority switch
        {
            RecommendationPriority.High => 60.0,
            RecommendationPriority.MediumHigh => 47.5,
            RecommendationPriority.Medium => 35.0,
            RecommendationPriority.MediumLow => 17.5,
            _ => 0.0
        },
        _ => priority switch
        {
            RecommendationPriority.High => 120.0,
            RecommendationPriority.MediumHigh => 90.0,
            RecommendationPriority.Medium => 60.0,
            RecommendationPriority.MediumLow => 30.0,
            _ => 0.0
        }
    };

    private static (string QuotaSummary, string StatusNote, string ShortReason, string DetailReason) BuildReasons(
        TargetLimits target,
        RecommendationPriority priority,
        double? fhRemaining,
        double? ltRemaining,
        double? ltDaysLeft,
        double? fhHoursLeft,
        bool fhReserved,
        bool ltReserved,
        bool fhReserveReleased,
        bool ltReserveReleased,
        bool isImminentBurnUp,
        bool isLongTermSurplusBurnMode,
        bool isFiveHourResetImminent,
        bool isFiveHourActive,
        bool hasUrgentResetCredit,
        UsageForecast forecast)
    {
        var longLabel = target.CycleDays >= 28.0 ? "月次" : "週次";
        var parts = new List<string>();
        if (fhRemaining.HasValue)
        {
            parts.Add($"5h {fhRemaining.Value:F0}%");
        }
        if (ltRemaining.HasValue)
        {
            parts.Add($"{longLabel} {ltRemaining.Value:F0}%");
        }

        string statusNote;
        if (fhReserved)
        {
            statusNote = "5h温存ライン到達";
        }
        else if (ltReserved)
        {
            statusNote = $"{longLabel}温存ライン到達";
        }
        else if (fhReserveReleased || ltReserveReleased)
        {
            statusNote = isFiveHourResetImminent && !isImminentBurnUp && !isLongTermSurplusBurnMode
                ? $"5hまもなく回復・使い切り可"
                : $"残{FormatDaysShort(ltDaysLeft ?? 0.5)}・温存解除で使い切り推奨";
        }
        else if (isImminentBurnUp && ltDaysLeft.HasValue)
        {
            statusNote = $"残{FormatDaysShort(ltDaysLeft.Value)}・使い切り推奨";
        }
        else if (isFiveHourResetImminent && fhHoursLeft.HasValue)
        {
            var mins = Math.Max(1, (int)Math.Round(fhHoursLeft.Value * 60.0));
            statusNote = $"5hあと{mins}分で回復・使い切り可";
        }
        else if (isLongTermSurplusBurnMode && ltDaysLeft.HasValue)
        {
            statusNote = $"残{FormatDaysShort(ltDaysLeft.Value)}・優先消化";
        }
        else if (forecast.HasReliableRunway && forecast.RunwayHours < 1.5)
        {
            // カードのペースメーターは0%までの時間を示すため、温存ラインまでの時間であることを明記して区別する。
            var runwayText = $"{(forecast.StopsAtReserve ? "温存まで" : "あと")}約{FormatRunway(forecast.RunwayHours!.Value)}";
            statusNote = ltDaysLeft.HasValue ? $"{runwayText}・残{FormatDaysShort(ltDaysLeft.Value)}" : runwayText;
        }
        else if (ltDaysLeft.HasValue && ltDaysLeft.Value <= 3.0)
        {
            statusNote = $"残{FormatDaysShort(ltDaysLeft.Value)}・リセット近";
        }
        else if (hasUrgentResetCredit)
        {
            statusNote = "リセット権期限間近";
        }
        else if (isFiveHourActive)
        {
            statusNote = ltDaysLeft.HasValue ? $"5h枠稼働中・残{FormatDaysShort(ltDaysLeft.Value)}" : "5h枠稼働中";
        }
        else if (!fhRemaining.HasValue)
        {
            statusNote = ltDaysLeft.HasValue ? $"5h制限なし・残{FormatDaysShort(ltDaysLeft.Value)}" : "5h制限なし";
        }
        else if (priority == RecommendationPriority.Low)
        {
            statusNote = "メイン枠の代替候補";
        }
        else
        {
            statusNote = ltDaysLeft.HasValue ? $"残{FormatDaysShort(ltDaysLeft.Value)}" : "バランス良好";
        }

        string quotaSummary = parts.Count > 0 ? string.Join(" / ", parts) : "";
        string shortReason = parts.Count > 0
            ? $"{quotaSummary}・{statusNote}"
            : statusNote;

        string priorityLabel = priority switch
        {
            RecommendationPriority.High => "優先度:高",
            RecommendationPriority.MediumHigh => "優先度:やや高",
            RecommendationPriority.Medium => "優先度:中",
            RecommendationPriority.MediumLow => "優先度:やや低",
            _ => "優先度:低"
        };
        string detailReason = $"{shortReason} ({priorityLabel})";
        if (forecast.HasReliableRunway && !fhReserved && !ltReserved)
        {
            detailReason += $"\n{(forecast.StopsAtReserve ? "温存ラインまで" : "使い切るまで")}: 約{FormatRunway(forecast.RunwayHours!.Value)} (最近の消費ペースから)";
        }
        if (forecast.ProjectedLeftoverPercent.HasValue && forecast.DailyConfidence >= 0.2)
        {
            double leftover = forecast.ProjectedLeftoverPercent.Value;
            detailReason += leftover >= 0
                ? $"\n{longLabel}の見込み: 普段どおりならリセット時に約{leftover:F0}%余り"
                : $"\n{longLabel}の見込み: 普段どおりならリセット前に不足";
        }
        return (quotaSummary, statusNote, shortReason, detailReason);
    }

    private static (string CardTitle, string SubBadge) SplitTitleAndSubBadge(RecommendationTargetKey key) => key switch
    {
        RecommendationTargetKey.AntigravityGemini => ("Antigravity", "Gemini"),
        RecommendationTargetKey.AntigravityExternal => ("Antigravity", "外部"),
        RecommendationTargetKey.Claude => ("Claude", ""),
        RecommendationTargetKey.Grok => ("Grok", ""),
        RecommendationTargetKey.GPT => ("GPT/Codex", ""),
        RecommendationTargetKey.Copilot => ("Copilot", ""),
        _ => (RecommendationSettings.GetDisplayName(key), "")
    };

    /// <summary>
    /// 右下カードの次点欄用の短縮名。Antigravity は AGY と略し、どの枠かを括弧で添える。
    /// </summary>
    private static string GetCompactTargetLabel(RecommendationTargetKey key) => key switch
    {
        RecommendationTargetKey.AntigravityGemini => "AGY(Gemini)",
        RecommendationTargetKey.AntigravityExternal => "AGY(外部)",
        RecommendationTargetKey.Claude => "Claude",
        RecommendationTargetKey.GPT => "GPT",
        RecommendationTargetKey.Grok => "Grok",
        RecommendationTargetKey.Copilot => "Copilot",
        _ => RecommendationSettings.GetDisplayName(key)
    };

    internal static string FormatRunway(double hours) => hours switch
    {
        < 1.0 => $"{Math.Max(5, (int)Math.Round(hours * 12.0) * 5)}分",
        < 9.95 => $"{hours:F1}時間",
        _ => $"{hours:F0}時間"
    };

    private static string FormatDaysShort(double days)
    {
        if (days < 1.0)
        {
            var hours = Math.Max(1, (int)Math.Round(days * 24.0));
            return $"{hours}時間";
        }
        return $"{days:F1}日";
    }

    internal static double? ResolveDaysRemaining(UsageLimitInfo? limit, double cycleDays, DateTime now)
    {
        if (limit == null) return null;

        DateTime? resetAt = limit.ResetAt ?? TryInferResetAtFromText(limit.ResetTimeText, now);
        if (!resetAt.HasValue) return null;

        var diff = resetAt.Value - now;
        if (diff.TotalMinutes <= 0) return 0.1;
        return Math.Min(cycleDays, diff.TotalDays);
    }

    internal static double? ResolveHoursRemaining(UsageLimitInfo? limit, DateTime now)
    {
        if (limit == null) return null;

        DateTime? resetAt = limit.ResetAt ?? TryInferResetAtFromText(limit.ResetTimeText, now);
        if (!resetAt.HasValue) return null;

        var diff = resetAt.Value - now;
        if (diff.TotalMinutes <= 0) return null;
        return diff.TotalHours;
    }

    private static DateTime? TryInferResetAtFromText(string? resetText, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(resetText)) return null;

        var slashIdx = resetText.IndexOf(" / ", StringComparison.Ordinal);
        var text = slashIdx >= 0 ? resetText[(slashIdx + 3)..] : resetText;

        var mdMatch = MonthDayTimePattern.Match(text);
        if (mdMatch.Success &&
            int.TryParse(mdMatch.Groups["month"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var month) &&
            int.TryParse(mdMatch.Groups["day"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var day) &&
            int.TryParse(mdMatch.Groups["hour"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hour) &&
            int.TryParse(mdMatch.Groups["minute"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minute))
        {
            try
            {
                var candidate = new DateTime(now.Year, month, day, hour, minute, 0, DateTimeKind.Local);
                if (candidate < now.AddDays(-60))
                {
                    candidate = new DateTime(now.Year + 1, month, day, hour, minute, 0, DateTimeKind.Local);
                }
                return candidate;
            }
            catch { }
        }

        var timeMatch = TimeOnlyPattern.Match(text);
        if (timeMatch.Success &&
            int.TryParse(timeMatch.Groups["hour"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var th) &&
            int.TryParse(timeMatch.Groups["minute"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tm) &&
            th is >= 0 and <= 23 && tm is >= 0 and <= 59)
        {
            var candidate = new DateTime(now.Year, now.Month, now.Day, th, tm, 0, DateTimeKind.Local);
            if (candidate < now) candidate = candidate.AddDays(1);
            return candidate;
        }

        return null;
    }

    private static string GetShortSubName(RecommendationTargetKey key) => key switch
    {
        RecommendationTargetKey.AntigravityGemini => "Gemini",
        RecommendationTargetKey.AntigravityExternal => "外部",
        _ => RecommendationSettings.GetDisplayName(key)
    };
}
