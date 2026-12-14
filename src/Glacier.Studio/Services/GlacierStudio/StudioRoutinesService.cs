using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Glacier.Studio.Services;

public enum RoutineScheduleKind
{
    OneShot = 0,
    Interval = 1,
    Daily = 2,
    Weekly = 3
}

public sealed class RoutineDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string WorkspaceRoot { get; set; } = "";
    public string SessionId { get; set; } = "";
    public string Instruction { get; set; } = "";
    public RoutineScheduleKind ScheduleKind { get; set; } = RoutineScheduleKind.OneShot;
    public string ScheduleExpression { get; set; } = "";
    public long IntervalMs { get; set; }
    public string? DailyTime { get; set; }
    public string? DaysOfWeek { get; set; }
    public bool IsEnabled { get; set; } = true;
    public bool IsRunning { get; set; }
    public bool SkipIfRunning { get; set; } = true;
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? NextRunUtc { get; set; }
    public DateTimeOffset? LastRunUtc { get; set; }
    public DateTimeOffset? LastCompletedUtc { get; set; }
    public string LastStatus { get; set; } = "Pending";
    public string? LastError { get; set; }
    public int RunCount { get; set; }

    public RoutineDefinition Clone() => new()
    {
        Id = Id,
        WorkspaceRoot = WorkspaceRoot,
        SessionId = SessionId,
        Instruction = Instruction,
        ScheduleKind = ScheduleKind,
        ScheduleExpression = ScheduleExpression,
        IntervalMs = IntervalMs,
        DailyTime = DailyTime,
        DaysOfWeek = DaysOfWeek,
        IsEnabled = IsEnabled,
        IsRunning = IsRunning,
        SkipIfRunning = SkipIfRunning,
        CreatedAtUtc = CreatedAtUtc,
        NextRunUtc = NextRunUtc,
        LastRunUtc = LastRunUtc,
        LastCompletedUtc = LastCompletedUtc,
        LastStatus = LastStatus,
        LastError = LastError,
        RunCount = RunCount
    };
}

public sealed class RoutineStorePayload
{
    public int Version { get; set; } = 1;
    public List<RoutineDefinition> Routines { get; set; } = new();
}

public readonly record struct ParsedRoutineSchedule(
    RoutineScheduleKind Kind,
    string Expression,
    TimeSpan Interval,
    TimeOnly? DailyTime,
    IReadOnlyList<DayOfWeek>? DaysOfWeek = null)
{
    public ParsedRoutineSchedule(
        RoutineScheduleKind kind,
        string expression,
        TimeSpan interval,
        TimeOnly? dailyTime)
        : this(kind, expression, interval, dailyTime, null)
    {
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RoutineStorePayload))]
[JsonSerializable(typeof(RoutineDefinition))]
[JsonSerializable(typeof(List<RoutineDefinition>))]
internal sealed partial class StudioRoutinesJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Manages persistent, user-scoped automation routines stored under <c>~/.glacier/studio/routines.json</c>,
/// keyed by canonical workspace root and session ID with overlap protection and shell safety validation.
/// </summary>
public sealed class StudioRoutinesService
{
    public const int MaxInstructionLength = 4000;
    public const int MaxPersistedRoutines = 100;
    public const int MaxOneShotSeconds = 86400;
    public static readonly TimeSpan MinRecurringInterval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MaxRecurringInterval = TimeSpan.FromDays(7);

    private static readonly Regex DailyTimeRegex = new(@"^(\d{1,2}):(\d{2})$", RegexOptions.Compiled);
    private static readonly StringComparison WorkspaceComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly object _lock = new();
    private readonly string _storagePath;
    private readonly TimeZoneInfo _timeZone;
    private readonly List<RoutineDefinition> _routines = new();

    public string StoragePath => _storagePath;

    public StudioRoutinesService(string? storageFilePath = null, TimeZoneInfo? timeZone = null, bool loadFromDisk = true)
    {
        _storagePath = string.IsNullOrWhiteSpace(storageFilePath)
            ? ResolveDefaultRoutinesPath()
            : Path.GetFullPath(storageFilePath);
        _timeZone = timeZone ?? TimeZoneInfo.Local;
        if (loadFromDisk)
        {
            LoadFromDisk();
        }
    }

    public static string ResolveDefaultRoutinesPath()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(userProfile, ".glacier", "studio", "routines.json");
    }

    public static string NormalizeWorkspaceKey(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            return "";

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot.Trim()));
        }
        catch
        {
            return workspaceRoot.Trim();
        }
    }

    public static bool TryParseScheduleAndInstruction(
        string rawArgs,
        out ParsedRoutineSchedule schedule,
        out string instruction,
        out string error)
    {
        schedule = default;
        instruction = "";
        error = "";

        if (string.IsNullOrWhiteSpace(rawArgs))
        {
            error = "Schedule specification and instruction are required.";
            return false;
        }

        string trimmed = rawArgs.Trim();

        // 1. Recurring interval: "every <interval> <instruction>"
        if (trimmed.StartsWith("every ", StringComparison.OrdinalIgnoreCase))
        {
            string rest = trimmed[6..].TrimStart();
            var parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                error = "Usage: `/schedule every <interval> <command-or-prompt>` (e.g. `/schedule every 5m /status`).";
                return false;
            }

            if (!TryParseDurationToken(parts[0], allowSubSecond: false, MinRecurringInterval, MaxRecurringInterval, out TimeSpan interval, out string durErr))
            {
                error = durErr;
                return false;
            }

            instruction = parts[1].Trim();
            schedule = new ParsedRoutineSchedule(
                RoutineScheduleKind.Interval,
                $"every {parts[0].Trim().ToLowerInvariant()}",
                interval,
                null);
            return true;
        }

        // 2. Daily wall-clock schedule: "daily <HH:mm> <instruction>" or "daily@<HH:mm> <instruction>"
        if (trimmed.StartsWith("daily ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("daily@", StringComparison.OrdinalIgnoreCase))
        {
            string rest = trimmed.StartsWith("daily@", StringComparison.OrdinalIgnoreCase)
                ? trimmed[6..].TrimStart()
                : trimmed[6..].TrimStart();

            var parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                error = "Usage: `/schedule daily <HH:mm> <command-or-prompt>` (e.g. `/schedule daily 09:30 /status`).";
                return false;
            }

            if (!TryParseDailyTime(parts[0], out TimeOnly dailyTime, out string timeErr))
            {
                error = timeErr;
                return false;
            }

            instruction = parts[1].Trim();
            schedule = new ParsedRoutineSchedule(
                RoutineScheduleKind.Daily,
                $"daily {dailyTime:HH:mm}",
                TimeSpan.Zero,
                dailyTime);
            return true;
        }

        // 2b. Weekday / weekly wall-clock schedule:
        // "weekdays <HH:mm> <instruction>", "weekdays@<HH:mm> <instruction>",
        // "Mon,Wed,Fri <HH:mm> <instruction>", "Mon,Wed,Fri@<HH:mm> <instruction>"
        if (trimmed.StartsWith("weekdays ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("weekdays@", StringComparison.OrdinalIgnoreCase))
        {
            string rest = trimmed[9..].TrimStart();
            var parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                error = "Usage: `/schedule weekdays <HH:mm> <command-or-prompt>` (e.g. `/schedule weekdays 09:00 /status`).";
                return false;
            }

            if (!TryParseDailyTime(parts[0], out TimeOnly weeklyTime, out string timeErr))
            {
                error = timeErr;
                return false;
            }

            instruction = parts[1].Trim();
            IReadOnlyList<DayOfWeek> weekdayList =
            [
                DayOfWeek.Monday,
                DayOfWeek.Tuesday,
                DayOfWeek.Wednesday,
                DayOfWeek.Thursday,
                DayOfWeek.Friday
            ];
            schedule = new ParsedRoutineSchedule(
                RoutineScheduleKind.Weekly,
                $"weekdays {weeklyTime:HH:mm}",
                TimeSpan.Zero,
                weeklyTime,
                weekdayList);
            return true;
        }

        var headParts = trimmed.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (headParts.Length == 2)
        {
            string firstToken = headParts[0];
            string afterFirst = headParts[1].TrimStart();
            int atIdx = firstToken.IndexOf('@');
            if (atIdx > 0)
            {
                string dayPart = firstToken[..atIdx];
                string timePart = firstToken[(atIdx + 1)..];
                if (TryParseDaysOfWeek(dayPart, out var daysAt))
                {
                    if (!TryParseDailyTime(timePart, out TimeOnly weeklyAtTime, out string timeErr))
                    {
                        error = timeErr;
                        return false;
                    }

                    instruction = afterFirst.Trim();
                    string normDays = FormatDaysCsv(daysAt);
                    schedule = new ParsedRoutineSchedule(
                        RoutineScheduleKind.Weekly,
                        $"{normDays} {weeklyAtTime:HH:mm}",
                        TimeSpan.Zero,
                        weeklyAtTime,
                        daysAt);
                    return true;
                }
            }
            else if (TryParseDaysOfWeek(firstToken, out var daysSpace))
            {
                var timeAndInst = afterFirst.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                if (timeAndInst.Length < 2)
                {
                    error = "Usage: `/schedule Mon,Wed,Fri <HH:mm> <command-or-prompt>` (e.g. `/schedule Mon,Wed,Fri 09:30 /status`).";
                    return false;
                }

                if (!TryParseDailyTime(timeAndInst[0], out TimeOnly weeklySpaceTime, out string timeErr))
                {
                    error = timeErr;
                    return false;
                }

                instruction = timeAndInst[1].Trim();
                string normDays = FormatDaysCsv(daysSpace);
                schedule = new ParsedRoutineSchedule(
                    RoutineScheduleKind.Weekly,
                    $"{normDays} {weeklySpaceTime:HH:mm}",
                    TimeSpan.Zero,
                    weeklySpaceTime,
                    daysSpace);
                return true;
            }
        }

        // 3. One-shot delay: "<delay> <instruction>"
        var delayParts = trimmed.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (delayParts.Length == 2 &&
            TryParseDurationToken(
                delayParts[0],
                allowSubSecond: true,
                TimeSpan.FromMilliseconds(1),
                TimeSpan.FromSeconds(MaxOneShotSeconds),
                out TimeSpan delay,
                out _))
        {
            instruction = delayParts[1].Trim();
            schedule = new ParsedRoutineSchedule(
                RoutineScheduleKind.OneShot,
                delayParts[0].Trim().ToLowerInvariant(),
                delay,
                null);
            return true;
        }

        error = "Invalid schedule format. Use `<delay> <cmd>`, `every <interval> <cmd>`, `daily <HH:mm> <cmd>`, `weekdays <HH:mm> <cmd>`, or `Mon,Wed,Fri <HH:mm> <cmd>`.";
        return false;
    }

    public static bool TryParseDelayToken(string token, out TimeSpan delay)
        => TryParseDurationToken(
            token,
            allowSubSecond: true,
            TimeSpan.FromMilliseconds(1),
            TimeSpan.FromSeconds(MaxOneShotSeconds),
            out delay,
            out _);

    private static bool TryParseDurationToken(
        string token,
        bool allowSubSecond,
        TimeSpan minDuration,
        TimeSpan maxDuration,
        out TimeSpan duration,
        out string error)
    {
        duration = TimeSpan.Zero;
        error = "";

        if (string.IsNullOrWhiteSpace(token))
        {
            error = "Duration cannot be empty.";
            return false;
        }

        string trimmed = token.Trim().ToLowerInvariant();
        double multiplierSeconds;
        string numericPart;

        if (trimmed.EndsWith("ms", StringComparison.Ordinal) && trimmed.Length > 2)
        {
            if (!allowSubSecond)
            {
                error = $"Recurring intervals must be at least {minDuration.TotalSeconds:F0}s.";
                return false;
            }
            multiplierSeconds = 0.001;
            numericPart = trimmed[..^2];
        }
        else if (trimmed.EndsWith("s", StringComparison.Ordinal) && trimmed.Length > 1)
        {
            multiplierSeconds = 1.0;
            numericPart = trimmed[..^1];
        }
        else if (trimmed.EndsWith("m", StringComparison.Ordinal) && trimmed.Length > 1)
        {
            multiplierSeconds = 60.0;
            numericPart = trimmed[..^1];
        }
        else if (trimmed.EndsWith("h", StringComparison.Ordinal) && trimmed.Length > 1)
        {
            multiplierSeconds = 3600.0;
            numericPart = trimmed[..^1];
        }
        else if (trimmed.EndsWith("d", StringComparison.Ordinal) && trimmed.Length > 1)
        {
            multiplierSeconds = 86400.0;
            numericPart = trimmed[..^1];
        }
        else
        {
            error = $"Invalid duration token '{token}'. Expected suffix ms, s, m, h, or d.";
            return false;
        }

        if (!double.TryParse(numericPart, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) ||
            double.IsNaN(val) || double.IsInfinity(val) || val <= 0)
        {
            error = $"Invalid duration value '{token}'.";
            return false;
        }

        double totalSeconds = val * multiplierSeconds;
        if (totalSeconds < minDuration.TotalSeconds)
        {
            error = $"Duration '{token}' is below minimum ({minDuration.TotalSeconds:F0}s).";
            return false;
        }
        if (totalSeconds > maxDuration.TotalSeconds)
        {
            error = $"Duration '{token}' exceeds maximum ({maxDuration.TotalSeconds:F0}s).";
            return false;
        }

        duration = TimeSpan.FromSeconds(totalSeconds);
        return true;
    }

    public static bool TryParseDailyTime(string token, out TimeOnly time, out string error)
    {
        time = default;
        error = "";

        if (string.IsNullOrWhiteSpace(token))
        {
            error = "Daily time cannot be empty. Expected HH:mm.";
            return false;
        }

        Match match = DailyTimeRegex.Match(token.Trim());
        if (!match.Success ||
            !int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int hour) ||
            !int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minute) ||
            hour is < 0 or > 23 ||
            minute is < 0 or > 59)
        {
            error = $"Invalid daily time '{token}'. Expected 24-hour HH:mm (00:00 - 23:59).";
            return false;
        }

        time = new TimeOnly(hour, minute);
        return true;
    }

    public static bool ValidateInstruction(string instruction, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(instruction))
        {
            error = "Routine instruction cannot be empty.";
            return false;
        }

        string trimmed = instruction.Trim();
        if (trimmed.Length > MaxInstructionLength)
        {
            error = $"Routine instruction exceeds maximum length of {MaxInstructionLength} characters.";
            return false;
        }

        if (trimmed.IndexOf('\0') >= 0)
        {
            error = "Routine instruction contains invalid null bytes.";
            return false;
        }

        if (trimmed.StartsWith("/terminal", StringComparison.OrdinalIgnoreCase))
        {
            string shellCmd = trimmed.Length > 9 ? trimmed[9..].Trim() : "";
            if (GlacierConsoleService.ContainsDisallowedAgentShellConstruct(shellCmd, out string rejectReason))
            {
                error = rejectReason;
                return false;
            }
        }

        return true;
    }

    public DateTimeOffset ComputeNextRunUtc(ParsedRoutineSchedule schedule, DateTimeOffset referenceUtc)
        => ComputeNextRunUtc(schedule, referenceUtc, _timeZone);

    public static DateTimeOffset ComputeNextRunUtc(
        ParsedRoutineSchedule schedule,
        DateTimeOffset referenceUtc,
        TimeZoneInfo? timeZone = null)
    {
        switch (schedule.Kind)
        {
            case RoutineScheduleKind.OneShot:
            case RoutineScheduleKind.Interval:
                return referenceUtc.Add(schedule.Interval);

            case RoutineScheduleKind.Daily:
                TimeZoneInfo tz = timeZone ?? TimeZoneInfo.Local;
                TimeOnly targetTime = schedule.DailyTime ?? new TimeOnly(9, 0);
                DateTimeOffset localNow = TimeZoneInfo.ConvertTime(referenceUtc, tz);
                DateOnly candidateDate = DateOnly.FromDateTime(localNow.DateTime);
                if (TimeOnly.FromDateTime(localNow.DateTime) >= targetTime)
                {
                    candidateDate = candidateDate.AddDays(1);
                }

                DateTime candidateUnspecified = candidateDate.ToDateTime(targetTime, DateTimeKind.Unspecified);
                if (tz.IsInvalidTime(candidateUnspecified))
                {
                    candidateUnspecified = candidateUnspecified.AddHours(1);
                }
                TimeSpan offset = tz.GetUtcOffset(candidateUnspecified);
                return new DateTimeOffset(candidateUnspecified, offset).ToUniversalTime();

            case RoutineScheduleKind.Weekly:
            {
                TimeZoneInfo wTz = timeZone ?? TimeZoneInfo.Local;
                TimeOnly wTargetTime = schedule.DailyTime ?? new TimeOnly(9, 0);
                var targetDays = new HashSet<DayOfWeek>(
                    schedule.DaysOfWeek is { Count: > 0 }
                        ? schedule.DaysOfWeek
                        : [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday]);

                DateTimeOffset wLocalNow = TimeZoneInfo.ConvertTime(referenceUtc, wTz);
                DateOnly baseDate = DateOnly.FromDateTime(wLocalNow.DateTime);
                TimeOnly localTimeNow = TimeOnly.FromDateTime(wLocalNow.DateTime);

                for (int offsetDays = 0; offsetDays <= 7; offsetDays++)
                {
                    DateOnly candDate = baseDate.AddDays(offsetDays);
                    if (!targetDays.Contains(candDate.DayOfWeek))
                        continue;
                    if (offsetDays == 0 && localTimeNow >= wTargetTime)
                        continue;

                    DateTime candUnspec = candDate.ToDateTime(wTargetTime, DateTimeKind.Unspecified);
                    if (wTz.IsInvalidTime(candUnspec))
                    {
                        candUnspec = candUnspec.AddHours(1);
                    }
                    TimeSpan wOffset = wTz.GetUtcOffset(candUnspec);
                    return new DateTimeOffset(candUnspec, wOffset).ToUniversalTime();
                }

                return referenceUtc.AddDays(7);
            }

            default:
                return referenceUtc.AddMinutes(5);
        }
    }

    public DateTimeOffset? ComputeNextRunUtc(RoutineDefinition routine, DateTimeOffset referenceUtc)
    {
        if (routine == null) return null;

        switch (routine.ScheduleKind)
        {
            case RoutineScheduleKind.OneShot:
                return null;

            case RoutineScheduleKind.Interval:
                long ms = Math.Max((long)MinRecurringInterval.TotalMilliseconds, routine.IntervalMs);
                return referenceUtc.AddMilliseconds(ms);

            case RoutineScheduleKind.Daily:
                if (!TryParseDailyTime(routine.DailyTime ?? "", out TimeOnly dailyTime, out _))
                    return referenceUtc.AddDays(1);
                var spec = new ParsedRoutineSchedule(RoutineScheduleKind.Daily, $"daily {dailyTime:HH:mm}", TimeSpan.Zero, dailyTime);
                return ComputeNextRunUtc(spec, referenceUtc, _timeZone);

            case RoutineScheduleKind.Weekly:
                if (!TryParseDailyTime(routine.DailyTime ?? "", out TimeOnly weeklyTime, out _) ||
                    !TryParseDaysOfWeek(routine.DaysOfWeek ?? "", out var days))
                {
                    return referenceUtc.AddDays(1);
                }
                var weeklySpec = new ParsedRoutineSchedule(
                    RoutineScheduleKind.Weekly,
                    routine.ScheduleExpression,
                    TimeSpan.Zero,
                    weeklyTime,
                    days);
                return ComputeNextRunUtc(weeklySpec, referenceUtc, _timeZone);

            default:
                return null;
        }
    }

    public static bool TryParseDaysOfWeek(string raw, out IReadOnlyList<DayOfWeek> days)
    {
        days = Array.Empty<DayOfWeek>();
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string trimmed = raw.Trim();
        if (trimmed.Equals("weekdays", StringComparison.OrdinalIgnoreCase))
        {
            days = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];
            return true;
        }
        if (trimmed.Equals("weekends", StringComparison.OrdinalIgnoreCase))
        {
            days = [DayOfWeek.Saturday, DayOfWeek.Sunday];
            return true;
        }

        string[] tokens = trimmed.Split(',', StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
            return false;

        var set = new HashSet<DayOfWeek>();
        foreach (string token in tokens)
        {
            if (string.IsNullOrEmpty(token))
                return false;

            DayOfWeek? parsed = token.ToLowerInvariant() switch
            {
                "mon" or "monday" => DayOfWeek.Monday,
                "tue" or "tues" or "tuesday" => DayOfWeek.Tuesday,
                "wed" or "weds" or "wednesday" => DayOfWeek.Wednesday,
                "thu" or "thur" or "thurs" or "thursday" => DayOfWeek.Thursday,
                "fri" or "friday" => DayOfWeek.Friday,
                "sat" or "saturday" => DayOfWeek.Saturday,
                "sun" or "sunday" => DayOfWeek.Sunday,
                _ => null
            };

            if (!parsed.HasValue)
                return false;

            set.Add(parsed.Value);
        }

        if (set.Count == 0)
            return false;

        DayOfWeek[] canonicalOrder =
        [
            DayOfWeek.Monday,
            DayOfWeek.Tuesday,
            DayOfWeek.Wednesday,
            DayOfWeek.Thursday,
            DayOfWeek.Friday,
            DayOfWeek.Saturday,
            DayOfWeek.Sunday
        ];
        days = canonicalOrder.Where(set.Contains).ToArray();
        return true;
    }

    public static string FormatDaysCsv(IReadOnlyList<DayOfWeek> days)
    {
        if (days == null || days.Count == 0)
            return "";

        var ordered = new List<string>(days.Count);
        DayOfWeek[] canonicalOrder =
        [
            DayOfWeek.Monday,
            DayOfWeek.Tuesday,
            DayOfWeek.Wednesday,
            DayOfWeek.Thursday,
            DayOfWeek.Friday,
            DayOfWeek.Saturday,
            DayOfWeek.Sunday
        ];
        var set = new HashSet<DayOfWeek>(days);
        foreach (var d in canonicalOrder)
        {
            if (!set.Contains(d)) continue;
            ordered.Add(d switch
            {
                DayOfWeek.Monday => "Mon",
                DayOfWeek.Tuesday => "Tue",
                DayOfWeek.Wednesday => "Wed",
                DayOfWeek.Thursday => "Thu",
                DayOfWeek.Friday => "Fri",
                DayOfWeek.Saturday => "Sat",
                DayOfWeek.Sunday => "Sun",
                _ => d.ToString()[..3]
            });
        }
        return string.Join(",", ordered);
    }

    public RoutineDefinition Add(
        string workspaceRoot,
        string sessionId,
        ParsedRoutineSchedule schedule,
        string instruction,
        bool skipIfRunning = true,
        DateTimeOffset? nowUtc = null)
    {
        if (!ValidateInstruction(instruction, out string validationError))
            throw new ArgumentException(validationError, nameof(instruction));

        DateTimeOffset effectiveNow = nowUtc ?? DateTimeOffset.UtcNow;
        string normalizedWorkspace = NormalizeWorkspaceKey(workspaceRoot);
        string safeSessionId = string.IsNullOrWhiteSpace(sessionId) ? "" : sessionId.Trim();

        var routine = new RoutineDefinition
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            WorkspaceRoot = normalizedWorkspace,
            SessionId = safeSessionId,
            Instruction = instruction.Trim(),
            ScheduleKind = schedule.Kind,
            ScheduleExpression = schedule.Expression,
            IntervalMs = schedule.Kind is RoutineScheduleKind.OneShot or RoutineScheduleKind.Interval
                ? Math.Max(1L, (long)Math.Round(schedule.Interval.TotalMilliseconds))
                : 0L,
            DailyTime = schedule.DailyTime?.ToString("HH:mm", CultureInfo.InvariantCulture),
            DaysOfWeek = schedule.DaysOfWeek is { Count: > 0 } ? FormatDaysCsv(schedule.DaysOfWeek) : null,
            IsEnabled = true,
            IsRunning = false,
            SkipIfRunning = skipIfRunning,
            CreatedAtUtc = effectiveNow,
            NextRunUtc = ComputeNextRunUtc(schedule, effectiveNow, _timeZone),
            LastStatus = "Pending"
        };

        lock (_lock)
        {
            _routines.Insert(0, routine);
            TrimCompletedOneShotsLocked();
            SaveToDiskLocked();
            return routine.Clone();
        }
    }

    public IReadOnlyList<RoutineDefinition> List(string? workspaceRoot = null, bool includeDisabled = true)
    {
        string normalizedFilter = NormalizeWorkspaceKey(workspaceRoot);
        bool filterByWorkspace = !string.IsNullOrEmpty(normalizedFilter);

        lock (_lock)
        {
            return _routines
                .Where(r => (!filterByWorkspace || string.Equals(r.WorkspaceRoot, normalizedFilter, WorkspaceComparison)) &&
                            (includeDisabled || r.IsEnabled))
                .OrderBy(r => r.IsEnabled ? 0 : 1)
                .ThenBy(r => r.NextRunUtc ?? DateTimeOffset.MaxValue)
                .Select(r => r.Clone())
                .ToList();
        }
    }

    public RoutineDefinition? GetById(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        string trimmed = id.Trim();
        lock (_lock)
        {
            return _routines.FirstOrDefault(r => string.Equals(r.Id, trimmed, StringComparison.OrdinalIgnoreCase))?.Clone();
        }
    }

    public bool Pause(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        string trimmed = id.Trim();
        lock (_lock)
        {
            var routine = _routines.FirstOrDefault(r => string.Equals(r.Id, trimmed, StringComparison.OrdinalIgnoreCase));
            if (routine == null) return false;
            routine.IsEnabled = false;
            routine.LastStatus = "Paused";
            SaveToDiskLocked();
            return true;
        }
    }

    public bool Resume(string id, DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        string trimmed = id.Trim();
        DateTimeOffset effectiveNow = nowUtc ?? DateTimeOffset.UtcNow;

        lock (_lock)
        {
            var routine = _routines.FirstOrDefault(r => string.Equals(r.Id, trimmed, StringComparison.OrdinalIgnoreCase));
            if (routine == null) return false;

            routine.IsEnabled = true;
            routine.LastError = null;
            routine.LastStatus = "Pending";
            routine.NextRunUtc = routine.ScheduleKind == RoutineScheduleKind.OneShot
                ? effectiveNow.AddMilliseconds(Math.Max(1L, routine.IntervalMs))
                : ComputeNextRunUtc(routine, effectiveNow);
            SaveToDiskLocked();
            return true;
        }
    }

    public bool Delete(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        string trimmed = id.Trim();
        lock (_lock)
        {
            int removed = _routines.RemoveAll(r => string.Equals(r.Id, trimmed, StringComparison.OrdinalIgnoreCase));
            if (removed == 0) return false;
            SaveToDiskLocked();
            return true;
        }
    }

    public IReadOnlyList<RoutineDefinition> GetDueRoutines(DateTimeOffset nowUtc, string? workspaceRoot = null)
    {
        string normalizedFilter = NormalizeWorkspaceKey(workspaceRoot);
        bool filterByWorkspace = !string.IsNullOrEmpty(normalizedFilter);

        lock (_lock)
        {
            return _routines
                .Where(r => r.IsEnabled &&
                            r.NextRunUtc.HasValue &&
                            r.NextRunUtc.Value <= nowUtc &&
                            !(r.SkipIfRunning && r.IsRunning) &&
                            (!filterByWorkspace || string.Equals(r.WorkspaceRoot, normalizedFilter, WorkspaceComparison)))
                .OrderBy(r => r.NextRunUtc)
                .Select(r => r.Clone())
                .ToList();
        }
    }

    public bool MarkRunStarted(string id, DateTimeOffset? nowUtc = null, bool force = false)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        string trimmed = id.Trim();
        DateTimeOffset effectiveNow = nowUtc ?? DateTimeOffset.UtcNow;

        lock (_lock)
        {
            var routine = _routines.FirstOrDefault(r => string.Equals(r.Id, trimmed, StringComparison.OrdinalIgnoreCase));
            if (routine == null) return false;
            if (!force && !routine.IsEnabled) return false;
            if (routine.SkipIfRunning && routine.IsRunning) return false;

            routine.IsRunning = true;
            routine.LastRunUtc = effectiveNow;
            routine.LastStatus = "Running";
            routine.LastError = null;
            SaveToDiskLocked();
            return true;
        }
    }

    public bool MarkRunCompleted(string id, bool success, string? error = null, DateTimeOffset? completedAtUtc = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        string trimmed = id.Trim();
        DateTimeOffset effectiveNow = completedAtUtc ?? DateTimeOffset.UtcNow;

        lock (_lock)
        {
            var routine = _routines.FirstOrDefault(r => string.Equals(r.Id, trimmed, StringComparison.OrdinalIgnoreCase));
            if (routine == null) return false;

            routine.IsRunning = false;
            routine.LastCompletedUtc = effectiveNow;
            routine.RunCount++;
            routine.LastStatus = success ? "Succeeded" : "Failed";
            routine.LastError = success || string.IsNullOrWhiteSpace(error)
                ? null
                : (error.Length > 400 ? error[..400] : error.Trim());

            if (routine.ScheduleKind == RoutineScheduleKind.OneShot)
            {
                routine.IsEnabled = false;
                routine.NextRunUtc = null;
            }
            else if (routine.IsEnabled)
            {
                routine.NextRunUtc = ComputeNextRunUtc(routine, effectiveNow);
            }
            else
            {
                routine.NextRunUtc = null;
            }

            SaveToDiskLocked();
            return true;
        }
    }

    public int ClearWorkspaceRoutines(string workspaceRoot)
    {
        string normalized = NormalizeWorkspaceKey(workspaceRoot);
        if (string.IsNullOrEmpty(normalized)) return 0;

        lock (_lock)
        {
            int removed = _routines.RemoveAll(r => string.Equals(r.WorkspaceRoot, normalized, WorkspaceComparison));
            if (removed > 0)
            {
                SaveToDiskLocked();
            }
            return removed;
        }
    }

    private void TrimCompletedOneShotsLocked()
    {
        if (_routines.Count <= MaxPersistedRoutines) return;

        for (int i = _routines.Count - 1; i >= 0 && _routines.Count > MaxPersistedRoutines; i--)
        {
            if (_routines[i].ScheduleKind == RoutineScheduleKind.OneShot && !_routines[i].IsEnabled)
            {
                _routines.RemoveAt(i);
            }
        }
    }

    private void LoadFromDisk()
    {
        lock (_lock)
        {
            _routines.Clear();
            try
            {
                if (!File.Exists(_storagePath))
                    return;

                string json = File.ReadAllText(_storagePath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json))
                    return;

                var payload = JsonSerializer.Deserialize(json, StudioRoutinesJsonContext.Default.RoutineStorePayload);
                if (payload?.Routines == null)
                    return;

                bool repaired = false;
                foreach (var r in payload.Routines)
                {
                    if (r == null || string.IsNullOrWhiteSpace(r.Id) || string.IsNullOrWhiteSpace(r.Instruction))
                        continue;

                    // Validate persisted instruction on load; disable unsafe entries instead of executing them
                    if (!ValidateInstruction(r.Instruction, out string rejectReason))
                    {
                        r.IsEnabled = false;
                        r.IsRunning = false;
                        r.NextRunUtc = null;
                        r.LastStatus = "Rejected";
                        r.LastError = rejectReason;
                        repaired = true;
                    }

                    // Validate persisted weekly schedule metadata cleanly on load
                    if (r.ScheduleKind == RoutineScheduleKind.Weekly &&
                        (!TryParseDailyTime(r.DailyTime ?? "", out _, out _) ||
                         !TryParseDaysOfWeek(r.DaysOfWeek ?? "", out _)))
                    {
                        r.IsEnabled = false;
                        r.IsRunning = false;
                        r.NextRunUtc = null;
                        r.LastStatus = "Rejected";
                        r.LastError = "Invalid weekly schedule metadata.";
                        repaired = true;
                    }

                    // Recover cleanly from process crash while a routine was mid-flight
                    if (r.IsRunning)
                    {
                        r.IsRunning = false;
                        r.LastStatus = "Interrupted";
                        if (r.ScheduleKind != RoutineScheduleKind.OneShot && r.IsEnabled && (!r.NextRunUtc.HasValue || r.NextRunUtc.Value < DateTimeOffset.UtcNow))
                        {
                            r.NextRunUtc = ComputeNextRunUtc(r, DateTimeOffset.UtcNow);
                        }
                        repaired = true;
                    }

                    r.WorkspaceRoot = NormalizeWorkspaceKey(r.WorkspaceRoot);
                    _routines.Add(r);
                }

                if (repaired)
                {
                    SaveToDiskLocked();
                }
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"[StudioRoutinesService] Failed loading routines from '{_storagePath}': {ex.Message}");
            }
        }
    }

    private void SaveToDiskLocked()
    {
        try
        {
            var payload = new RoutineStorePayload
            {
                Version = 1,
                Routines = _routines.Select(r => r.Clone()).ToList()
            };
            string json = JsonSerializer.Serialize(payload, StudioRoutinesJsonContext.Default.RoutineStorePayload);
            AtomicWriteAllText(_storagePath, json);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[StudioRoutinesService] Failed saving routines to '{_storagePath}': {ex.Message}");
        }
    }

    private static void AtomicWriteAllText(string path, string content)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var streamOpts = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows())
            {
                streamOpts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var fs = new FileStream(tempPath, streamOpts))
            using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(content);
                writer.Flush();
            }

            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch (Exception ex) { Trace.TraceWarning($"[StudioRoutinesService] Temp cleanup failed for '{tempPath}': {ex.Message}"); }
            }
            throw;
        }
    }
}
