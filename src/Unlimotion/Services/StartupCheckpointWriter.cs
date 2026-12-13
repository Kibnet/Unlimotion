using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Unlimotion.Services;

// One optional derived-file producer. Requests coalesce; user writes never await this worker.
internal sealed class StartupCheckpointWriter(Func<CancellationToken, Task<bool>> produce) : IDisposable
{
    private readonly object sync = new();
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? current;
    private Task? runner;
    private bool ready, pending, disposed;

    public void Request()
    {
        lock (sync)
        {
            if (disposed) return;
            pending = true;
            current?.Cancel();
            StartIfNeeded();
        }
    }

    public void MarkReady(bool needsRefresh)
    {
        lock (sync)
        {
            if (disposed) return;
            ready = true; pending |= needsRefresh;
            StartIfNeeded();
        }
    }

    public void Pause()
    {
        lock (sync)
        {
            if (disposed) return;
            ready = false; pending |= current != null;
            current?.Cancel();
        }
    }

    private void StartIfNeeded()
    {
        if (ready && pending && runner == null) runner = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        while (true)
        {
            CancellationTokenSource attempt;
            lock (sync)
            {
                if (disposed || !ready || !pending) { runner = null; return; }
                pending = false;
                current = attempt = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), attempt.Token).ConfigureAwait(false);
                await produce(attempt.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
            catch (Exception error) { Debug.WriteLine($"Optional startup checkpoint worker: {error}"); }
            finally
            {
                lock (sync) { if (current == attempt) current = null; }
                attempt.Dispose();
            }
        }
    }

    public async Task WhenIdleAsync()
    {
        while (true)
        {
            Task? task;
            lock (sync) task = runner;
            if (task == null) return;
            await task.ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true; pending = false;
            lifetime.Cancel(); current?.Cancel();
        }
        // A running attempt owns its linked CTS until completion. No synchronous UI join.
    }
}
