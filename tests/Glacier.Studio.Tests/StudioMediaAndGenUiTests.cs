using System;
using System.Collections.Generic;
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
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Glacier.Studio.Tests;

[Trait("Category", "Unit")]
public sealed class StudioMediaAndGenUiTests
{
    private const string SamplePngB64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=";
    private const string SampleMp4B64 = "AAAAIGZ0eXBpc29tAAACAGlzb21pc28y";
    private const string SampleWavB64 = "UklGRiQAAABXQVZFZm10IBAAAAABAAEAQB8AAEAfAAABAAgAZGF0YQAAAAA=";

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;

        public List<(HttpMethod Method, string Url, string? Body, string? ContentType)> Requests { get; } = new();

        public CapturingHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = null;
            string? contentType = request.Content?.Headers.ContentType?.ToString();
            if (request.Content != null)
            {
                body = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            Requests.Add((request.Method, request.RequestUri?.ToString() ?? "", body, contentType));
            return _responder(request, body);
        }
    }

    private static HttpResponseMessage JsonOk(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (GlacierStudioState State, StudioMediaClient Client, CapturingHandler Handler) CreateClient(
        Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
    {
        var state = new GlacierStudioState();
        state.EndpointUrl = "http://127.0.0.1:5055/v1";
        var handler = new CapturingHandler(responder);
        var http = new HttpClient(handler, disposeHandler: false);
        var client = new StudioMediaClient(http, state);
        return (state, client, handler);
    }

    private static TestContext CreateMediaBunitContext(
        GlacierStudioState state,
        StudioMediaClient client)
    {
        var ctx = new TestContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(state);
        ctx.Services.AddSingleton(client);
        return ctx;
    }

    // =========================================================================
    // StudioMediaClient Unit Tests (All 5 Media Endpoints + Vision + Errors)
    // =========================================================================

    [Fact]
    public async Task MediaClient_AllEndpoints_And_Vision_Work_EndToEnd()
    {
        var (_, client, handler) = CreateClient((req, body) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "";
            return path switch
            {
                "/v1/media/capabilities" => JsonOk("""
                    {
                      "topology": "DualGpuCudaHip",
                      "dit_device": "Cuda",
                      "vae_device": "Hip",
                      "primary_gpu": { "backend": "Cuda", "device_name": "RTX 3080 Ti", "arch": "sm_86", "total_vram_bytes": 12884901888, "safe_available_bytes": 11000000000 },
                      "engines": {
                        "image_loaded": true, "image_model": "flux-schnell",
                        "video_loaded": true, "video_model": "ltx-2", "video_has_audio": true,
                        "tts_loaded": true, "tts_model": "qwen3-tts", "tts_voices": ["bella", "adam"],
                        "stt_loaded": true, "stt_model": "whisper-1"
                      }
                    }
                    """),
                "/v1/images/generations" => JsonOk($$"""
                    {
                      "created": 1700000000,
                      "data": [{ "b64_json": "{{SamplePngB64}}", "format": "png", "width": 768, "height": 512, "revised_prompt": "alpine glow" }]
                    }
                    """),
                "/v1/videos/generations" => JsonOk($$"""
                    {
                      "created": 1700000001,
                      "format": "mp4",
                      "mime_type": "video/mp4",
                      "width": 512,
                      "height": 320,
                      "num_frames": 49,
                      "fps": 24,
                      "elapsed_ms": 14200,
                      "b64_json": "{{SampleMp4B64}}",
                      "has_audio": true,
                      "audio_b64": "{{SampleWavB64}}",
                      "audio_sample_rate": 24000,
                      "audio_channels": 1
                    }
                    """),
                "/v1/audio/speech" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Convert.FromBase64String(SampleWavB64))
                    {
                        Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/wav") }
                    }
                },
                "/v1/audio/transcriptions" => JsonOk("""
                    {
                      "task": "transcribe",
                      "language": "en",
                      "duration": 3.4,
                      "text": "Glacier media studio ready.",
                      "segments": [{ "id": 0, "start": 0.0, "end": 3.4, "text": "Glacier media studio ready.", "confidence": 0.99 }]
                    }
                    """),
                "/v1/chat/completions" => JsonOk("""
                    {
                      "model": "qwen3-vl",
                      "choices": [{ "message": { "content": "An illuminated glacier station under cyan aurora." } }]
                    }
                    """),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        // 1. Capabilities
        var caps = await client.GetCapabilitiesAsync();
        Assert.True(caps.IsSuccess);
        Assert.NotNull(caps.Data);
        Assert.Equal("RTX 3080 Ti", caps.Data.PrimaryGpu?.DeviceName);
        Assert.True(caps.Data.Engines.ImageLoaded);
        Assert.True(caps.Data.Engines.VideoLoaded);
        Assert.True(caps.Data.Engines.VideoHasAudio);
        Assert.Contains("adam", caps.Data.Engines.TtsVoices ?? new List<string>());

        // 2. FLUX Image Generation
        var img = await client.GenerateImageAsync(new StudioImageGenRequest
        {
            Prompt = "alpine glacier",
            Width = 768,
            Height = 512,
            Steps = 4,
            Seed = 123
        });
        Assert.True(img.IsSuccess);
        Assert.Equal(SamplePngB64, img.Data?.Base64Png);
        Assert.Equal(768, img.Data?.Width);
        Assert.Equal(SamplePngB64, client.LastGeneratedImageBase64);
        Assert.Contains("\"size\":\"768x512\"", handler.Requests[1].Body);
        Assert.Contains("\"seed\":123", handler.Requests[1].Body);

        // 3. LTX-2 Video + Audio (FLF2V)
        var vid = await client.GenerateVideoAsync(new StudioVideoGenRequest
        {
            Prompt = "slow orbit around glacier",
            Width = 512,
            Height = 320,
            DurationSec = 2.0f,
            Fps = 24,
            Upscale = true,
            FirstFrameBase64 = SamplePngB64,
            LastFrameBase64 = SamplePngB64,
            Strength = 0.8f
        });
        Assert.True(vid.IsSuccess);
        Assert.Equal("video/mp4", vid.Data?.MimeType);
        Assert.Equal(SampleMp4B64, vid.Data?.Base64Video);
        Assert.Equal(SampleWavB64, vid.Data?.AudioBase64);
        Assert.Equal(24000, vid.Data?.AudioSampleRate);
        Assert.Contains("\"first_frame_b64\":", handler.Requests[2].Body);
        Assert.Contains("\"last_frame_b64\":", handler.Requests[2].Body);
        Assert.Contains("\"upscale\":true", handler.Requests[2].Body);

        // 4. Qwen3-TTS Speech
        var tts = await client.SynthesizeSpeechAsync(new StudioSpeechRequest
        {
            Text = "Hello Glacier",
            Voice = "adam",
            Speed = 1.1f,
            ReferenceAudioBase64 = SampleWavB64,
            ReferenceText = "Sample ref"
        });
        Assert.True(tts.IsSuccess);
        Assert.Equal("audio/wav", tts.Data?.ContentType);
        Assert.Equal(SampleWavB64, tts.Data?.Base64Wav);
        Assert.Contains("\"reference_audio_b64\":", handler.Requests[3].Body);

        // 5. Whisper STT (multipart/form-data)
        var stt = await client.TranscribeAudioAsync(new StudioTranscriptionRequest
        {
            AudioBytes = Convert.FromBase64String(SampleWavB64),
            FileName = "clip.wav",
            Language = "en",
            ResponseFormat = "verbose_json"
        });
        Assert.True(stt.IsSuccess);
        Assert.Equal("Glacier media studio ready.", stt.Data?.Text);
        Assert.Single(stt.Data?.Segments ?? Array.Empty<MediaTranscriptionSegmentDto>());
        Assert.Contains("multipart/form-data", handler.Requests[4].ContentType);

        // 6. Vision Chat Completions (I2T)
        var vis = await client.AnalyzeVisionAsync(new StudioVisionRequest
        {
            Prompt = "What is in this frame?",
            ImageBase64 = SamplePngB64,
            MimeType = "image/png"
        });
        Assert.True(vis.IsSuccess);
        Assert.Contains("aurora", vis.Data?.Text);
        Assert.Contains("data:image/png;base64,", handler.Requests[5].Body);
    }

    [Fact]
    public async Task MediaClient_Handles_Offline_And_ServerErrors_Gracefully()
    {
        var (_, offlineClient, _) = CreateClient((_, _) => throw new HttpRequestException("Connection refused"));
        var offlineRes = await offlineClient.GetCapabilitiesAsync();
        Assert.False(offlineRes.IsSuccess);
        Assert.True(offlineRes.IsOffline);
        Assert.False(offlineClient.IsServerReachable);
        Assert.Contains("offline", offlineRes.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        var (_, errClient, _) = CreateClient((_, _) =>
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent(
                    """{"error":{"message":"No video generation pipeline is loaded.","type":"service_unavailable"}}""",
                    Encoding.UTF8,
                    "application/json")
            });
        var vidErr = await errClient.GenerateVideoAsync(new StudioVideoGenRequest { Prompt = "test" });
        Assert.False(vidErr.IsSuccess);
        Assert.Equal(503, vidErr.StatusCode);
        Assert.Equal("No video generation pipeline is loaded.", vidErr.ErrorMessage);
    }

    [Fact]
    public void MediaClient_ResolveServerBaseUrl_Normalizes_And_Sanitizes()
    {
        var (state, client, _) = CreateClient((_, _) => JsonOk("{}"));
        state.EndpointUrl = "http://127.0.0.1:8085/v1/";
        Assert.Equal("http://127.0.0.1:8085", client.ResolveServerBaseUrl());

        client.BaseUrlOverride = "javascript:alert(1)";
        Assert.Equal("http://127.0.0.1:5055", client.ResolveServerBaseUrl());

        client.BaseUrlOverride = "https://media.example.com/v1";
        Assert.Equal("https://media.example.com", client.ResolveServerBaseUrl());
    }

    // =========================================================================
    // MediaStudioTab bUnit Tests (Mode Switching, FLUX -> 1-Click LTX-2 I2V)
    // =========================================================================

    [Fact]
    public void MediaStudioTab_Flux_To_OneClick_Ltx2_I2V_Chain_Works()
    {
        var (state, client, handler) = CreateClient((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "";
            if (path == "/v1/media/capabilities")
            {
                return JsonOk("""
                    {"topology":"SingleGpu","engines":{"image_loaded":true,"video_loaded":true,"video_has_audio":true,"tts_loaded":true,"stt_loaded":true}}
                    """);
            }
            if (path == "/v1/images/generations")
            {
                return JsonOk($$"""{"created":1,"data":[{"b64_json":"{{SamplePngB64}}","width":512,"height":512}]}""");
            }
            if (path == "/v1/videos/generations")
            {
                return JsonOk($$"""
                    {"created":2,"format":"mp4","mime_type":"video/mp4","width":512,"height":320,"num_frames":49,"fps":24,"elapsed_ms":8500,"b64_json":"{{SampleMp4B64}}","has_audio":true,"audio_b64":"{{SampleWavB64}}","audio_sample_rate":24000,"audio_channels":1}
                    """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var ctx = CreateMediaBunitContext(state, client);
        var cut = ctx.RenderComponent<MediaStudioTab>();

        // Engine badges visible
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("FLUX", cut.Find("[data-testid='media-engine-strip']").TextContent);
            Assert.Contains("LTX-2+AV", cut.Find("[data-testid='media-engine-strip']").TextContent);
        });

        // Switch across all 5 modality tabs
        foreach (string mode in new[] { "video", "speech", "transcribe", "vision", "image" })
        {
            cut.Find($"[data-testid='media-mode-{mode}']").Click();
            Assert.NotNull(cut.Find($"[data-testid='media-panel-{mode}']"));
        }

        // Generate FLUX image
        cut.Find("[data-testid='media-image-prompt']").Change("Frozen lighthouse under cyan sky");
        cut.Find("[data-testid='media-image-generate-btn']").Click();
        cut.WaitForAssertion(() =>
        {
            var img = cut.Find("[data-testid='media-image-result'] img");
            Assert.StartsWith($"data:image/png;base64,{SamplePngB64}", img.GetAttribute("src"));
        });

        // 1-click Animate in LTX-2 (I2V)
        cut.Find("[data-testid='media-animate-ltx2-btn']").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(cut.Find("[data-testid='media-panel-video']"));
            var thumb = cut.Find("[data-testid='media-first-frame-thumb']");
            Assert.Contains(SamplePngB64, thumb.GetAttribute("src"));
            Assert.Equal("Frozen lighthouse under cyan sky", cut.Find("[data-testid='media-video-prompt']").GetAttribute("value"));
        });

        // Generate LTX-2 video+audio with chained first_frame_b64
        cut.Find("[data-testid='media-video-generate-btn']").Click();
        cut.WaitForAssertion(() =>
        {
            var video = cut.Find("[data-testid='media-video-result'] video");
            Assert.Contains(SampleMp4B64, video.GetAttribute("src"));
            var audio = cut.Find("[data-testid='media-video-result'] audio");
            Assert.Contains(SampleWavB64, audio.GetAttribute("src"));
        });

        var videoReq = handler.Requests.Last(r => r.Url.EndsWith("/v1/videos/generations", StringComparison.Ordinal));
        using var reqJson = JsonDocument.Parse(videoReq.Body!);
        Assert.Equal(SamplePngB64, reqJson.RootElement.GetProperty("first_frame_b64").GetString());
    }

    [Fact]
    public void MediaStudioTab_Shows_ErrorBanner_And_Consumes_External_Chain()
    {
        var (state, client, _) = CreateClient((req, _) =>
        {
            if (req.RequestUri?.AbsolutePath == "/v1/media/capabilities")
                return JsonOk("""{"topology":"SingleGpu","engines":{}}""");
            return new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("""{"error":{"message":"CUDA OOM"}}""", Encoding.UTF8, "application/json")
            };
        });

        // Simulate external 1-click chain from GenUI media-card
        client.QueueAnimateInLtx2(SamplePngB64, "From chat card", "Chat Frame");
        Assert.Equal("media", state.ActiveRightTab);
        Assert.True(state.IsRightPanelOpen);
        Assert.True(state.ShowAdvancedDrawerTabs);

        using var ctx = CreateMediaBunitContext(state, client);
        var cut = ctx.RenderComponent<MediaStudioTab>();

        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(cut.Find("[data-testid='media-panel-video']"));
            Assert.Contains(SamplePngB64, cut.Find("[data-testid='media-first-frame-thumb']").GetAttribute("src"));
        });

        cut.Find("[data-testid='media-video-generate-btn']").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("CUDA OOM", cut.Find("[data-testid='media-error-banner']").TextContent);
        });
    }

    // =========================================================================
    // GenUiSpecParser & GenUiSurface Tests (All 5 Widgets + Security/XSS)
    // =========================================================================

    [Fact]
    public void GenUiSurface_Renders_KpiGrid_TableSort_And_SvgBarChart()
    {
        using var ctx = new TestContext();

        // 1. kpi-grid
        string kpiJson = """
            {
              "kind": "kpi-grid",
              "title": "LTX-2 Benchmark",
              "subtitle": "RTX 3080 Ti 12 GB",
              "items": [
                { "label": "Throughput", "value": "34.2 tok/s", "delta": "+18%", "accent": "emerald" },
                { "label": "VRAM Peak", "value": "10.8 GB", "delta": "safe", "accent": "invalid_css_injection" }
              ]
            }
            """;
        var kpiCut = ctx.RenderComponent<GenUiSurface>(ps => ps.Add(p => p.RawJson, kpiJson));
        Assert.Equal(2, kpiCut.FindAll(".gs-genui-kpi-tile").Count);
        Assert.Contains("34.2 tok/s", kpiCut.Markup);
        Assert.Contains("accent-emerald", kpiCut.Markup);
        Assert.Contains("accent-cyan", kpiCut.Markup); // Sanitized fallback

        // 2. comparison-table with numeric sorting
        string tableJson = """
            {
              "kind": "comparison-table",
              "title": "Quantization",
              "columns": ["Format", "Latency (ms)"],
              "rows": [["Q4_K", "220 ms"], ["BF16", "480 ms"], ["FP8", "140 ms"]]
            }
            """;
        var tableCut = ctx.RenderComponent<GenUiSurface>(ps => ps.Add(p => p.RawJson, tableJson));
        tableCut.Find("[data-testid='genui-sort-col-1']").Click();
        var ascRows = tableCut.FindAll("tbody tr");
        Assert.Contains("FP8", ascRows[0].TextContent);
        Assert.Contains("BF16", ascRows[2].TextContent);

        tableCut.Find("[data-testid='genui-sort-col-1']").Click();
        var descRows = tableCut.FindAll("tbody tr");
        Assert.Contains("BF16", descRows[0].TextContent);
        Assert.Contains("FP8", descRows[2].TextContent);

        // 3. bar-chart (horizontal + vertical SVG, zero script/MarkupString)
        foreach (string orient in new[] { "horizontal", "vertical" })
        {
            string chartJson = $$"""
                {
                  "kind": "bar-chart",
                  "title": "Speed",
                  "orientation": "{{orient}}",
                  "unit": "x",
                  "bars": [
                    { "label": "Baseline", "value": 1.0, "accent": "slate" },
                    { "label": "Glacier TC", "value": 3.4, "accent": "cyan" }
                  ]
                }
                """;
            var chartCut = ctx.RenderComponent<GenUiSurface>(ps => ps.Add(p => p.RawJson, chartJson));
            Assert.NotNull(chartCut.Find("svg.gs-genui-svg-chart"));
            Assert.Equal(2, chartCut.FindAll(".gs-genui-bar-group").Count);
            Assert.Empty(chartCut.FindAll("script"));
        }
    }

    [Fact]
    public void GenUiSurface_MediaCard_And_ParamControls_Dispatch_Actions()
    {
        using var ctx = new TestContext();
        GenUiActionEvent? captured = null;

        string mediaJson = $$"""
            {
              "kind": "media-card",
              "title": "FLUX Output",
              "media": {
                "kind": "image",
                "mime_type": "image/png",
                "data_b64": "{{SamplePngB64}}",
                "caption": "Aurora ridge",
                "prompt": "Aurora ridge at midnight",
                "width": 512,
                "height": 512,
                "latency_ms": 1450
              }
            }
            """;

        var mediaCut = ctx.RenderComponent<GenUiSurface>(ps => ps
            .Add(p => p.RawJson, mediaJson)
            .Add(p => p.OnAction, ev => captured = ev));

        Assert.NotNull(mediaCut.Find("img.gs-genui-media-el"));
        mediaCut.Find("[data-testid='genui-animate-ltx2-btn']").Click();
        Assert.NotNull(captured);
        Assert.Equal("animate-i2v", captured!.ActionId);
        Assert.Equal("studio", captured.Target);
        Assert.Equal("video", captured.StudioMode);
        Assert.Equal(SamplePngB64, captured.Values["data_b64"]);

        // param-controls interactive widgets -> JSON payload + prompt template
        captured = null;
        string ctrlJson = """
            {
              "kind": "param-controls",
              "title": "LTX-2 Controls",
              "controls": [
                { "id": "steps", "label": "Steps", "type": "slider", "min": 4, "max": 20, "step": 2, "default_value": "8" },
                { "id": "upscale", "label": "2x Upscale", "type": "toggle", "default_value": "false" },
                { "id": "solver", "label": "Solver", "type": "select", "options": ["euler", "unipc2m"], "default_value": "euler" }
              ],
              "action": {
                "id": "run-ltx2",
                "label": "Apply & Render",
                "target": "studio",
                "studio_mode": "video",
                "prompt_template": "steps={steps} upscale={upscale} solver={solver}"
              }
            }
            """;

        var ctrlCut = ctx.RenderComponent<GenUiSurface>(ps => ps
            .Add(p => p.RawJson, ctrlJson)
            .Add(p => p.OnAction, ev => captured = ev));

        ctrlCut.Find("#genui-ctrl-steps").Input("12");
        ctrlCut.Find("#genui-ctrl-upscale").Change(true);
        ctrlCut.Find("#genui-ctrl-solver").Change("unipc2m");
        ctrlCut.Find("[data-testid='genui-controls-apply-btn']").Click();

        Assert.NotNull(captured);
        Assert.Equal("run-ltx2", captured!.ActionId);
        Assert.Equal("steps=12 upscale=true solver=unipc2m", captured.FormattedPrompt);
        var dto = JsonSerializer.Deserialize(captured.JsonPayload, StudioJsonContext.Default.GenUiActionPayloadDto);
        Assert.Equal("12", dto?.Values["steps"]);
        Assert.Equal("true", dto?.Values["upscale"]);
        Assert.Equal("unipc2m", dto?.Values["solver"]);
    }

    [Fact]
    public void MessageTurnCard_Extracts_GlacierGenUi_Fence_And_Keeps_Markdown()
    {
        var state = new GlacierStudioState();
        using var ctx = new TestContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(state);

        var msg = new ChatMessage
        {
            Role = "assistant",
            Content = """
                Here are the live metrics:

                ```glacier-genui
                {
                  "kind": "kpi-grid",
                  "title": "Summary",
                  "items": [{ "label": "FPS", "value": "24", "accent": "cyan" }]
                }
                ```

                All gates passed.
                """
        };
        var turn = new DisplayTurn("assistant", new List<ChatMessage> { msg });

        var cut = ctx.RenderComponent<MessageTurnCard>(ps => ps
            .Add(p => p.Turn, turn)
            .Add(p => p.IsLastTurn, true));

        Assert.Contains("Here are the live metrics:", cut.Markup);
        Assert.NotNull(cut.Find("[data-testid='genui-kpi-grid']"));
        Assert.Contains("All gates passed.", cut.Markup);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("data:text/html;base64,PHNjcmlwdD5hbGVydCgxKTwvc2NyaXB0Pg==")]
    [InlineData("data:image/svg+xml;base64,PHN2ZyBvbmxvYWQ9YWxlcnQoMSk+PC9zdmc+")]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("//evil.example/payload.png")]
    public void GenUiSpecParser_Rejects_Unsafe_Media_Urls(string unsafeUrl)
    {
        Assert.Null(GenUiSpecParser.SanitizeUrl(unsafeUrl));

        string json = JsonSerializer.Serialize(new GenUiSpecDto
        {
            Kind = "media-card",
            Title = "Unsafe",
            Media = new GenUiMediaDto { Kind = "image", Url = unsafeUrl }
        }, StudioJsonContext.Default.GenUiSpecDto);

        var result = GenUiSpecParser.Parse(json);
        Assert.False(result.IsSuccess);
        Assert.Contains("security policy", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GenUiSurface_Malformed_Unknown_And_Xss_Payloads_Fail_Safely()
    {
        using var ctx = new TestContext();

        // 1. Malformed JSON -> graceful fallback card
        var badCut = ctx.RenderComponent<GenUiSurface>(ps => ps.Add(p => p.RawJson, "{not valid json!!}"));
        Assert.NotNull(badCut.Find("[data-testid='genui-fallback']"));

        // 2. Unknown widget kind -> graceful fallback card
        var unknownCut = ctx.RenderComponent<GenUiSurface>(ps => ps.Add(p => p.RawJson, """{"kind":"raw-html","html":"<script>alert(1)</script>"}"""));
        Assert.NotNull(unknownCut.Find("[data-testid='genui-fallback']"));
        Assert.Empty(unknownCut.FindAll("script"));

        // 3. XSS inside text field is HTML-encoded, never executed as DOM element
        string xssJson = """
            {
              "kind": "kpi-grid",
              "title": "<img src=x onerror=alert(1)>",
              "items": [{ "label": "<script>alert(1)</script>", "value": "<b>safe</b>", "accent": "cyan" }]
            }
            """;
        var xssCut = ctx.RenderComponent<GenUiSurface>(ps => ps.Add(p => p.RawJson, xssJson));
        Assert.Empty(xssCut.FindAll("script"));
        Assert.Empty(xssCut.FindAll("img"));
        Assert.Contains("<script>alert(1)</script>", xssCut.Find(".gs-genui-kpi-label").TextContent);
    }
}
