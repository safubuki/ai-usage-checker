using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using AIUsageChecker.Models;

namespace AIUsageChecker.Services;

public class CodexQuotaData
{
    public bool IsSuccess { get; set; }
    public bool IsAuthRequired { get; set; }
    public string PlanType { get; set; } = "";
    public bool HasFiveHourLimit { get; set; }
    public double FiveHourRemainingPercent { get; set; }
    public string FiveHourResetText { get; set; } = "";
    public DateTime? FiveHourResetAt { get; set; }
    public bool HasWeeklyLimit { get; set; }
    public double WeeklyRemainingPercent { get; set; }
    public string WeeklyResetText { get; set; } = "";
    public DateTime? WeeklyResetAt { get; set; }
    public double ReserveRemainingPercent { get; set; }
    public string ReserveResetText { get; set; } = "";
    public DateTime? ReserveResetAt { get; set; }
    public int ResetCreditsAvailableCount { get; set; }
    public List<ResetCreditInfo> ResetCredits { get; set; } = new();
    public string ErrorMessage { get; set; } = "";

    // plan_type はサーバーが返す現在の契約。不明な場合は未契約と決めつけない。
    [JsonIgnore]
    public bool IsSubscribed => !PlanType.Equals("free", StringComparison.OrdinalIgnoreCase);
}

public class CodexQuotaClient
{
    private static readonly HttpClient SharedHttpClient = new() { Timeout = TimeSpan.FromSeconds(12) };
    private readonly HttpClient _httpClient;

    public event Action<string>? LogOutputReceived;

    public CodexQuotaClient(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? SharedHttpClient;
    }

    public static string GetAuthFilePath()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(userProfile, ".codex", "auth.json");
    }

    public static bool IsAuthFileExists()
    {
        return File.Exists(GetAuthFilePath());
    }

    public Task<CodexQuotaData?> FetchCodexQuotaAsync()
    {
        return FetchCodexQuotaAsync(GetAuthFilePath());
    }

    internal async Task<CodexQuotaData?> FetchCodexQuotaAsync(string authFile)
    {
        try
        {
            if (!File.Exists(authFile))
            {
                LogOutputReceived?.Invoke("[Codex] auth.json が見つかりません。'codex login' を実行してください。");
                return new CodexQuotaData
                {
                    IsSuccess = false,
                    IsAuthRequired = true,
                    ErrorMessage = "auth.json が見つかりません ('codex login' が必要)"
                };
            }

            LogOutputReceived?.Invoke($"[Codex] 認証情報確認: {authFile}");

            using var authDoc = await ReadAuthDocumentAsync(authFile);

            string? accessToken = null;
            string? accountId = null;

            if (authDoc.RootElement.TryGetProperty("tokens", out var tokensElem))
            {
                if (tokensElem.TryGetProperty("access_token", out var atElem))
                    accessToken = atElem.GetString();
                if (tokensElem.TryGetProperty("account_id", out var accElem))
                    accountId = accElem.GetString();
            }

            if (string.IsNullOrEmpty(accessToken))
            {
                LogOutputReceived?.Invoke("[Codex] access_token が見つかりません。再ログインが必要です。");
                return new CodexQuotaData
                {
                    IsSuccess = false,
                    IsAuthRequired = true,
                    ErrorMessage = "access_token が見つかりません (再ログインが必要)"
                };
            }

            LogOutputReceived?.Invoke("[Codex] GET https://chatgpt.com/backend-api/wham/usage 送信中...");

            using var response = await SendUsageRequestWithRetryAsync(accessToken, accountId);
            if (!response.IsSuccessStatusCode)
            {
                LogOutputReceived?.Invoke($"[Codex] HTTP エラー: {(int)response.StatusCode} {response.ReasonPhrase}");
                return new CodexQuotaData
                {
                    IsSuccess = false,
                    IsAuthRequired = response.StatusCode == System.Net.HttpStatusCode.Unauthorized,
                    ErrorMessage = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}"
                };
            }

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var result = new CodexQuotaData { IsSuccess = true };
            var localNow = DateTime.Now;

            if (root.TryGetProperty("plan_type", out var planElem))
            {
                result.PlanType = planElem.GetString() ?? "";
                LogOutputReceived?.Invoke($"[Codex] 契約状況確認: plan_type={(string.IsNullOrEmpty(result.PlanType) ? "なし" : result.PlanType)} → {(result.IsSubscribed ? "契約中" : "未契約 (無料プラン)")}");
            }

            // rate_limit 解析
            if (root.TryGetProperty("rate_limit", out var rlElem))
            {
                // primary_window
                if (rlElem.TryGetProperty("primary_window", out var pwElem) && pwElem.ValueKind != JsonValueKind.Null)
                {
                    long windowSec = pwElem.TryGetProperty("limit_window_seconds", out var lws) ? lws.GetInt64() : 18000;
                    double used = pwElem.TryGetProperty("used_percent", out var up) ? up.GetDouble() : 0.0;
                    double remaining = Math.Max(0.0, 100.0 - used);
                    string resetText = "";
                    DateTime? resetAt = null;

                    if (pwElem.TryGetProperty("reset_at", out var rAt))
                    {
                        var dt = DateTimeOffset.FromUnixTimeSeconds(rAt.GetInt64()).LocalDateTime;
                        resetAt = dt;
                        resetText = ResetTimeFormatter.Format(dt, localNow, alwaysShowDate: windowSec > 21600);
                        if (remaining <= 0.0) resetText += " (枯渇)";
                    }

                    // 5時間枠 (<= 6時間) か 週次枠 (> 6時間) かを判定
                    if (windowSec <= 21600)
                    {
                        result.HasFiveHourLimit = true;
                        result.FiveHourRemainingPercent = remaining;
                        result.FiveHourResetText = resetText;
                        result.FiveHourResetAt = resetAt;
                    }
                    else
                    {
                        result.HasWeeklyLimit = true;
                        result.WeeklyRemainingPercent = remaining;
                        result.WeeklyResetText = resetText;
                        result.WeeklyResetAt = resetAt;
                    }
                }

                // secondary_window
                if (rlElem.TryGetProperty("secondary_window", out var swElem) && swElem.ValueKind != JsonValueKind.Null)
                {
                    long windowSec = swElem.TryGetProperty("limit_window_seconds", out var lws) ? lws.GetInt64() : 604800;
                    double used = swElem.TryGetProperty("used_percent", out var up) ? up.GetDouble() : 0.0;
                    double remaining = Math.Max(0.0, 100.0 - used);
                    string resetText = "";
                    DateTime? resetAt = null;

                    if (swElem.TryGetProperty("reset_at", out var rAt))
                    {
                        var dt = DateTimeOffset.FromUnixTimeSeconds(rAt.GetInt64()).LocalDateTime;
                        resetAt = dt;
                        resetText = ResetTimeFormatter.Format(dt, localNow, alwaysShowDate: true);
                    }

                    result.HasWeeklyLimit = true;
                    result.WeeklyRemainingPercent = remaining;
                    result.WeeklyResetText = resetText;
                    result.WeeklyResetAt = resetAt;
                }
            }

            // additional_rate_limits (gpt-reserve)
            if (root.TryGetProperty("additional_rate_limits", out var addElem) && addElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in addElem.EnumerateArray())
                {
                    if (item.TryGetProperty("limit_name", out var ln) && ln.GetString() == "gpt-reserve")
                    {
                        if (item.TryGetProperty("rate_limit", out var subRl) && subRl.TryGetProperty("primary_window", out var subPw) && subPw.ValueKind != JsonValueKind.Null)
                        {
                            double used = subPw.TryGetProperty("used_percent", out var up) ? up.GetDouble() : 0.0;
                            result.ReserveRemainingPercent = Math.Max(0.0, 100.0 - used);

                            if (subPw.TryGetProperty("reset_at", out var rAt))
                            {
                                var dt = DateTimeOffset.FromUnixTimeSeconds(rAt.GetInt64()).LocalDateTime;
                                result.ReserveResetAt = dt;
                                result.ReserveResetText = ResetTimeFormatter.Format(dt, localNow, alwaysShowDate: true);
                            }
                        }
                    }
                }
            }

            // rate_limit_reset_credits (usage エンドポイントからの件数取得)
            if (root.TryGetProperty("rate_limit_reset_credits", out var rcElem))
            {
                if (rcElem.TryGetProperty("available_count", out var acElem))
                {
                    result.ResetCreditsAvailableCount = acElem.GetInt32();
                }
            }

            if (!result.HasFiveHourLimit && !result.HasWeeklyLimit)
            {
                result.IsSuccess = false;
                result.ErrorMessage = "利用枠情報が応答に含まれていません";
                LogOutputReceived?.Invoke("[Codex] 利用枠情報を解析できませんでした。取得エラーとして扱います");
                return result;
            }

            // 詳細なリセット権（リセットチケット）情報（件数・Expire日時・タイトル）を取得
            await FetchResetCreditsDetailAsync(accessToken, accountId, result);

            string limitSummary = result.HasFiveHourLimit && result.HasWeeklyLimit 
                ? $"5h枠={result.FiveHourRemainingPercent:F0}% ({result.FiveHourResetText}), 週次枠={result.WeeklyRemainingPercent:F0}% ({result.WeeklyResetText})"
                : result.HasWeeklyLimit 
                    ? $"週次枠のみ={result.WeeklyRemainingPercent:F0}% ({result.WeeklyResetText})"
                    : $"5h枠のみ={result.FiveHourRemainingPercent:F0}% ({result.FiveHourResetText})";

            if (result.ResetCreditsAvailableCount > 0)
            {
                string expireSummary = result.ResetCredits.Count > 0 && result.ResetCredits[0].ExpiresAt.HasValue
                    ? $", リセット権={result.ResetCreditsAvailableCount}件 (最短Expire={result.ResetCredits[0].FormattedExpiresAt})"
                    : $", リセット権={result.ResetCreditsAvailableCount}件";
                LogOutputReceived?.Invoke($"[Codex] 取得完了: プラン={result.PlanType.ToUpper()}, {limitSummary}, 予備枠={result.ReserveRemainingPercent:F0}%{expireSummary}");
            }
            else
            {
                LogOutputReceived?.Invoke($"[Codex] 取得完了: プラン={result.PlanType.ToUpper()}, {limitSummary}, 予備枠={result.ReserveRemainingPercent:F0}%");
            }

            return result;
        }
        catch (Exception ex)
        {
            LogOutputReceived?.Invoke($"[Codex] 取得例外: {ex.Message}");
            return null;
        }
    }

    private async Task<HttpResponseMessage> SendUsageRequestWithRetryAsync(string accessToken, string? accountId)
    {
        const int maxAttempts = 2;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://chatgpt.com/backend-api/wham/usage");
            request.Headers.Add("Authorization", $"Bearer {accessToken}");
            request.Headers.Add("User-Agent", "codex/0.153.4");
            request.Headers.Add("Accept", "application/json");

            if (!string.IsNullOrEmpty(accountId))
            {
                request.Headers.Add("ChatGPT-Account-ID", accountId);
            }

            try
            {
                var response = await _httpClient.SendAsync(request);
                if (attempt == maxAttempts || !IsTransientStatus(response.StatusCode))
                {
                    return response;
                }

                var retryAfter = response.Headers.RetryAfter;
                var requestedDelay = retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow);
                if (requestedDelay > TimeSpan.FromSeconds(5))
                {
                    return response; // 長い待機が指示された場合は次回の定期更新に任せる
                }

                var delay = requestedDelay.HasValue
                    ? TimeSpan.FromTicks(Math.Max(0, requestedDelay.Value.Ticks))
                    : TimeSpan.FromSeconds(1);
                LogOutputReceived?.Invoke($"[Codex] HTTP {(int)response.StatusCode} のため {delay.TotalSeconds:F0} 秒後に再試行します");
                response.Dispose();
                await Task.Delay(delay);
            }
            catch (Exception ex) when (attempt < maxAttempts && (ex is HttpRequestException || ex is TaskCanceledException))
            {
                LogOutputReceived?.Invoke($"[Codex] 通信が一時的に失敗したため再試行します: {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
        }

        throw new InvalidOperationException("Codex の再試行回数を超えました");
    }

    private static bool IsTransientStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)statusCode >= 500;

    private async Task<JsonDocument> ReadAuthDocumentAsync(string authFile)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                return JsonDocument.Parse(await File.ReadAllTextAsync(authFile));
            }
            catch (Exception ex) when (attempt == 1 && (ex is IOException || ex is JsonException))
            {
                LogOutputReceived?.Invoke("[Codex] 認証ファイルの読み取りに失敗したため再試行します");
                await Task.Delay(200);
            }
        }

        throw new InvalidOperationException("Codex 認証ファイルの再読み取りに失敗しました");
    }

    private async Task FetchResetCreditsDetailAsync(string accessToken, string? accountId, CodexQuotaData result)
    {
        try
        {
            LogOutputReceived?.Invoke("[Codex] リセット権(チケット)情報取得中...");

            using var resetRequest = new HttpRequestMessage(HttpMethod.Get, "https://chatgpt.com/backend-api/wham/rate-limit-reset-credits");
            resetRequest.Headers.Add("Authorization", $"Bearer {accessToken}");
            resetRequest.Headers.Add("User-Agent", "codex/0.153.4");
            resetRequest.Headers.Add("Accept", "application/json");

            if (!string.IsNullOrEmpty(accountId))
            {
                resetRequest.Headers.Add("ChatGPT-Account-ID", accountId);
            }

            using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var resetResponse = await _httpClient.SendAsync(resetRequest, timeout.Token);
            if (!resetResponse.IsSuccessStatusCode)
            {
                LogOutputReceived?.Invoke($"[Codex] リセット権API応答: {(int)resetResponse.StatusCode} (スキップ)");
                return;
            }

            var resetJson = await resetResponse.Content.ReadAsStringAsync();
            using var resetDoc = JsonDocument.Parse(resetJson);
            var resetRoot = resetDoc.RootElement;

            if (resetRoot.TryGetProperty("available_count", out var ac))
            {
                result.ResetCreditsAvailableCount = ac.GetInt32();
            }

            if (resetRoot.TryGetProperty("credits", out var creditsArray) && creditsArray.ValueKind == JsonValueKind.Array)
            {
                var list = new List<ResetCreditInfo>();
                foreach (var cElem in creditsArray.EnumerateArray())
                {
                    string status = cElem.TryGetProperty("status", out var st) ? st.GetString() ?? "" : "";
                    // 利用可能 (available) なリセット権を抽出
                    if (!string.IsNullOrEmpty(status) && status != "available")
                    {
                        continue;
                    }

                    string id = cElem.TryGetProperty("id", out var idElem) ? idElem.GetString() ?? "" : "";
                    string resetType = cElem.TryGetProperty("reset_type", out var rtElem) ? rtElem.GetString() ?? "" : "";
                    string title = cElem.TryGetProperty("title", out var tElem) ? tElem.GetString() ?? "利用枠リセット権" : "利用枠リセット権";
                    string desc = cElem.TryGetProperty("description", out var dElem) ? dElem.GetString() ?? "" : "";

                    DateTime? grantedAt = null;
                    if (cElem.TryGetProperty("granted_at", out var gElem) && DateTime.TryParse(gElem.GetString(), out var gDt))
                    {
                        grantedAt = gDt;
                    }

                    DateTime? expiresAt = null;
                    if (cElem.TryGetProperty("expires_at", out var exElem) && DateTime.TryParse(exElem.GetString(), out var exDt))
                    {
                        expiresAt = exDt;
                    }

                    list.Add(new ResetCreditInfo
                    {
                        Id = id,
                        ResetType = resetType,
                        Status = string.IsNullOrEmpty(status) ? "available" : status,
                        Title = title,
                        Description = desc,
                        GrantedAt = grantedAt,
                        ExpiresAt = expiresAt
                    });
                }

                // 失効日時（ExpiresAt）が早い順（昇順）にソートして、直近の期限を先頭に表示
                list.Sort((a, b) =>
                {
                    if (!a.ExpiresAt.HasValue && !b.ExpiresAt.HasValue) return 0;
                    if (!a.ExpiresAt.HasValue) return 1;
                    if (!b.ExpiresAt.HasValue) return -1;
                    return a.ExpiresAt.Value.CompareTo(b.ExpiresAt.Value);
                });

                result.ResetCredits = list;
            }
        }
        catch (Exception ex)
        {
            LogOutputReceived?.Invoke($"[Codex] リセット権詳細解析スキップ: {ex.Message}");
        }
    }
}
