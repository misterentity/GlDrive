using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace GlDrive.Services.Remote;

internal sealed record Phone(string Id, string Name, byte[] Key, byte[] UnlockKey, bool Limited,
    DateTimeOffset Paired, DateTimeOffset LastSeen, string Address);
internal sealed record Offer(string Id, byte[] Code, bool Limited, DateTimeOffset Expires);

// Local-only state never enters remotely editable config, history or restore paths.
internal sealed class RemoteState(string file, TimeProvider? clock = null)
{
    private record Saved(RemoteOptions RemoteAccess, byte[]? Identity, Phone[] Phones);
    private readonly Lock gate = new();
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private Saved state = new(new(), null, []);
    private Offer? offer;
    public RemoteOptions Options { get { lock (gate) return state.RemoteAccess; } }
    public Phone[] Devices { get { lock (gate) return state.Phones.ToArray(); } }
    public event Action? Changed;
    public void Load()
    {
        lock (gate)
        {
            if (!File.Exists(file)) return;
            var data = ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser);
            try {
                var saved = JsonSerializer.Deserialize<Saved>(data) ?? throw new InvalidDataException();
                if (saved.RemoteAccess == null || saved.Phones == null || (saved.RemoteAccess.Enabled && saved.Identity == null))
                    throw new InvalidDataException();
                BindingAddress.Resolve(saved.RemoteAccess);
                state = saved;
            } finally { CryptographicOperations.ZeroMemory(data); }
        }
    }
    private void Save(Saved value)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value);
        var tmp = file + "." + Guid.NewGuid().ToString("N");
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(tmp, ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser));
            File.Move(tmp, file, true);
            state = value;
        } finally { CryptographicOperations.ZeroMemory(data); if (File.Exists(tmp)) File.Delete(tmp); }
    }
    public void Configure(RemoteOptions options, bool reset = false)
    {
        BindingAddress.Resolve(options);
        lock (gate)
        {
            var key = state.Identity;
            if (reset || (key == null && options.Enabled))
            {
                using var identity = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                key = identity.ExportPkcs8PrivateKey();
            }
            Save(new(options, key, reset ? [] : state.Phones));
            offer = null;
        }
        Changed?.Invoke();
    }
    public void Edit(string id, bool? limited)
    {
        lock (gate) {
            Save(state with { Phones = state.Phones.Where(d => d.Id != id || limited != null)
                .Select(d => d.Id == id ? d with { Limited = limited!.Value } : d).ToArray() });
        }
        Changed?.Invoke();
    }
    public ECDsa SigningKey()
    {
        lock (gate) {
            var key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(state.Identity ?? throw new InvalidOperationException(), out _);
            return key;
        }
    }
    public (string Id, string Link) CreateOffer(string[] endpoints, bool limited)
    {
        lock (gate) {
            if (!state.RemoteAccess.Enabled || endpoints.Length == 0) throw new InvalidOperationException("Start a private listener first.");
            using var identity = SigningKey();
            offer = new(Guid.NewGuid().ToString("N"), RandomNumberGenerator.GetBytes(32), limited, time.GetUtcNow().AddMinutes(10));
            var json = JsonSerializer.SerializeToUtf8Bytes(new {
                v = 1, endpoints, enrolCode = offer.Code, publicKeyB64 = Wire.Point(identity.ExportParameters(false)),
                pairedDeviceId = offer.Id, scope = limited ? "limited" : "full"
            });
            return (offer.Id, "gldrive://pair?offer=" + Convert.ToBase64String(json).TrimEnd('=').Replace('+','-').Replace('/','_'));
        }
    }
    public void CancelOffer(string id) { lock(gate) if (offer?.Id == id) offer = null; }
    public Phone Authenticate(JsonElement auth, byte[] transcript, string address)
    {
        var id = auth.GetProperty("id").GetString();
        var sig = auth.GetProperty("signature").GetBytesFromBase64();
        Phone phone;
        lock (gate)
        {
            if (!state.RemoteAccess.Enabled) throw new UnauthorizedAccessException();
            var now = time.GetUtcNow();
            var found = state.Phones.FirstOrDefault(d => d.Id == id);
            if (found == null) {
                if (offer == null || offer.Id != id || offer.Expires <= now ||
                    !CryptographicOperations.FixedTimeEquals(auth.GetProperty("enrolCode").GetBytesFromBase64(), offer.Code))
                    throw new UnauthorizedAccessException();
                var name = (auth.GetProperty("name").GetString() ?? "").Trim();
                if (name.Length is < 1 or > 48 || name.Any(char.IsControl)) throw new UnauthorizedAccessException();
                phone = new(offer.Id, name, auth.GetProperty("key").GetBytesFromBase64(),
                    auth.GetProperty("unlockKey").GetBytesFromBase64(), offer.Limited, now, now, address);
                using var unlock = ECDsa.Create(Wire.Import(phone.UnlockKey));
                if (phone.Key.SequenceEqual(phone.UnlockKey)) throw new UnauthorizedAccessException();
            } else {
                if (auth.TryGetProperty("enrolCode",out _)) throw new UnauthorizedAccessException();
                phone = found with { LastSeen = now, Address = address };
            }
            using var verifier = ECDsa.Create(Wire.Import(phone.Key));
            if (!verifier.VerifyHash(transcript, sig)) throw new UnauthorizedAccessException();
            Save(state with { Phones = [..state.Phones.Where(p => p.Id != phone.Id), phone] });
            if (found == null) offer = null;
        }
        Changed?.Invoke();
        return phone;
    }
}
