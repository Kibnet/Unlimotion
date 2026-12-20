using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;

namespace Unlimotion.Services;

internal sealed record DescriptionLink(string Address, Uri? Uri)
{
    private static readonly HashSet<string> Documents = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".pdf", ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp",
        ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".csv"
    };

    private static bool UnsafeText(string value) =>
        value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);

    public static DescriptionLink? Parse(string? address)
    {
        if (string.IsNullOrWhiteSpace(address) || address.Length > 4096 ||
            address.Trim() != address || UnsafeText(address)) return null;

        if (address.Length >= 3 && char.IsAsciiLetter(address[0]) && address[1] == ':' &&
            address[2] is '\\' or '/')
        {
            if (address.Contains("://", StringComparison.Ordinal)) return null;
            var path = address.Replace('/', '\\');
            var rest = path[3..].TrimEnd('\\');
            if (rest.Length != 0 && !rest.Split('\\').All(IsSegment)) return null;
            return new(path, null);
        }

        if (address.Contains('\\') || address.Any(char.IsWhiteSpace) ||
            !System.Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo) ||
            UnsafeText(System.Uri.UnescapeDataString(address))) return null;

        if (uri.Scheme is "http" or "https" && address.StartsWith(uri.Scheme + "://", StringComparison.OrdinalIgnoreCase))
            return new(uri.AbsoluteUri, new Uri(uri.AbsoluteUri));

        const string prefix = "obsidian://open?";
        if (!address.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || address.Contains('#'))
            return null;

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in address[prefix.Length..].Split('&'))
        {
            var parts = pair.Split('=');
            if (parts.Length != 2 || parts[0] is not ("vault" or "file") ||
                !fields.TryAdd(parts[0], System.Uri.UnescapeDataString(parts[1]))) return null;
        }
        if (!fields.TryGetValue("vault", out var vault) || !fields.TryGetValue("file", out var file) ||
            !IsSegment(vault) || vault.Contains('/') || !file.Split('/').All(IsSegment) ||
            vault.IndexOfAny(['%', '&', '#', '=']) >= 0 || file.IndexOfAny(['%', '&', '#', '=']) >= 0)
            return null;

        var canonical = prefix + "vault=" + System.Uri.EscapeDataString(vault)
            + "&file=" + System.Uri.EscapeDataString(file);
        return new(canonical, new Uri(canonical));
    }

    private static bool IsSegment(string part) =>
        part.Length is > 0 and <= 255 && part.Trim() == part && !part.EndsWith('.') &&
        part.IndexOfAny([':', '"', '<', '>', '|', '?', '*', '\\']) < 0 && !UnsafeText(part) &&
        !Regex.IsMatch(part, @"^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³]) *(?:\.|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsDocument(string path) => Documents.Contains(Path.GetExtension(path));

    private FileSystemInfo? ResolveLocal()
    {
        if (!OperatingSystem.IsWindows() || Uri != null) return null;
        var drive = new DriveInfo(Address[..3]);
        if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) return null;
        var current = drive.RootDirectory.FullName;
        foreach (var segment in Address[3..].TrimEnd('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) return null;
        }

        if (Directory.Exists(current)) return new DirectoryInfo(current);
        return !Address.EndsWith('\\') && IsDocument(current) && File.Exists(current)
            ? new FileInfo(current) : null;
    }

    public async Task<bool> OpenAsync(ILauncher launcher, Func<bool> stillCurrent)
    {
        if (!stillCurrent()) return false;
        if (Uri != null) return await launcher.LaunchUriAsync(Uri);
        FileSystemInfo? item;
        try { item = await Task.Run(ResolveLocal); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        if (!stillCurrent()) return false;
        return item switch
        {
            DirectoryInfo folder => await launcher.LaunchDirectoryInfoAsync(folder),
            FileInfo file => await launcher.LaunchFileInfoAsync(file),
            _ => false
        };
    }
}
