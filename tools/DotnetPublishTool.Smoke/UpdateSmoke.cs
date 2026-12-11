using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DotnetPublishTool.Core.Models;
using DotnetPublishTool.Core.Services;

internal static class UpdateSmoke
{
    private const string Tag = "v2.1.0";
    private const string Mirror = "https://mirror.example/latest";
    private const string Name = "DotnetPublishTool_2.1.0_win-x64_framework-dependent.zip";
    private const string Cdn = "https://release-assets.githubusercontent.com/github-production-release-asset-2e65be/123/550e8400-e29b-41d4-a716-446655440000?token=fixture";
    private const string ManifestName = "SHA256SUMS.txt";
    private static readonly byte[] Package = "fixture archive data"u8.ToArray();
    private static readonly string Sha = Convert.ToHexString(SHA256.HashData(Package));
    private static readonly UpdateIdentity Identity = UpdateIdentity.Create("1.4.8", "zip", "win-x64", "framework-dependent");
    private static string AssetUrl(string name) => $"{AppUpdateService.OfficialReleases}/download/{Tag}/{name}";

    public static int CheckReleaseIdentity(List<string> args)
    {
        if (args.Count != 6 || !UpdateIdentity.TryParseVersion(args[1], out var version)) return 2;
        try
        {
            var (package, channel, rid, variant, scratch) = (args[0], args[2], args[3], args[4], args[5]);
            var expected = UpdateIdentity.Create(args[1], channel, rid, variant);
            if (!expected.CanDownload || Path.GetFileName(package) != expected.GetAssetName(version))
                throw new InvalidDataException("实际附件文件名与目标身份不一致。");
            UpdateIdentity identity;
            if (channel == "msi") identity = MsiPackageBuilder.ReadReleasePayloadIdentity(package, scratch);
            else
            {
                using var zip = ZipFile.OpenRead(package);
                var entry = zip.Entries.Single(e => e.FullName == "DotnetPublishTool.dll");
                if (entry.Length is <= 0 or > (16 * 1024 * 1024)) throw new InvalidDataException("ZIP 程序集大小无效。");
                using var buffer = new MemoryStream();
                using var data = entry.Open();
                data.CopyTo(buffer);
                buffer.Position = 0;
                identity = UpdateIdentity.FromAssemblyStream(buffer);
            }
            Require(identity.Version == version && identity.Channel == channel && identity.Rid == rid && identity.Variant == variant,
                "final payload identity differs from expected release identity");
            Console.WriteLine($"[PASS] {package}: {version} / {channel} / {rid} / {variant}");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    public static async Task<int> RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "DotnetPublishTool-update-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content) };
            Require(AppUpdateService.NormalizeDetectionUrl(AppUpdateService.OfficialReleases + "/latest").AbsoluteUri == AppUpdateService.DefaultDetectionUrl, "official page normalization");
            foreach (var url in new[] { "http://mirror.example/latest", "https://user@mirror.example/latest", "https://mirror.example/#fragment" })
                await RejectAsync<FormatException>(() => Task.FromResult(AppUpdateService.NormalizeDetectionUrl(url)));
            Require(!UpdateIdentity.TryParseTag("v2.1.0+commit", out _) && !UpdateIdentity.TryParseTag("v02.1.0", out _), "strict tag grammar");
            foreach (var json in new[] { Discovery(tag: "v1.4.8"), Discovery(tag: "v1.4.7"), Discovery(tag: "v2.1.0-rc.1"), Discovery(draft: true), Discovery(prerelease: true) })
            {
                using var client = new HttpClient(new Handler((_, _) => Json(json)));
                Require(await new AppUpdateService(client).CheckAsync(Mirror, Identity.Version!, default) is null, "non-upgrade ignored");
            }
            Console.WriteLine("[PASS] version and HTTPS discovery rules");

            var preferred = Path.Combine(root, Name);
            await File.WriteAllTextAsync(preferred, "old user file");
            var manifest = $"{Sha}  {Name}\r\n";
            using (var client = new HttpClient(Fixture(manifest)))
            {
                var service = new AppUpdateService(client);
                var release = await service.CheckAsync(Mirror, Identity.Version!, default) ?? throw new Exception("no release");
                Require(release == new UpdateRelease(new Version(2, 1, 0), 12), "mirror discovery");
                var result = await service.DownloadAsync(release, Identity, root, default);
                Require(!result.Reused && result.Path.EndsWith("_2.zip") && (await File.ReadAllTextAsync(preferred)) == "old user file", "non-clobber conflict");
                Require((await File.ReadAllBytesAsync(result.Path)).SequenceEqual(Package), "verified package bytes");
                await File.WriteAllBytesAsync(preferred, Package);
                result = await service.DownloadAsync(release, Identity, root, default);
                Require(result.Reused && result.Path == preferred, "same-name same-hash reuse");
                File.Delete(result.Path);
            }
            Console.WriteLine("[PASS] official package streaming, conflict, reuse");

            var foreign = "concurrent writer"u8.ToArray();
            using (var client = new HttpClient(Fixture(manifest, stream: new AtEof(() =>
            {
                var temp = Directory.EnumerateFiles(root, "*.part").Single();
                var displaced = temp + ".displaced";
                RequireIoFailure(() => File.Move(temp, displaced), "rename of open temporary file");
                RequireIoFailure(() => File.WriteAllBytes(temp, foreign), "write to open temporary file");
                RequireIoFailure(() => File.Delete(temp), "deletion of open temporary file");
                File.WriteAllBytes(preferred, foreign); // Arrives after the initial reuse probe.
            }))))
            {
                var service = new AppUpdateService(client);
                var result = await service.DownloadAsync(new(new Version(2, 1, 0), 12), Identity, root, default);
                Require(!result.Reused && result.Path.EndsWith("_3.zip"), "successful commit retries without replacing either existing file");
                Require((await File.ReadAllBytesAsync(result.Path)).SequenceEqual(Package)
                    && (await File.ReadAllBytesAsync(preferred)).SequenceEqual(foreign), "committed bytes and competitor preserved");
                Require(!Directory.EnumerateFiles(root, "*.part*").Any(), "verified rename leaves no temporary files");
                File.Delete(preferred);
                File.Delete(result.Path);
            }
            using (var atEof = new CancellationTokenSource())
            using (var client = new HttpClient(Fixture(manifest, stream: new AtEof(atEof.Cancel))))
            {
                var service = new AppUpdateService(client);
                await RejectAsync<OperationCanceledException>(() => service.DownloadAsync(new(new Version(2, 1, 0), 12), Identity, root, atEof.Token));
                Require(!File.Exists(preferred) && !Directory.EnumerateFiles(root, "*.part*").Any(), "cancellation at commit boundary cleans only the temporary object");
                Require(File.Exists(Path.Combine(root, Name.Replace(".zip", "_2.zip"))), "cancellation preserves an earlier verified download");
            }
            Console.WriteLine("[PASS] temporary object stays exclusive through EOF, occupied targets survive, and pre-commit cancellation removes only the temporary object");

            using (var client = new HttpClient(Fixture(manifest, stream: new AtEof(() => Directory.CreateDirectory(preferred)))))
            {
                var result = await new AppUpdateService(client).DownloadAsync(new(new Version(2, 1, 0), 12), Identity, root, default);
                Require(Directory.Exists(preferred) && result.Path.EndsWith("_3.zip")
                    && (await File.ReadAllBytesAsync(result.Path)).SequenceEqual(Package), "same-name directory remains intact");
                Directory.Delete(preferred);
                File.Delete(result.Path);
            }
            var redirectedDownloads = Directory.CreateDirectory(Path.Combine(root, "redirected Downloads")).FullName;
            using (var client = new HttpClient(Fixture(manifest, stream: new AtEof(() =>
                RequireIoFailure(() => Directory.Move(redirectedDownloads, redirectedDownloads + "-moved"), "rename of open Downloads directory")))))
            {
                var result = await new AppUpdateService(client).DownloadAsync(new(new Version(2, 1, 0), 12), Identity, redirectedDownloads, default);
                Require(result.Path == Path.Combine(redirectedDownloads, Name) && (await File.ReadAllBytesAsync(result.Path)).SequenceEqual(Package),
                    "isolated redirected Downloads is used throughout the commit");
            }
            Console.WriteLine("[PASS] directory contention and redirected Downloads preserve the verified file and placement");

            foreach (var failure in new[] { "different-release", "missing", "duplicate", "wrong-url", "wrong-hash", "duplicate-hash", "wrong-name-hash", "redirect-host", "redirect-scheme", "redirect-path", "additional-redirect" })
            {
                var content = failure switch
                {
                    "wrong-hash" => $"{new string('0', 64)}  {Name}\n",
                    "duplicate-hash" => manifest + manifest,
                    "wrong-name-hash" => manifest.Replace(".zip", ".msi"),
                    _ => manifest,
                };
                using var client = new HttpClient(Fixture(content, failure));
                var service = new AppUpdateService(client);
                var release = new UpdateRelease(new Version(2, 1, 0), 12);
                await RejectAsync<InvalidDataException>(() => service.DownloadAsync(release, Identity, root, default));
                Require(!File.Exists(preferred) && !Directory.EnumerateFiles(root, "*.part").Any(), "failed download cleanup: " + failure);
            }
            using (var client = new HttpClient(Fixture(manifest)))
            {
                var service = new AppUpdateService(client);
                var release = new UpdateRelease(new Version(2, 1, 0), 12);
                await RejectAsync<InvalidOperationException>(() => service.DownloadAsync(release, UpdateIdentity.Create("1.4.8", null, null, null), root, default));
                await RejectAsync<InvalidDataException>(() => service.DownloadAsync(release, UpdateIdentity.Create("1.4.8", "msi", "win-x64", "framework-dependent"), root, default));
                await RejectAsync<InvalidDataException>(() => service.DownloadAsync(release, UpdateIdentity.Create("1.4.8", "zip", "win-x64", "self-contained"), root, default));
            }
            using (var cts = new CancellationTokenSource())
            using (var client = new HttpClient(Fixture(manifest, cancel: cts)))
            {
                var service = new AppUpdateService(client);
                await RejectAsync<OperationCanceledException>(() => service.DownloadAsync(new(new Version(2, 1, 0), 12), Identity, root, cts.Token));
                Require(!File.Exists(preferred) && !Directory.EnumerateFiles(root, "*.part").Any(), "cancelled mid-stream cleanup");
            }
            Console.WriteLine("[PASS] mismatch, no cross-channel fallback, invalid manifests/redirects, cancellation");

            foreach (var v in new[] { 0, 7 })
            {
                var path = Path.Combine(root, $"settings-{v}.json");
                var previous = new { SettingsVersion = v, OutputRoot = "fixture-output", MakeMsiAfterPublish = true, FrontendOptions = new { BuildArguments = "run custom" }, IgnoredUpdateVersions = (string[]?)null };
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(previous));
                var service = new AppSettingsService(path);
                var settings = service.Load();
                Require(settings.CheckForUpdatesOnStartup && !settings.SuppressAutomaticUpdatePrompts && settings.IgnoredUpdateVersions.Count == 0, "legacy update defaults");
                settings.CheckForUpdatesOnStartup = false;
                settings.SuppressAutomaticUpdatePrompts = true;
                settings.IgnoredUpdateVersions.Add(Tag);
                settings.UpdateDetectionUrl = Mirror;
                service.Save(settings);
                settings = new AppSettingsService(path).Load();
                Require(!settings.CheckForUpdatesOnStartup && settings.SuppressAutomaticUpdatePrompts && settings.IgnoredUpdateVersions.SequenceEqual(new[] { Tag })
                    && settings.UpdateDetectionUrl == Mirror && settings.OutputRoot == previous.OutputRoot && settings.MakeMsiAfterPublish
                    && settings.FrontendOptions?.BuildArguments == "run custom", "settings round trip");
            }
            Console.WriteLine("[PASS] legacy and updated settings round trip");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static Handler Fixture(string manifest, string failure = "", CancellationTokenSource? cancel = null, Stream? stream = null)
    {
        var bytes = Encoding.UTF8.GetBytes(manifest);
        return new Handler((uri, _) =>
        {
            if (uri == Mirror) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Discovery()) };
            if (uri == AppUpdateService.DefaultDetectionUrl)
            {
                var assets = new List<object> { Attachment(101, ManifestName, bytes.Length) };
                if (failure != "missing") assets.Add(Attachment(102, Name, Package.Length, failure == "wrong-url" ? "https://mirror.example/fake.zip" : null));
                if (failure == "duplicate") assets.Add(Attachment(103, Name.ToUpperInvariant(), Package.Length));
                var payload = JsonSerializer.Serialize(new { tag_name = Tag, id = failure == "different-release" ? 13 : 12,
                    draft = false, prerelease = false, html_url = AppUpdateService.OfficialReleases + "/tag/" + Tag, assets });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) };
            }
            if (uri == AssetUrl(ManifestName)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            if (uri == AssetUrl(Name)) return Redirect(failure switch
            {
                "redirect-host" => Cdn.Replace("release-assets.githubusercontent.com", "mirror.example"),
                "redirect-scheme" => Cdn.Replace("https:", "http:"),
                "redirect-path" => "https://release-assets.githubusercontent.com/not-an-asset",
                _ => Cdn,
            });
            if (uri == Cdn)
            {
                if (failure == "additional-redirect") return Redirect("https://mirror.example/another");
                var body = stream ?? (cancel is null ? null : new CancelOnRead(cancel));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = body is null ? new ByteArrayContent(Package) : new StreamContent(body),
                };
            }
            throw new Exception("Unexpected request: " + uri);
        });
    }

    private static object Attachment(int id, string name, int size, string? url = null) => new { id, name, size, browser_download_url = url ?? AssetUrl(name) };
    private static HttpResponseMessage Redirect(string to) => new(HttpStatusCode.Found) { Headers = { Location = new Uri(to) } };
    private static string Discovery(string tag = Tag, bool draft = false, bool prerelease = false) => JsonSerializer.Serialize(new { tag_name = tag, id = 12, draft, prerelease });

    private static void Require(bool result, string message)
    {
        if (!result) throw new InvalidOperationException("[FAIL] " + message);
    }

    private static async Task RejectAsync<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T) { return; }
        throw new InvalidOperationException("[FAIL] expected exception: " + typeof(T).Name);
    }

    private sealed class Handler(Func<string, CancellationToken, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(send(request.RequestUri!.AbsoluteUri, cancellationToken));
        }
    }

    private static void RequireIoFailure(Action action, string message)
    {
        try { action(); }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }
        throw new InvalidOperationException("[FAIL] allowed " + message);
    }

    private sealed class AtEof(Action callback) : MemoryStream(Package)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position == Length) callback();
            return base.ReadAsync(buffer, token);
        }
    }

    private sealed class CancelOnRead(CancellationTokenSource cts) : MemoryStream(Package)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position > 0) cts.Cancel();
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 3)], token);
        }
    }
}
