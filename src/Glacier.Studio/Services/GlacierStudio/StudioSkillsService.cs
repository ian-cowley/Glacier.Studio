using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Glacier.Studio.Services;

internal sealed class WorkspaceSkillsStatePayload
{
    public int Version { get; set; } = 1;
    public List<string> DisabledSkills { get; set; } = new();
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WorkspaceSkillsStatePayload))]
internal sealed partial class StudioSkillsJsonContext : JsonSerializerContext
{
}

public enum SkillScope
{
    Global = 0,
    Workspace = 1
}

public sealed record StudioSkillDescriptor(
    string Name,
    string Description,
    IReadOnlyList<string> Triggers,
    IReadOnlyList<string> AllowedTools,
    bool UserInvocable,
    bool ReadOnly,
    SkillScope Scope,
    string DirectoryPath,
    string SkillFilePath,
    string BodyMarkdown);

public sealed record SkillMatchResult(
    StudioSkillDescriptor Skill,
    float Score,
    bool ShouldAutoInjectTier2,
    IReadOnlyList<string> MatchedTriggers);

public sealed record SkillDraftResult(
    string SuggestedName,
    string MarkdownContent,
    bool HadRedactedSecrets);

/// <summary>
/// First-class progressive-disclosure loader and /learn drafter for SKILL.md files:
/// - Discovers <c>~/.glacier/skills/*/SKILL.md</c> (Global) and <c>&lt;workspace&gt;/.glacier/skills/*/SKILL.md</c> (Workspace, overriding Global).
/// - Enforces canonical symlink containment, 64 KB file bounds, and strict <c>^[a-z0-9][a-z0-9_-]{0,47}$</c> names.
/// - Progressive disclosure: Tier 1 catalog index -&gt; Tier 2 SKILL.md body -&gt; Tier 3 confined resource reads.
/// </summary>
public sealed partial class StudioSkillsService
{
    public const int MaxSkillFileBytes = 64 * 1024;
    public const int MaxSkillsCount = 64;
    public const int LocalTier1MaxSkills = 6;
    public const int RemoteTier1MaxSkills = 12;
    public const int LocalTier2MaxChars = 1500;
    public const int RemoteTier2MaxChars = 4000;
    public const float AutoInjectThreshold = 0.72f;

    private static readonly HashSet<string> MutatingTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "write_file",
        "edit_file",
        "delete_file",
        "run_command",
        "write_memory"
    };

    internal static bool IsMutatingTool(string? toolName) =>
        !string.IsNullOrWhiteSpace(toolName) && MutatingTools.Contains(toolName.Trim());

    private static readonly Regex SkillNameRegex = ValidSkillNameRegex();

    private readonly object _sync = new();
    private readonly string _userHomeDir;
    private string _workspaceRoot;
    private List<StudioSkillDescriptor> _skills = new();
    private HashSet<string> _disabledSkills = new(StringComparer.OrdinalIgnoreCase);

    public StudioSkillsService(string? workspaceRoot = null, string? userHomeDirectory = null, bool autoLoad = true)
    {
        _userHomeDir = !string.IsNullOrWhiteSpace(userHomeDirectory)
            ? Path.GetFullPath(userHomeDirectory)
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        _workspaceRoot = !string.IsNullOrWhiteSpace(workspaceRoot)
            ? Path.GetFullPath(workspaceRoot)
            : GlacierWorkspaceResolver.ResolveWorkspaceRoot();

        if (autoLoad)
        {
            Reload(_workspaceRoot);
        }
    }

    public string GlobalSkillsRoot => Path.Combine(_userHomeDir, ".glacier", "skills");

    public string WorkspaceSkillsRoot
    {
        get { lock (_sync) return Path.Combine(_workspaceRoot, ".glacier", "skills"); }
    }

    public IReadOnlyList<StudioSkillDescriptor> AllSkills
    {
        get { lock (_sync) return _skills.ToList(); }
    }

    public IReadOnlyList<StudioSkillDescriptor> Skills
    {
        get
        {
            lock (_sync)
            {
                return _skills.Where(s => !_disabledSkills.Contains(s.Name)).ToList();
            }
        }
    }

    public void Reload(string? workspaceRoot = null)
    {
        lock (_sync)
        {
            if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                _workspaceRoot = Path.GetFullPath(workspaceRoot);
            }

            _disabledSkills = LoadDisabledSkillsLocked();

            var merged = new Dictionary<string, StudioSkillDescriptor>(StringComparer.OrdinalIgnoreCase);

            // 1. Global skills first
            LoadSkillsFromRoot(GlobalSkillsRoot, SkillScope.Global, merged);

            // 2. Workspace skills override global on duplicate name
            string wsSkillsRoot = Path.Combine(_workspaceRoot, ".glacier", "skills");
            LoadSkillsFromRoot(wsSkillsRoot, SkillScope.Workspace, merged);

            _skills = merged.Values
                .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxSkillsCount)
                .ToList();
        }
    }

    public bool IsSkillEnabled(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string trimmed = name.Trim();
        lock (_sync)
        {
            return !_disabledSkills.Contains(trimmed);
        }
    }

    public bool SetSkillEnabled(string name, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string clean = name.Trim().ToLowerInvariant();
        if (!IsValidSkillName(clean)) return false;

        lock (_sync)
        {
            bool changed = enabled
                ? _disabledSkills.Remove(clean)
                : _disabledSkills.Add(clean);

            if (!changed)
                return true;

            return SaveDisabledSkillsLocked();
        }
    }

    public StudioSkillDescriptor? FindSkill(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string trimmed = name.Trim();
        lock (_sync)
        {
            return _skills.FirstOrDefault(s =>
                string.Equals(s.Name, trimmed, StringComparison.OrdinalIgnoreCase) &&
                !_disabledSkills.Contains(s.Name));
        }
    }

    public StudioSkillDescriptor? FindSkill(string? name, bool includeDisabled)
    {
        if (!includeDisabled) return FindSkill(name);
        if (string.IsNullOrWhiteSpace(name)) return null;
        string trimmed = name.Trim();
        lock (_sync)
        {
            return _skills.FirstOrDefault(s => string.Equals(s.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        }
    }

    public IReadOnlyList<SkillMatchResult> MatchSkills(
        string prompt,
        Func<string, string, float>? semanticScorer = null,
        int maxResults = 6)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return Array.Empty<SkillMatchResult>();

        IReadOnlyList<StudioSkillDescriptor> snapshot = Skills;
        if (snapshot.Count == 0)
            return Array.Empty<SkillMatchResult>();

        string pLower = prompt.ToLowerInvariant();
        var promptTokens = TokenizeWords(prompt);
        var results = new List<SkillMatchResult>();

        foreach (var skill in snapshot)
        {
            var matchedTriggers = new List<string>();
            bool explicitNameHit = pLower.Contains(skill.Name, StringComparison.OrdinalIgnoreCase);
            if (explicitNameHit)
            {
                matchedTriggers.Add(skill.Name);
            }

            foreach (string trig in skill.Triggers)
            {
                if (!string.IsNullOrWhiteSpace(trig) &&
                    pLower.Contains(trig, StringComparison.OrdinalIgnoreCase))
                {
                    matchedTriggers.Add(trig);
                }
            }

            float overlapScore = ComputeSkillOverlapScore(promptTokens, skill, matchedTriggers.Count, explicitNameHit);
            float semantic = semanticScorer != null
                ? Math.Clamp(semanticScorer(prompt, $"{skill.Name}: {skill.Description}"), 0f, 1f)
                : overlapScore;

            float combined = semanticScorer != null
                ? (overlapScore * 0.60f) + (semantic * 0.40f)
                : overlapScore;

            bool autoInject = combined >= AutoInjectThreshold && matchedTriggers.Count > 0;
            if (combined > 0.08f || matchedTriggers.Count > 0)
            {
                results.Add(new SkillMatchResult(skill, MathF.Round(combined, 4), autoInject, matchedTriggers));
            }
        }

        return results
            .OrderByDescending(r => r.ShouldAutoInjectTier2)
            .ThenByDescending(r => r.Score)
            .ThenBy(r => r.Skill.Name, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(1, maxResults))
            .ToList();
    }

    public string BuildTier1CatalogPrompt(
        bool isLocalModel,
        IReadOnlyList<SkillMatchResult>? prioritizedMatches = null)
    {
        IReadOnlyList<StudioSkillDescriptor> all = Skills;
        if (all.Count == 0)
            return string.Empty;

        int maxSkills = isLocalModel ? LocalTier1MaxSkills : RemoteTier1MaxSkills;
        var ordered = new List<StudioSkillDescriptor>(maxSkills);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (prioritizedMatches != null)
        {
            foreach (var match in prioritizedMatches)
            {
                if (ordered.Count >= maxSkills) break;
                if (seen.Add(match.Skill.Name))
                {
                    ordered.Add(match.Skill);
                }
            }
        }

        foreach (var s in all)
        {
            if (ordered.Count >= maxSkills) break;
            if (seen.Add(s.Name))
            {
                ordered.Add(s);
            }
        }

        var sb = new StringBuilder(512);
        sb.AppendLine("### 🧩 Available Skills (Progressive Disclosure — call `load_skill` before applying)");
        foreach (var s in ordered)
        {
            string desc = string.IsNullOrWhiteSpace(s.Description) ? "Reusable workflow skill" : s.Description.Trim();
            if (desc.Length > 90) desc = desc[..87] + "...";
            sb.AppendLine($"- `/skill:{s.Name}` ({s.Scope}): {desc}");
        }
        return sb.ToString().TrimEnd();
    }

    public bool TryLoadTier2Body(string skillName, bool isLocalModel, out string formattedBody, out string error)
    {
        formattedBody = string.Empty;
        error = string.Empty;

        var skill = FindSkill(skillName);
        if (skill == null)
        {
            error = $"Error: Skill '{skillName}' not found.";
            return false;
        }

        int cap = isLocalModel ? LocalTier2MaxChars : RemoteTier2MaxChars;
        string body = skill.BodyMarkdown.Trim();
        if (body.Length > cap)
        {
            body = body[..Math.Max(0, cap - 40)].TrimEnd() + "\n\n... [SKILL.md truncated to fit budget]";
        }

        var sb = new StringBuilder(body.Length + 160);
        sb.AppendLine($"### 🧩 Active Skill: `{skill.Name}` ({skill.Scope})");
        if (skill.AllowedTools.Count > 0)
        {
            sb.AppendLine($"- **Scoped Tools**: {string.Join(", ", skill.AllowedTools)}");
        }
        if (skill.ReadOnly)
        {
            sb.AppendLine("- **Mode**: Read-only advisory skill");
        }
        sb.AppendLine();
        sb.Append(body);

        formattedBody = sb.ToString().Trim();
        return true;
    }

    public bool TryReadSkillResource(
        string skillName,
        string relativePath,
        out string content,
        out string error,
        int maxChars = 4000)
    {
        content = string.Empty;
        var skill = FindSkill(skillName);
        if (skill == null)
        {
            error = $"Error: Skill '{skillName}' not found.";
            return false;
        }

        if (GlacierAgentEngine.ContainsSensitiveSecretTarget(relativePath, out string secretReason))
        {
            error = $"Error: {secretReason}";
            return false;
        }

        if (!GlacierAgentEngine.TryResolveWorkspacePath(relativePath, skill.DirectoryPath, allowEmptyAsRoot: false, out string safePath, out error))
        {
            return false;
        }

        if (GlacierAgentEngine.ContainsSensitiveSecretTarget(safePath, out secretReason))
        {
            error = $"Error: {secretReason}";
            return false;
        }

        if (!File.Exists(safePath))
        {
            error = $"Error: Resource '{relativePath}' does not exist in skill '{skill.Name}'.";
            return false;
        }

        var info = new FileInfo(safePath);
        if (info.Length > MaxSkillFileBytes)
        {
            error = $"Error: Resource '{relativePath}' exceeds {MaxSkillFileBytes / 1024} KB cap.";
            return false;
        }

        string text = File.ReadAllText(safePath, Encoding.UTF8);
        string sanitized = StudioMemoryService.RedactSecrets(text, out _);
        content = sanitized.Length > maxChars ? sanitized[..maxChars] + "\n...(truncated)" : sanitized;
        error = string.Empty;
        return true;
    }

    public bool TryReadRawSkillFile(string name, out string rawMarkdown, out string error)
    {
        rawMarkdown = string.Empty;
        error = string.Empty;

        var skill = FindSkill(name, includeDisabled: true);
        if (skill == null)
        {
            error = $"Error: Skill '{name}' not found.";
            return false;
        }

        try
        {
            string expectedBase = skill.Scope == SkillScope.Global ? GlobalSkillsRoot : WorkspaceSkillsRoot;
            string canonicalBase = Path.TrimEndingDirectorySeparator(GlacierAgentEngine.ResolveCanonicalPath(expectedBase));
            string canonicalFile = Path.TrimEndingDirectorySeparator(GlacierAgentEngine.ResolveCanonicalPath(skill.SkillFilePath));
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!canonicalFile.StartsWith(canonicalBase + Path.DirectorySeparatorChar, cmp))
            {
                error = $"Error: Skill file '{skill.SkillFilePath}' escapes skills root '{canonicalBase}'.";
                return false;
            }

            if (!File.Exists(canonicalFile))
            {
                error = $"Error: SKILL.md for '{skill.Name}' no longer exists on disk.";
                return false;
            }

            var info = new FileInfo(canonicalFile);
            if (info.Length > MaxSkillFileBytes)
            {
                error = $"Error: SKILL.md for '{skill.Name}' exceeds {MaxSkillFileBytes / 1024} KB limit.";
                return false;
            }

            rawMarkdown = File.ReadAllText(canonicalFile, Encoding.UTF8);
            return true;
        }
        catch (Exception ex)
        {
            error = $"Error reading skill '{name}': {ex.Message}";
            return false;
        }
    }

    public bool TryImportSkillContent(
        string rawMarkdown,
        SkillScope scope,
        out string savedPath,
        out bool secretsRedacted,
        out string error)
    {
        savedPath = string.Empty;
        secretsRedacted = false;

        string sanitized = StudioMemoryService.RedactSecrets(rawMarkdown ?? string.Empty, out secretsRedacted);
        if (!ValidateSkillDraft(sanitized, out string? parsedName, out error) || string.IsNullOrWhiteSpace(parsedName))
            return false;

        bool ok = TrySaveSkillDraft(parsedName, sanitized, scope, out savedPath, out bool saveRedacted, out error);
        secretsRedacted |= saveRedacted;
        return ok;
    }

    public bool TryDeleteWorkspaceSkill(string name, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            error = "Skill name is required.";
            return false;
        }

        string cleanName = name.Trim().ToLowerInvariant();
        if (!IsValidSkillName(cleanName))
        {
            error = $"Invalid skill name '{name}'.";
            return false;
        }

        var descriptor = FindSkill(cleanName, includeDisabled: true);
        if (descriptor == null)
        {
            error = $"Skill '{name}' not found.";
            return false;
        }
        if (descriptor.Scope != SkillScope.Workspace)
        {
            error = $"Cannot delete global skill '{descriptor.Name}' from workspace scope.";
            return false;
        }

        try
        {
            string wsRoot = WorkspaceRoot;
            string canonicalWsBase = Path.TrimEndingDirectorySeparator(GlacierAgentEngine.ResolveCanonicalPath(wsRoot));
            string canonicalSkillsRoot = Path.TrimEndingDirectorySeparator(GlacierAgentEngine.ResolveCanonicalPath(WorkspaceSkillsRoot));
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!canonicalSkillsRoot.StartsWith(canonicalWsBase + Path.DirectorySeparatorChar, cmp))
            {
                error = $"Error: Workspace skills root escapes '{wsRoot}'.";
                return false;
            }

            string candidateDir = Path.Combine(canonicalSkillsRoot, cleanName);
            string canonicalDir = Path.TrimEndingDirectorySeparator(GlacierAgentEngine.ResolveCanonicalPath(candidateDir));
            if (!canonicalDir.StartsWith(canonicalSkillsRoot + Path.DirectorySeparatorChar, cmp))
            {
                error = $"Error: Skill directory '{candidateDir}' escapes workspace skills root.";
                return false;
            }

            string skillFile = Path.Combine(canonicalDir, "SKILL.md");
            string canonicalFile = Path.TrimEndingDirectorySeparator(GlacierAgentEngine.ResolveCanonicalPath(skillFile));
            if (!canonicalFile.StartsWith(canonicalDir + Path.DirectorySeparatorChar, cmp))
            {
                error = $"Error: Skill file '{skillFile}' escapes skill directory.";
                return false;
            }

            if (File.Exists(canonicalFile))
            {
                File.Delete(canonicalFile);
            }
            if (Directory.Exists(canonicalDir) && !Directory.EnumerateFileSystemEntries(canonicalDir).Any())
            {
                Directory.Delete(canonicalDir, recursive: false);
            }

            lock (_sync)
            {
                if (_disabledSkills.Remove(cleanName))
                {
                    SaveDisabledSkillsLocked();
                }
            }

            Reload();
            return true;
        }
        catch (Exception ex)
        {
            error = $"Failed deleting workspace skill '{cleanName}': {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Narrows <paramref name="routerAllowedTools"/> using <paramref name="activeSkill"/> constraints.
    /// A skill can strictly narrow tools, never escalate past router read-only policies.
    /// </summary>
    public static IReadOnlyList<string> NarrowAllowedTools(
        IReadOnlyList<string> routerAllowedTools,
        StudioSkillDescriptor? activeSkill,
        bool promptExplicitlyRequestsMutation)
    {
        IEnumerable<string> seq = routerAllowedTools
            .Where(static t => !string.IsNullOrWhiteSpace(t))
            .Select(static t => t.Trim());

        if (activeSkill == null)
            return seq.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (activeSkill.AllowedTools.Count > 0)
        {
            var skillSet = new HashSet<string>(
                activeSkill.AllowedTools
                    .Where(static t => !string.IsNullOrWhiteSpace(t))
                    .Select(static t => t.Trim()),
                StringComparer.OrdinalIgnoreCase);
            seq = seq.Where(t =>
                skillSet.Contains(t) ||
                string.Equals(t, "load_skill", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t, "read_skill_resource", StringComparison.OrdinalIgnoreCase));
        }

        if (activeSkill.ReadOnly && !promptExplicitlyRequestsMutation)
        {
            seq = seq.Where(t => !MutatingTools.Contains(t));
        }

        return seq.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static SkillDraftResult BuildLearnSkillDraft(StudioSession session, string? requestedTopicOrName = null)
    {
        string rawTopic = string.IsNullOrWhiteSpace(requestedTopicOrName) ? session.Title : requestedTopicOrName.Trim();
        string slug = NormalizeSlug(rawTopic);
        if (string.IsNullOrEmpty(slug)) slug = $"learned-workflow-{session.Id.ToLowerInvariant()}";

        var toolsUsed = session.Messages
            .SelectMany(m => m.ToolCalls)
            .Select(tc => tc.ToolName)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();

        var recentUserRequests = session.Messages
            .Where(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(m.Content) &&
                        !m.Content.TrimStart().StartsWith('/'))
            .Select(m => m.Content.Trim())
            .TakeLast(3)
            .ToList();

        var facts = session.WorkingMemory.EstablishedFacts.TakeLast(6).ToList();
        var files = session.WorkingMemory.InspectedFiles.Keys.Take(6).ToList();

        string descRaw = recentUserRequests.Count > 0
            ? $"Reusable workflow for {TruncateSingleLine(recentUserRequests[^1], 110)}"
            : $"Reusable engineering workflow distilled from session '{TruncateSingleLine(session.Title, 80)}'";

        var triggerSet = new List<string> { slug.Replace('-', ' ') };
        foreach (string f in files.Take(2))
        {
            string fileName = Path.GetFileName(f);
            if (!string.IsNullOrWhiteSpace(fileName)) triggerSet.Add(fileName);
        }

        var sb = new StringBuilder(1024);
        sb.AppendLine("---");
        sb.AppendLine($"name: {slug}");
        sb.AppendLine($"description: {EscapeYamlScalar(descRaw)}");
        sb.AppendLine($"triggers: [{string.Join(", ", triggerSet.Distinct(StringComparer.OrdinalIgnoreCase))}]");
        if (toolsUsed.Count > 0)
        {
            sb.AppendLine($"allowed-tools: [{string.Join(", ", toolsUsed)}]");
        }
        sb.AppendLine("user-invocable: true");
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine($"# {slug}");
        sb.AppendLine();
        sb.AppendLine("## When to Use");
        if (recentUserRequests.Count > 0)
        {
            foreach (string req in recentUserRequests)
            {
                sb.AppendLine($"- {TruncateSingleLine(req, 180)}");
            }
        }
        else
        {
            sb.AppendLine($"- When executing tasks related to `{slug}`.");
        }
        sb.AppendLine();
        sb.AppendLine("## Procedure");
        if (files.Count > 0)
        {
            sb.AppendLine($"1. Inspect target files first: {string.Join(", ", files.Select(f => $"`{f}`"))}.");
        }
        else
        {
            sb.AppendLine("1. Locate the target files with `search_workspace` or `list_directory` before editing.");
        }
        sb.AppendLine("2. Apply minimal, verified updates consistent with established workspace conventions.");
        if (facts.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Guardrails & Established Facts");
            foreach (string fact in facts)
            {
                sb.AppendLine($"- {TruncateSingleLine(fact, 200)}");
            }
        }
        sb.AppendLine();
        sb.AppendLine("## Verification");
        sb.AppendLine("- Run targeted unit/integration tests and verify clean build output before finalizing.");

        string redacted = StudioMemoryService.RedactSecrets(sb.ToString(), out bool hadSecrets);
        return new SkillDraftResult(slug, redacted, hadSecrets);
    }

    public static bool ValidateSkillDraft(string markdownContent, out string? parsedName, out string error)
    {
        parsedName = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(markdownContent))
        {
            error = "Skill draft cannot be empty.";
            return false;
        }

        if (Encoding.UTF8.GetByteCount(markdownContent) > MaxSkillFileBytes)
        {
            error = $"Skill draft exceeds {MaxSkillFileBytes / 1024} KB limit.";
            return false;
        }

        if (!TryParseFrontmatter(markdownContent, out var meta, out _))
        {
            error = "SKILL.md draft must begin with valid YAML frontmatter (`--- ... ---`).";
            return false;
        }

        if (!meta.TryGetValue("name", out string? nameVal) || string.IsNullOrWhiteSpace(nameVal))
        {
            error = "Frontmatter requires a `name` field.";
            return false;
        }

        string cleanName = nameVal.Trim();
        if (!IsValidSkillName(cleanName))
        {
            error = $"Invalid skill name '{cleanName}'. Must match ^[a-z0-9][a-z0-9_-]{{0,47}}$.";
            return false;
        }

        parsedName = cleanName;
        return true;
    }

    public bool TrySaveSkillDraft(
        string skillName,
        string markdownContent,
        SkillScope scope,
        out string savedPath,
        out bool secretsRedacted,
        out string error)
    {
        savedPath = string.Empty;
        secretsRedacted = false;

        string cleanName = skillName.Trim().ToLowerInvariant();
        if (!IsValidSkillName(cleanName))
        {
            error = $"Invalid skill name '{skillName}'. Must match ^[a-z0-9][a-z0-9_-]{{0,47}}$.";
            return false;
        }

        string sanitized = StudioMemoryService.RedactSecrets(markdownContent, out secretsRedacted);
        if (!ValidateSkillDraft(sanitized, out _, out error))
            return false;

        string baseRoot = scope == SkillScope.Global ? _userHomeDir : WorkspaceRoot;
        string canonicalBase = Path.TrimEndingDirectorySeparator(GlacierAgentEngine.ResolveCanonicalPath(baseRoot));
        string root = scope == SkillScope.Global ? GlobalSkillsRoot : WorkspaceSkillsRoot;
        string canonicalRoot = Path.TrimEndingDirectorySeparator(GlacierAgentEngine.ResolveCanonicalPath(root));
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!canonicalRoot.StartsWith(canonicalBase + Path.DirectorySeparatorChar, cmp))
        {
            error = $"Error: Skills root '{root}' escapes '{baseRoot}'.";
            return false;
        }

        string candidateDir = Path.Combine(canonicalRoot, cleanName);
        string candidateFile = Path.Combine(candidateDir, "SKILL.md");

        string canonicalFile = Path.TrimEndingDirectorySeparator(GlacierAgentEngine.ResolveCanonicalPath(candidateFile));
        if (!canonicalFile.StartsWith(canonicalRoot + Path.DirectorySeparatorChar, cmp))
        {
            error = $"Error: Target skill path '{candidateFile}' escapes skills root '{canonicalRoot}'.";
            return false;
        }

        StudioMemoryService.AtomicWriteAllText(canonicalFile, sanitized);
        savedPath = canonicalFile;
        Reload();
        error = string.Empty;
        return true;
    }

    public static bool IsValidSkillName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && SkillNameRegex.IsMatch(name.Trim());

    private string WorkspaceRoot
    {
        get { lock (_sync) return _workspaceRoot; }
    }

    private HashSet<string> LoadDisabledSkillsLocked()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!GlacierAgentEngine.TryResolveWorkspacePath(".glacier/studio/skills-state.json", _workspaceRoot, allowEmptyAsRoot: false, out string statePath, out _))
                return result;

            if (!File.Exists(statePath))
                return result;

            string json = File.ReadAllText(statePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
                return result;

            var payload = JsonSerializer.Deserialize(json, StudioSkillsJsonContext.Default.WorkspaceSkillsStatePayload);
            if (payload?.DisabledSkills != null)
            {
                foreach (string name in payload.DisabledSkills)
                {
                    if (!string.IsNullOrWhiteSpace(name) && IsValidSkillName(name))
                    {
                        result.Add(name.Trim().ToLowerInvariant());
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[StudioSkillsService] Failed loading skills-state.json: {ex.Message}");
        }
        return result;
    }

    private bool SaveDisabledSkillsLocked()
    {
        try
        {
            if (!GlacierAgentEngine.TryResolveWorkspacePath(".glacier/studio/skills-state.json", _workspaceRoot, allowEmptyAsRoot: false, out string statePath, out string err))
            {
                Trace.TraceWarning($"[StudioSkillsService] {err}");
                return false;
            }

            var payload = new WorkspaceSkillsStatePayload
            {
                Version = 1,
                DisabledSkills = _disabledSkills.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase).ToList()
            };
            string json = JsonSerializer.Serialize(payload, StudioSkillsJsonContext.Default.WorkspaceSkillsStatePayload);
            StudioMemoryService.AtomicWriteAllText(statePath, json);
            return true;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[StudioSkillsService] Failed saving skills-state.json: {ex.Message}");
            return false;
        }
    }

    private static void LoadSkillsFromRoot(
        string skillsRoot,
        SkillScope scope,
        Dictionary<string, StudioSkillDescriptor> dest)
    {
        if (!Directory.Exists(skillsRoot))
            return;

        string canonicalRoot;
        try
        {
            canonicalRoot = Path.TrimEndingDirectorySeparator(GlacierAgentEngine.ResolveCanonicalPath(skillsRoot));
        }
        catch
        {
            return;
        }

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string rootPrefix = canonicalRoot + Path.DirectorySeparatorChar;

        foreach (string subDir in Directory.GetDirectories(canonicalRoot))
        {
            if (dest.Count >= MaxSkillsCount && scope == SkillScope.Global)
                break;

            try
            {
                string canonicalDir = Path.TrimEndingDirectorySeparator(GlacierAgentEngine.ResolveCanonicalPath(subDir));
                if (!canonicalDir.StartsWith(rootPrefix, cmp))
                    continue;

                string rawSkillFile = Path.Combine(canonicalDir, "SKILL.md");
                if (!File.Exists(rawSkillFile))
                    continue;

                string canonicalSkillFile = Path.TrimEndingDirectorySeparator(GlacierAgentEngine.ResolveCanonicalPath(rawSkillFile));
                if (!canonicalSkillFile.StartsWith(canonicalDir + Path.DirectorySeparatorChar, cmp))
                    continue;

                var info = new FileInfo(canonicalSkillFile);
                if (info.Length > MaxSkillFileBytes)
                    continue;

                string rawText = File.ReadAllText(canonicalSkillFile, Encoding.UTF8);
                if (!TryParseSkillFile(rawText, Path.GetFileName(canonicalDir), scope, canonicalDir, canonicalSkillFile, out var descriptor))
                    continue;

                dest[descriptor!.Name] = descriptor;
            }
            catch
            {
                // Skip unreadable/escaped skill directories cleanly
            }
        }
    }

    internal static bool TryParseSkillFile(
        string rawText,
        string fallbackDirName,
        SkillScope scope,
        string dirPath,
        string filePath,
        out StudioSkillDescriptor? descriptor)
    {
        descriptor = null;
        if (string.IsNullOrWhiteSpace(rawText))
            return false;

        TryParseFrontmatter(rawText, out var meta, out string body);

        string name = meta.TryGetValue("name", out string? rawName) && !string.IsNullOrWhiteSpace(rawName)
            ? rawName.Trim().ToLowerInvariant()
            : fallbackDirName.Trim().ToLowerInvariant();

        if (!IsValidSkillName(name))
            return false;

        string description = meta.TryGetValue("description", out string? rawDesc) ? rawDesc.Trim() : string.Empty;
        if (string.IsNullOrWhiteSpace(description))
        {
            description = ExtractFirstNonHeadingLine(body);
        }

        var triggers = ParseListField(meta, "triggers", "tags");
        var allowedTools = ParseListField(meta, "allowed-tools");
        bool userInvocable = !meta.TryGetValue("user-invocable", out string? invStr) ||
                             !string.Equals(invStr.Trim(), "false", StringComparison.OrdinalIgnoreCase);
        bool readOnly = meta.TryGetValue("read-only", out string? roStr) &&
                        string.Equals(roStr.Trim(), "true", StringComparison.OrdinalIgnoreCase);

        descriptor = new StudioSkillDescriptor(
            Name: name,
            Description: description,
            Triggers: triggers,
            AllowedTools: allowedTools,
            UserInvocable: userInvocable,
            ReadOnly: readOnly,
            Scope: scope,
            DirectoryPath: dirPath,
            SkillFilePath: filePath,
            BodyMarkdown: body.Trim());
        return true;
    }

    internal static bool TryParseFrontmatter(
        string rawText,
        out Dictionary<string, string> metadata,
        out string body)
    {
        var parsedMetadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        metadata = parsedMetadata;
        body = rawText;

        string normalized = rawText.Replace("\r\n", "\n");
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
            return false;

        int endIdx = normalized.IndexOf("\n---", 4, StringComparison.Ordinal);
        if (endIdx < 0)
            return false;

        string headerBlock = normalized[4..endIdx];
        int bodyStart = endIdx + 4;
        if (bodyStart < normalized.Length && normalized[bodyStart] == '\n') bodyStart++;
        body = normalized[bodyStart..];

        string? currentListKey = null;
        var currentListItems = new List<string>();

        void FlushList()
        {
            if (currentListKey != null && currentListItems.Count > 0)
            {
                parsedMetadata[currentListKey] = string.Join(", ", currentListItems);
            }
            currentListKey = null;
            currentListItems.Clear();
        }

        foreach (string line in headerBlock.Split('\n'))
        {
            string trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
                continue;

            if (currentListKey != null && trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                string item = UnquoteYamlScalar(trimmed[2..].Trim());
                if (!string.IsNullOrEmpty(item)) currentListItems.Add(item);
                continue;
            }

            FlushList();

            int colonIdx = trimmed.IndexOf(':');
            if (colonIdx <= 0) continue;

            string key = trimmed[..colonIdx].Trim();
            string val = trimmed[(colonIdx + 1)..].Trim();
            if (string.IsNullOrEmpty(val))
            {
                currentListKey = key;
                continue;
            }

            if (val.StartsWith('[') && val.EndsWith(']'))
            {
                string inner = val[1..^1];
                var items = inner.Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => UnquoteYamlScalar(x.Trim()))
                    .Where(x => !string.IsNullOrEmpty(x));
                parsedMetadata[key] = string.Join(", ", items);
            }
            else
            {
                parsedMetadata[key] = UnquoteYamlScalar(val);
            }
        }

        FlushList();
        return true;
    }

    private static IReadOnlyList<string> ParseListField(Dictionary<string, string> meta, params string[] keys)
    {
        var list = new List<string>();
        foreach (string key in keys)
        {
            if (!meta.TryGetValue(key, out string? raw) || string.IsNullOrWhiteSpace(raw))
                continue;

            foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                string clean = part.Trim();
                if (!string.IsNullOrEmpty(clean) && !list.Contains(clean, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(clean);
                }
            }
        }
        return list;
    }

    private static string UnquoteYamlScalar(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1].Trim();
        }
        return value;
    }

    private static string EscapeYamlScalar(string value)
    {
        string singleLine = value.Replace("\r", " ").Replace("\n", " ").Trim();
        return $"\"{singleLine.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
    }

    private static string ExtractFirstNonHeadingLine(string body)
    {
        foreach (string line in body.Split('\n'))
        {
            string t = line.Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith('#') || t.StartsWith("```"))
                continue;
            return t.Length > 140 ? t[..137] + "..." : t;
        }
        return "Custom workspace skill";
    }

    private static float ComputeSkillOverlapScore(
        List<string> promptTokens,
        StudioSkillDescriptor skill,
        int matchedTriggerCount,
        bool explicitNameHit)
    {
        if (explicitNameHit) return 0.92f;
        if (matchedTriggerCount >= 2) return 0.88f;

        var skillTokens = TokenizeWords($"{skill.Name} {skill.Description} {string.Join(' ', skill.Triggers)}");
        if (promptTokens.Count == 0 || skillTokens.Count == 0)
            return matchedTriggerCount > 0 ? 0.65f : 0f;

        int hits = 0;
        foreach (string pt in promptTokens)
        {
            if (skillTokens.Any(st => st.Equals(pt, StringComparison.OrdinalIgnoreCase) ||
                                      (pt.Length >= 4 && st.StartsWith(pt, StringComparison.OrdinalIgnoreCase))))
            {
                hits++;
            }
        }

        float ratio = Math.Clamp((float)hits / Math.Max(2, Math.Min(promptTokens.Count, 5)), 0f, 1f);
        if (matchedTriggerCount == 1)
        {
            ratio = Math.Max(ratio, 0.72f);
        }
        return ratio;
    }

    private static List<string> TokenizeWords(string text)
    {
        var tokens = new List<string>();
        foreach (Match m in WordTokenRegex().Matches(text.ToLowerInvariant()))
        {
            string w = m.Value;
            if (w.Length >= 3 && w is not ("the" or "and" or "for" or "with" or "from" or "this" or "that"))
            {
                tokens.Add(w);
            }
        }
        return tokens;
    }

    private static string NormalizeSlug(string text)
    {
        string lower = text.Trim().ToLowerInvariant();
        string dashed = SlugReplaceRegex().Replace(lower, "-").Trim('-', '_');
        if (dashed.Length > 48) dashed = dashed[..48].TrimEnd('-', '_');
        return dashed;
    }

    private static string TruncateSingleLine(string text, int maxChars)
    {
        string clean = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return clean.Length <= maxChars ? clean : clean[..(maxChars - 3)] + "...";
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,47}$")]
    private static partial Regex ValidSkillNameRegex();

    [GeneratedRegex(@"[a-z0-9]{2,}")]
    private static partial Regex WordTokenRegex();

    [GeneratedRegex(@"[^a-z0-9_-]+")]
    private static partial Regex SlugReplaceRegex();
}
