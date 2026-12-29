using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace CustomVnc;

// Runs the ssh program that Windows and macOS include, so that a port on this computer leads to the
// remote computer's VNC port (5900). Screen, keys and passwords all travel inside this tunnel.
class SshTunnel : IDisposable
{
    Process? ssh;
    volatile string lastError = "";
    int localPort;

    public void Start(string login, int sshPort)
    {
        CheckLogin(login);
        localPort = FindFreePort();
        var start = new ProcessStartInfo(FindSsh()) { UseShellExecute = false };
        // "cat" does nothing but wait. But only when a command runs does the ssh server
        // send small packets at once (TCP_NODELAY). In a bare tunnel (ssh -N) it holds them back, which can
        // delay the end of each picture by a network round trip.
        // It also ends by itself if this app goes away, because its input closes.
        foreach (string a in new[] { "-T", "-L", "127.0.0.1:" + localPort + ":localhost:5900",
                     "-o", "ExitOnForwardFailure=yes", "-o", "ServerAliveInterval=15", "-p", sshPort.ToString(), login, "cat" })
            start.ArgumentList.Add(a);

        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        if (!OperatingSystem.IsWindows())
        {
            // On Windows ssh opens a console window for its questions. Elsewhere there is no console,
            // so ssh runs this app again to ask them in a small window. See AskPass.
            start.Environment["SSH_ASKPASS"] = Environment.ProcessPath!;
            start.Environment["SSH_ASKPASS_REQUIRE"] = "force";
            start.Environment[AskPass.Variable] = "1";
            start.RedirectStandardError = true;
        }
        try { ssh = Process.Start(start)!; }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new Exception(OperatingSystem.IsWindows()
                ? "Windows' ssh.exe was not found. Add OpenSSH Client in Settings > System > Optional features."
                : "The ssh program was not found.");
        }
        if (start.RedirectStandardError)
        {
            ssh.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) lastError = e.Data.Trim(); };
            ssh.BeginErrorReadLine();
        }
    }

    // The login ends up on a command line, so refuse anything that ssh could read as an option.
    public static void CheckLogin(string login)
    {
        if (login.Length == 0 || login[0] == '-') throw new Exception("Enter the SSH login as user@address.");
        foreach (char c in login)
            if (!char.IsLetterOrDigit(c) && !"@.-_:%\\".Contains(c))
                throw new Exception("The SSH login has a character that isn't allowed: " + c);
    }

    // ssh opens the local port only after signing in, so keep trying until it does.
    public TcpClient WaitAndConnect(Func<bool> cancelled)
    {
        while (true)
        {
            if (cancelled()) throw new OperationCanceledException();
            if (ssh!.HasExited)
            {
                Thread.Sleep(100);   // let its last words arrive
                throw new Exception("SSH closed before it connected. " + (lastError.Length > 0 ? lastError
                    : "Check the login by running ssh in a terminal."));
            }
            var tcp = new TcpClient(AddressFamily.InterNetwork);
            try { tcp.Connect(IPAddress.Loopback, localPort); return tcp; }
            catch (SocketException) { tcp.Close(); Thread.Sleep(300); }
        }
    }

    static int FindFreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    static string FindSsh()
    {
        string builtIn = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe") : "/usr/bin/ssh";
        return File.Exists(builtIn) ? builtIn : "ssh";
    }

    public void Dispose()
    {
        if (ssh == null) return;
        try { if (!ssh.HasExited) ssh.Kill(true); } catch (Exception) { }
        ssh.Dispose();
        ssh = null;
    }
}
