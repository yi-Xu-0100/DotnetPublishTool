using System.Collections.ObjectModel;
using System.Diagnostics;
using DotnetPublishTool.App.Services;
using DotnetPublishTool.Core.Models;
using DotnetPublishTool.Core.Services;

namespace DotnetPublishTool.App.ViewModels;

public sealed partial class MainViewModel
{
    private static readonly UpdateIdentity BuildIdentity = UpdateIdentity.FromAssembly(typeof(App).Assembly);
    private readonly Lazy<AppUpdateService> _updates = new(AppUpdateService.CreateDefault);
    private CancellationTokenSource? _updateOperation;
    private TaskCompletionSource? _updateCompleted;
    private bool _updatesClosing;
    private bool _updateInstallPreparing;
    private bool _updateInstallCommitted;
    internal Action? CloseForUpdate { get; set; }
    private bool PublishBlockedByUpdate => _updatesClosing || _updateInstallPreparing || _updateInstallCommitted;
    private bool _startupUpdateStarted;
    private int _updateSourceRevision;
    private bool _checkForUpdatesOnStartup = true;
    private bool _suppressAutomaticUpdatePrompts;
    private string _updateDetectionUrl = AppUpdateService.DefaultDetectionUrl;
    private string _updateStatus = "尚未检测更新。";
    private string _latestUpdate = "—";
    private string _newIgnoredVersion = "";
    private string? _selectedIgnoredVersion;
    private UpdateRelease? _discovered;

    public string CurrentUpdateVersion => BuildIdentity.Version?.ToString() ?? "未知";
    public string UpdateChannel => BuildIdentity.Channel switch { "msi" => "MSI 安装版", "zip" => "ZIP 便携版", _ => "开发版或未标记" };
    public string UpdateVariant => BuildIdentity.Variant switch
    {
        "framework-dependent" => BuildIdentity.Rid + " / 框架依赖",
        "self-contained" => BuildIdentity.Rid + " / 自包含",
        _ => "未识别（仅检测）",
    };

    public bool CheckForUpdatesOnStartup
    {
        get => _checkForUpdatesOnStartup;
        set { if (SetProperty(ref _checkForUpdatesOnStartup, value)) PersistSettings(); }
    }

    public bool SuppressAutomaticUpdatePrompts
    {
        get => _suppressAutomaticUpdatePrompts;
        set { if (SetProperty(ref _suppressAutomaticUpdatePrompts, value)) PersistSettings(); }
    }

    public string UpdateDetectionUrl
    {
        get => _updateDetectionUrl;
        set
        {
            if (!SetProperty(ref _updateDetectionUrl, value.Trim())) return;
            _updateSourceRevision++;
            if (!_updateInstallCommitted) _updateOperation?.Cancel();
            _discovered = null;
            LatestUpdate = "—";
            UpdateStatus = "检测地址已变更，请重新检测。";
            UpdateDownloadCommand.RaiseCanExecuteChanged();
            PersistSettings();
        }
    }

    public string UpdateStatus { get => _updateStatus; private set => SetProperty(ref _updateStatus, value); }
    public string LatestUpdate { get => _latestUpdate; private set => SetProperty(ref _latestUpdate, value); }
    public ObservableCollection<string> IgnoredUpdateVersions { get; } = [];
    public string NewIgnoredVersion { get => _newIgnoredVersion; set => SetProperty(ref _newIgnoredVersion, value); }
    public string? SelectedIgnoredVersion { get => _selectedIgnoredVersion; set => SetProperty(ref _selectedIgnoredVersion, value); }

    public AsyncRelayCommand CheckUpdatesCommand { get; private set; } = null!;
    public AsyncRelayCommand UpdateDownloadCommand { get; private set; } = null!;
    public RelayCommand CancelUpdateCommand { get; private set; } = null!;
    public RelayCommand ResetUpdateUrlCommand { get; private set; } = null!;
    public RelayCommand OpenOfficialReleasesCommand { get; private set; } = null!;
    public RelayCommand AddIgnoredVersionCommand { get; private set; } = null!;
    public RelayCommand RemoveIgnoredVersionCommand { get; private set; } = null!;
    public RelayCommand ClearIgnoredVersionsCommand { get; private set; } = null!;

    private void InitializeUpdateCommands()
    {
        CheckUpdatesCommand = new AsyncRelayCommand(() => CheckUpdatesAsync(automatic: false), () => !_updatesClosing);
        UpdateDownloadCommand = new AsyncRelayCommand(() => RunUpdateAsync(DownloadAndOfferFolderAsync),
            () => !_updatesClosing && _updateOperation is null && _discovered is not null && BuildIdentity.CanDownload);
        CancelUpdateCommand = new RelayCommand(CancelUpdateOperation,
            () => !_updatesClosing && !_updateInstallCommitted && _updateOperation is { IsCancellationRequested: false });
        ResetUpdateUrlCommand = new RelayCommand(() => UpdateDetectionUrl = AppUpdateService.DefaultDetectionUrl);
        OpenOfficialReleasesCommand = new RelayCommand(() => OpenUpdateLocation(AppUpdateService.OfficialReleases), () => !_updatesClosing);
        AddIgnoredVersionCommand = new RelayCommand(() =>
        {
            var input = NewIgnoredVersion.Trim();
            if (UpdateIdentity.TryParseTag(input, out var version) || UpdateIdentity.TryParseVersion(input, out version))
            {
                AddIgnoredVersion(version);
                NewIgnoredVersion = "";
            }
            else _dialogs.ShowError("请输入正式版本，例如 v1.5.0。", "忽略版本");
        });
        RemoveIgnoredVersionCommand = new RelayCommand(() =>
        {
            if (SelectedIgnoredVersion is { } version && IgnoredUpdateVersions.Remove(version)) PersistSettings();
        });
        ClearIgnoredVersionsCommand = new RelayCommand(() =>
        {
            IgnoredUpdateVersions.Clear();
            PersistSettings();
        });
    }

    private void RestoreUpdateSettings(AppSettings settings)
    {
        _checkForUpdatesOnStartup = settings.CheckForUpdatesOnStartup;
        _suppressAutomaticUpdatePrompts = settings.SuppressAutomaticUpdatePrompts;
        _updateDetectionUrl = string.IsNullOrWhiteSpace(settings.UpdateDetectionUrl)
            ? AppUpdateService.DefaultDetectionUrl : settings.UpdateDetectionUrl;
        foreach (var version in settings.IgnoredUpdateVersions) IgnoredUpdateVersions.Add(version);
        if (!_checkForUpdatesOnStartup) UpdateStatus = "已关闭启动时检测，可随时手动检测。";
    }

    internal Task StartAutomaticUpdateCheckAsync()
    {
        if (_startupUpdateStarted || _updatesClosing) return Task.CompletedTask;
        _startupUpdateStarted = true;
        return CheckForUpdatesOnStartup ? CheckUpdatesAsync(automatic: true) : Task.CompletedTask;
    }

    internal async Task StopUpdatesAsync()
    {
        var pending = _updateCompleted?.Task;
        if (_updatesClosing)
        {
            if (pending is not null) await pending;
            return;
        }

        _updatesClosing = true;
        try
        {
            CancelUpdateOperation();
            RaiseCommandStates();
        }
        finally
        {
            if (pending is not null) await pending;
            if (_updates.IsValueCreated) _updates.Value.Dispose();
        }
    }

    private void CancelUpdateOperation()
    {
        if (!_updateInstallCommitted) _updateOperation?.Cancel();
        RaiseUpdateCommands();
    }

    private Task CheckUpdatesAsync(bool automatic) => RunUpdateAsync(async (revision, token) =>
    {
        _discovered = null;
        LatestUpdate = "—";
        if (BuildIdentity.Version is not { } current)
        {
            UpdateStatus = "当前构建没有可比较的正式版本号。";
            return;
        }

        UpdateStatus = "正在检测最新正式版…";
        var result = await _updates.Value.GetLatestStableAsync(UpdateDetectionUrl, token);
        if (revision != _updateSourceRevision || token.IsCancellationRequested) return;
        LatestUpdate = result is null ? "—" : $"v{result.Version}";
        if (result is null || result.Version <= current)
        {
            UpdateStatus = "未发现比当前版本更新的正式版。";
            return;
        }

        _discovered = result;
        UpdateStatus = BuildIdentity.CanDownload ? "发现新版本，可下载并验证官方附件。" : "发现新版本，本构建请从官方发布页手动更新。";
        if (automatic && (SuppressAutomaticUpdatePrompts || IgnoredUpdateVersions.Contains(LatestUpdate))) return;
        if (!automatic) return; // The settings page exposes the result and explicit download button.
        var choice = UpdatePrompt.OfferRelease(LatestUpdate, BuildIdentity.CanDownload, token);
        if (revision != _updateSourceRevision || token.IsCancellationRequested || _updatesClosing) return;
        if (choice.SuppressAll) SuppressAutomaticUpdatePrompts = true;
        if (choice.IgnoreVersion) AddIgnoredVersion(result.Version);
        if (!choice.Accept) return;
        if (BuildIdentity.CanDownload) await DownloadAndOfferFolderAsync(revision, token);
        else OpenUpdateLocation(AppUpdateService.OfficialReleases);
    }, automatic);

    internal async Task RunUpdateAsync(Func<int, CancellationToken, Task> work, bool automatic = false)
    {
        if (_updatesClosing) return;
        if (_updateOperation is not null)
        {
            if (!automatic) UpdateStatus = "已有更新操作在进行，请稍候或取消。";
            return;
        }

        var operation = new CancellationTokenSource();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _updateOperation = operation;
        _updateCompleted = completed;
        var revision = _updateSourceRevision;
        try
        {
            RaiseUpdateCommands();
            operation.Token.ThrowIfCancellationRequested();
            await work(revision, operation.Token);
        }
        catch (OperationCanceledException)
        {
            if (revision == _updateSourceRevision)
                UpdateStatus = operation.IsCancellationRequested ? "已取消更新操作。" : "更新操作超时，可稍后重试。";
            AppendLog("[更新] " + UpdateStatus);
        }
        catch (Exception ex)
        {
            var message = ex.Message;
            if (revision == _updateSourceRevision) UpdateStatus = "更新失败：" + message;
            AppendLog("[更新] " + message);
        }
        finally
        {
            _updateOperation = null;
            _updateCompleted = null;
            operation.Dispose();
            try { RaiseUpdateCommands(); }
            finally { completed.SetResult(); }
            if (_updateInstallCommitted && !_updatesClosing) CloseForUpdate?.Invoke();
        }
    }

    private async Task DownloadAndOfferFolderAsync(int revision, CancellationToken token)
    {
        if (_discovered is not { } release) return;
        UpdateStatus = "正在下载并校验官方附件…";
        var download = await _updates.Value.DownloadAsync(release, BuildIdentity, WindowsUpdateFiles.GetDownloadsFolder(), token);
        if (revision != _updateSourceRevision || token.IsCancellationRequested || _updatesClosing) return;
        var prefixed = download.Reused ? "已复用并验证：" : "下载校验通过：";
        UpdateStatus = prefixed + download.Path;
        if (BuildIdentity.Channel == "msi" && CloseForUpdate is not null)
        {
            var unavailable = IsBusy ? "请等待当前发布完成后重试。" : WindowsUpdateInstaller.GetUnavailableReason();
            if (unavailable is null)
            {
                if (!UpdatePrompt.OfferInstall(download.Path, token)) return;
                try
                {
                    await PrepareUpdateInstallAsync(revision, token, () => WindowsUpdateInstaller.PrepareAsync(download, token),
                        prepared => prepared.DisposeAsync(), prepared => prepared.Commit());
                    return;
                }
                catch (Exception ex) when (!_updateInstallCommitted && ex is not OperationCanceledException)
                {
                    unavailable = ex.Message;
                    AppendLog("[更新] " + unavailable);
                }
            }
            UpdateStatus = unavailable + " 已校验附件：" + download.Path;
        }

        if (!UpdatePrompt.OfferFolder(download.Path, BuildIdentity.Channel, token)
            || revision != _updateSourceRevision || token.IsCancellationRequested || _updatesClosing) return;
        try { WindowsUpdateFiles.ShowInExplorer(download.Path); }
        catch (Exception ex) { _dialogs.ShowError(ex.Message, "打开目录失败"); }
    }

    internal async Task PrepareUpdateInstallAsync<T>(int revision, CancellationToken token, Func<Task<T>> prepare,
        Func<T, ValueTask> cleanup, Action<T> commit)
    {
        bool CanStart() => revision == _updateSourceRevision && !token.IsCancellationRequested && !_updatesClosing && !IsBusy;
        if (!CanStart()) return;
        _updateInstallPreparing = true;
        try
        {
            RaiseCommandStates();
            UpdateStatus = "正在准备官方 MSI 安装…";
            var prepared = await prepare();
            try
            {
                if (!CanStart()) return;
                // Closing and the final check run on the dispatcher. After the signal the installer owns cleanup.
                commit(prepared);
                _updateInstallCommitted = true;
                UpdateStatus = "安装交接已提交，正在关闭软件…";
            }
            finally { await cleanup(prepared); }
        }
        finally
        {
            _updateInstallPreparing = false;
            RaiseCommandStates();
        }
    }

    private void RaiseUpdateCommands()
    {
        CheckUpdatesCommand.RaiseCanExecuteChanged();
        UpdateDownloadCommand.RaiseCanExecuteChanged();
        CancelUpdateCommand.RaiseCanExecuteChanged();
        OpenOfficialReleasesCommand.RaiseCanExecuteChanged();
    }

    private void AddIgnoredVersion(Version version)
    {
        var tag = $"v{version}";
        if (IgnoredUpdateVersions.Contains(tag)) return;
        IgnoredUpdateVersions.Add(tag);
        PersistSettings();
    }

    private void OpenUpdateLocation(string location)
    {
        if (_updatesClosing) return;
        try { Process.Start(new ProcessStartInfo(location) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { _dialogs.ShowError(ex.Message, "打开失败"); }
    }
}
