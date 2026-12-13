using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Paneless.Core;

public enum ExportDisplayMode { Embedded, External }

public enum ExportEntryKind { Mirror, RemoteApp, Screen }

/// <summary>One Paneless target (a device mirror, remote app or second screen) to export into an external connection manager.</summary>
public sealed record ExportEntry(
    string StableKey,
    string Name,
    string? Folder,
    string Description,
    ExportEntryKind Kind,
    string TargetId,
    byte[]? IconPng = null);

/// <summary>Formats Paneless mirrors and remote apps for a third-party connection manager (e.g. Remote Desktop Manager,
/// Royal TS, mRemoteNG). Adding another tool only requires implementing this interface and adding it to <see cref="ConnectionExporters.All"/>.</summary>
public interface IConnectionExporter
{
    string Id { get; }
    string Name { get; }
    string FileExtension { get; }
    string FileTypeName { get; }
    bool SupportsEmbedded { get; }
    bool SupportsIcons { get; }
    string Export(IReadOnlyList<ExportEntry> entries, string exePath, ExportDisplayMode mode, string? rootFolder = null);
}

public static class ConnectionExporters
{
    static readonly Guid NamespaceId = new("8a6b9e3f-7c21-4d58-9e14-3b5f8c7a2d10");

    public static IReadOnlyList<IConnectionExporter> All { get; } =
    [
        new RdmConnectionExporter(),
        new BrowserBookmarksExporter(),
    ];

    public static string BuildBrowserUrl(string? baseUrl, ExportEntryKind kind, string targetId)
    {
        var origin = !string.IsNullOrWhiteSpace(baseUrl)
                     && (baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                         || baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            ? baseUrl.Trim().TrimEnd('/')
            : "http://127.0.0.1:47831";
        var segment = kind switch
        {
            ExportEntryKind.RemoteApp => "app",
            ExportEntryKind.Screen => "screen",
            _ => "mirror",
        };
        return $"{origin}/{segment}/{Uri.EscapeDataString(targetId)}";
    }

    public static IConnectionExporter? Find(string id) =>
        All.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Stable RFC 4122 v5 UUID for a Paneless target, so re-importing into a vault updates entries in place.</summary>
    public static Guid DeterministicGuid(string stableKey)
    {
        var ns = NamespaceId.ToByteArray();
        SwapGuidByteOrder(ns);
        var nameBytes = Encoding.UTF8.GetBytes(stableKey);
        var data = new byte[ns.Length + nameBytes.Length];
        Buffer.BlockCopy(ns, 0, data, 0, ns.Length);
        Buffer.BlockCopy(nameBytes, 0, data, ns.Length, nameBytes.Length);

        var hash = SHA1.HashData(data);
        var guid = new byte[16];
        Buffer.BlockCopy(hash, 0, guid, 0, 16);
        guid[6] = (byte)((guid[6] & 0x0F) | 0x50);   // version 5
        guid[8] = (byte)((guid[8] & 0x3F) | 0x80);   // RFC 4122 variant
        SwapGuidByteOrder(guid);
        return new Guid(guid);
    }

    static void SwapGuidByteOrder(byte[] b)
    {
        (b[0], b[3]) = (b[3], b[0]);
        (b[1], b[2]) = (b[2], b[1]);
        (b[4], b[5]) = (b[5], b[4]);
        (b[6], b[7]) = (b[7], b[6]);
    }

    public static bool IsSafeTargetId(string? targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId) || targetId.Length > 256) return false;
        foreach (var c in targetId)
        {
            if (char.IsControl(c) || c is '"' or '\'' or '&' or '|' or '^' or '%' or '<' or '>' or ';' or '`')
                return false;
        }
        return true;
    }

    public static string CleanXmlText(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return new string(value.Where(c => c is '\t' or '\n' or '\r' || !char.IsControl(c)).ToArray());
    }

    public static string BuildArguments(ExportEntry entry, ExportDisplayMode mode)
    {
        if (!IsSafeTargetId(entry.TargetId))
            throw new ArgumentException("Unsafe characters in export target id.", nameof(entry));
        var targetFlag = entry.Kind switch
        {
            ExportEntryKind.RemoteApp => "--open-app",
            ExportEntryKind.Screen => "--screen",
            _ => "--mirror",
        };
        var id = entry.TargetId.Contains(' ') ? $"\"{entry.TargetId}\"" : entry.TargetId;
        return mode == ExportDisplayMode.Embedded
            ? $"--embed {targetFlag} {id}"
            : $"{targetFlag} {id}";
    }

    public static string BuildCommandLine(string exePath, ExportEntry entry, ExportDisplayMode mode)
    {
        var exe = exePath.Contains(' ') ? $"\"{exePath}\"" : exePath;
        return $"{exe} {BuildArguments(entry, mode)}";
    }

    public static string CombineFolder(string? rootFolder, string? subFolder)
    {
        var parts = new[] { rootFolder, subFolder }
            .Select(p => (p ?? "").Trim().Trim('\\', '/'))
            .Where(p => p.Length > 0);
        return string.Join('\\', parts);
    }

    /// <summary>Safe default file name (without extension) for an export.</summary>
    public static string SuggestedFileName(IReadOnlyList<ExportEntry> entries, string? fallback = null)
    {
        var raw = entries.Count == 1 ? entries[0].Name : !string.IsNullOrWhiteSpace(fallback) ? fallback : "Paneless";
        var bad = new HashSet<char>(Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']));
        var clean = new string(raw.Select(c => bad.Contains(c) || char.IsControl(c) ? ' ' : c).ToArray()).Trim().TrimEnd('.');
        if (clean.Length == 0) clean = "Paneless";
        return clean.Length > 80 ? clean[..80] : clean;
    }
}

/// <summary>Devolutions Remote Desktop Manager (.rdm) XML export using native CommandLine entries.</summary>
public sealed class RdmConnectionExporter : IConnectionExporter
{
    public string Id => "rdm";
    public string Name => "Remote Desktop Manager (Devolutions)";
    public string FileExtension => "rdm";
    public string FileTypeName => "Remote Desktop Manager";
    public bool SupportsEmbedded => true;
    public bool SupportsIcons => true;

    public string Export(IReadOnlyList<ExportEntry> entries, string exePath, ExportDisplayMode mode, string? rootFolder = null)
    {
        var connections = new XElement("Connections");
        foreach (var entry in entries)
        {
            var id = ConnectionExporters.DeterministicGuid(entry.StableKey).ToString("D");
            var group = ConnectionExporters.CleanXmlText(ConnectionExporters.CombineFolder(rootFolder, entry.Folder));
            var cmd = ConnectionExporters.BuildCommandLine(exePath, entry, mode);

            var conn = new XElement("Connection",
                new XElement("ConnectionType", "CommandLine"),
                new XElement("ID", id),
                new XElement("Name", ConnectionExporters.CleanXmlText(entry.Name)));

            if (group.Length > 0) conn.Add(new XElement("Group", group));
            var desc = ConnectionExporters.CleanXmlText(entry.Description);
            if (!string.IsNullOrWhiteSpace(desc)) conn.Add(new XElement("Description", desc));

            if (entry.IconPng is { Length: > 0 } png)
            {
                var md5 = Convert.ToHexString(MD5.HashData(png)).ToLowerInvariant();
                conn.Add(new XElement("Image", Convert.ToBase64String(png)));
                conn.Add(new XElement("ImageMD5", md5));
            }

            conn.Add(new XElement("CommandLine", cmd));
            conn.Add(new XElement("OpenEmbedded", mode == ExportDisplayMode.Embedded ? "true" : "false"));

            var cmdNode = new XElement("Cmd");
            if (mode == ExportDisplayMode.Embedded)
            {
                cmdNode.Add(new XElement("EmbeddedWaitTime", 3000));
                cmdNode.Add(new XElement("ProcessName", "Paneless"));
            }
            else
            {
                cmdNode.Add(new XElement("UseDefaultWorkingDirectory", "true"));
            }
            conn.Add(cmdNode);
            connections.Add(conn);
        }

        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement("RDMExport",
                connections,
                new XElement("Version", 2)));

        using var ms = new MemoryStream();
        using (var sw = new StreamWriter(ms, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            doc.Save(sw);
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}

/// <summary>Standard Netscape HTML bookmark file importable into Chrome, Edge, Brave, Vivaldi, and Firefox.</summary>
public sealed class BrowserBookmarksExporter : IConnectionExporter
{
    public string Id => "browser-bookmarks";
    public string Name => Text.T("Browser bookmarks (Chrome, Edge, Firefox, …)");
    public string FileExtension => "html";
    public string FileTypeName => Text.T("Browser bookmarks");
    public bool SupportsEmbedded => false;
    public bool SupportsIcons => true;

    public string Export(IReadOnlyList<ExportEntry> entries, string exePath, ExportDisplayMode mode, string? rootFolder = null)
    {
        var origin = !string.IsNullOrWhiteSpace(exePath)
                     && (exePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                         || exePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            ? exePath.Trim().TrimEnd('/')
            : "http://127.0.0.1:47831";

        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE NETSCAPE-Bookmark-file-1>\n");
        sb.Append("<!-- This is an automatically generated file.\n");
        sb.Append("     It will be read and overwritten.\n");
        sb.Append("     DO NOT EDIT! -->\n");
        sb.Append("<META HTTP-EQUIV=\"Content-Type\" CONTENT=\"text/html; charset=UTF-8\">\n");
        sb.Append("<TITLE>Bookmarks</TITLE>\n");
        sb.Append("<H1>Bookmarks</H1>\n");
        sb.Append("<DL><p>\n");

        var root = (rootFolder ?? "").Trim().Trim('\\', '/');
        var indent = "    ";
        if (root.Length > 0)
        {
            sb.Append($"    <DT><H3 PERSONAL_TOOLBAR_FOLDER=\"true\">{WebUtility.HtmlEncode(root)}</H3>\n");
            sb.Append("    <DL><p>\n");
            indent = "        ";
        }

        sb.Append($"{indent}<DT><A HREF=\"{WebUtility.HtmlEncode(origin + "/")}\">Paneless</A>\n");

        foreach (var group in entries.GroupBy(e => (e.Folder ?? "").Trim().Trim('\\', '/')))
        {
            var itemIndent = indent;
            if (group.Key.Length > 0)
            {
                sb.Append($"{indent}<DT><H3>{WebUtility.HtmlEncode(group.Key)}</H3>\n");
                sb.Append($"{indent}<DL><p>\n");
                itemIndent = indent + "    ";
            }
            foreach (var entry in group)
            {
                var url = ConnectionExporters.BuildBrowserUrl(origin, entry.Kind, entry.TargetId);
                var iconAttr = entry.IconPng is { Length: > 0 } png
                    ? $" ICON=\"data:image/png;base64,{Convert.ToBase64String(png)}\""
                    : "";
                sb.Append($"{itemIndent}<DT><A HREF=\"{WebUtility.HtmlEncode(url)}\"{iconAttr}>{WebUtility.HtmlEncode(entry.Name)}</A>\n");
            }
            if (group.Key.Length > 0)
                sb.Append($"{indent}</DL><p>\n");
        }

        if (root.Length > 0)
            sb.Append("    </DL><p>\n");
        sb.Append("</DL><p>\n");
        return sb.ToString();
    }
}
