using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using Serilog;

namespace GlDrive.Downloads.Segmented;

/// <summary>
/// Protocol-agnostic multi-lane download engine. Lanes pull ranges from a shared
/// <see cref="RangeScheduler"/> and write them into <see cref="StagedFile"/>s; a failed lane's
/// remainder goes back to the scheduler for the others. Owns (and disposes) every lane it runs.
/// </summary>
public sealed class SegmentedTransfer
{
    private static readonly TimeSpan IdleWait = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan WatchInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan SlowWriteReport = TimeSpan.FromSeconds(10);

    private readonly IReadOnlyList<TransferFile> _files;
    private readonly SegmentedTransferOptions _options;

    public SegmentedTransfer(IReadOnlyList<TransferFile> files, SegmentedTransferOptions options)
    {
        _files = files;
        _options = options;
    }

    /// <summary>Test seam: called for every staged file right after it is opened.</summary>
    internal Action<StagedFile>? StagedFileOpened { get; set; }

    /// <summary>Test seam: awaited before every staged write (simulates a saturated disk).</summary>
    internal Func<Task>? BeforeStagedWrite { get; set; }

    // Wraps a write/commit failure so lane-failure handling can't mistake it for a lane fault.
    private sealed class DiskFailure(Exception inner) : Exception(inner.Message, inner);

    private sealed class LaneRun(ISegmentLane lane)
    {
        public ISegmentLane Lane { get; } = lane;
        public LaneTag Tag { get; } = new(lane.Label, lane.NetworkId);
        public long Bytes;
        public long BytesAtLastReport;
        public double Speed;
        public volatile LaneState State = LaneState.Connecting;
    }

    private enum RangeOutcome { Finished, Yielded }

    private sealed class Run
    {
        public required StagedFile[] Staged;
        public required RangeScheduler Scheduler;
        public required CancellationTokenSource Cts;
        public readonly int[] Committed;
        public readonly bool[] ReplanFiles;
        public readonly List<LaneRun> Lanes = new();
        public readonly object Gate = new();
        public ExceptionDispatchInfo? LastLaneError;
        public ExceptionDispatchInfo? Fatal;
        private TaskCompletionSource _workSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Run(int fileCount)
        {
            Committed = new int[fileCount];
            ReplanFiles = new bool[fileCount];
        }

        public void PulseWork()
        {
            TaskCompletionSource old;
            lock (Gate)
            {
                old = _workSignal;
                _workSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            old.TrySetResult();
        }

        public Task WorkSignal { get { lock (Gate) return _workSignal.Task; } }

        public bool AnyLiveStopEarlyLane()
        {
            lock (Gate)
                return Lanes.Any(l => l.Lane.CanStopEarly && l.State is not (LaneState.Failed or LaneState.Yielded or LaneState.Done));
        }
    }

    public async Task RunAsync(IReadOnlyList<ISegmentLane> lanes, ILaneSource? extraLanes,
                               IProgress<TransferProgress>? progress, CancellationToken ct)
    {
        var staged = new StagedFile[_files.Count];
        var laneTasks = new List<Task>();
        Run? run = null;
        var pendingLanes = new List<ISegmentLane>(lanes);
        try
        {
            for (int i = 0; i < _files.Count; i++)
            {
                staged[i] = StagedFile.Open(_files[i]);
                StagedFileOpened?.Invoke(staged[i]);
            }

            var scheduler = new RangeScheduler(
                _files.Select(f => f.Size).ToList(),
                staged.Select(s => s.Done).ToList(),
                _options.MinSplitBytes, _options.MaxTakeBytes);

            run = new Run(_files.Count)
            {
                Staged = staged,
                Scheduler = scheduler,
                Cts = CancellationTokenSource.CreateLinkedTokenSource(ct),
            };
            for (int i = 0; i < staged.Length; i++)
                if (staged[i].IsComplete) run.Committed[i] = 1;

            // Zero-length files are complete from the start and only need committing.
            await CommitReadyFilesAsync(run);

            foreach (var lane in lanes)
            {
                pendingLanes.Remove(lane);
                laneTasks.Add(StartLane(run, lane));
            }

            await SuperviseAsync(run, laneTasks, extraLanes, progress, ct);
        }
        finally
        {
            try
            {
                if (run != null)
                {
                    try
                    {
                        run.Cts.Cancel();
                        await Task.WhenAll(laneTasks);
                        // A peer may finish a native read/write after the first invalidation.
                        // Clear late ranges only after every reader drains. ResetDone may
                        // fail on disk; disposal below must still release all file handles.
                        ExceptionDispatchInfo? resetFailure = null;
                        for (int i = 0; i < staged.Length; i++)
                        {
                            if (!run.ReplanFiles[i]) continue;
                            try { staged[i].ResetDone(); }
                            catch (Exception ex) { resetFailure ??= ExceptionDispatchInfo.Capture(ex); }
                        }
                        resetFailure?.Throw();
                    }
                    finally { run.Cts.Dispose(); }
                }
            }
            finally
            {
                foreach (var lane in pendingLanes) await DisposeLaneAsync(lane);
                foreach (var s in staged)
                    if (s != null) await s.DisposeAsync();
            }
        }
    }

    private async Task SuperviseAsync(Run run, List<Task> laneTasks, ILaneSource? extraLanes,
                                      IProgress<TransferProgress>? progress, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var nextExtraPoll = TimeSpan.Zero;
        var lastReport = TimeSpan.Zero;
        long lastDone = run.Scheduler.DoneBytes;
        double overallSpeed = 0;
        var tick = _options.ProgressInterval;
        if (extraLanes != null && _options.ExtraLanePollInterval < tick) tick = _options.ExtraLanePollInterval;
        if (tick <= TimeSpan.Zero) tick = TimeSpan.FromMilliseconds(50);

        void Report()
        {
            var now = clock.Elapsed;
            double secs = Math.Max((now - lastReport).TotalSeconds, 1e-3);
            long done = run.Scheduler.DoneBytes;
            overallSpeed = Smooth(overallSpeed, (done - lastDone) / secs, lastReport == TimeSpan.Zero);
            lastDone = done;
            List<LaneStats> stats;
            lock (run.Gate)
            {
                stats = run.Lanes.Select(l =>
                {
                    long b = Interlocked.Read(ref l.Bytes);
                    l.Speed = Smooth(l.Speed, (b - l.BytesAtLastReport) / secs, lastReport == TimeSpan.Zero);
                    l.BytesAtLastReport = b;
                    return new LaneStats(l.Lane.Label, l.Lane.NetworkId, b, l.Speed, l.State);
                }).ToList();
            }
            lastReport = now;
            int current = run.Scheduler.LowestActiveFile();
            progress!.Report(new TransferProgress(
                done,
                _files.Sum(f => Math.Max(0, f.Size)),
                overallSpeed,
                current >= 0 ? Path.GetFileName(_files[current].LocalPath) : null,
                stats,
                BuildMap(run.Scheduler)));
        }

        while (true)
        {
            laneTasks.RemoveAll(t => t.IsCompleted);
            if (run.Fatal != null) break;
            ct.ThrowIfCancellationRequested();

            bool workRemains = !run.Scheduler.AllComplete;
            if (!workRemains && laneTasks.Count == 0) break;

            if (workRemains && extraLanes != null && laneTasks.Count < _options.MaxLanes
                && (clock.Elapsed >= nextExtraPoll || laneTasks.Count == 0))
            {
                nextExtraPoll = clock.Elapsed + _options.ExtraLanePollInterval;
                ISegmentLane? extra = null;
                try { extra = await extraLanes.TryAcquireAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    Log.Warning(ex, "Extra download lane source failed");
                }
                if (extra != null)
                {
                    Log.Information("Download lane joined: {Label}", extra.Label);
                    laneTasks.Add(StartLane(run, extra));
                    continue;
                }
            }

            if (workRemains && laneTasks.Count == 0)
            {
                // Check the scheduler once more: the last lane may have finished the work as it exited.
                await CommitReadyFilesAsync(run);
                if (run.Fatal != null) break;
                if (run.Scheduler.AllComplete) break;
                if (progress != null) Report();
                lock (run.Gate)
                    if (run.Lanes.Any(lane => lane.State == LaneState.Yielded) &&
                        run.Lanes.All(lane => lane.State is LaneState.Yielded or LaneState.Done))
                        throw new DownloadLanesYieldedException();
                // No writers remain. Count finalized files, never staged bytes, callbacks
                // or a cache hit alone. A failed commit takes the fatal path above.
                if (run.LastLaneError?.SourceException is InterruptedReadException interrupted)
                {
                    int completed = 0;
                    bool advanced = false;
                    for (int i = 0; i < _files.Count; i++)
                    {
                        if (run.Committed[i] == 0 || _files[i].Size <= 0) continue;
                        completed++;
                        if (!run.Staged[i].IsComplete) advanced = true;
                    }
                    if (advanced) interrupted.CompletedFiles = completed;
                }
                run.LastLaneError?.Throw();
                throw new InvalidOperationException("No download lanes available");
            }

            if (progress != null && clock.Elapsed - lastReport >= _options.ProgressInterval) Report();

            var delay = Task.Delay(tick, ct);
            await Task.WhenAny(laneTasks.Append(delay));
            if (delay.IsCanceled) ct.ThrowIfCancellationRequested();
        }

        if (run.Fatal == null) await CommitReadyFilesAsync(run);
        if (progress != null) Report();
        run.Fatal?.Throw();
    }

    private TransferMap BuildMap(RangeScheduler scheduler)
    {
        var (done, inFlight) = scheduler.Snapshot();
        var files = new FileMap[_files.Count];
        for (int i = 0; i < files.Length; i++)
            files[i] = new FileMap(Path.GetFileName(_files[i].LocalPath), _files[i].Size, done[i]);
        return new TransferMap(files, inFlight);
    }

    private static double Smooth(double previous, double sample, bool first) =>
        first ? sample : previous * 0.7 + sample * 0.3;

    private Task StartLane(Run run, ISegmentLane lane)
    {
        var lr = new LaneRun(lane);
        lock (run.Gate) run.Lanes.Add(lr);
        var eligible = lane is IMirrorLane mirror ? new Func<int, bool>(i => mirror.CanServe(_files[i])) : null;
        var first = run.Scheduler.Take(lane.CanStopEarly, tag: lr.Tag, eligible: eligible);
        return Task.Run(() => LaneLoopAsync(run, lr, first, eligible));
    }

    private async Task LaneLoopAsync(Run run, LaneRun lr, RangeScheduler.Assignment? first, Func<int, bool>? eligible)
    {
        var lane = lr.Lane;
        var token = run.Cts.Token;
        var buffer = new byte[Math.Max(4096, _options.BufferSize)];
        int failures = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (run.Fatal != null) return;
                if (run.Scheduler.AllComplete) { lr.State = LaneState.Done; return; }
                if (lane.ShouldYield) { lr.State = LaneState.Yielded; return; }

                var signal = run.WorkSignal;
                var a = first ?? run.Scheduler.Take(lane.CanStopEarly, tag: lr.Tag, eligible: eligible);
                first = null;
                if (a == null && !lane.CanStopEarly && run.Scheduler.InFlightCount == 0 && !run.AnyLiveStopEarlyLane())
                    a = run.Scheduler.Take(false, allowRedownload: true, tag: lr.Tag, eligible: eligible);
                if (a == null)
                {
                    if (eligible != null) { lr.State = LaneState.Done; return; }
                    lr.State = LaneState.Idle;
                    await Task.WhenAny(signal, Task.Delay(IdleWait, token));
                    continue;
                }

                try
                {
                    var outcome = await RunRangeAsync(run, lr, a, buffer, token);
                    failures = 0;
                    if (outcome == RangeOutcome.Yielded) { lr.State = LaneState.Yielded; return; }
                }
                catch (DiskFailure df)
                {
                    lock (run.Gate) run.Fatal ??= ExceptionDispatchInfo.Capture(df.InnerException!);
                    run.Cts.Cancel();
                    lr.State = LaneState.Failed;
                    return;
                }
                catch (RemoteFileSizeExceededException ex)
                {
                    lock (run.Gate)
                        if (!token.IsCancellationRequested) run.Fatal ??= ExceptionDispatchInfo.Capture(ex);
                    run.Cts.Cancel();
                    lr.State = LaneState.Failed;
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    lock (run.Gate) run.LastLaneError = ExceptionDispatchInfo.Capture(ex);
                    // Let other lanes finish outstanding ranges. If none remain, the
                    // download scheduler parks this item until the supplied deadline.
                    if (ex is GlDrive.Ftp.FtpLoginHeldException { RetryAtUtc: { } due } && due > DateTime.UtcNow)
                    {
                        Log.Information("Download lane {Label} deferred by login admission until {RetryAtUtc}", lane.Label, due);
                        lr.State = LaneState.Failed;
                        return;
                    }
                    if (ex is RangeNotSupportedException)
                    {
                        Log.Warning("Download lane {Label}: {Message} — refetching {File} from the start on one lane",
                            lane.Label, ex.Message, _files[a.FileIndex].LocalPath);
                        InvalidateFile(run, a.FileIndex, sequential: true);
                    }
                    if (ex is LaneBackoffException backoff)
                    {
                        Log.Information("Download lane {Label} backing off {Delay}: {Message}", lane.Label, backoff.Delay, ex.Message);
                        lr.State = LaneState.Idle;
                        await Task.Delay(backoff.Delay, token);
                        continue;
                    }

                    failures++;
                    if (failures >= _options.MaxLaneFailures)
                    {
                        Log.Warning("Download lane {Label} retired after {Failures} consecutive failures: {Message}",
                            lane.Label, failures, ex.Message);
                        lr.State = LaneState.Failed;
                        return;
                    }
                    Log.Information("Download lane {Label} failed ({Failures}/{Max}), retrying: {Message}",
                        lane.Label, failures, _options.MaxLaneFailures, ex.Message);
                    lr.State = LaneState.Idle;
                    await Task.Delay(_options.LaneRetryDelay * failures, token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (first != null) run.Scheduler.Release(first);
            if (lr.State is not (LaneState.Failed or LaneState.Yielded or LaneState.Done))
                lr.State = run.Scheduler.AllComplete ? LaneState.Done : LaneState.Failed;
            run.PulseWork();
            await DisposeLaneAsync(lane);
        }
    }

    private async Task<RangeOutcome> RunRangeAsync(Run run, LaneRun lr, RangeScheduler.Assignment a, byte[] buffer, CancellationToken token)
    {
        var lane = lr.Lane;
        var file = _files[a.FileIndex];
        var staged = run.Staged[a.FileIndex];
        bool unknownSize = file.Size < 0;
        ISegmentReader? reader = null;
        bool finished = false;

        // Opens, reads and pacing waits on a stoppable lane run under readCts, which the watcher cancels
        // when the lane must yield (the race wants its login back) or the data stops flowing —
        // a blocked read would otherwise hold a borrowed race login indefinitely. Only managed
        // streams (CPSV SslStream, HTTP) are interrupted this way; a GnuTLS data read must never
        // be cancelled, so non-stoppable lanes read with the plain token as before.
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var readToken = lane.CanStopEarly ? readCts.Token : token;
        int interrupt = 0; // 1 = yield, 2 = stall
        // A pacer wait or a blocked disk write is local silence, not a network stall: the
        // server is merely flow-controlled, and dropping the connection cannot help.
        int localWait = 0;
        long lastActivity = Environment.TickCount64;
        Task? watcher = null;
        try
        {
            lr.State = LaneState.Connecting;
            // A borrowed login can block while establishing its managed data channel too.
            // Start watching before OpenAsync, or a new race cannot reclaim that lane
            // until setup times out. Non-stoppable native data opens retain the caller token.
            if (lane.CanStopEarly)
                watcher = WatchAsync();
            try
            {
                reader = await lane.OpenAsync(file, a.Position, a.End, readToken);
            }
            catch (Exception ex)
            {
                // Any failed open may have left a control reply unread — cancellation included.
                // Fault quarantines the FTP connection with deferred native teardown;
                // there is no reader to cleanly finish and return to the pool here.
                // The stall watcher cancels a hung open the same way it interrupts a read; report
                // that as the stall it is, not as the bare cancellation that implemented it.
                var stalled = ex is OperationCanceledException && !token.IsCancellationRequested &&
                    Volatile.Read(ref interrupt) == 2
                    ? new IOException($"Could not open {file.Key} within {_options.StallTimeout.TotalSeconds:0}s", ex)
                    : null;
                lane.Fault(token.IsCancellationRequested ? new OperationCanceledException(token) : stalled ?? ex);
                if (ex is OperationCanceledException && !token.IsCancellationRequested &&
                    Volatile.Read(ref interrupt) == 1)
                {
                    Log.Information("Download lane {Label} yielded while opening {File}", lane.Label, file.LocalPath);
                    return RangeOutcome.Yielded;
                }
                if (stalled != null) throw stalled;
                throw;
            }
            lr.State = LaneState.Active;
            Volatile.Write(ref lastActivity, Environment.TickCount64);

            // A file's LAST bytes only count as done once the server has confirmed end of file
            // (no extra bytes, 226). Until then the file can't look complete, so it is never
            // published unconfirmed — whether the confirmation fails, is cancelled, or the lane
            // yields first — and a resume refetches just the tail.
            while (true)
            {
                if (lane.CanStopEarly && (Volatile.Read(ref interrupt) == 1 || lane.ShouldYield))
                    return await YieldAsync();

                long remaining = a.End - a.Position;
                if (remaining <= 0)
                {
                    // A split boundary short of EOF (the final chunk returns below).
                    run.Scheduler.Release(a);
                    await reader.FinishAsync(false, token);
                    finished = true;
                    return RangeOutcome.Finished;
                }

                int want = (int)Math.Min(buffer.Length, remaining);
                int n;
                try
                {
                    n = await reader.ReadAsync(buffer.AsMemory(0, want), readToken);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && Volatile.Read(ref interrupt) != 0)
                {
                    if (Volatile.Read(ref interrupt) == 1) return await YieldAsync();
                    throw new InterruptedReadException($"No data for {_options.StallTimeout.TotalSeconds:0}s on {file.Key}");
                }
                if (n == 0)
                {
                    if (!unknownSize)
                        throw new InterruptedReadException($"Premature end of data at {a.Position} of {file.Key} (expected {a.End})");
                    await ConfirmEofAsync();
                    run.Scheduler.CompleteUnknown(a);
                    run.Scheduler.Release(a);
                    return RangeOutcome.Finished;
                }
                Volatile.Write(ref lastActivity, Environment.TickCount64);

                long allowed = run.Scheduler.Reserve(a, n);
                long offset = a.Position;
                bool finalChunk = allowed > 0 && !unknownSize && offset + allowed >= file.Size;
                if (allowed > 0)
                {
                    Volatile.Write(ref localWait, 1);
                    long writeStart = Environment.TickCount64;
                    try
                    {
                        if (BeforeStagedWrite != null) await BeforeStagedWrite();
                        await staged.WriteAsync(offset, buffer.AsMemory(0, (int)allowed), token);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                    {
                        throw new DiskFailure(ex);
                    }
                    finally { Volatile.Write(ref localWait, 0); }
                    var writeMs = Environment.TickCount64 - writeStart;
                    if (writeMs >= SlowWriteReport.TotalMilliseconds)
                        Log.Information("Download lane {Label}: local disk write took {Seconds:0}s on {File} — the target volume is saturated (not counted as a network stall)",
                            lane.Label, writeMs / 1000.0, file.LocalPath);
                    if (!finalChunk) MarkWritten(offset, allowed);
                }

                Interlocked.Add(ref lr.Bytes, n);
                if (lane is IMirrorLane mirror) mirror.RecordBytes(n);
                else _options.OnBytes?.Invoke(lane.NetworkId, n);
                var pacer = (lane as IMirrorLane)?.Pacer ?? _options.Pacer;
                if (pacer != null)
                {
                    Volatile.Write(ref localWait, 1);
                    try
                    {
                        await pacer.WaitAsync(lane.NetworkId, n, readToken);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested && Volatile.Read(ref interrupt) != 0)
                    {
                        if (Volatile.Read(ref interrupt) == 1) return await YieldAsync();
                    }
                    finally { Volatile.Write(ref localWait, 0); }
                }
                Volatile.Write(ref lastActivity, Environment.TickCount64);

                if (finalChunk)
                {
                    await ConfirmEofAsync();
                    MarkWritten(offset, allowed);
                    run.Scheduler.Release(a);
                    return RangeOutcome.Finished;
                }
            }
        }
        catch (Exception ex) when (reader != null && !finished)
        {
            // The supervisor can cancel peers as soon as EOF records the fatal error.
            // Keep that original fault on its lane even if cancellation won this race.
            lane.Fault(ex is DiskFailure df ? df.InnerException!
                : ReferenceEquals(run.Fatal?.SourceException, ex) ? ex
                : token.IsCancellationRequested ? new OperationCanceledException(token) : ex);
            throw;
        }
        finally
        {
            readCts.Cancel();
            if (watcher != null) await watcher;
            run.Scheduler.Release(a);
            run.PulseWork();
            if (reader != null)
            {
                try { await reader.DisposeAsync(); }
                catch (Exception ex) { Log.Debug(ex, "Download reader dispose failed on lane {Label}", lane.Label); }
            }
            await CommitReadyFilesAsync(run);
        }

        async Task<RangeOutcome> YieldAsync()
        {
            run.Scheduler.Release(a);
            run.PulseWork();
            await reader!.FinishAsync(false, token);
            finished = true;
            Log.Information("Download lane {Label} yielded at {Position} of {File}", lane.Label, a.Position, file.LocalPath);
            return RangeOutcome.Yielded;
        }

        void MarkWritten(long offset, long length)
        {
            run.Scheduler.Advance(a, length);
            try { staged.MarkDone(new ByteRange(offset, offset + length)); }
            catch (Exception ex) { throw new DiskFailure(ex); }
        }

        async Task ConfirmEofAsync()
        {
            try
            {
                // The EOF probe is a managed data read on stoppable lanes, so yield/stall can
                // interrupt it like any other read.
                await reader!.FinishAsync(true, readToken);
            }
            catch (RemoteFileSizeExceededException) when (lane is IMirrorLane)
            {
                InvalidateFile(run, a.FileIndex, sequential: false);
                throw new IOException($"Mirror file changed while downloading {file.Key}");
            }
            catch (RemoteFileSizeExceededException ex)
            {
                // The plan's immutable size is already disproved. Reconnecting a lane
                // cannot fix it. Stop this cohort and let the owner verify a fresh listing.
                lock (run.Gate)
                {
                    if (!token.IsCancellationRequested) run.Fatal ??= ExceptionDispatchInfo.Capture(ex);
                    run.ReplanFiles[a.FileIndex] = true;
                }
                InvalidateFile(run, a.FileIndex, sequential: false);
                Log.Information("Download plan size exceeded for {File} — refreshing source inventory", file.LocalPath);
                throw;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && Volatile.Read(ref interrupt) != 0)
            {
                // Interrupted before the server confirmed: the control channel still owes its
                // reply, so this is a lane failure (the lane is poisoned); the tail is refetched.
                throw new IOException(Volatile.Read(ref interrupt) == 1
                    ? $"Yielded before the server confirmed the end of {file.Key}"
                    : $"No end-of-file confirmation for {_options.StallTimeout.TotalSeconds:0}s on {file.Key}");
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                // Every byte arrived but the server would not confirm the file (extra bytes, no
                // 226): the remote file may not be what we fetched — fetch all of it again.
                Log.Warning("Download of {File} was not confirmed by the server — refetching it", file.LocalPath);
                InvalidateFile(run, a.FileIndex, sequential: false);
                throw;
            }
            finished = true;
        }

        async Task WatchAsync()
        {
            try
            {
                while (!readCts.IsCancellationRequested)
                {
                    await Task.Delay(WatchInterval, readCts.Token);
                    if (lane.ShouldYield)
                    {
                        Volatile.Write(ref interrupt, 1);
                        readCts.Cancel();
                        return;
                    }
                    if (Volatile.Read(ref localWait) == 1) Volatile.Write(ref lastActivity, Environment.TickCount64);
                    else if (_options.StallTimeout > TimeSpan.Zero &&
                        Environment.TickCount64 - Volatile.Read(ref lastActivity) > _options.StallTimeout.TotalMilliseconds)
                    {
                        Volatile.Write(ref interrupt, 2);
                        readCts.Cancel();
                        return;
                    }
                }
            }
            catch (OperationCanceledException) { }
        }
    }

    private static void InvalidateFile(Run run, int fileIndex, bool sequential)
    {
        run.Scheduler.Invalidate(fileIndex, sequential);
        run.Staged[fileIndex].ResetDone();
        run.PulseWork();
    }

    private async Task CommitReadyFilesAsync(Run run)
    {
        for (int i = 0; i < _files.Count; i++)
        {
            if (run.Fatal != null) return;
            if (Volatile.Read(ref run.Committed[i]) != 0 || !run.Scheduler.IsFileComplete(i)) continue;
            if (Interlocked.Exchange(ref run.Committed[i], 1) != 0) continue;
            try
            {
                if (_files[i].MirrorChecksum is { } checksum)
                {
                    try { await checksum.VerifyAsync(run.Staged[i].StagingPath, run.Cts.Token); }
                    catch (MirrorContentMismatchException)
                    {
                        lock (run.Gate) run.ReplanFiles[i] = true;
                        throw;
                    }
                }
                // An unknown-size file may have been refetched shorter than an earlier attempt.
                await run.Staged[i].CommitAsync(run.Scheduler.IsSizeUnknown(i) ? run.Scheduler.SizeOf(i) : null,
                    _options.MarkOfTheWeb);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Could not commit download {Path}", _files[i].LocalPath);
                lock (run.Gate) run.Fatal ??= ExceptionDispatchInfo.Capture(ex);
                run.Cts.Cancel();
                return;
            }
            Log.Information("Download complete: {Path}", _files[i].LocalPath);
            try { _options.OnFileCompleted?.Invoke(_files[i]); }
            catch (Exception ex) { Log.Warning(ex, "OnFileCompleted handler failed for {Path}", _files[i].LocalPath); }
        }
    }

    private static async Task DisposeLaneAsync(ISegmentLane lane)
    {
        try { await lane.DisposeAsync(); }
        catch (Exception ex) { Log.Debug(ex, "Download lane {Label} dispose failed", lane.Label); }
    }
}
