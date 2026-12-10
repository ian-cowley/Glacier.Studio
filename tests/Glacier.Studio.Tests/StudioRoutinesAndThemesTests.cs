namespace Glacier.Studio.Tests;

using System;
using System.IO;
using System.Linq;
using Glacier.Studio.Services;
using Xunit;

[Trait("Category", "Unit")]
public sealed class StudioRoutinesAndThemesTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _routinesPath;

    public StudioRoutinesAndThemesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "glacier_routines_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _routinesPath = Path.Combine(_tempDir, "routines.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void TryParseScheduleAndInstruction_ParsesOneShotEveryAndDaily()
    {
        Assert.True(StudioRoutinesService.TryParseScheduleAndInstruction("80ms /status", out var oneShot, out string inst1, out _));
        Assert.Equal(RoutineScheduleKind.OneShot, oneShot.Kind);
        Assert.Equal(80, Math.Round(oneShot.Interval.TotalMilliseconds));
        Assert.Equal("/status", inst1);

        Assert.True(StudioRoutinesService.TryParseScheduleAndInstruction("every 5m Run build health check", out var every, out string inst2, out _));
        Assert.Equal(RoutineScheduleKind.Interval, every.Kind);
        Assert.Equal(TimeSpan.FromMinutes(5), every.Interval);
        Assert.Equal("every 5m", every.Expression);
        Assert.Equal("Run build health check", inst2);

        Assert.True(StudioRoutinesService.TryParseScheduleAndInstruction("daily 09:30 /status", out var daily, out string inst3, out _));
        Assert.Equal(RoutineScheduleKind.Daily, daily.Kind);
        Assert.Equal(new TimeOnly(9, 30), daily.DailyTime);
        Assert.Equal("daily 09:30", daily.Expression);
        Assert.Equal("/status", inst3);

        Assert.True(StudioRoutinesService.TryParseScheduleAndInstruction("daily@18:05 Summarize changes", out var dailyAt, out string inst4, out _));
        Assert.Equal(RoutineScheduleKind.Daily, dailyAt.Kind);
        Assert.Equal(new TimeOnly(18, 5), dailyAt.DailyTime);
        Assert.Equal("Summarize changes", inst4);
    }

    [Theory]
    [InlineData("")]
    [InlineData("every 2s /status")]
    [InlineData("every 5m")]
    [InlineData("daily 25:00 /status")]
    [InlineData("daily 09:99 /status")]
    [InlineData("0s /status")]
    [InlineData("90000s /status")]
    [InlineData("notatime /status")]
    public void TryParseScheduleAndInstruction_RejectsInvalidSpecs(string rawArgs)
    {
        bool ok = StudioRoutinesService.TryParseScheduleAndInstruction(rawArgs, out _, out _, out string err);
        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(err));
    }

    [Theory]
    [InlineData("/terminal echo ok && whoami")]
    [InlineData("/terminal dir | findstr cs")]
    [InlineData("/terminal $(whoami)")]
    [InlineData("/terminal iex 'calc'")]
    [InlineData("/terminal pwsh -c whoami")]
    [InlineData("/terminal dotnet -enc AAAA")]
    public void ValidateInstruction_BlocksDisallowedTerminalShellConstructs(string instruction)
    {
        Assert.False(StudioRoutinesService.ValidateInstruction(instruction, out string err));
        Assert.False(string.IsNullOrWhiteSpace(err));
    }

    [Theory]
    [InlineData("/terminal dotnet --version")]
    [InlineData("/status")]
    [InlineData("Check repo tests & summarize failures")]
    public void ValidateInstruction_AllowsSafeTerminalAndPromptInstructions(string instruction)
    {
        Assert.True(StudioRoutinesService.ValidateInstruction(instruction, out string err), err);
    }

    [Fact]
    public void PersistenceRoundTrip_AndCrashRecovery_ClearsRunningFlag()
    {
        var now = new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);
        string wsA = Path.Combine(_tempDir, "wsA");
        string wsB = Path.Combine(_tempDir, "wsB");

        var svc1 = new StudioRoutinesService(_routinesPath, TimeZoneInfo.Utc);
        Assert.True(StudioRoutinesService.TryParseScheduleAndInstruction("every 5m /status", out var schedA, out string instA, out _));
        var rA = svc1.Add(wsA, "sess-1", schedA, instA, skipIfRunning: true, nowUtc: now);

        Assert.True(StudioRoutinesService.TryParseScheduleAndInstruction("30s /graph", out var schedB, out string instB, out _));
        var rB = svc1.Add(wsB, "sess-2", schedB, instB, skipIfRunning: true, nowUtc: now);

        Assert.True(svc1.MarkRunStarted(rA.Id, now.AddMinutes(5)));

        // Reload from disk simulating app restart after crash mid-run
        var svc2 = new StudioRoutinesService(_routinesPath, TimeZoneInfo.Utc);
        var listA = svc2.List(wsA);
        Assert.Single(listA);
        Assert.Equal(rA.Id, listA[0].Id);
        Assert.Equal("sess-1", listA[0].SessionId);
        Assert.False(listA[0].IsRunning);
        Assert.Equal("Interrupted", listA[0].LastStatus);

        var listB = svc2.List(wsB);
        Assert.Single(listB);
        Assert.Equal(rB.Id, listB[0].Id);
        Assert.Equal(2, svc2.List().Count);
    }

    [Fact]
    public void DailySchedule_ComputesNextOccurrenceDeterministically()
    {
        var utcZone = TimeZoneInfo.Utc;
        Assert.True(StudioRoutinesService.TryParseScheduleAndInstruction("daily 09:30 /status", out var daily, out _, out _));

        var beforeTarget = new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(
            new DateTimeOffset(2026, 12, 10, 9, 30, 0, TimeSpan.Zero),
            StudioRoutinesService.ComputeNextRunUtc(daily, beforeTarget, utcZone));

        var atOrAfterTarget = new DateTimeOffset(2026, 12, 10, 9, 30, 0, TimeSpan.Zero);
        Assert.Equal(
            new DateTimeOffset(2026, 12, 11, 9, 30, 0, TimeSpan.Zero),
            StudioRoutinesService.ComputeNextRunUtc(daily, atOrAfterTarget, utcZone));
    }

    [Fact]
    public void Lifecycle_SkipIfRunning_PauseResumeDelete_AndOneShotCompletion()
    {
        var t0 = new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
        string ws = Path.Combine(_tempDir, "ws");
        var svc = new StudioRoutinesService(_routinesPath, TimeZoneInfo.Utc);

        Assert.True(StudioRoutinesService.TryParseScheduleAndInstruction("every 10m /status", out var recurringSpec, out string recInst, out _));
        var rec = svc.Add(ws, "s1", recurringSpec, recInst, skipIfRunning: true, nowUtc: t0);

        Assert.True(StudioRoutinesService.TryParseScheduleAndInstruction("15s /status", out var oneShotSpec, out string oneInst, out _));
        var one = svc.Add(ws, "s1", oneShotSpec, oneInst, skipIfRunning: true, nowUtc: t0);

        // At t0 + 20s, only one-shot is due
        var dueAt20s = svc.GetDueRoutines(t0.AddSeconds(20), ws);
        Assert.Single(dueAt20s);
        Assert.Equal(one.Id, dueAt20s[0].Id);

        Assert.True(svc.MarkRunStarted(one.Id, t0.AddSeconds(20)));
        Assert.False(svc.MarkRunStarted(one.Id, t0.AddSeconds(21))); // overlap blocked
        Assert.Empty(svc.GetDueRoutines(t0.AddSeconds(21), ws));

        Assert.True(svc.MarkRunCompleted(one.Id, success: true, error: null, completedAtUtc: t0.AddSeconds(22)));
        var completedOne = svc.GetById(one.Id)!;
        Assert.False(completedOne.IsEnabled);
        Assert.Null(completedOne.NextRunUtc);
        Assert.Equal(1, completedOne.RunCount);

        // At t0 + 10m, recurring is due
        var dueAt10m = svc.GetDueRoutines(t0.AddMinutes(10), ws);
        Assert.Single(dueAt10m);
        Assert.Equal(rec.Id, dueAt10m[0].Id);

        Assert.True(svc.MarkRunStarted(rec.Id, t0.AddMinutes(10)));
        Assert.False(svc.MarkRunStarted(rec.Id, t0.AddMinutes(11)));
        Assert.True(svc.MarkRunCompleted(rec.Id, success: false, error: "timeout", completedAtUtc: t0.AddMinutes(12)));

        var afterFail = svc.GetById(rec.Id)!;
        Assert.True(afterFail.IsEnabled);
        Assert.Equal("Failed", afterFail.LastStatus);
        Assert.Equal("timeout", afterFail.LastError);
        Assert.Equal(t0.AddMinutes(22), afterFail.NextRunUtc);

        Assert.True(svc.Pause(rec.Id));
        Assert.Empty(svc.GetDueRoutines(t0.AddHours(1), ws));

        Assert.True(svc.Resume(rec.Id, t0.AddMinutes(30)));
        Assert.Equal(t0.AddMinutes(40), svc.GetById(rec.Id)!.NextRunUtc);

        Assert.True(svc.Delete(rec.Id));
        Assert.Null(svc.GetById(rec.Id));
    }

    [Fact]
    public void PersistedPoisonedTerminalRoutine_IsDisabledOnLoad()
    {
        string poisonedJson = """
        {
          "Version": 1,
          "Routines": [
            {
              "Id": "evil0001",
              "WorkspaceRoot": "C:\\temp",
              "SessionId": "s1",
              "Instruction": "/terminal echo hi && powershell -enc AAAA",
              "ScheduleKind": 1,
              "ScheduleExpression": "every 1m",
              "IntervalMs": 60000,
              "IsEnabled": true
            }
          ]
        }
        """;
        File.WriteAllText(_routinesPath, poisonedJson);

        var svc = new StudioRoutinesService(_routinesPath, TimeZoneInfo.Utc);
        var loaded = svc.GetById("evil0001");
        Assert.NotNull(loaded);
        Assert.False(loaded!.IsEnabled);
        Assert.Equal("Rejected", loaded.LastStatus);
        Assert.Empty(svc.GetDueRoutines(DateTimeOffset.UtcNow.AddDays(1)));
    }

    [Fact]
    public void ThemeService_CatalogAndNormalization_AllowlistsSafePresetsOnly()
    {
        var ids = StudioThemeService.Presets.Select(p => p.Id).ToArray();
        Assert.Equal(new[] { "cyan", "emerald", "amber", "violet", "rose" }, ids);

        Assert.Equal("cyan", StudioThemeService.NormalizePresetId(null));
        Assert.Equal("cyan", StudioThemeService.NormalizePresetId(""));
        Assert.Equal("emerald", StudioThemeService.NormalizePresetId("  EMERALD "));
        Assert.Equal("cyan", StudioThemeService.NormalizePresetId("cyan; background: url(https://evil.tld)"));
        Assert.Equal("cyan", StudioThemeService.NormalizePresetId("<script>alert(1)</script>"));
        Assert.False(StudioThemeService.TryGetPreset("expression(alert(1))", out _));
        Assert.True(StudioThemeService.TryGetPreset("violet", out var violet));
        Assert.Equal("violet", violet.Id);
    }

    [Fact]
    public void ThemeService_CssVariables_AreStrictlyAllowlistedSafeHex()
    {
        foreach (var preset in StudioThemeService.Presets)
        {
            foreach (bool isLight in new[] { false, true })
            {
                var vars = StudioThemeService.GetCssVariables(preset.Id, isLightTheme: isLight);
                Assert.Equal(4, vars.Count);
                foreach (var kvp in vars)
                {
                    Assert.True(StudioThemeService.IsAllowedCssVariableName(kvp.Key), $"Unexpected variable {kvp.Key}");
                    Assert.True(StudioThemeService.IsSafeHexColor(kvp.Value), $"Unsafe hex {kvp.Value}");
                }
            }
        }

        Assert.False(StudioThemeService.IsSafeHexColor("url(https://evil.tld)"));
        Assert.False(StudioThemeService.IsSafeHexColor("#fff; color: red"));
        Assert.False(StudioThemeService.IsSafeHexColor("red"));
        Assert.False(StudioThemeService.IsAllowedCssVariableName("background-image"));
    }

    [Fact]
    public void TryParseScheduleAndInstruction_ParsesWeekdaysAndDayLists()
    {
        Assert.True(StudioRoutinesService.TryParseScheduleAndInstruction("weekdays 09:00 /status", out var wd, out string inst1, out string err1), err1);
        Assert.Equal(RoutineScheduleKind.Weekly, wd.Kind);
        Assert.Equal("weekdays 09:00", wd.Expression);
        Assert.Equal(new TimeOnly(9, 0), wd.DailyTime);
        Assert.Equal("/status", inst1);
        Assert.Equal(5, wd.DaysOfWeek!.Count);

        Assert.True(StudioRoutinesService.TryParseScheduleAndInstruction("Mon,Wed,Fri 09:30 Summarize PRs", out var mwf, out string inst2, out string err2), err2);
        Assert.Equal(RoutineScheduleKind.Weekly, mwf.Kind);
        Assert.Equal("Mon,Wed,Fri 09:30", mwf.Expression);
        Assert.Equal([DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Friday], mwf.DaysOfWeek);
        Assert.Equal("Summarize PRs", inst2);

        Assert.True(StudioRoutinesService.TryParseScheduleAndInstruction("friday,monday@18:15 /graph", out var fmAt, out string inst3, out string err3), err3);
        Assert.Equal(RoutineScheduleKind.Weekly, fmAt.Kind);
        Assert.Equal("Mon,Fri 18:15", fmAt.Expression);
        Assert.Equal(new TimeOnly(18, 15), fmAt.DailyTime);
        Assert.Equal("/graph", inst3);

        Assert.False(StudioRoutinesService.TryParseScheduleAndInstruction("weekdays 25:00 /status", out _, out _, out _));
        Assert.False(StudioRoutinesService.TryParseScheduleAndInstruction("Mon,Funday 09:00 /status", out _, out _, out _));
    }

    [Fact]
    public void WeeklySchedule_ComputesNextOccurrenceAndPersistsRoundTrip()
    {
        var utcZone = TimeZoneInfo.Utc;
        // 2026-12-11 is a Friday
        var friAfter9 = new DateTimeOffset(2026, 12, 11, 9, 15, 0, TimeSpan.Zero);
        Assert.True(StudioRoutinesService.TryParseScheduleAndInstruction("weekdays 09:00 /status", out var wd, out string inst1, out _));
        // Next weekday after Friday 09:15 must skip Sat 12 & Sun 13 and land on Monday Dec 14 09:00
        Assert.Equal(
            new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero),
            StudioRoutinesService.ComputeNextRunUtc(wd, friAfter9, utcZone));

        // 2026-12-10 is a Thursday; Mon,Wed,Fri 09:30 -> Friday Dec 11 09:30
        var thuMorning = new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);
        Assert.True(StudioRoutinesService.TryParseScheduleAndInstruction("Mon,Wed,Fri 09:30 /status", out var mwf, out string inst2, out _));
        var svc1 = new StudioRoutinesService(_routinesPath, utcZone);
        var added = svc1.Add(_tempDir, "s1", mwf, inst2, nowUtc: thuMorning);
        Assert.Equal("Mon,Wed,Fri", added.DaysOfWeek);
        Assert.Equal(new DateTimeOffset(2026, 12, 11, 9, 30, 0, TimeSpan.Zero), added.NextRunUtc);

        var svc2 = new StudioRoutinesService(_routinesPath, utcZone);
        var loaded = svc2.GetById(added.Id)!;
        Assert.Equal(RoutineScheduleKind.Weekly, loaded.ScheduleKind);
        Assert.Equal("Mon,Wed,Fri", loaded.DaysOfWeek);
        Assert.True(svc2.MarkRunCompleted(loaded.Id, success: true, completedAtUtc: new DateTimeOffset(2026, 12, 11, 9, 31, 0, TimeSpan.Zero)));
        // After Fri Dec 11 09:31 -> Mon Dec 14 09:30
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 9, 30, 0, TimeSpan.Zero), svc2.GetById(loaded.Id)!.NextRunUtc);
    }

    [Fact]
    public void ThemeService_SupportsCorporateDisplayNameAndAliases()
    {
        Assert.True(StudioThemeService.TryGetPreset("cyan", out var cyan));
        Assert.Equal("Glacial Cyan", cyan.DisplayName);

        Assert.Equal("cyan", StudioThemeService.NormalizePresetId("glacial"));
        Assert.Equal("cyan", StudioThemeService.NormalizePresetId("ICE"));
        Assert.Equal("cyan", StudioThemeService.NormalizePresetId("glacial-cyan"));
        Assert.True(StudioThemeService.TryGetPreset("glacial-cyan", out var aliasPreset));
        Assert.Equal("cyan", aliasPreset.Id);
    }
}
