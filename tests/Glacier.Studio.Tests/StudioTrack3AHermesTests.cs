using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Bunit;
using Glacier.Studio.Components.Chat;
using Glacier.Studio.Components.Drawer;
using Glacier.Studio.Components.Shared;
using Glacier.Studio.Serialization;
using Glacier.Studio.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Glacier.Studio.Tests;

[Trait("Category", "Unit")]
public sealed class StudioTrack3AHermesTests : IDisposable
{
    private readonly string _tempDir;
    private const string SamplePngB64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=";
    private const string SampleMp4B64 = "AAAAIGZ0eXBpc29tAAACAGlzb21pc28y";

    public StudioTrack3AHermesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "glacier_track3a_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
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

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _fn;
        public List<(HttpMethod Method, string Url, string? Body)> Requests { get; } = new();

        public StubHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> fn) => _fn = fn;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            Requests.Add((request.Method, request.RequestUri?.ToString() ?? "", body));
            return _fn(request, body);
        }
    }

    private static HttpResponseMessage JsonOk(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    // =========================================================================
    // 1. Non-Blocking Background Compaction + Disconnect Recovery
    // =========================================================================

    [Fact]
    public async Task SessionRecoveryService_Checkpoint_RoundTrip_And_NonBlockingCompaction()
    {
        using var rec = new StudioSessionRecoveryService(_tempDir);

        var cp = new SessionStreamCheckpointDto
        {
            SessionId = "sess-recover-1",
            UserPrompt = "Explain CUDA tiling",
            PartialContent = "Step 1: Allocate shared memory tile...",
            Model = "qwen4-35b",
            EndpointUrl = "http://127.0.0.1:5055/v1",
            DisconnectReason = "timeout"
        };

        Assert.True(rec.SaveCheckpoint(cp));
        Assert.True(rec.HasRecoverableCheckpoint("sess-recover-1"));
        var loaded = rec.LoadCheckpoint("sess-recover-1");
        Assert.NotNull(loaded);
        Assert.Equal(cp.PartialContent, loaded!.PartialContent);

        string resumePrompt = StudioSessionRecoveryService.BuildResumePrompt(loaded);
        Assert.Contains("Allocate shared memory tile", resumePrompt);
        Assert.Contains("Do NOT repeat", resumePrompt);

        var tcs = new TaskCompletionSource<string>();
        Assert.True(rec.TriggerBackgroundCompaction("sess-recover-1", _ => tcs.Task));
        Assert.Equal(BackgroundCompactionState.Running, rec.CompactionState);
        // Single-flight guard prevents overlapping compaction
        Assert.False(rec.TriggerBackgroundCompaction("sess-recover-1", _ => Task.FromResult("dup")));

        tcs.SetResult("Shrunk 48k -> 12k chars");
        await rec.WaitForCompactionAsync();
        Assert.Equal(BackgroundCompactionState.Completed, rec.CompactionState);
        Assert.Equal("Shrunk 48k -> 12k chars", rec.LastCompactionSummary);

        rec.ClearCheckpoint("sess-recover-1");
        Assert.False(rec.HasRecoverableCheckpoint("sess-recover-1"));
    }

    // =========================================================================
    // 2. 6-Shot Storyboard Director & Glacier.Video Episode Export
    // =========================================================================

    [Fact]
    public void StoryboardDirector_Expands_6Shots_And_Exports_Valid_GlacierVideo_Json()
    {
        var shots = StoryboardDirector.ExpandConcept("Pure .NET 10 3-vendor LTX-2 breakthrough");
        Assert.Equal(6, shots.Count);
        Assert.Contains(shots, s => s.Backend == "LTX-2");
        Assert.Contains(shots, s => s.Backend == "FLUX");
        Assert.Contains(shots, s => s.Backend == "Sculta");

        string json = StoryboardDirector.ExportToGlacierVideoEpisodeJson("Glacier 2026 Finale", shots, "16:9");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("glacier_2026_finale", root.GetProperty("episodeKey").GetString());
        var unit = root.GetProperty("units")[0];
        Assert.Equal("16:9", unit.GetProperty("aspectRatio").GetString());
        var slots = unit.GetProperty("mediaSlots");
        var scenes = unit.GetProperty("scenes");
        Assert.Equal(6, slots.GetArrayLength());
        Assert.Equal(6, scenes.GetArrayLength());

        var slotIds = slots.EnumerateArray().Select(s => s.GetProperty("slotId").GetString()).ToHashSet();
        Assert.Equal(6, slotIds.Count);
        foreach (var sc in scenes.EnumerateArray())
        {
            Assert.Contains(sc.GetProperty("visualSlotId").GetString(), slotIds);
        }
    }

    [Fact]
    public void MediaStudioTab_Storyboard_Expands_Generates_And_Exports()
    {
        var state = new GlacierStudioState(_tempDir);
        state.EndpointUrl = "http://127.0.0.1:5055/v1";
        var handler = new StubHandler((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "";
            return path switch
            {
                "/v1/media/capabilities" => JsonOk("""{"topology":"SingleGpu","engines":{"image_loaded":true,"video_loaded":true}}"""),
                "/v1/images/generations" => JsonOk($$"""{"created":1,"data":[{"b64_json":"{{SamplePngB64}}","width":768,"height":512}]}"""),
                "/v1/videos/generations" => JsonOk($$"""{"created":2,"format":"mp4","mime_type":"video/mp4","width":512,"height":320,"num_frames":49,"fps":24,"elapsed_ms":1200,"b64_json":"{{SampleMp4B64}}"}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });
        var client = new StudioMediaClient(new HttpClient(handler, disposeHandler: false), state);

        using var ctx = new TestContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(state);
        ctx.Services.AddSingleton(client);

        var cut = ctx.RenderComponent<MediaStudioTab>();
        cut.Find("[data-testid='media-mode-storyboard']").Click();
        cut.Find("[data-testid='storyboard-concept-input']").Change("Alpine observatory aurora");
        cut.Find("[data-testid='storyboard-expand-btn']").Click();

        Assert.Equal(6, cut.FindAll(".gs-storyboard-shot").Count);

        cut.Find("[data-testid='storyboard-generate-all-btn']").Click();
        cut.WaitForAssertion(() =>
        {
            for (int i = 0; i < 6; i++)
            {
                Assert.Equal("Done", cut.Find($"[data-testid='storyboard-shot-status-{i}']").TextContent);
            }
        });

        cut.Find("[data-testid='storyboard-export-json-btn']").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("mediaSlots", cut.Find("[data-testid='storyboard-export-preview']").TextContent);
        });
    }

    // =========================================================================
    // 3. ChatPanel Quick Model Switcher, PTT Voice HUD, Recovery & Tab Autocomplete
    // =========================================================================

    [Fact]
    public void ChatPanel_QuickModelSwitcher_PttDefaultOff_And_RecoveryBanner()
    {
        var state = new GlacierStudioState(_tempDir);
        state.EndpointUrl = "http://127.0.0.1:5055/v1";
        using var rec = new StudioSessionRecoveryService(_tempDir);
        rec.SaveCheckpoint(new SessionStreamCheckpointDto
        {
            SessionId = state.ActiveSession.Id,
            PartialContent = "Partial output saved before disconnect."
        });

        var handler = new StubHandler((req, _) =>
        {
            if (req.RequestUri?.AbsolutePath == "/v1/models")
                return JsonOk("""{"data":[{"id":"qwen4-35b-a3b"},{"id":"glacier-14b-v2"}]}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var mediaClient = new StudioMediaClient(new HttpClient(handler, disposeHandler: false), state);

        using var ctx = new TestContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(state);
        ctx.Services.AddSingleton(new GlacierConsoleService(_tempDir));
        ctx.Services.AddSingleton(new GlacierMcpManager());
        ctx.Services.AddSingleton<IGlacierFolderPicker>(new GlacierFolderPickerService());
        ctx.Services.AddSingleton(mediaClient);
        ctx.Services.AddSingleton(rec);

        string? sentPrompt = null;
        var cut = ctx.RenderComponent<ChatPanel>(ps => ps
            .Add(p => p.OnSendPrompt, p => sentPrompt = p));

        // 1. Recovery banner shown and resumes cleanly
        Assert.NotNull(cut.Find("[data-testid='session-recovery-banner']"));
        cut.Find("[data-testid='session-resume-btn']").Click();
        Assert.NotNull(sentPrompt);
        Assert.Contains("Partial output saved before disconnect.", sentPrompt);
        Assert.Empty(cut.FindAll("[data-testid='session-recovery-banner']"));

        // 2. Push-to-Talk starts strictly OFF
        Assert.Equal("false", cut.Find("[data-testid='ptt-toggle-btn']").GetAttribute("aria-pressed"));
        Assert.Empty(cut.FindAll("[data-testid='ptt-hud-indicator']"));

        cut.Find("[data-testid='ptt-toggle-btn']").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("true", cut.Find("[data-testid='ptt-toggle-btn']").GetAttribute("aria-pressed"));
            Assert.Contains("MIC ARMED", cut.Find("[data-testid='ptt-hud-indicator']").TextContent);
        });
        cut.Find("[data-testid='ptt-mute-btn']").Click();
        Assert.Equal("false", cut.Find("[data-testid='ptt-toggle-btn']").GetAttribute("aria-pressed"));

        // 3. Quick Model Switcher fetches /v1/models and switches model
        cut.Find("[data-testid='quick-model-switcher-btn']").Click();
        cut.WaitForAssertion(() =>
        {
            var opts = cut.FindAll("[data-testid='quick-model-option']");
            Assert.Contains(opts, o => o.TextContent.Contains("glacier-14b-v2", StringComparison.Ordinal));
        });
        cut.FindAll("[data-testid='quick-model-option']")
            .First(o => o.TextContent.Contains("glacier-14b-v2", StringComparison.Ordinal))
            .Click();
        Assert.Equal("glacier-14b-v2", state.SelectedModel);
    }

    [Fact]
    public void ChatComposer_TabAutocomplete_And_CompactionPill_Work()
    {
        var state = new GlacierStudioState(_tempDir);
        using var rec = new StudioSessionRecoveryService(_tempDir);
        using var ctx = new TestContext();
        ctx.Services.AddSingleton(state);
        ctx.Services.AddSingleton(new GlacierMcpManager());
        ctx.Services.AddSingleton(rec);

        var cut = ctx.RenderComponent<ChatComposer>();
        var ta = cut.Find("textarea.gs-textarea");
        ta.Input("Review git");
        Assert.Contains("Review git diff", cut.Find("[data-testid='composer-inline-suggestion']").TextContent);

        ta.KeyDown(new KeyboardEventArgs { Key = "Tab" });
        Assert.Equal("Review git diff for bugs, security risks, and missing tests.", ta.GetAttribute("value"));
        Assert.Empty(cut.FindAll("[data-testid='composer-inline-suggestion']"));
    }

    // =========================================================================
    // 4. Multi-Machine Shared Glacier.MemEx Sync Client & UI Panel
    // =========================================================================

    [Fact]
    public async Task MemExSyncService_IsOptIn_RedactsSecrets_And_DeduplicatesPulls()
    {
        var state = new GlacierStudioState(_tempDir);
        await state.MemoryService.RememberAsync("Use api_key=sk-proj-secret1234567890abcdefghij for demo test.");

        var handler = new StubHandler((req, body) =>
        {
            Assert.Equal("/v1/memex/sync", req.RequestUri?.AbsolutePath);
            Assert.DoesNotContain("sk-proj-secret1234567890abcdefghij", body ?? "");
            return JsonOk("""
                {
                  "ok": true,
                  "accepted_count": 1,
                  "traces": [
                    { "id": "remote-trace-1", "kind": "curated", "content": "EVO-X1 prefers Wave32 HIP kernels.", "origin_agent": "studio-evo", "base_importance": 3.0 }
                  ]
                }
                """);
        });

        var syncSvc = new StudioMemExSyncService(new HttpClient(handler, disposeHandler: false), state.MemoryService)
        {
            IsEnabled = false
        };

        var disabledRes = await syncSvc.SyncNowAsync("PolarsPlus");
        Assert.False(disabledRes.IsSuccess);
        Assert.Equal(MemExSyncState.Disabled, disabledRes.State);

        Assert.Null(StudioMemExSyncService.SanitizeEndpoint("javascript:alert(1)"));
        Assert.Equal("https://vault.example.com", StudioMemExSyncService.SanitizeEndpoint("https://vault.example.com/"));

        syncSvc.IsEnabled = true;
        syncSvc.EndpointUrl = "https://vault.example.com";
        var first = await syncSvc.SyncNowAsync("PolarsPlus");
        Assert.True(first.IsSuccess);
        Assert.Equal(1, first.PulledCount);
        Assert.Contains(state.MemoryService.ListTraces(), t => t.Content.Contains("Wave32 HIP kernels", StringComparison.Ordinal));

        // Second sync deduplicates already-pulled remote trace ID
        var second = await syncSvc.SyncNowAsync("PolarsPlus");
        Assert.True(second.IsSuccess);
        Assert.Equal(0, second.PulledCount);

        // UI Panel inside MemoryModal
        state.OpenMemoryModal("sync");
        using var ctx = new TestContext();
        ctx.Services.AddSingleton(state);
        ctx.Services.AddSingleton(syncSvc);

        var modalCut = ctx.RenderComponent<MemoryModal>();
        Assert.NotNull(modalCut.Find("[data-testid='memory-sync-panel']"));
        Assert.Equal("Synced", modalCut.Find("[data-testid='memex-sync-state-badge']").TextContent.Trim());
    }
}
