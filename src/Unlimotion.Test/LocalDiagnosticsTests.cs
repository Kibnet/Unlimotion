using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Unlimotion.Services;

namespace Unlimotion.Test;

public class LocalDiagnosticsTests
{
    [Test]
    public async Task LimitsHistoryAndReportsOnlyCodes()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var journal = new LocalDiagnostics(root.FullName, _ => { });
            journal.Append(LocalDiagnostics.Format(ErrorArea.Startup, new FormatException("title")));
            var line = LocalDiagnostics.Format(ErrorArea.Push, new UnauthorizedAccessException("secret@host /private"));
            Parallel.For(0, 205, i => journal.Append(line));
            var text = File.ReadAllText(Path.Combine(root.FullName, LocalDiagnostics.FileName));
            await Assert.That(text.Split('\n').Length).IsEqualTo(201);
            await Assert.That(text.Split('\n').Skip(1).All(value => value == line)).IsTrue();
            await Assert.That(line.EndsWith(" Push Access") && !line.Contains("secret")).IsTrue();
            await Assert.That(journal.Preview().Split('\n').Length).IsEqualTo(21);
        }
        finally { root.Delete(true); }
    }

    [Test]
    public async Task RejectsForeignFilesAndRetainsLastWorkingFolder()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var next = Directory.CreateDirectory(Path.Combine(root.FullName, "other"));
            var file = Path.Combine(next.FullName, LocalDiagnostics.FileName);
            var foreign = new LocalDiagnostics(next.FullName, _ => { });
            foreign.Append(LocalDiagnostics.Format(ErrorArea.Crash, null));
            File.AppendAllText(file, "\n2026-01-02T03:04:05Z Pull secret");
            var original = File.ReadAllText(file);
            var saved = false;
            var journal = new LocalDiagnostics(root.FullName, _ => saved = true);
            await Assert.That(() => journal.Select(next.FullName)).Throws<InvalidDataException>();
            await Assert.That(() => foreign.Preview()).Throws<InvalidDataException>();
            foreign.Append(LocalDiagnostics.Format(ErrorArea.Sync, null));
            await Assert.That(foreign.Failed).IsTrue();
            await Assert.That(File.ReadAllText(file)).IsEqualTo(original);
            await Assert.That(saved).IsFalse();
            await Assert.That(journal.Folder).IsEqualTo(root.FullName);
        }
        finally { root.Delete(true); }
    }
}
