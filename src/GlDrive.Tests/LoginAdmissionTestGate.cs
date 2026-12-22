using GlDrive.Ftp;

namespace GlDrive.Tests;

// Inject a denial at the borrow boundary without touching configured accounts.
internal sealed class LoginAdmissionTestGate(bool held, DateTime due, Exception? failure = null) : IAccountLoginGate
{
    public int Held => 0;
    public int Limit => 1;
    public int Reserved => 0;
    public int PriorityLimit => 1;
    public int GeneralLimit => 1;
    public Task<bool> TryAcquireAsync(CancellationToken ct, TimeSpan? timeout = null, bool priority = false) =>
        held ? throw new FtpLoginHeldException("deferred", false, due, siteHealthHold: true)
             : throw (failure ?? new InvalidOperationException("connection failed"));
    public void Release(bool priority = false) => throw new InvalidOperationException("No permit was granted");
    public void TightenTo(int newLimit) { }
}
