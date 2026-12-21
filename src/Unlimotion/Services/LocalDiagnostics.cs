using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;

namespace Unlimotion.Services;

internal enum ErrorArea { Startup, Crash, Storage, Sync, Pull, Push, Conflict, Reactive, Connect }
internal enum Failure { Access, Timeout, Network, Storage, Native, Format, State, Git, Other }

internal interface IDiagnosticFile
{
    Stream? Read();
    Stream Write();
}

internal sealed class LocalDiagnostics(string defaultFolder, Action<string> saveFolder, string? selected = null)
{
    internal const string FileName = "Unlimotion-errors-v1.log";
    private const string Header = "Unlimotion diagnostics v1 UTC";
    private const string Stamp = "yyyy-MM-dd'T'HH:mm:ss'Z'";
    private readonly object gate = new();

    internal static LocalDiagnostics? Current { get; set; }
    internal static Func<string, IDiagnosticFile> FileFor { get; set; } = folder => new DiskFile(folder);
    internal static Func<Task<string?>> Pick { get; set; } = async () =>
        await new Dialogs().ShowOpenFolderDialogAsync();
    internal static Func<string, Task<bool>> Open { get; set; } = async folder =>
    {
        Directory.CreateDirectory(folder);
        var host = DialogExtensions.GetTopLevel();
        return host != null && await host.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder));
    };
    internal static Func<string, Task<bool>> Share { get; set; } = async report =>
    {
        var host = DialogExtensions.GetTopLevel();
        var draft = new Uri("mailto:?subject=Unlimotion&body=" + Uri.EscapeDataString(report));
        return host != null && await host.Launcher.LaunchUriAsync(draft);
    };

    internal string Folder { get; private set; } = string.IsNullOrWhiteSpace(selected) ? defaultFolder : selected;
    internal bool IsDefault => Folder == defaultFolder;
    internal bool Failed { get; private set; }

    internal static void Record(ErrorArea area, Exception? error = null, bool immediate = false)
    {
        Current?.WriteEvent(area, error, immediate);
    }

    internal void WriteEvent(ErrorArea area, Exception? error, bool immediate = false)
    {
        if (error is OperationCanceledException) return;
        var line = Format(area, error);
        if (immediate) Append(line);
        else _ = Task.Run(() => Append(line));
    }

    internal static string Format(ErrorArea area, Exception? error)
    {
        var kind = error switch
        {
            UnauthorizedAccessException => Failure.Access,
            TimeoutException => Failure.Timeout,
            HttpRequestException or System.Net.Sockets.SocketException => Failure.Network,
            IOException => Failure.Storage,
            DllNotFoundException or BadImageFormatException => Failure.Native,
            FormatException or System.Text.Json.JsonException => Failure.Format,
            LibGit2Sharp.LibGit2SharpException => Failure.Git,
            InvalidOperationException => Failure.State,
            _ => Failure.Other
        };
        return $"{DateTime.UtcNow.ToString(Stamp, CultureInfo.InvariantCulture)} {area} {kind}";
    }

    internal void Append(string line)
    {
        if (!IsSafe(line)) return;
        lock (gate)
        {
            try
            {
                var file = FileFor(Folder);
                Write(file, Read(file).Append(line).TakeLast(200).ToArray());
                Failed = false;
            }
            catch { Failed = true; } // A logging failure must never trigger another notification.
        }
    }

    internal void Select(string? folder)
    {
        lock (gate)
        {
            var next = string.IsNullOrEmpty(folder) ? defaultFolder : folder;
            var file = FileFor(next);
            Write(file, Read(file));
            saveFolder(next == defaultFolder ? string.Empty : next);
            Folder = next;
            Failed = false;
        }
    }

    internal string Preview()
    {
        lock (gate)
        {
            var lines = Read(FileFor(Folder));
            return lines.Length == 0 ? "" : Header + "\n" + string.Join("\n", lines.TakeLast(20));
        }
    }

    private static string[] Read(IDiagnosticFile file)
    {
        using var input = file.Read();
        if (input == null) return [];
        var bytes = new byte[16385];
        var count = input.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        if (count == bytes.Length) throw new InvalidDataException();
        var lines = Encoding.UTF8.GetString(bytes, 0, count).Split('\n');
        if (lines[0] != Header) throw new InvalidDataException();
        if (lines.Skip(1).Any(line => !IsSafe(line))) throw new InvalidDataException();
        return lines.Skip(1).ToArray();
    }

    private static bool IsSafe(string line)
    {
        var fields = line.Split(' ');
        return fields.Length == 3 &&
            DateTime.TryParseExact(fields[0], Stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) &&
            time.ToString(Stamp, CultureInfo.InvariantCulture) == fields[0] &&
            Enum.GetNames<ErrorArea>().Contains(fields[1]) && Enum.GetNames<Failure>().Contains(fields[2]);
    }

    private static void Write(IDiagnosticFile file, string[] lines)
    {
        using var stream = file.Write();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(Header);
        foreach (var line in lines) writer.Write("\n" + line);
    }

    internal sealed class DiskFile(string folder) : IDiagnosticFile
    {
        private string Location => Path.Combine(folder, FileName);
        public Stream? Read()
        {
            Directory.CreateDirectory(folder);
            if (new FileInfo(Location).LinkTarget != null) throw new IOException();
            try { return File.OpenRead(Location); }
            catch (FileNotFoundException) { return null; }
        }
        public Stream Write()
        {
            if (new FileInfo(Location).LinkTarget != null) throw new IOException();
            return File.Create(Location);
        }
    }
}
