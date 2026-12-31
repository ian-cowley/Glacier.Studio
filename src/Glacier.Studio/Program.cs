using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Photino.Blazor;
using Glacier.Studio.Services;

namespace Glacier.Studio;

public class Program
{
    private static int _servicesDisposed;

    [STAThread]
    public static int Main(string[] args)
    {
        if (StudioHeadlessRunner.IsHeadlessInvocation(args))
        {
            try
            {
                Console.OutputEncoding = Encoding.UTF8;
            }
            catch
            {
                // Ignore if stdout cannot change encoding
            }
            return StudioHeadlessRunner.RunAsync(args).GetAwaiter().GetResult();
        }

        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        IServiceProvider? rootServices = null;

        AppDomain.CurrentDomain.UnhandledException += (_, error) =>
        {
            WriteCrashLogSafe(baseDir, "studio_unhandled.log", error.ExceptionObject?.ToString() ?? "Unknown unhandled exception");
        };

        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
        {
            Trace.TraceWarning($"[Glacier.Studio] UnobservedTaskException: {eventArgs.Exception}");
            WriteCrashLogSafe(baseDir, "studio_unobserved.log", eventArgs.Exception.ToString());
            eventArgs.SetObserved();
        };

        AppDomain.CurrentDomain.ProcessExit += (_, _) => DisposeServicesOnce(rootServices);

        try
        {
            // 1. Ensure wwwroot exists in the application base directory
            string targetWwwroot = Path.Combine(baseDir, "wwwroot");
            if (!Directory.Exists(targetWwwroot))
            {
                Directory.CreateDirectory(targetWwwroot);
            }
            string targetIndex = Path.Combine(targetWwwroot, "index.html");

#if DEBUG
            // Sync modified wwwroot assets from source location during Debug development
            SyncDebugWwwroot(baseDir, targetWwwroot);
#endif

            if (!File.Exists(targetIndex))
            {
                // Fallback default index.html
                File.WriteAllText(targetIndex, @"<!DOCTYPE html>
<html lang=""en"">
<head>
    <meta charset=""utf-8"" />
    <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"" />
    <meta http-equiv=""Content-Security-Policy"" content=""default-src 'self'; script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; media-src 'self' data: blob:; font-src 'self' data:; connect-src 'self' http://127.0.0.1:* http://localhost:* https:; object-src 'none'; base-uri 'self'; frame-ancestors 'none';"" />
    <title>Glacier Studio</title>
    <base href=""/"" />
    <link href=""app.css"" rel=""stylesheet"" />
</head>
<body style=""background-color: #0f1014; color: #f3f4f6; margin: 0; padding: 0; overflow: hidden;"">
    <div id=""app"">Loading Glacier Studio...</div>
    <script src=""_framework/blazor.webview.js""></script>
</body>
</html>");
            }

            // 2. Build Photino Blazor Native Desktop App
            var appBuilder = PhotinoBlazorAppBuilder.CreateDefault(args);

            // Core HTTP Services (configured for long-running SSE streams & LAN proxy bypass)
            appBuilder.Services.AddHttpClient("GlacierAgent", client =>
            {
                client.Timeout = TimeSpan.FromMinutes(10);
            }).ConfigurePrimaryHttpMessageHandler(GlacierStudioHttpClientFactory.CreateHandler);
            appBuilder.Services.AddHttpClient("StrixTeam", client =>
            {
                client.Timeout = TimeSpan.FromMinutes(5);
            }).ConfigurePrimaryHttpMessageHandler(GlacierStudioHttpClientFactory.CreateHandler);
            appBuilder.Services.AddHttpClient("GlacierMedia", client =>
            {
                client.Timeout = TimeSpan.FromMinutes(15);
            }).ConfigurePrimaryHttpMessageHandler(GlacierStudioHttpClientFactory.CreateHandler);
            appBuilder.Services.AddHttpClient("GlacierMemExSync", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
            }).ConfigurePrimaryHttpMessageHandler(GlacierStudioHttpClientFactory.CreateHandler);

            // Glacier Studio Production Services
            appBuilder.Services.AddSingleton<GlacierFolderPickerService>();
            appBuilder.Services.AddSingleton<IGlacierFolderPicker>(sp => sp.GetRequiredService<GlacierFolderPickerService>());
            appBuilder.Services.AddSingleton<GlacierConsoleService>();
            appBuilder.Services.AddSingleton<GlacierMcpManager>();
            appBuilder.Services.AddSingleton<StudioDiffService>();
            appBuilder.Services.AddSingleton<StudioRoutinesService>();
            appBuilder.Services.AddSingleton<StudioMemoryService>();
            appBuilder.Services.AddSingleton<StudioSkillsService>();
            appBuilder.Services.AddSingleton<GlacierStudioState>(sp =>
                new GlacierStudioState(
                    workspaceRoot: null,
                    strixHttpClient: sp.GetRequiredService<IHttpClientFactory>().CreateClient("StrixTeam"),
                    memoryService: sp.GetRequiredService<StudioMemoryService>(),
                    skillsService: sp.GetRequiredService<StudioSkillsService>(),
                    routinesService: sp.GetRequiredService<StudioRoutinesService>(),
                    diffService: sp.GetRequiredService<StudioDiffService>()));
            appBuilder.Services.AddSingleton<GlacierDocTreePreviewService>();
            appBuilder.Services.AddSingleton<GlacierWorkspaceGraphService>();
            appBuilder.Services.AddSingleton<GlacierRuntimeLauncherService>();
            appBuilder.Services.AddSingleton<StudioMediaClient>(sp =>
                new StudioMediaClient(
                    sp.GetRequiredService<IHttpClientFactory>().CreateClient("GlacierMedia"),
                    sp.GetRequiredService<GlacierStudioState>()));
            appBuilder.Services.AddSingleton<StudioSessionRecoveryService>(sp =>
                new StudioSessionRecoveryService(sp.GetRequiredService<GlacierStudioState>().ActiveWorkspaceRoot));
            appBuilder.Services.AddSingleton<StudioMemExSyncService>(sp =>
                new StudioMemExSyncService(
                    sp.GetRequiredService<IHttpClientFactory>().CreateClient("GlacierMemExSync"),
                    sp.GetRequiredService<StudioMemoryService>()));
            appBuilder.Services.AddSingleton<StudioFileToolExecutor>();
            appBuilder.Services.AddSingleton<GlacierAgentEngine>(sp =>
                new GlacierAgentEngine(
                    sp.GetRequiredService<IHttpClientFactory>().CreateClient("GlacierAgent"),
                    sp.GetRequiredService<GlacierStudioState>(),
                    sp.GetRequiredService<GlacierConsoleService>(),
                    sp.GetRequiredService<GlacierDocTreePreviewService>(),
                    sp.GetRequiredService<GlacierMcpManager>(),
                    sp.GetRequiredService<GlacierWorkspaceGraphService>(),
                    sp.GetRequiredService<GlacierRuntimeLauncherService>(),
                    sp.GetRequiredService<StudioFileToolExecutor>()));

            // Root Component
            appBuilder.RootComponents.Add<App>("#app");

            var app = appBuilder.Build();
            rootServices = app.Services;

            app.Services.GetRequiredService<GlacierFolderPickerService>()
                .SetNativePicker(initial =>
                    app.MainWindow.ShowOpenFolder(
                        title: "Select Project Folder",
                        defaultPath: !string.IsNullOrWhiteSpace(initial) && Directory.Exists(initial) ? initial : null,
                        multiSelect: false) is { Length: > 0 } folders
                        ? folders[0]
                        : null);

            // Native OS Desktop Window Configuration
            app.MainWindow
                .SetTitle("Glacier Studio")
                .SetUseOsDefaultSize(false)
                .SetSize(1480, 940)
                .SetMinSize(1080, 720)
                .Center()
                .RegisterWindowClosingHandler((_, _) =>
                {
                    DisposeServicesOnce(rootServices);
                    return false;
                });

            string appIconPath = Path.Combine(baseDir, "wwwroot", OperatingSystem.IsWindows() ? "app.ico" : "app-icon.png");
            if (File.Exists(appIconPath))
            {
                app.MainWindow.SetIconFile(appIconPath);
            }

            app.Run();
            return 0;
        }
        catch (Exception ex)
        {
            WriteCrashLogSafe(baseDir, "studio_crash.log", ex.ToString());
            throw;
        }
        finally
        {
            DisposeServicesOnce(rootServices);
        }
    }

    private static void DisposeServicesOnce(IServiceProvider? services)
    {
        if (services == null || Interlocked.Exchange(ref _servicesDisposed, 1) != 0)
            return;

        try
        {
            if (services is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Glacier.Studio] Service disposal warning: {ex.Message}");
        }
    }

    private static void SyncDebugWwwroot(string baseDir, string targetWwwroot)
    {
        try
        {
            string sourceWwwroot = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "wwwroot"));
            if (!Directory.Exists(sourceWwwroot))
                return;

            foreach (var file in Directory.GetFiles(sourceWwwroot, "*.*", SearchOption.AllDirectories))
            {
                try
                {
                    string relative = Path.GetRelativePath(sourceWwwroot, file);
                    string dest = Path.Combine(targetWwwroot, relative);
                    var srcInfo = new FileInfo(file);
                    var destInfo = new FileInfo(dest);
                    if (destInfo.Exists &&
                        srcInfo.Length == destInfo.Length &&
                        srcInfo.LastWriteTimeUtc <= destInfo.LastWriteTimeUtc)
                    {
                        continue;
                    }

                    string? destDir = Path.GetDirectoryName(dest);
                    if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                    {
                        Directory.CreateDirectory(destDir);
                    }
                    File.Copy(file, dest, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceWarning($"[Glacier.Studio] Skipped wwwroot sync for '{file}': {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"[Glacier.Studio] wwwroot sync failed: {ex.Message}");
        }
    }

    private static void WriteCrashLogSafe(string baseDir, string fileName, string details)
    {
        string entry = $"[{DateTime.UtcNow:O}]{Environment.NewLine}{details}{Environment.NewLine}{new string('-', 60)}{Environment.NewLine}";
        try
        {
            string localLogs = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GlacierStudio",
                "logs");
            Directory.CreateDirectory(localLogs);
            File.AppendAllText(Path.Combine(localLogs, fileName), entry);
            return;
        }
        catch
        {
            // Fall back to baseDir if LocalAppData is unavailable
        }

        try
        {
            File.AppendAllText(Path.Combine(baseDir, fileName), entry);
        }
        catch
        {
            // Never throw from crash logging
        }
    }
}
