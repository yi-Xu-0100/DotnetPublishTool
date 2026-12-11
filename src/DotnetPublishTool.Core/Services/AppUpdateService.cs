using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace DotnetPublishTool.Core.Services;

public sealed record UpdateRelease(Version Version, long? Id);
public sealed record VerifiedUpdate(string Path, string Sha256, Version Version, bool Reused);

/// <summary>The configured URL discovers a version only. Packages and manifest always come from GitHub.</summary>
public sealed class AppUpdateService : IDisposable
{
    private const string Repository = "yi-Xu-0100/DotnetPublishTool";
    public const string OfficialReleases = "https://github.com/" + Repository + "/releases";
    public const string DefaultDetectionUrl = "https://api.github.com/repos/" + Repository + "/releases/latest";
    private const string Manifest = "SHA256SUMS.txt";
    private const int MaxMetadataBytes = 1024 * 1024;
    private const int MaxManifestBytes = 64 * 1024;
    private const long MaxPackageBytes = 512 * 1024 * 1024;
    private readonly HttpClient _http;

    // The handler must never auto-follow redirects: validate each hop before making a request.
    public AppUpdateService(HttpClient http) => _http = http;

    public static AppUpdateService CreateDefault() => new(new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
    }));

    public static Uri NormalizeDetectionUrl(string? value)
    {
        value = value?.Trim();
        if (string.Equals(value, OfficialReleases, StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, OfficialReleases + "/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, OfficialReleases + "/latest", StringComparison.OrdinalIgnoreCase))
            value = DefaultDetectionUrl;

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || !IsHttps(uri))
            throw new FormatException("检测地址必须是有效的 HTTPS URL（不能带登录信息或片段）。");
        return uri;
    }

    public async Task<UpdateRelease?> CheckAsync(string detectionUrl, Version current, CancellationToken cancellationToken)
    {
        var candidate = await GetLatestStableAsync(detectionUrl, cancellationToken).ConfigureAwait(false);
        return candidate is not null && candidate.Version > current ? candidate : null;
    }

    public async Task<UpdateRelease?> GetLatestStableAsync(string detectionUrl, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var release = await ReadReleaseAsync(NormalizeDetectionUrl(detectionUrl), timeout.Token).ConfigureAwait(false);
        return ParseRelease(release.RootElement);
    }

    public async Task<VerifiedUpdate> DownloadAsync(UpdateRelease discovered, UpdateIdentity identity, string downloads,
        CancellationToken cancellationToken)
    {
        if (!identity.CanDownload || discovered.Version <= identity.Version)
            throw new InvalidOperationException("本构建或所选版本不支持应用内下载。");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        var (asset, hash) = await ResolveOfficialPackageAsync(discovered, identity, token).ConfigureAwait(false);
        return await StoreAsync(asset, discovered.Version, hash, downloads, token).ConfigureAwait(false);
    }

    public async Task<string> GetOfficialPackageHashAsync(Version version, UpdateIdentity identity, CancellationToken cancellationToken)
    {
        if (!identity.CanDownload || version <= identity.Version)
            throw new InvalidOperationException("本构建或所选版本不支持应用内更新。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var (_, hash) = await ResolveOfficialPackageAsync(new UpdateRelease(version, null), identity, timeout.Token).ConfigureAwait(false);
        return hash;
    }

    public void Dispose() => _http.Dispose();

    private async Task<(Asset Asset, string Hash)> ResolveOfficialPackageAsync(UpdateRelease discovered, UpdateIdentity identity, CancellationToken token)
    {
        var name = identity.GetAssetName(discovered.Version);
        var tag = $"v{discovered.Version}";
        using var release = await ReadReleaseAsync(new Uri(DefaultDetectionUrl), token).ConfigureAwait(false);
        var root = release.RootElement;
        var official = ParseRelease(root);
        if (official is null || official.Id is not > 0 || official.Version != discovered.Version
            || (discovered.Id is not null && official.Id != discovered.Id)
            || GetString(root, "html_url") != OfficialReleases + "/tag/" + tag)
            throw new InvalidDataException("检测结果与官方最新正式版不一致，请重新检测或打开官方发布页。");

        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("官方发布缺少附件列表。");
        var manifest = ReadAsset(assets, tag, Manifest, MaxManifestBytes);
        var package = ReadAsset(assets, tag, name, MaxPackageBytes);
        if (manifest.Id == package.Id)
            throw new InvalidDataException("官方附件标识冲突。");

        using var manifestResponse = await GetOfficialAssetAsync(manifest, token).ConfigureAwait(false);
        var manifestBytes = await ReadBoundedAsync(manifestResponse, MaxManifestBytes, token).ConfigureAwait(false);
        if (manifestBytes.LongLength != manifest.Size)
            throw new InvalidDataException("校验文件大小与官方附件元数据不一致。");
        var hash = ReadSha256(System.Text.Encoding.UTF8.GetString(manifestBytes), name);
        return (package, hash);
    }

    private async Task<VerifiedUpdate> StoreAsync(Asset asset, Version version, string hash, string downloads, CancellationToken token)
    {
        using var directory = DownloadFiles.OpenDirectory(Path.GetFullPath(downloads));
        var reused = await FindVerifiedCopyAsync(directory, asset, hash, token).ConfigureAwait(false);
        if (reused is not null) return new(reused, hash, version, true);

        using var response = await GetOfficialAssetAsync(asset, token).ConfigureAwait(false);
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using var file = DownloadFiles.CreateTemporary(directory, $".DotnetPublishTool-{Guid.NewGuid():N}.part");
        FileStream? output = null;
        var committed = false;
        try
        {
            // Keep the original handle open and exclusive from creation through hashing and rename.
            output = new FileStream(file, FileAccess.ReadWrite, 65536, isAsync: false);
            var buffer = new byte[65536];
            while (true)
            {
                var count = await input.ReadAsync(buffer, token).ConfigureAwait(false);
                if (count == 0) break;
                if (output.Length + count > asset.Size) throw new InvalidDataException("附件超过官方声明的大小。");
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            }
            if (output.Length != asset.Size) throw new InvalidDataException("附件未完整下载。");
            await output.FlushAsync(token).ConfigureAwait(false);
            output.Position = 0;
            if (!await HashMatchesAsync(output, hash, token).ConfigureAwait(false))
                throw new InvalidDataException("SHA-256 校验失败，未保留不完整或不可信的附件。");

            for (var n = 1; n <= 1000; n++)
            {
                var name = n == 1 ? asset.Name :
                    $"{Path.GetFileNameWithoutExtension(asset.Name)}_{n}{Path.GetExtension(asset.Name)}";
                var candidate = Path.Combine(DownloadFiles.GetDisplayPath(directory), name);
                if (!DownloadFiles.TryCommit(file, directory, name, token)) continue;

                // Once the rename succeeds the verified file belongs to the user.
                committed = true;
                return new(candidate, hash, version, false);
            }
            throw new IOException("下载目录中同名文件过多，无法安全保存。");
        }
        finally
        {
            try { if (!committed) DownloadFiles.DeleteTemporary(file); }
            finally { output?.Dispose(); }
        }
    }

    private static async Task<string?> FindVerifiedCopyAsync(SafeFileHandle directory, Asset asset, string hash, CancellationToken token)
    {
        try
        {
            using var handle = DownloadFiles.OpenExisting(directory, asset.Name);
            if (handle.IsInvalid || (File.GetAttributes(handle) & FileAttributes.ReparsePoint) != 0) return null;
            using var file = new FileStream(handle, FileAccess.Read, 65536, isAsync: false);
            if (file.Length != asset.Size || !await HashMatchesAsync(file, hash, token).ConfigureAwait(false)) return null;
            token.ThrowIfCancellationRequested();
            return DownloadFiles.GetDisplayPath(handle);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static async Task<bool> HashMatchesAsync(Stream stream, string hash, CancellationToken token) =>
        string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)), hash,
            StringComparison.OrdinalIgnoreCase);

    private static class DownloadFiles
    {
        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint Delete = 0x00010000;
        private const uint AddFile = 0x02;
        private const uint ReadAttributes = 0x80;
        private const uint BackupSemantics = 0x02000000;
        private const uint OpenReparsePoint = 0x00200000;
        private const uint Synchronize = 0x00100000;
        private const uint SynchronousIoNonAlert = 0x20;
        private const uint NonDirectoryFile = 0x40;
        private const uint FileOpen = 1;
        private const uint FileCreate = 2;
        private const uint OpenExistingDirectory = 3;
        private const int FileRenameInformation = 10;
        private const int FileDispositionInfo = 4;
        private const int ErrorFileExists = 80;
        private const int ErrorAlreadyExists = 183;

        public static SafeFileHandle OpenDirectory(string path)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("更新下载需要 Windows 文件系统。");
            return RequireHandle(CreateFile(path, ReadAttributes | AddFile, FileShare.ReadWrite, IntPtr.Zero,
                OpenExistingDirectory, BackupSemantics, IntPtr.Zero), "无法锁定 Windows 下载目录。");
        }

        public static SafeFileHandle CreateTemporary(SafeFileHandle directory, string name)
        {
            var file = OpenRelative(directory, name, GenericRead | GenericWrite | Delete, FileShare.None, FileCreate, out var status);
            if (!file.IsInvalid) return file;
            file.Dispose();
            throw new IOException("无法创建下载临时文件。", NtError(status));
        }

        public static SafeFileHandle OpenExisting(SafeFileHandle directory, string name) =>
            OpenRelative(directory, name, GenericRead, FileShare.Read, FileOpen, out _);

        private static SafeFileHandle OpenRelative(SafeFileHandle directory, string name, uint access, FileShare share,
            uint disposition, out int status)
        {
            // Only generated basenames reach this call. The opened directory is the resolution root.
            var characters = Marshal.StringToHGlobalUni(name);
            var nativeName = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            try
            {
                Marshal.StructureToPtr(new UnicodeString
                {
                    Length = checked((ushort)(name.Length * sizeof(char))),
                    MaximumLength = checked((ushort)((name.Length + 1) * sizeof(char))),
                    Buffer = characters,
                }, nativeName, false);
                var attributes = new ObjectAttributes
                {
                    Length = Marshal.SizeOf<ObjectAttributes>(),
                    RootDirectory = directory.DangerousGetHandle(),
                    ObjectName = nativeName,
                    Attributes = 0x40, // OBJ_CASE_INSENSITIVE
                };
                status = NtCreateFile(out var file, access | Synchronize, ref attributes, out _, IntPtr.Zero,
                    (uint)FileAttributes.Normal, share, disposition, OpenReparsePoint | SynchronousIoNonAlert | NonDirectoryFile,
                    IntPtr.Zero, 0);
                GC.KeepAlive(directory);
                if (status == 0) return file;
                file.Dispose();
                return new SafeFileHandle(IntPtr.Zero, ownsHandle: false);
            }
            finally
            {
                Marshal.FreeHGlobal(nativeName);
                Marshal.FreeHGlobal(characters);
            }
        }

        public static string GetDisplayPath(SafeFileHandle handle)
        {
            var path = new StringBuilder(32768);
            var length = GetFinalPathNameByHandle(handle, path, (uint)path.Capacity, 0);
            if (length == 0 || length >= path.Capacity) throw LastError("无法确认下载文件的实际路径。");
            return DisplayPath(path.ToString());
        }

        private static string DisplayPath(string path) => path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            ? @"\\" + path[8..]
            : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;

        public static bool TryCommit(SafeFileHandle file, SafeFileHandle directory, string name, CancellationToken token)
        {
            // FILE_RENAME_INFORMATION: FALSE (no replace), directory handle, byte length, UTF-16 name.
            var nameBytes = Encoding.Unicode.GetBytes(name + '\0');
            var lengthOffset = IntPtr.Size * 2;
            var data = new byte[lengthOffset + sizeof(int) + nameBytes.Length];
            if (IntPtr.Size == sizeof(long)) BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(IntPtr.Size), directory.DangerousGetHandle().ToInt64());
            else BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(IntPtr.Size), directory.DangerousGetHandle().ToInt32());
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(lengthOffset), nameBytes.Length - sizeof(char));
            nameBytes.CopyTo(data.AsSpan(lengthOffset + sizeof(int)));
            // The Win32 wrapper processes the target as a DOS path. Native rename resolves it from RootDirectory.
            token.ThrowIfCancellationRequested();
            var status = NtSetInformationFile(file, out _, data, (uint)data.Length, FileRenameInformation);
            GC.KeepAlive(directory);
            if (status == 0) return true;
            var error = NtError(status);
            if (error.NativeErrorCode is ErrorFileExists or ErrorAlreadyExists) return false;
            throw new IOException("无法安全保存已校验的下载文件。", error);
        }

        public static void DeleteTemporary(SafeFileHandle file)
        {
            if (!SetFileInformationByHandle(file, FileDispositionInfo, [1], 1))
                throw LastError("无法清理下载临时文件。");
        }

        private static SafeFileHandle RequireHandle(SafeFileHandle handle, string message)
        {
            if (!handle.IsInvalid) return handle;
            var failure = LastError(message);
            handle.Dispose();
            throw failure;
        }

        private static Win32Exception NtError(int status) => new((int)RtlNtStatusToDosError(status));

        private static IOException LastError(string message) => new(message, new Win32Exception(Marshal.GetLastPInvokeError()));

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
            uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

        [StructLayout(LayoutKind.Sequential)]
        private struct UnicodeString
        {
            public ushort Length;
            public ushort MaximumLength;
            public IntPtr Buffer;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ObjectAttributes
        {
            public int Length;
            public IntPtr RootDirectory;
            public IntPtr ObjectName;
            public uint Attributes;
            public IntPtr SecurityDescriptor;
            public IntPtr SecurityQualityOfService;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoStatusBlock
        {
            public IntPtr Status;
            public IntPtr Information;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtCreateFile(out SafeFileHandle file, uint access, ref ObjectAttributes attributes,
            out IoStatusBlock result, IntPtr allocationSize, uint fileAttributes, FileShare share, uint disposition,
            uint options, IntPtr extendedAttributes, uint extendedAttributesLength);

        [DllImport("ntdll.dll")]
        private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock result,
            byte[] data, uint length, int informationClass);

        [DllImport("ntdll.dll")]
        private static extern uint RtlNtStatusToDosError(int status);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, byte[] data, uint length);
    }

    private async Task<JsonDocument> ReadReleaseAsync(Uri uri, CancellationToken token)
    {
        using var response = await SendAsync(uri, "application/vnd.github+json", token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await ReadBoundedAsync(response, MaxMetadataBytes, token).ConfigureAwait(false));
    }

    private static UpdateRelease? ParseRelease(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("draft", out var draft) || !root.TryGetProperty("prerelease", out var prerelease)
            || draft.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || prerelease.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("检测源没有返回兼容的 GitHub Release 数据。");
        if (draft.GetBoolean() || prerelease.GetBoolean() || !UpdateIdentity.TryParseTag(GetString(root, "tag_name"), out var version))
            return null;
        return new(version, GetPositiveLong(root, "id"));
    }

    private static Asset ReadAsset(JsonElement assets, string tag, string name, long maxSize)
    {
        var matching = assets.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object
            && string.Equals(GetString(x, "name"), name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matching.Length != 1) throw new InvalidDataException($"官方发布缺少唯一的 {name}，请打开官方发布页。");
        var asset = matching[0];
        var id = GetPositiveLong(asset, "id");
        var size = GetPositiveLong(asset, "size");
        var expected = OfficialReleases + $"/download/{tag}/{name}";
        var actual = GetString(asset, "browser_download_url");
        if (GetString(asset, "name") != name || id is null || size is null || size > maxSize
            || !string.Equals(actual, expected, StringComparison.Ordinal)
            || assets.EnumerateArray().Count(x => x.ValueKind == JsonValueKind.Object && GetPositiveLong(x, "id") == id) != 1)
            throw new InvalidDataException($"官方附件 {name} 的元数据无效。");
        return new Asset(name, id.Value, size.Value, new Uri(expected));
    }

    private async Task<HttpResponseMessage> GetOfficialAssetAsync(Asset asset, CancellationToken token)
    {
        var response = await SendAsync(asset.Url, "application/octet-stream", token).ConfigureAwait(false);
        if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
        {
            var target = response.Headers.Location;
            response.Dispose();
            // Signed GitHub CDN URL is accepted only when GitHub's exact asset URL produced it.
            if (target is null || !target.IsAbsoluteUri || !IsHttps(target)
                || !((target.IdnHost is "release-assets.githubusercontent.com" or "objects.githubusercontent.com")
                    && Regex.IsMatch(target.AbsolutePath, @"\A/github-production-release-asset-[a-f0-9]+/[0-9]+/[a-fA-F0-9-]+\z",
                        RegexOptions.CultureInvariant)))
                throw new InvalidDataException("官方附件返回了不受信任的下载重定向。");
            response = await SendAsync(target, "application/octet-stream", token).ConfigureAwait(false);
        }
        if (response.StatusCode == HttpStatusCode.OK
            && (response.Content.Headers.ContentLength is null || response.Content.Headers.ContentLength == asset.Size))
            return response;
        response.Dispose();
        throw new InvalidDataException("官方附件不可用、大小不符或存在额外重定向。");
    }

    private async Task<HttpResponseMessage> SendAsync(Uri uri, string accept, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("DotnetPublishTool-Updater/1.0");
        request.Headers.Accept.ParseAdd(accept);
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.RequestMessage?.RequestUri is Uri actual && actual != uri)
        {
            response.Dispose();
            throw new InvalidDataException("HTTP 处理器返回了未经验证的重定向。");
        }
        return response;
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, int max, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > max) throw new InvalidDataException("响应过大。");
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var n = await input.ReadAsync(buffer, token).ConfigureAwait(false);
            if (n == 0) return output.ToArray();
            if (output.Length + n > max) throw new InvalidDataException("响应过大。");
            output.Write(buffer, 0, n);
        }
    }

    private static string ReadSha256(string manifest, string name)
    {
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in manifest.TrimStart('\uFEFF').Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var match = Regex.Match(line, @"\A([a-fA-F0-9]{64}) [ *](DotnetPublishTool_[0-9]+\.[0-9]+\.[0-9]+_win-x64_(?:framework-dependent|self-contained)\.(?:msi|zip))\z",
                RegexOptions.CultureInvariant);
            if (!match.Success || !hashes.TryAdd(match.Groups[2].Value, match.Groups[1].Value))
                throw new InvalidDataException("官方 SHA256SUMS.txt 格式无效或含重复条目。");
        }
        return hashes.TryGetValue(name, out var hash) ? hash : throw new InvalidDataException("官方校验文件缺少目标附件的 SHA-256。");
    }

    private static string? GetString(JsonElement element, string key) => element.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? GetPositiveLong(JsonElement element, string key) => element.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var output) && output > 0 ? output : null;

    private static bool IsHttps(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
        && uri.HostNameType == UriHostNameType.Dns && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    private sealed record Asset(string Name, long Id, long Size, Uri Url);
}
