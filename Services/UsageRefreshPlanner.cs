using System;
using System.Collections.Generic;
using System.Linq;
using AIUsageChecker.Models;

namespace AIUsageChecker.Services;

/// <summary>
/// 自動更新で、今どのAIを取得し直すべきかを決める。
/// 基本は設定間隔 (既定5分)。使用中のAIはペースメーターがすぐ動くよう短く (既定3分)、取得の重いAIや未契約のAIは
/// 残量に動きがなければ長く (既定15分) する。リセット時刻を過ぎたAIは間隔を待たずに取得する。
/// フックが作業の開始を知らせた時は、次の1回だけ使用中と同じ間隔まで早める (取得の回数が今までの上限を超えることはない)。
/// </summary>
internal sealed class UsageRefreshPlanner(TimeSpan baseInterval)
{
    private const int IdleMultiplier = 3;
    private const int UnchangedCountForIdle = 3;
    private const double InUseMultiplier = 0.6;
    private static readonly TimeSpan MinInUseInterval = TimeSpan.FromMinutes(1);
    // 残量が減ってからこの時間は使用中とみなす。
    private static readonly TimeSpan InUseDuration = TimeSpan.FromMinutes(15);
    // 短い間隔が続くと利用量APIに拒否されることがあるため、失敗後はしばらく設定間隔に戻す。
    private static readonly TimeSpan ErrorCooldown = TimeSpan.FromHours(1);
    // リセット直後はサーバー側の反映が間に合わないことがある。
    private static readonly TimeSpan ResetGrace = TimeSpan.FromSeconds(20);
    // 確認タイマーの刻みによって、更新が1回分遅れるのを防ぐ。
    private static readonly TimeSpan TimerTolerance = TimeSpan.FromSeconds(10);

    private sealed class State
    {
        public DateTime StartedAt { get; set; }
        public double?[] Values { get; set; } = [];
        public int UnchangedCount { get; set; }
        public DateTime? LastUsedAt { get; set; }
        public DateTime? LastErrorAt { get; set; }
        public DateTime? WorkStartedAt { get; set; }
        public bool IsEligible { get; set; }
        public List<DateTime> ResetTimes { get; set; } = [];
    }

    private readonly Dictionary<AiServiceType, State> _states = new();

    public void MarkStarted(IEnumerable<AiServiceType> services, DateTime now)
    {
        foreach (var service in services) GetState(service).StartedAt = now;
    }

    /// <summary>フックが知らせた作業の開始を記録する。次の取得で役目を終える。</summary>
    public void MarkWorkStarted(AiServiceType service, DateTime now) => GetState(service).WorkStartedAt = now;

    public void MarkFetched(AiUsageItem item, DateTime now)
    {
        var state = GetState(item.ServiceType);
        state.IsEligible = AiRecommendationService.IsItemEligible(item);
        if (item.CliInfo.HasUsageError)
        {
            // 失敗中の値は前回の保存値なので、使用の有無の判断には使わない。
            state.LastErrorAt = now;
            state.UnchangedCount = 0;
            return;
        }

        UsageLimitInfo?[] limits = [item.PrimaryLimit, item.SecondaryLimit, item.ExternalFiveHourLimit, item.ExternalWeeklyLimit];
        var values = limits.Select(x => x?.RemainingPercent).ToArray();
        var changes = state.Values.Zip(values, (before, after) => after - before).ToList();
        // 増えただけならリセットなので、使用中とはみなさない。
        if (changes.Any(x => x <= -0.05)) state.LastUsedAt = now;
        bool unchanged = changes.Count > 0 && changes.All(x => x is null or (> -0.05 and < 0.05));
        state.UnchangedCount = unchanged ? state.UnchangedCount + 1 : 0;
        state.Values = values;
        state.ResetTimes = limits.Where(x => x?.ResetAt != null).Select(x => x!.ResetAt!.Value).ToList();
    }

    public IReadOnlyList<AiServiceType> GetDue(IEnumerable<AiServiceType> services,
        IReadOnlyCollection<AiServiceType> likelyNext, DateTime now) =>
        services.Where(service =>
        {
            if (!_states.TryGetValue(service, out var state)) return true;
            return now - state.StartedAt >= GetInterval(service, state, likelyNext, now) - TimerTolerance ||
                // PCの時計が戻った場合に、更新が長時間止まらないようにする。
                now < state.StartedAt ||
                state.ResetTimes.Any(reset => reset + ResetGrace <= now && reset + ResetGrace > state.StartedAt);
        }).ToList();

    private TimeSpan GetInterval(AiServiceType service, State state, IReadOnlyCollection<AiServiceType> likelyNext, DateTime now)
    {
        // Antigravityは取得のたびにCLIを起動し、1回約4秒とほかのAIの10倍ほどの負荷がかかる。
        bool isHeavy = service == AiServiceType.Gemini;
        bool hasStarted = state.WorkStartedAt > state.StartedAt;
        bool inUse = hasStarted || now - state.LastUsedAt < InUseDuration;
        if (inUse && !isHeavy && !(now - state.LastErrorAt < ErrorCooldown))
        {
            var shortened = baseInterval * InUseMultiplier;
            return shortened > MinInUseInterval ? shortened : MinInUseInterval;
        }
        bool canWait = !hasStarted && (isHeavy || !state.IsEligible) && state.UnchangedCount >= UnchangedCountForIdle;
        return canWait && !likelyNext.Contains(service) ? baseInterval * IdleMultiplier : baseInterval;
    }

    private State GetState(AiServiceType service)
    {
        if (!_states.TryGetValue(service, out var state)) _states[service] = state = new State();
        return state;
    }
}
