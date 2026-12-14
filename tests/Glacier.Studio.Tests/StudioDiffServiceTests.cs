namespace Glacier.Studio.Tests;

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Glacier.Studio.Services;
using Xunit;

[Trait("Category", "Unit")]
public sealed class StudioDiffServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public StudioDiffServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "glacier_diff_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void BuildUnifiedDiff_UnchangedContent_ReturnsNoChanges()
    {
        var diff = StudioDiffService.BuildUnifiedDiff("src/App.cs", "line1\r\nline2\r\n", "line1\nline2\n");

        Assert.False(diff.HasChanges);
        Assert.False(diff.IsNewFile);
        Assert.False(diff.IsTruncated);
        Assert.Equal(0, diff.AddedCount);
        Assert.Equal(0, diff.RemovedCount);
        Assert.Empty(diff.Lines);
        Assert.Equal("", diff.FormattedText);
    }

    [Theory]
    [InlineData("\uFEFFline1\r\nline2\r\n", "line1\nline2\n")]
    [InlineData("\uFEFFline1\r\nline2\r\n", "line1\r\nline2\r\n")]
    [InlineData("line1\r\nline2\r\n", "\uFEFFline1\nline2\n")]
    [InlineData("\uFEFF", "")]
    public void BuildUnifiedDiff_IdenticalContentDifferingOnlyByBomAndLineEndings_ReturnsNoChanges(
        string beforeText,
        string afterText)
    {
        var diff = StudioDiffService.BuildUnifiedDiff("src/App.cs", beforeText, afterText);

        Assert.False(diff.HasChanges);
        Assert.False(diff.IsNewFile);
        Assert.False(diff.IsTruncated);
        Assert.Equal(0, diff.AddedCount);
        Assert.Equal(0, diff.RemovedCount);
        Assert.Empty(diff.Lines);
        Assert.Equal("", diff.FormattedText);
    }

    [Theory]
    [InlineData("\uFEFFusing System;\r\nnamespace Demo;\r\nclass App {}\r\n", "using System.IO;\nnamespace Demo;\nclass App {}\n")]
    [InlineData("\uFEFFusing System;\r\nnamespace Demo;\r\nclass App {}\r\n", "\uFEFFusing System.IO;\r\nnamespace Demo;\r\nclass App {}\r\n")]
    public void BuildUnifiedDiff_LineOneEditOnBomPrefixedFile_ProducesCleanLineOneHunkWithoutBom(
        string beforeText,
        string afterText)
    {
        var diff = StudioDiffService.BuildUnifiedDiff("src/App.cs", beforeText, afterText, contextLines: 2);

        Assert.True(diff.HasChanges);
        Assert.False(diff.IsNewFile);
        Assert.Equal(1, diff.AddedCount);
        Assert.Equal(1, diff.RemovedCount);
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Hunk && l.Text == "@@ -1,3 +1,3 @@");
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Removed && l.OldLineNumber == 1 && l.Text == "-using System;");
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Added && l.NewLineNumber == 1 && l.Text == "+using System.IO;");
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Context && l.OldLineNumber == 2 && l.NewLineNumber == 2 && l.Text == " namespace Demo;");
        Assert.DoesNotContain('\uFEFF', diff.FormattedText);
        Assert.All(diff.Lines, line => Assert.DoesNotContain('\uFEFF', line.Text));
    }

    [Fact]
    public void BuildUnifiedDiff_ModifyMiddleLines_ProducesUnifiedHunkWithContextAndLineNumbers()
    {
        string before = string.Join("\n", Enumerable.Range(1, 12).Select(i => $"line {i}"));
        string after = string.Join("\n", Enumerable.Range(1, 12).Select(i => i == 6 ? "line 6 edited" : $"line {i}")) + "\nadded end";

        var diff = StudioDiffService.BuildUnifiedDiff("src\\Demo.cs", before, after, contextLines: 2);

        Assert.True(diff.HasChanges);
        Assert.False(diff.IsNewFile);
        Assert.Equal("src/Demo.cs", diff.Path);
        Assert.Equal(2, diff.AddedCount);
        Assert.Equal(1, diff.RemovedCount);
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Header && l.Text == "--- a/src/Demo.cs");
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Header && l.Text == "+++ b/src/Demo.cs");
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Removed && l.OldLineNumber == 6 && l.Text == "-line 6");
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Added && l.NewLineNumber == 6 && l.Text == "+line 6 edited");
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Added && l.NewLineNumber == 13 && l.Text == "+added end");
        Assert.Contains("@@ -", diff.FormattedText);
    }

    [Fact]
    public void BuildUnifiedDiff_NewFile_UsesDevNullHeaderAndAllAddedLines()
    {
        var diff = StudioDiffService.BuildUnifiedDiff("/NewFile.cs", null, "namespace Demo;\n\npublic class Foo {}\n");

        Assert.True(diff.HasChanges);
        Assert.True(diff.IsNewFile);
        Assert.Equal("NewFile.cs", diff.Path);
        Assert.Equal(3, diff.AddedCount);
        Assert.Equal(0, diff.RemovedCount);
        Assert.Equal("--- /dev/null", diff.Lines[0].Text);
        Assert.Equal("+++ b/NewFile.cs", diff.Lines[1].Text);
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Hunk && l.Text == "@@ -0,0 +1,3 @@");
    }

    [Fact]
    public void BuildUnifiedDiff_ExceedingMaxLines_TruncatesCleanlyWhileKeepingTotals()
    {
        string before = string.Join("\n", Enumerable.Range(1, 40).Select(i => $"old {i}"));
        string after = string.Join("\n", Enumerable.Range(1, 40).Select(i => $"new {i}"));

        var diff = StudioDiffService.BuildUnifiedDiff("Big.txt", before, after, contextLines: 1, maxLines: 15);

        Assert.True(diff.IsTruncated);
        Assert.Equal(15, diff.Lines.Count);
        Assert.Equal(40, diff.AddedCount);
        Assert.Equal(40, diff.RemovedCount);
        Assert.Contains("truncated at 15 lines", diff.Lines[^1].Text);
    }

    [Fact]
    public void Baselines_PreserveFirstSnapshotAcrossMultipleEdits_AndEvictOldestWhenBounded()
    {
        var svc = new StudioDiffService(maxTrackedBaselines: 8, maxBaselineChars: 4096);

        // First edit captures original content; second edit in same session must NOT overwrite baseline
        Assert.True(svc.RecordBaselineIfMissing(@"src\Alpha.cs", "v0"));
        Assert.False(svc.RecordBaselineIfMissing("src/Alpha.cs", "v1"));
        Assert.True(svc.TryGetBaseline("src/Alpha.cs", out string? alphaBaseline));
        Assert.Equal("v0", alphaBaseline);

        // Null baseline indicates newly created file (still returns true on TryGetBaseline)
        Assert.True(svc.RecordBaselineIfMissing("src/Created.cs", null));
        Assert.False(svc.RecordBaselineIfMissing("src/Created.cs", "after-create"));
        Assert.True(svc.TryGetBaseline("src/Created.cs", out string? createdBaseline));
        Assert.Null(createdBaseline);

        // Fill beyond maxTrackedBaselines (8) -> oldest ("src/Alpha.cs") evicted
        for (int i = 0; i < 8; i++)
        {
            svc.RecordBaselineIfMissing($"src/File{i}.cs", $"content {i}");
        }

        Assert.Equal(8, svc.TrackedBaselineCount);
        Assert.False(svc.HasBaseline("src/Alpha.cs"));

        svc.ClearSessionBaselines();
        Assert.Equal(0, svc.TrackedBaselineCount);
        Assert.False(svc.HasBaseline("src/File0.cs"));
    }

    [Fact]
    public void IndexWorkspaceFiles_ExcludesIgnoredDirectories_RespectsMaxFiles_AndCachesUntilInvalidated()
    {
        Directory.CreateDirectory(Path.Combine(_tempRoot, "src", "App"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "bin", "Debug"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "obj", "Release"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, ".git", "objects"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, ".glacier", "studio"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "node_modules", "pkg"));

        File.WriteAllText(Path.Combine(_tempRoot, "README.md"), "# Studio");
        File.WriteAllText(Path.Combine(_tempRoot, "src", "App", "Main.cs"), "class Main {}");
        File.WriteAllText(Path.Combine(_tempRoot, "bin", "Debug", "App.dll"), "ignored");
        File.WriteAllText(Path.Combine(_tempRoot, "obj", "Release", "tmp.cs"), "ignored");
        File.WriteAllText(Path.Combine(_tempRoot, ".git", "objects", "obj1"), "ignored");
        File.WriteAllText(Path.Combine(_tempRoot, ".glacier", "studio", "prefs.json"), "ignored");
        File.WriteAllText(Path.Combine(_tempRoot, "node_modules", "pkg", "index.js"), "ignored");

        var svc = new StudioDiffService(indexCacheTtl: TimeSpan.FromMinutes(5));
        var files = svc.IndexWorkspaceFiles(_tempRoot);

        Assert.Equal(["README.md", "src/App/Main.cs"], files);

        // Cache hit does not immediately show newly created file until invalidated
        File.WriteAllText(Path.Combine(_tempRoot, "src", "App", "Helper.cs"), "class Helper {}");
        var cachedFiles = svc.IndexWorkspaceFiles(_tempRoot);
        Assert.DoesNotContain("src/App/Helper.cs", cachedFiles);

        svc.InvalidateWorkspaceIndex(_tempRoot);
        var refreshedFiles = svc.IndexWorkspaceFiles(_tempRoot);
        Assert.Contains("src/App/Helper.cs", refreshedFiles);

        // Prioritize touched files in FilterWorkspaceFiles
        var filtered = svc.FilterWorkspaceFiles(_tempRoot, "cs", prioritizedPaths: ["src/App/Helper.cs"], maxResults: 5);
        Assert.Equal(["src/App/Helper.cs", "src/App/Main.cs"], filtered);

        // Max files bound is respected
        svc.InvalidateWorkspaceIndex(_tempRoot);
        var capped = svc.IndexWorkspaceFiles(_tempRoot, maxFiles: 1);
        Assert.Single(capped);
    }

    [Fact]
    public void IndexWorkspaceFiles_SkipsOutsideSymlinks_WhenSymbolicLinksSupported()
    {
        string outsideDir = Path.Combine(Path.GetTempPath(), "glacier_outside_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outsideDir);
        string outsideFile = Path.Combine(outsideDir, "secret.txt");
        File.WriteAllText(outsideFile, "top secret");

        try
        {
            string insideFile = Path.Combine(_tempRoot, "Inside.cs");
            File.WriteAllText(insideFile, "class Inside {}");

            string linkFile = Path.Combine(_tempRoot, "escape_link.txt");
            try
            {
                File.CreateSymbolicLink(linkFile, outsideFile);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                // Symlink creation on Windows without Developer Mode / elevation is unavailable
                return;
            }

            var svc = new StudioDiffService();
            var files = svc.IndexWorkspaceFiles(_tempRoot);

            Assert.Contains("Inside.cs", files);
            Assert.DoesNotContain("escape_link.txt", files);
        }
        finally
        {
            try
            {
                if (Directory.Exists(outsideDir))
                    Directory.Delete(outsideDir, recursive: true);
            }
            catch { }
        }
    }

    [Fact]
    public async Task TryBuildGitHeadDiffAsync_HandlesModifiedTracked_Untracked_Gitignored_AndNonGit()
    {
        var svc = new StudioDiffService();

        // 1. Non-git folder returns null cleanly
        File.WriteAllText(Path.Combine(_tempRoot, "plain.txt"), "hello");
        Assert.Null(await svc.TryBuildGitHeadDiffAsync(_tempRoot, "plain.txt"));

        // 2. Initialize real git repo in subdirectory
        string repoRoot = Path.Combine(_tempRoot, "repo");
        Directory.CreateDirectory(repoRoot);
        if (!TryRunGit(repoRoot, "init") ||
            !TryRunGit(repoRoot, "config user.email test@glacier.local") ||
            !TryRunGit(repoRoot, "config user.name GlacierTest"))
        {
            return; // git unavailable in environment
        }

        File.WriteAllText(Path.Combine(repoRoot, ".gitignore"), "*.log\n");
        string trackedPath = Path.Combine(repoRoot, "Demo.cs");
        File.WriteAllText(trackedPath, "line1\nline2\nline3\n");
        Assert.True(TryRunGit(repoRoot, "add .gitignore Demo.cs"));
        Assert.True(TryRunGit(repoRoot, "commit -m init"));

        // Clean committed file has HasChanges = false
        var cleanDiff = await svc.TryBuildGitHeadDiffAsync(repoRoot, "Demo.cs");
        Assert.NotNull(cleanDiff);
        Assert.False(cleanDiff!.HasChanges);
        Assert.Equal(DiffSource.GitHeadFallback, cleanDiff.Source);

        // External edit shows diff against HEAD without session baseline
        File.WriteAllText(trackedPath, "line1\nline2-external\nline3\nline4\n");
        var modDiff = await svc.TryBuildGitHeadDiffAsync(repoRoot, "Demo.cs");
        Assert.NotNull(modDiff);
        Assert.True(modDiff!.HasChanges);
        Assert.Equal(DiffSource.GitHeadFallback, modDiff.Source);
        Assert.Equal(2, modDiff.AddedCount);
        Assert.Equal(1, modDiff.RemovedCount);

        // Untracked non-ignored file returns UntrackedNew
        File.WriteAllText(Path.Combine(repoRoot, "BrandNew.cs"), "public class BrandNew {}\n");
        var newDiff = await svc.TryBuildGitHeadDiffAsync(repoRoot, "BrandNew.cs");
        Assert.NotNull(newDiff);
        Assert.True(newDiff!.IsNewFile);
        Assert.Equal(DiffSource.UntrackedNew, newDiff.Source);

        // Gitignored file returns null
        File.WriteAllText(Path.Combine(repoRoot, "debug.log"), "secret log");
        Assert.Null(await svc.TryBuildGitHeadDiffAsync(repoRoot, "debug.log"));

        // Traversal outside workspace returns null
        Assert.Null(await svc.TryBuildGitHeadDiffAsync(repoRoot, "../plain.txt"));
    }

    [Fact]
    public async Task TryBuildGitHeadDiffAsync_BomAndCrLfTrackedFile_CleanHasNoChangesAndLineOneEditHasNoBomLeak()
    {
        string repoRoot = Path.Combine(_tempRoot, "repo_bom");
        Directory.CreateDirectory(repoRoot);
        if (!TryRunGit(repoRoot, "init") ||
            !TryRunGit(repoRoot, "config user.email test@glacier.local") ||
            !TryRunGit(repoRoot, "config user.name GlacierTest"))
        {
            return; // git unavailable in environment
        }

        string bomFile = Path.Combine(repoRoot, "BomFile.cs");
        var utf8WithBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        File.WriteAllText(bomFile, "using System;\r\nclass BomFile {}\r\n", utf8WithBom);
        Assert.True(TryRunGit(repoRoot, "add BomFile.cs"));
        Assert.True(TryRunGit(repoRoot, "commit -m init-bom"));

        var svc = new StudioDiffService();
        var cleanDiff = await svc.TryBuildGitHeadDiffAsync(repoRoot, "BomFile.cs");
        Assert.NotNull(cleanDiff);
        Assert.False(cleanDiff!.HasChanges);
        Assert.Equal(DiffSource.GitHeadFallback, cleanDiff.Source);

        File.WriteAllText(bomFile, "using System.Text;\r\nclass BomFile {}\r\n", utf8WithBom);
        var editedDiff = await svc.TryBuildGitHeadDiffAsync(repoRoot, "BomFile.cs");
        Assert.NotNull(editedDiff);
        Assert.True(editedDiff!.HasChanges);
        Assert.Equal(1, editedDiff.AddedCount);
        Assert.Equal(1, editedDiff.RemovedCount);
        Assert.Contains(editedDiff.Lines, l => l.Kind == DiffLineKind.Removed && l.OldLineNumber == 1 && l.Text == "-using System;");
        Assert.Contains(editedDiff.Lines, l => l.Kind == DiffLineKind.Added && l.NewLineNumber == 1 && l.Text == "+using System.Text;");
        Assert.DoesNotContain('\uFEFF', editedDiff.FormattedText);
    }

    private static bool TryRunGit(string workingDir, string args)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "git",
                Arguments = args,
                WorkingDirectory = workingDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc == null) return false;
            proc.WaitForExit(5000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
