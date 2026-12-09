using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using DbxMySqlDebugger.Logging;

namespace DbxMySqlDebugger.Connections;

/// <summary>
/// Manages local TCP port-forwarding SSH tunnels (<c>ssh -N -L 127.0.0.1:localPort:remoteHost:remotePort</c>)
/// for quick-connect profiles using the OS native OpenSSH client (Windows 10/11, macOS, Linux).
/// Automatically terminates tunnel processes on disconnect or sidecar shutdown.
/// </summary>
public sealed class SshTunnelManager : IDisposable
{
    private sealed class TunnelHandle : IDisposable
    {
        public required Process Process { get; init; }
        public required ushort LocalPort { get; init; }

        public void Dispose()
        {
            try
            {
                if (!Process.HasExited) Process.Kill(entireProcessTree: true);
            }
            catch { }
            try { Process.Dispose(); } catch { }
        }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, TunnelHandle> _tunnels = new(StringComparer.Ordinal);

    /// <summary>
    /// Opens (or replaces) an SSH tunnel for <paramref name="connectionId"/> and returns the
    /// local forwarded <c>(127.0.0.1, localPort)</c>.
    /// </summary>
    public async Task<(string Host, ushort Port)> OpenAsync(
        string connectionId,
        string sshHost,
        ushort sshPort,
        string sshUser,
        string? sshKeyPath,
        string targetHost,
        ushort targetPort,
        Log log,
        CancellationToken cancellation,
        string? sshProxyJump = null)
    {
        Close(connectionId);
        var localPort = AllocateFreeLocalPort();
        var psi = new ProcessStartInfo("ssh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        psi.ArgumentList.Add("-N");
        psi.ArgumentList.Add("-T");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("BatchMode=yes");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ExitOnForwardFailure=yes");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ServerAliveInterval=30");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ConnectTimeout=10");
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(sshPort.ToString());
        if (!string.IsNullOrWhiteSpace(sshKeyPath))
        {
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(sshKeyPath.Trim());
        }
        if (!string.IsNullOrWhiteSpace(sshProxyJump))
        {
            psi.ArgumentList.Add("-J");
            psi.ArgumentList.Add(sshProxyJump.Trim());
        }
        psi.ArgumentList.Add("-L");
        psi.ArgumentList.Add($"127.0.0.1:{localPort}:{targetHost}:{targetPort}");
        psi.ArgumentList.Add($"{sshUser}@{sshHost}");

        Process proc;
        try
        {
            proc = Process.Start(psi) ?? throw new IOException("Failed to launch ssh process.");
        }
        catch (Exception ex)
        {
            throw new IOException($"Could not start SSH tunnel (ensure OpenSSH 'ssh' is on PATH): {ex.Message}", ex);
        }

        // Wait up to 8 seconds for the local forwarded port to start listening.
        var deadline = Stopwatch.StartNew();
        var ready = false;
        while (deadline.Elapsed < TimeSpan.FromSeconds(8))
        {
            cancellation.ThrowIfCancellationRequested();
            if (proc.HasExited)
            {
                var err = await proc.StandardError.ReadToEndAsync(CancellationToken.None);
                proc.Dispose();
                throw new IOException($"SSH tunnel exited ({proc.ExitCode}): {err.Trim()}");
            }
            try
            {
                using var probe = new TcpClient();
                await probe.ConnectAsync(IPAddress.Loopback, localPort, cancellation);
                ready = true;
                break;
            }
            catch (SocketException)
            {
                await Task.Delay(120, cancellation);
            }
        }

        if (!ready)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            var err = string.Empty;
            try { err = await proc.StandardError.ReadToEndAsync(CancellationToken.None); } catch { }
            proc.Dispose();
            throw new TimeoutException($"Timed out opening SSH tunnel to {sshUser}@{sshHost}:{sshPort}. {err.Trim()}");
        }

        var handle = new TunnelHandle { Process = proc, LocalPort = localPort };
        lock (_gate) _tunnels[connectionId] = handle;
        log.Info($"SSH tunnel opened for {connectionId}: 127.0.0.1:{localPort} -> {targetHost}:{targetPort} via {sshUser}@{sshHost}:{sshPort}");
        return ("127.0.0.1", localPort);
    }

    public void Close(string connectionId)
    {
        TunnelHandle? existing;
        lock (_gate)
        {
            if (!_tunnels.Remove(connectionId, out existing)) return;
        }
        existing.Dispose();
    }

    public void Dispose()
    {
        TunnelHandle[] all;
        lock (_gate)
        {
            all = _tunnels.Values.ToArray();
            _tunnels.Clear();
        }
        foreach (var h in all) h.Dispose();
    }

    private static ushort AllocateFreeLocalPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return (ushort)port;
    }
}
