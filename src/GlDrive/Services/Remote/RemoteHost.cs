using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using GlDrive.Config;
using GlDrive.Services.Automation;
using GlDrive.Downloads;
using Serilog;

namespace GlDrive.Services.Remote;

internal sealed class RemoteHost : IDisposable
{
    private readonly Lock sync = new();
    internal CarAccess Car { get; } = new();
    internal CarSummary Dashboard() => (Registry.PhoneExtras ?? throw new InvalidOperationException()).Car(FreeBytes());
    internal RemoteState State { get; }
    internal AutomationRegistry Registry { get; }
    private readonly AppConfig config;
    private readonly ConcurrentDictionary<string,RemoteSession> sessions = new();
    private readonly SemaphoreSlim capacity = new(4);
    private readonly Dictionary<IPAddress,(DateTimeOffset Start,int Count)> failures = [];
    private readonly List<(BindingAddress Bind,TcpListener Server,CancellationTokenSource Scope)> listeners = [];
    private CancellationTokenSource epoch = new();
    private bool disposed;
    internal string? Fault { get; private set; }
    public event Action? Updated;
    internal string[] Endpoints { get { lock(sync) return listeners.Select(p=>p.Bind.Url(State.Options.Port)).ToArray(); } }
    internal BindingAddress[] Bindings { get { lock(sync) return listeners.Select(p=>p.Bind).ToArray(); } }
    internal string[] Roots() => config.Downloads.CategoryPaths.Values.Concat([config.Downloads.LocalPath,
        config.Library.MovieRoot, config.Library.TvRoot, config.Library.StagingRoot]).Where(Path.IsPathFullyQualified).Distinct().ToArray();
    internal long? FreeBytes()
    {
        try
        {
            var root = ProblemsService.LocalDriveRoot(config.Downloads.LocalPath);
            if (root == null) return null;
            var disk = new DriveInfo(root);
            return disk.DriveType == DriveType.Fixed ? disk.AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    internal RemoteHost(RemoteState state, AppConfig config, AutomationRegistry registry)
    {
        State = state;
        Registry = registry;
        this.config = config;
        NetworkChange.NetworkAddressChanged += AddressChanged;
        State.Changed += Inform;
    }
    private void Inform() => Updated?.Invoke();
    private System.Threading.Timer? _samples;
    public void Start()
    {
        _samples ??= new(StorageHistory.Collect,null,TimeSpan.FromSeconds(10),TimeSpan.FromHours(1));
        try { State.Load(); Rebind(); }
        catch (Exception ex) { Fault = "Remote settings could not be loaded. Access is off."; Log.Warning(ex,"Remote startup failed"); }
    }
    public void Apply(RemoteOptions options,bool reset = false)
    {
        State.Configure(options,reset);
        Rebind();
    }
    internal void Edit(string id, bool? limited)
    {
        State.Edit(id,limited);
        Car.Remove(id);
        if (sessions.TryGetValue(id,out var active)) active.Close();
    }
    private void AddressChanged(object? sender,EventArgs e)
    {
        if (!State.Options.Enabled) return;
        try { Rebind(networkChange:true); } catch (Exception ex) { Log.Warning(ex,"Remote address refresh failed"); }
    }
    private void Stop()
    {
        epoch.Cancel();
        Car.Clear();
        foreach (var pair in listeners) { pair.Server.Stop(); pair.Scope.Dispose(); }
        listeners.Clear();
        foreach (var session in sessions.Values) session.Close();
    }
    private void Rebind(bool networkChange=false)
    {
        lock (sync)
        {
            if (disposed) return;
            if (!networkChange) { Stop(); epoch.Dispose(); epoch = new(); }
            var desired = State.Options.Enabled ? BindingAddress.Resolve(State.Options) : [];
            foreach (var old in listeners.Where(p=>!desired.Contains(p.Bind)).ToArray()) {
                old.Scope.Cancel();
                old.Server.Stop();
                old.Scope.Dispose();
                listeners.Remove(old);
            }
            Fault = null;
            if (State.Options.Enabled) {
                foreach (var bind in desired.Where(b=>!listeners.Any(p=>p.Bind==b))) {
                    var server = new TcpListener(bind.Address,State.Options.Port);
                    try {
                        server.ExclusiveAddressUse = true;
                        server.Start(8);
                        var scope = CancellationTokenSource.CreateLinkedTokenSource(epoch.Token);
                        listeners.Add((bind,server,scope));
                        _ = AcceptLoop(server,bind,scope.Token);
                    } catch (SocketException ex) { server.Stop(); Fault = $"Could not bind {bind.Address} ({ex.SocketErrorCode})."; }
                }
            }
        }
        if (networkChange) Notify("endpoints");
        Inform();
    }
    private async Task AcceptLoop(TcpListener server,BindingAddress bind,CancellationToken ct)
    {
        while (!ct.IsCancellationRequested) {
            try {
                var client = await server.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                var ip = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
                if (!bind.Sources.Contains(ip)) { AuditFailure(); client.Dispose(); continue; }
                _ = Accept(client,ct);
            } catch (Exception) when (ct.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) { break; }
            catch (InvalidOperationException) { break; }
            catch (SocketException) { await Task.Delay(500).ConfigureAwait(false); }
        }
    }
    internal bool Blocked(IPAddress address, bool failed)
    {
        lock (sync) {
            var now = DateTimeOffset.UtcNow;
            var (start,count) = failures.GetValueOrDefault(address);
            if (count >= 5 && now-start < TimeSpan.FromMinutes(10)) return true;
            if (!failed) return false;
            if (now-start >= TimeSpan.FromMinutes(1)) { start = now; count = 0; }
            if (failures.Count >= 2048 && !failures.ContainsKey(address))
                failures.Remove(failures.MinBy(p=>p.Value.Start).Key);
            failures[address] = (++count >= 5 ? now : start, count);
            return count >= 5;
        }
    }
    private void AuditFailure() => Registry.Audit?.Invoke(new(Guid.NewGuid().ToString("N"),"remote","Remote","remote.auth",
        JsonSerializer.SerializeToElement(new {}),"denied",0));
    internal async Task Accept(TcpClient client,CancellationToken ct)
    {
        var ip = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
        if (Blocked(ip,false) || !capacity.Wait(0)) { client.Dispose(); AuditFailure(); return; }
        using (client)
        using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct))
        using (lifetime.Token.Register(client.Dispose))
        {
            bool verified = false;
            try {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                using var ws = await Upgrade.Accept(client.GetStream(),timeout.Token).ConfigureAwait(false);
                using var identity = State.SigningKey();
                using var wire = await Wire.Handshake(ws,identity,timeout.Token);
                var auth = await wire.Receive(timeout.Token,4096);
                if (auth.GetProperty("type").GetString() == "car_status")
                {
                    var id = auth.GetProperty("id").GetString();
                    var proof = auth.GetProperty("proof").GetBytesFromBase64();
                    if (!State.Options.Enabled || !Car.Valid(State.Devices.FirstOrDefault(d=>d.Id==id),wire.Hash,proof))
                        throw new UnauthorizedAccessException();
                    verified = true;
                    var data = Dashboard();
                    if (Car.Valid(State.Devices.FirstOrDefault(d=>d.Id==id),wire.Hash,proof))
                        await wire.Send(new { type = "car_status", data },timeout.Token);
                    return;
                }
                if (auth.GetProperty("type").GetString() != "auth") throw new InvalidDataException();
                timeout.Token.ThrowIfCancellationRequested();
                var device = State.Authenticate(auth,wire.Hash,ip.ToString());
                verified = true;
                var session = new RemoteSession(this,device,wire,lifetime);
                lock (sync) {
                    if (ct.IsCancellationRequested || !State.Devices.Any(d=>d.Id==device.Id && d.Limited==device.Limited)) return;
                    if (sessions.TryGetValue(device.Id,out var old)) old.Close();
                    sessions[device.Id] = session;
                }
                try { await session.Run(); }
                finally { sessions.TryRemove(new KeyValuePair<string,RemoteSession>(device.Id,session)); }
            } catch (Exception ex) {
                if (!verified && !ct.IsCancellationRequested) {
                    Blocked(ip,true);
                    AuditFailure();
                }
                Log.Debug("Remote connection ended ({Kind})",ex.GetType().Name);
            } finally { capacity.Release(); }
        }
    }

    internal void Notify(string area)
    {
        if (sessions.IsEmpty) return;
        foreach (var session in sessions.Values) session.Notify(area);
    }
    internal void OperationChanged(string operation)
    {
        var topic = AutomationRiskPolicy.Family(operation);
        Notify(topic switch { "spread"=>"races","problems" or "notifications"=>"alerts","config"=>"servers",_=>topic });
    }
    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= AddressChanged;
        State.Changed -= Inform;
        _samples?.Dispose();
        lock(sync) { if (disposed) return; disposed=true; Stop(); epoch.Dispose(); }
    }
}
