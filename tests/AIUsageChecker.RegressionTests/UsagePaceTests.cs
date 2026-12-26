using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using AIUsageChecker.Controls;
using AIUsageChecker.Models;
using AIUsageChecker.Services;
using AIUsageChecker.ViewModels;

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
        yield return new("ペースメーター: 枠が始まってからの平均で示し、使わなければ時間とともに下がる", PaceAveragesOverWindow);
        yield return new("ペースメーター: 同じペースで使える残り時間と、先に尽きる枠を表示", PaceMeterShowsRunway);
        yield return new("ペースメーター: 週次枠が持たないペースなら、色となくなるまでの日数で知らせる", PaceMeterWarnsWeeklyOveruse);
        yield return new("ペースメーター: 週次枠は残り日数の半分以下しか持たない時に赤くし、週の後半でも知らせる", WeeklyColorFollowsDaysLeft);
        yield return new("ペースメーター: 5時間枠を使っても、使い切っても、リセットされても右側は週次枠のまま", RangeIgnoresFiveHourWindow);
        yield return new("ペースメーター: 記録がなくても全AIで同じ形に示し、枯渇・日時不明・未契約を区別", PaceMeterHandlesMissingData);
        yield return new("ペースメーター: 残量0%(EMPTY)時は針を0へ落としてペース表示を止め、時間経過で色が変わらない", PaceMeterStopsWhenFuelIsEmpty);
        yield return new("ペースメーター: 週次・月次枠は1日単位で示し、使い始めや日時不明でも誤解させない", SpeedMeterShowsDailyAverage);
        yield return new("ペースメーター: 表示した時に針が一度振り切ってから、今のペースで止まる", GaugeSweepsOnStartUp);
        yield return new("ペースメーター: Antigravityは表示中の枠に合わせて切り替わる", SpeedMeterFollowsCardMode);
        yield return new("自動更新: 使用中は3分、通常は5分、動きのないAntigravityと未契約は15分間隔", PlannerIntervals);
        yield return new("自動更新: 取得に失敗したら、しばらく間隔を短くしない", PlannerBacksOffAfterError);
        yield return new("自動更新: リセット時刻を過ぎたら間隔を待たず1回だけ取得", PlannerReset);
        yield return new("動き始めの知らせ: 取得を1回だけ早め、今までの上限より細かくは取得しない", PlannerFetchesOnceOnStart);
        yield return new("動き始めの知らせ: 同時に届いても、不正な内容や途中で切れた接続があっても受け取る", ReceivesStartSignals);
        yield return new("動き始めの知らせ: ほかのフックと設定を残して足し、元どおりに取り除く", HooksKeepOtherSettings);
        yield return new("動き始めの知らせ: 壊れた設定や未導入のツールには書き込まない", HooksSkipBrokenSettings);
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

    private static Task PaceAveragesOverWindow()
    {
        UsageSpeed At(double remaining, double elapsedHours) =>
            Speed(Item(AiServiceType.GPT, remaining, 80, hoursLeft: 5 - elapsedHours), RecommendationTargetKey.GPT, null)!;

        // 30分で20%使うと40%/h。そのまま使わなければ、1時間で20%/h、2時間で10%/hへ下がる
        Check.Equal(("40", "%/h", "5時間枠"), (At(80, 0.5).RateText, At(80, 0.5).RateUnit, At(80, 0.5).WindowLabel), "30分で20%使った時のペースが正しくありません");
        Check.Equal(("20", "10"), (At(80, 1).RateText, At(80, 2).RateText), "使わない間に、時間とともにペースが下がっていません");
        Check.True(At(80, 4.9).GaugeValue > 0, "使った後に、枠の途中で0へ戻っています");
        Check.Equal("13", At(60, 3).RateText, "3時間で40%使った時のペースが正しくありません");

        // 目安 (20%/h) の位置で色が変わり、1時間で60%使えば赤の範囲に入る
        double target = UsageGaugeScale.ToGauge(UsageGaugeScale.TargetRatio), fast = UsageGaugeScale.ToGauge(UsageGaugeScale.FastRatio);
        Near(target, At(80, 1).GaugeValue, 0.01, "20%/hが目安の位置と一致しません");
        Check.True(At(80, 2).GaugeValue < target && At(70, 1).GaugeValue > target && At(70, 1).GaugeValue < fast && At(40, 1).GaugeValue > fast,
            "ペースと色の範囲が対応していません");
        Check.True(At(80, 1).ToolTip.Contains("余裕あり") && At(70, 1).ToolTip.Contains("やや速い") && At(40, 1).ToolTip.Contains("使いすぎ"), "ペースの説明が正しくありません");
        Check.Equal(100d, UsageGaugeScale.ToGauge(30), "メーターの上限を超えています");

        // 枠が始まった直後の数%を、極端なペースと見せない
        Check.Equal("4.0", At(98, 0.05).RateText, "使い始めのペースが過大です");
        // リセット時刻を過ぎて次の取得を待つ間も、急に跳ね上がらない
        Check.Equal("16", At(20, 5.02).RateText, "リセット直後の表示が正しくありません");
        Check.True(At(20, 5.02).ToolTip.Contains("5時間枠はリセットまで持つ見込み"), "リセット直後の詳細が正しくありません");
        return Task.CompletedTask;
    }

    private static Task PaceMeterShowsRunway()
    {
        // 1時間で50%使った → 同じペースならあと1時間。記録の有無や普段の速さには左右されない
        var gpt = Item(AiServiceType.GPT, 50, 80, hoursLeft: 4);
        foreach (var pace in new[] { null, Pace(10, ratio: 0.15), Pace(90, ratio: 0.15) })
        {
            var fast = Speed(gpt, RecommendationTargetKey.GPT, pace)!;
            Check.Equal(("50", new SpeedReadout("週次平均", "6.7", "%/日"), new SpeedReadout("週次切れ", "なし"), true),
                (fast.RateText, fast.Sub, fast.Range, fast.HasUsage), "使用中の表示が正しくありません");
            Check.True(fast.ToolTip.Contains("1時間あたり平均50%（使いすぎ）") && fast.ToolTip.Contains("目安は1時間あたり20%") &&
                fast.ToolTip.Contains("約1.0時間で5時間枠がなくなる") && fast.ToolTip.Contains("1日平均6.7%使用") && fast.ToolTip.Contains("残り4.0日で使い切るなら1日約20%"),
                $"詳細が正しくありません: {fast.ToolTip}");
        }

        // 5時間枠より週次枠が先に尽きる場合は、詳細で知らせる (50%/h × 0.15 = 7.5%/h で残り3%)
        gpt.SecondaryLimit!.RemainingPercent = 3;
        var weekly = Speed(gpt, RecommendationTargetKey.GPT, Pace(60, ratio: 0.15))!;
        Check.True(weekly.ToolTip.Contains("約25分で週次枠がなくなる"), $"先に尽きる枠が分かりません: {weekly.ToolTip}");

        // 目安以下のペースなら、途中でなくならない
        Check.True(Speed(Item(AiServiceType.Claude, 70, 80, hoursLeft: 3), RecommendationTargetKey.Claude, null)!.ToolTip.Contains("5時間枠はリセットまで持つ見込み"),
            "リセットまで持つ5時間枠に残り時間を案内しています");
        Check.Equal(new SpeedReadout("残り", "余裕"), Speed(Item(AiServiceType.Grok, 80, 0, hoursLeft: 96), RecommendationTargetKey.Grok, null)!.Range,
            "リセットまで持つAIに残り時間を表示しています");

        // 5時間枠のないAIは1日あたりで示す。3日で60%使った → 20%/日、残り40%はあと2日。使い切る目安は40%÷4日
        var single = Speed(Item(AiServiceType.Grok, 40, 0, hoursLeft: 96), RecommendationTargetKey.Grok, null)!;
        Check.Equal(("20", "%/日", "週次枠", new SpeedReadout("1日目安", "10", "%/日"), new SpeedReadout("残り", "2.0", "日")),
            (single.RateText, single.RateUnit, single.WindowLabel, single.Sub, single.Range), "週次枠だけのAIの表示が正しくありません");
        Check.True(single.GaugeValue > UsageGaugeScale.ToGauge(1) && single.ToolTip.Contains("目安は1日あたり14%"), $"週次枠の目安が正しくありません: {single.ToolTip}");
        // 月次枠も、目安 (3.3%/日) どおりなら同じ位置を指す
        var monthly = Speed(Item(AiServiceType.Copilot, 50, 0, hoursLeft: 15 * 24), RecommendationTargetKey.Copilot, null)!;
        Check.Equal(("3.3", "月次枠"), (monthly.RateText, monthly.WindowLabel), "月次枠のペースが正しくありません");
        Near(UsageGaugeScale.ToGauge(1), monthly.GaugeValue, 0.01, "月次枠の目安の位置が正しくありません");
        return Task.CompletedTask;
    }

    private static Task PaceMeterWarnsWeeklyOveruse()
    {
        UsageSpeed At(double weekly, double elapsedDays, double fiveHour = 33, double hoursLeft = 1.06, UsagePaceProfile? pace = null) =>
            Speed(Item(AiServiceType.GPT, fiveHour, weekly, hoursLeft, 7 - elapsedDays), RecommendationTargetKey.GPT, pace)!;

        // 1.16日で24%使った → 21%/日。5時間枠は持っても、週次枠は残り76% ÷ 20.7 = 3.7日でなくなる (リセットは5.8日後)
        foreach (var pace in new[] { null, Pace(17, ratio: 0.15) })
        {
            var fast = At(76, 1.16, pace: pace);
            Check.Equal((new SpeedReadout("週次平均", "21", "%/日", PaceLevel.Fast), new SpeedReadout("週次切れ", "3.7", "日後", PaceLevel.Fast)), (fast.Sub, fast.Range),
                "週次枠が持たないペースなのに知らせていません");
            Check.True(fast.ToolTip.Contains("週次枠は今の平均ペースだと約3.7日後になくなり") && fast.ToolTip.Contains("1日平均21%使用（やや速い。目安は14%）") &&
                !fast.ToolTip.Contains("週次枠は今の平均ペースなら、リセットまで持つ"), $"詳細が正しくありません: {fast.ToolTip}");
        }

        // 色が付く境目は、メーターと同じ目安 (14.3%/日)
        Check.Equal((PaceLevel.Comfortable, "なし"), (At(72, 2).Sub.Level, At(72, 2).Range.Value), "14%/日を使いすぎと示しています");
        Check.Equal((PaceLevel.Fast, "日後"), (At(71, 2).Sub.Level, At(71, 2).Range.Unit), "14.5%/日を目安以下と示しています");
        // 使い始めは1日分とみなすため、色と右側の表示が食い違わない
        Check.Equal((PaceLevel.Comfortable, "なし"), (At(87, 0.1).Sub.Level, At(87, 0.1).Range.Value), "使い始めの13%で週次切れを示しています");
        // 使わずにいれば平均が下がり、元の表示に戻る
        Check.Equal((PaceLevel.Comfortable, "なし"), (At(76, 1.7).Sub.Level, At(76, 1.7).Range.Value), "平均が目安まで下がっても元に戻りません");

        // 残り1日を切ったら時間で示す。3日で90%使った → 30%/日、残り10%は8時間
        Check.Equal(new SpeedReadout("週次切れ", "8.0", "時間後", PaceLevel.Excessive), At(10, 3).Range, "1日未満を時間で示していません");
        // 週次枠のリセット日時が不明なら、持つとも持たないとも判定しない
        var item = Item(AiServiceType.GPT, 33, 76, 1.06);
        item.SecondaryLimit!.ResetAt = null;
        var unknown = Speed(item, RecommendationTargetKey.GPT, null)!;
        Check.Equal((PaceLevel.Comfortable, new SpeedReadout("週次切れ", "--")), (unknown.Sub.Level, unknown.Range), "リセット日時が不明なのに週次切れを判定しています");
        return Task.CompletedTask;
    }

    private static Task WeeklyColorFollowsDaysLeft()
    {
        // リセットまでの日数ごとの、白でいられる残量・黄になる残量・黄のままの残量・赤になる残量
        foreach (var (daysLeft, white, yellow, stillYellow, red) in new[]
        {
            (6d, 86d, 85d, 76d, 74d), (4d, 58d, 57d, 41d, 39d), (2d, 29d, 28d, 17d, 16d), (1d, 15d, 14d, 8d, 7d)
        })
        foreach (var (weekly, expected) in new[]
        {
            (white, PaceLevel.Comfortable), (yellow, PaceLevel.Fast), (stillYellow, PaceLevel.Fast), (red, PaceLevel.Excessive)
        })
        {
            var speed = Speed(Item(AiServiceType.GPT, 80, weekly, daysLeft: daysLeft), RecommendationTargetKey.GPT, null)!;
            Check.Equal((expected, expected), (speed.Sub.Level, speed.Range.Level), $"残り{daysLeft}日・週次{weekly}%の色が正しくありません");
            Check.Equal(expected == PaceLevel.Comfortable, speed.Range.Value == "なし", $"残り{daysLeft}日・週次{weekly}%の色と右側の表示が食い違っています");
        }
        return Task.CompletedTask;
    }

    private static Task RangeIgnoresFiveHourWindow()
    {
        UsageSpeed At(double weekly, double elapsedDays, double fiveHour, double? hoursLeft, UsagePaceProfile? pace)
        {
            var item = Item(AiServiceType.GPT, fiveHour, weekly, daysLeft: 7 - elapsedDays);
            item.PrimaryLimit.ResetAt = hoursLeft.HasValue ? Now.AddHours(hoursLeft.Value) : null;
            item.PrimaryLimit.ResetTimeText = "";
            return Speed(item, RecommendationTargetKey.GPT, pace)!;
        }

        // 5時間枠: ゆっくり使用中 → 使いすぎ → 使い切り → リセット待ち → リセット直後 (満タン、日時なし・あり)
        (double Remaining, double? HoursLeft)[] fiveHourStates = [(70, 2), (50, 4), (0, 1), (0, -0.02), (100, null), (100, 5)];
        foreach (var (weekly, elapsedDays, expected) in new[]
        {
            (71d, 1.4, new SpeedReadout("週次切れ", "3.4", "日後", PaceLevel.Fast)),
            (80d, 3d, new SpeedReadout("週次切れ", "なし")),
            (3d, 6.9, new SpeedReadout("週次切れ", "なし")),
            (0d, 3d, new SpeedReadout("回復まで", "4.0", "日"))
        })
        foreach (var (remaining, hoursLeft) in fiveHourStates)
        foreach (var pace in new[] { null, Pace(60, ratio: 0.15) })
        {
            Check.Equal(expected, At(weekly, elapsedDays, remaining, hoursLeft, pace).Range,
                $"週次{weekly}%で、5時間枠が{remaining}% (リセットまで{hoursLeft}時間) の時に右側の表示が変わりました");
        }

        // カードから外した5時間枠の見込みは、詳細で確認できる
        Check.True(At(71, 1.4, 50, 4, null).ToolTip.Contains("約1.0時間で5時間枠がなくなる"), "5時間枠がなくなる時間が詳細にありません");
        Check.True(At(71, 1.4, 0, 1, null).ToolTip.Contains("5時間枠を使い切っています。回復まで約1.0時間です。"), "5時間枠が回復する時間が詳細にありません");
        var reset = At(71, 1.4, 100, 5, null).ToolTip;
        Check.True(reset.Contains("今回の5時間枠は、まだ使っていません") && reset.Contains("週次枠は今の平均ペースだと約3.4日後になくなり"), $"リセット直後の詳細が正しくありません: {reset}");
        return Task.CompletedTask;
    }

    private static Task PaceMeterHandlesMissingData()
    {
        // 記録の多いAIと、まだ記録のないAIで、右側の見出しが変わらない
        var labels = new[] { (AiServiceType.GPT, RecommendationTargetKey.GPT, Pace(60)), (AiServiceType.Claude, RecommendationTargetKey.Claude, null), (AiServiceType.Gemini, RecommendationTargetKey.AntigravityGemini, null) }
            .Select(x => Speed(Item(x.Item1, 93, 91), x.Item2, x.Item3)!.Range.Label).Distinct().ToArray();
        Check.True(labels.SequenceEqual(["週次切れ"]), $"AIによって右側の見出しが違います: {string.Join(", ", labels)}");

        var unused = Speed(Item(AiServiceType.GPT, 100, 80), RecommendationTargetKey.GPT, null)!;
        Check.Equal(("0", 0d, false, new SpeedReadout("週次切れ", "なし")), (unused.RateText, unused.GaugeValue, unused.HasUsage, unused.Range), "未使用の枠の表示が正しくありません");
        // 「満タン」は、ほかに枠のないAIだけに示す
        Check.Equal(new SpeedReadout("残り", "満タン"), Speed(Item(AiServiceType.Grok, 100, 0), RecommendationTargetKey.Grok, null)!.Range, "週次枠だけのAIの未使用の表示が正しくありません");

        // リセット日時が不明なら、経過時間が分からないためペースを出さない
        var gpt = Item(AiServiceType.GPT, 50, 80);
        gpt.PrimaryLimit.ResetAt = null;
        gpt.PrimaryLimit.ResetTimeText = "";
        var unknown = Speed(gpt, RecommendationTargetKey.GPT, null)!;
        Check.Equal(("--", 0d, new SpeedReadout("週次切れ", "なし")), (unknown.RateText, unknown.GaugeValue, unknown.Range), "リセット日時が不明なAIの表示が正しくありません");

        gpt = Item(AiServiceType.GPT, 0, 80);
        var exhausted = Speed(gpt, RecommendationTargetKey.GPT, Pace(60))!;
        Check.Equal(("--", "", 0d, "停止中", new SpeedReadout("週次切れ", "なし")),
            (exhausted.RateText, exhausted.RateUnit, exhausted.GaugeValue, exhausted.WindowLabel, exhausted.Range), "枯渇中の表示が正しくありません");
        gpt.SecondaryLimit!.RemainingPercent = 0;
        var bothExhausted = Speed(gpt, RecommendationTargetKey.GPT, Pace(60))!;
        Check.Equal(("--", 0d, new SpeedReadout("週次平均", "--"), new SpeedReadout("回復まで", "4.0", "日")),
            (bothExhausted.RateText, bothExhausted.GaugeValue, bothExhausted.Sub, bothExhausted.Range), "週次枠も枯渇した時に、5時間枠だけの回復時刻や残存ペースを示しています");
        gpt.CliInfo.IsSubscribed = false;
        Check.Equal(null, Speed(gpt, RecommendationTargetKey.GPT, Pace(60)), "未契約のAIにペースメーターを表示しています");
        return Task.CompletedTask;
    }

    private static Task PaceMeterStopsWhenFuelIsEmpty()
    {
        // 1. 単一枠(Grok週次) 0%(EMPTY): 残り日数が減っても 24%/日 → 14%/日 のように計算・点灯させず、常に針0・--・停止中
        foreach (double daysLeft in new[] { 6.0, 2.9, 1.0, 0.2 })
        {
            var grok = Item(AiServiceType.Grok, 0, 0, hoursLeft: daysLeft * 24);
            var speed = Speed(grok, RecommendationTargetKey.Grok, null)!;
            Check.Equal((0d, false, "--", "", "停止中"),
                (speed.GaugeValue, speed.HasUsage, speed.RateText, speed.RateUnit, speed.WindowLabel),
                $"Grok枯渇時(残{daysLeft}日)にペースメーターが動いています");
            Check.Equal(new SpeedReadout("1日目安", "--"), speed.Sub, $"Grok枯渇時(残{daysLeft}日)の左表示が正しくありません");
            Check.Equal("回復まで", speed.Range.Label, $"Grok枯渇時(残{daysLeft}日)の右見出しが回復までではありません");
            Check.True(speed.ToolTip.Contains("使用ペースの表示を停止しています") && !speed.ToolTip.Contains("使用ペース:"),
                $"Grok枯渇時のツールチップに不要なペース計算が残っています: {speed.ToolTip}");
        }

        // 2. 2段枠: 5時間のみ 0%(EMPTY) かつ 週次あり → 中央ゲージは停止、左(週次平均)・右(週次切れ)は有効なまま維持
        var claude = Item(AiServiceType.Claude, 0, 76, hoursLeft: 1.5, daysLeft: 5.84);
        var claudeSpeed = Speed(claude, RecommendationTargetKey.Claude, null)!;
        Check.Equal((0d, false, "--", "", "停止中"),
            (claudeSpeed.GaugeValue, claudeSpeed.HasUsage, claudeSpeed.RateText, claudeSpeed.RateUnit, claudeSpeed.WindowLabel),
            "5時間枠枯渇時に中央ゲージが停止していません");
        Check.Equal((new SpeedReadout("週次平均", "21", "%/日", PaceLevel.Fast), new SpeedReadout("週次切れ", "3.7", "日後", PaceLevel.Fast)),
            (claudeSpeed.Sub, claudeSpeed.Range), "5時間枠だけの枯渇で週次枠の集計まで消えています");

        // 3. 2段枠: 週次のみ 0%(EMPTY) かつ 5時間あり → 全体が利用不可なので中央ゲージも週次平均も停止し、右は回復まで
        var gptWeeklyEmpty = Item(AiServiceType.GPT, 50, 0, hoursLeft: 3, daysLeft: 4);
        var gptSpeed = Speed(gptWeeklyEmpty, RecommendationTargetKey.GPT, null)!;
        Check.Equal((0d, false, "--", "", "停止中"),
            (gptSpeed.GaugeValue, gptSpeed.HasUsage, gptSpeed.RateText, gptSpeed.RateUnit, gptSpeed.WindowLabel),
            "週次枠枯渇時に中央ゲージが停止していません");
        Check.Equal((new SpeedReadout("週次平均", "--"), new SpeedReadout("回復まで", "4.0", "日")),
            (gptSpeed.Sub, gptSpeed.Range), "週次枠枯渇時の左右表示が正しくありません");

        // 4. 単一枠(Copilot月次) 0%(EMPTY) → 針0・--・停止中・回復まで
        var copilot = Item(AiServiceType.Copilot, 0, 0, hoursLeft: 10 * 24);
        var copilotSpeed = Speed(copilot, RecommendationTargetKey.Copilot, null)!;
        Check.Equal((0d, "--", "", "停止中", new SpeedReadout("1日目安", "--"), new SpeedReadout("回復まで", "10.0", "日")),
            (copilotSpeed.GaugeValue, copilotSpeed.RateText, copilotSpeed.RateUnit, copilotSpeed.WindowLabel, copilotSpeed.Sub, copilotSpeed.Range),
            "Copilot枯渇時の表示が正しくありません");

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
        Check.Equal("99", Sub(AiServiceType.GPT, RecommendationTargetKey.GPT, 1, Now.AddDays(6.5)).Value, "1日で99%使った時の週次平均が正しくありません");
        Check.Equal("--", Sub(AiServiceType.GPT, RecommendationTargetKey.GPT, 0, Now.AddDays(6.5)).Value, "週次枠枯渇時は週次平均を停止(--)する必要があります");
        // 針が週次・月次枠のAIでは、同じ平均を繰り返さず、使い切るための1日の目安を示す
        Check.Equal(new SpeedReadout("1日目安", "4.0", "%/日"), Sub(AiServiceType.Copilot, RecommendationTargetKey.Copilot, 80, Now.AddDays(20)), "月次枠の目安が正しくありません");
        Check.Equal("30", Sub(AiServiceType.Grok, RecommendationTargetKey.Grok, 30, Now.AddHours(6)).Value, "リセットまで1日未満の目安が、残量を超えています");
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
        // 動いている間に新しいペースが届いても、途中で止めずに最後に合わせる
        gauge.Speed = 71;
        Wait(3000, () => peak = Math.Max(peak, Needle()));
        if (SystemParameters.ClientAreaAnimation) Check.True(peak > 99, $"針が振り切れていません: {peak:F1}");
        Near(71, Needle(), 0.1, "始動後に今のペースで止まっていません");

        // 以後の更新では振り切らず、そのまま新しいペースへ動く
        peak = 0;
        gauge.Speed = 20;
        Wait(1300, () => peak = Math.Max(peak, Needle()));
        Check.True(peak < 72, $"更新のたびに針が振り切れています: {peak:F1}");
        Near(20, Needle(), 0.1, "新しいペースに合っていません");
    }

    private static Task SpeedMeterFollowsCardMode()
    {
        var gemini = Item(AiServiceType.Gemini, 80, 80);
        gemini.ExternalFiveHourLimit = new UsageLimitInfo { Title = "5時間制限 外部", RemainingPercent = 40, ResetAt = Now.AddHours(4) };
        gemini.ExternalWeeklyLimit = new UsageLimitInfo { Title = "週次制限 外部", RemainingPercent = 70, ResetAt = Now.AddDays(4) };
        gemini.HasExternalLimits = true;
        UsageSpeedMeter.Apply(gemini, new Dictionary<RecommendationTargetKey, UsagePaceProfile>(), Now);
        Check.Equal("20", gemini.CardSpeed?.RateText, "Gemini枠のペースが表示されていません");
        var notified = new List<string?>();
        gemini.PropertyChanged += (_, e) => notified.Add(e.PropertyName);
        gemini.CycleCardMode();
        Check.True(notified.Contains(nameof(AiUsageItem.CardSpeed)), "枠の切替がペースメーターへ通知されていません");
        Check.Equal("60", gemini.CardSpeed?.RateText, "外部枠へ切り替えてもペースが変わりません");
        gemini.IsSpeedMeterEnabled = false;
        Check.Equal(null, gemini.CardSpeed, "設定でOFFにしてもメーターが表示されています");
        gemini.IsSpeedMeterEnabled = true;
        Check.Equal("60", gemini.CardSpeed?.RateText, "ONに戻してもメーターが表示されません");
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

    private static Task PlannerFetchesOnceOnStart()
    {
        var planner = new UsageRefreshPlanner(TimeSpan.FromMinutes(5));
        AiServiceType[] services = [AiServiceType.Claude, AiServiceType.Gemini];
        AiUsageItem claude = Item(AiServiceType.Claude, 90, 90), gemini = Item(AiServiceType.Gemini, 90, 90);
        void Fetch(double minutes)
        {
            planner.MarkStarted(services, Now.AddMinutes(minutes));
            planner.MarkFetched(claude, Now.AddMinutes(minutes));
            planner.MarkFetched(gemini, Now.AddMinutes(minutes));
        }
        void Start(double minutes) { foreach (var service in services) planner.MarkWorkStarted(service, Now.AddMinutes(minutes)); }
        string Due(double minutes) => string.Join(",", planner.GetDue(services, [], Now.AddMinutes(minutes)));

        foreach (int minutes in new[] { 0, 5, 10, 15 }) Fetch(minutes);
        Check.Equal("", Due(19), "前提: 知らせがなければ通常の間隔です");
        // 前回の取得から時間がたっていれば、すぐ取得する。15分間隔に延ばしたAntigravityも同じ
        Start(19);
        Check.Equal("Claude", Due(19), "動き始めに取得していません");
        Check.Equal("Claude,Gemini", Due(20), "間隔を延ばしたAntigravityを、動き始めに取得していません");
        // 取得したら元の間隔へ戻る
        Fetch(20);
        Check.Equal("", Due(24), "動き始めの1回の後も、短い間隔を続けています");
        // 指示を送り続けても、使用中の間隔 (3分・Antigravityは5分) より細かくは取得しない
        foreach (double minutes in new[] { 20.5, 21, 22 }) Start(minutes);
        Check.Equal("", Due(22.5), "知らせのたびに取得しています");
        Check.Equal("Claude", Due(23), "Antigravityまで3分で取得しています");
        // 取得に失敗した後は早めない
        claude.CliInfo.HasUsageError = true;
        Fetch(30);
        Start(31);
        Check.True(!Due(34).Contains("Claude") && Due(35).Contains("Claude"), "取得に失敗した後も間隔を短くしています");
        return Task.CompletedTask;
    }

    private static async Task ReceivesStartSignals()
    {
        foreach (var (tool, expected) in new (string, AiServiceType?)[]
        {
            ("claude", AiServiceType.Claude), ("codex", AiServiceType.GPT), ("antigravity", AiServiceType.Gemini),
            ("grok", AiServiceType.Grok), ("copilot", AiServiceType.Copilot), ("", null), ("unknown", null)
        })
            Check.Equal(expected, AiStartSignalListener.ParseTool(tool), $"{tool} の判定が正しくありません");

        var pipeName = $"AIUsageChecker.Tests.{Guid.NewGuid():N}";
        var received = new System.Collections.Concurrent.ConcurrentBag<AiServiceType>();
        using var listener = new AiStartSignalListener(received.Add, pipeName);
        async Task Send(string payload)
        {
            using var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.Out);
            await client.ConnectAsync(3000);
            // 長すぎる内容は、受け取り側が途中で接続を閉じる。
            try { await client.WriteAsync(System.Text.Encoding.UTF8.GetBytes(payload)); } catch (IOException) { }
        }

        // つないですぐ閉じる相手がいても、次の知らせを待たせない
        for (int i = 0; i < 50; i++) await Send("");
        await Send(new string('x', 5000));
        await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Send(i % 2 == 0 ? "claude" : "codex")));
        for (int i = 0; i < 100 && received.Count < 10; i++) await Task.Delay(20);
        Check.Equal((5, 5), (received.Count(x => x == AiServiceType.Claude), received.Count(x => x == AiServiceType.GPT)), "同時に届いた知らせを取りこぼしました");
    }

    private static Task HooksKeepOtherSettings()
    {
        using var temp = new TemporaryDirectory();
        string PathOf(string file) => temp.FilePath(file);
        void Put(string file, string text) { Directory.CreateDirectory(Path.GetDirectoryName(PathOf(file))!); File.WriteAllText(PathOf(file), text); }
        const string other = "powershell.exe -File \\\"C:/other/ai-notify.ps1\\\"";
        string claude = "{\n  \"model\": \"作業用\",\n  \"hooks\": {\n    \"UserPromptSubmit\": [\n      {\n        \"hooks\": [\n          {\n            \"type\": \"command\",\n            \"command\": \"" + other +
            "\",\n            \"timeout\": 10\n          }\n        ]\n      }\n    ]\n  },\n  \"theme\": \"dark\"\n}\n";
        string antigravity = "{\n  \"other-app\": {\n    \"enabled\": true,\n    \"PreInvocation\": [\n      {\n        \"command\": \"" + other + "\"\n      }\n    ]\n  }\n}";
        Put(".claude/settings.json", claude);
        Put(".gemini/config/hooks.json", antigravity);
        Put(".codex/config.toml", "");
        Put(".grok/hooks/other-app.json", "{}");
        Put(".copilot/config.json", "{}");
        var before = Directory.GetFiles(PathOf("."), "*", SearchOption.AllDirectories).Order().ToArray();

        var installer = new AiStartHookInstaller(PathOf("."));
        Check.Equal(0, installer.GetInstalledTools().Count, "設定前なのに設定済みです");
        Check.Equal(0, installer.Install().Count, "設定に失敗しました");
        Check.Equal("Claude,Codex,Antigravity,Grok,Copilot", string.Join(",", installer.GetInstalledTools()), "設定済みのツールが正しくありません");

        var groups = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(PathOf(".claude/settings.json")))!["hooks"]!["UserPromptSubmit"]!.AsArray();
        Check.Equal(2, groups.Count, "既存のフックが残っていないか、二重に足しています");
        Check.True(((string)groups[0]!["hooks"]![0]!["command"]!).Contains("C:/other/"), "既存のフックの順番が変わりました");
        string added = (string)groups[1]!["hooks"]![0]!["command"]!;
        Check.True(added.EndsWith("/.ai-usage-checker/notify-start.ps1\" -Tool claude") && !added.Contains('\\'), $"フックの内容が正しくありません: {added}");
        Check.True(File.ReadAllText(PathOf(".claude/settings.json")).Contains("作業用"), "日本語が読めない形に変わりました");
        Check.Equal(claude, File.ReadAllText(PathOf(".claude/settings.json.ai-usage-checker-backup")), "変更前の控えがありません");
        var named = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(PathOf(".gemini/config/hooks.json")))!;
        Check.True(named["other-app"] != null && named["ai-usage-checker"]!["PreInvocation"]!.AsArray().Count == 1, "Antigravityのフックが正しくありません");

        // 設定し直しても書き換えない (Codexの承認をやり直させない)
        var written = File.GetLastWriteTimeUtc(PathOf(".codex/hooks.json"));
        string codex = File.ReadAllText(PathOf(".codex/hooks.json"));
        Thread.Sleep(20);
        installer.Install();
        Check.Equal((written, codex), (File.GetLastWriteTimeUtc(PathOf(".codex/hooks.json")), File.ReadAllText(PathOf(".codex/hooks.json"))), "同じ内容なのに書き換えています");

        // 選んだ記録がなくても、フックがあれば以前ONにしたものとして引き継ぎ、保存する
        var settings = System.Text.Json.JsonSerializer.Deserialize<RecommendationSettings>("{\"ShowSpeedMeter\":true}")!;
        int saves = 0;
        var vm = new RecommendationSettingsViewModel(settings, () => saves++, installer);
        vm.ApplyStartHook();
        Check.True(settings.RefreshOnWorkStart == true && saves == 1 && installer.GetInstalledTools().Count == 5, "以前ONにした設定を引き継いでいません");
        vm.ResetDefaultsCommand.Execute(null);
        saves = 0;
        Check.True(vm.IsStartHookEnabled && vm.StartHookStatus.Contains("/hooks で承認"), $"設定画面の表示が正しくありません: {vm.StartHookStatus}");

        // 設定画面のスイッチから取り除くと元どおりになり、起動し直しても足さない
        vm.IsStartHookEnabled = false;
        Check.True(!vm.IsStartHookEnabled && saves == 1 && installer.GetInstalledTools().Count == 0, "取り除いた後も設定済みか、OFFを保存していません");
        settings = System.Text.Json.JsonSerializer.Deserialize<RecommendationSettings>(System.Text.Json.JsonSerializer.Serialize(settings))!;
        vm = new RecommendationSettingsViewModel(settings, () => { }, installer);
        vm.ApplyStartHook();
        vm.IsOpen = true;
        Check.True(!vm.IsStartHookEnabled && installer.GetInstalledTools().Count == 0, "OFFにしたのに、起動し直すとフックを足しています");
        Check.Equal(claude, File.ReadAllText(PathOf(".claude/settings.json")), "Claudeの設定が元に戻っていません");
        Check.Equal(antigravity, File.ReadAllText(PathOf(".gemini/config/hooks.json")), "Antigravityの設定が元に戻っていません");
        var after = Directory.GetFiles(PathOf("."), "*", SearchOption.AllDirectories).Where(x => !x.EndsWith("-backup")).Order().ToArray();
        Check.True(before.SequenceEqual(after), $"余分なファイルが残っています: {string.Join(", ", after.Except(before))}");

        // 既定はOFF。選ぶまでは、ほかのツールの設定に触らない
        vm = new RecommendationSettingsViewModel(new RecommendationSettings(), () => { }, installer);
        vm.ApplyStartHook();
        vm.IsOpen = true;
        vm.ResetDefaultsCommand.Execute(null);
        Check.True(!vm.IsStartHookEnabled && installer.GetInstalledTools().Count == 0, "既定でフックを足しています");

        // ONにすると、起動し直してもONのまま
        vm.IsStartHookEnabled = true;
        settings = System.Text.Json.JsonSerializer.Deserialize<RecommendationSettings>(System.Text.Json.JsonSerializer.Serialize(new RecommendationSettings { RefreshOnWorkStart = true }))!;
        vm = new RecommendationSettingsViewModel(settings, () => { }, installer);
        vm.ApplyStartHook();
        Check.True(vm.IsStartHookEnabled && installer.GetInstalledTools().Count == 5, "ONにした設定を覚えていません");
        return Task.CompletedTask;
    }

    private static Task HooksSkipBrokenSettings()
    {
        using var temp = new TemporaryDirectory();
        var home = temp.FilePath("ユーザー 名");
        foreach (var folder in new[] { ".claude", ".codex", ".gemini/antigravity" }) Directory.CreateDirectory(Path.Combine(home, folder));
        string claudePath = Path.Combine(home, ".claude", "settings.json"), codexPath = Path.Combine(home, ".codex", "hooks.json");
        File.WriteAllText(claudePath, "{ \"model\": ");
        File.WriteAllText(codexPath, "{\"hooks\":[]}");

        var vm = new RecommendationSettingsViewModel(new RecommendationSettings(), () => { }, new AiStartHookInstaller(home));
        vm.IsStartHookEnabled = true;
        vm.IsOpen = true;
        Check.True(vm.IsStartHookEnabled && vm.StartHookStatus.Contains("設定済み: Antigravity") && vm.StartHookStatus.Contains("Claude・Codex は設定ファイルを変更できませんでした"),
            $"設定できなかったツールが分かりません: {vm.StartHookStatus}");
        Check.Equal(("{ \"model\": ", "{\"hooks\":[]}"), (File.ReadAllText(claudePath), File.ReadAllText(codexPath)), "壊れた設定を書き換えました");
        Check.True(!Directory.Exists(Path.Combine(home, ".grok")) && !Directory.Exists(Path.Combine(home, ".copilot")), "未導入のツールのフォルダーを作りました");
        // Antigravityは引用符を受け付けないため、空白のあるパスは相対パスにする
        var command = (string)System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(home, ".gemini", "config", "hooks.json")))!["ai-usage-checker"]!["PreInvocation"]![0]!["command"]!;
        Check.True(command.Contains("-File ../../.ai-usage-checker/notify-start.ps1 -Tool antigravity"), $"空白のあるパスの扱いが正しくありません: {command}");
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
