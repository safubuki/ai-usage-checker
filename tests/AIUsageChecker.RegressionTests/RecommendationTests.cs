using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AIUsageChecker.Models;
using AIUsageChecker.Services;
using AIUsageChecker.ViewModels;
using AIUsageChecker.Views;

namespace AIUsageChecker.RegressionTests;

internal static class RecommendationTests
{
    private static readonly DateTime BaseNow = new(2026, 11, 20, 12, 0, 0, DateTimeKind.Local);

    public static IEnumerable<TestCase> GetCases()
    {
        yield return new("おすすめ最適化: 既定設定はGrok含む主要AIがON・CopilotはOFF・温存15%/10%", DefaultSettingsCheck);
        yield return new("おすすめ最適化: 通常時はAntigravity/Claude優先・GPTはGrokより上位・Copilotは対象外", NormalPriorityOrderCheck);
        yield return new("おすすめ最適化: 5時間枠が温存ライン(15%)以下で次のAIへバトンタッチ", FiveHourReserveSwitchCheck);
        yield return new("おすすめ最適化: メイン勢が温存/枯渇したらGPTが自動で1位に浮上", GptPinchHitterCheck);
        yield return new("おすすめ最適化: 5h制限なし(Grok/Argon)は週次ペース配分とリセット直前ブーストで評価", NoFiveHourWeeklyPaceCheck);
        yield return new("おすすめ最適化: リセット日が近いモデルを優先し、遠いモデルは温存する", EarlierResetDatePriorityCheck);
        yield return new("おすすめ最適化: リセット間近は温存ラインを自動解除して使い切り推奨にする", ImminentResetReleasesReserveCheck);
        yield return new("おすすめ最適化: Copilot復帰・個別ON/OFF・優先度変更・全体OFFが反映される", CustomSettingsToggleCheck);
    }

    private static Task DefaultSettingsCheck()
    {
        var settings = new RecommendationSettings();
        settings.EnsureDefaults();

        Check.True(settings.IsEnabled, "おすすめ機能の既定値がONではありません");
        Check.Equal(15, settings.FiveHourReservePercent, "5時間枠の温存ライン既定値が15%ではありません");
        Check.Equal(10, settings.WeeklyReservePercent, "週次枠の温存ライン既定値が10%ではありません");

        Check.True(settings.GetTargetConfig(RecommendationTargetKey.AntigravityGemini).IsEnabled, "Antigravity(Gemini)が既定ONではありません");
        Check.True(settings.GetTargetConfig(RecommendationTargetKey.AntigravityArgon).IsEnabled, "Antigravity(Argon)が既定ONではありません");
        Check.True(settings.GetTargetConfig(RecommendationTargetKey.AntigravityExternal).IsEnabled, "Antigravity(外部)が既定ONではありません");
        Check.True(settings.GetTargetConfig(RecommendationTargetKey.Claude).IsEnabled, "Claudeが既定ONではありません");
        Check.True(settings.GetTargetConfig(RecommendationTargetKey.Grok).IsEnabled, "Grokが既定ONではありません");
        Check.True(settings.GetTargetConfig(RecommendationTargetKey.GPT).IsEnabled, "GPTが既定ONではありません");
        Check.True(!settings.GetTargetConfig(RecommendationTargetKey.Copilot).IsEnabled, "Copilotが既定OFFではありません");

        Check.Equal(RecommendationPriority.High, settings.GetTargetConfig(RecommendationTargetKey.AntigravityGemini).Priority, "Antigravity(Gemini)の既定優先度が高ではありません");
        Check.Equal(RecommendationPriority.High, settings.GetTargetConfig(RecommendationTargetKey.Claude).Priority, "Claudeの既定優先度が高ではありません");
        Check.Equal(RecommendationPriority.Medium, settings.GetTargetConfig(RecommendationTargetKey.GPT).Priority, "GPTの既定優先度が中ではありません");
        Check.Equal(RecommendationPriority.Low, settings.GetTargetConfig(RecommendationTargetKey.Grok).Priority, "Grokの既定優先度が低ではありません");
        return Task.CompletedTask;
    }

    private static Task NormalPriorityOrderCheck()
    {
        var items = CreateFullSuite(
            gemini5h: 90, geminiWeekly: 90, argonWeekly: 90, ext5h: 90, extWeekly: 90,
            claude5h: 80, claudeWeekly: 90,
            grokWeekly: 90,
            gpt5h: 100, gptWeekly: 100,
            copilotMonthly: 100);
        var settings = new RecommendationSettings();

        var summary = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);

        Check.True(summary.HasRecommendation, "おすすめ結果が生成されていません");
        Check.True(summary.TopCandidate!.ServiceType is AiServiceType.Gemini or AiServiceType.Claude,
            $"通常時の1位がAntigravityまたはClaudeではありません: {summary.TopCandidate.DisplayName}");

        var gpt = items.Single(x => x.ServiceType == AiServiceType.GPT);
        var copilot = items.Single(x => x.ServiceType == AiServiceType.Copilot);
        var claude = items.Single(x => x.ServiceType == AiServiceType.Claude);
        var agy = items.Single(x => x.ServiceType == AiServiceType.Gemini);
        var grok = items.Single(x => x.ServiceType == AiServiceType.Grok);

        Check.True(agy.RecommendationRank is 1 or 2, $"Antigravityの順位が上位ではありません: {agy.RecommendationRank}");
        Check.True(claude.RecommendationRank is 1 or 2, $"Claudeの順位が上位ではありません: {claude.RecommendationRank}");
        Check.True(gpt.RecommendationRank < grok.RecommendationRank, "通常時にGPTがGrokより上位になっていません");
        Check.Equal(0, copilot.RecommendationRank, "既定OFFのCopilotに順位が付いています");
        return Task.CompletedTask;
    }

    private static Task FiveHourReserveSwitchCheck()
    {
        // Claude は 5h 残14% (温存ライン15%以下) → 他モデルへバトンタッチ
        var items = CreateFullSuite(
            gemini5h: 75, geminiWeekly: 80, argonWeekly: 80, ext5h: 70, extWeekly: 80,
            claude5h: 14, claudeWeekly: 90,
            grokWeekly: 85,
            gpt5h: 100, gptWeekly: 95,
            copilotMonthly: 100);
        var settings = new RecommendationSettings { FiveHourReservePercent = 15 };

        var summary = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        var claude = items.Single(x => x.ServiceType == AiServiceType.Claude);
        var gpt = items.Single(x => x.ServiceType == AiServiceType.GPT);

        Check.Equal(RecommendationTargetKey.AntigravityGemini, summary.TopCandidate!.TargetKey,
            "Claude温存時にAntigravity(Gemini)が1位になっていません");
        Check.True(claude.IsRecommendationReserveZone, "Claudeが温存ゾーン判定になっていません");
        Check.True(gpt.RecommendationRank < claude.RecommendationRank,
            "5h温存ライン以下のClaudeが快適なGPTより上位に残っています");
        return Task.CompletedTask;
    }

    private static Task GptPinchHitterCheck()
    {
        // Antigravity 全枠・Claude・Grok がすべて温存ライン以下または枯渇 → 低優先のGPTが自動で1位に浮上
        var items = CreateFullSuite(
            gemini5h: 10, geminiWeekly: 60, argonWeekly: 10, ext5h: 0, extWeekly: 50,
            claude5h: 12, claudeWeekly: 40,
            grokWeekly: 8,
            gpt5h: 95, gptWeekly: 90,
            copilotMonthly: 100);
        var settings = new RecommendationSettings { FiveHourReservePercent = 15, WeeklyReservePercent = 10 };

        var summary = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        var gpt = items.Single(x => x.ServiceType == AiServiceType.GPT);

        Check.Equal(RecommendationTargetKey.GPT, summary.TopCandidate!.TargetKey,
            $"メイン勢温存時にGPTが1位に浮上していません: {summary.TopCandidate.DisplayName}");
        Check.Equal(1, gpt.RecommendationRank, "GPTカードの順位が1ではありません");
        Check.True(gpt.IsTopRecommended, "GPTのIsTopRecommendedがTrueではありません");
        return Task.CompletedTask;
    }

    private static Task NoFiveHourWeeklyPaceCheck()
    {
        // ケース1: Grok があと12時間でリセットなのに75%余っている（使い切りブースト）、メイン勢はあと6日で週次35%（ペース厳しめ）
        var items = CreateFullSuite(
            gemini5h: 60, geminiWeekly: 35, argonWeekly: 35, ext5h: 60, extWeekly: 35,
            claude5h: 60, claudeWeekly: 35,
            grokWeekly: 75,
            gpt5h: 90, gptWeekly: 50,
            copilotMonthly: 100,
            defaultDaysLeft: 6.0,
            grokDaysLeft: 0.5);
        var settings = new RecommendationSettings();

        var summary = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        Check.Equal(RecommendationTargetKey.Grok, summary.TopCandidate!.TargetKey,
            $"リセット間近で大幅余剰のGrokが1位に浮上していません: {summary.TopCandidate.DisplayName}");

        // ケース2: Argon があと5日あるのに残8%（週次温存ライン10%以下）→ 温存扱い
        var items2 = CreateFullSuite(
            gemini5h: 0, geminiWeekly: 50, argonWeekly: 8, ext5h: 0, extWeekly: 50,
            claude5h: 0, claudeWeekly: 50,
            grokWeekly: 60,
            gpt5h: 80, gptWeekly: 80,
            copilotMonthly: 100,
            defaultDaysLeft: 5.0);
        var summary2 = AiRecommendationService.EvaluateAndApply(items2, settings, BaseNow);
        var argonEntry = summary2.RankedCandidates.Single(c => c.TargetKey == RecommendationTargetKey.AntigravityArgon);
        Check.True(argonEntry.IsReserveZone, "残り5日で残8%のArgonが温存ゾーンになっていません");

        // ケース3: Argon のリセットまであと18時間（24時間以内）なら残8%でも温存解除されて使い切り可能
        var agy = items2.Single(x => x.ServiceType == AiServiceType.Gemini);
        agy.ArgonLimit!.ResetAt = BaseNow.AddHours(18);
        var summary3 = AiRecommendationService.EvaluateAndApply(items2, settings, BaseNow);
        var argonImminent = summary3.RankedCandidates.Single(c => c.TargetKey == RecommendationTargetKey.AntigravityArgon);
        Check.True(!argonImminent.IsReserveZone, "リセット24時間以内のArgonが温存解除されていません");

        return Task.CompletedTask;
    }

    private static Task EarlierResetDatePriorityCheck()
    {
        // Antigravity(Gemini) はリセットまで6日(残100%)、Claude はリセットまで2日(残60%) → リセットが近い Claude が1位になること
        var items = CreateFullSuite(
            gemini5h: 100, geminiWeekly: 100, argonWeekly: 100, ext5h: 100, extWeekly: 100,
            claude5h: 80, claudeWeekly: 60,
            grokWeekly: 100,
            gpt5h: 100, gptWeekly: 100,
            copilotMonthly: 100,
            defaultDaysLeft: 6.0);
        var claude = items.Single(x => x.ServiceType == AiServiceType.Claude);
        claude.SecondaryLimit!.ResetAt = BaseNow.AddDays(2.0);
        claude.SecondaryLimit.ResetTimeText = ResetTimeFormatter.Format(claude.SecondaryLimit.ResetAt.Value, BaseNow, alwaysShowDate: true);

        var summary = AiRecommendationService.EvaluateAndApply(items, new RecommendationSettings(), BaseNow);
        Check.Equal(RecommendationTargetKey.Claude, summary.TopCandidate!.TargetKey,
            $"リセット日が近いClaudeが1位になっていません: {summary.TopCandidate.DisplayName}");
        Check.Equal(1, claude.RecommendationRank, "Claudeのカード順位が1ではありません");
        return Task.CompletedTask;
    }

    private static Task ImminentResetReleasesReserveCheck()
    {
        var settings = new RecommendationSettings { FiveHourReservePercent = 15, WeeklyReservePercent = 10 };

        // ケース1: Claude は週次リセットまであと16時間・残50%だが、5h枠が12%(温存ライン15%以下)
        // → 週次リセットが24時間以内なので5h温存ラインが自動解除され、使い切り推奨で1位に浮上する
        var items = CreateFullSuite(
            gemini5h: 90, geminiWeekly: 90, argonWeekly: 90, ext5h: 90, extWeekly: 90,
            claude5h: 12, claudeWeekly: 50,
            grokWeekly: 90,
            gpt5h: 95, gptWeekly: 95,
            copilotMonthly: 100,
            defaultDaysLeft: 5.0);
        var claude = items.Single(x => x.ServiceType == AiServiceType.Claude);
        claude.SecondaryLimit!.ResetAt = BaseNow.AddHours(16);

        var summary1 = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        Check.Equal(RecommendationTargetKey.Claude, summary1.TopCandidate!.TargetKey,
            $"週次リセット直前のClaudeが温存解除で1位になっていません: {summary1.TopCandidate.DisplayName}");
        Check.True(!claude.IsRecommendationReserveZone, "週次リセット24時間以内なのに温存ゾーンのままです");
        Check.True(summary1.BannerReason.Contains("温存解除"), $"理由に温存解除の案内がありません: {summary1.BannerReason}");

        // ケース2: 週次リセットまで40時間(48時間以内)かつ残55%(40%以上)の Claude が 5h 12% → 週次余り防止で5h温存解除
        claude.SecondaryLimit.ResetAt = BaseNow.AddHours(40);
        claude.SecondaryLimit.RemainingPercent = 55;
        var summary2 = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        var claudeEntry2 = summary2.RankedCandidates.Single(c => c.TargetKey == RecommendationTargetKey.Claude);
        Check.True(!claudeEntry2.IsReserveZone, "残り48時間以内で週次40%以上余っているのに5h温存が解除されていません");

        // ケース3: 週次リセットは5日先だが、5時間枠だけあと40分でリセット・残12% → 5h温存解除で使い切り可能
        claude.SecondaryLimit.ResetAt = BaseNow.AddDays(5);
        claude.SecondaryLimit.RemainingPercent = 80;
        claude.PrimaryLimit.ResetAt = BaseNow.AddMinutes(40);
        var summary3 = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        var claudeEntry3 = summary3.RankedCandidates.Single(c => c.TargetKey == RecommendationTargetKey.Claude);
        Check.True(!claudeEntry3.IsReserveZone, "5hリセット1時間以内なのに5h温存が解除されていません");
        Check.Equal(RecommendationTargetKey.Claude, summary3.TopCandidate!.TargetKey,
            $"5hまもなく回復のClaudeが使い切り優先になっていません: {summary3.TopCandidate.DisplayName}");

        return Task.CompletedTask;
    }

    private static Task CustomSettingsToggleCheck()
    {
        var items = CreateFullSuite(
            gemini5h: 80, geminiWeekly: 80, argonWeekly: 80, ext5h: 80, extWeekly: 80,
            claude5h: 80, claudeWeekly: 80,
            grokWeekly: 80,
            gpt5h: 80, gptWeekly: 80,
            copilotMonthly: 95,
            defaultDaysLeft: 5.0,
            copilotDaysLeft: 1.0);
        var settings = new RecommendationSettings();
        settings.EnsureDefaults();

        // Copilot を復帰して優先度「高」に、Antigravity(Gemini)とClaudeをOFFにする
        var copilotCfg = settings.GetTargetConfig(RecommendationTargetKey.Copilot);
        copilotCfg.IsEnabled = true;
        copilotCfg.Priority = RecommendationPriority.High;
        settings.GetTargetConfig(RecommendationTargetKey.AntigravityGemini).IsEnabled = false;
        settings.GetTargetConfig(RecommendationTargetKey.Claude).IsEnabled = false;

        var summary = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        var copilot = items.Single(x => x.ServiceType == AiServiceType.Copilot);
        var claude = items.Single(x => x.ServiceType == AiServiceType.Claude);

        Check.Equal(RecommendationTargetKey.Copilot, summary.TopCandidate!.TargetKey, "復帰・高優先化したCopilotが1位になっていません");
        Check.Equal(1, copilot.RecommendationRank, "Copilotの順位が1ではありません");
        Check.Equal(0, claude.RecommendationRank, "OFFにしたClaudeに順位が残っています");

        // 全体OFFで全カードの順位をクリア
        settings.IsEnabled = false;
        var disabledSummary = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        Check.True(!disabledSummary.IsEnabled, "全体OFFが反映されていません");
        Check.True(items.All(x => x.RecommendationRank == 0), "全体OFF後もカードの順位が残っています");
        return Task.CompletedTask;
    }

    internal static void RunOnStaThread()
    {
        var items = CreateFullSuite(
            gemini5h: 85, geminiWeekly: 92, argonWeekly: 93, ext5h: 70, extWeekly: 80,
            claude5h: 65, claudeWeekly: 85,
            grokWeekly: 75,
            gpt5h: 95, gptWeekly: 90,
            copilotMonthly: 100);
        var settings = new RecommendationSettings();
        var summary = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        Check.True(summary.HasRecommendation, "UI検証用のおすすめ結果が生成できません");

        // 1. カード一覧の描画検証 (1位シアン枠 + 順位バッジ + コンパクト寸法154x122)
        var panel = new WrapPanel
        {
            Width = 474,
            Background = new SolidColorBrush(Color.FromRgb(22, 27, 25))
        };
        foreach (var item in items)
        {
            panel.Children.Add(new UsageCardView { DataContext = item, Width = 154, Margin = new Thickness(2) });
        }

        panel.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        panel.Measure(new Size(474, 256));
        panel.Arrange(new Rect(0, 0, 474, 256));
        panel.UpdateLayout();
        panel.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        panel.UpdateLayout();

        foreach (UsageCardView card in panel.Children)
        {
            var item = (AiUsageItem)card.DataContext;
            Check.Equal(154d, card.ActualWidth, $"{item.DisplayName}: 順位バッジ追加でカード幅が変わりました");
            Check.Equal(122d, card.ActualHeight, $"{item.DisplayName}: コンパクト化したカード高さが122ではありません");

            var badge = card.FindName("RecommendationRankBadge") as Border
                ?? throw new InvalidOperationException($"{item.DisplayName}: 順位バッジが見つかりません");
            var expectedVisibility = item.HasRecommendationRank ? Visibility.Visible : Visibility.Collapsed;
            Check.Equal(expectedVisibility, badge.Visibility, $"{item.DisplayName}: 順位バッジの表示状態が一致しません");
        }

        SaveImage(panel, 474, 256, "cards-recommendation-planA.png");

        // 2. 設定ポップアップの描画検証
        var settingsVm = new RecommendationSettingsViewModel(settings, () => { });
        var settingsView = new RecommendationSettingsView { DataContext = settingsVm };
        var size = new Size(458, 282);
        settingsView.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        settingsView.Measure(size);
        settingsView.Arrange(new Rect(size));
        settingsView.UpdateLayout();
        settingsView.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        settingsView.UpdateLayout();

        var itemsControl = settingsView.FindName("TargetsItemsControl") as ItemsControl
            ?? throw new InvalidOperationException("設定ポップアップのターゲット一覧が見つかりません");
        Check.Equal(7, itemsControl.Items.Count, "設定ポップアップの対象AI件数が7件ではありません");
        SaveImage(settingsView, 458, 282, "popup-recommendation-settings.png");

        Console.WriteLine("成功: おすすめ最適化UI: 案A順位バッジ・1位ハイライト・カード寸法維持・設定ポップアップ表示");
    }

    private static List<AiUsageItem> CreateFullSuite(
        double gemini5h, double geminiWeekly, double argonWeekly, double ext5h, double extWeekly,
        double claude5h, double claudeWeekly,
        double grokWeekly,
        double gpt5h, double gptWeekly,
        double copilotMonthly,
        double defaultDaysLeft = 4.0,
        double? grokDaysLeft = null,
        double? copilotDaysLeft = null)
    {
        var defaultWeeklyReset = BaseNow.AddDays(defaultDaysLeft);
        var defaultFiveHourReset = BaseNow.AddHours(3);

        var agy = new AiUsageItem
        {
            ServiceType = AiServiceType.Gemini,
            DisplayName = "Antigravity",
            SubTitle = "Google DeepMind",
            IsDataLoaded = true,
            CliInfo = new CliInfo { Name = "Gemini (agy)", IsInstalled = true, IsLoggedIn = true, IsSubscribed = true },
            PrimaryLimit = new UsageLimitInfo
            {
                Title = "5時間制限",
                RemainingPercent = gemini5h,
                ResetTimeText = ResetTimeFormatter.Format(defaultFiveHourReset, BaseNow),
                ResetAt = defaultFiveHourReset
            },
            SecondaryLimit = new UsageLimitInfo
            {
                Title = "週次制限",
                RemainingPercent = geminiWeekly,
                ResetTimeText = ResetTimeFormatter.Format(defaultWeeklyReset, BaseNow, alwaysShowDate: true),
                ResetAt = defaultWeeklyReset
            },
            ArgonLimit = new UsageLimitInfo
            {
                Title = "Gemini 4 Argon",
                RemainingPercent = argonWeekly,
                ResetTimeText = ResetTimeFormatter.Format(defaultWeeklyReset, BaseNow, alwaysShowDate: true),
                ResetAt = defaultWeeklyReset
            },
            ExternalFiveHourLimit = new UsageLimitInfo
            {
                Title = "5時間制限 外部",
                RemainingPercent = ext5h,
                ResetTimeText = ResetTimeFormatter.Format(defaultFiveHourReset, BaseNow),
                ResetAt = defaultFiveHourReset
            },
            ExternalWeeklyLimit = new UsageLimitInfo
            {
                Title = "週次制限 外部",
                RemainingPercent = extWeekly,
                ResetTimeText = ResetTimeFormatter.Format(defaultWeeklyReset, BaseNow, alwaysShowDate: true),
                ResetAt = defaultWeeklyReset
            },
            HasExternalLimits = true
        };

        var claude = new AiUsageItem
        {
            ServiceType = AiServiceType.Claude,
            DisplayName = "Claude",
            SubTitle = "Anthropic",
            IsDataLoaded = true,
            CliInfo = new CliInfo { Name = "Claude", IsInstalled = true, IsLoggedIn = true, IsSubscribed = true },
            PrimaryLimit = new UsageLimitInfo
            {
                Title = "5時間制限",
                RemainingPercent = claude5h,
                ResetTimeText = ResetTimeFormatter.Format(defaultFiveHourReset, BaseNow),
                ResetAt = defaultFiveHourReset
            },
            SecondaryLimit = new UsageLimitInfo
            {
                Title = "週次制限",
                RemainingPercent = claudeWeekly,
                ResetTimeText = ResetTimeFormatter.Format(defaultWeeklyReset, BaseNow, alwaysShowDate: true),
                ResetAt = defaultWeeklyReset
            }
        };

        var grokReset = BaseNow.AddDays(grokDaysLeft ?? defaultDaysLeft);
        var grok = new AiUsageItem
        {
            ServiceType = AiServiceType.Grok,
            DisplayName = "Grok",
            SubTitle = "xAI / SuperGrok",
            IsDataLoaded = true,
            CliInfo = new CliInfo { Name = "Grok", IsInstalled = true, IsLoggedIn = true, IsSubscribed = true },
            PrimaryLimit = new UsageLimitInfo
            {
                Title = "週次制限",
                RemainingPercent = grokWeekly,
                ResetTimeText = ResetTimeFormatter.Format(grokReset, BaseNow, alwaysShowDate: true),
                ResetAt = grokReset
            }
        };

        var gpt = new AiUsageItem
        {
            ServiceType = AiServiceType.GPT,
            DisplayName = "GPT/Codex",
            SubTitle = "OpenAI / Codex",
            IsDataLoaded = true,
            CliInfo = new CliInfo { Name = "Codex", IsInstalled = true, IsLoggedIn = true, IsSubscribed = true },
            PrimaryLimit = new UsageLimitInfo
            {
                Title = "5時間制限",
                RemainingPercent = gpt5h,
                ResetTimeText = ResetTimeFormatter.Format(defaultFiveHourReset, BaseNow),
                ResetAt = defaultFiveHourReset
            },
            SecondaryLimit = new UsageLimitInfo
            {
                Title = "週次制限",
                RemainingPercent = gptWeekly,
                ResetTimeText = ResetTimeFormatter.Format(defaultWeeklyReset, BaseNow, alwaysShowDate: true),
                ResetAt = defaultWeeklyReset
            }
        };

        var copilotReset = BaseNow.AddDays(copilotDaysLeft ?? 15.0);
        var copilot = new AiUsageItem
        {
            ServiceType = AiServiceType.Copilot,
            DisplayName = "Copilot",
            SubTitle = "GitHub / Copilot Pro",
            IsDataLoaded = true,
            CliInfo = new CliInfo { Name = "Copilot", IsInstalled = true, IsLoggedIn = true, IsSubscribed = true },
            PrimaryLimit = new UsageLimitInfo
            {
                Title = "プレミアム要求",
                RemainingPercent = copilotMonthly,
                ResetTimeText = ResetTimeFormatter.Format(copilotReset, BaseNow, alwaysShowDate: true),
                ResetAt = copilotReset
            }
        };

        var list = new List<AiUsageItem> { agy, claude, grok, gpt, copilot };
        foreach (var item in list)
        {
            item.UpdateStatusAndCheckRecovery();
        }
        return list;
    }

    private static void SaveImage(FrameworkElement view, int width, int height, string filename)
    {
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var path = Path.Combine(AppContext.BaseDirectory, filename);
        using var stream = File.Create(path);
        encoder.Save(stream);
        Console.WriteLine($"おすすめUIの描画確認: {path}");
    }
}
