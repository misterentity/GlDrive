using System.IO;
using System.Text.Json;
using GlDrive.Config;
using GlDrive.Downloads;
using Xunit;

namespace GlDrive.Tests;

public class DownloadShutdownReliabilityTests
{
    private sealed class TrackingContext : SynchronizationContext
    {
        private int _posts;
        public int Posts => Volatile.Read(ref _posts);

        public override void Post(SendOrPostCallback callback, object? state)
        {
            Interlocked.Increment(ref _posts);
            base.Post(callback, state);
        }
    }

    [Fact]
    public async Task Idle_workers_can_drain_without_posting_to_the_startup_dispatcher()
    {
        var path = Path.Combine(Path.GetTempPath(), $"shutdown-{Guid.NewGuid():N}.json");
        var manager = new DownloadManager(DownloadStore.ForFile(path), null!, null!, new DownloadConfig());
        try
        {
            var dispatcher = new TrackingContext();
            var previous = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(dispatcher);
                manager.Start();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }

            await Task.Run(() => manager.StopAsync());
            Assert.Equal(0, dispatcher.Posts);
            manager.Start();
            await manager.StopAsync();
        }
        finally
        {
            manager.Dispose();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Manager_restarts_only_after_workers_stop_and_cannot_restart_after_disposal()
    {
        var id = "lifecycle-test-" + Guid.NewGuid().ToString("N");
        var path = Path.Combine(ConfigManager.AppDataPath, $"downloads-{id}.json");
        var store = new DownloadStore(id);
        // Empty queue: exercise the real lifecycle without contacting any server.
        var manager = new DownloadManager(store, null!, null!, new DownloadConfig());
        try
        {
            manager.Start();
            Assert.Throws<InvalidOperationException>(() => manager.Start());
            await manager.StopAsync();
            manager.Start();
            await manager.StopAsync();
            manager.Dispose();
            manager.Dispose();
            Assert.Throws<ObjectDisposedException>(() => manager.Start());
        }
        finally
        {
            manager.Dispose();
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(DownloadStatus.Downloading, true, DownloadStatus.Queued)]
    [InlineData(DownloadStatus.Extracting, true, DownloadStatus.Queued)]
    [InlineData(DownloadStatus.Cancelled, true, DownloadStatus.Cancelled)]
    [InlineData(DownloadStatus.Downloading, false, DownloadStatus.Cancelled)]
    public void Shutdown_preserves_resumable_work_but_user_cancellation_stays_cancelled(
        DownloadStatus current, bool stopping, DownloadStatus expected)
        => Assert.Equal(expected, DownloadManager.StatusAfterCancellation(current, stopping));

    [Fact]
    public void Flush_persists_pending_state_and_late_updates_do_not_touch_disposed_timer()
    {
        var id = "shutdown-test-" + Guid.NewGuid().ToString("N");
        var path = Path.Combine(ConfigManager.AppDataPath, $"downloads-{id}.json");
        var store = new DownloadStore(id);
        try
        {
            var item = new DownloadItem();
            store.Add(item);
            item.DownloadedBytes = 123;
            store.Update(item);
            store.Flush();
            store.Flush();
            store.Update(item);
            store.Save();

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(123, doc.RootElement[0].GetProperty("downloadedBytes").GetInt64());
        }
        finally
        {
            store.Flush();
            File.Delete(path);
        }
    }
}
