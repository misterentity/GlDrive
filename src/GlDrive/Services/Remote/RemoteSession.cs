using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GlDrive.Services.Automation;

namespace GlDrive.Services.Remote;

internal sealed class RemoteSession(RemoteHost host, Phone phone, Wire channel, CancellationTokenSource lifetime)
{
    private sealed record Review(TaskCompletionSource<byte[]?> Completion);
    private readonly ConcurrentDictionary<string,Review> reviews = new();
    private readonly ConcurrentDictionary<string,byte> changes = new();
    private readonly SemaphoreSlim signal = new(0);
    private readonly Lock gate = new();
    private DateTimeOffset unlockedUntil;
    private long lockGeneration;
    private int inFlight;
    private CancellationToken Token => lifetime.Token;
    internal string Id => phone.Id;
    internal void Close() { try { lifetime.Cancel(); } catch (ObjectDisposedException) { } }
    internal void Notify(string topic)
    {
        if (changes.TryAdd(topic, 1)) signal.Release();
    }
    private async Task Push()
    {
        try {
            while (!Token.IsCancellationRequested) {
                await signal.WaitAsync(Token);
                await Task.Delay(500, Token);
                while (signal.Wait(0)) { }
                foreach (var area in changes.Keys)
                    if (changes.TryRemove(area,out _)) {
                        if (area == "endpoints") await channel.Send(new { type = "endpoints", endpoints=host.Endpoints },Token);
                        else await channel.Send(new { type = "changed", area }, Token);
                    }
            }
        } catch { Close(); }
    }
    internal async Task Run()
    {
        await channel.Send(new { type = "ready", v = 1, endpoints = host.Endpoints,
            version = typeof(RemoteHost).Assembly.GetName().Version?.ToString(), limited = phone.Limited,
            carStatus = true, unlockMinutes = host.State.Options.UnlockMinutes }, Token);
        var push = Push();
        var work = new List<Task>();
        try {
            while (!Token.IsCancellationRequested)
            {
                var message = await channel.Receive(Token);
                var type = message.GetProperty("type").GetString();
                if (type == "lock") {
                    lock (gate) { unlockedUntil = default; lockGeneration++; }
                    foreach (var review in reviews.Values) review.Completion.TrySetResult(null);
                    continue;
                }
                if (type == "proof") {
                    var ticket = message.GetProperty("ticket").GetString()!;
                    if (reviews.TryGetValue(ticket, out var review))
                        review.Completion.TrySetResult(message.TryGetProperty("signature",out var sig) ? sig.GetBytesFromBase64() : null);
                    continue;
                }
                var id = message.GetProperty("id").GetString();
                if (!Guid.TryParseExact(id, "D", out _)) throw new InvalidDataException();
                if (type == "unpair") {
                    host.Car.Remove(phone.Id);
                    host.State.Edit(phone.Id,null);
                    await channel.Send(new { id, result = new { unpaired=true } },Token);
                    return;
                }
                if (Interlocked.Increment(ref inFlight) > 2) {
                    Interlocked.Decrement(ref inFlight);
                    await channel.Send(new { id, error = "busy" }, Token);
                    continue;
                }
                work.RemoveAll(t=>t.IsCompleted);
                work.Add(Handle(id!,type,message));
            }
        } finally {
            Close();
            foreach (var r in reviews.Values) r.Completion.TrySetResult(null);
            await Task.WhenAll(work.Append(push));
        }
    }
    private async Task Handle(string id, string? type, JsonElement message)
    {
        try {
            var grant = new PhoneGrant(phone,host.State,host.Roots(),Token,
                (name,args,desc,ct)=>ReviewAsync(id,name,args,desc,ct));
            object? result;
            if (type == "car") {
                var name = message.GetProperty("name").GetString();
                Token.ThrowIfCancellationRequested();
                if (name == "disable") { host.Car.Remove(phone.Id); result = new { disabled = true }; }
                else if (name == "enable") result = new { secret = host.Car.Issue(phone), data = host.Dashboard() };
                else if (name == "read") result = new { data = host.Dashboard() };
                else throw new InvalidDataException();
            } else if (type == "tools") {
                result = host.Registry.Tools.Concat(PhoneRequests.Catalog).Where(grant.Visible).Select(t=>t.ToProtocol()).ToArray();
            } else if (type is "call" or "job") {
                var name = type == "job" ? "app.jobs_get" : message.GetProperty("name").GetString()!;
                var args = message.GetProperty("arguments");
                if (host.Registry.Access == null) throw new UnauthorizedAccessException();
                result = await host.Registry.CallAsync(name,args,Token,grant.Principal);
                if (name == "app.status" && result is JsonElement status && status.TryGetProperty("version",out _)) {
                    var summary = status.EnumerateObject().ToDictionary(p=>p.Name,p=>(object?)p.Value);
                    summary["freeBytes"] = host.FreeBytes();
                    summary["transport"] = "Encrypted private WebSocket";
                    result = summary;
                }
                if (!host.Registry.Tools.Any(t => t.Name == name && t.ReadOnly)) host.OperationChanged(name);
            } else throw new InvalidDataException();
            await channel.Send(new { id, result },Token);
        } catch (Exception ex) {
            if (!Token.IsCancellationRequested) {
                var error = ex switch {
                    AutomationDeniedException denied => denied.Code,
                    ArgumentException => "invalid_arguments",
                    KeyNotFoundException => "not_found",
                    OperationCanceledException => "cancelled",
                    _ => "operation_failed"
                };
                try { await channel.Send(new { id, error },Token); } catch { Close(); }
            }
        } finally { Interlocked.Decrement(ref inFlight); }
    }
    private async Task<bool> ReviewAsync(string id, string name, JsonElement args, string description, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct,Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var ticket = Guid.NewGuid().ToString("N");
        var binding = JsonSerializer.SerializeToUtf8Bytes(new { ticket, id, name, args, description, session = channel.Hash });
        var digest = SHA256.HashData(binding);
        bool fresh;
        long generation;
        lock (gate) { fresh = DateTimeOffset.UtcNow >= unlockedUntil; generation = lockGeneration; }
        var review = new Review(new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!reviews.TryAdd(ticket,review)) return false;
        try {
            await channel.Send(new { type = "step_up_required", id, ticket, name, digest, fresh, description },deadline.Token);
            var sig = await review.Completion.Task.WaitAsync(deadline.Token);
            if (sig == null) return false;
            using var key = ECDsa.Create(Wire.Import(fresh ? phone.UnlockKey : phone.Key));
            if (!key.VerifyData(digest,sig,HashAlgorithmName.SHA256)) return false;
            int seconds;
            lock (gate) {
                if (generation != lockGeneration || !fresh && DateTimeOffset.UtcNow >= unlockedUntil) return false;
                if (fresh) unlockedUntil = DateTimeOffset.UtcNow.AddMinutes(host.State.Options.UnlockMinutes);
                seconds = (int)Math.Max(0,(unlockedUntil-DateTimeOffset.UtcNow).TotalSeconds);
            }
            await channel.Send(new { type = "unlocked", seconds },deadline.Token);
            return !deadline.IsCancellationRequested;
        } catch (OperationCanceledException) { return false; }
        finally { reviews.TryRemove(ticket,out _); }
    }
}
