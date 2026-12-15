using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Unlimotion.ViewModel;
using Status = Unlimotion.Domain.TaskStatus;

namespace Unlimotion.Views;

internal sealed record SavedTaskRow(string Id, string Title, string Description, Status Status,
    string[] Ancestors, bool Expanded);

internal sealed record SavedViewFilters(string[] Include, string[] Exclude, string[] Times, string[] Durations,
    string? DateOption, bool Custom, DateTime? From, DateTime? To);

internal sealed record SavedVisit(string Id, DateTimeOffset Opened);

internal sealed record SavedTabLayout(bool[] Visible, double MenuLeft, double Width);

internal sealed record SavedTaskView(string Tab, string Search, string Preferences, SavedViewFilters Filters,
    SavedTaskRow[] Rows, SavedTaskRow? Selection, bool Details, SavedVisit[] History, SavedTabLayout? Layout = null);

[JsonSerializable(typeof(SavedTaskView))]
internal partial class ViewCacheJson : JsonSerializerContext { }

// This is a disposable read-only surface. It never supplies models to the file store.
internal sealed class StartupViewCache
{
    internal const int Limit = 48;
    internal const int DescriptionLimit = 2048;
    private const int MaxBytes = 512 * 1024;
    private static readonly object Gate = new();
    private readonly string path;
    private readonly byte[] key;

    internal StartupViewCache(string checkpoint, string space)
    {
        key = SHA256.HashData(Encoding.UTF8.GetBytes(checkpoint + "\n" + space));
        path = Path.Combine(Path.GetDirectoryName(checkpoint)!, Convert.ToHexString(key) + ".view2");
    }

    internal static string Preferences(MainWindowViewModel vm) => string.Join("|",
        vm.CurrentSortDefinition.Id, vm.CurrentSortDefinitionForUnlocked.Id, vm.ShowWanted,
        vm.Search.IsFuzzySearch, vm.Settings.PersistTaskTreeExpansionState,
        string.Join("/", new[] { vm.StatusFilters, vm.LastCreatedStatusFilters, vm.LastUpdatedStatusFilters,
            vm.UnlockedStatusFilters, vm.InProgressStatusFilters, vm.CompletedStatusFilters,
            vm.ArchivedStatusFilters, vm.LastOpenedStatusFilters }
            .Select(filters => string.Concat(filters.Where(f => f.ShowTasks).Select(f => (int)f.Status)))));

    internal SavedTaskView? Read(string preferences)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is <= 64 or > MaxBytes ||
                DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromDays(7)) return null;
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 64 or > MaxBytes) return null;
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            if (!bytes.AsSpan(0, 32).SequenceEqual(key) ||
                !bytes.AsSpan(32, 32).SequenceEqual(SHA256.HashData(bytes.AsSpan(64)))) return null;
            var view = JsonSerializer.Deserialize(bytes.AsSpan(64), ViewCacheJson.Default.SavedTaskView);
            return view is { Rows.Length: > 0 and <= Limit, History.Length: <= Limit, Search.Length: <= 4096,
                Filters: { Include: not null, Exclude: not null, Times: not null, Durations: not null } } &&
                view.Preferences == preferences && MainControl.IsTaskList(view.Tab) && view.Rows.All(Valid) &&
                (view.Selection == null || Valid(view.Selection)) && (!view.Details || view.Selection != null)
                && view.History.All(visit => visit is { Id.Length: > 0 }) ? view : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static bool Valid(SavedTaskRow row) => row is { Id.Length: > 0, Title: not null,
        Description.Length: <= DescriptionLimit, Ancestors.Length: <= 32 } && Enum.IsDefined(row.Status)
        && row.Ancestors.All(id => !string.IsNullOrEmpty(id));

    internal void Write(SavedTaskView? view)
    {
        lock (Gate)
        {
            var temp = path + ".tmp";
            try
            {
                if (view == null) { File.Delete(path); return; }
                var bytes = JsonSerializer.SerializeToUtf8Bytes(view, ViewCacheJson.Default.SavedTaskView);
                if (bytes.Length > MaxBytes - 64) { File.Delete(path); return; }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using (var stream = File.Create(temp))
                {
                    stream.Write(key);
                    stream.Write(SHA256.HashData(bytes));
                    stream.Write(bytes);
                }
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                try { File.Delete(temp); } catch (Exception) { }
            }
        }
    }
}
