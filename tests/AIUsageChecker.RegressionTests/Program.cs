using AIUsageChecker.RegressionTests;

var tests = UsageFetcherRecoveryTests.GetCases().Concat(GrokQuotaClientTests.GetCases())
    .Concat(ClaudeQuotaClientTests.GetCases())
    .Concat(SubscriptionStatusTests.GetCases())
    .Concat(AntigravityQuotaSourceTests.GetCases())
    .Concat(AgyQuotaClientTests.GetCases())
    .Concat(LanguageServerQuotaClientTests.GetCases())
    .Concat(CardDragDropTests.GetCases())
    .Concat(CliUpdateNotificationTests.GetCases())
    .Concat(ResetTimeTests.GetCases())
    .Concat(RecommendationTests.GetCases())
    .Concat(UsagePaceTests.GetCases())
    .Concat(PlanWindowTests.GetCases())
    .Concat(DockedSideViewTests.GetCases())
    .Append(new TestCase("詳細画面とカードドラッグの操作・配置", () =>
    {
        DetailViewChecks.Run();
        return Task.CompletedTask;
    })).ToArray();
int failures = 0;
foreach (var test in tests)
{
    try
    {
        await test.Run().WaitAsync(TimeSpan.FromSeconds(30));
        Console.WriteLine($"成功: {test.Name}");
    }
    catch (Exception ex)
    {
        failures++;
        Console.Error.WriteLine($"失敗: {test.Name}: {ex.Message}");
    }
}

Console.WriteLine($"回帰検証: {tests.Length - failures}/{tests.Length} 件成功");
return failures == 0 ? 0 : 1;
