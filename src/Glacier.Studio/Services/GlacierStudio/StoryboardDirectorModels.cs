using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Glacier.Studio.Serialization;

namespace Glacier.Studio.Services;

public enum StoryboardShotStatus
{
    Draft,
    Queued,
    Generating,
    Done,
    Error
}

public sealed class StoryboardShot
{
    public int Index { get; set; }
    public string Title { get; set; } = "";
    public string Prompt { get; set; } = "";
    public string CameraMove { get; set; } = "Push In";
    public string Backend { get; set; } = "LTX-2";
    public float DurationSec { get; set; } = 3.0f;
    public string AudioCue { get; set; } = "";
    public StoryboardShotStatus Status { get; set; } = StoryboardShotStatus.Draft;
    public string? StatusMessage { get; set; }
    public string? PreviewBase64 { get; set; }
    public string? PreviewMimeType { get; set; }
}

/// <summary>
/// Pure-C# 6-shot Storyboard Director expander and <c>Glacier.Video.Cli</c>-compatible
/// episode JSON exporter. Zero external dependencies, 100% Native AOT source-generated.
/// </summary>
public static class StoryboardDirector
{
    public const int MaxShots = 6;

    public static readonly IReadOnlyList<string> CameraMoves =
    [
        "Push In",
        "Pan Right",
        "Pan Left",
        "Orbit",
        "Aerial Pullback",
        "Static Lock"
    ];

    public static readonly IReadOnlyList<string> SupportedBackends =
    [
        "LTX-2",
        "FLUX",
        "Sculta"
    ];

    private static readonly Regex SlugRegex = new(@"[^a-z0-9]+", RegexOptions.Compiled);

    private static readonly (string Title, string Depth, string Beat, string Camera, string Backend, float Dur, string Cue, string Framing)[] DefaultArc =
    [
        ("Opening Hook", "SURFACE", "ESTABLISHING", "Aerial Pullback", "LTX-2", 3.0f, "Deep sub-bass swell + crisp ambient bed", "Wide establishing cinematic aerial shot introducing"),
        ("Hero Subject", "SURFACE", "REVEAL", "Push In", "FLUX", 2.5f, "Warm synth pulse entering", "High-detail hero keyframe highlighting the architecture and textures of"),
        ("3D Structural Detail", "CORE", "ENGINEERING", "Orbit", "Sculta", 3.0f, "Clean mechanical click + subtle riser", "Precision studio 3D CAD cutaway emphasizing watertight geometry for"),
        ("Action Sequence", "CORE", "MOMENTUM", "Pan Right", "LTX-2", 3.5f, "Driving rhythmic percussion", "Dynamic lateral tracking motion showing live energy and movement across"),
        ("Payoff & Scale", "BEDROCK", "CLIMAX", "Pan Left", "LTX-2", 3.0f, "Full stereo harmonic peak", "Dramatic golden-hour sweep capturing peak visual scale of"),
        ("Closing Resolve", "OUTRO", "FINALE", "Static Lock", "FLUX", 2.5f, "Clean fade-out chime", "Balanced minimalist closing frame and title plate summarizing")
    ];

    /// <summary>
    /// Expands a single concept/prompt into up to 6 editable storyboard shots following a cohesive
    /// cinematic narrative arc across <c>LTX-2</c>, <c>FLUX</c>, and <c>Sculta</c>.
    /// </summary>
    public static List<StoryboardShot> ExpandConcept(string? concept, int shotCount = MaxShots)
    {
        string clean = string.IsNullOrWhiteSpace(concept)
            ? "a futuristic alpine glacier AI observatory under cyan aurora"
            : concept.Trim();

        int count = Math.Clamp(shotCount, 1, MaxShots);
        var shots = new List<StoryboardShot>(count);
        for (int i = 0; i < count; i++)
        {
            var beat = DefaultArc[i];
            shots.Add(new StoryboardShot
            {
                Index = i + 1,
                Title = beat.Title,
                Prompt = $"{beat.Framing} {clean}",
                CameraMove = beat.Camera,
                Backend = beat.Backend,
                DurationSec = beat.Dur,
                AudioCue = beat.Cue,
                Status = StoryboardShotStatus.Draft
            });
        }
        return shots;
    }

    public static string MapBackendToVideoSlot(string? backend) => (backend ?? "").Trim().ToLowerInvariant() switch
    {
        "flux" => "flux_image",
        "sculta" => "sculta_3d",
        _ => "ltx2_av"
    };

    public static string MapCameraMoveToMotion(string? cameraMove) => (cameraMove ?? "").Trim().ToLowerInvariant() switch
    {
        "pan left" => "pan_left",
        "pan right" => "pan_right",
        "orbit" => "orbit",
        "aerial pullback" => "zoom_out",
        "static lock" => "static",
        _ => "zoom_in"
    };

    /// <summary>
    /// Exports the current storyboard into a valid <c>Glacier.Video.Cli</c> episode JSON spec
    /// matching the <c>b01_gauntlet_shootout.json</c> schema.
    /// </summary>
    public static string ExportToGlacierVideoEpisodeJson(
        string? title,
        IReadOnlyList<StoryboardShot> shots,
        string aspectRatio = "16:9")
    {
        string effectiveTitle = string.IsNullOrWhiteSpace(title) ? "Glacier Studio Storyboard" : title.Trim();
        string slug = BuildSlug(effectiveTitle);
        string epId = slug.Length > 16 ? slug[..16].ToUpperInvariant() : slug.ToUpperInvariant();
        if (string.IsNullOrEmpty(epId)) epId = "STUDIO";

        bool isVertical = string.Equals(aspectRatio, "9:16", StringComparison.OrdinalIgnoreCase);
        int width = isVertical ? 640 : 1024;
        int height = isVertical ? 1024 : 640;

        var mediaSlots = new List<GlacierVideoMediaSlotDto>(shots.Count);
        var scenes = new List<GlacierVideoSceneDto>(shots.Count);

        for (int i = 0; i < shots.Count; i++)
        {
            var shot = shots[i];
            int num = i + 1;
            string slotId = $"{slug}_slot_{num:D2}";
            string sceneId = $"s{num:D2}_{BuildSlug(shot.Title)}";
            string backend = MapBackendToVideoSlot(shot.Backend);

            var slot = new GlacierVideoMediaSlotDto
            {
                SlotId = slotId,
                SceneId = sceneId,
                Backend = backend,
                Width = width,
                Height = height,
                Caption = $"{shot.Backend} • {shot.Title}",
                Prompt = shot.Prompt,
                Motion = backend == "ltx2_av" ? MapCameraMoveToMotion(shot.CameraMove) : null,
                DurationSec = Math.Clamp(shot.DurationSec, 0.5f, 15.0f),
                View = backend == "sculta_3d" ? "iso" : null,
                Script = backend == "sculta_3d"
                    ? "base = box(16, 12, 3, z0=0) | bevel(top_rim, 0.35) | mat(\"obsidian\", color=(0.08,0.14,0.22), metallic=0.72, roughness=0.28)\ncore = cyl(4, 10, segs=48, z0=3) | bevel(top_rim, 0.3) | mat(\"cyan\", color=(0.0,0.88,1.0), metallic=0.82, roughness=0.22)\n"
                    : null
            };
            mediaSlots.Add(slot);

            string tier = i == 0 ? "SURFACE" : (i == shots.Count - 1 ? "OUTRO" : "CORE");
            scenes.Add(new GlacierVideoSceneDto
            {
                Id = sceneId,
                DepthTier = tier,
                ChapterTitle = string.IsNullOrWhiteSpace(shot.Title) ? $"Shot {num}" : shot.Title,
                VisualSlotId = slotId,
                BeatLabel = $"SHOT {num}/{shots.Count} • {shot.CameraMove.ToUpperInvariant()}",
                Headline = string.IsNullOrWhiteSpace(shot.Title) ? $"Shot {num}" : shot.Title,
                Subheadline = shot.Prompt.Length > 90 ? shot.Prompt[..87] + "…" : shot.Prompt,
                Style = "Confident narrator",
                Text = shot.Prompt,
                AudioCue = string.IsNullOrWhiteSpace(shot.AudioCue) ? null : shot.AudioCue,
                PadSec = 0.35f
            });
        }

        var episode = new GlacierVideoEpisodeDto
        {
            EpisodeKey = slug,
            Units = new List<GlacierVideoUnitDto>
            {
                new()
                {
                    Mode = "long",
                    SkillId = "glacier-storyboard",
                    AspectRatio = isVertical ? "9:16" : "16:9",
                    EpisodeId = epId,
                    Title = effectiveTitle,
                    EpisodeSlug = slug,
                    ManifestFile = $"{slug}_manifest.json",
                    OutFile = $"{slug}.mp4",
                    Thumbnail = new GlacierVideoThumbnailDto
                    {
                        HeadlineTop = effectiveTitle.Length > 22 ? effectiveTitle[..22].ToUpperInvariant() : effectiveTitle.ToUpperInvariant(),
                        HeroValue = $"{shots.Count} SHOTS"
                    },
                    MediaSlots = mediaSlots,
                    Scenes = scenes
                }
            }
        };

        return JsonSerializer.Serialize(episode, StudioJsonContext.Indented.GlacierVideoEpisodeDto);
    }

    public static string BuildSlug(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "glacier_storyboard";

        string lower = raw.Trim().ToLowerInvariant();
        string slug = SlugRegex.Replace(lower, "_").Trim('_');
        if (slug.Length > 40) slug = slug[..40].Trim('_');
        return string.IsNullOrEmpty(slug) ? "glacier_storyboard" : slug;
    }
}
