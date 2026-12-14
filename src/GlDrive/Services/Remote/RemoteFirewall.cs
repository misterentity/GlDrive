using System.Diagnostics;
using System.IO;

namespace GlDrive.Services.Remote;

internal static class RemoteFirewall
{
    // Only invoked from the desktop Apply button. Pin each allowed subnet to its own local address.
    internal static void Update(BindingAddress[] bindings, int port)
    {
        void Run(params string[] args)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"netsh.exe"))
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using var process = Process.Start(info) ?? throw new InvalidOperationException();
            if (!process.WaitForExit(15000) || process.ExitCode != 0)
                throw new InvalidOperationException("Check Windows Firewall for the GlDrive Remote rule.");
        }
        const string name = "name=GlDrive Remote private connections";
        // netsh returns 1 if a rule does not exist. Check for our own rule before requesting elevation.
        using var query = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"netsh.exe")) {
            UseShellExecute=false, CreateNoWindow=true, ArgumentList={"advfirewall","firewall","show","rule",name}
        });
        if (query != null && query.WaitForExit(5000) && query.ExitCode == 0)
            Run("advfirewall","firewall","delete","rule",name,"dir=in");
        foreach (var binding in bindings)
            Run("advfirewall","firewall","add","rule",name,"dir=in","action=allow","protocol=TCP",
                "localport="+port,"localip="+binding.Address,"remoteip="+binding.Sources,"program="+Environment.ProcessPath);
    }
}
