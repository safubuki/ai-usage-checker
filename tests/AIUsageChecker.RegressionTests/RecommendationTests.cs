using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AIUsageChecker.Controls;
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
        yield return new("おすすめ最適化: 既定設定は全AIがON・優先度はすべて中・効き方は「強め」・温存15%/10%", DefaultSettingsCheck);
        yield return new("おすすめ最適化: 通常時はAntigravity/Claude優先・GPTはGrokより上位・OFFのCopilotは対象外", NormalPriorityOrderCheck);
        yield return new("おすすめ最適化: 5時間枠が温存ライン(15%)以下で次のAIへバトンタッチ", FiveHourReserveSwitchCheck);
        yield return new("おすすめ最適化: メイン勢が温存/枯渇したらGPTが自動で1位に浮上", GptPinchHitterCheck);
        yield return new("おすすめ最適化: 5h制限なし(Grok)は週次ペース配分とリセット直前ブーストで評価", NoFiveHourWeeklyPaceCheck);
        yield return new("おすすめ最適化: リセット日が近いモデルを優先し、遠いモデルは温存する", EarlierResetDatePriorityCheck);
        yield return new("おすすめ最適化: リセット間近は温存ラインを自動解除して使い切り推奨にする", ImminentResetReleasesReserveCheck);
        yield return new("おすすめ最適化: Antigravityのおすすめ枠が変わってもカード表示は自動で切り替えず、手動切替だけを反映する", AntigravityNoAutoModeSwitchCheck);
        yield return new("おすすめ最適化: Antigravityの順位バッジは順位の根拠となった枠の表示中だけ出し、次点はAGY(枠名)で示す", AntigravityRankBadgePerPanelCheck);
        yield return new("おすすめ最適化: 優先度5段階(高/やや高/中/やや低/低)・既存設定の互換性と加点の維持", FivePriorityLevelsCheck);
        yield return new("おすすめ最適化: 優先度の効き方「強め」は使いたいAIをまず使い使い過ぎ時だけ下位へ交代・「控えめ」はリセット日も同等に考慮", HigherPriorityFirstUntilOveruseCheck);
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
        Check.True(settings.GetTargetConfig(RecommendationTargetKey.AntigravityExternal).IsEnabled, "Antigravity(外部)が既定ONではありません");
        Check.True(settings.GetTargetConfig(RecommendationTargetKey.Claude).IsEnabled, "Claudeが既定ONではありません");
        Check.True(settings.GetTargetConfig(RecommendationTargetKey.Grok).IsEnabled, "Grokが既定ONではありません");
        Check.True(settings.GetTargetConfig(RecommendationTargetKey.GPT).IsEnabled, "GPTが既定ONではありません");
        Check.True(settings.GetTargetConfig(RecommendationTargetKey.Copilot).IsEnabled, "Copilotが既定ONではありません");
        Check.Equal(6, settings.Targets.Count, "既定の対象AI件数が6件ではありません");

        foreach (var target in settings.Targets)
        {
            Check.Equal(RecommendationPriority.Medium, target.Priority, $"{target.Key}の既定優先度が中ではありません");
        }

        Check.Equal(RecommendationPriorityWeight.Strong, settings.PriorityWeight, "優先度の効き方の既定値が「強め」ではありません");
        var legacyFile = System.Text.Json.JsonSerializer.Deserialize<RecommendationSettings>("{\"IsEnabled\":true}")!;
        Check.Equal(RecommendationPriorityWeight.Strong, legacyFile.PriorityWeight, "効き方の項目がない旧設定が「強め」として読み込まれません");
        var balancedFile = System.Text.Json.JsonSerializer.Deserialize<RecommendationSettings>(
            System.Text.Json.JsonSerializer.Serialize(new RecommendationSettings { PriorityWeight = RecommendationPriorityWeight.Mild }))!;
        Check.Equal(RecommendationPriorityWeight.Mild, balancedFile.PriorityWeight, "「控えめ」が保存・読込で維持されません");

        // 旧設定ファイルに廃止されたキー(Key=1)が残っていても安全に除外され、他の保存済み設定がズレずに維持される
        var legacyWithRemovedKey = System.Text.Json.JsonSerializer.Deserialize<RecommendationSettings>(
            "{\"IsEnabled\":true,\"Targets\":[{\"Key\":1,\"IsEnabled\":true,\"Priority\":2},{\"Key\":2,\"IsEnabled\":false,\"Priority\":1},{\"Key\":3,\"IsEnabled\":true,\"Priority\":2},{\"Key\":4,\"IsEnabled\":true,\"Priority\":0}]}")!;
        legacyWithRemovedKey.EnsureDefaults();
        Check.Equal(6, legacyWithRemovedKey.Targets.Count, "廃止キーを含む旧設定が6件に正規化されていません");
        Check.True(!legacyWithRemovedKey.GetTargetConfig(RecommendationTargetKey.AntigravityExternal).IsEnabled, "旧設定のAntigravity(外部)OFFがズレました");
        Check.Equal(RecommendationPriority.High, legacyWithRemovedKey.GetTargetConfig(RecommendationTargetKey.Claude).Priority, "旧設定のClaude=高がズレました");
        Check.Equal(RecommendationPriority.Low, legacyWithRemovedKey.GetTargetConfig(RecommendationTargetKey.Grok).Priority, "旧設定のGrok=低がズレました");
        Check.Equal(RecommendationPriority.Medium, legacyWithRemovedKey.GetTargetConfig(RecommendationTargetKey.GPT).Priority, "未保存のGPTが既定値(中)で補完されていません");
        return Task.CompletedTask;
    }

    private static Task NormalPriorityOrderCheck()
    {
        var items = CreateFullSuite(
            gemini5h: 90, geminiWeekly: 90, ext5h: 90, extWeekly: 90,
            claude5h: 80, claudeWeekly: 90,
            grokWeekly: 90,
            gpt5h: 100, gptWeekly: 100,
            copilotMonthly: 100);
        var settings = CreateTieredPrioritySettings();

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
        Check.Equal(0, copilot.RecommendationRank, "OFFにしたCopilotに順位が付いています");
        return Task.CompletedTask;
    }

    private static Task FiveHourReserveSwitchCheck()
    {
        // Claude は 5h 残14% (温存ライン15%以下) → 他モデルへバトンタッチ
        var items = CreateFullSuite(
            gemini5h: 75, geminiWeekly: 80, ext5h: 70, extWeekly: 80,
            claude5h: 14, claudeWeekly: 90,
            grokWeekly: 85,
            gpt5h: 100, gptWeekly: 95,
            copilotMonthly: 100);
        var settings = CreateTieredPrioritySettings();

        var summary = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        var claude = items.Single(x => x.ServiceType == AiServiceType.Claude);
        var gpt = items.Single(x => x.ServiceType == AiServiceType.GPT);

        Check.Equal(RecommendationTargetKey.AntigravityGemini, summary.TopCandidate!.TargetKey,
            "Claude温存時にAntigravity(Gemini)が1位になっていません");
        Check.Equal(AntigravityCardMode.Gemini, items.Single(x => x.ServiceType == AiServiceType.Gemini).RecommendedAntigravityMode,
            "Gemini 1位時のおすすめ枠がGeminiではありません");
        Check.True(claude.IsRecommendationReserveZone, "Claudeが温存ゾーン判定になっていません");
        Check.True(gpt.RecommendationRank < claude.RecommendationRank,
            "5h温存ライン以下のClaudeが快適なGPTより上位に残っています");

        // Geminiが5h温存ライン以下、外部モデルがリセット間近かつ余裕たっぷり → 外部モデルが1位になること
        var agy = items.Single(x => x.ServiceType == AiServiceType.Gemini);
        agy.PrimaryLimit.RemainingPercent = 13;
        agy.ExternalFiveHourLimit!.RemainingPercent = 94;
        agy.ExternalWeeklyLimit!.RemainingPercent = 94;
        agy.ExternalWeeklyLimit.ResetAt = BaseNow.AddDays(1.5);
        var summaryExternal = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        Check.Equal(RecommendationTargetKey.AntigravityExternal, summaryExternal.TopCandidate!.TargetKey,
            "Gemini温存・外部モデルリセット近時に外部モデルが1位になっていません");
        Check.Equal(AntigravityCardMode.External, agy.RecommendedAntigravityMode, "外部モデル1位時のおすすめ枠がExternalではありません");
        return Task.CompletedTask;
    }

    private static Task GptPinchHitterCheck()
    {
        // Antigravity 全枠・Claude・Grok がすべて温存ライン以下または枯渇 → 低優先のGPTが自動で1位に浮上
        var items = CreateFullSuite(
            gemini5h: 10, geminiWeekly: 60, ext5h: 0, extWeekly: 50,
            claude5h: 12, claudeWeekly: 40,
            grokWeekly: 8,
            gpt5h: 95, gptWeekly: 90,
            copilotMonthly: 100);
        var settings = CreateTieredPrioritySettings();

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
            gemini5h: 60, geminiWeekly: 35, ext5h: 60, extWeekly: 35,
            claude5h: 60, claudeWeekly: 35,
            grokWeekly: 75,
            gpt5h: 90, gptWeekly: 50,
            copilotMonthly: 100,
            defaultDaysLeft: 6.0,
            grokDaysLeft: 0.5);
        var settings = CreateTieredPrioritySettings();
        // 優先度は1段階30点。Grokを「やや低」(高との差3段階)にした構成で、リセット直前の大量余りなら上位を追い抜くこと
        settings.GetTargetConfig(RecommendationTargetKey.Grok).Priority = RecommendationPriority.MediumLow;

        var summary = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        Check.Equal(RecommendationTargetKey.Grok, summary.TopCandidate!.TargetKey,
            $"リセット間近で大幅余剰のGrokが1位に浮上していません: {summary.TopCandidate.DisplayName}");

        // ケース2: Grok があと5日あるのに残8%（週次温存ライン10%以下）→ 温存扱い
        var items2 = CreateFullSuite(
            gemini5h: 0, geminiWeekly: 50, ext5h: 0, extWeekly: 50,
            claude5h: 0, claudeWeekly: 50,
            grokWeekly: 8,
            gpt5h: 80, gptWeekly: 80,
            copilotMonthly: 100,
            defaultDaysLeft: 5.0);
        var summary2 = AiRecommendationService.EvaluateAndApply(items2, settings, BaseNow);
        var grokEntry = summary2.RankedCandidates.Single(c => c.TargetKey == RecommendationTargetKey.Grok);
        Check.True(grokEntry.IsReserveZone, "残り5日で残8%のGrokが温存ゾーンになっていません");

        // ケース3: Grok のリセットまであと18時間（24時間以内）なら残8%でも温存解除されて使い切り可能
        var grok = items2.Single(x => x.ServiceType == AiServiceType.Grok);
        grok.PrimaryLimit.ResetAt = BaseNow.AddHours(18);
        var summary3 = AiRecommendationService.EvaluateAndApply(items2, settings, BaseNow);
        var grokImminent = summary3.RankedCandidates.Single(c => c.TargetKey == RecommendationTargetKey.Grok);
        Check.True(!grokImminent.IsReserveZone, "リセット24時間以内のGrokが温存解除されていません");

        return Task.CompletedTask;
    }

    private static Task EarlierResetDatePriorityCheck()
    {
        // Antigravity(Gemini) はリセットまで6日(残100%)、Claude はリセットまで2日(残60%) → リセットが近い Claude が1位になること
        var items = CreateFullSuite(
            gemini5h: 100, geminiWeekly: 100, ext5h: 100, extWeekly: 100,
            claude5h: 80, claudeWeekly: 60,
            grokWeekly: 100,
            gpt5h: 100, gptWeekly: 100,
            copilotMonthly: 100,
            defaultDaysLeft: 6.0);
        var claude = items.Single(x => x.ServiceType == AiServiceType.Claude);
        claude.SecondaryLimit!.ResetAt = BaseNow.AddDays(2.0);
        claude.SecondaryLimit.ResetTimeText = ResetTimeFormatter.Format(claude.SecondaryLimit.ResetAt.Value, BaseNow, alwaysShowDate: true);

        var summary = AiRecommendationService.EvaluateAndApply(items, CreateTieredPrioritySettings(), BaseNow);
        Check.Equal(RecommendationTargetKey.Claude, summary.TopCandidate!.TargetKey,
            $"リセット日が近いClaudeが1位になっていません: {summary.TopCandidate.DisplayName}");
        Check.Equal(1, claude.RecommendationRank, "Claudeのカード順位が1ではありません");
        return Task.CompletedTask;
    }

    private static Task ImminentResetReleasesReserveCheck()
    {
        var settings = CreateTieredPrioritySettings();

        // ケース1: Claude は週次リセットまであと16時間・残50%だが、5h枠が12%(温存ライン15%以下)
        // → 週次リセットが24時間以内なので5h温存ラインが自動解除され、使い切り推奨で1位に浮上する
        var items = CreateFullSuite(
            gemini5h: 90, geminiWeekly: 90, ext5h: 90, extWeekly: 90,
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

    private static Task AntigravityNoAutoModeSwitchCheck()
    {
        var items = CreateFullSuite(
            gemini5h: 85, geminiWeekly: 85, ext5h: 80, extWeekly: 80,
            claude5h: 60, claudeWeekly: 60,
            grokWeekly: 50,
            gpt5h: 50, gptWeekly: 50,
            copilotMonthly: 100);
        var settings = CreateTieredPrioritySettings();
        var agy = items.Single(x => x.ServiceType == AiServiceType.Gemini);

        // 1. 最初は Gemini がおすすめ → 既定の Gemini 表示のまま順位バッジも出る
        AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        Check.Equal(AntigravityCardMode.Gemini, agy.EffectiveCardMode, "初回はGemini表示になる必要があります");
        Check.Equal(AntigravityCardMode.Gemini, agy.RecommendedAntigravityMode, "前提: 初回のおすすめ枠がGeminiではありません");
        Check.True(agy.IsRecommendationBadgeVisible, "Gemini表示中にGemini由来の順位バッジが表示されていません");

        // 2. Gemini が温存ライン(13%)に入り、外部モデル(94%・リセット近) がおすすめに変化しても表示は Gemini のまま。
        //    外部由来の順位バッジは隠れ、順位の欠番でユーザーが気づける
        agy.PrimaryLimit.RemainingPercent = 13;
        agy.ExternalFiveHourLimit!.RemainingPercent = 94;
        agy.ExternalWeeklyLimit!.RemainingPercent = 94;
        agy.ExternalWeeklyLimit.ResetAt = BaseNow.AddDays(1.5);
        AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        Check.Equal(AntigravityCardMode.External, agy.RecommendedAntigravityMode, "前提: 外部モデル時のおすすめ枠がExternalではありません");
        Check.Equal(AntigravityCardMode.Gemini, agy.EffectiveCardMode, "外部モデルへおすすめ変化時に表示が自動で外部へ切り替わりました");
        Check.True(!agy.IsRecommendationBadgeVisible, "Gemini表示中に外部由来の順位バッジが表示されています");

        // 3. ユーザーが手動で外部へ切り替えると順位バッジが出て、再評価しても表示は維持される
        agy.CycleCardMode();
        Check.True(agy.IsRecommendationBadgeVisible, "手動で外部表示にした時に順位バッジが表示されていません");
        AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        Check.Equal(AntigravityCardMode.External, agy.EffectiveCardMode, "再評価で手動切替した外部表示を上書きしました");

        // 4. 外部モデルが温存(8%)に入り Gemini が回復(90%)しておすすめが戻っても、表示は外部のまま
        agy.ExternalFiveHourLimit.RemainingPercent = 8;
        agy.PrimaryLimit.RemainingPercent = 90;
        AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        Check.Equal(AntigravityCardMode.Gemini, agy.RecommendedAntigravityMode, "前提: Gemini時のおすすめ枠がGeminiではありません");
        Check.Equal(AntigravityCardMode.External, agy.EffectiveCardMode, "Geminiへおすすめ変化時に表示が自動でGeminiへ切り替わりました");
        Check.True(!agy.IsRecommendationBadgeVisible, "外部表示中にGemini由来の順位バッジが表示されています");

        return Task.CompletedTask;
    }

    private static Task AntigravityRankBadgePerPanelCheck()
    {
        // Claude が1位、Antigravity は Gemini の5h枠が温存ライン以下で 外部枠が潤沢 → Antigravity の順位は 外部枠が根拠
        var items = CreateFullSuite(
            gemini5h: 10, geminiWeekly: 30, ext5h: 90, extWeekly: 90,
            claude5h: 100, claudeWeekly: 100,
            grokWeekly: 20,
            gpt5h: 40, gptWeekly: 40,
            copilotMonthly: 100);
        var settings = CreateTieredPrioritySettings();
        var agy = items.Single(x => x.ServiceType == AiServiceType.Gemini);

        var summary = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        Check.Equal(RecommendationTargetKey.Claude, summary.TopCandidate!.TargetKey,
            $"前提: Claudeが1位になっていません: {summary.TopCandidate.DisplayName}");
        Check.Equal(AntigravityCardMode.External, agy.RecommendedAntigravityMode,
            "前提: Antigravityの順位の根拠が外部枠になっていません");
        Check.True(agy.HasRecommendationRank && !agy.IsTopRecommended, "前提: Antigravityに2位以下の順位が付いていません");

        // 1. 順位バッジは 外部表示中だけ表示し、Gemini 表示中は隠す
        agy.CardMode = AntigravityCardMode.External;
        Check.True(agy.IsRecommendationBadgeVisible, "外部表示中に順位バッジが表示されていません");
        agy.CardMode = AntigravityCardMode.Gemini;
        Check.True(!agy.IsRecommendationBadgeVisible, "Gemini表示中に外部由来の順位バッジが表示されています");

        // 2. 単一枠のカードは従来どおり順位があれば常に表示
        foreach (var item in items.Where(x => x.ServiceType != AiServiceType.Gemini))
        {
            Check.Equal(item.HasRecommendationRank, item.IsRecommendationBadgeVisible,
                $"{item.DisplayName}: 単一枠カードの順位バッジ表示が順位有無と一致しません");
        }

        // 3. 右下カードの次点欄は Antigravity を AGY(枠名) で表記する
        Check.True(summary.NextCandidatesText.Contains("AGY(外部)"),
            $"次点欄にAGY(外部)が表示されていません: {summary.NextCandidatesText}");
        Check.True(!summary.NextCandidatesText.Contains("Antigravity"),
            $"次点欄に枠名なしのAntigravity表記が残っています: {summary.NextCandidatesText}");

        // 4. おすすめ解除後はどの枠でもバッジを出さない
        agy.ClearRecommendation();
        agy.CardMode = AntigravityCardMode.External;
        Check.True(!agy.IsRecommendationBadgeVisible, "おすすめ解除後も順位バッジが表示されています");

        return Task.CompletedTask;
    }

    private static Task FivePriorityLevelsCheck()
    {
        // 1. settings.json の既存数値 (低=0 / 中=1 / 高=2) は意味を変えない
        Check.Equal(0, (int)RecommendationPriority.Low, "低の保存値が0ではありません");
        Check.Equal(1, (int)RecommendationPriority.Medium, "中の保存値が1ではありません");
        Check.Equal(2, (int)RecommendationPriority.High, "高の保存値が2ではありません");
        var legacy = System.Text.Json.JsonSerializer.Deserialize<RecommendationTargetConfig>(
            "{\"Key\":2,\"IsEnabled\":true,\"Priority\":1}")!;
        Check.Equal(RecommendationPriority.Medium, legacy.Priority, "既存settings.jsonの中(1)が中として読み込まれません");
        var roundTrip = System.Text.Json.JsonSerializer.Deserialize<RecommendationTargetConfig>(
            System.Text.Json.JsonSerializer.Serialize(new RecommendationTargetConfig { Key = RecommendationTargetKey.AntigravityExternal, Priority = RecommendationPriority.MediumHigh }))!;
        Check.Equal(RecommendationPriority.MediumHigh, roundTrip.Priority, "やや高が保存・読込で維持されません");

        // 2. 加点: 「強め」は1段階30点 (高120 / やや高90 / 中60 / やや低30 / 低0)
        var strong = RecommendationPriorityWeight.Strong;
        Check.Equal(120.0, AiRecommendationService.GetPriorityPoints(RecommendationPriority.High, strong), "「強め」: 高の加点が120ではありません");
        Check.Equal(90.0, AiRecommendationService.GetPriorityPoints(RecommendationPriority.MediumHigh, strong), "「強め」: やや高の加点が90ではありません");
        Check.Equal(60.0, AiRecommendationService.GetPriorityPoints(RecommendationPriority.Medium, strong), "「強め」: 中の加点が60ではありません");
        Check.Equal(30.0, AiRecommendationService.GetPriorityPoints(RecommendationPriority.MediumLow, strong), "「強め」: やや低の加点が30ではありません");
        Check.Equal(0.0, AiRecommendationService.GetPriorityPoints(RecommendationPriority.Low, strong), "「強め」: 低の加点が0ではありません");
        //    「控えめ」は従来の配分 (高60 / やや高47.5 / 中35 / やや低17.5 / 低0)
        var mild = RecommendationPriorityWeight.Mild;
        Check.Equal(60.0, AiRecommendationService.GetPriorityPoints(RecommendationPriority.High, mild), "「控えめ」: 高の加点が60ではありません");
        Check.Equal(47.5, AiRecommendationService.GetPriorityPoints(RecommendationPriority.MediumHigh, mild), "「控えめ」: やや高の加点が47.5ではありません");
        Check.Equal(35.0, AiRecommendationService.GetPriorityPoints(RecommendationPriority.Medium, mild), "「控えめ」: 中の加点が35ではありません");
        Check.Equal(17.5, AiRecommendationService.GetPriorityPoints(RecommendationPriority.MediumLow, mild), "「控えめ」: やや低の加点が17.5ではありません");
        Check.Equal(0.0, AiRecommendationService.GetPriorityPoints(RecommendationPriority.Low, mild), "「控えめ」: 低の加点が0ではありません");

        // 3. Grok と GPT が同じ「中」で GPT がわずかに上回る状況 → Grok を「やや高」にすると Grok が上に来る
        var items = CreateFullSuite(
            gemini5h: 90, geminiWeekly: 90, ext5h: 90, extWeekly: 90,
            claude5h: 90, claudeWeekly: 90,
            grokWeekly: 80,
            gpt5h: 25, gptWeekly: 80,
            copilotMonthly: 100);
        var settings = new RecommendationSettings();
        double ScoreOf(RecommendationSummary sum, RecommendationTargetKey key) =>
            sum.RankedCandidates.Single(c => c.TargetKey == key).Score;

        var sameMedium = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        Check.True(ScoreOf(sameMedium, RecommendationTargetKey.GPT) > ScoreOf(sameMedium, RecommendationTargetKey.Grok),
            "前提: 同じ「中」ではGPTがGrokを上回る状況になっていません");

        settings.GetTargetConfig(RecommendationTargetKey.Grok).Priority = RecommendationPriority.MediumHigh;
        var grokMediumHigh = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        Check.True(ScoreOf(grokMediumHigh, RecommendationTargetKey.Grok) > ScoreOf(grokMediumHigh, RecommendationTargetKey.GPT),
            "Grokを「やや高」にしてもGPTより上位になりません");
        Check.Equal(30.0,
            ScoreOf(grokMediumHigh, RecommendationTargetKey.Grok) - ScoreOf(sameMedium, RecommendationTargetKey.Grok),
            "中→やや高の差分が30点ではありません");

        // 4. 設定画面: 5段階ボタンの選択状態が排他的に切り替わる
        var vm = new RecommendationSettingsViewModel(new RecommendationSettings(), () => { });
        var extRow = vm.Targets.Single(t => t.Key == RecommendationTargetKey.AntigravityExternal);
        extRow.SetPriorityCommand.Execute("MediumHigh");
        Check.True(extRow.IsMediumHighPriority && !extRow.IsHighPriority && !extRow.IsMediumPriority
            && !extRow.IsMediumLowPriority && !extRow.IsLowPriority, "やや高の選択状態が正しくありません");
        extRow.SetPriorityCommand.Execute("MediumLow");
        Check.True(extRow.IsMediumLowPriority && !extRow.IsMediumHighPriority, "やや低の選択状態が正しくありません");

        // 5. 設定画面: 優先度の効き方を切り替えると設定に反映され、説明文も変わる
        var weightSettings = new RecommendationSettings();
        var changed = 0;
        var weightVm = new RecommendationSettingsViewModel(weightSettings, () => changed++);
        Check.True(weightVm.IsStrongPriorityWeight && !weightVm.IsMildPriorityWeight, "既定の効き方が「強め」として選択されていません");
        var strongText = weightVm.PriorityWeightDescription;
        weightVm.SetPriorityWeightCommand.Execute("Mild");
        Check.Equal(RecommendationPriorityWeight.Mild, weightSettings.PriorityWeight, "「控えめ」の選択が設定に反映されていません");
        Check.True(weightVm.IsMildPriorityWeight && !weightVm.IsStrongPriorityWeight, "「控えめ」の選択状態が正しくありません");
        Check.True(weightVm.PriorityWeightDescription != strongText, "効き方を切り替えても説明文が変わりません");
        Check.Equal(1, changed, "効き方の変更が保存処理に通知されていません");
        weightVm.ResetDefaultsCommand.Execute(null);
        Check.Equal(RecommendationPriorityWeight.Strong, weightSettings.PriorityWeight, "初期設定に戻すで効き方が「強め」に戻りません");

        // 6. 設定画面: ペースメーターはおすすめモードと独立して切り替わる。項目のない旧設定では表示する
        Check.True(System.Text.Json.JsonSerializer.Deserialize<RecommendationSettings>("{\"IsEnabled\":true}")!.ShowSpeedMeter, "旧設定でペースメーターが非表示になりました");
        changed = 0;
        weightVm.ShowSpeedMeter = false;
        Check.Equal((false, true, 1), (weightSettings.ShowSpeedMeter, weightSettings.IsEnabled, changed), "ペースメーターのOFFが正しく反映されていません");
        weightVm.ResetDefaultsCommand.Execute(null);
        Check.True(weightSettings.ShowSpeedMeter, "初期設定に戻すでペースメーターが表示に戻りません");

        return Task.CompletedTask;
    }

    private static Task HigherPriorityFirstUntilOveruseCheck()
    {
        // 1. 実画面の再現: Antigravity(Gemini)が復活直後(5h/週次100%・リセット7日後)、
        //    GPT(やや高)は週次71%・リセット4.8日後 → リセットが近いGPTより、優先度「高」のGeminiを先に使う
        var items = CreateFullSuite(
            gemini5h: 100, geminiWeekly: 100, ext5h: 100, extWeekly: 100,
            claude5h: 80, claudeWeekly: 97,
            grokWeekly: 0,
            gpt5h: 100, gptWeekly: 71,
            copilotMonthly: 100);
        var agy = items.Single(x => x.ServiceType == AiServiceType.Gemini);
        var claude = items.Single(x => x.ServiceType == AiServiceType.Claude);
        var gpt = items.Single(x => x.ServiceType == AiServiceType.GPT);
        agy.PrimaryLimit.ResetAt = BaseNow.AddHours(5);
        agy.SecondaryLimit!.ResetAt = BaseNow.AddDays(7.0);
        agy.ExternalFiveHourLimit!.ResetAt = BaseNow.AddHours(5);
        agy.ExternalWeeklyLimit!.ResetAt = BaseNow.AddDays(7.0);
        claude.PrimaryLimit.ResetAt = BaseNow.AddHours(3.87);
        claude.SecondaryLimit!.ResetAt = BaseNow.AddDays(6.04);
        gpt.PrimaryLimit.ResetAt = BaseNow.AddHours(5);
        gpt.SecondaryLimit!.ResetAt = BaseNow.AddDays(4.76);

        // 利用者の実設定: Gemini/Claude=高, 外部=中, GPT=やや高, Grok=やや低, Copilot=OFF
        var settings = new RecommendationSettings();
        settings.GetTargetConfig(RecommendationTargetKey.AntigravityGemini).Priority = RecommendationPriority.High;
        settings.GetTargetConfig(RecommendationTargetKey.Claude).Priority = RecommendationPriority.High;
        settings.GetTargetConfig(RecommendationTargetKey.GPT).Priority = RecommendationPriority.MediumHigh;
        settings.GetTargetConfig(RecommendationTargetKey.Grok).Priority = RecommendationPriority.MediumLow;
        settings.GetTargetConfig(RecommendationTargetKey.Copilot).IsEnabled = false;

        var summary = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        Check.Equal(RecommendationTargetKey.Claude, summary.TopCandidate!.TargetKey, $"1位がClaudeではありません: {summary.TopCandidate.DisplayName}");
        Check.Equal(2, agy.RecommendationRank, "優先度「高」の復活直後のGeminiが、やや高のGPTより下になっています");
        Check.Equal(AntigravityCardMode.Gemini, agy.RecommendedAntigravityMode, "Antigravityの順位の根拠がGemini枠になっていません");
        Check.Equal(3, gpt.RecommendationRank, "やや高のGPTが3位になっていません");
        Check.True(summary.NextCandidatesText.StartsWith("2. AGY(Gemini)"), $"次点表示がAGY(Gemini)から始まっていません: {summary.NextCandidatesText}");

        //    同じ状況でも「控えめ」なら、リセットが2.2日早いGPT(やや高)がGemini(高)を追い抜く (従来の動き)
        settings.PriorityWeight = RecommendationPriorityWeight.Mild;
        AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        Check.Equal(2, gpt.RecommendationRank, "「控えめ」でリセットが近いGPTが2位になっていません");
        Check.Equal(3, agy.RecommendationRank, "「控えめ」でリセットが遠いGeminiが3位になっていません");
        settings.PriorityWeight = RecommendationPriorityWeight.Strong;

        // 2. 使い過ぎで継続が厳しい時は交代: Claude(高)の週次が残15%・リセット5日後 (温存ライン10%より上だがペース超過)
        //    → やや高のGPT(週次80%)へ交代する
        var items2 = CreateFullSuite(
            gemini5h: 100, geminiWeekly: 100, ext5h: 100, extWeekly: 100,
            claude5h: 60, claudeWeekly: 15,
            grokWeekly: 100,
            gpt5h: 100, gptWeekly: 80,
            copilotMonthly: 100,
            defaultDaysLeft: 5.0);
        var onlyClaudeAndGpt = new RecommendationSettings();
        foreach (var target in onlyClaudeAndGpt.Targets)
        {
            target.IsEnabled = target.Key is RecommendationTargetKey.Claude or RecommendationTargetKey.GPT;
        }
        onlyClaudeAndGpt.GetTargetConfig(RecommendationTargetKey.Claude).Priority = RecommendationPriority.High;
        onlyClaudeAndGpt.GetTargetConfig(RecommendationTargetKey.GPT).Priority = RecommendationPriority.MediumHigh;

        var overuse = AiRecommendationService.EvaluateAndApply(items2, onlyClaudeAndGpt, BaseNow);
        var claudeOveruse = overuse.RankedCandidates.Single(c => c.TargetKey == RecommendationTargetKey.Claude);
        Check.True(!claudeOveruse.IsReserveZone, "前提: Claude(週次15%)が温存ゾーンに入っています");
        Check.Equal(RecommendationTargetKey.GPT, overuse.TopCandidate!.TargetKey,
            $"使い過ぎ(週次残15%・残5日)のClaudeから、やや高のGPTへ交代していません: {overuse.TopCandidate.DisplayName}");

        // 3. 同じ状況でも Claude の週次に余裕があれば(残60%)、優先度「高」のClaudeを使い続ける
        items2.Single(x => x.ServiceType == AiServiceType.Claude).SecondaryLimit!.RemainingPercent = 60;
        var healthy = AiRecommendationService.EvaluateAndApply(items2, onlyClaudeAndGpt, BaseNow);
        Check.Equal(RecommendationTargetKey.Claude, healthy.TopCandidate!.TargetKey,
            $"週次に余裕のある優先度「高」のClaudeが1位になっていません: {healthy.TopCandidate.DisplayName}");

        return Task.CompletedTask;
    }

    private static Task CustomSettingsToggleCheck()
    {
        var items = CreateFullSuite(
            gemini5h: 80, geminiWeekly: 80, ext5h: 80, extWeekly: 80,
            claude5h: 80, claudeWeekly: 80,
            grokWeekly: 80,
            gpt5h: 80, gptWeekly: 80,
            copilotMonthly: 95,
            defaultDaysLeft: 5.0,
            copilotDaysLeft: 1.0);
        var settings = CreateTieredPrioritySettings();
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
        Check.True(items.All(x => x.IsRecommendationModeActive), "おすすめモード有効時に、順位のないカードも含めて見出し位置の切替フラグが立っていません");

        // 全体OFFで全カードの順位をクリア
        settings.IsEnabled = false;
        var disabledSummary = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        Check.True(!disabledSummary.IsEnabled, "全体OFFが反映されていません");
        Check.True(items.All(x => x.RecommendationRank == 0), "全体OFF後もカードの順位が残っています");
        Check.True(items.All(x => !x.IsRecommendationModeActive), "全体OFF後も見出しが下げた位置のままです");
        return Task.CompletedTask;
    }

    internal static void RunOnStaThread()
    {
        var items = CreateFullSuite(
            gemini5h: 85, geminiWeekly: 92, ext5h: 70, extWeekly: 80,
            claude5h: 65, claudeWeekly: 85,
            grokWeekly: 75,
            gpt5h: 95, gptWeekly: 90,
            copilotMonthly: 100);
        var settings = CreateTieredPrioritySettings();
        var summary = AiRecommendationService.EvaluateAndApply(items, settings, BaseNow);
        Check.True(summary.HasRecommendation, "UI検証用のおすすめ結果が生成できません");

        // ペースメーター: 余裕あり / やや速い / 使いすぎ / 未使用 をそろえて、文字が収まることも確認する
        var paces = new Dictionary<RecommendationTargetKey, UsagePaceProfile>();
        void SetFiveHour(AiServiceType type, double remaining, double elapsedHours)
        {
            var limit = items.Single(x => x.ServiceType == type).PrimaryLimit;
            limit.RemainingPercent = remaining;
            limit.ResetAt = BaseNow.AddHours(5 - elapsedHours);
        }
        SetFiveHour(AiServiceType.Claude, 65, 1.2);
        SetFiveHour(AiServiceType.GPT, 40, 1);
        foreach (var item in items) UsageSpeedMeter.Apply(item, paces, BaseNow);

        // 1. カード一覧の描画検証 (1位シアン枠 + 順位バッジ + コンパクト寸法154x174)
        var panel = new WrapPanel
        {
            Width = 474,
            Background = new SolidColorBrush(Color.FromRgb(22, 27, 25))
        };
        foreach (var item in items)
        {
            panel.Children.Add(new UsageCardView { DataContext = item, Width = 154, Margin = new Thickness(2) });
        }
        // 計器盤の桁が最も多くなる状態 (30分で99.6%使った199%/hと、週次平均100%/日) でも文字が収まること
        var widest = CreateFullSuite(80, 80, 80, 80, 80, 80, 80, 0.4, 0.4, 80).Single(x => x.ServiceType == AiServiceType.GPT);
        AiRecommendationService.EvaluateAndApply([widest], settings, BaseNow);
        widest.PrimaryLimit.ResetAt = BaseNow.AddHours(4.5);
        widest.SecondaryLimit!.ResetAt = BaseNow.AddDays(6.5);
        UsageSpeedMeter.Apply(widest, paces, BaseNow);
        Check.Equal(("199", "100"), (widest.CardSpeed!.RateText, widest.CardSpeed.Sub.Value), "前提: ペースと週次平均が3桁になっていません");
        panel.Children.Add(new UsageCardView { DataContext = widest, Width = 154, Margin = new Thickness(2) });
        // 週次枠がリセットまで持たないペースの表示 (黄: 日数、赤: 桁の多い時間)。数字の色と、文字が収まることを確認する
        foreach (var (weekly, elapsedDays, expected) in new[]
        {
            (76d, 1.16, new SpeedReadout("週次切れ", "3.7", "日後", PaceLevel.Fast)),
            (25d, 2.5, new SpeedReadout("週次切れ", "20", "時間後", PaceLevel.Excessive))
        })
        {
            var overused = CreateFullSuite(80, 80, 80, 80, 80, 80, 80, 33, weekly, 80).Single(x => x.ServiceType == AiServiceType.GPT);
            AiRecommendationService.EvaluateAndApply([overused], settings, BaseNow);
            overused.PrimaryLimit.ResetAt = BaseNow.AddHours(1.06);
            overused.SecondaryLimit!.ResetAt = BaseNow.AddDays(7 - elapsedDays);
            UsageSpeedMeter.Apply(overused, paces, BaseNow);
            Check.Equal(expected, overused.CardSpeed!.Range, "前提: 週次切れの表示になっていません");
            panel.Children.Add(new UsageCardView { DataContext = overused, Width = 154, Margin = new Thickness(2) });
        }

        panel.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        panel.Measure(new Size(474, 540));
        panel.Arrange(new Rect(0, 0, 474, 540));
        panel.UpdateLayout();
        panel.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        panel.UpdateLayout();

        foreach (UsageCardView card in panel.Children)
        {
            var item = (AiUsageItem)card.DataContext;
            Check.Equal(154d, card.ActualWidth, $"{item.DisplayName}: 順位バッジ追加でカード幅が変わりました");
            Check.Equal(174d, card.ActualHeight, $"{item.DisplayName}: ペースメーターを含むカード高さが174ではありません");

            var badge = card.FindName("RecommendationRankBadge") as Border
                ?? throw new InvalidOperationException($"{item.DisplayName}: 順位バッジが見つかりません");
            var expectedVisibility = item.IsRecommendationBadgeVisible ? Visibility.Visible : Visibility.Collapsed;
            Check.Equal(expectedVisibility, badge.Visibility, $"{item.DisplayName}: 順位バッジの表示状態が一致しません");

            var speedMeter = (Border)card.FindName("SpeedMeter");
            Check.Equal(item.CardSpeed == null ? Visibility.Collapsed : Visibility.Visible, speedMeter.Visibility,
                $"{item.DisplayName}: ペースメーターの表示状態が一致しません");
            foreach (var name in new[] { "SpeedRateText", "SpeedWindowText" })
            {
                var text = (TextBlock)card.FindName(name);
                if (speedMeter.Visibility != Visibility.Visible) continue;
                double shown = text.ActualWidth;
                text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Check.True(text.DesiredSize.Width <= shown + 0.5, $"{item.DisplayName}: ペースメーターの文字が切れています: {text.Text}");
            }
            if (item.CardSpeed != null)
            {
                var rate = new TextRange(((TextBlock)card.FindName("SpeedRateText")).ContentStart, ((TextBlock)card.FindName("SpeedRateText")).ContentEnd).Text;
                Check.Equal(item.CardSpeed.RateText + item.CardSpeed.RateUnit, rate, $"{item.DisplayName}: 中央の数字に単位が付いていません");
            }

            // 計器盤の左右の値も、中央のメーターに押されて切れないこと
            var readoutWidth = (speedMeter.ActualWidth - 6 - ((SpeedGauge)card.FindName("SpeedGauge")).ActualWidth) / 2;
            foreach (var name in new[] { "SpeedSub", "SpeedRange" })
            {
                if (speedMeter.Visibility != Visibility.Visible) continue;
                var texts = DetailViewChecks.Descendants<TextBlock>((ContentPresenter)card.FindName(name)).ToArray();
                Check.Equal(2, texts.Length, $"{item.DisplayName}: 計器盤の{name}に見出しと値がありません");
                // 週次枠がリセットまで持たない時だけ、左右の数字に同じ色が付く
                var valueColor = ((SolidColorBrush)texts[1].Inlines.OfType<Run>().First().Foreground).Color;
                var expectedColor = (name == "SpeedSub" ? item.CardSpeed!.Sub : item.CardSpeed!.Range).Level switch
                {
                    PaceLevel.Excessive => Color.FromRgb(0xF8, 0x71, 0x71),
                    PaceLevel.Fast => Color.FromRgb(0xFB, 0xBF, 0x24),
                    _ => Color.FromRgb(0xF3, 0xF4, 0xF6)
                };
                Check.Equal(expectedColor, valueColor, $"{item.DisplayName}: 計器盤の{name}の色が正しくありません");
                foreach (var text in texts)
                {
                    // 桁の多い値は縮めて収めるため、縮小後の幅で比べる。読めないほど小さくなってもいけない。
                    double scale = text.TransformToAncestor(card).TransformBounds(new Rect(0, 0, 100, 100)).Width / 100;
                    text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    double width = text.DesiredSize.Width * scale;
                    Check.True(width <= readoutWidth + 0.1, $"{item.DisplayName}: 計器盤の{name}が切れています ({width:F1} > {readoutWidth:F1})");
                    Check.True(scale >= 0.85, $"{item.DisplayName}: 計器盤の{name}が小さすぎます ({scale:F2}倍)");
                }
            }

            // おすすめモード有効時は、順位の有無に関係なく全カードの見出しを右2px・下3pxに移し、ロゴの左・上の余白をそろえつつ順位バッジとの重なりを防ぐ
            var header = card.FindName("CardHeader") as Grid
                ?? throw new InvalidOperationException($"{item.DisplayName}: 見出しが見つかりません");
            Check.Equal(new Thickness(2, 3, 0, 0), header.Margin, $"{item.DisplayName}: おすすめモード有効時の見出し位置が調整されていません");

            // 本文左側の制限名もロゴと同じく右へ2pxずらし、開始位置をそろえる (円グラフ側は右寄せのまま)
            foreach (var (name, expected) in new[]
            {
                ("PrimaryLimitTextColumn", new Thickness(2, 0, 0, 0)),
                ("SecondaryLimitTextColumn", new Thickness(2, 0, 0, 0)),
                ("SingleLimitTextColumn", new Thickness(2, 0, 2, 0))
            })
            {
                var column = card.FindName(name) as StackPanel
                    ?? throw new InvalidOperationException($"{item.DisplayName}: {name} が見つかりません");
                Check.Equal(expected, column.Margin, $"{item.DisplayName}: おすすめモード有効時に {name} がロゴと同じ開始位置になっていません");
            }
        }

        // おすすめモードOFF時は従来の見出し位置 (下余白2px) に戻る
        var offCard = new UsageCardView { DataContext = new AiUsageItem { ServiceType = AiServiceType.Claude, DisplayName = "Claude" }, Width = 154 };
        offCard.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        offCard.Measure(new Size(154, 174));
        offCard.Arrange(new Rect(0, 0, 154, 174));
        var offHeader = offCard.FindName("CardHeader") as Grid
            ?? throw new InvalidOperationException("OFF時の見出しが見つかりません");
        Check.Equal(new Thickness(0, 0, 0, 2), offHeader.Margin, "おすすめモードOFF時に見出しが従来位置へ戻りません");
        Check.Equal(new Thickness(0), ((StackPanel)offCard.FindName("PrimaryLimitTextColumn")).Margin, "おすすめモードOFF時に本文(上段)が従来位置へ戻りません");
        Check.Equal(new Thickness(0), ((StackPanel)offCard.FindName("SecondaryLimitTextColumn")).Margin, "おすすめモードOFF時に本文(下段)が従来位置へ戻りません");
        Check.Equal(new Thickness(0, 0, 2, 0), ((StackPanel)offCard.FindName("SingleLimitTextColumn")).Margin, "おすすめモードOFF時に本文(単一)が従来位置へ戻りません");

        SaveImage(panel, 474, 540, "cards-recommendation-planA.png");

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
        Check.Equal(6, itemsControl.Items.Count, "設定ポップアップの対象AI件数が6件ではありません");
        SaveImage(settingsView, 458, 282, "popup-recommendation-settings.png");

        AssertFuelEmptyDisplay();
        AssertPlanChangeDisplay();

        Console.WriteLine("成功: おすすめ最適化UI: 案A順位バッジ・1位ハイライト・カード寸法維持・設定ポップアップ表示");
    }

    /// <summary>表示中のカードで5時間枠の有無が変わった時に、Grokと同じ単一枠の表示と元の2段表示が切り替わるか。</summary>
    private static void AssertPlanChangeDisplay()
    {
        using var temp = new TemporaryDirectory();
        var fetcher = new PlanWindowTests.PlanFetcher(temp.FilePath("cache.json"));
        AiUsageItem[] items = [.. new[] { AiServiceType.GPT, AiServiceType.Claude, AiServiceType.Gemini }.Select(PlanWindowTests.CreateItem)];
        var panel = new WrapPanel { Width = 474, Background = new SolidColorBrush(Color.FromRgb(0x0B, 0x11, 0x0E)) };
        var cards = items.Select(item => new UsageCardView { DataContext = item, Width = 154, Margin = new Thickness(2) }).ToArray();
        foreach (var card in cards) panel.Children.Add(card);

        foreach (bool hasFiveHour in new[] { true, false, true, false })
        {
            fetcher.HasFiveHour = hasFiveHour;
            foreach (var item in items)
            {
                // アプリと同じく、取得は裏で行い、反映は画面のスレッドで行う。
                Task.Run(async () => { await foreach (var _ in fetcher.FetchEachAsync([item.ServiceType])) { } }).GetAwaiter().GetResult();
                fetcher.ApplyUsage(item);
                if (item.ServiceType == AiServiceType.Gemini) item.CardMode = AntigravityCardMode.External;
                UsageSpeedMeter.Apply(item, new Dictionary<RecommendationTargetKey, UsagePaceProfile>(), DateTime.Now);
            }
            panel.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
            panel.Measure(new Size(474, 180));
            panel.Arrange(new Rect(0, 0, 474, 180));
            panel.UpdateLayout();
            panel.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
            foreach (var card in cards)
            {
                string name = $"{((AiUsageItem)card.DataContext).DisplayName} (5時間枠={hasFiveHour})";
                Check.Equal((154d, 174d), (card.ActualWidth, card.ActualHeight), $"{name}: 枠の数でカードの寸法が変わりました");
                var ring = (FrameworkElement)card.FindName("SingleLimitRing");
                Check.Equal(!hasFiveHour, IsShown(ring), $"{name}: 単一枠の表示に切り替わっていません");
                Check.Equal(hasFiveHour, IsShown((FrameworkElement)card.FindName("PrimaryLimitPercentText")), $"{name}: 2段の表示に切り替わっていません");
                Check.Equal(hasFiveHour ? "70%" : "80%", ((TextBlock)card.FindName(hasFiveHour ? "PrimaryLimitPercentText" : "SingleLimitPercentText")).Text, $"{name}: 残量が合っていません");
            }
        }
        SaveImage(panel, 474, 180, "cards-weekly-only.png");

        static bool IsShown(DependencyObject? element)
        {
            for (; element != null; element = VisualTreeHelper.GetParent(element))
                if (element is UIElement { Visibility: not Visibility.Visible }) return false;
            return true;
        }
    }

    private static void AssertFuelEmptyDisplay()
    {
        var paces = new Dictionary<RecommendationTargetKey, UsagePaceProfile>();

        // 1. 単一枠 0% (Grok)
        var grokEmpty = CreateFullSuite(80, 80, 80, 80, 80, 80, 0, 80, 80, 80).Single(x => x.ServiceType == AiServiceType.Grok);
        // 2. 2段枠: 5時間のみ 0% (Claude)
        var claudeFiveHourEmpty = CreateFullSuite(80, 80, 80, 80, 0, 70, 80, 80, 80, 80).Single(x => x.ServiceType == AiServiceType.Claude);
        // 3. 2段枠: 週次のみ 0% (GPT/Codex)
        var gptWeeklyEmpty = CreateFullSuite(80, 80, 80, 80, 80, 80, 80, 50, 0, 80).Single(x => x.ServiceType == AiServiceType.GPT);
        // 4. 2段枠: 両方 0% (Antigravity / 外部枠は残ありで切替確認にも使う)
        var agyBothEmpty = CreateFullSuite(0, 0, 80, 85, 80, 80, 80, 80, 80, 80).Single(x => x.ServiceType == AiServiceType.Gemini);
        // 5. 未契約 0% (Copilot Free) → 使い切ったわけではないので EMPTY にしない
        var copilotUnsubscribed = CreateFullSuite(80, 80, 80, 80, 80, 80, 80, 80, 80, 0).Single(x => x.ServiceType == AiServiceType.Copilot);
        copilotUnsubscribed.SubTitle = "GitHub / Copilot Free";
        copilotUnsubscribed.CliInfo.IsSubscribed = false;
        copilotUnsubscribed.UpdateStatusAndCheckRecovery();
        // 6. 取得エラー "--" (Grok) → EMPTY にしない
        var grokError = CreateFullSuite(80, 80, 80, 80, 80, 80, 0, 80, 80, 80).Single(x => x.ServiceType == AiServiceType.Grok);
        grokError.PrimaryLimit.CustomDisplayPercentText = "--";
        grokError.PrimaryLimit.ResetTimeText = "再試行待ち";
        grokError.CliInfo.HasUsageError = true;
        grokError.UpdateStatusAndCheckRecovery();

        AiUsageItem[] emptyCases = [grokEmpty, claudeFiveHourEmpty, gptWeeklyEmpty, agyBothEmpty, copilotUnsubscribed, grokError];
        foreach (var item in emptyCases) UsageSpeedMeter.Apply(item, paces, BaseNow);

        var panel = new WrapPanel
        {
            Width = 474,
            Background = new SolidColorBrush(Color.FromRgb(22, 27, 25))
        };
        var cards = emptyCases.Select(item => new UsageCardView { DataContext = item, Width = 154, Margin = new Thickness(2) }).ToArray();
        foreach (var card in cards) panel.Children.Add(card);

        void LayoutPanel()
        {
            panel.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
            panel.Measure(new Size(474, 360));
            panel.Arrange(new Rect(0, 0, 474, 360));
            panel.UpdateLayout();
            panel.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
            panel.UpdateLayout();
        }
        LayoutPanel();

        var emptyIcon = Application.Current.Resources["FuelPumpEmptyImage"];
        var normalIcon = Application.Current.Resources["FuelPumpImage"];
        var emptyRed = Color.FromRgb(0xF8, 0x71, 0x71);

        void AssertFuelWarning(UsageCardView card, bool expectedWarning, string label)
        {
            var fuelIcon = (Image)card.FindName("FuelCaptionIcon");
            var fuelText = (TextBlock)card.FindName("FuelCaptionText");
            Check.Equal(expectedWarning ? emptyIcon : normalIcon, fuelIcon.Source, $"{label}: 給油機アイコンの警告色が期待と一致しません");
            var fg = ((SolidColorBrush)fuelText.Foreground).Color;
            Check.Equal(expectedWarning, fg == emptyRed, $"{label}: FUEL見出しの警告色が期待と一致しません");
            Check.Equal(expectedWarning, fuelIcon.Effect != null, $"{label}: 給油機アイコンの光彩が期待と一致しません");
        }

        // 寸法検証 (全カード 154x174 を維持)
        foreach (var card in cards)
        {
            var item = (AiUsageItem)card.DataContext;
            Check.Equal(154d, card.ActualWidth, $"{item.DisplayName}: EMPTY表示でカード幅が変わりました");
            Check.Equal(174d, card.ActualHeight, $"{item.DisplayName}: EMPTY表示でカード高さが変わりました");
        }

        // 1. 単一枠 0% (Grok): 大きい丸の中央に EMPTY、はみ出しなし、FUEL警告点灯
        var grokText = (TextBlock)cards[0].FindName("SingleLimitPercentText");
        Check.Equal("EMPTY", grokText.Text, "単一枠0%の丸の中央がEMPTYになっていません");
        Check.Equal(emptyRed, ((SolidColorBrush)grokText.Foreground).Color, "単一枠EMPTYの文字色が警告色ではありません");
        var grokTextBounds = grokText.TransformToAncestor(cards[0]).TransformBounds(new Rect(0, 0, grokText.ActualWidth, grokText.ActualHeight));
        Check.True(grokTextBounds.Width <= 35.0, $"単一枠EMPTYが丸の内径からはみ出しています: {grokTextBounds.Width:F1}px");
        AssertFuelWarning(cards[0], expectedWarning: true, "Grok 0%");

        // 2. 5時間のみ 0% (Claude): 上段 EMPTY + 小丸内 E、下段 70% + E非表示、FUEL警告点灯
        Check.Equal("EMPTY", ((TextBlock)cards[1].FindName("PrimaryLimitPercentText")).Text, "5時間枠0%がEMPTYになっていません");
        Check.Equal(Visibility.Visible, ((TextBlock)cards[1].FindName("PrimaryEmptyBadgeText")).Visibility, "5時間枠0%の小丸内にEが出ていません");
        Check.Equal("70%", ((TextBlock)cards[1].FindName("SecondaryLimitPercentText")).Text, "残量ありの週次枠が%表示のままになっていません");
        Check.Equal(Visibility.Collapsed, ((TextBlock)cards[1].FindName("SecondaryEmptyBadgeText")).Visibility, "残量ありの週次枠の小丸内にEが出ています");
        AssertFuelWarning(cards[1], expectedWarning: true, "Claude 5h 0%");

        // 3. 週次のみ 0% (GPT/Codex): 上段 50% + E非表示、下段 EMPTY + 小丸内 E、FUEL警告点灯
        Check.Equal("50%", ((TextBlock)cards[2].FindName("PrimaryLimitPercentText")).Text, "残量ありの5時間枠が%表示のままになっていません");
        Check.Equal(Visibility.Collapsed, ((TextBlock)cards[2].FindName("PrimaryEmptyBadgeText")).Visibility, "残量ありの5時間枠の小丸内にEが出ています");
        Check.Equal("EMPTY", ((TextBlock)cards[2].FindName("SecondaryLimitPercentText")).Text, "週次枠0%がEMPTYになっていません");
        Check.Equal(Visibility.Visible, ((TextBlock)cards[2].FindName("SecondaryEmptyBadgeText")).Visibility, "週次枠0%の小丸内にEが出ていません");
        AssertFuelWarning(cards[2], expectedWarning: true, "GPT 週次 0%");

        // 4. 両方 0% (Antigravity): 上下とも EMPTY + E、FUEL警告点灯
        Check.Equal("EMPTY", ((TextBlock)cards[3].FindName("PrimaryLimitPercentText")).Text, "Antigravity 5h 0%がEMPTYになっていません");
        Check.Equal(Visibility.Visible, ((TextBlock)cards[3].FindName("PrimaryEmptyBadgeText")).Visibility, "Antigravity 5h 0%の小丸内にEが出ていません");
        Check.Equal("EMPTY", ((TextBlock)cards[3].FindName("SecondaryLimitPercentText")).Text, "Antigravity 週次 0%がEMPTYになっていません");
        Check.Equal(Visibility.Visible, ((TextBlock)cards[3].FindName("SecondaryEmptyBadgeText")).Visibility, "Antigravity 週次 0%の小丸内にEが出ていません");
        AssertFuelWarning(cards[3], expectedWarning: true, "Antigravity 両方 0%");

        // EMPTY の4カードはすべてペースメーターを針0・--・停止中に止めていること
        foreach (int idx in new[] { 0, 1, 2, 3 })
        {
            var card = cards[idx];
            var item = (AiUsageItem)card.DataContext;
            var gauge = (SpeedGauge)card.FindName("SpeedGauge");
            var rateText = new TextRange(((TextBlock)card.FindName("SpeedRateText")).ContentStart,
                ((TextBlock)card.FindName("SpeedRateText")).ContentEnd).Text;
            var windowText = ((TextBlock)card.FindName("SpeedWindowText")).Text;
            Check.Equal((0d, "--", "停止中"), (gauge.Speed, rateText, windowText),
                $"{item.DisplayName}: EMPTYカードでペースメーターが停止していません");
        }

        // 5. 未契約 0% (Copilot Free): EMPTY にしない・給油警告灯も点灯しない
        Check.Equal("0%", ((TextBlock)cards[4].FindName("SingleLimitPercentText")).Text, "未契約の0%がEMPTYになってしまいました");
        AssertFuelWarning(cards[4], expectedWarning: false, "Copilot 未契約 0%");

        // 6. 取得エラー "--" (Grok): EMPTY にしない・給油警告灯も点灯しない
        Check.Equal("--", ((TextBlock)cards[5].FindName("SingleLimitPercentText")).Text, "取得エラー(--)がEMPTYになってしまいました");
        AssertFuelWarning(cards[5], expectedWarning: false, "Grok 取得エラー");

        // 視覚確認用の画像を保存 (Antigravity の切替テスト前に 6 パターン一覧を出力)
        SaveImage(panel, 474, 360, "cards-fuel-empty.png");

        // 7. Antigravity を残量ありの外部枠へ切り替えると EMPTY・E・給油警告灯が解除され、戻すと再点灯する
        agyBothEmpty.CycleCardMode();
        LayoutPanel();
        Check.Equal("80%", ((TextBlock)cards[3].FindName("PrimaryLimitPercentText")).Text, "外部枠(残あり)へ切替後も5hがEMPTYのままです");
        Check.Equal(Visibility.Collapsed, ((TextBlock)cards[3].FindName("PrimaryEmptyBadgeText")).Visibility, "外部枠(残あり)へ切替後も小丸にEが残っています");
        Check.Equal("85%", ((TextBlock)cards[3].FindName("SecondaryLimitPercentText")).Text, "外部枠(残あり)へ切替後も週次がEMPTYのままです");
        Check.Equal(Visibility.Collapsed, ((TextBlock)cards[3].FindName("SecondaryEmptyBadgeText")).Visibility, "外部枠(残あり)へ切替後も週次の小丸にEが残っています");
        AssertFuelWarning(cards[3], expectedWarning: false, "Antigravity 外部枠(残あり)");

        agyBothEmpty.CycleCardMode();
        LayoutPanel();
        Check.Equal("EMPTY", ((TextBlock)cards[3].FindName("PrimaryLimitPercentText")).Text, "Gemini枠(0%)へ戻した後にEMPTYが復帰していません");
        AssertFuelWarning(cards[3], expectedWarning: true, "Antigravity Gemini枠(0%)再表示");

        // 8. ペースメーターOFFのコンパクトカード (154x122) でも EMPTY が崩れず表示される
        var compactGrok = CreateFullSuite(80, 80, 80, 80, 80, 80, 0, 80, 80, 80).Single(x => x.ServiceType == AiServiceType.Grok);
        compactGrok.IsSpeedMeterEnabled = false;
        var compactCard = new UsageCardView { DataContext = compactGrok, Width = 154 };
        compactCard.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        compactCard.Measure(new Size(154, 122));
        compactCard.Arrange(new Rect(0, 0, 154, 122));
        compactCard.UpdateLayout();
        Check.Equal(122d, compactCard.ActualHeight, "ペースメーターOFF時のEMPTYカード高さが122ではありません");
        Check.Equal("EMPTY", ((TextBlock)compactCard.FindName("SingleLimitPercentText")).Text, "ペースメーターOFF時にEMPTYが表示されていません");

        Console.WriteLine("成功: 燃料0%(EMPTY)表示: 単一枠EMPTY・2段枠EMPTY+小丸E・給油警告灯・未契約/エラー除外・枠切替");
    }

    /// <summary>
    /// 優先度に差を付けた構成 (Gemini/Claude=高, 外部/GPT=中, Grok/Copilot=低、CopilotはOFF)。
    /// 既定値はすべて「有効・中」のため、優先度の効き方を前提とするシナリオではこれを明示的に使う。
    /// </summary>
    private static RecommendationSettings CreateTieredPrioritySettings()
    {
        var settings = new RecommendationSettings();
        settings.GetTargetConfig(RecommendationTargetKey.AntigravityGemini).Priority = RecommendationPriority.High;
        settings.GetTargetConfig(RecommendationTargetKey.Claude).Priority = RecommendationPriority.High;
        settings.GetTargetConfig(RecommendationTargetKey.Grok).Priority = RecommendationPriority.Low;
        settings.GetTargetConfig(RecommendationTargetKey.Copilot).Priority = RecommendationPriority.Low;
        settings.GetTargetConfig(RecommendationTargetKey.Copilot).IsEnabled = false;
        return settings;
    }

    private static List<AiUsageItem> CreateFullSuite(
        double gemini5h, double geminiWeekly, double ext5h, double extWeekly,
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
