using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AIUsageChecker.Models;

namespace AIUsageChecker.Services;

/// <summary>
/// 各AIの残量の推移をPC内 (usage_history.json) に保存し、消費ペースの推定に使う。外部への通信は行わない。
/// </summary>
public sealed class UsageHistoryService
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(14);
    private const int MaxSamplesPerTarget = 2000;

    private readonly string _filePath;
    private readonly Dictionary<RecommendationTargetKey, List<UsageSample>> _samples = new();
    private Task _saveTask = Task.CompletedTask;

    public UsageHistoryService()
        : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AIUsageChecker", "usage_history.json"))
    {
    }

    internal UsageHistoryService(string filePath)
    {
        _filePath = filePath;
        Load();
    }

    internal IReadOnlyList<UsageSample> GetSamples(RecommendationTargetKey key) =>
        _samples.TryGetValue(key, out var list) ? list : [];

    /// <summary>取得に成功した最新の残量を記録する。前回値の表示中や未契約のAIは記録しない。</summary>
    public void Record(AiUsageItem item, DateTime now)
    {
        if (item.CliInfo.HasUsageError || !AiRecommendationService.IsItemEligible(item)) return;
        foreach (var target in AiRecommendationService.ExtractTargets(item))
        {
            Record(target.TargetKey, new UsageSample(now, now,
                target.FiveHourLimit?.RemainingPercent, target.LongTermLimit?.RemainingPercent,
                target.FiveHourLimit?.ResetAt, target.LongTermLimit?.ResetAt));
        }
    }

    internal void Record(RecommendationTargetKey key, UsageSample sample)
    {
        if (!_samples.TryGetValue(key, out var list)) _samples[key] = list = new List<UsageSample>();
        if (list.Count > 0)
        {
            var last = list[^1];
            // PCの時計が戻った場合に、負の経過時間で速度が狂わないようにする。
            if (sample.FirstAt < last.LastAt) return;
            if (IsUnchanged(last.FiveHour, sample.FiveHour, last.FiveHourResetAt, sample.FirstAt) &&
                IsUnchanged(last.LongTerm, sample.LongTerm, last.LongTermResetAt, sample.FirstAt))
            {
                list[^1] = sample with { FirstAt = last.FirstAt };
                return;
            }
        }

        list.Add(sample);
        int expired = list.TakeWhile(x => sample.LastAt - x.LastAt > Retention).Count();
        int remove = Math.Max(expired, list.Count - MaxSamplesPerTarget);
        if (remove > 0) list.RemoveRange(0, remove);
    }

    private static bool IsUnchanged(double? before, double? after, DateTime? resetAt, DateTime now)
    {
        if (before.HasValue != after.HasValue) return false;
        if (!before.HasValue) return true;
        bool resetPassed = resetAt.HasValue && resetAt.Value <= now && before.Value < 100;
        return !resetPassed && Math.Abs(before.Value - after!.Value) < 0.05;
    }

    public IReadOnlyDictionary<RecommendationTargetKey, UsagePaceProfile> GetProfiles(DateTime now) =>
        _samples.ToDictionary(x => x.Key, x => UsagePaceEstimator.Estimate(x.Value, now));

    public Task SaveAsync()
    {
        // 書き込みはUIスレッド外で行うため、その時点の内容を複製してから渡す。
        var snapshot = _samples.ToDictionary(x => x.Key, x => x.Value.ToArray());
        _saveTask = _saveTask.ContinueWith(_ =>
        {
            try
            {
                var directory = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                var tempPath = _filePath + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(snapshot));
                File.Move(tempPath, _filePath, overwrite: true);
            }
            catch (Exception ex)
            {
                // 履歴はおすすめの精度を上げる補助情報なので、保存できなくても本来の処理は続ける。
                System.Diagnostics.Debug.WriteLine($"Failed to save usage history: {ex.Message}");
            }
        }, TaskScheduler.Default);
        return _saveTask;
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return;
            var saved = JsonSerializer.Deserialize<Dictionary<RecommendationTargetKey, List<UsageSample>>>(File.ReadAllText(_filePath));
            if (saved == null) return;
            foreach (var (key, list) in saved)
            {
                if (list != null) _samples[key] = list.Where(x => x != null).OrderBy(x => x.FirstAt).ToList();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to load usage history: {ex.Message}");
        }
    }
}
