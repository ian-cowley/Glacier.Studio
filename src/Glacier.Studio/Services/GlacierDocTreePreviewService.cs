using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Glacier.DocTree.Core;
using Glacier.DocTree.Parser;
using Glacier.Pdf.Markdown;

namespace Glacier.Studio.Services;

public class GlacierDocTreePreviewService
{
    public const int MaxPreviewBytes = 1024 * 1024; // 1 MB preview safety cap
    public const int MaxImageBytes = 2 * 1024 * 1024; // 2 MB workspace image cap

    private static readonly Dictionary<string, string> s_imageMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".svg"] = "image/svg+xml",
        [".ico"] = "image/x-icon",
        [".bmp"] = "image/bmp"
    };

    private static readonly Regex ImgSrcRegex = new(
        @"<img\b([^>]*?)\bsrc=""([^""]+)""([^>]*)>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MarkdownImageLinkRegex = new(
        @"!\[([^\]]*)\]\(([^\s\)]+)\)",
        RegexOptions.Compiled);

    private DocumentPreviewModel _activeDocument = new();
    private string _workspaceRoot;
    private readonly object _rootLock = new();

    public DocumentPreviewModel ActiveDocument => Volatile.Read(ref _activeDocument);
    public string WorkspaceRoot
    {
        get { lock (_rootLock) return _workspaceRoot; }
    }
    public event Action? OnDocumentChanged;

    public GlacierDocTreePreviewService(string? workspaceRoot = null, bool loadDefaultDocument = true)
    {
        _workspaceRoot = !string.IsNullOrEmpty(workspaceRoot) && Directory.Exists(workspaceRoot)
            ? Path.GetFullPath(workspaceRoot)
            : GlacierWorkspaceResolver.ResolveWorkspaceRoot();

        if (!loadDefaultDocument)
            return;

        // Load default document (bounded)
        string defaultPath = Path.Combine(_workspaceRoot, "README.md");
        if (File.Exists(defaultPath))
        {
            LoadFile(defaultPath);
        }
        else
        {
            SetDocument("Welcome to Glacier Studio", "# Glacier Studio\n\nWelcome to your autonomous AI engineering environment.", "welcome.md");
        }
    }

    public bool CanEditActiveDocument
    {
        get
        {
            var doc = ActiveDocument;
            if (doc == null || string.IsNullOrWhiteSpace(doc.FilePath) || doc.IsTruncated || doc.IsBinary)
                return false;

            if (GlacierAgentEngine.ContainsSensitiveSecretTarget(doc.FilePath, out _))
                return false;

            if (!GlacierAgentEngine.TryResolveWorkspacePath(doc.FilePath, WorkspaceRoot, allowEmptyAsRoot: false, out string resolvedPath, out _))
                return false;

            if (GlacierAgentEngine.ContainsSensitiveSecretTarget(resolvedPath, out _))
                return false;

            try
            {
                if (!File.Exists(resolvedPath))
                    return false;
                var info = new FileInfo(resolvedPath);
                return info.Length <= MaxPreviewBytes;
            }
            catch
            {
                return false;
            }
        }
    }

    public void SetWorkspaceRoot(string newWorkspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(newWorkspaceRoot) || !Directory.Exists(newWorkspaceRoot))
            return;

        string normalized = Path.GetFullPath(newWorkspaceRoot);
        lock (_rootLock)
        {
            if (string.Equals(_workspaceRoot, normalized, StringComparison.OrdinalIgnoreCase))
                return;
            _workspaceRoot = normalized;
        }
    }

    private bool TryValidateWorkspacePath(string filePath, string? relativeBaseDir, out string candidate, out string errorMessage)
    {
        candidate = "";
        errorMessage = "";
        string rootFull;
        lock (_rootLock)
        {
            rootFull = Path.GetFullPath(_workspaceRoot);
        }

        string trimmed = filePath.Trim();
        if (StudioFileToolExecutor.HasDisallowedWindowsPathSyntax(trimmed, out errorMessage))
        {
            return false;
        }

        if (StudioFileToolExecutor.ContainsSensitiveSecretTarget(trimmed, out string secretReason))
        {
            errorMessage = $"Error: {secretReason}";
            return false;
        }

        string rawCandidate;
        string rootPrefix = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (Path.IsPathRooted(trimmed))
        {
            // Treat leading '/' (e.g. '/assets/banner.jpg' from markdown) as workspace-relative if not an actual workspace path
            if ((trimmed.StartsWith('/') || trimmed.StartsWith('\\')) && !trimmed.StartsWith(rootPrefix, cmp))
            {
                rawCandidate = Path.Combine(rootFull, trimmed.TrimStart('/', '\\'));
            }
            else
            {
                rawCandidate = trimmed;
            }
        }
        else
        {
            string baseDir = !string.IsNullOrWhiteSpace(relativeBaseDir) && Directory.Exists(relativeBaseDir)
                ? relativeBaseDir
                : rootFull;
            string underBase = Path.GetFullPath(Path.Combine(baseDir, trimmed));
            rawCandidate = File.Exists(underBase) ? underBase : Path.Combine(rootFull, trimmed);
        }

        if (!StudioFileToolExecutor.TryResolveWorkspacePath(rawCandidate, rootFull, allowEmptyAsRoot: false, out candidate, out errorMessage))
        {
            return false;
        }

        if (StudioFileToolExecutor.ContainsSensitiveSecretTarget(candidate, out secretReason))
        {
            errorMessage = $"Error: {secretReason}";
            candidate = "";
            return false;
        }

        return true;
    }

    public void LoadFile(string filePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return;

            if (!TryValidateWorkspacePath(filePath, relativeBaseDir: null, out string candidate, out string err))
            {
                SetDocument("Access Denied", err, filePath);
                return;
            }

            if (!File.Exists(candidate))
                return;

            string title = Path.GetFileName(candidate);
            if (Path.GetExtension(candidate).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                var pdfPreview = BuildPdfPreviewModel(title, candidate);
                Volatile.Write(ref _activeDocument, pdfPreview);
                OnDocumentChanged?.Invoke();
                return;
            }

            var (content, isBinary, isTruncated) = ReadBoundedTextFile(candidate);
            if (isBinary)
            {
                SetDocument(title, $"> **Binary file preview suppressed** (`{title}` contains non-text binary bytes).", candidate, isTruncated: false, isBinary: true);
                return;
            }

            SetDocument(title, content, candidate, isTruncated, isBinary: false);
        }
        catch (Exception ex)
        {
            SetDocument("Error Loading File", $"Failed to load '{filePath}': {ex.Message}", filePath);
        }
    }

    public async Task LoadFileAsync(string filePath, CancellationToken ct = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return;

            ct.ThrowIfCancellationRequested();

            if (!TryValidateWorkspacePath(filePath, relativeBaseDir: null, out string candidate, out string err))
            {
                SetDocument("Access Denied", err, filePath);
                return;
            }

            if (!File.Exists(candidate))
                return;

            string title = Path.GetFileName(candidate);
            if (Path.GetExtension(candidate).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                var pdfPreview = await Task.Run(() => BuildPdfPreviewModel(title, candidate), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                Volatile.Write(ref _activeDocument, pdfPreview);
                OnDocumentChanged?.Invoke();
                return;
            }

            var (content, isBinary, isTruncated) = await ReadBoundedTextFileAsync(candidate, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            if (isBinary)
            {
                SetDocument(title, $"> **Binary file preview suppressed** (`{title}` contains non-text binary bytes).", candidate, isTruncated: false, isBinary: true);
                return;
            }

            var preview = await Task.Run(() => BuildPreviewModel(title, content, candidate, isTruncated, isBinary: false), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            Volatile.Write(ref _activeDocument, preview);
            OnDocumentChanged?.Invoke();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            SetDocument("Error Loading File", $"Failed to load '{filePath}': {ex.Message}", filePath);
        }
    }

    public bool TryResolveWorkspaceImageDataUri(string path, out string dataUri)
    {
        string? docDir = null;
        string activePath = ActiveDocument.FilePath;
        if (!string.IsNullOrWhiteSpace(activePath))
        {
            try { docDir = Path.GetDirectoryName(activePath); } catch { }
        }

        return TryResolveWorkspaceImageDataUriWithBase(path, docDir, out dataUri);
    }

    private static (string Content, bool IsBinary, bool IsTruncated) ReadBoundedTextFile(string path)
    {
        var info = new FileInfo(path);
        bool truncated = info.Length > MaxPreviewBytes;
        int toRead = (int)Math.Min(info.Length, MaxPreviewBytes);

        byte[] buffer = new byte[toRead];
        int totalRead = 0;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            while (totalRead < toRead)
            {
                int n = fs.Read(buffer, totalRead, toRead - totalRead);
                if (n == 0) break;
                totalRead += n;
            }
        }

        if (ContainsBinaryNullByte(buffer.AsSpan(0, totalRead)))
            return ("", true, false);

        string text = Encoding.UTF8.GetString(buffer, 0, totalRead);
        if (truncated)
        {
            text += $"\n\n> *[Preview truncated at {MaxPreviewBytes / 1024} KB; total size: {info.Length / 1024.0:F1} KB]*";
        }
        return (text, false, truncated);
    }

    private static async Task<(string Content, bool IsBinary, bool IsTruncated)> ReadBoundedTextFileAsync(string path, CancellationToken ct)
    {
        var info = new FileInfo(path);
        bool truncated = info.Length > MaxPreviewBytes;
        int toRead = (int)Math.Min(info.Length, MaxPreviewBytes);

        byte[] buffer = new byte[toRead];
        int totalRead = 0;
        await using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 16384, useAsync: true))
        {
            while (totalRead < toRead)
            {
                int n = await fs.ReadAsync(buffer.AsMemory(totalRead, toRead - totalRead), ct).ConfigureAwait(false);
                if (n == 0) break;
                totalRead += n;
            }
        }

        if (ContainsBinaryNullByte(buffer.AsSpan(0, totalRead)))
            return ("", true, false);

        string text = Encoding.UTF8.GetString(buffer, 0, totalRead);
        if (truncated)
        {
            text += $"\n\n> *[Preview truncated at {MaxPreviewBytes / 1024} KB; total size: {info.Length / 1024.0:F1} KB]*";
        }
        return (text, false, truncated);
    }

    private static bool ContainsBinaryNullByte(ReadOnlySpan<byte> bytes)
    {
        int checkLen = Math.Min(bytes.Length, 4096);
        return bytes[..checkLen].IndexOf((byte)0) >= 0;
    }

    public void SetDocument(string title, string content, string filePath = "", bool isTruncated = false, bool isBinary = false)
    {
        var preview = BuildPreviewModel(title, content, filePath, isTruncated, isBinary);
        Volatile.Write(ref _activeDocument, preview);
        OnDocumentChanged?.Invoke();
    }

    private DocumentPreviewModel BuildPreviewModel(string title, string content, string filePath, bool isTruncated = false, bool isBinary = false)
    {
        string safeContent = content ?? "";
        var preview = new DocumentPreviewModel
        {
            Title = title,
            FilePath = filePath,
            RawContent = safeContent,
            IsTruncated = isTruncated,
            IsBinary = isBinary,
            LastModified = DateTime.Now
        };

        // 1. Calculate word count and token estimation (zero-allocation scan)
        preview.WordCount = CountWords(safeContent);
        preview.EstimatedTokens = (int)Math.Ceiling(preview.WordCount * 1.33);

        // 2. Parse semantic AST using Glacier.DocTree
        try
        {
            preview.AstRoot = SpanMarkdownParser.Parse(safeContent.AsSpan());
            preview.Outline = ExtractOutline(preview.AstRoot, safeContent);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[GlacierDocTreePreviewService] AST Parse error: {ex.Message}");
            preview.Outline = FallbackExtractOutline(safeContent);
        }

        // 3. Render formatted HTML with heading anchors and resolved workspace images
        preview.FormattedHtml = RenderFormattedDocument(safeContent, preview.Outline, filePath);
        return preview;
    }

    /// <summary>
    /// Converts a PDF file using Pillar 23 <see cref="DocumentMarkdownConverter"/> (zero-Python),
    /// surfacing low-token Markdown along with <see cref="DocumentPreviewModel.RequiresImageInput"/>
    /// triage flags for scanned or chart-heavy pages.
    /// </summary>
    public static DocumentMarkdownResult ConvertPdfWithTriage(string fullPath)
    {
        return DocumentMarkdownConverter.ConvertFile(fullPath, new DocumentMarkdownOptions
        {
            IncludeFrontmatter = true,
            IncludePageHeaders = true
        });
    }

    private DocumentPreviewModel BuildPdfPreviewModel(string title, string candidate)
    {
        try
        {
            DocumentMarkdownResult result = ConvertPdfWithTriage(candidate);
            List<int> imagePages = result.PagesRequiringImageInput?.ToList() ?? new List<int>();
            bool requiresImage = imagePages.Count > 0;
            string? summary = requiresImage
                ? $"RequiresImageInput: pages [{string.Join(", ", imagePages)}] flagged as scanned/chart-heavy; inspect visually as images."
                : $"Pure text/table PDF converted to low-token Markdown ({result.EstimatedTokenSavingsPercent:F1}% est. token reduction).";

            string markdown = result.Markdown ?? "";
            if (requiresImage && !markdown.Contains("RequiresImageInput", StringComparison.OrdinalIgnoreCase))
            {
                markdown = $"> **PDF Visual Triage (`RequiresImageInput: true`)**: Pages `[{string.Join(", ", imagePages)}]` contain scanned images or dense vector charts and should be reviewed as page images.\n\n" + markdown;
            }

            var preview = BuildPreviewModel(title, markdown, candidate, isTruncated: false, isBinary: false);
            preview.RequiresImageInput = requiresImage;
            preview.PagesRequiringImageInput = imagePages;
            preview.PdfTokenReductionPercent = result.EstimatedTokenSavingsPercent;
            preview.PdfTriageSummary = summary;
            return preview;
        }
        catch (Exception ex)
        {
            return BuildPreviewModel(
                title,
                $"> **PDF conversion fallback**: Failed to extract Markdown from `{title}` ({ex.Message}).",
                candidate,
                isTruncated: false,
                isBinary: true);
        }
    }

    public List<string> GetWorkspaceAvailableFiles()
    {
        var result = new List<string>();
        try
        {
            string root = WorkspaceRoot;
            if (Directory.Exists(root))
            {
                // Top level markdown and config docs
                foreach (var file in Directory.GetFiles(root, "*.md"))
                {
                    result.Add(Path.GetFileName(file));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"[GlacierDocTreePreviewService] Failed to list workspace markdown files: {ex.Message}");
        }
        return result;
    }

    private class HeadingOccurrence
    {
        public int Level { get; set; }
        public string Title { get; set; } = "";
        public int LineNumber { get; set; }
    }

    private static List<DocOutlineItem> ExtractOutline(DocNode root, string content)
    {
        var list = new List<DocOutlineItem>();
        var headingOccurrences = ParseHeadingLines(content);
        int matchIndex = 0;

        void Traverse(DocNode node)
        {
            if (node.Type >= NodeType.Header1 && node.Type <= NodeType.Header6)
            {
                int level = (int)node.Type;
                string title = node.Content.Trim();

                int lineNumber = 1;
                for (int i = matchIndex; i < headingOccurrences.Count; i++)
                {
                    var occ = headingOccurrences[i];
                    if (occ.Level == level && string.Equals(occ.Title, title, StringComparison.OrdinalIgnoreCase))
                    {
                        lineNumber = occ.LineNumber;
                        matchIndex = i + 1;
                        break;
                    }
                }

                if (lineNumber == 1 && headingOccurrences.Count > 0)
                {
                    var anyOcc = headingOccurrences.Find(o => o.Level == level && string.Equals(o.Title, title, StringComparison.OrdinalIgnoreCase));
                    if (anyOcc != null) lineNumber = anyOcc.LineNumber;
                }

                list.Add(new DocOutlineItem
                {
                    Level = level,
                    Title = title,
                    LineNumber = lineNumber
                });
            }

            foreach (var child in node.Children)
            {
                Traverse(child);
            }
        }

        Traverse(root);
        return list;
    }

    private static List<HeadingOccurrence> ParseHeadingLines(string content)
    {
        var list = new List<HeadingOccurrence>();
        using var reader = new StringReader(content);
        string? line;
        int lineNum = 0;
        bool inCode = false;

        while ((line = reader.ReadLine()) != null)
        {
            lineNum++;
            string trimmed = line.TrimStart();
            if (trimmed.StartsWith("```"))
            {
                inCode = !inCode;
                continue;
            }
            if (inCode) continue;

            if (trimmed.StartsWith("#"))
            {
                int level = 0;
                while (level < trimmed.Length && trimmed[level] == '#') level++;
                if (level >= 1 && level <= 6 && (level == trimmed.Length || char.IsWhiteSpace(trimmed[level])))
                {
                    list.Add(new HeadingOccurrence
                    {
                        Level = level,
                        Title = trimmed[level..].Trim(),
                        LineNumber = lineNum
                    });
                }
            }
        }
        return list;
    }

    private string RenderFormattedDocument(string content, List<DocOutlineItem> outline, string documentFilePath)
    {
        string? docDir = null;
        if (!string.IsNullOrWhiteSpace(documentFilePath))
        {
            try { docDir = Path.GetDirectoryName(documentFilePath); } catch { }
        }

        // Normalize bare workspace-relative image paths (e.g. "assets/banner.jpg" -> "./assets/banner.jpg")
        // so GlacierMarkdownRenderer.SanitizeMarkdownUrl preserves them for data-URI expansion.
        string preprocessedContent = content.Contains("![", StringComparison.Ordinal)
            ? MarkdownImageLinkRegex.Replace(content, m =>
            {
                string rawTarget = m.Groups[2].Value;
                if (!rawTarget.StartsWith("./", StringComparison.Ordinal) &&
                    !rawTarget.StartsWith("../", StringComparison.Ordinal) &&
                    !rawTarget.StartsWith("/", StringComparison.Ordinal) &&
                    !rawTarget.Contains(':', StringComparison.Ordinal) &&
                    TryResolveWorkspaceImageDataUriWithBase(rawTarget, docDir, out _))
                {
                    return $"![{m.Groups[1].Value}](./{rawTarget})";
                }
                return m.Value;
            })
            : content;

        string rawHtml = GlacierMarkdownRenderer.Render(preprocessedContent);

        // Resolve workspace-relative image src attributes to safe base64 data URIs
        if (rawHtml.Contains("<img", StringComparison.OrdinalIgnoreCase))
        {
            rawHtml = ImgSrcRegex.Replace(rawHtml, m =>
            {
                string before = m.Groups[1].Value;
                string src = System.Net.WebUtility.HtmlDecode(m.Groups[2].Value);
                string after = m.Groups[3].Value;

                if (TryResolveWorkspaceImageDataUriWithBase(src, docDir, out string dataUri))
                {
                    return $"<img{before}src=\"{dataUri}\"{after}>";
                }
                return m.Value;
            });
        }

        if (outline.Count == 0) return rawHtml;

        // Single-pass heading anchor injection with advancing cursor (O(N))
        var sb = new StringBuilder(rawHtml.Length + outline.Count * 48);
        int cursor = 0;

        foreach (var item in outline)
        {
            string oldTag = $"<h{item.Level} class=\"gs-md-h{item.Level}\">";
            int idx = rawHtml.IndexOf(oldTag, cursor, StringComparison.Ordinal);
            if (idx < 0)
            {
                continue;
            }

            sb.Append(rawHtml, cursor, idx - cursor);
            sb.Append($"<h{item.Level} id=\"heading-line-{item.LineNumber}\" class=\"gs-md-h{item.Level} gs-nav-heading\" data-line=\"{item.LineNumber}\">");
            cursor = idx + oldTag.Length;
        }

        if (cursor == 0)
        {
            return rawHtml;
        }

        sb.Append(rawHtml, cursor, rawHtml.Length - cursor);
        return sb.ToString();
    }

    private bool TryResolveWorkspaceImageDataUriWithBase(string path, string? docDir, out string dataUri)
    {
        dataUri = "";
        if (string.IsNullOrWhiteSpace(path))
            return false;

        string trimmed = path.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("#", StringComparison.Ordinal))
        {
            return false;
        }

        int qIdx = trimmed.IndexOfAny(['?', '#']);
        if (qIdx >= 0) trimmed = trimmed[..qIdx];

        string ext = Path.GetExtension(trimmed);
        if (string.IsNullOrEmpty(ext) || !s_imageMimeTypes.TryGetValue(ext, out string? mime))
            return false;

        if (!TryValidateWorkspacePath(trimmed, docDir, out string candidate, out _))
            return false;

        try
        {
            if (!File.Exists(candidate))
                return false;

            var info = new FileInfo(candidate);
            if (info.Length <= 0 || info.Length > MaxImageBytes)
                return false;

            byte[] bytes = File.ReadAllBytes(candidate);
            dataUri = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"[GlacierDocTreePreviewService] Failed to read workspace image '{candidate}': {ex.Message}");
            return false;
        }
    }

    private static List<DocOutlineItem> FallbackExtractOutline(string content)
    {
        var list = new List<DocOutlineItem>();
        using var reader = new StringReader(content);
        string? line;
        int lineNum = 0;
        while ((line = reader.ReadLine()) != null)
        {
            lineNum++;
            string trimmed = line.TrimStart();
            if (trimmed.StartsWith("#"))
            {
                int level = 0;
                while (level < trimmed.Length && trimmed[level] == '#') level++;
                if (level >= 1 && level <= 6 && (level == trimmed.Length || trimmed[level] == ' '))
                {
                    list.Add(new DocOutlineItem
                    {
                        Level = level,
                        Title = trimmed[level..].Trim(),
                        LineNumber = lineNum
                    });
                }
            }
        }
        return list;
    }

    private static int CountWords(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        int count = 0;
        bool inWord = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                if (!inWord)
                {
                    count++;
                    inWord = true;
                }
            }
            else
            {
                inWord = false;
            }
        }
        return count;
    }
}
