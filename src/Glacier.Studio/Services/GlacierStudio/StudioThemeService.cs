using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Glacier.Studio.Services;

public sealed record AccentPreset(
    string Id,
    string DisplayName,
    string SwatchHex,
    string DarkPrimaryHex,
    string DarkHoverHex,
    string DarkTextHex,
    string DarkSubtleHex,
    string LightPrimaryHex,
    string LightHoverHex,
    string LightTextHex,
    string LightSubtleHex);

/// <summary>
/// Strict allowlisted accent-color preset catalog mapping normalized preset IDs
/// to validated hex CSS variables (zero arbitrary CSS, URLs, or JS eval).
/// </summary>
public static class StudioThemeService
{
    public const string DefaultAccentPresetId = "cyan";

    private static readonly Regex SafeHexColorRegex = new(@"^#[0-9a-fA-F]{6}([0-9a-fA-F]{2})?$", RegexOptions.Compiled);

    private static readonly string[] AllowedCssVariableNames =
    [
        "--accent-primary",
        "--accent-hover",
        "--accent-text",
        "--accent-subtle"
    ];

    private static readonly IReadOnlyList<AccentPreset> Catalog =
    [
        new AccentPreset(
            Id: "cyan",
            DisplayName: "Glacial Cyan",
            SwatchHex: "#06b6d4",
            DarkPrimaryHex: "#06b6d4",
            DarkHoverHex: "#0891b2",
            DarkTextHex: "#22d3ee",
            DarkSubtleHex: "#06b6d426",
            LightPrimaryHex: "#0891b2",
            LightHoverHex: "#0e7490",
            LightTextHex: "#0e7490",
            LightSubtleHex: "#0891b21f"),
        new AccentPreset(
            Id: "emerald",
            DisplayName: "Emerald",
            SwatchHex: "#10b981",
            DarkPrimaryHex: "#10b981",
            DarkHoverHex: "#059669",
            DarkTextHex: "#34d399",
            DarkSubtleHex: "#10b98126",
            LightPrimaryHex: "#059669",
            LightHoverHex: "#047857",
            LightTextHex: "#047857",
            LightSubtleHex: "#0596691f"),
        new AccentPreset(
            Id: "amber",
            DisplayName: "Amber",
            SwatchHex: "#f59e0b",
            DarkPrimaryHex: "#f59e0b",
            DarkHoverHex: "#d97706",
            DarkTextHex: "#fbbf24",
            DarkSubtleHex: "#f59e0b26",
            LightPrimaryHex: "#d97706",
            LightHoverHex: "#b45309",
            LightTextHex: "#b45309",
            LightSubtleHex: "#d977061f"),
        new AccentPreset(
            Id: "violet",
            DisplayName: "Violet",
            SwatchHex: "#8b5cf6",
            DarkPrimaryHex: "#8b5cf6",
            DarkHoverHex: "#7c3aed",
            DarkTextHex: "#a78bfa",
            DarkSubtleHex: "#8b5cf626",
            LightPrimaryHex: "#7c3aed",
            LightHoverHex: "#6d28d9",
            LightTextHex: "#6d28d9",
            LightSubtleHex: "#7c3aed1f"),
        new AccentPreset(
            Id: "rose",
            DisplayName: "Rose",
            SwatchHex: "#f43f5e",
            DarkPrimaryHex: "#f43f5e",
            DarkHoverHex: "#e11d48",
            DarkTextHex: "#fb7185",
            DarkSubtleHex: "#f43f5e26",
            LightPrimaryHex: "#e11d48",
            LightHoverHex: "#be123c",
            LightTextHex: "#be123c",
            LightSubtleHex: "#e11d481f")
    ];

    private static readonly Dictionary<string, AccentPreset> PresetsById =
        Catalog.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, string> PresetAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["glacial"] = "cyan",
        ["ice"] = "cyan",
        ["glacial-cyan"] = "cyan"
    };

    public static IReadOnlyList<AccentPreset> Presets => Catalog;
    public static IReadOnlyList<string> AllowedCssVariables => AllowedCssVariableNames;

    public static string NormalizePresetId(string? rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId))
            return DefaultAccentPresetId;

        string trimmed = rawId.Trim().ToLowerInvariant();
        if (PresetAliases.TryGetValue(trimmed, out string? aliasTarget))
            return aliasTarget;

        return PresetsById.TryGetValue(trimmed, out var preset) ? preset.Id : DefaultAccentPresetId;
    }

    public static bool TryGetPreset(string? rawId, out AccentPreset preset)
    {
        if (!string.IsNullOrWhiteSpace(rawId))
        {
            string key = rawId.Trim().ToLowerInvariant();
            if (PresetAliases.TryGetValue(key, out string? aliasTarget))
                key = aliasTarget;

            if (PresetsById.TryGetValue(key, out var found))
            {
                preset = found;
                return true;
            }
        }

        preset = PresetsById[DefaultAccentPresetId];
        return false;
    }

    public static AccentPreset GetPresetOrDefault(string? rawId)
    {
        TryGetPreset(rawId, out var preset);
        return preset;
    }

    public static IReadOnlyDictionary<string, string> GetCssVariables(string? rawId, bool isLightTheme = false)
    {
        var preset = GetPresetOrDefault(rawId);
        string primary = isLightTheme ? preset.LightPrimaryHex : preset.DarkPrimaryHex;
        string hover = isLightTheme ? preset.LightHoverHex : preset.DarkHoverHex;
        string text = isLightTheme ? preset.LightTextHex : preset.DarkTextHex;
        string subtle = isLightTheme ? preset.LightSubtleHex : preset.DarkSubtleHex;

        return new Dictionary<string, string>(4, StringComparer.Ordinal)
        {
            ["--accent-primary"] = ValidateSafeHex(primary),
            ["--accent-hover"] = ValidateSafeHex(hover),
            ["--accent-text"] = ValidateSafeHex(text),
            ["--accent-subtle"] = ValidateSafeHex(subtle)
        };
    }

    public static bool IsSafeHexColor(string? value)
        => !string.IsNullOrWhiteSpace(value) && SafeHexColorRegex.IsMatch(value.Trim());

    public static bool IsAllowedCssVariableName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string trimmed = name.Trim();
        for (int i = 0; i < AllowedCssVariableNames.Length; i++)
        {
            if (string.Equals(AllowedCssVariableNames[i], trimmed, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string ValidateSafeHex(string candidate)
    {
        if (!IsSafeHexColor(candidate))
            throw new InvalidOperationException($"Unsafe CSS color value '{candidate}'.");
        return candidate.Trim().ToLowerInvariant();
    }
}
