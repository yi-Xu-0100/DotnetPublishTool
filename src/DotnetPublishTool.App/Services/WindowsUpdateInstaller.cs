using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows;
using DotnetPublishTool.Core.Services;
using Microsoft.Win32.SafeHandles;

namespace DotnetPublishTool.App.Services;

internal static class WindowsUpdateFiles
{
    private static readonly Guid Downloads = new("374DE290-123F-4565-9164-39C4925E467B");

    public static string GetDownloadsFolder()
    {
        var id = Downloads;
        Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var path));
        try { return Marshal.PtrToStringUni(path) ?? throw new IOException("无法取得 Windows 下载目录。"); }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    public static void ShowInExplorer(string path)
    {
        // A shell item is selected in its parent folder. No verb is invoked on the package or folder path.
        Marshal.ThrowExceptionForHR(SHParseDisplayName(path, IntPtr.Zero, out var item, 0, out _));
        try { Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0)); }
        finally { Marshal.FreeCoTaskMem(item); }
    }

    [DllImport("shell32.dll")]
    private static extern int SHParseDisplayName([MarshalAs(UnmanagedType.LPWStr)] string path,
        IntPtr bindContext, out IntPtr item, uint requestedAttributes, out uint attributes);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr item, uint count, IntPtr items, uint flags);

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid folderId, uint flags, IntPtr token, out IntPtr path);
}
internal static class WindowsUpdateInstaller
{
    internal const string WorkerSwitch = "--apply-official-update";
    internal const string ReopenSwitch = "--reopen-official-update";
    private const string Executable = "DotnetPublishTool.exe";
    private const string Payload = "DotnetPublishTool.dll";
    private static readonly UpdateIdentity Build = UpdateIdentity.FromAssembly(typeof(App).Assembly);
    private static readonly NLog.Logger Log = NLog.LogManager.GetCurrentClassLogger();

    private static string ProgramFiles => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static string InstalledExe => Path.Combine(ProgramFiles, "DotnetPublishTool", Executable);

    internal static string? GetUnavailableReason()
    {
        if (Build.Channel != "msi" || !Build.CanDownload || ProcessIntegrity.GetCurrent() != ProcessIntegrityLevel.Medium)
            return "仅原用户普通权限运行的正式 MSI 安装版支持应用内安装。";
        try
        {
            if (!SamePath(Environment.ProcessPath!, InstalledExe)) throw new IOException("当前程序不在正式 MSI 安装位置。");
            VerifyInstalledPath();
            _ = FindInstallation(Build.Version!);
            return null;
        }
        catch (Exception ex) { return "无法确认当前程序所属的官方 MSI 安装：" + ex.Message; }
    }

    internal static Task<PreparedInstall> PrepareAsync(VerifiedUpdate download, CancellationToken token) =>
        Task.Run(() => Prepare(download, token), token);

    private static PreparedInstall Prepare(VerifiedUpdate download, CancellationToken token)
    {
        var reason = GetUnavailableReason();
        if (reason is not null) throw new IOException(reason);
        var oldProduct = FindInstallation(Build.Version!);
        using var parent = Process.GetCurrentProcess();
        var key = Guid.NewGuid();
        var signals = new PreparedInstall(key);
        try
        {
            using var store = UpdateStageStore.OpenProduction();
            _ = ReclaimAfterCrashAsync();
            using (var stage = store.Create(key))
            {
                stage.CopyWorker(Path.GetDirectoryName(InstalledExe)!, token);
                stage.CopyPackage(download.Path, token);
                var start = WorkerStart(stage);
                foreach (var arg in new[] { WorkerSwitch, key.ToString("N"), parent.Id.ToString(CultureInfo.InvariantCulture),
                    parent.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture), download.Version.ToString(),
                    oldProduct, download.Sha256, download.Path }) start.ArgumentList.Add(arg);
                token.ThrowIfCancellationRequested();
                signals.Worker = Process.Start(start) ?? throw new IOException("未能启动更新交接进程。");
                stage.ReleaseLeaseToWorker();
            }
            var clock = Stopwatch.StartNew();
            while (!signals.Ready.WaitOne(100))
            {
                token.ThrowIfCancellationRequested();
                if (signals.Worker.HasExited || clock.Elapsed > TimeSpan.FromMinutes(2))
                    throw new IOException("更新交接未就绪。软件会保持打开，可从下载目录手动安装。");
            }
            token.ThrowIfCancellationRequested();
            return signals;
        }
        catch
        {
            signals.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    internal sealed class PreparedInstall : IAsyncDisposable
    {
        private readonly Dictionary<string, EventWaitHandle> _events = new(StringComparer.Ordinal);
        private readonly Guid _key;
        private bool _committed;
        internal Process? Worker { get; set; }

        internal PreparedInstall(Guid key)
        {
            _key = key;
            var security = new EventWaitHandleSecurity();
            using var identity = WindowsIdentity.GetCurrent();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new EventWaitHandleAccessRule(identity.User!, EventWaitHandleRights.FullControl, AccessControlType.Allow));
            try
            {
                foreach (var state in new[] { "ready", "commit", "cancel", "reopened" })
                {
                    var handle = EventWaitHandleAcl.Create(false, EventResetMode.ManualReset, EventName(key, state), out var created, security);
                    _events.Add(state, handle);
                    if (!created) throw new IOException("更新交接信号已存在。");
                }
            }
            catch
            {
                foreach (var handle in _events.Values) handle.Dispose();
                throw;
            }
        }

        internal EventWaitHandle Ready => _events["ready"];

        internal void Commit()
        {
            if (!Ready.WaitOne(0) || Worker is null || Worker.HasExited || !_events["commit"].Set())
                throw new IOException("交接未收到安装提交。可稍后重试或手动安装。");
            _committed = true;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_committed) return;
                _events["cancel"].Set();
                if (Worker is { } worker)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    try { await worker.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; } // Leave a live lease for later reclamation.
                }
                TryRetireStage(_key);
            }
            finally
            {
                Worker?.Dispose();
                foreach (var handle in _events.Values) handle.Dispose();
            }
        }
    }

    internal static int RunWorker(string[] args)
    {
        var committed = false;
        var original = args.Length == 8 ? args[7] : "Windows 的下载目录";
        try
        {
            if (args.Length != 8 || !Guid.TryParseExact(args[1], "N", out var key) || !int.TryParse(args[2], out var pid)
                || !long.TryParse(args[3], out var created) || !UpdateIdentity.TryParseVersion(args[4], out var target)
                || !Guid.TryParse(args[5], out _) || args[6].Length != 64 || !args[6].All(Uri.IsHexDigit)
                || Build.Channel != "msi" || Build.Version is null || target <= Build.Version
                || ProcessIntegrity.GetCurrent() != ProcessIntegrityLevel.Medium) return 2;

            using var ready = EventWaitHandle.OpenExisting(EventName(key, "ready"));
            using var commit = EventWaitHandle.OpenExisting(EventName(key, "commit"));
            using var cancel = EventWaitHandle.OpenExisting(EventName(key, "cancel"));
            using var reopened = EventWaitHandle.OpenExisting(EventName(key, "reopened"));
            using var old = GetBoundProcess(pid, created);
            using var store = UpdateStageStore.OpenProduction();
            using var stage = store.OpenWorkerStage(key, cancel);
            stage.RetireOnDispose = true;
            if (!UpdateStageStore.SameObject(Environment.ProcessPath!, Path.Combine(stage.Path, UpdateStageStore.WorkerDirectory, Executable)))
                throw new IOException("更新交接程序路径不匹配。");
            if (FindInstallation(Build.Version) != args[5]) throw new IOException("官方 MSI 注册在交接期间已变更。");
            using var cancelled = new CancellationTokenSource();
            var registration = ThreadPool.RegisterWaitForSingleObject(cancel, (_, _) =>
            {
                try { cancelled.Cancel(); } catch (ObjectDisposedException) { }
            }, null, Timeout.Infinite, executeOnlyOnce: true);
            string officialHash;
            try
            {
                using var service = AppUpdateService.CreateDefault();
                officialHash = service.GetOfficialPackageHashAsync(target, Build, cancelled.Token).GetAwaiter().GetResult();
            }
            finally { registration.Unregister(null); }
            if (cancel.WaitOne(0)) return 2;
            if (!officialHash.Equals(args[6], StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("当前官方 SHA-256 与用户确认时不同，请重新检测。");
            using var package = VerifyPayload(stage, officialHash, target, Build.Rid!, Build.Variant!);
            if (cancel.WaitOne(0)) return 2;
            ready.Set();
            if (WaitHandle.WaitAny([cancel, commit, old.WaitHandle], TimeSpan.FromSeconds(45)) != 1)
                return 2;
            committed = true;

            var failure = ApplyVerifiedStageUpdate(stage, package, officialHash,
                () => old.WaitForExit(TimeSpan.FromSeconds(45)) && !cancel.WaitOne(0),
                () =>
                {
                    VerifyInstalledPath();
                    return FindInstallation(Build.Version) == args[5];
                },
                () => FindInstallation(target) != args[5] && VerifyTargetPayload(target, Build.Rid!, Build.Variant!),
                () => Reopen(key, args[5], target, reopened), RunNativeInstaller);
            if (failure is null) return 0;
            Report(failure, original);
            return 1;
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "MSI 更新交接未完成");
            if (committed) Report(ex.Message, original);
            return 2;
        }
    }

    internal static string? ApplyCommittedUpdate(Func<bool> oldExited, Func<bool> verified, string package, string scratch,
        Func<ProcessStartInfo, int> install, Func<bool> targetVerified, Func<bool> reopen)
    {
        if (!oldExited()) return "旧实例尚未退出，未启动安装。";
        if (!verified()) return "安装文件或当前 MSI 注册无法复核，未启动安装。";
        var code = install(InstallerStart(package, scratch));
        if (code != 0) return code switch
        {
            1223 or 1602 => "已取消授权或 Windows Installer。可稍后重试。",
            1618 => "Windows Installer 正在执行另一项安装。请稍后重试。",
            1641 or 3010 => "Windows Installer 报告需要重启 Windows。请保存工作后自行处理系统重启。",
            _ => $"Windows Installer 返回错误 {code}。可稍后重试。",
        };
        if (!targetVerified() || !reopen()) return "安装完成，但无法确认并重开目标版本。请从开始菜单核对。";
        return null;
    }

    internal static string? ApplyVerifiedStageUpdate(UpdateStageStore.Stage stage, FileStream package, string hash,
        Func<bool> oldExited, Func<bool> registrationMatches, Func<bool> targetVerified, Func<bool> reopen,
        Func<ProcessStartInfo, IReadOnlyList<SafeFileHandle>, int> install)
    {
        return ApplyCommittedUpdate(oldExited, () =>
        {
            stage.ValidatePackage(package);
            RecheckDigest(package, hash);
            return registrationMatches();
        }, stage.Package, stage.Scratch,
            start => install(start, [stage.RootHandle, stage.DirectoryHandle, stage.LeaseHandle, package.SafeFileHandle]),
            targetVerified, reopen);
    }

    // The explicit list keeps the four read/path/lease locks alive in the native client even if the worker
    // crashes. It also keeps every unrelated handle, including WPF and event handles, in the worker.
    internal static int RunNativeInstaller(ProcessStartInfo start, IReadOnlyList<SafeFileHandle> locks)
    {
        if (start.UseShellExecute || !Path.IsPathFullyQualified(start.FileName) || locks.Count != 4)
            throw new InvalidOperationException("Windows Installer 启动条件无效。");
        var command = new StringBuilder(QuoteNativeArgument(start.FileName));
        foreach (var argument in start.ArgumentList) command.Append(' ').Append(QuoteNativeArgument(argument));
        var environment = string.Join('\0', start.Environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => pair.Key + "=" + pair.Value)) + "\0\0";
        var duplicates = new SafeFileHandle?[locks.Count];
        var attributes = IntPtr.Zero;
        var handleList = IntPtr.Zero;
        var environmentBlock = IntPtr.Zero;
        var initialized = false;
        try
        {
            for (var i = 0; i < locks.Count; i++)
            {
                var process = GetCurrentProcess();
                if (!DuplicateHandle(process, locks[i], process, out var duplicate, 0, true, 2))
                {
                    var error = Marshal.GetLastWin32Error();
                    duplicate.Dispose();
                    throw new Win32Exception(error);
                }
                duplicates[i] = duplicate;
            }
            nuint bytes = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref bytes);
            if (bytes == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            attributes = Marshal.AllocHGlobal(checked((nint)bytes));
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref bytes)) throw new Win32Exception(Marshal.GetLastWin32Error());
            initialized = true;
            handleList = Marshal.AllocHGlobal(locks.Count * IntPtr.Size);
            for (var i = 0; i < duplicates.Length; i++) Marshal.WriteIntPtr(handleList, i * IntPtr.Size, duplicates[i]!.DangerousGetHandle());
            const uint handleListAttribute = 0x00020002;
            if (!UpdateProcThreadAttribute(attributes, 0, handleListAttribute, handleList, (nuint)(locks.Count * IntPtr.Size), IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            environmentBlock = Marshal.StringToHGlobalUni(environment);
            var startup = new StartupInfoEx { Size = Marshal.SizeOf<StartupInfoEx>(), Attributes = attributes };
            const uint extendedStartupWithUnicodeEnvironment = 0x00080400;
            if (!CreateProcess(start.FileName, command, IntPtr.Zero, IntPtr.Zero, true, extendedStartupWithUnicodeEnvironment,
                    environmentBlock, start.WorkingDirectory, ref startup, out var child))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            using var thread = new SafeFileHandle(child.Thread, ownsHandle: true);
            using var nativeProcess = new SafeFileHandle(child.Process, ownsHandle: true);
            if (WaitForSingleObject(nativeProcess, uint.MaxValue) != 0 || !GetExitCodeProcess(nativeProcess, out var result))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return unchecked((int)result);
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(environmentBlock);
            Marshal.FreeHGlobal(handleList);
            Marshal.FreeHGlobal(attributes);
            foreach (var handle in duplicates) handle?.Dispose();
        }
    }

    private static string QuoteNativeArgument(string value)
    {
        // All production arguments are known switches or canonical filesystem names without quotes or trailing separators.
        if (value.Contains('"') || value.EndsWith('\\')) throw new IOException("安装参数包含不支持的字符。");
        return '"' + value + '"';
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        internal int Size;
        internal IntPtr Reserved;
        internal IntPtr Desktop;
        internal IntPtr Title;
        internal uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        internal ushort ShowWindow, ReservedSize;
        internal IntPtr ReservedBytes, StandardInput, StandardOutput, StandardError;
        internal IntPtr Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ProcessInformation(IntPtr Process, IntPtr Thread, uint ProcessId, uint ThreadId);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr process, SafeFileHandle source, IntPtr target, out SafeFileHandle duplicate,
        uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr attributes, int count, uint flags, ref nuint bytes);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr attributes, uint flags, nuint attribute, IntPtr value,
        nuint size, IntPtr previous, IntPtr returnedSize);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr attributes);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string application, StringBuilder command, IntPtr security, IntPtr threadSecurity,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, IntPtr environment, string workingDirectory, ref StartupInfoEx startup, out ProcessInformation result);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle process, uint milliseconds);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint exitCode);

    internal static ProcessStartInfo InstallerStart(string package, string scratch)
    {
        var system = Environment.SystemDirectory;
        var exe = Path.Combine(system, "msiexec.exe");
        UpdateStageStore.VerifySystemExecutable(exe);
        var start = IsolatedStart(exe, system);
        start.Environment["TEMP"] = scratch;
        start.Environment["TMP"] = scratch;
        foreach (var arg in new[] { "/i", package, "/norestart", "MSIRESTARTMANAGERCONTROL=Disable" })
            start.ArgumentList.Add(arg);
        return start;
    }

    internal static ProcessStartInfo WorkerStart(UpdateStageStore.Stage stage)
    {
        var path = Path.Combine(stage.Path, UpdateStageStore.WorkerDirectory, Executable);
        var start = IsolatedStart(UpdateStageStore.WorkerImagePath(path), Environment.SystemDirectory);
        start.Environment["TEMP"] = stage.Scratch;
        start.Environment["TMP"] = stage.Scratch;
        start.Environment["DOTNET_ROOT_X64"] = Path.Combine(ProgramFiles, "dotnet");
        return start;
    }

    private static ProcessStartInfo IsolatedStart(string exe, string workingDirectory)
    {
        var system = Environment.SystemDirectory;
        var windows = Path.GetDirectoryName(system)!;
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = workingDirectory };
        start.Environment.Clear();
        start.Environment["SystemRoot"] = windows;
        start.Environment["windir"] = windows;
        start.Environment["SystemDrive"] = Path.GetPathRoot(windows)!.TrimEnd('\\');
        start.Environment["PATH"] = system + ";" + windows;
        return start;
    }

    private static bool VerifyTargetPayload(Version target, string rid, string variant)
    {
        VerifyInstalledPath();
        using var module = File.OpenRead(Path.Combine(Path.GetDirectoryName(InstalledExe)!, Payload));
        var identity = UpdateIdentity.FromAssemblyStream(module);
        return identity.Version == target && identity.Channel == "msi" && identity.Rid == rid && identity.Variant == variant;
    }

    private static bool Reopen(Guid key, string oldProduct, Version target, EventWaitHandle reopened)
    {
        if (ProcessIntegrity.GetCurrent() != ProcessIntegrityLevel.Medium) return false;
        var start = new ProcessStartInfo(InstalledExe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(InstalledExe)! };
        foreach (var arg in new[] { ReopenSwitch, target.ToString(), oldProduct, Build.Rid!, Build.Variant!, key.ToString("N") })
            start.ArgumentList.Add(arg);
        using var app = Process.Start(start);
        var clock = Stopwatch.StartNew();
        while (app is { HasExited: false } && clock.Elapsed < TimeSpan.FromSeconds(30))
            if (reopened.WaitOne(100)) return true;
        return reopened.WaitOne(0);
    }

    internal static bool CanReopen(string[] args)
    {
        try
        {
            if (args.Length != 6 || !Guid.TryParseExact(args[5], "N", out var key) || !Guid.TryParse(args[2], out _)
                || !UpdateIdentity.TryParseVersion(args[1], out var target) || !SamePath(Environment.ProcessPath!, InstalledExe)
                || ProcessIntegrity.GetCurrent() != ProcessIntegrityLevel.Medium || Build.Version != target || Build.Channel != "msi"
                || Build.Rid != args[3] || Build.Variant != args[4]) return false;
            using var signal = EventWaitHandle.OpenExisting(EventName(key, "reopened"));
            return FindInstallation(target) != args[2] && VerifyTargetPayload(target, args[3], args[4]);
        }
        catch (Exception) { return false; }
    }

    internal static void SignalReopened(string key)
    {
        try
        {
            using var signal = EventWaitHandle.OpenExisting(EventName(Guid.ParseExact(key, "N"), "reopened"));
            signal.Set();
        }
        catch (WaitHandleCannotBeOpenedException) { }
    }

    private static int _reclaimRunning;

    internal static async Task ReclaimAfterCrashAsync()
    {
        if (Build.Channel != "msi" || ProcessIntegrity.GetCurrent() != ProcessIntegrityLevel.Medium
            || Interlocked.Exchange(ref _reclaimRunning, 1) != 0) return;
        try
        {
            using var store = UpdateStageStore.OpenProduction();
            foreach (var _ in store.ReclaimBatches(DateTime.UtcNow))
                await Task.Delay(50).ConfigureAwait(false);
        }
        catch (Exception ex) { Log.Warn(ex, "清理遗留更新暂存失败"); }
        finally { Volatile.Write(ref _reclaimRunning, 0); }
    }

    private static void TryRetireStage(Guid key)
    {
        try { using var store = UpdateStageStore.OpenProduction(); store.Retire(key); }
        catch (Exception ex) { Log.Warn(ex, "清理取消的更新暂存失败"); }
    }

    private static string EventName(Guid key, string state) => $@"Local\DotnetPublishTool-Update-{key:N}-{state}";

    internal static void RecheckDigest(FileStream stream, string hash)
    {
        stream.Position = 0;
        if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("安装前 SHA-256 复核未通过。");
        stream.Position = 0;
    }

    internal static FileStream VerifyPayload(UpdateStageStore.Stage stage, string hash, Version version, string rid, string variant)
    {
        var package = stage.OpenPackage(hash);
        try
        {
            using var scratch = stage.LockScratch(out var cabinetScratch);
            UpdateStageStore.VerifySystemExecutable(Path.Combine(Environment.SystemDirectory, "expand.exe"));
            var payload = MsiPackageBuilder.ReadReleasePayloadIdentity(stage.Package, stage.Scratch, cabinetScratch);
            stage.ValidateScratchAlias(scratch, cabinetScratch);
            if (payload.Version != version || payload.Channel != "msi" || payload.Rid != rid || payload.Variant != variant)
                throw new InvalidDataException("MSI 内的应用版本或发行变体不匹配。");
            stage.ValidatePackage(package);
            return package;
        }
        catch { package.Dispose(); throw; }
    }

    private static void Report(string message, string original) => MessageBox.Show(message + Environment.NewLine + "已校验的下载原件：" + original,
        "DotnetPublishTool 更新", MessageBoxButton.OK, MessageBoxImage.Warning);

    private sealed class BoundProcess : IDisposable
    {
        private readonly Process _process;
        internal readonly WaitHandle WaitHandle = new ProcessWaitHandle();
        private sealed class ProcessWaitHandle : WaitHandle { }

        internal BoundProcess(Process process)
        {
            _process = process;
            WaitHandle.SafeWaitHandle = new SafeWaitHandle(process.Handle, ownsHandle: false);
        }
        internal bool WaitForExit(TimeSpan timeout) => WaitHandle.WaitOne(timeout);
        public void Dispose() { WaitHandle.Dispose(); _process.Dispose(); }
    }

    private static BoundProcess GetBoundProcess(int pid, long started)
    {
        var process = Process.GetProcessById(pid);
        try
        {
            _ = process.Handle;
            if (process.StartTime.ToUniversalTime().Ticks != started || !SamePath(process.MainModule!.FileName, InstalledExe))
                throw new IOException("旧实例身份不匹配。");
            return new BoundProcess(process);
        }
        catch { process.Dispose(); throw; }
    }

    private static string FindInstallation(Version version)
    {
        var product = new StringBuilder(39);
        if (MsiEnumRelatedProducts(MsiPackageBuilder.OfficialToolUpgradeCode, 0, 0, product) != 0
            || MsiEnumRelatedProducts(MsiPackageBuilder.OfficialToolUpgradeCode, 0, 1, new StringBuilder(39)) != 259)
            throw new IOException("Windows Installer 未找到唯一的官方 MSI 系列产品。");
        var code = product.ToString();
        var property = new StringBuilder(64);
        uint size = (uint)property.Capacity;
        if (MsiGetProductInfoEx(code, null, 4, "VersionString", property, ref size) != 0 || property.ToString() != version.ToString())
            throw new IOException("MSI 注册版本与应用版本不一致。");
        var path = new StringBuilder(32768);
        size = (uint)path.Capacity;
        if (MsiGetComponentPathEx(code, MsiPackageBuilder.OfficialToolExecutableComponent, null, 4, path, ref size) != 3
            || !SamePath(path.ToString(), InstalledExe))
            throw new IOException("MSI 注册程序组件路径不匹配。");
        return code;
    }

    private static void VerifyInstalledPath()
    {
        if (!Environment.Is64BitProcess) throw new IOException("应用内安装要求 x64 运行环境。");
        UpdateStageStore.VerifySystemDirectoryChain(Path.GetDirectoryName(InstalledExe)!);
        UpdateStageStore.VerifySystemExecutable(InstalledExe);
        UpdateStageStore.VerifySystemExecutable(Path.Combine(Path.GetDirectoryName(InstalledExe)!, Payload));
    }

    private static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    [DllImport("msi.dll", EntryPoint = "MsiEnumRelatedProductsW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiEnumRelatedProducts(string upgradeCode, uint reserved, uint index, StringBuilder productCode);

    [DllImport("msi.dll", EntryPoint = "MsiGetProductInfoExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiGetProductInfoEx(string product, string? user, uint context, string property, StringBuilder value, ref uint size);

    [DllImport("msi.dll", EntryPoint = "MsiGetComponentPathExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MsiGetComponentPathEx(string product, string component, string? user, uint context, StringBuilder path, ref uint size);
}

internal sealed class UpdateStageStore : IDisposable
{
    internal const string WorkerDirectory = "worker";
    private const string ScratchDirectory = "scratch";
    private const string PackageFile = "update.msi";
    private const string LeaseFile = "stage.lease";
    private const string Prefix = "stage-";
    private const string StorePrefix = ".dptu1-";
    private const uint Read = 0x80000000;
    private const uint Delete = 0x00010000;
    private const uint ReadShare = 1;
    private const uint OpenExisting = 3;
    // This mask admits ordinary reads, traversal and deletion of the object by its creator.
    // It excludes WRITE_ATTRIBUTES, WRITE_DAC and WRITE_OWNER. OWNER RIGHTS suppresses the
    // implicit owner grant of WRITE_DAC, independently of the current user's group memberships.
    private const int DirectoryRights = 0x001300AF;
    private const int FileRights = 0x00130089;
    private const int MarkerRights = 0x0013019F;
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdminSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier TrustedInstallerSid = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
    private readonly SafeFileHandle _rootHandle;
    private readonly SecurityIdentifier _user;
    private readonly string _rootPath;

    private UpdateStageStore(string parent, SecurityIdentifier user)
    {
        _user = user;
        _rootPath = Path.Combine(parent, StorePrefix + user.Value);
        using var parentHandle = OpenChecked(parent, directory: true, Read, ReadShare);
        var expected = Security("D:P", DirectoryRights, includeInstaller: true);
        CreateDirectoryWithSecurity(_rootPath, expected, alreadyExistsOk: true);
        _rootHandle = OpenChecked(_rootPath, directory: true, Read, ReadShare);
        try
        {
            RequireAcl(_rootHandle, expected);
            RequireDirectChild(parentHandle, _rootHandle, Path.GetFileName(_rootPath));
        }
        catch { _rootHandle.Dispose(); throw; }
    }

    internal static UpdateStageStore OpenProduction()
    {
        var system = Environment.SystemDirectory;
        var drive = Path.GetPathRoot(system)!;
        var local = new DriveInfo(drive);
        if (!Environment.Is64BitProcess || local.DriveType != DriveType.Fixed || local.DriveFormat != "NTFS")
            throw new IOException("应用内安装需要固定本地 NTFS 卷。");
        using var volume = OpenChecked(drive, directory: true, Read, ReadShare);
        RequireSystemAcl(volume, allowRootCreate: true);
        using var user = WindowsIdentity.GetCurrent();
        return new UpdateStageStore(VolumePath(volume), user.User!);
    }

    internal static UpdateStageStore OpenFixture(string parent)
    {
        using var user = WindowsIdentity.GetCurrent();
        using var dir = OpenChecked(parent, directory: true, Read, ReadShare);
        return new UpdateStageStore(VolumePath(dir), user.User!);
    }

    internal Stage Create(Guid key)
    {
        var path = StagePath(key);
        CreateDirectoryWithSecurity(path, Security("D:P", DirectoryRights, includeInstaller: true), alreadyExistsOk: false);
        var stage = OpenStage(key);
        try
        {
            stage.Initialize();
            return stage;
        }
        catch { stage.Dispose(); throw; }
    }

    internal Stage OpenWorkerStage(Guid key, WaitHandle cancel)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (cancel.WaitOne(0)) throw new OperationCanceledException();
            var stage = OpenStage(key);
            try { stage.AcquireLease(); return stage; }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 32 && clock.Elapsed < TimeSpan.FromSeconds(20))
            {
                stage.Dispose();
                if (cancel.WaitOne(100)) throw new OperationCanceledException();
            }
            catch { stage.Dispose(); throw; }
        }
    }

    private Stage OpenStage(Guid key)
    {
        var path = StagePath(key);
        var directory = OpenChecked(path, directory: true, Read, ReadShare);
        try
        {
            RequireAcl(directory, Security("D:P", DirectoryRights, includeInstaller: true));
            RequireDirectChild(_rootHandle, directory, Path.GetFileName(path));
            return new Stage(this, key, directory, path);
        }
        catch { directory.Dispose(); throw; }
    }

    internal const int ReclaimBatchLimit = 48;

    // Keep one enumeration open across batches. Unknown or locked entries consume budget
    // without preventing later entries from being visited in the same background scan.
    internal IEnumerable<int> ReclaimBatches(DateTime utcNow)
    {
        var cutoff = utcNow.AddHours(-24);
        var scanned = 0;
        foreach (var path in Directory.EnumerateFileSystemEntries(_rootPath))
        {
            var name = Path.GetFileName(path);
            if (name.StartsWith(Prefix, StringComparison.Ordinal)
                && Guid.TryParseExact(name.AsSpan(Prefix.Length), "N", out var key))
                TryReclaim(key, cutoff);
            if (++scanned != ReclaimBatchLimit) continue;
            yield return scanned;
            scanned = 0;
        }
        if (scanned != 0) yield return scanned;
    }

    internal void Retire(Guid key) => TryReclaim(key, DateTime.MaxValue);

    private void TryReclaim(Guid key, DateTime cutoff)
    {
        var path = StagePath(key);
        try
        {
            using var directory = OpenChecked(path, directory: true, Read | Delete, ReadShare);
            RequireAcl(directory, Security("D:P", DirectoryRights, includeInstaller: true));
            RequireDirectChild(_rootHandle, directory, Path.GetFileName(path));
            using var leaseHandle = OpenChecked(Path.Combine(path, LeaseFile), directory: false, Read | Delete, 0);
            RequireAcl(leaseHandle, Security("D:P", MarkerRights, includeInstaller: false));
            RequireDirectChild(directory, leaseHandle, LeaseFile);
            using var lease = new FileStream(leaseHandle, FileAccess.Read);
            if (!TryReadMarker(lease, key, out var created, out var retired) || (!retired && created >= cutoff)) return;
            var children = new List<SafeFileHandle>();
            try
            {
                LockCleanupChildren(path, directory, children, top: true);
                foreach (var child in children) MarkForDeletion(child);
                MarkForDeletion(leaseHandle);
                // For a directory, Windows requires its child deletion handles to close first.
                lease.Dispose();
                MarkForDeletion(directory);
            }
            finally { foreach (var child in children) child.Dispose(); }
        }
        catch (Win32Exception) { } // Missing, occupied or untrusted objects stay in place.
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void LockCleanupChildren(string path, SafeFileHandle parent, List<SafeFileHandle> children, bool top, int depth = 0)
    {
        if (depth > 8) throw new IOException("更新暂存子目录层级超过回收限额。");
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            if (children.Count >= 1024) throw new IOException("更新暂存内容超过回收限额。");
            var name = Path.GetFileName(entry);
            if (top && name == LeaseFile) continue;
            var isDirectory = (File.GetAttributes(entry) & FileAttributes.Directory) != 0;
            if (top && (isDirectory ? name is not (WorkerDirectory or ScratchDirectory) : name != PackageFile))
                throw new IOException("更新暂存含未知入口。");

            var child = OpenChecked(entry, isDirectory, Read | Delete, ReadShare);
            try
            {
                RequireDirectChild(parent, child, name);
                if (!Owner(child).Equals(_user)) throw new IOException("更新暂存文件所有者不匹配。");
                if (top && name == PackageFile) RequireAcl(child, Security("D:P", FileRights, includeInstaller: true));
                if (isDirectory) LockCleanupChildren(entry, child, children, top: false, depth + 1);
                children.Add(child);
            }
            catch { child.Dispose(); throw; }
        }
    }

    public void Dispose() => _rootHandle.Dispose();

    private string StagePath(Guid key) => Path.Combine(_rootPath, Prefix + key.ToString("N"));

    private RawSecurityDescriptor Security(string dacl, int ownerMask, bool includeInstaller)
    {
        // The caller has explicit rights only. System and alternate administrators need read/traverse
        // to install when the native service uses an administrator credential from another account.
        var read = includeInstaller ? "(A;;GRGX;;;SY)(A;;GRGX;;;BA)" : "";
        return new RawSecurityDescriptor($"O:{_user.Value}{dacl}(A;;RC;;;OW)(A;;0x{ownerMask:X8};;;{_user.Value}){read}");
    }

    private string MarkerPrefix(Guid key) => $"DotnetPublishTool MSI stage v1\n{_user.Value}\n{key:N}\n";

    private bool TryReadMarker(Stream lease, Guid key, out DateTime created, out bool retired)
    {
        created = default;
        retired = false;
        if (lease.Length is <= 0 or > 256) return false;
        lease.Position = 0;
        Span<byte> bytes = stackalloc byte[(int)lease.Length];
        lease.ReadExactly(bytes);
        var text = Encoding.UTF8.GetString(bytes);
        const string retiredMarker = "\nretired";
        retired = text.EndsWith(retiredMarker, StringComparison.Ordinal);
        if (retired) text = text[..^retiredMarker.Length];
        var prefix = MarkerPrefix(key);
        if (!text.StartsWith(prefix, StringComparison.Ordinal) || !long.TryParse(text.AsSpan(prefix.Length),
                NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) || ticks <= 0 || ticks > DateTime.UtcNow.Ticks) return false;
        created = new DateTime(ticks, DateTimeKind.Utc);
        return true;
    }

    internal sealed class Stage : IDisposable
    {
        private readonly UpdateStageStore _store;
        private readonly Guid _key;
        private SafeFileHandle? _lease;
        private readonly SafeFileHandle _directory;
        internal string Path { get; }
        internal string Package => System.IO.Path.Combine(Path, PackageFile);
        internal string Scratch => System.IO.Path.Combine(Path, ScratchDirectory);
        internal SafeFileHandle RootHandle => _store._rootHandle;
        internal SafeFileHandle DirectoryHandle => _directory;
        internal SafeFileHandle LeaseHandle => _lease!;
        internal bool RetireOnDispose { get; set; }

        internal Stage(UpdateStageStore store, Guid key, SafeFileHandle directory, string path)
        {
            _store = store;
            _key = key;
            _directory = directory;
            Path = path;
        }

        internal void Initialize()
        {
            var descriptor = _store.Security("D:P", MarkerRights, includeInstaller: false);
            var marker = System.IO.Path.Combine(Path, LeaseFile);
            using (var handle = CreateProtectedFile(marker, descriptor))
            using (var stream = new FileStream(handle, FileAccess.Write))
            {
                var bytes = Encoding.UTF8.GetBytes(_store.MarkerPrefix(_key) + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture));
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            AcquireLease();
            CreateDirectoryWithSecurity(System.IO.Path.Combine(Path, WorkerDirectory), _store.Security("D:P", DirectoryRights, includeInstaller: false), alreadyExistsOk: false);
            CreateDirectoryWithSecurity(Scratch, _store.Security("D:P", DirectoryRights, includeInstaller: false), alreadyExistsOk: false);
        }

        internal void AcquireLease()
        {
            _lease = OpenChecked(System.IO.Path.Combine(Path, LeaseFile), directory: false, Read | 0x40000000, 0);
            try
            {
                RequireAcl(_lease, _store.Security("D:P", MarkerRights, includeInstaller: false));
                RequireDirectChild(_directory, _lease, LeaseFile);
                using var stream = new FileStream(new SafeFileHandle(_lease.DangerousGetHandle(), ownsHandle: false), FileAccess.Read);
                if (!_store.TryReadMarker(stream, _key, out _, out var retired) || retired) throw new IOException("更新暂存标志无法验证。");
            }
            catch { _lease.Dispose(); _lease = null; throw; }
        }

        internal void CopyWorker(string source, CancellationToken token)
        {
            CopyWorkerFiles(source, System.IO.Path.Combine(Path, WorkerDirectory), token, 0);
        }

        private static void CopyWorkerFiles(string source, string target, CancellationToken token, int depth)
        {
            if (depth > 4) throw new IOException("交接程序目录层级无效。");
            RejectDirectoryReparse(source);
            RejectDirectoryReparse(target);
            foreach (var item in Directory.EnumerateFileSystemEntries(source))
            {
                token.ThrowIfCancellationRequested();
                if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0) throw new IOException("安装目录含重解析文件。");
                var local = System.IO.Path.Combine(target, System.IO.Path.GetFileName(item));
                if ((File.GetAttributes(item) & FileAttributes.Directory) != 0)
                {
                    Directory.CreateDirectory(local);
                    CopyWorkerFiles(item, local, token, depth + 1);
                    continue;
                }
                using var input = File.Open(item, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var output = new FileStream(local, FileMode.CreateNew);
                input.CopyTo(output);
            }
        }

        internal void CopyPackage(string original, CancellationToken token)
        {
            using var input = new FileStream(OpenChecked(original, directory: false, Read, ReadShare), FileAccess.Read);
            if (input.Length is <= 0 or > 512L * 1024 * 1024) throw new IOException("下载包大小无效。");
            using var file = CreateProtectedFile(Package, _store.Security("D:P", FileRights, includeInstaller: true));
            using var output = new FileStream(file, FileAccess.Write);
            var buffer = new byte[65536];
            int read;
            while ((read = input.Read(buffer)) != 0)
            {
                token.ThrowIfCancellationRequested();
                output.Write(buffer, 0, read);
            }
            output.Flush(flushToDisk: true);
        }

        internal void ValidateScratchAlias(SafeFileHandle scratch, string localPath)
        {
            using var resolved = OpenChecked(localPath, directory: true, Read, ReadShare);
            RequireDirectChild(_directory, resolved, ScratchDirectory);
            if (Identity(scratch) != Identity(resolved) || !VolumePath(scratch).Equals(VolumePath(resolved), StringComparison.OrdinalIgnoreCase))
                throw new IOException("CAB 暂存盘符路径与锁定目录对象不一致。");
        }

        internal SafeFileHandle LockScratch(out string localPath)
        {
            var scratch = OpenChecked(Scratch, directory: true, Read, ReadShare);
            try
            {
                RequireAcl(scratch, _store.Security("D:P", DirectoryRights, includeInstaller: false));
                RequireDirectChild(_directory, scratch, ScratchDirectory);
                localPath = DosPath(scratch);
                ValidateScratchAlias(scratch, localPath);
                return scratch;
            }
            catch { scratch.Dispose(); throw; }
        }

        internal FileStream OpenPackage(string trustedHash)
        {
            var file = OpenChecked(Package, directory: false, Read, ReadShare);
            try
            {
                RequireAcl(file, _store.Security("D:P", FileRights, includeInstaller: true));
                RequireDirectChild(_directory, file, PackageFile);
                var stream = new FileStream(file, FileAccess.Read);
                try { WindowsUpdateInstaller.RecheckDigest(stream, trustedHash); return stream; }
                catch { stream.Dispose(); throw; }
            }
            catch { file.Dispose(); throw; }
        }

        internal void ValidatePackage(FileStream held)
        {
            using var resolved = OpenChecked(Package, directory: false, Read, ReadShare);
            RequireDirectChild(_directory, resolved, PackageFile);
            if (Identity(held.SafeFileHandle) != Identity(resolved)) throw new IOException("安装路径与锁定的文件对象不符。");
            RequireAcl(resolved, _store.Security("D:P", FileRights, includeInstaller: true));
        }

        internal void MarkRetired()
        {
            using var lease = new FileStream(new SafeFileHandle(LeaseHandle.DangerousGetHandle(), ownsHandle: false), FileAccess.ReadWrite);
            if (!_store.TryReadMarker(lease, _key, out _, out var retired) || retired) return;
            lease.Seek(0, SeekOrigin.End);
            lease.Write("\nretired"u8);
            lease.Flush(flushToDisk: true);
        }

        internal void ReleaseLeaseToWorker() { _lease?.Dispose(); _lease = null; }
        public void Dispose()
        {
            try
            {
                if (RetireOnDispose && _lease is not null) MarkRetired();
            }
            catch (IOException) { }
            finally { _lease?.Dispose(); _directory.Dispose(); }
        }
    }

    internal static bool SameObject(string left, string right)
    {
        using var first = OpenChecked(left, directory: false, Read, ReadShare);
        using var second = OpenChecked(right, directory: false, Read, ReadShare);
        return Identity(first) == Identity(second);
    }

    private static (uint Volume, uint High, uint Low) Identity(SafeFileHandle handle)
    {
        var id = FileId(handle);
        return (id.Volume, id.FileIndexHigh, id.FileIndexLow);
    }

    internal static void VerifySystemExecutable(string exe)
    {
        using var binary = OpenChecked(exe, directory: false, Read, ReadShare, requireSingleLink: false);
        RequireSystemAcl(binary, allowRootCreate: false);
        VerifySystemDirectoryChain(System.IO.Path.GetDirectoryName(exe)!);
    }

    internal static void VerifySystemDirectoryChain(string path)
    {
        var root = System.IO.Path.GetPathRoot(path);
        for (string? part = path; part is not null; part = System.IO.Path.GetDirectoryName(part))
        {
            using var directory = OpenChecked(part, directory: true, Read, ReadShare);
            RequireSystemAcl(directory, allowRootCreate: part == root);
        }
    }

    private static void RejectDirectoryReparse(string path) { using var _ = OpenChecked(path, directory: true, Read, ReadShare); }

    private static SafeFileHandle OpenChecked(string path, bool directory, uint access, uint share, bool requireSingleLink = true)
    {
        const uint openReparsePoint = 0x00200000;
        const uint backupSemantics = 0x02000000;
        var handle = CreateFile(path, access, share, IntPtr.Zero, OpenExisting, openReparsePoint | backupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
        try
        {
            var info = FileId(handle);
            var attrs = (FileAttributes)info.Attributes;
            if (attrs.HasFlag(FileAttributes.ReparsePoint) || attrs.HasFlag(FileAttributes.Directory) != directory || (!directory && requireSingleLink && info.Links != 1))
                throw new IOException("更新路径含重解析点或非唯一对象。");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static void RequireDirectChild(SafeFileHandle parent, SafeFileHandle child, string name)
    {
        if (!VolumePath(child).Equals(System.IO.Path.Combine(VolumePath(parent), name), StringComparison.OrdinalIgnoreCase))
            throw new IOException("更新路径与打开的目录对象不一致。");
    }

    // .NET's Process.Start and apphost expect a normal executable path. The MSI itself
    // is passed to the native client via the volume-qualified, locked path instead.
    internal static string WorkerImagePath(string path)
    {
        using var image = OpenChecked(path, directory: false, Read, ReadShare);
        var name = new StringBuilder(32768);
        var size = GetFinalPathNameByHandle(image, name, (uint)name.Capacity, 0);
        if (size < 7 || size >= name.Capacity || size >= 264) throw new IOException("交接程序路径太长或不可解析。");
        var dos = name.ToString()[4..];
        if (dos[1] != ':' || !SameObject(dos, path)) throw new IOException("交接程序路径与暂存对象不一致。");
        return dos;
    }

    private static string DosPath(SafeFileHandle handle)
    {
        var value = new StringBuilder(264);
        var length = GetFinalPathNameByHandle(handle, value, (uint)value.Capacity, 0);
        var path = value.ToString();
        if (length < 7 || length >= value.Capacity || !path.StartsWith(@"\\?\", StringComparison.Ordinal)
            || !char.IsAsciiLetter(path[4]) || path[5] != ':' || path[6] != '\\')
            throw new IOException("无法取得 CAB 工具支持的本地盘符路径。");
        return path[4..];
    }

    private static string VolumePath(SafeFileHandle handle)
    {
        var value = new StringBuilder(32768);
        var length = GetFinalPathNameByHandle(handle, value, (uint)value.Capacity, 1); // VOLUME_NAME_GUID
        if (length == 0 || length >= value.Capacity) throw new IOException("无法解析更新对象的卷路径。");
        var path = value.ToString();
        if (!path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)) throw new IOException("更新对象不是本地卷路径。");
        return path;
    }

    private static void RequireAcl(SafeFileHandle handle, RawSecurityDescriptor expected)
    {
        var actual = ReadSecurity(handle);
        if (actual.Owner is null || expected.Owner is null || !actual.Owner.Equals(expected.Owner) || (actual.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0
            || actual.DiscretionaryAcl is null || expected.DiscretionaryAcl is null
            || !SameAcl(actual.DiscretionaryAcl, expected.DiscretionaryAcl))
            throw new IOException("更新暂存目录或文件权限与声明不符。");
    }

    private static bool SameAcl(RawAcl actual, RawAcl expected)
    {
        if (actual.Count != expected.Count) return false;
        // Windows may turn GENERIC_* ACE masks into object-specific rights at creation.
        string Key(GenericAce item)
        {
            if (item is not CommonAce a || a.AceQualifier != AceQualifier.AccessAllowed || a.AceFlags != AceFlags.None)
                throw new IOException("更新暂存权限格式无效。");
            var mask = a.AccessMask & 0x0fffffff;
            if ((a.AccessMask & unchecked((int)0x80000000)) != 0) mask |= 0x120089;
            if ((a.AccessMask & 0x20000000) != 0) mask |= 0x1200A0;
            if ((a.AccessMask & 0x50000000) != 0) throw new IOException("更新暂存含额外写权限。");
            return $"{a.SecurityIdentifier.Value}:{mask:X8}";
        }
        return actual.Cast<GenericAce>().Select(Key).Order().SequenceEqual(expected.Cast<GenericAce>().Select(Key).Order());
    }

    private static void RequireSystemAcl(SafeFileHandle handle, bool allowRootCreate)
    {
        var security = ReadSecurity(handle);
        bool Trusted(SecurityIdentifier? sid) => sid is not null && (sid.Equals(SystemSid) || sid.Equals(AdminSid) || sid.Equals(TrustedInstallerSid));
        if (!Trusted(security.Owner) || security.DiscretionaryAcl is null) throw new IOException("系统目录所有者或权限无法验证。");
        var mutation = allowRootCreate ? 0x500D0152 : 0x500D0156;
        foreach (var item in security.DiscretionaryAcl)
        {
            if (item is not QualifiedAce ace) throw new IOException("系统目录权限格式无法验证。");
            if (ace.AceQualifier == AceQualifier.AccessAllowed && (ace.AceFlags & AceFlags.InheritOnly) == 0
                && !Trusted(ace.SecurityIdentifier) && (ace.AccessMask & mutation) != 0)
                throw new IOException("系统路径可被普通用户替换。");
        }
    }

    private static SecurityIdentifier Owner(SafeFileHandle handle) => ReadSecurity(handle).Owner!;

    private static RawSecurityDescriptor ReadSecurity(SafeFileHandle handle)
    {
        var status = GetSecurityInfo(handle, 1, 5, out _, out _, out _, out _, out var descriptor); // owner + DACL
        if (status != 0) throw new Win32Exception((int)status);
        try
        {
            var bytes = new byte[GetSecurityDescriptorLength(descriptor)];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            return new RawSecurityDescriptor(bytes, 0);
        }
        finally { LocalFree(descriptor); }
    }

    private static FileInformation FileId(SafeFileHandle file) => GetFileInformationByHandle(file, out var info)
        ? info : throw new Win32Exception(Marshal.GetLastWin32Error());

    private static void MarkForDeletion(SafeFileHandle file)
    {
        var delete = 1;
        if (!SetFileInformationByHandle(file, 4, ref delete, sizeof(int))) throw new Win32Exception(Marshal.GetLastWin32Error());
        file.Dispose();
    }

    private static void CreateDirectoryWithSecurity(string path, RawSecurityDescriptor descriptor, bool alreadyExistsOk)
    {
        WithSecurity(descriptor, (ref SecurityAttributes attr) =>
        {
            if (CreateDirectory(path, ref attr)) return true;
            var error = Marshal.GetLastWin32Error();
            if (!alreadyExistsOk || error != 183) throw new Win32Exception(error);
            return false;
        });
    }

    private static SafeFileHandle CreateProtectedFile(string path, RawSecurityDescriptor descriptor) =>
        WithSecurity(descriptor, (ref SecurityAttributes attributes) =>
        {
            // The creation handle can write the new object before hashing. Its persistent ACL is read-only.
            var handle = CreateFile(path, 0x40000000, 0, ref attributes, 1, 0x00200000, IntPtr.Zero);
            if (!handle.IsInvalid) return handle;
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error);
        });

    private delegate T CreateObject<T>(ref SecurityAttributes attributes);

    private static T WithSecurity<T>(RawSecurityDescriptor descriptor, CreateObject<T> create)
    {
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var attributes = new SecurityAttributes(Marshal.SizeOf<SecurityAttributes>(), pinned.AddrOfPinnedObject(), 0);
            return create(ref attributes);
        }
        finally { pinned.Free(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct SecurityAttributes(int Length, IntPtr Descriptor, int Inherit);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FileInformation(uint Attributes, uint CreationLow, uint CreationHigh, uint AccessLow, uint AccessHigh,
        uint WriteLow, uint WriteHigh, uint Volume, uint SizeHigh, uint SizeLow, uint Links, uint FileIndexHigh, uint FileIndexLow);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr attributes, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, ref SecurityAttributes attributes, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, ref SecurityAttributes attributes);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint capacity, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref int value, uint size);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle file, uint type, uint information, out IntPtr owner, out IntPtr group,
        out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr pointer);
}
