using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace DotnetPublishTool.Core.Services;

/// <summary>Only explicitly marked shipping builds have a download channel.</summary>
public sealed class UpdateIdentity
{
    public const string VersionKey = "DotnetPublishTool.Update.Version";
    public const string ChannelKey = "DotnetPublishTool.Update.Channel";
    public const string RidKey = "DotnetPublishTool.Update.Rid";
    public const string VariantKey = "DotnetPublishTool.Update.Variant";

    private UpdateIdentity(Version? version, string? channel, string? rid, string? variant)
    {
        Version = version;
        Channel = channel;
        Rid = rid;
        Variant = variant;
    }

    public Version? Version { get; }
    public string? Channel { get; }
    public string? Rid { get; }
    public string? Variant { get; }
    public bool CanDownload => Version is not null && Channel is not null;

    public static UpdateIdentity FromAssembly(Assembly assembly)
    {
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToLookup(a => a.Key);
        string? Read(string key) => metadata[key].Count() == 1 ? metadata[key].Single().Value : null;
        return Create(Read(VersionKey), Read(ChannelKey), Read(RidKey), Read(VariantKey));
    }

    public static UpdateIdentity FromAssemblyStream(Stream input)
    {
        using var pe = new PEReader(input, PEStreamOptions.LeaveOpen);
        var metadata = pe.GetMetadataReader();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var ctor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (ctor.Parent.Kind != HandleKind.TypeReference) continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)ctor.Parent);
            if (metadata.GetString(type.Namespace) != "System.Reflection" || metadata.GetString(type.Name) != "AssemblyMetadataAttribute") continue;
            var blob = metadata.GetBlobReader(attribute.Value);
            if (blob.ReadUInt16() != 1) throw new InvalidDataException("程序集发行标识无效。");
            var key = blob.ReadSerializedString();
            var value = blob.ReadSerializedString();
            if (key is not null && value is not null && key.StartsWith("DotnetPublishTool.Update.", StringComparison.Ordinal)) result.Add(key, value);
        }
        return UpdateIdentity.Create(result.GetValueOrDefault(UpdateIdentity.VersionKey), result.GetValueOrDefault(UpdateIdentity.ChannelKey),
            result.GetValueOrDefault(UpdateIdentity.RidKey), result.GetValueOrDefault(UpdateIdentity.VariantKey));
    }

    public static UpdateIdentity Create(string? versionText, string? channel, string? rid, string? variant)
    {
        TryParseVersion(versionText, out var version);
        return channel is ("msi" or "zip") && rid == "win-x64" && variant is ("framework-dependent" or "self-contained")
            ? new(version, channel, rid, variant)
            : new(version, null, null, null);
    }

    public string GetAssetName(Version version) => CanDownload
        ? $"DotnetPublishTool_{version}_{Rid}_{Variant}.{Channel}"
        : throw new InvalidOperationException("本构建没有受支持的发行包标识。");

    public static bool TryParseTag(string? text, [NotNullWhen(true)] out Version? version)
    {
        version = null;
        return text is { Length: > 1 } && text[0] == 'v' && TryParseVersion(text[1..], out version);
    }

    public static bool TryParseVersion(string? text, [NotNullWhen(true)] out Version? version)
    {
        version = null;
        if (text is not { Length: >= 5 and <= 32 }) return false;
        var parts = text.Split('.');
        if (parts.Length != 3 || parts.Any(p => p.Length == 0 || (p.Length > 1 && p[0] == '0')
            || p.Any(c => c is < '0' or > '9') || !int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
            return false;
        return System.Version.TryParse(text, out version);
    }
}
