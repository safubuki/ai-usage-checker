using System.IO;
using System.Net.Http;
using System.Text.Json;
using AIUsageChecker.Models;
using AIUsageChecker.Services;
using AIUsageChecker.ViewModels;

namespace AIUsageChecker.RegressionTests;

/// <summary>プランによって5時間枠・週次枠の有無が変わっても、表示と計算が自動で追従することを検証する。</summary>
internal static class PlanWindowTests
{
    private static readonly DateTime Now = new(2026, 11, 20, 12, 0, 0, DateTimeKind.Local);

    public static IEnumerable<TestCase> GetCases()
    {
        yield return new("枠の構成: GPTの枠は、応答の順番によらず長さで5時間枠と週次枠を見分ける", CodexWindowsByLength);
        yield return new("枠の構成: 5時間枠がなくなっても戻っても、カードとメーターが切り替わる", CardFollowsPlan);
        yield return new("枠の構成: プランが変わったら、前の構成の記録から消費ペースを推定しない", LearnsPerWindowSet);
        yield return new("枠の構成: 設定画面の枠の種類を、実際のプランに合わせる", SettingsShowActualWindows);
        yield return new("枠の構成: Antigravityの外部枠が片方だけでも、カードで切り替えられる", ExternalWithSingleWindow);
    }

    private static async Task CodexWindowsByLength()
    {
        long reset = new DateTimeOffset(DateTime.Now.AddDays(1)).ToUnixTimeSeconds();
        object Window(int seconds, double used) => new { limit_window_seconds = seconds, used_percent = used, reset_at = reset };
        object fiveHour = Window(18000, 30), weekly = Window(604800, 60);
        var cases = new (string Name, object? Primary, object? Secondary, double? FiveHour, double? Weekly)[]
        {
            ("通常", fiveHour, weekly, 70, 40),
            ("逆順", weekly, fiveHour, 70, 40),
            ("1つ目が週次だけ", weekly, null, null, 40),
            ("2つ目が週次だけ", null, weekly, null, 40),
            ("2つ目が5時間だけ", null, fiveHour, 70, null)
        };
        using var temp = new TemporaryDirectory();
        var authPath = temp.FilePath("fake-auth.json");
        await File.WriteAllTextAsync(authPath, """{"tokens":{"access_token":"dummy-token"}}""");
        foreach (var x in cases)
        {
            using var handler = new ResetTimeTests.QuotaHttpHandler(JsonSerializer.Serialize(new
            {
                plan_type = "pro", rate_limit = new { primary_window = x.Primary, secondary_window = x.Secondary }
            }));
            using var http = new HttpClient(handler);
            var data = (await new CodexQuotaClient(http).FetchCodexQuotaAsync(authPath))!;
            Check.True(data.IsSuccess, $"{x.Name}: 取得に失敗しました");
            Check.Equal((x.FiveHour, x.Weekly), (data.HasFiveHourLimit ? data.FiveHourRemainingPercent : (double?)null,
                data.HasWeeklyLimit ? data.WeeklyRemainingPercent : (double?)null), $"{x.Name}: 枠の種類を取り違えました");
        }
    }

    private static async Task CardFollowsPlan()
    {
        using var temp = new TemporaryDirectory();
        var fetcher = new PlanFetcher(temp.FilePath("cache.json"));
        foreach (var service in new[] { AiServiceType.GPT, AiServiceType.Claude })
        {
            var item = CreateItem(service);
            foreach (var (fiveHour, weekly) in new[] { (true, true), (false, true), (true, false), (false, true), (true, true) })
            {
                (fetcher.HasFiveHour, fetcher.HasWeekly) = (fiveHour, weekly);
                await fetcher.FetchUsageAsync(item);
                UsageSpeedMeter.Apply(item, new Dictionary<RecommendationTargetKey, UsagePaceProfile>(), DateTime.Now);
                string name = $"{service} (5時間枠={fiveHour}, 週次枠={weekly})";
                Check.Equal((fiveHour ? "5時間制限" : "週次制限", fiveHour && weekly), (item.CardPrimaryLimit.Title, item.CardSecondaryLimit != null), $"{name}: カードの枠が合っていません");
                Check.Equal((fiveHour ? "5時間枠" : "週次枠", fiveHour ? "%/h" : "%/日"), (item.CardSpeed!.WindowLabel, item.CardSpeed.RateUnit), $"{name}: メーターの枠が合っていません");
                Check.Equal(fiveHour && weekly ? 2 : 1, item.AllLimits.Count, $"{name}: 詳細画面に前のプランの枠が残っています");
                Check.True(!item.IsRecoveredGlowActive && !item.IsAnyCardLimitEmpty, $"{name}: 切り替わりを回復や枯渇と誤認しました");
            }
        }
    }

    private static Task LearnsPerWindowSet()
    {
        using var temp = new TemporaryDirectory();
        var history = new UsageHistoryService(temp.FilePath("history.json"));
        double Record(DateTime start, double? fiveHour, double fiveHourStep, double weekly, double weeklyStep)
        {
            for (int i = 0; i <= 12; i++)
            {
                var at = start.AddMinutes(i * 5);
                history.Record(RecommendationTargetKey.GPT, new UsageSample(at, at, fiveHour - fiveHourStep * i, weekly - weeklyStep * i,
                    fiveHour.HasValue ? start.AddHours(5) : null, Now.AddDays(5)));
            }
            return weekly - weeklyStep * 12;
        }
        UsagePaceProfile Profile() => history.GetProfiles(Now)[RecommendationTargetKey.GPT];

        // 前のプラン: 5時間枠を1時間に48%、週次枠を12%使う
        Record(Now.AddDays(-2), 100, 4, 90, 1);
        double before = Profile().LongTermPerHour!.Value;
        Check.True(Math.Abs(before - 12) < 0.5, $"前提: 前のプランのペースが違います: {before:F1}");

        // 5時間枠のない上位プランでは、同じ作業でも週次枠は1時間に2.4%しか減らない
        Record(Now.AddHours(-3), null, 0, 95, 0.2);
        var after = Profile();
        Check.True(Math.Abs(after.LongTermPerHour!.Value - 2.4) < 0.2, $"前のプランの記録から推定しています: {after.LongTermPerHour:F1}");
        Check.True(after.FiveHourPerHour == null && after.LongTermPerFiveHour == null, "なくなった5時間枠のペースが残っています");

        // 元のプランに戻れば、その時の記録をまた使う
        history.Record(RecommendationTargetKey.GPT, new UsageSample(Now, Now, 100, 90, Now.AddHours(5), Now.AddDays(7)));
        Check.True(Profile().FiveHourPerHour is > 40, "元の構成に戻しても、以前の記録を使っていません");
        return Task.CompletedTask;
    }

    private static async Task SettingsShowActualWindows()
    {
        using var temp = new TemporaryDirectory();
        var fetcher = new PlanFetcher(temp.FilePath("cache.json"));
        AiUsageItem[] items = [CreateItem(AiServiceType.GPT), CreateItem(AiServiceType.Claude)];
        var vm = new RecommendationSettingsViewModel(new RecommendationSettings(), () => { });
        string Summary(RecommendationTargetKey key) => vm.Targets.Single(x => x.Key == key).WindowSummary;
        async Task Apply(bool fiveHour, bool weekly)
        {
            (fetcher.HasFiveHour, fetcher.HasWeekly) = (fiveHour, weekly);
            foreach (var item in items) await fetcher.FetchUsageAsync(item);
            vm.UpdateWindowSummaries(items);
        }

        vm.UpdateWindowSummaries(items);
        Check.Equal("5h + 週次", Summary(RecommendationTargetKey.GPT), "取得前の既定の表示が変わりました");
        var notified = new List<string?>();
        vm.Targets.Single(x => x.Key == RecommendationTargetKey.GPT).PropertyChanged += (_, e) => notified.Add(e.PropertyName);
        await Apply(false, true);
        Check.Equal(("週次のみ", "週次のみ"), (Summary(RecommendationTargetKey.GPT), Summary(RecommendationTargetKey.Claude)), "5時間枠のないプランを反映していません");
        Check.True(notified.Contains("WindowSummary"), "表示の変更が画面へ通知されていません");
        await Apply(true, false);
        Check.Equal("5hのみ", Summary(RecommendationTargetKey.GPT), "週次枠のないプランを反映していません");
        await Apply(true, true);
        Check.Equal("5h + 週次", Summary(RecommendationTargetKey.GPT), "両方の枠があるプランへ戻りません");
        Check.Equal(("週次のみ", "月次"), (Summary(RecommendationTargetKey.Grok), Summary(RecommendationTargetKey.Copilot)), "ほかのAIの表示が変わりました");
    }

    private static async Task ExternalWithSingleWindow()
    {
        using var temp = new TemporaryDirectory();
        var fetcher = new PlanFetcher(temp.FilePath("cache.json"));
        var item = CreateItem(AiServiceType.Gemini);
        foreach (var (fiveHour, weekly) in new[] { (true, true), (false, true), (true, false) })
        {
            (fetcher.HasFiveHour, fetcher.HasWeekly) = (fiveHour, weekly);
            await fetcher.FetchUsageAsync(item);
            item.CardMode = AntigravityCardMode.External;
            UsageSpeedMeter.Apply(item, new Dictionary<RecommendationTargetKey, UsagePaceProfile>(), DateTime.Now);
            string name = $"外部枠 (5時間枠={fiveHour}, 週次枠={weekly})";
            Check.True(item.HasCardModeSwitch && item.IsShowingExternal, $"{name}: カードで切り替えられません");
            Check.Equal((fiveHour ? "5時間制限 外部" : "週次制限 外部", fiveHour && weekly), (item.CardPrimaryLimit.Title, item.CardSecondaryLimit != null), $"{name}: カードの枠が合っていません");
            Check.Equal(fiveHour ? "5時間枠" : "週次枠", item.CardSpeed?.WindowLabel, $"{name}: メーターの枠が合っていません");
        }
    }

    internal static AiUsageItem CreateItem(AiServiceType service)
    {
        var item = InitialCatalogFactory.CreateInitialServices(null).Single(x => x.ServiceType == service);
        item.CliInfo.IsInstalled = true;
        item.CliInfo.IsBusy = false;
        return item;
    }

    /// <summary>5時間枠・週次枠の有無を切り替えられる、偽の取得元。残量は5時間枠70%・週次枠80%で固定する。</summary>
    internal sealed class PlanFetcher(string cacheFilePath) : UsageFetcherService(cacheFilePath)
    {
        public bool HasFiveHour { get; set; } = true;
        public bool HasWeekly { get; set; } = true;

        protected override Task<CodexQuotaData?> FetchCodexQuotaAsync() => Task.FromResult<CodexQuotaData?>(new()
        {
            IsSuccess = true, PlanType = HasFiveHour ? "plus" : "pro",
            HasFiveHourLimit = HasFiveHour, FiveHourRemainingPercent = 70, FiveHourResetAt = DateTime.Now.AddHours(3), FiveHourResetText = "18:00 リセット",
            HasWeeklyLimit = HasWeekly, WeeklyRemainingPercent = 80, WeeklyResetAt = DateTime.Now.AddDays(4), WeeklyResetText = "11/24 12:00 リセット"
        });

        protected override Task<ClaudeQuotaData> FetchClaudeQuotaAsync() => Task.FromResult(new ClaudeQuotaData
        {
            IsSuccess = true, IsSubscribed = true,
            HasFiveHourLimit = HasFiveHour, FiveHourRemainingPercent = 70, FiveHourResetAt = DateTime.Now.AddHours(3), FiveHourResetText = "18:00 リセット",
            HasWeeklyLimit = HasWeekly, WeeklyRemainingPercent = 80, WeeklyResetAt = DateTime.Now.AddDays(4), WeeklyResetText = "11/24 12:00 リセット"
        });

        protected override Task<List<QuotaGroup>?> FetchGeminiQuotaAsync()
        {
            QuotaBucket fiveHour = new() { Window = "5h", RemainingFraction = 0.7, ResetTime = DateTime.UtcNow.AddHours(3).ToString("O") };
            QuotaBucket weekly = new() { Window = "weekly", RemainingFraction = 0.8, ResetTime = DateTime.UtcNow.AddDays(4).ToString("O") };
            return Task.FromResult<List<QuotaGroup>?>(
            [
                new() { DisplayName = "Gemini models", Buckets = [fiveHour, weekly] },
                new() { DisplayName = "Claude and GPT models", Buckets = [.. new[] { HasFiveHour ? fiveHour : null, HasWeekly ? weekly : null }.OfType<QuotaBucket>()] }
            ]);
        }
    }
}
