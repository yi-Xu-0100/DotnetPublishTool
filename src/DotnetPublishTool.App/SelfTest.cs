using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DotnetPublishTool.App.Services;
using DotnetPublishTool.App.ViewModels;
using DotnetPublishTool.Core.Models;
using DotnetPublishTool.Core.Services;

namespace DotnetPublishTool.App;

/// <summary>
/// 无界面自检：加载真实 XAML（验证资源与控件），再驱动 ViewModel 完成一次真实发布（可选打包）。
/// 用法：DotnetPublishTool.exe --selftest --project &lt;项目&gt; --out &lt;输出目录&gt; [--zip] [--msi] [--msi-bump-version] [--msi-write-version-back] [--zip-mode ProjectNameVersion]
/// 渲染布局：--selftest --render &lt;png&gt; [--project &lt;项目&gt;] [--frontend &lt;前端目录&gt;] [--tab dotnet|frontend|updates]
/// </summary>
internal static class SelfTest
{
    internal static int WriteUpdateIdentity(string[] args)
    {
        var path = GetOption(args, "--print-update-identity");
        if (string.IsNullOrWhiteSpace(path)) return 2;
        try
        {
            var identity = UpdateIdentity.FromAssembly(typeof(App).Assembly);
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                version = identity.Version?.ToString(),
                channel = identity.Channel,
                rid = identity.Rid,
                variant = identity.Variant,
            }));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 2;
        }
    }

    public static int Run(string[] args)
    {
        var project = GetOption(args, "--project");
        var frontend = GetOption(args, "--frontend");
        var tab = GetOption(args, "--tab");
        var outputRoot = GetOption(args, "--out");
        var zipMode = GetOption(args, "--zip-mode");
        var renderPath = GetOption(args, "--render");
        var wantZip = args.Contains("--zip", StringComparer.OrdinalIgnoreCase);
        var wantMsi = args.Contains("--msi", StringComparer.OrdinalIgnoreCase);
        var wantBump = args.Contains("--msi-bump-version", StringComparer.OrdinalIgnoreCase);
        var wantWriteBack = args.Contains("--msi-write-version-back", StringComparer.OrdinalIgnoreCase);

        try
        {
            if (GetOption(args, "--native-update-fixture") is { } fixture)
                return RunNativeUpdateFixture(Path.GetFullPath(fixture), outputRoot ?? throw new ArgumentException("需要独立的测试根目录。"), GetOption(args, "--real-msi"), GetOption(args, "--variant"));
            if (GetOption(args, "--check-copied-msi-host") is { } copiedPayload)
                return CheckCopiedMsiHost(copiedPayload, outputRoot ?? throw new ArgumentException("需要独立的测试根目录。"));
            if (args.Contains("--check-stage-recovery", StringComparer.OrdinalIgnoreCase))
                return CheckCrashRecovery(outputRoot ?? throw new ArgumentException("需要独立的测试根目录。"));
            if (args.Contains("--check-update-settings", StringComparer.OrdinalIgnoreCase))
            {
                RunSettingsRegression(outputRoot ?? throw new ArgumentException("请通过 --out 指定独立的自检目录。"));
                return 0;
            }

            // 只渲染界面（不发布）：用于目视核对布局是否有控件没显示出来。
            if (!string.IsNullOrWhiteSpace(renderPath))
            {
                // 同样要清空同步上下文，否则 GetResult() 会与 Dispatcher 互相等待。
                var renderPrevious = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(null);
                try
                {
                    var renderDialogs = new SilentDialogService();
                    var renderSettings = new AppSettingsService(
                        Path.Combine(outputRoot ?? Path.GetTempPath(), "selftest-settings.json"));
                    var renderViewModel = AppServices.CreateMainViewModel(renderDialogs, renderSettings);
                    if (!string.IsNullOrWhiteSpace(outputRoot))
                    {
                        renderViewModel.OutputRoot = outputRoot!;
                    }

                    if (!string.IsNullOrWhiteSpace(project))
                    {
                        renderViewModel.LoadPathAsync(project!).GetAwaiter().GetResult();
                    }

                    if (!string.IsNullOrWhiteSpace(frontend))
                    {
                        renderViewModel.LoadFrontendProject(frontend!);
                    }

                    var tabIndex = tab?.ToLowerInvariant() switch { "frontend" or "2" => 1, "updates" or "3" => 2, _ => 0 };
                    RenderToPng(renderViewModel, renderPath!, 1240, 880, tabIndex);
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(renderPrevious);
                }

                Console.WriteLine("rendered: " + renderPath);
                return 0;
            }

            if (string.IsNullOrWhiteSpace(project))
            {
                Console.Error.WriteLine("缺少 --project 参数（渲染模式可用 --frontend）。");
                return 2;
            }

            // 1) 构造窗口以真实解析 XAML（StaticResource 缺失等问题会在此抛出）。
            var probe = new MainWindow();
            GC.KeepAlive(probe);

            // 2) 清除同步上下文，避免阻塞 UI 线程时与 Dispatcher 互相等待。
            var previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                var dialogs = new SilentDialogService();
                var settingsPath = Path.Combine(outputRoot ?? Path.GetTempPath(), "selftest-settings.json");
                var viewModel = AppServices.CreateMainViewModel(dialogs, new AppSettingsService(settingsPath));

                if (!string.IsNullOrWhiteSpace(outputRoot))
                {
                    viewModel.OutputRoot = outputRoot!;
                }

                viewModel.LoadPathAsync(project!).GetAwaiter().GetResult();

                var profileName = GetOption(args, "--profile");
                if (!string.IsNullOrWhiteSpace(profileName))
                {
                    var match = viewModel.Profiles.FirstOrDefault(
                        p => string.Equals(p.Name, profileName, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                    {
                        viewModel.SelectedProfile = match;
                    }
                }

                if (!string.IsNullOrWhiteSpace(zipMode) && Enum.TryParse<ZipNamingMode>(zipMode, ignoreCase: true, out var parsed))
                {
                    viewModel.ZipNamingMode = parsed;
                }

                viewModel.MakeZip = wantZip;
                viewModel.MakeMsi = wantMsi;
                viewModel.MsiAutoBumpVersion = wantBump;
                viewModel.MsiWriteVersionBack = wantWriteBack;

                var result = viewModel.PublishAsync().GetAwaiter().GetResult();
                var payload = JsonSerializer.Serialize(new
                {
                    success = result?.Success ?? false,
                    exitCode = result?.ExitCode ?? -1,
                    publishDirectory = result?.PublishDirectory,
                    profilePath = result?.ProfilePath,
                    zipPath = result?.ZipPath,
                    msiPath = result?.MsiPath,
                    msiError = result?.MsiError,
                    bumpedVersion = result?.BumpedVersion,
                    versionError = result?.VersionError,
                    projectVersion = viewModel.ProjectVersion,
                    fileCount = result?.FileCount ?? 0,
                    durationSeconds = Math.Round(result?.Duration.TotalSeconds ?? 0, 2),
                    error = result?.ErrorMessage,
                    dialogErrors = dialogs.Errors,
                    dialogInfos = dialogs.Infos,
                    integrity = ProcessIntegrity.Describe(ProcessIntegrity.GetCurrent()),
                    integrityTooLow = ProcessIntegrity.IsBelowMedium,
                    status = viewModel.StatusText,
                    recentProjects = viewModel.RecentProjects.Select(r => r.DisplayName).ToArray(),
                }, new JsonSerializerOptions { WriteIndented = true });

                // 结果写到「实际生效」的输出目录：输出根目录可能已被自动切换到可写位置。
                WriteResult(viewModel.OutputRoot, payload);
                Console.WriteLine(payload);
                return result?.Success == true ? 0 : 1;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
            }
        }
        catch (Exception ex)
        {
            WriteResult(outputRoot, ex.ToString());
            Console.Error.WriteLine(ex);
            return 2;
        }
    }

    /// <summary>把主界面内容离屏渲染成 PNG，用于目视核对。</summary>
    private static void RenderToPng(MainViewModel viewModel, string path, int width, int height, int tabIndex)
    {
        var window = new MainWindow { DataContext = viewModel };
        if (window.FindName("MainTabs") is TabControl tabs)
        {
            tabs.SelectedIndex = tabIndex;
        }

        if (window.Content is not FrameworkElement root)
        {
            throw new InvalidOperationException("窗口没有可渲染的内容。");
        }

        // An unshown Window may leave its child effectively invisible. Render the same content
        // in a detached root, preserving the Window's resources and inherited settings.
        window.Content = null;
        var surface = new Border
        {
            Background = window.Background,
            Resources = window.Resources,
            DataContext = viewModel,
            Child = root,
        };
        TextOptions.SetTextFormattingMode(surface, TextOptions.GetTextFormattingMode(window));
        TextElement.SetFontFamily(surface, window.FontFamily);
        TextElement.SetFontSize(surface, window.FontSize);
        surface.Measure(new Size(width, height));
        surface.Arrange(new Rect(0, 0, width, height));
        surface.UpdateLayout();

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(surface);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void RunSettingsRegression(string outputRoot)
    {
        var root = Path.Combine(Path.GetFullPath(outputRoot), "settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var frontend = Directory.CreateDirectory(Path.Combine(root, "frontend")).FullName;
        File.WriteAllText(Path.Combine(frontend, "package.json"), "{\"name\":\"fixture\",\"scripts\":{\"build\":\"fixture\"}}");
        var path = Path.Combine(root, "settings.json");
        var dialogs = new SilentDialogService();
        var service = new AppSettingsService(path);
        File.WriteAllText(path, "{\"SettingsVersion\":7,\"OutputRoot\":\"original\",\"MakeZipAfterPublish\":false,\"FrontendOptions\":{\"BuildArguments\":\"run original\"}}");
        MainViewModel Open() => AppServices.CreateMainViewModel(dialogs, new AppSettingsService(path));
        var vm = Open();
        Require(vm.CheckForUpdatesOnStartup && !vm.SuppressAutomaticUpdatePrompts && !vm.MakeZip, "v7 defaults / existing false");
        vm.CheckForUpdatesOnStartup = false;
        vm.SuppressAutomaticUpdatePrompts = true;
        vm.UpdateDetectionUrl = "https://mirror.example/releases/latest";
        vm.NewIgnoredVersion = "v2.0.0";
        vm.AddIgnoredVersionCommand.Execute(null);
        vm.OutputRoot = Path.Combine(root, "publish-output");
        vm.ClearRecentProjectsCommand.Execute(null);
        vm.LoadFrontendProject(frontend);
        vm.FrontendBuildArguments = "run first";
        vm.LoadFrontendProject(frontend);
        vm = Open();
        Require(!vm.CheckForUpdatesOnStartup && vm.SuppressAutomaticUpdatePrompts && vm.IgnoredUpdateVersions.SequenceEqual(new[] { "v2.0.0" })
            && vm.UpdateDetectionUrl == "https://mirror.example/releases/latest" && !vm.MakeZip
            && vm.OutputRoot == Path.Combine(root, "publish-output") && vm.FrontendBuildArguments == "run first", "update → publish → frontend → reopen");
        vm.LoadFrontendProject(frontend);
        vm.FrontendBuildArguments = "run second";
        vm.LoadFrontendProject(frontend);
        vm.MakeZip = true;
        vm.ClearRecentProjectsCommand.Execute(null);
        vm.SuppressAutomaticUpdatePrompts = false;
        vm.ResetUpdateUrlCommand.Execute(null);
        vm.SelectedIgnoredVersion = "v2.0.0";
        vm.RemoveIgnoredVersionCommand.Execute(null);
        vm.NewIgnoredVersion = "v3.0.0";
        vm.AddIgnoredVersionCommand.Execute(null);
        vm.ClearIgnoredVersionsCommand.Execute(null);
        vm = Open();
        Require(!vm.CheckForUpdatesOnStartup && !vm.SuppressAutomaticUpdatePrompts && vm.IgnoredUpdateVersions.Count == 0
            && vm.UpdateDetectionUrl == AppUpdateService.DefaultDetectionUrl && vm.MakeZip && vm.FrontendBuildArguments == "run second"
            && service.Load().LastFrontendProjectPath == frontend && dialogs.Errors.Count == 0,
            "frontend → publish → update → reopen");
        CheckInstallPreparation(root, Open);
        CheckUpdateWindowLifetime(vm);
        Require(UpdatePrompt.DownloadInstructions("msi").Contains("手动运行 MSI", StringComparison.Ordinal)
            && UpdatePrompt.DownloadInstructions("zip").Contains("自行解压 ZIP", StringComparison.Ordinal),
            "same-channel manual update instructions");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Require(!UpdatePrompt.OfferFolder(Path.Combine(root, "fixture.msi"), "msi", cancelled.Token),
            "cancelled MSI offer does not open any path");
        WriteResult(outputRoot, "[PASS] WPF settings interleaving, old defaults, false values and ignore edit commands"
            + Environment.NewLine + "[PASS] actual Window.Closing waits for cleanup and orders install commitment after confirmation and idle"
            + Environment.NewLine + "[PASS] native MSI launch selection, exit codes, lease, digest, same object and bounded stage recovery");
    }


    private static int RunNativeUpdateFixture(string fixture, string outputRoot, string? sourceMsi, string? variant)
    {
        var root = Directory.CreateDirectory(Path.GetFullPath(outputRoot)).FullName;
        Require(fixture.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && Path.GetFileName(fixture) == "FakeInstaller.exe", "native fixture must reside inside the isolated output root");
        using var store = UpdateStageStore.OpenFixture(root);
        var key = Guid.NewGuid();
        var original = Path.Combine(root, "original.msi");
        if (sourceMsi is null) File.WriteAllBytes(original, [0x42, 0x43, 0x44]);
        else File.Copy(sourceMsi, original, overwrite: false);
        string Digest(string file) { using var stream = File.OpenRead(file); return Convert.ToHexString(SHA256.HashData(stream)); }
        var hash = Digest(original);
        var version = new Version(1, 4, 8);
        string path;
        using (var stage = store.Create(key))
        {
            path = stage.Path;
            stage.CopyPackage(original, CancellationToken.None);
            if (sourceMsi is not null)
            {
                Reject<InvalidDataException>(() => WindowsUpdateInstaller.VerifyPayload(stage, new string('0', 64), version, "win-x64", variant!).Dispose(), "wrong digest is rejected at the production validation entry");
                Reject<InvalidDataException>(() => WindowsUpdateInstaller.VerifyPayload(stage, hash, version, "win-x64",
                    variant == "self-contained" ? "framework-dependent" : "self-contained").Dispose(), "wrong variant is rejected after actual CAB extraction");
                using (var waiting = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.ManualReset))
                {
                    _ = Task.Run(async () => { await Task.Delay(250); waiting.Set(); });
                    Reject<OperationCanceledException>(() => store.OpenWorkerStage(key, waiting).Dispose(), "an occupied stage lease prevents a second worker from reaching CAB validation");
                }
                using (var scratch = stage.LockScratch(out var alias))
                {
                    Reject<IOException>(() => stage.ValidateScratchAlias(scratch, Path.GetDirectoryName(alias)!), "wrong scratch directory object is rejected");
                    Reject<IOException>(() => Directory.Move(alias, alias + ".moved"), "CAB scratch directory resists rename while locked");
                    Reject<UnauthorizedAccessException>(() => Directory.SetLastWriteTimeUtc(alias, DateTime.UtcNow), "CAB scratch ACL denies attribute mutation");
                }
                Require(!Directory.EnumerateFileSystemEntries(stage.Scratch).Any(), "negative CAB probes leave no temporary output");
            }
            using var package = sourceMsi is null ? stage.OpenPackage(hash)
                : WindowsUpdateInstaller.VerifyPayload(stage, hash, version, "win-x64", variant!);
            File.WriteAllText(Path.Combine(root, "fixture-stage.txt"), stage.Path);
            var installerCalls = 0;
            var failure = WindowsUpdateInstaller.ApplyVerifiedStageUpdate(stage, package, hash,
                () => true, () => true, () => throw new InvalidOperationException("fixture failure must not reopen"),
                () => throw new InvalidOperationException("fixture failure must not reopen"),
                (start, locks) =>
                {
                    ++installerCalls;
                    Require(start.FileName == Path.Combine(Environment.SystemDirectory, "msiexec.exe"), "production native Installer executable selected");
                    // Only the final process image is substituted. The real CAB path and locked stage,
                    // post-confirmation verification and CreateProcessW call still execute.
                    start.FileName = fixture;
                    return WindowsUpdateInstaller.RunNativeInstaller(start, locks);
                });
            Require(installerCalls == 1 && failure?.Contains("73", StringComparison.Ordinal) == true
                && File.Exists(Path.Combine(stage.Scratch, "fixture-read.txt")), "mock Installer reads protected source at the real install boundary: " + failure);
            stage.MarkRetired();
        }
        _ = store.ReclaimBatches(DateTime.UtcNow).Sum();
        Require(!Directory.Exists(path) && Digest(original) == hash, "native launch cleanup preserves the original download");
        WriteResult(root, sourceMsi is null
            ? "[PASS] CreateProcessW received the protected objects, arguments and isolated environment"
            : $"[PASS] {variant} real MSI reached the native launch through the production locked CAB and committed update path");
        return 0;
    }

    private static int CheckCopiedMsiHost(string installedPayload, string outputRoot)
    {
        var directory = Directory.CreateDirectory(Path.GetFullPath(outputRoot)).FullName;
        using var store = UpdateStageStore.OpenFixture(directory);
        var key = Guid.NewGuid();
        using (var stage = store.Create(key))
        {
            stage.CopyWorker(installedPayload, CancellationToken.None);
            var expectedOutput = Path.Combine(directory, "copied-identity.json");
            if (File.Exists(expectedOutput)) throw new IOException("自检输出已存在，请使用新的隔离目录。");
            var start = WindowsUpdateInstaller.WorkerStart(stage);
            start.ArgumentList.Add("--print-update-identity");
            start.ArgumentList.Add(expectedOutput);
            using var worker = Process.Start(start) ?? throw new IOException("无法启动复制的应用载荷。");
            Require(worker.WaitForExit(30000) && worker.ExitCode == 0 && File.Exists(expectedOutput), "copied shipping app host starts from the staging volume path");
            using var identity = JsonDocument.Parse(File.ReadAllText(expectedOutput));
            Require(identity.RootElement.GetProperty("channel").GetString() == "msi", "copied app's real MSI channel");
        }
        store.Retire(key);
        WriteResult(directory, "[PASS] real shipping app host started from the protected stage with its original MSI identity");
        return 0;
    }

    private static int CheckCrashRecovery(string outputRoot)
    {
        var directory = Path.GetFullPath(outputRoot);
        var stage = File.ReadAllText(Path.Combine(directory, "fixture-stage.txt"));
        using var store = UpdateStageStore.OpenFixture(directory);
        _ = store.ReclaimBatches(DateTime.UtcNow.AddDays(2)).Sum();
        File.WriteAllText(Path.Combine(directory, "recovery-state.txt"), Directory.Exists(stage) ? "retained" : "removed");
        return 0;
    }

    private static void CheckRecoveryProgress(string parent, string original)
    {
        var fixture = Directory.CreateDirectory(Path.Combine(parent, "paging")).FullName;
        using var store = UpdateStageStore.OpenFixture(fixture);
        string expired;
        var key = Guid.ParseExact("ffffffffffffffffffffffffffffffff", "N");
        using (var stage = store.Create(key))
        {
            expired = stage.Path;
            stage.CopyPackage(original, CancellationToken.None);
        }
        var root = Path.GetDirectoryName(expired)!;
        var retained = new List<string>();
        for (var i = 0; i < 55; i++)
        {
            retained.Add(Directory.CreateDirectory(Path.Combine(root, $"other-{i:D3}")).FullName);
            retained.Add(Directory.CreateDirectory(Path.Combine(root, $"stage-{i:D32}")).FullName);
        }
        for (var i = 55; i < 110; i++)
        {
            var malformed = Guid.ParseExact(i.ToString("D32"), "N");
            string bad;
            using (var stage = store.Create(malformed)) bad = stage.Path;
            File.WriteAllText(Path.Combine(bad, "stage.lease"), "invalid");
            retained.Add(bad);
        }
        var activeKey = Guid.ParseExact("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", "N");
        string activePath;
        var later = DateTime.UtcNow.AddDays(2);
        using (var active = store.Create(activeKey))
        {
            activePath = active.Path;
            var order = Directory.EnumerateFileSystemEntries(root).ToArray();
            Require(Array.IndexOf(order, expired) >= 48 * 3, "valid expired candidate follows several full directory batches");
            using var scan = store.ReclaimBatches(later).GetEnumerator();
            Require(scan.MoveNext() && scan.Current == 48 && Directory.Exists(expired), "first recovery step is bounded");
            var seen = scan.Current;
            while (scan.MoveNext())
            {
                Require(scan.Current is > 0 and <= 48, "every recovery step is bounded");
                seen += scan.Current;
            }
            Require(seen == order.Length && !Directory.Exists(expired) && Directory.Exists(activePath), "scan advances beyond unrelated and bad markers and retains active lease");
            Require(store.ReclaimBatches(later).Sum() == order.Length - 1 && Directory.Exists(activePath), "repeated scan skips live stage consistently");
        }
        Require(store.ReclaimBatches(later).Sum() == retained.Count + 1 && !Directory.Exists(activePath)
            && retained.All(Directory.Exists) && File.Exists(original), "later scan reclaims released lease and preserves all unknown paths and the original");
    }

    private static void CheckInstallPreparation(string root, Func<MainViewModel> open)
    {
        var pkg = Path.Combine(root, "staged-test.msi");
        var bytes = new byte[] { 1, 2, 3, 4 };
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        File.WriteAllBytes(pkg, bytes);
        CheckRecoveryProgress(root, pkg);
        using (var store = UpdateStageStore.OpenFixture(root))
        {
            var key = Guid.NewGuid();
            string path;
            using (var stage = store.Create(key))
            {
                path = stage.Path;
                stage.CopyPackage(pkg, CancellationToken.None);
                using (var held = stage.OpenPackage(hash))
                {
                    using var reader = File.Open(stage.Package, FileMode.Open, FileAccess.Read, FileShare.Read);
                    Require(reader.ReadByte() == 1 && held.ReadByte() == 1, "verified MSI remains readable by another process");
                    stage.ValidatePackage(held);
                    Reject<UnauthorizedAccessException>(() => File.WriteAllBytes(stage.Package, [9]), "installer ACL denies package writing");
                    Reject<IOException>(() => File.Delete(stage.Package), "installer lease denies package removal");
                    Reject<IOException>(() => Directory.Move(path, path + ".moved"), "installer lease denies stage rename");
                    Reject<UnauthorizedAccessException>(() => Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow), "stage ACL denies the attribute access used to set a reparse point");
                    _ = store.ReclaimBatches(DateTime.UtcNow.AddDays(2)).Sum();
                    Require(Directory.Exists(path), "active stage resists expired recovery");
                }
                Reject<InvalidDataException>(() => stage.OpenPackage(new string('0', 64)).Dispose(), "bad package digest rejected");
            }
            _ = store.ReclaimBatches(DateTime.UtcNow).Sum();
            Require(Directory.Exists(path), "recent inactive stage retained");
            _ = store.ReclaimBatches(DateTime.UtcNow.AddDays(2)).Sum();
            Require(!Directory.Exists(path) && File.ReadAllBytes(pkg).SequenceEqual(bytes), "expired inactive stage removed and download unchanged");

            var retired = Guid.NewGuid();
            using (var stage = store.Create(retired)) { path = stage.Path; stage.MarkRetired(); }
            _ = store.ReclaimBatches(DateTime.UtcNow).Sum();
            Require(!Directory.Exists(path), "retired stages do not wait for the expiry period");

            var badKey = Guid.NewGuid();
            using (var bad = store.Create(badKey)) path = bad.Path;
            File.WriteAllText(Path.Combine(path, "stage.lease"), "bad marker");
            var unrelated = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "unrelated")).FullName;
            var unmarked = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "stage-" + Guid.NewGuid().ToString("N"))).FullName;
            var linkedKey = Guid.NewGuid();
            string linked;
            using (var stage = store.Create(linkedKey)) linked = stage.Path;
            var junction = Path.Combine(linked, "worker", "link");
            var command = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            {
                UseShellExecute = false,
                Arguments = "/d /c mklink /J \"" + junction + "\" \"" + unrelated + "\"",
            };
            using (var process = Process.Start(command)!)
            {
                process.WaitForExit();
                Require(process.ExitCode == 0, "isolated junction fixture created");
            }
            _ = store.ReclaimBatches(DateTime.UtcNow.AddDays(2)).Sum();
            Require(Directory.Exists(path) && Directory.Exists(unrelated) && Directory.Exists(unmarked)
                && Directory.Exists(linked) && File.GetAttributes(junction).HasFlag(FileAttributes.ReparsePoint),
                "invalid, unmarked, unrelated and linked entries retained");
        }

        foreach (var (code, expected) in new[] { (0, ""), (1223, "取消"), (1602, "取消"), (1618, "另一项"), (1641, "需要重启"), (3010, "需要重启"), (1603, "1603") })
        {
            var steps = new List<string>();
            var message = WindowsUpdateInstaller.ApplyCommittedUpdate(
                () => { steps.Add("exit"); return true; }, () => { steps.Add("verify"); return true; }, pkg, root,
                start =>
                {
                    Require(start.FileName == Path.Combine(Environment.SystemDirectory, "msiexec.exe")
                        && start.WorkingDirectory == Environment.SystemDirectory && !start.UseShellExecute && string.IsNullOrEmpty(start.Verb),
                        "production native system launch and original credentials");
                    Require(start.ArgumentList.SequenceEqual(new[] { "/i", pkg, "/norestart", "MSIRESTARTMANAGERCONTROL=Disable" })
                        && start.Environment.Keys.Order().SequenceEqual(new[] { "PATH", "SystemDrive", "SystemRoot", "TEMP", "TMP", "windir" }.Order()),
                        "production native arguments and isolated environment");
                    steps.Add("install");
                    return code;
                }, () => { steps.Add("identity"); return true; }, () => { steps.Add("reopen"); return true; });
            Require(code == 0 ? message is null && steps.SequenceEqual(new[] { "exit", "verify", "install", "identity", "reopen" })
                : message?.Contains(expected, StringComparison.Ordinal) == true && steps.SequenceEqual(new[] { "exit", "verify", "install" }),
                "native install result " + code);
        }
        Require(WindowsUpdateInstaller.ApplyCommittedUpdate(() => false, () => throw new Exception(), pkg, root,
            _ => throw new Exception(), () => throw new Exception(), () => throw new Exception()) is not null, "old app must first exit");
        Require(WindowsUpdateInstaller.ApplyCommittedUpdate(() => true, () => false, pkg, root,
            _ => throw new Exception(), () => throw new Exception(), () => throw new Exception()) is not null, "verification failure skips Installer");
        Require(WindowsUpdateInstaller.ApplyCommittedUpdate(() => true, () => true, pkg, root,
            _ => 0, () => false, () => throw new Exception()) is not null, "unverified target is not reopened");

        var vm = open();
        var busy = typeof(MainViewModel).GetProperty(nameof(MainViewModel.IsBusy))!;
        busy.SetValue(vm, true);
        var prepares = 0;
        var commits = 0;
        var cleanups = 0;
        using var cancelled = new CancellationTokenSource();
        Task<int> Prepare() { prepares++; return Task.FromResult(1); }
        ValueTask Cleanup(int _) { cleanups++; return ValueTask.CompletedTask; }
        void Commit(int _) { commits++; }
        vm.PrepareUpdateInstallAsync(0, CancellationToken.None, Prepare, Cleanup, Commit).GetAwaiter().GetResult();
        Require(prepares == 0 && commits == 0 && cleanups == 0, "busy app refuses confirmed MSI before launch");
        busy.SetValue(vm, false);
        vm.PrepareUpdateInstallAsync(0, cancelled.Token, () => { cancelled.Cancel(); return Prepare(); }, Cleanup, Commit).GetAwaiter().GetResult();
        Require(prepares == 1 && commits == 0 && cleanups == 1, "cancel between preparation and commit waits for cleanup and refuses install");
        vm.PrepareUpdateInstallAsync(9, CancellationToken.None, Prepare, Cleanup, Commit).GetAwaiter().GetResult();
        Require(prepares == 1 && commits == 0, "stale detection cannot authorize MSI");
        Require(!UpdatePrompt.OfferInstall(pkg, cancelled.Token), "cancelled MSI confirmation declines installation");

        var application = Application.Current;
        var mode = application.ShutdownMode;
        application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try
        {
            CheckInstallClose(commitFirst: false);
            CheckInstallClose(commitFirst: true);
        }
        finally { application.ShutdownMode = mode; }

        void CheckInstallClose(bool commitFirst)
        {
            var model = open();
            var window = new MainWindow { DataContext = model };
            App.AttachUpdateWindowLifetime(window, model);
            model.CloseForUpdate = window.Close;
            var frame = new DispatcherFrame();
            var prepared = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var committed = false;
            var cleanupStarted = false;
            var cleaned = false;
            var closed = false;
            window.Closed += (_, _) => { closed = true; frame.Continue = false; };
            var work = model.RunUpdateAsync((revision, token) => model.PrepareUpdateInstallAsync(revision, token,
                () => prepared.Task, async _ =>
                {
                    cleanupStarted = true;
                    await cleanupReleased.Task;
                    cleaned = true;
                }, _ => { committed = true; }));
            Require(!model.PublishCommand.CanExecute(null) && !model.PackageFrontendOnlyCommand.CanExecute(null),
                "publish and frontend entry points unavailable during handoff");
            if (!commitFirst) window.Close();
            prepared.SetResult(1);
            var spins = 0;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) =>
            {
                if (++spins == 500) { frame.Continue = false; return; }
                if (!cleanupStarted) return;
                if (commitFirst && !cleanupReleased.Task.IsCompleted) window.Close();
                Require(!closed && committed == commitFirst && !cleaned, "actual Closing waits for MSI cleanup; order determines commit");
                timer.Stop();
                cleanupReleased.SetResult();
            };
            timer.Start();
            try { Dispatcher.PushFrame(frame); }
            finally { timer.Stop(); }
            Require(closed && cleaned && committed == commitFirst && work.IsCompletedSuccessfully,
                "actual Closed follows handoff cleanup in both orderings");
        }
    }

    private static void Reject<TException>(Action act, string name) where TException : Exception
    {
        try { act(); }
        catch (TException) { return; }
        throw new InvalidOperationException("[FAIL] " + name);
    }

    private static void CheckUpdateWindowLifetime(MainViewModel vm)
    {
        var application = Application.Current;
        var previousShutdownMode = application.ShutdownMode;
        application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try
        {
            var window = new MainWindow { DataContext = vm };
            App.AttachUpdateWindowLifetime(window, vm);
            var frame = new DispatcherFrame();
            var closed = false;
            var cleanup = false;
            var cancelled = false;
            var lateOperations = 0;
            var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) =>
            {
                closed = true;
                frame.Continue = false;
            };
            var work = vm.RunUpdateAsync(async (_, token) =>
            {
                using var registration = token.Register(() => cancelled = true);
                try { await releaseCleanup.Task; token.ThrowIfCancellationRequested(); }
                finally { cleanup = true; }
            });
            Require(vm.CancelUpdateCommand.CanExecute(null), "active operation enables cancel");
            window.Close();
            window.Close();
            Require(cancelled && !closed && !cleanup && !window.IsEnabled, "first and repeated Close wait for cleanup while disabling the window");
            Require(!vm.CheckUpdatesCommand.CanExecute(null) && !vm.UpdateDownloadCommand.CanExecute(null)
                && !vm.CancelUpdateCommand.CanExecute(null) && !vm.OpenOfficialReleasesCommand.CanExecute(null),
                "close disarms update actions");
            vm.RunUpdateAsync((_, _) => { lateOperations++; return Task.CompletedTask; }).GetAwaiter().GetResult();
            Require(lateOperations == 0 && vm.StartAutomaticUpdateCheckAsync().IsCompletedSuccessfully,
                "late manual and queued startup operations do not run");

            var watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            watchdog.Tick += (_, _) => frame.Continue = false;
            watchdog.Start();
            try
            {
                releaseCleanup.SetResult();
                Dispatcher.PushFrame(frame);
            }
            finally { watchdog.Stop(); }
            Require(closed && cleanup && work.IsCompletedSuccessfully, "actual Closed follows cleanup");

            var idle = new MainWindow();
            var idleClosed = false;
            App.AttachUpdateWindowLifetime(idle, vm);
            idle.Closed += (_, _) => idleClosed = true;
            idle.Close();
            Require(idleClosed, "idle close does not schedule a second close");
        }
        finally { application.ShutdownMode = previousShutdownMode; }
    }

    private static void Require(bool result, string name)
    {
        if (!result) throw new InvalidOperationException("[FAIL] " + name);
    }

    private static void WriteResult(string? outputRoot, string payload)
    {
        try
        {
            var target = string.IsNullOrWhiteSpace(outputRoot) ? Path.GetTempPath() : outputRoot!;
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "selftest-result.txt"), payload);
        }
        catch
        {
            // 自检结果写文件失败不影响退出码。
        }
    }

    private static string? GetOption(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }
}
