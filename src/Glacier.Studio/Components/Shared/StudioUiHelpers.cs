using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Glacier.Studio.Services;

namespace Glacier.Studio.Components.Shared;

public sealed record SlashOption(
    string Command,
    string Description,
    string IconType,
    string Category
);

public sealed record DisplayTurn(string Role, List<ChatMessage> Messages);

public static class StudioUiHelpers
{
    private static readonly Regex SpecialTokenRegex = new(@"<｜[^>]+｜>", RegexOptions.Compiled);

    public static (string CleanContent, string ThoughtContent) ExtractThinking(ChatMessage msg, AgentExecutionStatus status)
    {
        string thought = msg.ThinkingContent ?? "";
        string content = msg.Content ?? "";

        content = SpecialTokenRegex.Replace(content, "").Trim();

        if (content.Contains("<think>", StringComparison.OrdinalIgnoreCase))
        {
            int start = content.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
            int end = content.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);

            if (end > start)
            {
                string tagThought = content.Substring(start + 7, end - (start + 7)).Trim();
                if (string.IsNullOrEmpty(thought))
                {
                    thought = tagThought;
                }
                content = (content.Substring(0, start) + content.Substring(end + 8)).Trim();
            }
            else if (status == AgentExecutionStatus.Thinking)
            {
                string partialThought = content.Substring(start + 7).Trim();
                if (string.IsNullOrEmpty(thought))
                {
                    thought = partialThought;
                }
                content = content.Substring(0, start).Trim();
            }
        }
        else if (content.Contains("</think>", StringComparison.OrdinalIgnoreCase))
        {
            int end = content.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
            string tagThought = content.Substring(0, end).Trim();
            if (string.IsNullOrEmpty(thought))
            {
                thought = tagThought;
            }
            content = content.Substring(end + 8).Trim();
        }

        return (content, thought);
    }

    public static List<DisplayTurn> GetGroupedDisplayTurns(IReadOnlyList<ChatMessage> messages, GlacierStudioState state)
    {
        var turns = new List<DisplayTurn>();
        List<ChatMessage>? currentAssistantGroup = null;

        for (int i = 0; i < messages.Count; i++)
        {
            var msg = messages[i];
            if (msg.Role == "tool") continue;

            if (msg.Role == "user")
            {
                if (msg.Content != null && (
                    msg.Content.StartsWith("[CLAVIER STEP SUPERVISOR]", StringComparison.Ordinal) ||
                    string.Equals(msg.Content, "Proceed autonomously with your execution plan now.", StringComparison.Ordinal)))
                {
                    continue;
                }

                currentAssistantGroup = null;
                turns.Add(new DisplayTurn("user", new List<ChatMessage> { msg }));
            }
            else if (msg.Role == "assistant")
            {
                var (cleanContent, thoughtContent) = ExtractThinking(msg, state.ExecutionStatus);
                bool hasAnyCardContent = !string.IsNullOrWhiteSpace(cleanContent)
                    || !string.IsNullOrWhiteSpace(thoughtContent)
                    || !string.IsNullOrWhiteSpace(msg.ExecutionPlan)
                    || msg.ToolCalls.Count > 0;

                bool isLastMessage = i == messages.Count - 1;
                if (!hasAnyCardContent && (!state.IsExecutingTurn || !isLastMessage))
                {
                    continue;
                }

                if (currentAssistantGroup == null)
                {
                    currentAssistantGroup = new List<ChatMessage>();
                    turns.Add(new DisplayTurn("assistant", currentAssistantGroup));
                }

                currentAssistantGroup.Add(msg);
            }
        }

        if (state.IsExecutingTurn && (turns.Count == 0 || turns[^1].Role != "assistant"))
        {
            turns.Add(new DisplayTurn("assistant", new List<ChatMessage> { new ChatMessage { Role = "assistant" } }));
        }

        return turns;
    }

    public static string BuildUnifiedTurnMarkdown(List<ChatMessage> turnMessages, AgentExecutionStatus status)
    {
        var sb = new StringBuilder();

        foreach (var msg in turnMessages)
        {
            var (cleanContent, thoughtContent) = ExtractThinking(msg, status);

            if (!string.IsNullOrWhiteSpace(msg.ExecutionPlan))
            {
                sb.AppendLine(msg.ExecutionPlan.Trim());
                sb.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(thoughtContent))
            {
                sb.AppendLine("<think>");
                sb.AppendLine(thoughtContent.Trim());
                sb.AppendLine("</think>");
                sb.AppendLine();
            }

            foreach (var tc in msg.ToolCalls)
            {
                sb.AppendLine($"### Tool: `{tc.ToolName}` ({(tc.IsSuccess ? "Success" : "Failed")}, {tc.Duration.TotalMilliseconds:F0} ms)");
                sb.AppendLine("```json");
                sb.AppendLine(tc.ArgumentsJson);
                sb.AppendLine("```");
                if (!string.IsNullOrWhiteSpace(tc.ResultOutput))
                {
                    sb.AppendLine("```text");
                    sb.AppendLine(tc.ResultOutput.Trim());
                    sb.AppendLine("```");
                }
                sb.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(cleanContent))
            {
                sb.AppendLine(cleanContent.Trim());
                sb.AppendLine();
            }
        }

        return sb.ToString().Trim();
    }

    public static string GetHealthDotClass(RuntimeHealthState state) => state switch
    {
        RuntimeHealthState.Online => "online",
        RuntimeHealthState.Starting => "starting",
        RuntimeHealthState.MissingProject => "missing",
        _ => "offline"
    };

    public static string GetActiveProviderDotClass(GlacierStudioState state, GlacierRuntimeLauncherService launcher) => state.Provider switch
    {
        ModelServerProvider.LocalGlacierInference => GetHealthDotClass(launcher.InferenceState),
        ModelServerProvider.LocalGlacierDistributed => GetHealthDotClass(launcher.DistributedState),
        ModelServerProvider.LocalNpuSidecar => GetHealthDotClass(launcher.NpuSidecarState),
        _ => "online"
    };

    public static string GetSlashIconSvg(string iconType) => iconType switch
    {
        "team" => @"<svg viewBox=""0 0 24 24""><path d=""M17 21v-2a4 4 0 0 0-4-4H5a4 4 0 0 0-4 4v2""/><circle cx=""9"" cy=""7"" r=""4""/><path d=""M23 21v-2a4 4 0 0 0-3-3.87""/><path d=""M16 3.13a4 4 0 0 1 0 7.75""/></svg>",
        "goal" => @"<svg viewBox=""0 0 24 24""><circle cx=""12"" cy=""12"" r=""10""/><circle cx=""12"" cy=""12"" r=""6""/><circle cx=""12"" cy=""12"" r=""2""/></svg>",
        "plan" => @"<svg viewBox=""0 0 24 24""><path d=""M16 4h2a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2h2""/><rect x=""8"" y=""2"" width=""8"" height=""4"" rx=""1"" ry=""1""/><path d=""M9 14h6""/><path d=""M9 18h6""/><path d=""M9 10h6""/></svg>",
        "compact" => @"<svg viewBox=""0 0 24 24""><polyline points=""4 14 10 14 10 20""/><polyline points=""20 10 14 10 14 4""/><line x1=""14"" y1=""10"" x2=""21"" y2=""3""/><line x1=""3"" y1=""21"" x2=""10"" y2=""14""/></svg>",
        "btw" => @"<svg viewBox=""0 0 24 24""><path d=""M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z""/></svg>",
        "terminal" => @"<svg viewBox=""0 0 24 24""><polyline points=""4 17 10 11 4 5""/><line x1=""12"" y1=""19"" x2=""20"" y2=""19""/></svg>",
        "inspect" => @"<svg viewBox=""0 0 24 24""><path d=""M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z""/><polyline points=""14 2 14 8 20 8""/><line x1=""16"" y1=""13"" x2=""8"" y2=""13""/><line x1=""16"" y1=""17"" x2=""8"" y2=""17""/></svg>",
        "graph" => @"<svg viewBox=""0 0 24 24""><circle cx=""6"" cy=""6"" r=""3""/><circle cx=""18"" cy=""18"" r=""3""/><circle cx=""6"" cy=""18"" r=""3""/><line x1=""8.5"" y1=""7.5"" x2=""15.5"" y2=""16.5""/><line x1=""6"" y1=""9"" x2=""6"" y2=""15""/></svg>",
        "browser" => @"<svg viewBox=""0 0 24 24""><circle cx=""12"" cy=""12"" r=""10""/><line x1=""2"" y1=""12"" x2=""22"" y2=""12""/><path d=""M12 2a15.3 15.3 0 0 1 4 10 15.3 15.3 0 0 1-4 10 15.3 15.3 0 0 1-4-10 15.3 15.3 0 0 1 4-10z""/></svg>",
        "schedule" => @"<svg viewBox=""0 0 24 24""><circle cx=""12"" cy=""12"" r=""10""/><polyline points=""12 6 12 12 16 14""/></svg>",
        "settings" => @"<svg viewBox=""0 0 24 24""><circle cx=""12"" cy=""12"" r=""3""/><path d=""M19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 0 1 0 2.83 2 2 0 0 1-2.83 0l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 0 1-2 2 2 2 0 0 1-2-2v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 0 1-2.83 0 2 2 0 0 1 0-2.83l.06-.06a1.65 1.65 0 0 0 .33-1.82 1.65 1.65 0 0 0-1.51-1H3a2 2 0 0 1-2-2 2 2 0 0 1 2-2h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 0 1 0-2.83 2 2 0 0 1 2.83 0l.06.06a1.65 1.65 0 0 0 1.82.33H9a1.65 1.65 0 0 0 1-1.51V3a2 2 0 0 1 2-2 2 2 0 0 1 2 2v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 0 1 2.83 0 2 2 0 0 1 0 2.83l-.06.06a1.65 1.65 0 0 0-.33 1.82V9a1.65 1.65 0 0 0 1.51 1H21a2 2 0 0 1 2 2 2 2 0 0 1-2 2h-.09a1.65 1.65 0 0 0-1.51 1z""/></svg>",
        "runtimes" => @"<svg viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2""><polyline points=""22 12 18 12 15 21 9 3 6 12 2 12""/></svg>",
        "clear" => @"<svg viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2""><polyline points=""3 6 5 6 21 6""/><path d=""M19 6v14a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V6m3 0V4a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2""/></svg>",
        _ => @"<svg viewBox=""0 0 24 24""><rect x=""2"" y=""2"" width=""20"" height=""8"" rx=""2"" ry=""2""/><rect x=""2"" y=""14"" width=""20"" height=""8"" rx=""2"" ry=""2""/><line x1=""6"" y1=""6"" x2=""6.01"" y2=""6""/><line x1=""6"" y1=""18"" x2=""6.01"" y2=""18""/></svg>"
    };
}
