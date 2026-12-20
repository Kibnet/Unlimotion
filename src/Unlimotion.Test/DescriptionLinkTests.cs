using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using Unlimotion.Services;

namespace Unlimotion.Test;

public sealed class DescriptionLinkTests
{
    [Test]
    public async Task RejectsUnsafeTargets()
    {
        foreach (var address in new[]
        {
            "cmd.exe", "javascript:alert(1)", "data:text/html,test", "file:///C:/Example.txt",
            "https://user@example.com", "https://example.com/%0A", "https://example.com/\u202e",
            "obsidian://new?vault=v&file=x", "obsidian://open?vault=v&file=x&file=y",
            "obsidian://open?vault=v&file=..%2Fx", "obsidian://open?vault=v&file=%252e%252e%2Fx",
            "obsidian://open?vault=v&file=x&append=yes", "obsidian://open?vault=v&file=x%26new%3Dy",
            "obsidian://open?vault=v&file=https%3A%2F%2Fexample.com",
            @"\\host\share\file.md", @"\\?\C:\path", @"C:\folder\..\x", @"C:\file:stream",
            @"C:\folder\COM1.txt", @"C:\dir.\name", @"C:\x|run", "C:\\bad\u0000"
        }) await Assert.That(DescriptionLink.Parse(address)).IsNull();
        foreach (var name in new[] { "tool.exe", "image.jpg.cmd", "run.ps1", "link.lnk", "page.url", "script.js", "macro.docm" })
            await Assert.That(DescriptionLink.IsDocument(name)).IsFalse();
    }

    [Test]
    public async Task MissingOrUnsupportedFilesAndRevokedTargetsAreNeverLaunched()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("links");
        var file = Path.Combine(folder.FullName, "test.cmd");
        try
        {
            await File.WriteAllTextAsync(file, "");
            var launcher = new RecordingDescriptionLauncher();
            foreach (var name in new[] { file, file + ".txt" })
            {
                var target = DescriptionLink.Parse(name)!;
                await Assert.That(await target.OpenAsync(launcher, () => true)).IsFalse();
            }

            var calls = 0;
            var directory = DescriptionLink.Parse(folder.FullName)!;
            await Assert.That(await directory.OpenAsync(launcher, () => ++calls == 1)).IsFalse();
            await Assert.That(calls).IsEqualTo(2);
            await Assert.That(launcher.Requests.Count).IsEqualTo(0);
        }
        finally
        {
            File.Delete(file);
            folder.Delete();
        }
    }

    [Test]
    public async Task CanonicalizesOnlyOpenNote()
    {
        var result = DescriptionLink.Parse("obsidian://open?file=План%2FЗадачи%20на%20день.md&vault=kibnet");
        await Assert.That(result!.Address).IsEqualTo("obsidian://open?vault=kibnet&file=" +
            Uri.EscapeDataString("План/Задачи на день.md"));
    }
}

internal sealed class RecordingDescriptionLauncher : ILauncher
{
    internal List<string> Requests { get; } = [];
    internal bool Accept { get; set; } = true;
    public Task<bool> LaunchUriAsync(Uri uri)
    {
        Requests.Add(uri.OriginalString);
        return Task.FromResult(Accept);
    }

    public Task<bool> LaunchFileAsync(IStorageItem item)
    {
        Requests.Add(item.Path.LocalPath.TrimEnd(Path.DirectorySeparatorChar));
        return Task.FromResult(Accept);
    }
}
