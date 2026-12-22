using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using AIUsageChecker.Controls;
using AIUsageChecker.Models;
using AIUsageChecker.Services;

namespace AIUsageChecker.RegressionTests;

internal static class UsagePaceTests
{
    private static readonly DateTime Now = new(2026, 11, 20, 12, 0, 0, DateTimeKind.Local);

    public static IEnumerable<TestCase> GetCases()
    {
        yield return new("消費ペース: 作業中の速度と5時間枠・週次枠の比率を履歴から学習", LearnsRateAndRatio);
        yield return new("消費ペース: 一度だけの急な消費や、今だけ速い消費に振り回されない", ResistsOutliers);
        yield return new("消費ペース: リセット・アプリ停止・サーバー側の補正を消費と誤認しない", IgnoresResetsAndGaps);
        yield return new("消費ペース: 同じ残量は1件にまとめ、保存・再読込・破損ファイルでも動作", CompactsAndPersists);
        yield return new("消費ペース: 取得失敗中の前回値と未契約のAIは記録しない", SkipsStaleValues);
        yield return new("おすすめ最適化: 消費が速くすぐ尽きるAIより、続けて使えるAIを優先し引き継ぎ先を案内", FastBurnerYields);
        yield return new("おすすめ最適化: まもなく回復するなら消費が速くても減点しない", NearResetIsNotPenalized);
        yield return new("おすすめ最適化: 普段の使用量から余る見込みの枠を加点し、不足する枠を抑える", UsesProjectedLeftover);
        yield return new("おすすめ最適化: 5時間枠の上限で使い切れない週次枠は早めに消化へ回す", BurnsUnusableWeeklyEarly);
        yield return new("おすすめ最適化: 僅差では直前の1位を維持し、優先度の差は覆さない", KeepsPreviousTopOnNearTie);
        yield return new("おすすめ最適化: 履歴がなければ従来の点数と一致", NoHistoryKeepsScores);
        yield return new("速度計: 使い始めから今の速度を示し、使い終わると0へ戻る", SpeedFollowsCurrentUse);
        yield return new("速度計: 今の速度・普段の速さで使える時間・先に尽きる枠を表示", SpeedMeterShowsRateAndRunway);
        yield return new("速度計: 記録なしは0を示し、枯渇・未契約・記録不足を区別", SpeedMeterHandlesMissingData);
        yield return new("速度計: 週次・月次枠は1日平均で示し、使い始めや日時不明でも誤解させない", SpeedMeterShowsDailyAverage);
        yield return new("速度計: 表示した時に針が一度振り切ってから、今の速度で止まる", GaugeSweepsOnStartUp);
        yield return new("速度計: Antigravityは表示中の枠に合わせて切り替わる", SpeedMeterFollowsCardMode);
        yield return new("自動更新: 使用中は3分、通常は5分、動きのないAntigravityと未契約は15分間隔", PlannerIntervals);
        yield return new("自動更新: 取得に失敗したら、しばらく間隔を短くしない", PlannerBacksOffAfterError);
        yield return new("自動更新: リセット時刻を過ぎたら間隔を待たず1回だけ取得", PlannerReset);
        yield return new("CLI確認: npmレジストリの応答から最新版を読み、不正な応答は無視", ParsesDistTags);
    }

    /// <summary>5分ごとの取得を再現し、1回の作業 (perStep% × steps) を記録する。</summary>
    private static (double FiveHour, double LongTerm) RecordWork(UsageHistoryService history, RecommendationTargetKey key,
        DateTime start, double perStep, int steps, double ratio, double longTerm)
    {
        double fiveHour = 100;
        for (int i = 0; i <= steps; i++)
        {
            if (i > 0) { fiveHour -= perStep; longTerm -= perStep * ratio; }
            history.Record(key, new UsageSample(start.AddMinutes(i * 5), start.AddMinutes(i * 5), fiveHour, longTerm,
                start.AddHours(5), Now.AddDays(4)));
        }
        return (fiveHour, longTerm);
    }

    private static UsagePaceProfile Profile(UsageHistoryService history, RecommendationTargetKey key, DateTime? now = null) =>
        history.GetProfiles(now ?? Now)[key];

    private static void Near(double expected, double? actual, double tolerance, string message) =>
        Check.True(actual.HasValue && Math.Abs(actual.Value - expected) <= tolerance, $"{message} (期待: {expected}±{tolerance}, 実際: {actual})");

    private static Task LearnsRateAndRatio()
    {
        using var temp = new TemporaryDirectory();
        var history = new UsageHistoryService(temp.FilePath("history.json"));
        double weekly = 100;
        // 1時間に60%減る作業を3日続ける (5分で5% × 10回)
        foreach (int day in new[] { 3, 2, 1 })
            weekly = RecordWork(history, RecommendationTargetKey.GPT, Now.AddDays(-day), 5, 10, 0.15, weekly).LongTerm;

        var pace = Profile(history, RecommendationTargetKey.GPT);
        Near(60, pace.FiveHourPerHour, 1, "5時間枠の速度が正しくありません");
        Near(0.15, pace.LongTermPerFiveHour, 0.005, "週次との比率が正しくありません");
        Near(9, pace.LongTermPerHour, 0.5, "週次の速度が比率から求められていません");
        Near(7.5, pace.LongTermPerDay, 0.3, "1日あたりの消費が正しくありません");
        Check.True(pace.FiveHourConfidence is > 0.5 and < 0.9, $"3回分の信頼度が想定外です: {pace.FiveHourConfidence}");
        Check.True(pace.DailyConfidence < 0.4, "3日分しかないのに1日あたりの消費を信頼しすぎています");
        // しばらく使っていなければ、古い傾向への信頼度は下がる
        Check.True(Profile(history, RecommendationTargetKey.GPT, Now.AddDays(10)).FiveHourConfidence < pace.FiveHourConfidence / 1.5,
            "古い履歴の信頼度が下がっていません");
        return Task.CompletedTask;
    }

    private static Task ResistsOutliers()
    {
        using var temp = new TemporaryDirectory();
        var history = new UsageHistoryService(temp.FilePath("history.json"));
        foreach (int day in new[] { 5, 4, 3, 2 })
            RecordWork(history, RecommendationTargetKey.Claude, Now.AddDays(-day), 2, 12, 0.1, 90);
        Near(24, Profile(history, RecommendationTargetKey.Claude).FiveHourPerHour, 1, "前提: 普段の速度が正しくありません");

        // 1日前に一度だけ、5分で60%減った
        RecordWork(history, RecommendationTargetKey.Claude, Now.AddDays(-1), 60, 1, 0.1, 80);
        Near(24, Profile(history, RecommendationTargetKey.Claude).FiveHourPerHour, 1, "一度の急な消費で普段の速度が変わりました");

        // 今まさに速く使っている場合は反映するが、普段の1.5倍までに抑える
        RecordWork(history, RecommendationTargetKey.Claude, Now.AddMinutes(-20), 15, 4, 0.1, 75);
        double? active = Profile(history, RecommendationTargetKey.Claude).FiveHourPerHour;
        Check.True(active is > 30 and <= 36, $"今の消費の反映が大きすぎるか、反映されていません: {active}");
        return Task.CompletedTask;
    }

    private static Task IgnoresResetsAndGaps()
    {
        Check.Equal((0d, false), UsagePaceEstimator.Consumed(60, 61, Now.AddHours(1), Now), "小さな補正をリセットと誤認しました");
        Check.Equal((10d, true), UsagePaceEstimator.Consumed(20, 90, Now.AddMinutes(-1), Now), "リセット後の消費を数えていません");
        Check.Equal((70d, true), UsagePaceEstimator.Consumed(40, 30, Now.AddMinutes(-1), Now), "リセットをまたいだ減少を見落としました");
        Check.Equal((5d, false), UsagePaceEstimator.Consumed(100, 95, Now.AddMinutes(-1), Now), "未使用の枠の使い始めをリセットと誤認しました");

        using var temp = new TemporaryDirectory();
        var history = new UsageHistoryService(temp.FilePath("history.json"));
        void Add(DateTime at, double value) => history.Record(RecommendationTargetKey.Claude,
            new UsageSample(at, at, value, 80, Now.AddHours(3), Now.AddDays(3)));
        // 8時間アプリを止めている間に減った分は、速度が分からないため学習しない
        Add(Now.AddHours(-8), 90);
        Add(Now, 40);
        Check.True(Profile(history, RecommendationTargetKey.Claude).FiveHourPerHour == null, "アプリ停止中の減少から速度を推定しました");
        // 時計が戻った記録は無視する
        Add(Now.AddMinutes(-10), 30);
        Check.Equal(2, history.GetSamples(RecommendationTargetKey.Claude).Count, "過去の時刻の記録を追加しました");
        return Task.CompletedTask;
    }

    private static async Task CompactsAndPersists()
    {
        using var temp = new TemporaryDirectory();
        string path = temp.FilePath("history.json");
        var history = new UsageHistoryService(path);
        for (int i = 0; i < 12; i++)
        {
            var at = Now.AddMinutes(i * 5);
            history.Record(RecommendationTargetKey.Grok, new UsageSample(at, at, null, i < 10 ? 70 : 60, null, Now.AddDays(3)));
        }
        var samples = history.GetSamples(RecommendationTargetKey.Grok);
        Check.Equal(2, samples.Count, "同じ残量が1件にまとまっていません");
        Check.Equal(Now.AddMinutes(45), samples[0].LastAt, "最後に確認した時刻が更新されていません");

        history.Record(RecommendationTargetKey.Grok, new UsageSample(Now.AddDays(15), Now.AddDays(15), null, 50, null, Now.AddDays(18)));
        Check.Equal(1, history.GetSamples(RecommendationTargetKey.Grok).Count, "14日を過ぎた履歴が残っています");

        await history.SaveAsync();
        var restored = new UsageHistoryService(path).GetSamples(RecommendationTargetKey.Grok);
        Check.Equal(history.GetSamples(RecommendationTargetKey.Grok)[0], restored.Single(), "再起動後に履歴を復元できません");

        File.WriteAllText(path, "{壊れた履歴");
        Check.Equal(0, new UsageHistoryService(path).GetProfiles(Now).Count, "破損した履歴で空から再開できません");
    }

    private static Task SkipsStaleValues()
    {
        using var temp = new TemporaryDirectory();
        var history = new UsageHistoryService(temp.FilePath("history.json"));
        var item = Item(AiServiceType.Claude, 80, 90);
        item.CliInfo.HasUsageError = true;
        history.Record(item, Now);
        Check.Equal(0, history.GetProfiles(Now).Count, "取得失敗中の前回値を記録しました");
        item.CliInfo.HasUsageError = false;
        item.CliInfo.IsSubscribed = false;
        history.Record(item, Now);
        Check.Equal(0, history.GetProfiles(Now).Count, "未契約のAIを記録しました");
        item.CliInfo.IsSubscribed = true;
        history.Record(item, Now);
        Check.Equal(80d, history.GetSamples(RecommendationTargetKey.Claude).Single().FiveHour, "正常な残量を記録していません");
        return Task.CompletedTask;
    }

    private static AiUsageItem Item(AiServiceType service, double fiveHour, double weekly, double hoursLeft = 4, double daysLeft = 4) => new()
    {
        ServiceType = service,
        DisplayName = service.ToString(),
        IsDataLoaded = true,
        CliInfo = new CliInfo { IsInstalled = true, IsLoggedIn = true, IsSubscribed = true, IsBusy = false },
        PrimaryLimit = new UsageLimitInfo { Title = "5時間制限", RemainingPercent = fiveHour, ResetAt = Now.AddHours(hoursLeft) },
        SecondaryLimit = new UsageLimitInfo { Title = "週次制限", RemainingPercent = weekly, ResetAt = Now.AddDays(daysLeft) }
    };

    private static UsagePaceProfile Pace(double perHour, double? perDay = null, double ratio = 0.15) => new()
    {
        FiveHourPerHour = perHour, FiveHourConfidence = 0.8,
        LongTermPerFiveHour = ratio, RatioConfidence = 0.8,
        LongTermPerHour = perHour * ratio, LongTermConfidence = 0.8,
        LongTermPerDay = perDay, DailyConfidence = perDay.HasValue ? 0.7 : 0
    };

    private static RecommendationSummary Evaluate(IReadOnlyList<AiUsageItem> items, UsagePaceProfile? gpt = null,
        UsagePaceProfile? claude = null, RecommendationSettings? settings = null, RecommendationTargetKey? previousTop = null)
    {
        var paces = new Dictionary<RecommendationTargetKey, UsagePaceProfile>();
        if (gpt != null) paces[RecommendationTargetKey.GPT] = gpt;
        if (claude != null) paces[RecommendationTargetKey.Claude] = claude;
        return AiRecommendationService.EvaluateAndApply(items, settings ?? new(), Now, paces, previousTop);
    }

    private static double Score(RecommendationSummary summary, RecommendationTargetKey key) =>
        summary.RankedCandidates.Single(x => x.TargetKey == key).Score;

    private static Task FastBurnerYields()
    {
        // GPTの方が少し多く残っているが、1時間に80%減るため約25分しか持たない。Claudeは1時間に15%で2時間以上使える。
        var gpt = Item(AiServiceType.GPT, 50, 80);
        var claude = Item(AiServiceType.Claude, 48, 78);
        Check.Equal(RecommendationTargetKey.GPT, Evaluate([gpt, claude]).TopCandidate!.TargetKey, "前提: 残量だけならGPTが1位");
        var summary = Evaluate([gpt, claude], Pace(80), Pace(15));
        Check.Equal(RecommendationTargetKey.Claude, summary.TopCandidate!.TargetKey, "すぐ尽きるGPTを勧めています");

        // 優先度が1段階高くても、残りがごく短い時は譲る。十分残っている時は優先度どおりに勧める。
        var settings = new RecommendationSettings();
        settings.GetTargetConfig(RecommendationTargetKey.GPT).Priority = RecommendationPriority.MediumHigh;
        gpt.PrimaryLimit.RemainingPercent = 25;
        Check.Equal(RecommendationTargetKey.Claude, Evaluate([gpt, claude], Pace(80), Pace(15), settings).TopCandidate!.TargetKey,
            "残り10分以下のGPTが、優先度1段階の差だけで1位に残っています");
        gpt.PrimaryLimit.RemainingPercent = 95;
        summary = Evaluate([gpt, claude], Pace(80), Pace(15), settings);
        Check.Equal(RecommendationTargetKey.GPT, summary.TopCandidate!.TargetKey, "約1時間使える優先度の高いGPTまで外しています");

        Near(1.0, summary.TopCandidate.RunwayHours, 0.01, "使える時間の目安が正しくありません");
        Check.True(summary.TopStatusNote.StartsWith("温存まで約1.0時間"), $"使える時間が表示されていません: {summary.TopStatusNote}");
        Check.Equal(("温存まで約1.0時間", "週次リセットまで4.0日"), (summary.TopCandidate.StatusReason, summary.TopCandidate.ResetNote), "広いパネル用の理由とリセット日数が分かれていません");
        Check.True(summary.TopCandidate.Quotas.Select(x => $"{x.Label}{x.PercentText}").SequenceEqual(["5時間95%", "週次80%"]), "残量バーの値が正しくありません");
        Check.Equal(new RecommendationNextCandidate(2, "Claude", "5h 48%"), summary.NextCandidates.Single(), "次点の表示が正しくありません");
        Check.True(summary.HandoffText.Contains("約1.0時間") && summary.HandoffText.EndsWith("次は Claude"),
            $"使い切った後の案内がありません: {summary.HandoffText}");
        return Task.CompletedTask;
    }

    private static Task NearResetIsNotPenalized()
    {
        // 残り30%を約22分で使い切るが、5時間枠は20分後に回復する
        var gpt = Item(AiServiceType.GPT, 30, 80, hoursLeft: 0.33);
        double without = Score(Evaluate([gpt]), RecommendationTargetKey.GPT);
        double with = Score(Evaluate([gpt], Pace(80)), RecommendationTargetKey.GPT);
        Check.True(without - with < 15, $"まもなく回復するAIを大きく減点しています: {without} → {with}");
        gpt.PrimaryLimit.ResetAt = Now.AddHours(4);
        Check.True(Score(Evaluate([gpt]), RecommendationTargetKey.GPT) - Score(Evaluate([gpt], Pace(80)), RecommendationTargetKey.GPT) > 25,
            "4時間待つことになるAIを減点していません");
        return Task.CompletedTask;
    }

    private static Task UsesProjectedLeftover()
    {
        // 残量もリセット日も同じ。GPTは普段1日2%しか使わず余り、Claudeは1日30%使うため不足する。
        var gpt = Item(AiServiceType.GPT, 80, 60, daysLeft: 3);
        var claude = Item(AiServiceType.Claude, 80, 60, daysLeft: 3);
        var summary = Evaluate([claude, gpt], Pace(20, perDay: 2), Pace(20, perDay: 30));
        Check.Equal(RecommendationTargetKey.GPT, summary.TopCandidate!.TargetKey, "余る見込みの枠を優先していません");
        Check.True(gpt.RecommendationReason.Contains("約54%余り"), $"余りの見込みが表示されていません: {gpt.RecommendationReason}");
        Check.True(claude.RecommendationReason.Contains("リセット前に不足"), $"不足の見込みが表示されていません: {claude.RecommendationReason}");
        return Task.CompletedTask;
    }

    private static Task BurnsUnusableWeeklyEarly()
    {
        // 5時間枠を使い切っても週次は5%しか減らないプラン。残り2.8日で週次90%は使い切れない → 5時間枠の温存を解除する
        var claude = Item(AiServiceType.Claude, 12, 90, daysLeft: 2.8);
        Check.True(Evaluate([claude]).TopCandidate!.IsReserveZone, "前提: 学習前は温存ラインで止まる");
        var summary = Evaluate([claude], claude: Pace(10, ratio: 0.05));
        Check.True(!summary.TopCandidate!.IsReserveZone, "使い切れない週次枠があるのに5時間枠を温存しています");
        Check.True(Evaluate([claude], claude: Pace(10, ratio: 0.3)).TopCandidate!.IsReserveZone, "使い切れる週次枠まで温存を解除しました");
        return Task.CompletedTask;
    }

    private static Task KeepsPreviousTopOnNearTie()
    {
        var gpt = Item(AiServiceType.GPT, 80, 80);
        var claude = Item(AiServiceType.Claude, 78, 80);
        Check.Equal(RecommendationTargetKey.GPT, Evaluate([gpt, claude]).TopCandidate!.TargetKey, "前提: 僅差でGPTが1位");
        Check.Equal(RecommendationTargetKey.Claude, Evaluate([gpt, claude], previousTop: RecommendationTargetKey.Claude).TopCandidate!.TargetKey,
            "僅差で1位が入れ替わりました");
        var settings = new RecommendationSettings { PriorityWeight = RecommendationPriorityWeight.Mild };
        settings.GetTargetConfig(RecommendationTargetKey.GPT).Priority = RecommendationPriority.MediumHigh;
        Check.Equal(RecommendationTargetKey.GPT,
            Evaluate([gpt, claude], settings: settings, previousTop: RecommendationTargetKey.Claude).TopCandidate!.TargetKey,
            "直前の1位が優先度の差を覆しました");
        return Task.CompletedTask;
    }

    private static Task NoHistoryKeepsScores()
    {
        var items = new[] { Item(AiServiceType.GPT, 40, 70), Item(AiServiceType.Claude, 90, 30, daysLeft: 1.5) };
        var baseline = AiRecommendationService.EvaluateAndApply(items, new(), Now);
        using var temp = new TemporaryDirectory();
        var empty = AiRecommendationService.EvaluateAndApply(items, new(), Now,
            new UsageHistoryService(temp.FilePath("history.json")).GetProfiles(Now));
        foreach (var candidate in baseline.RankedCandidates)
            Check.Equal(candidate.Score, Score(empty, candidate.TargetKey), $"{candidate.DisplayName}の点数が履歴なしで変わりました");
        Check.Equal("", empty.HandoffText, "学習前に使える時間を案内しています");
        return Task.CompletedTask;
    }

    private static UsageSpeed? Speed(AiUsageItem item, RecommendationTargetKey key, UsagePaceProfile? pace)
    {
        var paces = new Dictionary<RecommendationTargetKey, UsagePaceProfile>();
        if (pace != null) paces[key] = pace;
        UsageSpeedMeter.Apply(item, paces, Now);
        return item.CardSpeed;
    }

    private static Task SpeedFollowsCurrentUse()
    {
        using var temp = new TemporaryDirectory();
        var history = new UsageHistoryService(temp.FilePath("history.json"));
        var at = Now;
        double? Add(RecommendationTargetKey key, double value, int minutes)
        {
            at = at.AddMinutes(minutes);
            bool isWeeklyOnly = key == RecommendationTargetKey.Grok;
            history.Record(key, new UsageSample(at, at, isWeeklyOnly ? null : value, isWeeklyOnly ? value : 80, Now.AddHours(4), Now.AddDays(4)));
            var pace = Profile(history, key, at);
            return isWeeklyOnly ? pace.LongTermCurrentPerHour : pace.FiveHourCurrentPerHour;
        }

        Check.Equal(null, Add(RecommendationTargetKey.GPT, 100, 0), "使う前から速度が出ています");
        Check.Equal(null, Add(RecommendationTargetKey.GPT, 100, 5), "使っていないのに速度が出ています");
        Near(60, Add(RecommendationTargetKey.GPT, 95, 5), 0.1, "使い始めの5分で速度が出ません");
        Near(60, Add(RecommendationTargetKey.GPT, 90, 5), 0.1, "一定の速さで使っているのに速度が変わりました");
        Near(120, Add(RecommendationTargetKey.GPT, 70, 5), 0.1, "直近15分の速さになっていません");
        // 使い終わると15分かけて0へ戻り、それ以上は前の速度を残さない
        double? first = Add(RecommendationTargetKey.GPT, 70, 5), second = Add(RecommendationTargetKey.GPT, 70, 5);
        Check.True(first < 120 && second < first && second > 0, $"使い終わった後に速度が下がっていません: {first} → {second}");
        Check.Equal(null, Add(RecommendationTargetKey.GPT, 70, 5), "使い終わって15分たっても速度が0に戻りません");

        // 取得が止まっている間は、前の速度を「今」として出し続けない
        Add(RecommendationTargetKey.Claude, 100, 0);
        Check.True(Add(RecommendationTargetKey.Claude, 90, 5) > 0, "前提: 使用中の速度が出ていません");
        Check.Equal(null, Profile(history, RecommendationTargetKey.Claude, at.AddMinutes(40)).FiveHourCurrentPerHour, "取得が止まっているのに速度が残っています");

        // 週次枠は20分に1%しか減らなくても、使っている間に0へ戻らない
        Add(RecommendationTargetKey.Grok, 60, 0);
        for (int i = 1; i <= 12; i++)
        {
            double? speed = Add(RecommendationTargetKey.Grok, 60 - i / 4, 5);
            if (i >= 4) Check.True(speed is >= 1.5 and <= 6, $"週次枠の速度が安定していません: {i * 5}分で{speed}");
        }
        return Task.CompletedTask;
    }

    private static Task SpeedMeterShowsRateAndRunway()
    {
        // 残り50%を普段60%/時で使う → 50分。温存ラインではなく0%までの時間を示す
        var gpt = Item(AiServiceType.GPT, 50, 80, hoursLeft: 4);
        var fast = Speed(gpt, RecommendationTargetKey.GPT, Pace(60, ratio: 0.15) with { FiveHourCurrentPerHour = 80 })!;
        Check.Equal(("80", "5時間枠", new SpeedReadout("週次平均", "6.7", "%/日"), new SpeedReadout("残り", "50", "分"), 60d, true),
            (fast.RateText, fast.WindowLabel, fast.Sub, fast.Range, fast.TypicalPerHour, fast.IsInUse), "使用中の表示が正しくありません");
        Check.True(fast.ToolTip.Contains("約80%減る速さ（速い）") && fast.ToolTip.Contains("約15分で0に戻ります") && fast.ToolTip.Contains("1日平均6.7%使用。残り4.0日で使い切るなら1日約20%") && fast.ToolTip.Contains("約50分で5時間枠がなくなる"),
            $"詳細が正しくありません: {fast.ToolTip}");
        Check.True(fast.GaugeValue > fast.TypicalGaugeValue && fast.GaugeValue < 100, "速さが針の位置に反映されていません");
        Check.Equal(100d, UsageGaugeScale.ToGauge(300), "メーターの上限を超えています");

        // 使っていなければ針は0。残り時間は普段の速さから分かるため残す
        var idle = Speed(gpt, RecommendationTargetKey.GPT, Pace(60))!;
        Check.Equal(("0", 0d, "6.7", "50", false), (idle.RateText, idle.GaugeValue, idle.Sub.Value, idle.Range.Value, idle.IsInUse), "使っていない時の表示が正しくありません");

        // 5時間枠より週次枠が先に尽きる場合は、週次枠の時間を示す
        gpt.SecondaryLimit!.RemainingPercent = 3;
        var weekly = Speed(gpt, RecommendationTargetKey.GPT, Pace(60, ratio: 0.15))!;
        Check.Equal(new SpeedReadout("残り", "20", "分"), weekly.Range, "先に尽きる週次枠の時間になっていません");
        Check.True(weekly.ToolTip.Contains("週次枠がなくなる"), $"先に尽きる枠が分かりません: {weekly.ToolTip}");

        // 10%/時なら、4時間後の回復まで残り50%で足りる
        Check.Equal(new SpeedReadout("回復まで", "余裕"), Speed(Item(AiServiceType.Claude, 50, 80, hoursLeft: 4), RecommendationTargetKey.Claude, Pace(10))!.Range,
            "回復まで足りるAIに残り時間を表示しています");

        // 5時間枠のないAIは週次枠の速度を示す
        var single = Speed(Item(AiServiceType.Grok, 60, 0, hoursLeft: 96), RecommendationTargetKey.Grok,
            new UsagePaceProfile { LongTermPerHour = 3, LongTermConfidence = 0.6, LongTermCurrentPerHour = 4 })!;
        // 3日で40%使った → 1日平均13%。残り60%を4日で使い切るには1日15%
        Check.Equal(("4.0", "週次枠", new SpeedReadout("週次平均", "13", "%/日"), new SpeedReadout("残り", "20", "時間")), (single.RateText, single.WindowLabel, single.Sub, single.Range), "週次枠だけのAIの表示が正しくありません");
        Check.True(single.ToolTip.Contains("使い切るなら1日約15%"), $"使い切る目安がありません: {single.ToolTip}");
        Check.True(single.ToolTip.Contains("約30分で0に戻ります"), $"週次枠の速度が0に戻る時間が正しくありません: {single.ToolTip}");
        return Task.CompletedTask;
    }

    private static Task SpeedMeterHandlesMissingData()
    {
        // 記録がないAIも、停車中の車と同じ0を示す。「計測中」のように待てば出ると思わせる言葉は使わない
        var gpt = Item(AiServiceType.GPT, 50, 80);
        var none = Speed(gpt, RecommendationTargetKey.GPT, null)!;
        Check.Equal(("0", 0d, new SpeedReadout("回復まで", "4.0", "時間"), (double?)null), (none.RateText, none.GaugeValue, none.Range, none.TypicalPerHour), "記録がないAIの表示が正しくありません");
        Check.True(!none.ToolTip.Contains("計測中"), "「計測中」と表示しています");

        // 記録が少ないうちも今の速度は出し、当てにならない残り時間は出さない
        var early = Speed(gpt, RecommendationTargetKey.GPT, Pace(60) with { FiveHourConfidence = 0.3, FiveHourCurrentPerHour = 45, RatioConfidence = 0.1 })!;
        Check.Equal(("45", "6.7", "回復まで", (double?)null), (early.RateText, early.Sub.Value, early.Range.Label, early.TypicalPerHour), "使い始めの表示が正しくありません");

        // 記録がなくても、右側には確かな情報を出して空けない
        Check.Equal(new SpeedReadout("残量", "満タン"), Speed(Item(AiServiceType.GPT, 100, 80), RecommendationTargetKey.GPT, null)!.Range, "未使用の枠の表示が正しくありません");
        Check.Equal(new SpeedReadout("回復まで", "3.0", "日"), Speed(Item(AiServiceType.Grok, 60, 0, hoursLeft: 72), RecommendationTargetKey.Grok, null)!.Range, "週次枠の回復までの日数が正しくありません");

        gpt.PrimaryLimit.RemainingPercent = 0;
        var exhausted = Speed(gpt, RecommendationTargetKey.GPT, Pace(60) with { FiveHourCurrentPerHour = 45 })!;
        Check.Equal(("0", new SpeedReadout("回復まで", "4.0", "時間")), (exhausted.RateText, exhausted.Range), "枯渇中の表示が正しくありません");
        gpt.SecondaryLimit!.RemainingPercent = 0;
        Check.Equal(new SpeedReadout("回復まで", "4.0", "日"), Speed(gpt, RecommendationTargetKey.GPT, Pace(60))!.Range, "週次枠も枯渇した時に、5時間枠だけの回復時刻を示しています");
        gpt.CliInfo.IsSubscribed = false;
        Check.Equal(null, Speed(gpt, RecommendationTargetKey.GPT, Pace(60)), "未契約のAIに速度計を表示しています");
        return Task.CompletedTask;
    }

    private static Task SpeedMeterShowsDailyAverage()
    {
        SpeedReadout Sub(AiServiceType type, RecommendationTargetKey key, double remaining, DateTime? resetAt)
        {
            bool isSingle = type is AiServiceType.Grok or AiServiceType.Copilot;
            var item = Item(type, isSingle ? remaining : 50, remaining);
            var limit = isSingle ? item.PrimaryLimit : item.SecondaryLimit!;
            limit.ResetAt = resetAt;
            limit.ResetTimeText = "";
            return Speed(item, key, null)!.Sub;
        }

        // リセットから5時間で3%使っても、1日14%とは引き延ばさない
        Check.Equal(new SpeedReadout("週次平均", "3.0", "%/日"), Sub(AiServiceType.Claude, RecommendationTargetKey.Claude, 97, Now.AddDays(7).AddHours(-5)), "使い始めの週次平均が過大です");
        // 桁が増える場合 (10%以上は整数、上限は100%/日)
        Check.Equal("10", Sub(AiServiceType.Claude, RecommendationTargetKey.Claude, 60, Now.AddDays(3)).Value, "2桁の週次平均が正しくありません");
        Check.Equal("100", Sub(AiServiceType.GPT, RecommendationTargetKey.GPT, 0, Now.AddDays(6.5)).Value, "1日で使い切った時の週次平均が正しくありません");
        Check.Equal(new SpeedReadout("月次平均", "2.0", "%/日"), Sub(AiServiceType.Copilot, RecommendationTargetKey.Copilot, 80, Now.AddDays(20)), "月次枠の平均が正しくありません");
        Check.Equal("0", Sub(AiServiceType.GPT, RecommendationTargetKey.GPT, 100, null).Value, "未使用の週次平均が0ではありません");
        Check.Equal("--", Sub(AiServiceType.GPT, RecommendationTargetKey.GPT, 80, null).Value, "リセット日時が不明なのに平均を出しています");
        return Task.CompletedTask;
    }

    private static Task GaugeSweepsOnStartUp()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { CheckGaugeSweep(); }
            catch (Exception ex) { failure = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(20))) throw new TimeoutException("針の動きの検証が完了しませんでした");
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        return Task.CompletedTask;
    }

    private static void CheckGaugeSweep()
    {
        var gauge = new SpeedGauge { Speed = 45, IsStandby = true };
        // アニメーションは表示中の要素でしか進まないため、画面外のウィンドウに置く (WS_POPUP | WS_VISIBLE、タスクバー非表示・非アクティブ)。
        using var source = new HwndSource(new HwndSourceParameters("gauge", 64, 33)
        {
            PositionX = -32000, PositionY = -32000,
            WindowStyle = unchecked((int)0x90000000), ExtendedWindowStyle = 0x08000080
        }) { RootVisual = gauge };
        double Needle() => (double)gauge.GetValue(SpeedGauge.NeedleProperty);
        void Wait(int milliseconds, Action? onTick = null)
        {
            var frame = new DispatcherFrame();
            var watch = Stopwatch.StartNew();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(15) };
            timer.Tick += (_, _) =>
            {
                onTick?.Invoke();
                if (watch.ElapsedMilliseconds < milliseconds) return;
                timer.Stop();
                frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }

        Wait(50);
        Check.True(gauge.IsVisible, "前提: メーターが表示されていません");
        Check.Equal(0d, Needle(), "起動中の画面が出ている間に針が動いています");

        double peak = 0;
        gauge.IsStandby = false;
        Wait(600, () => peak = Math.Max(peak, Needle()));
        // 動いている間に新しい速度が届いても、途中で止めずに最後に合わせる
        gauge.Speed = 71;
        Wait(3000, () => peak = Math.Max(peak, Needle()));
        if (SystemParameters.ClientAreaAnimation) Check.True(peak > 99, $"針が振り切れていません: {peak:F1}");
        Near(71, Needle(), 0.1, "始動後に今の速度で止まっていません");

        // 以後の更新では振り切らず、そのまま新しい速度へ動く
        peak = 0;
        gauge.Speed = 20;
        Wait(1300, () => peak = Math.Max(peak, Needle()));
        Check.True(peak < 72, $"更新のたびに針が振り切れています: {peak:F1}");
        Near(20, Needle(), 0.1, "新しい速度に合っていません");
    }

    private static Task SpeedMeterFollowsCardMode()
    {
        var gemini = Item(AiServiceType.Gemini, 80, 80);
        gemini.ExternalFiveHourLimit = new UsageLimitInfo { Title = "5時間制限 外部", RemainingPercent = 40, ResetAt = Now.AddHours(4) };
        gemini.ExternalWeeklyLimit = new UsageLimitInfo { Title = "週次制限 外部", RemainingPercent = 70, ResetAt = Now.AddDays(4) };
        gemini.HasExternalLimits = true;
        UsageSpeedMeter.Apply(gemini, new Dictionary<RecommendationTargetKey, UsagePaceProfile>
        {
            [RecommendationTargetKey.AntigravityGemini] = Pace(15) with { FiveHourCurrentPerHour = 15 },
            [RecommendationTargetKey.AntigravityExternal] = Pace(80) with { FiveHourCurrentPerHour = 80 }
        }, Now);
        Check.Equal("15", gemini.CardSpeed?.RateText, "Gemini枠の速度が表示されていません");
        var notified = new List<string?>();
        gemini.PropertyChanged += (_, e) => notified.Add(e.PropertyName);
        gemini.CycleCardMode();
        Check.True(notified.Contains(nameof(AiUsageItem.CardSpeed)), "枠の切替が速度計へ通知されていません");
        Check.Equal("80", gemini.CardSpeed?.RateText, "外部枠へ切り替えても速度が変わりません");
        gemini.IsSpeedMeterEnabled = false;
        Check.Equal(null, gemini.CardSpeed, "設定でOFFにしてもメーターが表示されています");
        gemini.IsSpeedMeterEnabled = true;
        Check.Equal("80", gemini.CardSpeed?.RateText, "ONに戻してもメーターが表示されません");
        return Task.CompletedTask;
    }

    private static Task PlannerIntervals()
    {
        AiServiceType[] services = [AiServiceType.GPT, AiServiceType.Grok, AiServiceType.Gemini, AiServiceType.Copilot];
        var planner = new UsageRefreshPlanner(TimeSpan.FromMinutes(5));
        Check.Equal(4, planner.GetDue(services, [], Now).Count, "未取得のAIを取得対象にしていません");
        var gpt = Item(AiServiceType.GPT, 90, 90);
        var gemini = Item(AiServiceType.Gemini, 90, 90);
        var copilot = Item(AiServiceType.Copilot, 100, 0);
        copilot.CliInfo.IsSubscribed = false;
        AiUsageItem[] items = [gpt, Item(AiServiceType.Grok, 90, 0), gemini, copilot];
        var at = Now;
        for (int i = 0; i < 4; i++)
        {
            at = Now.AddMinutes(i * 5);
            planner.MarkStarted(services, at);
            gpt.PrimaryLimit.RemainingPercent -= 5;
            foreach (var item in items) planner.MarkFetched(item, at);
        }
        IReadOnlyList<AiServiceType> Due(double minutes, params AiServiceType[] likelyNext) => planner.GetDue(services, likelyNext, at.AddMinutes(minutes));
        Check.Equal(0, Due(2.5).Count, "間隔より前に取得しようとしました");
        Check.True(Due(3).SequenceEqual([AiServiceType.GPT]), "使用中のAIだけを3分間隔にできていません");
        Check.True(Due(5).SequenceEqual([AiServiceType.GPT, AiServiceType.Grok]), "使っていないAIの使い始めを5分で確認していないか、重いAIを取得しています");
        Check.True(Due(5, AiServiceType.Gemini).Contains(AiServiceType.Gemini), "おすすめ上位のAIの間隔を空けています");
        Check.Equal(4, Due(15).Count, "動きのないAIを15分で取得していません");

        // Antigravityは取得が重いため、使用中でも3分にはしない
        gemini.PrimaryLimit.RemainingPercent -= 5;
        planner.MarkStarted(services, at);
        planner.MarkFetched(gemini, at);
        Check.True(!Due(3).Contains(AiServiceType.Gemini) && Due(5).Contains(AiServiceType.Gemini), "使用中のAntigravityが5分間隔ではありません");

        // 使い終わって15分たてば通常の間隔に戻り、リセットで増えただけでは使用中とみなさない
        at = at.AddMinutes(15);
        gpt.PrimaryLimit.RemainingPercent = 100;
        planner.MarkStarted(services, at);
        planner.MarkFetched(gpt, at);
        Check.True(!Due(3).Contains(AiServiceType.GPT) && Due(5).Contains(AiServiceType.GPT), "使い終わったAIの間隔が戻っていません");
        return Task.CompletedTask;
    }

    private static Task PlannerBacksOffAfterError()
    {
        var planner = new UsageRefreshPlanner(TimeSpan.FromMinutes(5));
        var claude = Item(AiServiceType.Claude, 90, 90);
        bool IsDue(DateTime from, double minutes) => planner.GetDue([AiServiceType.Claude], [], from.AddMinutes(minutes)).Count == 1;
        DateTime Fetch(double minutes, double used, bool failed = false)
        {
            var at = Now.AddMinutes(minutes);
            claude.PrimaryLimit.RemainingPercent -= used;
            claude.CliInfo.HasUsageError = failed;
            planner.MarkStarted([AiServiceType.Claude], at);
            planner.MarkFetched(claude, at);
            return at;
        }

        Fetch(0, 0);
        Check.True(IsDue(Fetch(5, 5), 3), "前提: 使用中の間隔が短くなっていません");
        var failed = Fetch(8, 0, failed: true);
        Check.True(!IsDue(failed, 3) && IsDue(failed, 5), "失敗後の再試行が5分間隔ではありません");
        var recovered = Fetch(13, 5);
        Check.True(!IsDue(recovered, 3) && IsDue(recovered, 5), "失敗から間もないのに間隔を短くしています");
        Check.True(IsDue(Fetch(70, 5), 3), "失敗から1時間たっても間隔が戻りません");
        return Task.CompletedTask;
    }

    private static Task PlannerReset()
    {
        var planner = new UsageRefreshPlanner(TimeSpan.FromMinutes(5));
        var gpt = Item(AiServiceType.GPT, 0, 90, hoursLeft: 1.0 / 60);
        planner.MarkStarted([AiServiceType.GPT], Now);
        planner.MarkFetched(gpt, Now);
        Check.Equal(0, planner.GetDue([AiServiceType.GPT], [], Now.AddSeconds(70)).Count, "リセット直後の反映待ちをしていません");
        Check.Equal(1, planner.GetDue([AiServiceType.GPT], [], Now.AddSeconds(90)).Count, "リセット後すぐに取得していません");
        // サーバーがまだ古いリセット時刻を返しても、30秒ごとに取得し続けない
        planner.MarkStarted([AiServiceType.GPT], Now.AddSeconds(90));
        planner.MarkFetched(gpt, Now.AddSeconds(90));
        Check.Equal(0, planner.GetDue([AiServiceType.GPT], [], Now.AddSeconds(120)).Count, "同じリセットで取得を繰り返しています");
        return Task.CompletedTask;
    }

    private static Task ParsesDistTags()
    {
        Check.Equal("2.1.354", CliManagerService.ParseLatestDistTag("{\"stable\":\"2.1.352\",\"latest\":\"2.1.354\"}"), "最新版を読めません");
        foreach (var invalid in new[] { "", "<html></html>", "[]", "{\"latest\":null}", "{\"next\":\"3.0.0\"}" })
            Check.Equal(null, CliManagerService.ParseLatestDistTag(invalid), $"不正な応答から最新版を返しました: {invalid}");
        return Task.CompletedTask;
    }
}
