using System;
using System.Globalization;

namespace AIUsageChecker.Services;

internal static class ResetTimeFormatter
{
    // 使い始めた時点で開始する枠は、未使用の間はリセット時刻がない。
    // Antigravity CLI はこの状態を UNIX 時刻 0 (1970-01-01T00:00:00Z) で返す。
    internal const string NotStartedText = "未使用";

    internal static string Format(DateTime localResetTime, DateTime localNow,
        bool alwaysShowDate = false, string suffix = "リセット")
    {
        var format = alwaysShowDate || localResetTime.Date != localNow.Date
            ? "MM/dd HH:mm"
            : "HH:mm";
        return $"{localResetTime.ToString(format, CultureInfo.InvariantCulture)} {suffix}";
    }

    internal static DateTime? TryParseLocalDateTime(string? resetTime) =>
        TryParseIso(resetTime, out var parsed) && !IsNotStarted(parsed) ? parsed.LocalDateTime : null;

    internal static string Format(string? resetTime, DateTime localNow, string suffix = "リセット")
    {
        if (string.IsNullOrWhiteSpace(resetTime)) return "常時更新";

        // 取得したISO日時をローカル日時へ変換し、表示形式だけを整える。
        if (TryParseIso(resetTime, out var parsed))
            return IsNotStarted(parsed) ? NotStartedText : Format(parsed.LocalDateTime, localNow, suffix: suffix);

        return resetTime;
    }

    private static bool TryParseIso(string? resetTime, out DateTimeOffset parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(resetTime)) return false;

        return DateTimeOffset.TryParseExact(resetTime.Trim(),
            ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"], CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces, out parsed);
    }

    private static bool IsNotStarted(DateTimeOffset resetTime) => resetTime <= DateTimeOffset.UnixEpoch;
}
