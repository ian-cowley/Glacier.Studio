using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.RegularExpressions;
using Glacier.Studio.Serialization;

namespace Glacier.Studio.Services;

public enum GenUiSegmentKind
{
    Markdown,
    GenUiBlock
}

public sealed record GenUiContentSegment(GenUiSegmentKind Kind, string Content);

public sealed record GenUiParseResult(
    bool IsSuccess,
    GenUiSpecDto? Spec,
    string? ErrorMessage,
    string RawJson,
    bool IsStreamingIncomplete = false)
{
    public static GenUiParseResult Ok(GenUiSpecDto spec, string rawJson) =>
        new(true, spec, null, rawJson, false);

    public static GenUiParseResult Fail(string error, string rawJson, bool isIncomplete = false) =>
        new(false, null, error, rawJson, isIncomplete);
}

public sealed record GenUiActionEvent(
    string ActionId,
    string Target,
    string? StudioMode,
    string JsonPayload,
    string? FormattedPrompt,
    IReadOnlyDictionary<string, string?> Values);

/// <summary>
/// Strictly safe parser, fence extractor, and URL/accent sanitizer for declarative
/// <c>```glacier-genui</c> JSON blocks embedded in assistant messages.
/// Never emits raw HTML, MarkupString, JavaScript, or arbitrary CSS.
/// </summary>
public static class GenUiSpecParser
{
    private const string FenceMarker = "```glacier-genui";
    private const int MaxJsonLengthChars = 512_000;
    private const int MaxBase64LengthChars = 28_000_000;

    private static readonly Regex SafeBase64Regex = new(
        @"^[A-Za-z0-9+/=\r\n]+$",
        RegexOptions.Compiled);

    private static readonly HashSet<string> SupportedKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "kpi-grid",
        "comparison-table",
        "bar-chart",
        "media-card",
        "param-controls"
    };

    private static readonly HashSet<string> AllowedMediaDataMimes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/jpg",
        "image/webp",
        "image/gif",
        "video/mp4",
        "video/webm",
        "audio/wav",
        "audio/x-wav",
        "audio/mpeg",
        "audio/ogg",
        "audio/webm"
    };

    /// <summary>
    /// Splits assistant markdown content into alternating plain Markdown segments and
    /// <c>```glacier-genui ... ```</c> blocks.
    /// </summary>
    public static IReadOnlyList<GenUiContentSegment> SplitContent(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown))
            return Array.Empty<GenUiContentSegment>();

        if (!markdown.Contains(FenceMarker, StringComparison.OrdinalIgnoreCase))
            return new[] { new GenUiContentSegment(GenUiSegmentKind.Markdown, markdown) };

        var segments = new List<GenUiContentSegment>();
        int pos = 0;

        while (pos < markdown.Length)
        {
            int start = markdown.IndexOf(FenceMarker, pos, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                string tail = markdown[pos..];
                if (!string.IsNullOrWhiteSpace(tail))
                    segments.Add(new GenUiContentSegment(GenUiSegmentKind.Markdown, tail));
                break;
            }

            // Ensure marker begins at start of string or line boundary
            bool atLineStart = start == 0 || markdown[start - 1] is '\n' or '\r';
            if (!atLineStart)
            {
                int nextSearch = start + FenceMarker.Length;
                segments.Add(new GenUiContentSegment(GenUiSegmentKind.Markdown, markdown[pos..nextSearch]));
                pos = nextSearch;
                continue;
            }

            if (start > pos)
            {
                string before = markdown[pos..start];
                if (!string.IsNullOrWhiteSpace(before))
                    segments.Add(new GenUiContentSegment(GenUiSegmentKind.Markdown, before));
            }

            int afterMarker = start + FenceMarker.Length;
            // Require whitespace/newline after the fence language tag
            if (afterMarker < markdown.Length && markdown[afterMarker] is not ('\r' or '\n' or ' ' or '\t'))
            {
                segments.Add(new GenUiContentSegment(GenUiSegmentKind.Markdown, markdown[start..afterMarker]));
                pos = afterMarker;
                continue;
            }

            int lineEnd = markdown.IndexOf('\n', afterMarker);
            int bodyStart = lineEnd >= 0 ? lineEnd + 1 : markdown.Length;

            int closeIdx = FindClosingFence(markdown, bodyStart);
            if (closeIdx < 0)
            {
                string incompleteBody = bodyStart < markdown.Length ? markdown[bodyStart..] : "";
                segments.Add(new GenUiContentSegment(GenUiSegmentKind.GenUiBlock, incompleteBody));
                break;
            }

            string jsonBody = markdown[bodyStart..closeIdx].Trim();
            segments.Add(new GenUiContentSegment(GenUiSegmentKind.GenUiBlock, jsonBody));

            int afterClose = closeIdx + 3;
            if (afterClose < markdown.Length && markdown[afterClose] == '\r') afterClose++;
            if (afterClose < markdown.Length && markdown[afterClose] == '\n') afterClose++;
            pos = afterClose;
        }

        return segments;
    }

    private static int FindClosingFence(string text, int start)
    {
        int idx = start;
        while (idx < text.Length)
        {
            int found = text.IndexOf("```", idx, StringComparison.Ordinal);
            if (found < 0)
                return -1;

            bool atLineStart = found == start || text[found - 1] is '\n' or '\r';
            if (atLineStart)
                return found;

            idx = found + 3;
        }
        return -1;
    }

    /// <summary>
    /// Parses and validates a declarative <c>glacier-genui</c> JSON specification.
    /// Rejects unknown widget kinds, malformed JSON, and oversized payloads.
    /// </summary>
    public static GenUiParseResult Parse(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return GenUiParseResult.Fail("Empty GenUI specification.", rawJson ?? "", isIncomplete: true);

        string trimmed = rawJson.Trim();
        if (trimmed.Length > MaxJsonLengthChars && !trimmed.Contains("\"data_b64\"", StringComparison.OrdinalIgnoreCase))
            return GenUiParseResult.Fail("GenUI specification exceeds maximum safe size.", trimmed);

        if (trimmed.Length > MaxBase64LengthChars)
            return GenUiParseResult.Fail("GenUI media payload exceeds maximum safe size.", "");

        try
        {
            var spec = JsonSerializer.Deserialize(trimmed, StudioJsonContext.Default.GenUiSpecDto);
            if (spec == null || string.IsNullOrWhiteSpace(spec.Kind))
                return GenUiParseResult.Fail("Missing required 'kind' field in GenUI spec.", trimmed);

            string kind = spec.Kind.Trim().ToLowerInvariant();
            if (!SupportedKinds.Contains(kind))
                return GenUiParseResult.Fail($"Unsupported GenUI widget kind '{spec.Kind}'.", trimmed);

            spec.Kind = kind;

            // Per-kind structural sanity checks
            switch (kind)
            {
                case "kpi-grid" when spec.Items == null || spec.Items.Count == 0:
                    return GenUiParseResult.Fail("kpi-grid requires a non-empty 'items' array.", trimmed);
                case "comparison-table" when spec.Columns == null || spec.Columns.Count == 0:
                    return GenUiParseResult.Fail("comparison-table requires a non-empty 'columns' array.", trimmed);
                case "bar-chart" when spec.Bars == null || spec.Bars.Count == 0:
                    return GenUiParseResult.Fail("bar-chart requires a non-empty 'bars' array.", trimmed);
                case "media-card" when spec.Media == null:
                    return GenUiParseResult.Fail("media-card requires a 'media' object.", trimmed);
                case "param-controls" when spec.Controls == null || spec.Controls.Count == 0:
                    return GenUiParseResult.Fail("param-controls requires a non-empty 'controls' array.", trimmed);
            }

            if (kind == "media-card" && spec.Media != null)
            {
                string? safeSrc = ResolveSafeMediaSource(spec.Media);
                if (string.IsNullOrEmpty(safeSrc))
                    return GenUiParseResult.Fail("media-card source URL or base64 payload was rejected by security policy.", trimmed);
            }

            return GenUiParseResult.Ok(spec, trimmed);
        }
        catch (JsonException ex)
        {
            bool looksPartial = !trimmed.EndsWith('}');
            return GenUiParseResult.Fail($"Malformed GenUI JSON: {ex.Message}", trimmed, isIncomplete: looksPartial);
        }
    }

    /// <summary>
    /// Returns a strictly sanitized <c>src</c> URL for image/video/audio media elements, or <c>null</c>
    /// if the source uses a dangerous scheme (<c>javascript:</c>, <c>vbscript:</c>, <c>data:text/html</c>,
    /// <c>data:image/svg+xml</c>, <c>file:</c>, protocol-relative URLs, etc.).
    /// </summary>
    public static string? ResolveSafeMediaSource(GenUiMediaDto? media)
    {
        if (media == null)
            return null;

        if (!string.IsNullOrWhiteSpace(media.DataB64))
        {
            string mime = NormalizeAllowedMime(media.MimeType, media.Kind);
            if (string.IsNullOrEmpty(mime))
                return null;

            string raw = media.DataB64.Trim();
            if (raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                return SanitizeUrl(raw, allowMediaDataUri: true);
            }

            if (raw.Length > MaxBase64LengthChars || !SafeBase64Regex.IsMatch(raw))
                return null;

            string clean = raw.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
            return $"data:{mime};base64,{clean}";
        }

        return SanitizeUrl(media.Url, allowMediaDataUri: true);
    }

    public static string? SanitizeUrl(string? url, bool allowMediaDataUri = true)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        string trimmed = url.Trim();

        // Block control chars, angle brackets, quotes, backslashes in URLs
        foreach (char c in trimmed)
        {
            if (c < 0x20 || c is '<' or '>' or '"' or '\'' or '\\')
                return null;
        }

        if (trimmed.StartsWith("//", StringComparison.Ordinal))
            return null;

        if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            if (!allowMediaDataUri)
                return null;

            int comma = trimmed.IndexOf(',');
            if (comma < 0)
                return null;

            string header = trimmed[5..comma];
            if (!header.EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                return null;

            string mime = header[..^";base64".Length].Trim().ToLowerInvariant();
            if (!AllowedMediaDataMimes.Contains(mime))
                return null;

            string payload = trimmed[(comma + 1)..];
            if (string.IsNullOrEmpty(payload) || payload.Length > MaxBase64LengthChars || !SafeBase64Regex.IsMatch(payload))
                return null;

            string cleanPayload = payload.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
            return $"data:{mime};base64,{cleanPayload}";
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            if (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                return uri.AbsoluteUri;

            return null;
        }

        return null;
    }

    private static string NormalizeAllowedMime(string? requestedMime, string? mediaKind)
    {
        if (!string.IsNullOrWhiteSpace(requestedMime))
        {
            string m = requestedMime.Trim().ToLowerInvariant();
            if (AllowedMediaDataMimes.Contains(m))
                return m;
            return "";
        }

        return (mediaKind ?? "").Trim().ToLowerInvariant() switch
        {
            "video" => "video/mp4",
            "audio" => "audio/wav",
            _ => "image/png"
        };
    }

    public static string SanitizeAccent(string? accent)
    {
        return (accent ?? "").Trim().ToLowerInvariant() switch
        {
            "emerald" or "green" or "ok" => "emerald",
            "amber" or "yellow" or "warn" => "amber",
            "rose" or "red" or "err" or "error" => "rose",
            "violet" or "purple" => "violet",
            "slate" or "muted" or "gray" or "grey" => "slate",
            _ => "cyan"
        };
    }

    public static string AccentHex(string? accent) => SanitizeAccent(accent) switch
    {
        "emerald" => "#10b981",
        "amber" => "#f59e0b",
        "rose" => "#f43f5e",
        "violet" => "#a78bfa",
        "slate" => "#64748b",
        _ => "#06b6d4"
    };

    public static string ApplyPromptTemplate(string? template, IReadOnlyDictionary<string, string?> values)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return JsonSerializer.Serialize(
                new GenUiActionPayloadDto
                {
                    ActionId = "apply",
                    Target = "chat",
                    Values = new Dictionary<string, string?>(values)
                },
                StudioJsonContext.Default.GenUiActionPayloadDto);
        }

        string result = template;
        foreach (var kvp in values)
        {
            result = result.Replace("{" + kvp.Key + "}", kvp.Value ?? "", StringComparison.OrdinalIgnoreCase);
        }
        return result;
    }
}
