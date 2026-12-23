namespace GlDrive.Spread;

/// <param name="Abandoned">Of <paramref name="Removed"/>, requests whose owned-partial cleanup had
/// exhausted its retries; their incomplete directories stay on the site.</param>
public sealed record BulkRaceRemovalResult(int Removed, int Skipped, int Abandoned = 0);
/// <param name="Removed">The entry is gone. False when it was only stopped: its record stays until its partial copy is cleaned up.</param>
/// <param name="LeftOnSite">Cleanup had already given up, so an incomplete directory may remain on a site.</param>
public sealed record QueuedRaceRemovalResult(bool Found, bool Removed, bool LeftOnSite = false);
public sealed record BulkRaceSiteEditResult(int Changed, int Skipped, bool Saved);
public sealed record RaceBatchRequest(string Section, string ReleaseName, IReadOnlyList<string> ServerIds,
    SpreadMode Mode, string? KnownSourceServerId = null, string? KnownSourcePath = null);

public partial class SpreadManager
{
    public const int MaxManualRaceBatch = 25;

    /// <summary>Admit one explicit manual batch, save once, then let the ordinary queue worker start it.</summary>
    public IReadOnlyList<RaceStartResult> EnqueueRacesDetailed(IReadOnlyList<RaceBatchRequest> requests)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count > MaxManualRaceBatch) throw new ArgumentException($"Select at most {MaxManualRaceBatch} releases per race batch", nameof(requests));
        if (requests.Count == 0) return [];
        var results = new List<RaceStartResult>(requests.Count);
        var changed = false;
        lock (_lock)
        {
            var now = AdmissionUtcNow();
            foreach (var item in requests)
            {
                var section = SanitizeFtpPath(item.Section);
                var release = SanitizeFtpPath(item.ReleaseName);
                var request = new PersistedRace(section, release, item.ServerIds.Distinct(StringComparer.Ordinal).ToList(),
                    item.Mode, item.KnownSourceServerId, item.KnownSourcePath, now);
                if (_disposed || IsRaceNuked(request))
                {
                    results.Add(new(RaceStartOutcome.Unavailable, section, release, Reason: _disposed ? "Spread engine is stopped" : NukeHoldMessage));
                    continue;
                }
                if (MergeDuplicateNoLock(request, now, includeQueuePosition: false) is { } duplicate)
                {
                    changed |= duplicate.HintsMerged;
                    results.Add(duplicate);
                    continue;
                }
                if (IsRecentlyDeadRace(release, now, out var deadReason, out var remaining))
                {
                    results.Add(new(RaceStartOutcome.Suppressed, section, release, SuppressedFor: remaining, Reason: deadReason));
                    continue;
                }
                request = _config.Spread.MergeRaceAnnounces ? MergeRaceNoLock(request, request, true) : PredictRaceNoLock(request);
                _raceQueue.Add(request);
                changed = true;
                results.Add(new(RaceStartOutcome.Queued, section, release));
            }
            // Queue ordering can be expensive; calculate it once for the completed batch.
            var positions = EligibleQueueIndicesNoLock(now).Select((index, position) => (index, position: position + 1))
                .ToDictionary(pair => _raceQueue[pair.index].RequestId, pair => pair.position, StringComparer.Ordinal);
            for (var index = 0; index < results.Count; index++)
            {
                var result = results[index];
                if (result.Outcome is not (RaceStartOutcome.Queued or RaceStartOutcome.Duplicate)) continue;
                var request = _raceQueue.First(race => IsSameRace(race.ReleaseName, result.ReleaseName));
                var position = positions.TryGetValue(request.RequestId, out var value) ? (int?)value : null;
                results[index] = result with { QueuePosition = position,
                    Reason = result.Reason ?? (position == null ? "Waiting for connected spread pools" : null) };
            }
        }
        if (changed)
        {
            PersistQueue();
            _workers.TryRun(() => { DequeueNextRace(); return Task.CompletedTask; });
        }
        return results;
    }

    /// <summary>Change exact queued identities as one transaction, retaining live state if its local save fails.</summary>
    public BulkRaceSiteEditResult EditQueuedRaceSites(IEnumerable<string> requestIds, string serverId, bool add)
    {
        var selected = requestIds.ToHashSet(StringComparer.Ordinal);
        var changed = new List<string>();
        lock (_lock)
        {
            if (_disposed) return new(0, selected.Count, true);
            var server = _config.Servers.FirstOrDefault(site => site.Id == serverId);
            var available = server is { Enabled: true } && server.SpreadSite.Sections.Count > 0 &&
                _spreadPools.TryGetValue(serverId, out var pool) && !pool.IsDisposed;
            for (var index = 0; index < _raceQueue.Count; index++)
            {
                var request = _raceQueue[index];
                if (!selected.Contains(request.RequestId) || _controlRequestsInFlight.Contains(request.RequestId) ||
                    _startingRequests.Any(starting => IsSameRace(starting.ReleaseName, request.ReleaseName)) ||
                    _activeJobs.Any(job => IsSameRace(job.ReleaseName, request.ReleaseName))) continue;
                var result = RaceControlPolicy.EditSite(request, serverId, add, available, IsNuked(serverId, request.ReleaseName), out var updated);
                if (!result.Accepted) continue;
                _raceQueue[index] = updated!;
                _controlRequestsInFlight.Add(request.RequestId);
                changed.Add(request.RequestId);
            }
        }
        if (changed.Count == 0) return new(0, selected.Count, true);
        var saved = PersistQueue();
        lock (_lock)
            foreach (var id in changed) _controlRequestsInFlight.Remove(id);
        _workers.TryRun(() => { DequeueNextRace(); return Task.CompletedTask; });
        return new(changed.Count, selected.Count - changed.Count, saved);
    }

    /// <summary>
    /// Remove every request that is still waiting. Requests that are starting, running,
    /// under a control action, or that own uploaded files still awaiting cleanup stay.
    /// A cleanup that exhausted its retries is terminal and is removed.
    /// </summary>
    public BulkRaceRemovalResult ClearQueuedRequests()
    {
        string[] waiting;
        lock (_lock) waiting = _raceQueue.Select(request => request.RequestId).ToArray();
        return RemoveQueuedRequests(waiting);
    }

    /// <summary>Removes one waiting release and reports what really happened to its record.</summary>
    public QueuedRaceRemovalResult RemoveQueuedRelease(string section, string releaseName)
    {
        string[] spent;
        lock (_lock)
            spent = _raceQueue.Where(r => r.CleanupAbandoned && IsSameRace(r.ReleaseName, releaseName))
                .Select(r => r.RequestId).ToArray();
        // Nothing will ever retry these, so stopping them again would only leave a dead row.
        var abandoned = spent.Length > 0 ? RemoveQueuedRequests(spent).Abandoned : 0;
        var stopped = RemoveQueuedRace(section, releaseName);
        if (abandoned == 0 && !stopped) return new(false, false);
        lock (_lock)
            return new(true, !_raceQueue.Any(r => IsSameRace(r.ReleaseName, releaseName)), abandoned > 0);
    }

    /// <summary>Stop every running race. Returns how many were told to stop.</summary>
    public int StopAllJobs()
    {
        var jobs = ActiveJobs;
        foreach (var job in jobs) StopJob(job.Id);
        return jobs.Count;
    }

    internal bool DeferWaiting(string id, DateTime? when)
    {
        lock (_lock)
        {
            int index = _raceQueue.FindIndex(q => q.RequestId == id);
            if (_disposed || index < 0 || _controlRequestsInFlight.Contains(id) ||
                _startingRequests.Any(q => q.RequestId == id) || _activeRequests.Values.Any(q => q.RequestId == id)) return false;
            var q = _raceQueue[index];
            if (q.CleanupOnly || q.HasOwnedPartial || q.CleanupAbandoned ||
                (q.NextProbeAtUtc > DateTime.UtcNow && q.WaitReason != "Scheduled on iPhone") ||
                (when is { } date && q.IsExpired(date.AddMinutes(1)))) return false;
            _raceQueue[index] = q with { NextProbeAtUtc = when ?? DateTime.UtcNow.AddSeconds(1),
                WaitReason = when == null ? null : "Scheduled on iPhone" };
            ScheduleQueueWakeupNoLock();
        }
        return PersistQueue();
    }

    /// <summary>Remove only the selected still-queued identities, with no cancellation or cleanup side effects.</summary>
    public BulkRaceRemovalResult RemoveQueuedRequests(IEnumerable<string> requestIds, bool allowAbandoned = true)
    {
        var selected = requestIds.ToHashSet(StringComparer.Ordinal);
        int removed;
        var abandoned = new List<PersistedRace>();
        lock (_lock)
        {
            if (_disposed) return new(0, selected.Count);
            removed = _raceQueue.RemoveAll(request =>
            {
                var removable = selected.Contains(request.RequestId) &&
                    (request.CleanupAbandoned ? allowAbandoned : !request.HasOwnedPartial && !request.CleanupOnly) &&
                    !_controlRequestsInFlight.Contains(request.RequestId) &&
                    !_startingRequests.Any(starting => starting.RequestId == request.RequestId) &&
                    !_activeRequests.Values.Any(active => active.RequestId == request.RequestId);
                if (removable && request.CleanupAbandoned) abandoned.Add(request);
                return removable;
            });
            if (removed > 0) ScheduleQueueWakeupNoLock();
        }
        if (removed > 0) PersistQueue();
        // The only record of what stays on the site once the request is gone.
        foreach (var request in abandoned)
            foreach (var directory in request.Partial?.Directories ?? [])
                Serilog.Log.Warning("Spread queue: removed {Release} after cleanup gave up; incomplete directory {Path} on {Server} was left in place",
                    request.ReleaseName, directory.RemotePath, directory.ServerId);
        return new(removed, selected.Count - removed, abandoned.Count);
    }
}
