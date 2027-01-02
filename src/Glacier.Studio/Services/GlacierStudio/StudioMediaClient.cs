using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Studio.Serialization;

namespace Glacier.Studio.Services;

public sealed record StudioMediaResult<T>(
    bool IsSuccess,
    T? Data,
    string? ErrorMessage,
    int StatusCode,
    long ElapsedMs,
    bool IsOffline = false)
{
    public static StudioMediaResult<T> Ok(T data, int statusCode, long elapsedMs) =>
        new(true, data, null, statusCode, elapsedMs, IsOffline: false);

    public static StudioMediaResult<T> Fail(string message, int statusCode, long elapsedMs, bool isOffline = false) =>
        new(false, default, message, statusCode, elapsedMs, isOffline);
}

public sealed class StudioImageGenRequest
{
    public string Prompt { get; set; } = "";
    public string? NegativePrompt { get; set; }
    public int Width { get; set; } = 512;
    public int Height { get; set; } = 512;
    public int Steps { get; set; } = 4;
    public float CfgScale { get; set; } = 3.5f;
    public int? Seed { get; set; }
    public string? Solver { get; set; } = "euler";
    public string? Model { get; set; }
}

public sealed record StudioImageGenResult(
    string Base64Png,
    int Width,
    int Height,
    long ElapsedMs,
    string? RevisedPrompt);

public sealed class StudioVideoGenRequest
{
    public string Prompt { get; set; } = "";
    public string? NegativePrompt { get; set; }
    public int Width { get; set; } = 512;
    public int Height { get; set; } = 320;
    public float DurationSec { get; set; } = 2.0f;
    public int Fps { get; set; } = 24;
    public int Steps { get; set; } = 8;
    public float CfgScale { get; set; } = 1.0f;
    public int? Seed { get; set; } = 42;
    public bool Upscale { get; set; }
    public string? FirstFrameBase64 { get; set; }
    public string? LastFrameBase64 { get; set; }
    public float Strength { get; set; } = 0.75f;
    public string? Model { get; set; }
    public string? Preset { get; set; }
    public float? Shift { get; set; }
    public int? MotionFrames { get; set; }
    public string? LightVaePath { get; set; }

    /// <summary>Creates a request pre-populated with the verified fast preset (<c>steps=4, shift=5.0, motion=5</c>).</summary>
    public static StudioVideoGenRequest CreateFastPreset(string prompt) => new()
    {
        Prompt = prompt,
        Preset = "fast",
        Steps = 4,
        Shift = 5.0f,
        MotionFrames = 5
    };

    /// <summary>Creates a request pre-populated with the verified hero preset (<c>steps=5, shift=7.0, motion=5</c>).</summary>
    public static StudioVideoGenRequest CreateHeroPreset(string prompt) => new()
    {
        Prompt = prompt,
        Preset = "hero",
        Steps = 5,
        Shift = 7.0f,
        MotionFrames = 5
    };
}

public sealed record StudioVideoGenResult(
    string Base64Video,
    string MimeType,
    string Format,
    int Width,
    int Height,
    int NumFrames,
    int Fps,
    long ElapsedMs,
    string? AudioBase64,
    int? AudioSampleRate,
    int? AudioChannels);

public sealed class StudioSpeechRequest
{
    public string Text { get; set; } = "";
    public string Voice { get; set; } = "bella";
    public float Speed { get; set; } = 1.0f;
    public string? Instructions { get; set; }
    public string? ReferenceAudioBase64 { get; set; }
    public string? ReferenceText { get; set; }
    public string? Model { get; set; }
}

public sealed record StudioSpeechResult(
    byte[] WavBytes,
    string Base64Wav,
    string ContentType,
    long ElapsedMs);

public sealed class StudioTranscriptionRequest
{
    public byte[] AudioBytes { get; set; } = Array.Empty<byte>();
    public string FileName { get; set; } = "audio.wav";
    public string ContentType { get; set; } = "audio/wav";
    public string? Language { get; set; }
    public string ResponseFormat { get; set; } = "verbose_json";
}

public sealed record StudioTranscriptionResult(
    string Text,
    string? Language,
    double? DurationSec,
    IReadOnlyList<MediaTranscriptionSegmentDto> Segments,
    long ElapsedMs);

public sealed class StudioVisionRequest
{
    public string Prompt { get; set; } = "Describe this image in detail.";
    public string ImageBase64 { get; set; } = "";
    public string MimeType { get; set; } = "image/png";
    public string? Model { get; set; }
    public int MaxTokens { get; set; } = 512;
}

public sealed record StudioVisionResult(
    string Text,
    string? Model,
    long ElapsedMs);

public sealed class StudioMediaChainPayload
{
    public string TargetMode { get; init; } = "video";
    public string? Base64Data { get; init; }
    public string? MimeType { get; init; }
    public string? PromptHint { get; init; }
    public string? Label { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public int? Steps { get; init; }
    public float? Strength { get; init; }
    public bool? Upscale { get; init; }
    public float? DurationSec { get; init; }
    public int? Fps { get; init; }
    public string? Voice { get; init; }
}

/// <summary>
/// Typed Native-AOT HTTP client wrapping Glacier.Serve's OpenAI-compatible multimodal endpoints
/// (<c>/v1/media/capabilities</c>, <c>/v1/images/generations</c>, <c>/v1/videos/generations</c>,
/// <c>/v1/audio/speech</c>, <c>/v1/audio/transcriptions</c>, and multimodal <c>/v1/chat/completions</c>).
/// Also coordinates in-app chaining (e.g., FLUX T2I -&gt; 1-click LTX-2 I2V, GenUI -&gt; Media Studio).
/// </summary>
public sealed class StudioMediaClient
{
    private readonly HttpClient _http;
    private readonly GlacierStudioState _state;
    private readonly object _chainLock = new();
    private StudioMediaChainPayload? _pendingChain;
    private string? _lastGeneratedImageBase64;
    private string? _lastGeneratedImagePrompt;

    public string? BaseUrlOverride { get; set; }

    public event Action? OnMediaStateChanged;

    public MediaCapabilitiesDto? LastCapabilities { get; private set; }
    public bool? IsServerReachable { get; private set; }
    public string? LastGeneratedImageBase64 => _lastGeneratedImageBase64;
    public string? LastGeneratedImagePrompt => _lastGeneratedImagePrompt;

    public StudioMediaClient(HttpClient httpClient, GlacierStudioState state)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _state = state ?? throw new ArgumentNullException(nameof(state));
    }

    public string ResolveServerBaseUrl()
    {
        string raw = !string.IsNullOrWhiteSpace(BaseUrlOverride)
            ? BaseUrlOverride.Trim()
            : _state.EndpointUrl?.Trim() ?? "";

        if (string.IsNullOrWhiteSpace(raw))
            raw = "http://127.0.0.1:5055";

        raw = raw.TrimEnd('/');
        if (raw.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            raw = raw[..^3];

        if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return "http://127.0.0.1:5055";
        }

        return uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath.TrimEnd('/');
    }

    public void QueueAnimateInLtx2(string imageBase64, string? promptHint = null, string? label = null)
    {
        if (string.IsNullOrWhiteSpace(imageBase64))
            return;

        string cleanB64 = StripDataUriPrefix(imageBase64);
        lock (_chainLock)
        {
            _pendingChain = new StudioMediaChainPayload
            {
                TargetMode = "video",
                Base64Data = cleanB64,
                MimeType = "image/png",
                PromptHint = promptHint,
                Label = string.IsNullOrWhiteSpace(label) ? "Chained frame" : label.Trim()
            };
        }
        _state.OpenRightPanel("media");
        OnMediaStateChanged?.Invoke();
    }

    public void QueueChainToStudio(StudioMediaChainPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        lock (_chainLock)
        {
            _pendingChain = payload;
        }
        _state.OpenRightPanel("media");
        OnMediaStateChanged?.Invoke();
    }

    public StudioMediaChainPayload? ConsumePendingChain()
    {
        lock (_chainLock)
        {
            StudioMediaChainPayload? p = _pendingChain;
            _pendingChain = null;
            return p;
        }
    }

    public async Task<StudioMediaResult<IReadOnlyList<string>>> ListModelsAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        string url = $"{ResolveServerBaseUrl()}/v1/models";
        try
        {
            using var req = CreateRequest(HttpMethod.Get, url);
            using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
            sw.Stop();
            string body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                return StudioMediaResult<IReadOnlyList<string>>.Fail(
                    ExtractErrorMessage(body, res.StatusCode), (int)res.StatusCode, sw.ElapsedMilliseconds);
            }

            var parsed = JsonSerializer.Deserialize(body, StudioJsonContext.Default.OpenAiModelsListResponseDto);
            var ids = new List<string>();
            if (parsed?.Data != null)
            {
                foreach (var item in parsed.Data)
                {
                    if (!string.IsNullOrWhiteSpace(item.Id) && !ids.Contains(item.Id, StringComparer.OrdinalIgnoreCase))
                        ids.Add(item.Id.Trim());
                }
            }
            IsServerReachable = true;
            return StudioMediaResult<IReadOnlyList<string>>.Ok(ids, (int)res.StatusCode, sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            sw.Stop();
            IsServerReachable = false;
            return StudioMediaResult<IReadOnlyList<string>>.Fail(
                $"Models endpoint unreachable at {url}. ({ex.Message})", 0, sw.ElapsedMilliseconds, isOffline: true);
        }
        catch (JsonException ex)
        {
            sw.Stop();
            return StudioMediaResult<IReadOnlyList<string>>.Fail(
                $"Invalid JSON from /v1/models: {ex.Message}", 0, sw.ElapsedMilliseconds);
        }
    }

    public async Task<StudioMediaResult<MediaCapabilitiesDto>> GetCapabilitiesAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        string url = $"{ResolveServerBaseUrl()}/v1/media/capabilities";
        try
        {
            using var req = CreateRequest(HttpMethod.Get, url);
            using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
            sw.Stop();
            string body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!res.IsSuccessStatusCode)
            {
                IsServerReachable = true;
                return StudioMediaResult<MediaCapabilitiesDto>.Fail(
                    ExtractErrorMessage(body, res.StatusCode), (int)res.StatusCode, sw.ElapsedMilliseconds);
            }

            var dto = JsonSerializer.Deserialize(body, StudioJsonContext.Default.MediaCapabilitiesDto);
            if (dto == null)
                return StudioMediaResult<MediaCapabilitiesDto>.Fail("Empty capabilities response.", (int)res.StatusCode, sw.ElapsedMilliseconds);

            LastCapabilities = dto;
            IsServerReachable = true;
            OnMediaStateChanged?.Invoke();
            return StudioMediaResult<MediaCapabilitiesDto>.Ok(dto, (int)res.StatusCode, sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            sw.Stop();
            IsServerReachable = false;
            OnMediaStateChanged?.Invoke();
            return StudioMediaResult<MediaCapabilitiesDto>.Fail(
                $"Glacier.Serve offline or unreachable at {ResolveServerBaseUrl()}. ({ex.Message})",
                0, sw.ElapsedMilliseconds, isOffline: true);
        }
    }

    public async Task<StudioMediaResult<StudioImageGenResult>> GenerateImageAsync(
        StudioImageGenRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Prompt))
            return StudioMediaResult<StudioImageGenResult>.Fail("Prompt is required for image generation.", 400, 0);

        var sw = Stopwatch.StartNew();
        string url = $"{ResolveServerBaseUrl()}/v1/images/generations";
        var dto = new MediaImageGenRequestDto
        {
            Model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim(),
            Prompt = request.Prompt.Trim(),
            NegativePrompt = string.IsNullOrWhiteSpace(request.NegativePrompt) ? null : request.NegativePrompt.Trim(),
            Size = $"{Math.Clamp(request.Width, 64, 2048)}x{Math.Clamp(request.Height, 64, 2048)}",
            N = 1,
            Steps = Math.Clamp(request.Steps, 1, 100),
            CfgScale = Math.Clamp(request.CfgScale, 0f, 30f),
            Seed = request.Seed,
            Solver = string.IsNullOrWhiteSpace(request.Solver) ? null : request.Solver.Trim(),
            ResponseFormat = "b64_json"
        };

        try
        {
            using var req = CreateJsonRequest(url, JsonSerializer.Serialize(dto, StudioJsonContext.Default.MediaImageGenRequestDto));
            using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
            sw.Stop();
            string body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!res.IsSuccessStatusCode)
            {
                return StudioMediaResult<StudioImageGenResult>.Fail(
                    ExtractErrorMessage(body, res.StatusCode), (int)res.StatusCode, sw.ElapsedMilliseconds);
            }

            var parsed = JsonSerializer.Deserialize(body, StudioJsonContext.Default.MediaImageGenResponseDto);
            var first = parsed?.Data.Count > 0 ? parsed.Data[0] : null;
            if (first == null || string.IsNullOrWhiteSpace(first.B64Json))
            {
                return StudioMediaResult<StudioImageGenResult>.Fail(
                    "Image endpoint returned no base64 image payload.", (int)res.StatusCode, sw.ElapsedMilliseconds);
            }

            _lastGeneratedImageBase64 = StripDataUriPrefix(first.B64Json);
            _lastGeneratedImagePrompt = request.Prompt.Trim();
            IsServerReachable = true;

            return StudioMediaResult<StudioImageGenResult>.Ok(
                new StudioImageGenResult(
                    _lastGeneratedImageBase64,
                    first.Width ?? request.Width,
                    first.Height ?? request.Height,
                    sw.ElapsedMilliseconds,
                    first.RevisedPrompt),
                (int)res.StatusCode,
                sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            sw.Stop();
            IsServerReachable = false;
            return StudioMediaResult<StudioImageGenResult>.Fail(
                $"Glacier.Serve offline or timed out: {ex.Message}", 0, sw.ElapsedMilliseconds, isOffline: true);
        }
        catch (JsonException ex)
        {
            sw.Stop();
            return StudioMediaResult<StudioImageGenResult>.Fail(
                $"Invalid JSON response from image endpoint: {ex.Message}", 0, sw.ElapsedMilliseconds);
        }
    }

    public async Task<StudioMediaResult<StudioVideoGenResult>> GenerateVideoAsync(
        StudioVideoGenRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Prompt))
            return StudioMediaResult<StudioVideoGenResult>.Fail("Prompt is required for video generation.", 400, 0);

        var sw = Stopwatch.StartNew();
        string url = $"{ResolveServerBaseUrl()}/v1/videos/generations";
        int fps = Math.Clamp(request.Fps, 1, 60);
        float duration = Math.Clamp(request.DurationSec, 0.25f, 30f);

        var dto = new MediaVideoGenRequestDto
        {
            Model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim(),
            Prompt = request.Prompt.Trim(),
            NegativePrompt = string.IsNullOrWhiteSpace(request.NegativePrompt) ? null : request.NegativePrompt.Trim(),
            Width = Math.Clamp(request.Width, 64, 2048),
            Height = Math.Clamp(request.Height, 64, 2048),
            DurationSec = duration,
            NumFrames = Math.Clamp((int)MathF.Round(duration * fps) + 1, 5, 256),
            Fps = fps,
            Steps = Math.Clamp(request.Steps, 1, 100),
            CfgScale = Math.Clamp(request.CfgScale, 0f, 30f),
            Seed = request.Seed,
            Upscale = request.Upscale,
            Preset = string.IsNullOrWhiteSpace(request.Preset) ? null : request.Preset.Trim(),
            Shift = request.Shift,
            MotionFrames = request.MotionFrames,
            LightVaePath = string.IsNullOrWhiteSpace(request.LightVaePath) ? null : request.LightVaePath.Trim(),
            FirstFrameB64 = string.IsNullOrWhiteSpace(request.FirstFrameBase64) ? null : StripDataUriPrefix(request.FirstFrameBase64),
            LastFrameB64 = string.IsNullOrWhiteSpace(request.LastFrameBase64) ? null : StripDataUriPrefix(request.LastFrameBase64),
            Strength = Math.Clamp(request.Strength, 0f, 1f),
            Format = "mp4",
            ResponseFormat = "b64_json"
        };

        try
        {
            using var req = CreateJsonRequest(url, JsonSerializer.Serialize(dto, StudioJsonContext.Default.MediaVideoGenRequestDto));
            using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
            sw.Stop();
            string body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!res.IsSuccessStatusCode)
            {
                return StudioMediaResult<StudioVideoGenResult>.Fail(
                    ExtractErrorMessage(body, res.StatusCode), (int)res.StatusCode, sw.ElapsedMilliseconds);
            }

            var parsed = JsonSerializer.Deserialize(body, StudioJsonContext.Default.MediaVideoGenResponseDto);
            if (parsed == null || string.IsNullOrWhiteSpace(parsed.B64Json))
            {
                return StudioMediaResult<StudioVideoGenResult>.Fail(
                    "Video endpoint returned no base64 video payload.", (int)res.StatusCode, sw.ElapsedMilliseconds);
            }

            IsServerReachable = true;
            long reportedElapsed = parsed.ElapsedMs > 0 ? parsed.ElapsedMs : sw.ElapsedMilliseconds;
            return StudioMediaResult<StudioVideoGenResult>.Ok(
                new StudioVideoGenResult(
                    StripDataUriPrefix(parsed.B64Json),
                    string.IsNullOrWhiteSpace(parsed.MimeType) ? "video/mp4" : parsed.MimeType,
                    string.IsNullOrWhiteSpace(parsed.Format) ? "mp4" : parsed.Format,
                    parsed.Width > 0 ? parsed.Width : dto.Width ?? request.Width,
                    parsed.Height > 0 ? parsed.Height : dto.Height ?? request.Height,
                    parsed.NumFrames,
                    parsed.Fps > 0 ? parsed.Fps : fps,
                    reportedElapsed,
                    string.IsNullOrWhiteSpace(parsed.AudioB64) ? null : StripDataUriPrefix(parsed.AudioB64),
                    parsed.AudioSampleRate,
                    parsed.AudioChannels),
                (int)res.StatusCode,
                sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            sw.Stop();
            IsServerReachable = false;
            return StudioMediaResult<StudioVideoGenResult>.Fail(
                $"Glacier.Serve offline or timed out: {ex.Message}", 0, sw.ElapsedMilliseconds, isOffline: true);
        }
        catch (JsonException ex)
        {
            sw.Stop();
            return StudioMediaResult<StudioVideoGenResult>.Fail(
                $"Invalid JSON response from video endpoint: {ex.Message}", 0, sw.ElapsedMilliseconds);
        }
    }

    public async Task<StudioMediaResult<StudioSpeechResult>> SynthesizeSpeechAsync(
        StudioSpeechRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Text))
            return StudioMediaResult<StudioSpeechResult>.Fail("Text is required for speech synthesis.", 400, 0);

        var sw = Stopwatch.StartNew();
        string url = $"{ResolveServerBaseUrl()}/v1/audio/speech";
        var dto = new MediaSpeechRequestDto
        {
            Model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim(),
            Input = request.Text.Trim(),
            Voice = string.IsNullOrWhiteSpace(request.Voice) ? "bella" : request.Voice.Trim(),
            Speed = Math.Clamp(request.Speed, 0.25f, 4.0f),
            ResponseFormat = "wav",
            Instructions = string.IsNullOrWhiteSpace(request.Instructions) ? null : request.Instructions.Trim(),
            ReferenceAudioB64 = string.IsNullOrWhiteSpace(request.ReferenceAudioBase64) ? null : StripDataUriPrefix(request.ReferenceAudioBase64),
            ReferenceText = string.IsNullOrWhiteSpace(request.ReferenceText) ? null : request.ReferenceText.Trim()
        };

        try
        {
            using var req = CreateJsonRequest(url, JsonSerializer.Serialize(dto, StudioJsonContext.Default.MediaSpeechRequestDto));
            using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
            sw.Stop();

            if (!res.IsSuccessStatusCode)
            {
                string errBody = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return StudioMediaResult<StudioSpeechResult>.Fail(
                    ExtractErrorMessage(errBody, res.StatusCode), (int)res.StatusCode, sw.ElapsedMilliseconds);
            }

            byte[] wav = await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (wav.Length == 0)
            {
                return StudioMediaResult<StudioSpeechResult>.Fail(
                    "Speech endpoint returned an empty audio stream.", (int)res.StatusCode, sw.ElapsedMilliseconds);
            }

            string contentType = res.Content.Headers.ContentType?.MediaType ?? "audio/wav";
            IsServerReachable = true;
            return StudioMediaResult<StudioSpeechResult>.Ok(
                new StudioSpeechResult(wav, Convert.ToBase64String(wav), contentType, sw.ElapsedMilliseconds),
                (int)res.StatusCode,
                sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            sw.Stop();
            IsServerReachable = false;
            return StudioMediaResult<StudioSpeechResult>.Fail(
                $"Glacier.Serve offline or timed out: {ex.Message}", 0, sw.ElapsedMilliseconds, isOffline: true);
        }
    }

    public async Task<StudioMediaResult<StudioTranscriptionResult>> TranscribeAudioAsync(
        StudioTranscriptionRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.AudioBytes.Length == 0)
            return StudioMediaResult<StudioTranscriptionResult>.Fail("Audio file is empty.", 400, 0);

        var sw = Stopwatch.StartNew();
        string url = $"{ResolveServerBaseUrl()}/v1/audio/transcriptions";
        string format = string.IsNullOrWhiteSpace(request.ResponseFormat)
            ? "verbose_json"
            : request.ResponseFormat.Trim().ToLowerInvariant();

        try
        {
            using var form = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(request.AudioBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue(
                string.IsNullOrWhiteSpace(request.ContentType) ? "audio/wav" : request.ContentType);
            string safeFileName = string.IsNullOrWhiteSpace(request.FileName) ? "audio.wav" : request.FileName;
            form.Add(fileContent, "file", safeFileName);
            form.Add(new StringContent(format), "response_format");
            if (!string.IsNullOrWhiteSpace(request.Language))
                form.Add(new StringContent(request.Language.Trim()), "language");

            using var req = CreateRequest(HttpMethod.Post, url);
            req.Content = form;
            using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
            sw.Stop();
            string body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!res.IsSuccessStatusCode)
            {
                return StudioMediaResult<StudioTranscriptionResult>.Fail(
                    ExtractErrorMessage(body, res.StatusCode), (int)res.StatusCode, sw.ElapsedMilliseconds);
            }

            IsServerReachable = true;

            if (format is "text" or "srt" or "vtt")
            {
                return StudioMediaResult<StudioTranscriptionResult>.Ok(
                    new StudioTranscriptionResult(body.Trim(), request.Language, null, Array.Empty<MediaTranscriptionSegmentDto>(), sw.ElapsedMilliseconds),
                    (int)res.StatusCode,
                    sw.ElapsedMilliseconds);
            }

            if (format == "verbose_json")
            {
                var verbose = JsonSerializer.Deserialize(body, StudioJsonContext.Default.MediaVerboseTranscriptionResponseDto);
                return StudioMediaResult<StudioTranscriptionResult>.Ok(
                    new StudioTranscriptionResult(
                        verbose?.Text ?? "",
                        verbose?.Language ?? request.Language,
                        verbose?.Duration,
                        (IReadOnlyList<MediaTranscriptionSegmentDto>?)verbose?.Segments ?? Array.Empty<MediaTranscriptionSegmentDto>(),
                        sw.ElapsedMilliseconds),
                    (int)res.StatusCode,
                    sw.ElapsedMilliseconds);
            }

            var simple = JsonSerializer.Deserialize(body, StudioJsonContext.Default.MediaTranscriptionResponseDto);
            return StudioMediaResult<StudioTranscriptionResult>.Ok(
                new StudioTranscriptionResult(simple?.Text ?? "", request.Language, null, Array.Empty<MediaTranscriptionSegmentDto>(), sw.ElapsedMilliseconds),
                (int)res.StatusCode,
                sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            sw.Stop();
            IsServerReachable = false;
            return StudioMediaResult<StudioTranscriptionResult>.Fail(
                $"Glacier.Serve offline or timed out: {ex.Message}", 0, sw.ElapsedMilliseconds, isOffline: true);
        }
        catch (JsonException ex)
        {
            sw.Stop();
            return StudioMediaResult<StudioTranscriptionResult>.Fail(
                $"Invalid JSON response from transcription endpoint: {ex.Message}", 0, sw.ElapsedMilliseconds);
        }
    }

    public async Task<StudioMediaResult<StudioVisionResult>> AnalyzeVisionAsync(
        StudioVisionRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ImageBase64))
            return StudioMediaResult<StudioVisionResult>.Fail("An image or frame is required for vision analysis.", 400, 0);

        var sw = Stopwatch.StartNew();
        string url = $"{ResolveServerBaseUrl()}/v1/chat/completions";
        string safeMime = NormalizeSafeImageMime(request.MimeType);
        string dataUri = $"data:{safeMime};base64,{StripDataUriPrefix(request.ImageBase64)}";
        string model = !string.IsNullOrWhiteSpace(request.Model)
            ? request.Model.Trim()
            : (string.IsNullOrWhiteSpace(_state.SelectedModel) ? "default" : _state.SelectedModel.Trim());

        var dto = new VisionChatRequestDto
        {
            Model = model,
            MaxTokens = Math.Clamp(request.MaxTokens, 32, 4096),
            Temperature = 0.2f,
            Stream = false,
            Messages = new List<VisionChatMessageDto>
            {
                new()
                {
                    Role = "user",
                    Content = new List<VisionContentPartDto>
                    {
                        new() { Type = "text", Text = string.IsNullOrWhiteSpace(request.Prompt) ? "Describe this image in detail." : request.Prompt.Trim() },
                        new() { Type = "image_url", ImageUrl = new VisionImageUrlDto { Url = dataUri } }
                    }
                }
            }
        };

        try
        {
            using var req = CreateJsonRequest(url, JsonSerializer.Serialize(dto, StudioJsonContext.Default.VisionChatRequestDto));
            using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
            sw.Stop();
            string body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!res.IsSuccessStatusCode)
            {
                return StudioMediaResult<StudioVisionResult>.Fail(
                    ExtractErrorMessage(body, res.StatusCode), (int)res.StatusCode, sw.ElapsedMilliseconds);
            }

            var parsed = JsonSerializer.Deserialize(body, StudioJsonContext.Default.VisionChatResponseDto);
            string text = parsed?.Choices.Count > 0 ? (parsed.Choices[0].Message?.Content ?? "") : "";
            IsServerReachable = true;
            return StudioMediaResult<StudioVisionResult>.Ok(
                new StudioVisionResult(text.Trim(), parsed?.Model ?? model, sw.ElapsedMilliseconds),
                (int)res.StatusCode,
                sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            sw.Stop();
            IsServerReachable = false;
            return StudioMediaResult<StudioVisionResult>.Fail(
                $"Glacier.Serve offline or timed out: {ex.Message}", 0, sw.ElapsedMilliseconds, isOffline: true);
        }
        catch (JsonException ex)
        {
            sw.Stop();
            return StudioMediaResult<StudioVisionResult>.Fail(
                $"Invalid JSON response from vision endpoint: {ex.Message}", 0, sw.ElapsedMilliseconds);
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string url)
    {
        var req = new HttpRequestMessage(method, url);
        string apiKey = _state.ApiKey;
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
        return req;
    }

    private HttpRequestMessage CreateJsonRequest(string url, string json)
    {
        var req = CreateRequest(HttpMethod.Post, url);
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return req;
    }

    private static string ExtractErrorMessage(string body, HttpStatusCode statusCode)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                var err = JsonSerializer.Deserialize(body, StudioJsonContext.Default.MediaApiErrorEnvelopeDto);
                if (!string.IsNullOrWhiteSpace(err?.Error?.Message))
                    return err.Error.Message;
            }
            catch
            {
                // Fall back to truncated raw text
            }

            string trimmed = body.Trim();
            if (trimmed.Length > 240)
                trimmed = trimmed[..237] + "…";
            return $"HTTP {(int)statusCode}: {trimmed}";
        }

        return $"HTTP {(int)statusCode} ({statusCode})";
    }

    internal static string StripDataUriPrefix(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            int comma = trimmed.IndexOf(',');
            if (comma >= 0)
                return trimmed[(comma + 1)..].Trim();
        }
        return trimmed;
    }

    private static string NormalizeSafeImageMime(string? mime)
    {
        string m = (mime ?? "").Trim().ToLowerInvariant();
        return m switch
        {
            "image/jpeg" or "image/jpg" => "image/jpeg",
            "image/webp" => "image/webp",
            "image/gif" => "image/gif",
            _ => "image/png"
        };
    }
}
