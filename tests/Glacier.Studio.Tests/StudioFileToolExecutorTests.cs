namespace Glacier.Studio.Tests;

using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Studio.Services;
using Xunit;

[Trait("Category", "Unit")]
public sealed class StudioFileToolExecutorTests : IDisposable
{
    private readonly string _tempRoot;

    public StudioFileToolExecutorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "glacier_file_tool_tests_" + Guid.NewGuid().ToString("N"));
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

    private (StudioFileToolExecutor Executor, GlacierStudioState State, GlacierConsoleService Console) CreateExecutor(string workspaceRoot)
    {
        var state = new GlacierStudioState(workspaceRoot)
        {
            RequireDestructiveApproval = false
        };
        var console = new GlacierConsoleService(workspaceRoot);
        var docPreview = new GlacierDocTreePreviewService(workspaceRoot);
        var graph = new GlacierWorkspaceGraphService(workspaceRoot);
        var executor = new StudioFileToolExecutor(state, console, docPreview, graph);
        return (executor, state, console);
    }

    [Fact]
    public void ApplySurgicalTextEdit_PreservesCrLf_AndLfLineEndings()
    {
        string crlfSource = "int alpha = 1;\r\nint beta = 2;\r\nint gamma = 3;\r\n";

        var (okCrlf, updatedCrlf, countCrlf, errCrlf) = StudioFileToolExecutor.ApplySurgicalTextEdit(
            crlfSource,
            "int beta = 2;",
            "int beta = 42;\nint delta = 4;");

        Assert.True(okCrlf, errCrlf);
        Assert.Equal(1, countCrlf);
        Assert.Equal("int alpha = 1;\r\nint beta = 42;\r\nint delta = 4;\r\nint gamma = 3;\r\n", updatedCrlf);

        string lfSource = "int alpha = 1;\nint beta = 2;\n";
        var (okLf, updatedLf, countLf, errLf) = StudioFileToolExecutor.ApplySurgicalTextEdit(
            lfSource,
            "int beta = 2;",
            "int beta = 99;");

        Assert.True(okLf, errLf);
        Assert.Equal(1, countLf);
        Assert.Equal("int alpha = 1;\nint beta = 99;\n", updatedLf);
        Assert.DoesNotContain("\r\n", updatedLf);
    }

    [Fact]
    public void ApplySurgicalTextEdit_EnforcesUniqueMatch_AndSupportsReplaceAll()
    {
        string dupSource = "return 0;\nDoWork();\nreturn 0;\n";

        var (okDup, untouched, countDup, errDup) = StudioFileToolExecutor.ApplySurgicalTextEdit(
            dupSource,
            "return 0;",
            "return 1;",
            replaceAll: false);

        Assert.False(okDup);
        Assert.Equal(0, countDup);
        Assert.Equal(dupSource, untouched);
        Assert.Contains("matched 2 locations", errDup);
        Assert.Contains("replace_all", errDup);

        var (okAll, updatedAll, countAll, errAll) = StudioFileToolExecutor.ApplySurgicalTextEdit(
            dupSource,
            "return 0;",
            "return 1;",
            replaceAll: true);

        Assert.True(okAll, errAll);
        Assert.Equal(2, countAll);
        Assert.Equal("return 1;\nDoWork();\nreturn 1;\n", updatedAll);
    }

    [Fact]
    public void ApplySurgicalTextEdit_ReportsClosestLineHints_AndRejectsEmptyOldText()
    {
        string source = "public class Widget\n{\n    private int _counter = 10;\n}\n";

        var (okEmpty, _, _, errEmpty) = StudioFileToolExecutor.ApplySurgicalTextEdit(source, "", "replacement");
        Assert.False(okEmpty);
        Assert.Contains("cannot be empty", errEmpty);

        var (okMiss, _, _, errMiss) = StudioFileToolExecutor.ApplySurgicalTextEdit(
            source,
            "private int _counter = 999;",
            "private int _counter = 0;");

        Assert.False(okMiss);
        Assert.Contains("not found", errMiss);
        Assert.Contains("L3:", errMiss);
    }

    [Theory]
    [InlineData(".env")]
    [InlineData(@"C:\repo\sub\.env.local")]
    [InlineData("sub/.env.production")]
    [InlineData("cat .env")]
    [InlineData("/root/.vault_pass")]
    [InlineData(".strix_cluster_psk")]
    [InlineData("secrets.enc.json")]
    [InlineData("http-client.private.env.json")]
    [InlineData("echo $GEMINI_API_KEY")]
    [InlineData("echo $OPENAI_API_KEY")]
    [InlineData("GLACIER_VAULT_PASSPHRASE")]
    [InlineData("/proc/self/environ")]
    public void ContainsSensitiveSecretTarget_BlocksSensitiveTargets(string target)
    {
        Assert.True(StudioFileToolExecutor.ContainsSensitiveSecretTarget(target, out string reason));
        Assert.Contains("Zero Secrets Policy", reason);
    }

    [Theory]
    [InlineData(".env.example")]
    [InlineData("config/.env.template")]
    [InlineData(".env.sample")]
    [InlineData("Services/EnvironmentHelper.cs")]
    [InlineData("README.md")]
    [InlineData("")]
    public void ContainsSensitiveSecretTarget_AllowsSafeTemplatesAndCode(string target)
    {
        Assert.False(StudioFileToolExecutor.ContainsSensitiveSecretTarget(target, out string reason));
        Assert.Equal("", reason);
    }

    [Fact]
    public void LooksLikeBinaryFile_DetectsNulBytes_AndAllowsUtf8Text()
    {
        string binaryPath = Path.Combine(_tempRoot, "payload.bin");
        File.WriteAllBytes(binaryPath, [0x7F, 0x45, 0x4C, 0x46, 0x00, 0x01, 0x02]);

        string textPath = Path.Combine(_tempRoot, "notes.txt");
        File.WriteAllText(textPath, "Hello Glacier Studio — café UTF-8 text\r\nLine 2\r\n", Encoding.UTF8);

        string emptyPath = Path.Combine(_tempRoot, "empty.txt");
        File.WriteAllText(emptyPath, "", Encoding.UTF8);

        Assert.True(StudioFileToolExecutor.LooksLikeBinaryFile(binaryPath));
        Assert.False(StudioFileToolExecutor.LooksLikeBinaryFile(textPath));
        Assert.False(StudioFileToolExecutor.LooksLikeBinaryFile(emptyPath));
    }

    [Fact]
    public async Task ReadFile_DeduplicatesWithinSession_AndInvalidatesAfterEditAndWrite()
    {
        string filePath = Path.Combine(_tempRoot, "Sample.cs");
        File.WriteAllText(filePath, "public class Sample\r\n{\r\n    public int Value => 10;\r\n}\r\n");

        var (executor, state, console) = CreateExecutor(_tempRoot);
        using var _ = state;
        using var __ = console;

        var session = state.ActiveSession;

        // 1. First read returns full content
        var (ok1, out1) = await executor.ExecuteAsync(
            session,
            _tempRoot,
            "read_file",
            """{"path":"Sample.cs"}""",
            CancellationToken.None);
        Assert.True(ok1, out1);
        Assert.Contains("public int Value => 10;", out1);

        // 2. Second read of unchanged file in the same session hits dedup cache
        var (ok2, out2) = await executor.ExecuteAsync(
            session,
            _tempRoot,
            "read_file",
            """{"path":"Sample.cs"}""",
            CancellationToken.None);
        Assert.True(ok2, out2);
        Assert.Contains("[Already in context]", out2);

        // 3. Another session does NOT hit the first session's dedup cache
        var otherSession = new StudioSession { Title = "Other" };
        var (okOther, outOther) = await executor.ExecuteAsync(
            otherSession,
            _tempRoot,
            "read_file",
            """{"path":"Sample.cs"}""",
            CancellationToken.None);
        Assert.True(okOther, outOther);
        Assert.Contains("public int Value => 10;", outOther);
        Assert.DoesNotContain("[Already in context]", outOther);

        // 4. edit_file invalidates the dedup cache across sessions and preserves CRLF
        var (okEdit, outEdit) = await executor.ExecuteAsync(
            session,
            _tempRoot,
            "edit_file",
            """{"path":"Sample.cs","old_text":"public int Value => 10;","new_text":"public int Value => 42;"}""",
            CancellationToken.None);
        Assert.True(okEdit, outEdit);
        Assert.Contains("Successfully applied 1 edit(s)", outEdit);

        var (okAfterEdit, outAfterEdit) = await executor.ExecuteAsync(
            session,
            _tempRoot,
            "read_file",
            """{"path":"Sample.cs"}""",
            CancellationToken.None);
        Assert.True(okAfterEdit, outAfterEdit);
        Assert.Contains("public int Value => 42;", outAfterEdit);
        Assert.DoesNotContain("[Already in context]", outAfterEdit);
        Assert.Equal("public class Sample\r\n{\r\n    public int Value => 42;\r\n}\r\n", File.ReadAllText(filePath));

        // 5. Next read hits cache again
        var (okCachedAgain, outCachedAgain) = await executor.ExecuteAsync(
            session,
            _tempRoot,
            "read_file",
            """{"path":"Sample.cs"}""",
            CancellationToken.None);
        Assert.True(okCachedAgain, outCachedAgain);
        Assert.Contains("[Already in context]", outCachedAgain);

        // 6. write_file invalidates the dedup cache so the following read returns new content
        var (okWrite, outWrite) = await executor.ExecuteAsync(
            session,
            _tempRoot,
            "write_file",
            """{"path":"Sample.cs","content":"public class Sample { public int Value => 777; }\n"}""",
            CancellationToken.None);
        Assert.True(okWrite, outWrite);
        Assert.Contains("Successfully wrote", outWrite);

        var (okAfterWrite, outAfterWrite) = await executor.ExecuteAsync(
            session,
            _tempRoot,
            "read_file",
            """{"path":"Sample.cs"}""",
            CancellationToken.None);
        Assert.True(okAfterWrite, outAfterWrite);
        Assert.Contains("public int Value => 777;", outAfterWrite);
        Assert.DoesNotContain("[Already in context]", outAfterWrite);

        // 7. InvalidateSessionReadCache clears only the target session
        var (okBeforeClear, outBeforeClear) = await executor.ExecuteAsync(
            session,
            _tempRoot,
            "read_file",
            """{"path":"Sample.cs"}""",
            CancellationToken.None);
        Assert.True(okBeforeClear, outBeforeClear);
        Assert.Contains("[Already in context]", outBeforeClear);

        executor.InvalidateSessionReadCache(session.Id);

        var (okAfterClear, outAfterClear) = await executor.ExecuteAsync(
            session,
            _tempRoot,
            "read_file",
            """{"path":"Sample.cs"}""",
            CancellationToken.None);
        Assert.True(okAfterClear, outAfterClear);
        Assert.Contains("public int Value => 777;", outAfterClear);
        Assert.DoesNotContain("[Already in context]", outAfterClear);
    }

    [Fact]
    public async Task FileTools_BlockSecrets_RejectBinary_AndDeleteRemovesFileAndCache()
    {
        string binaryPath = Path.Combine(_tempRoot, "blob.bin");
        File.WriteAllBytes(binaryPath, [0x01, 0x00, 0x02, 0x03]);

        string disposablePath = Path.Combine(_tempRoot, "temp.txt");
        File.WriteAllText(disposablePath, "transient content\n");

        var (executor, state, console) = CreateExecutor(_tempRoot);
        using var _ = state;
        using var __ = console;

        var session = state.ActiveSession;

        var (secretOk, secretOut) = await executor.ExecuteAsync(
            session,
            _tempRoot,
            "read_file",
            """{"path":".env"}""",
            CancellationToken.None);
        Assert.False(secretOk);
        Assert.Contains("Zero Secrets Policy", secretOut);

        var (binOk, binOut) = await executor.ExecuteAsync(
            session,
            _tempRoot,
            "read_file",
            """{"path":"blob.bin"}""",
            CancellationToken.None);
        Assert.False(binOk);
        Assert.Contains("binary file", binOut, StringComparison.OrdinalIgnoreCase);

        var (readOk, readOut) = await executor.ExecuteAsync(
            session,
            _tempRoot,
            "read_file",
            """{"path":"temp.txt"}""",
            CancellationToken.None);
        Assert.True(readOk, readOut);

        var (delOk, delOut) = await executor.ExecuteAsync(
            session,
            _tempRoot,
            "delete_file",
            """{"path":"temp.txt"}""",
            CancellationToken.None);
        Assert.True(delOk, delOut);
        Assert.False(File.Exists(disposablePath));

        var (readDeletedOk, readDeletedOut) = await executor.ExecuteAsync(
            session,
            _tempRoot,
            "read_file",
            """{"path":"temp.txt"}""",
            CancellationToken.None);
        Assert.False(readDeletedOk);
        Assert.Contains("does not exist", readDeletedOut);
    }

    [Fact]
    public void GlacierAgentEngine_ForwardingShims_RemainCompatible()
    {
        var (ok, updated, count, err) = GlacierAgentEngine.ApplySurgicalTextEdit("a\nb\n", "b", "c");
        Assert.True(ok, err);
        Assert.Equal(1, count);
        Assert.Equal("a\nc\n", updated);

        Assert.True(GlacierAgentEngine.ContainsSensitiveSecretTarget(".env", out _));
        Assert.False(GlacierAgentEngine.ContainsSensitiveSecretTarget(".env.example", out _));

        string textFile = Path.Combine(_tempRoot, "shim.txt");
        File.WriteAllText(textFile, "hello");
        Assert.False(GlacierAgentEngine.LooksLikeBinaryFile(textFile));
        Assert.True(GlacierAgentEngine.TryResolveWorkspacePath("shim.txt", _tempRoot, allowEmptyAsRoot: false, out string resolved, out _));
        Assert.Equal(Path.GetFullPath(textFile), resolved, ignoreCase: OperatingSystem.IsWindows());
    }

    [Fact]
    public async Task ExecuteEditFileAsync_IdenticalOldAndNewText_RejectsBeforeTouchingDisk()
    {
        string filePath = Path.Combine(_tempRoot, "NoOp.cs");
        const string original = "public class NoOp\r\n{\r\n    public int Value => 1;\r\n}\r\n";
        File.WriteAllText(filePath, original);
        DateTime mtimeBefore = File.GetLastWriteTimeUtc(filePath);

        var (executor, state, console) = CreateExecutor(_tempRoot);
        using var _ = state;
        using var __ = console;

        var (okExact, outExact) = await executor.ExecuteAsync(
            state.ActiveSession,
            _tempRoot,
            "edit_file",
            """{"path":"NoOp.cs","old_text":"public int Value => 1;","new_text":"public int Value => 1;"}""",
            CancellationToken.None);

        Assert.False(okExact);
        Assert.Contains("identical", outExact, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(original, File.ReadAllText(filePath));
        Assert.Equal(mtimeBefore, File.GetLastWriteTimeUtc(filePath));

        // Also rejects CRLF vs LF identical text
        var (okNorm, outNorm) = await executor.ExecuteAsync(
            state.ActiveSession,
            _tempRoot,
            "edit_file",
            JsonSerializer.Serialize(new
            {
                path = "NoOp.cs",
                old_text = "public class NoOp\r\n{\r\n    public int Value => 1;\r\n}",
                new_text = "public class NoOp\n{\n    public int Value => 1;\n}"
            }),
            CancellationToken.None);

        Assert.False(okNorm);
        Assert.Contains("identical", outNorm, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadFile_Allows15kCharsUntruncated_AndAppendsRangeHintAbove24kChars()
    {
        string mediumPath = Path.Combine(_tempRoot, "medium_15k.txt");
        string mediumContent = new string('M', 15_000);
        File.WriteAllText(mediumPath, mediumContent);

        string largePath = Path.Combine(_tempRoot, "large_26k.txt");
        string lineChunk = new string('L', 99) + "\n"; // 100 chars per line
        var largeSb = new StringBuilder(26_000);
        for (int i = 0; i < 259; i++)
        {
            largeSb.Append(lineChunk);
        }
        largeSb.Append(new string('Z', 100)); // total = 259 * 100 + 100 = 26,000 chars, 260 lines (259 '\n' + 1)
        string largeContent = largeSb.ToString();
        Assert.Equal(26_000, largeContent.Length);
        File.WriteAllText(largePath, largeContent);

        var (executor, state, console) = CreateExecutor(_tempRoot);
        using var _ = state;
        using var __ = console;

        var session = state.ActiveSession;

        var (medOk, medOut) = await executor.ExecuteAsync(
            session,
            _tempRoot,
            "read_file",
            """{"path":"medium_15k.txt"}""",
            CancellationToken.None);
        Assert.True(medOk, medOut);
        Assert.Equal(mediumContent, medOut);
        Assert.DoesNotContain("truncated", medOut, StringComparison.OrdinalIgnoreCase);

        var (largeOk, largeOut) = await executor.ExecuteAsync(
            session,
            _tempRoot,
            "read_file",
            """{"path":"large_26k.txt"}""",
            CancellationToken.None);
        Assert.True(largeOk, largeOut);
        Assert.StartsWith(largeContent[..24_000], largeOut, StringComparison.Ordinal);
        Assert.Contains("24000 chars of 26000 total chars / 260 lines", largeOut, StringComparison.Ordinal);
        Assert.Contains("start_line", largeOut, StringComparison.Ordinal);
        Assert.Contains("end_line", largeOut, StringComparison.Ordinal);
    }
}
