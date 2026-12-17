using System.Diagnostics;
using System.Security.Principal;
using System.Threading;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using TrayStats.Models;

namespace TrayStats.Services;

// Kernel network events report actual TCP/UDP bytes and the owning process,
// unlike process I/O counters, which also include disk and pipe activity.
internal sealed class ProcessNetworkSampler : IDisposable
{
    private readonly object _lifecycleLock = new();
    private readonly object _trafficLock = new();
    private Dictionary<int, (long Received, long Sent)> _traffic = new();
    private TraceEventSession? _session;
    private Task? _reader;
    private Task? _startup;
    // Bumped by every Start and Stop so a starter sleeping between
    // retries can detect that it has been superseded and bail out.
    private int _startGeneration;
    private long _lastSample;
    private volatile string _status = "Collecting application network activity…";

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_session != null || _startup != null) return;

            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            {
                _status = "Use Restart as Admin to see application network usage.";
                return;
            }

            lock (_trafficLock)
            {
                _traffic.Clear();
                _lastSample = Stopwatch.GetTimestamp();
            }

            int generation = ++_startGeneration;
            _status = "Starting application network tracking…";
            _startup = Task.Run(() => StartSession(generation));
        }
    }

    // Enabling the kernel network provider can fail transiently with
    // ERROR_NOT_ENOUGH_MEMORY, for example right after an RDP handoff while
    // the kernel is churning session resources. Retry with a growing delay
    // before giving up.
    private void StartSession(int generation)
    {
        const int maxAttempts = 5;
        for (int attempt = 1; ; attempt++)
        {
            lock (_lifecycleLock)
            {
                if (generation != _startGeneration) return;
            }

            try
            {
                TraceEventSession session;
                try
                {
                    session = new TraceEventSession($"TrayStats-Network-{Environment.ProcessId}");
                }
                catch (Exception ex)
                {
                    throw new Exception($"start the trace session: {ex.Message}", ex);
                }
                lock (_lifecycleLock)
                {
                    // Stop() may have run since the loop check above, which
                    // would make this starter stale. A stale starter must not
                    // publish a live session: it would leak the kernel trace
                    // session and race the new starter over _session.
                    if (generation != _startGeneration)
                    {
                        session.Dispose();
                        return;
                    }
                    _session = session;
                }
                try
                {
                    // Accessing Source starts the session. Kernel providers must be
                    // enabled first; they cannot be added to an already-started session.
                    session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP);
                }
                catch (Exception ex)
                {
                    throw new Exception($"enable the kernel network provider: {ex.Message}", ex);
                }
                var source = session.Source;
                source.Kernel.TcpIpRecv += e => Record(e.ProcessID, e.size, false);
                source.Kernel.TcpIpSend += e => Record(e.ProcessID, e.size, true);
                source.Kernel.TcpIpRecvIPV6 += e => Record(e.ProcessID, e.size, false);
                source.Kernel.TcpIpSendIPV6 += e => Record(e.ProcessID, e.size, true);
                source.Kernel.UdpIpRecv += e => Record(e.ProcessID, e.size, false);
                source.Kernel.UdpIpSend += e => Record(e.ProcessID, e.size, true);
                source.Kernel.UdpIpRecvIPV6 += e => Record(e.ProcessID, e.size, false);
                source.Kernel.UdpIpSendIPV6 += e => Record(e.ProcessID, e.size, true);
                Task reader = Task.Run(() =>
                {
                    try { source.Process(); }
                    catch (Exception ex)
                    {
                        _status = $"Application network tracking stopped: {ex.Message}";
                        Debug.WriteLine($"Network event reader: {ex.Message}");
                    }
                }
                );
                lock (_lifecycleLock)
                {
                    _reader = reader;
                    _startup = null;
                }
                _status = "Collecting application network activity…";
                return;
            }
            catch (Exception ex)
            {
                lock (_lifecycleLock)
                {
                    _session?.Dispose();
                    _session = null;
                }

                if (attempt >= maxAttempts)
                {
                    lock (_lifecycleLock)
                    {
                        _startup = null;
                    }
                    _status = $"Application network tracking could not {ex.Message}";
                    Debug.WriteLine($"Network event session: {ex}");
                    return;
                }

                Debug.WriteLine($"Network event session attempt {attempt} failed ({ex.Message}); retrying in {3 * attempt}s");
                Thread.Sleep(TimeSpan.FromSeconds(3 * attempt));
            }
        }
    }

    private void Record(int processId, int bytes, bool upload)
    {
        if (processId < 0 || bytes <= 0) return;
        lock (_trafficLock)
        {
            _traffic.TryGetValue(processId, out var current);
            _traffic[processId] = upload
                ? (current.Received, current.Sent + bytes)
                : (current.Received + bytes, current.Sent);
        }
    }

    public (List<NetApplicationData> Applications, string Status) Sample()
    {
        Dictionary<int, (long Received, long Sent)> traffic;
        double elapsed;
        lock (_trafficLock)
        {
            var now = Stopwatch.GetTimestamp();
            elapsed = Stopwatch.GetElapsedTime(_lastSample, now).TotalSeconds;
            _lastSample = now;
            traffic = _traffic;
            _traffic = new();
        }

        var grouped = new Dictionary<string, (long Received, long Sent)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (pid, bytes) in traffic)
        {
            string name;
            try
            {
                using var process = Process.GetProcessById(pid);
                name = process.ProcessName;
            }
            catch
            {
                // Keep traffic from processes that exited during the sample.
                name = $"Process {pid}";
            }

            grouped.TryGetValue(name, out var previous);
            grouped[name] = (previous.Received + bytes.Received, previous.Sent + bytes.Sent);
        }

        var applications = grouped
            .OrderByDescending(p => p.Value.Received + p.Value.Sent)
            .ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .Select(p => new NetApplicationData
            {
                Name = p.Key,
                DownloadBytesPerSec = p.Value.Received / Math.Max(elapsed, 0.001),
                UploadBytesPerSec = p.Value.Sent / Math.Max(elapsed, 0.001)
            }
            )
            .ToList();

        var status = _status;
        if (_session != null && _reader is { IsCompleted: false })
        {
            status = applications.Count == 0 ? "No application network activity." : string.Empty;
        }
        return (applications, status);
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            _startGeneration++;
            _startup = null;
            _session?.Dispose();
            _session = null;
            _reader?.Wait(TimeSpan.FromSeconds(2));
            _reader = null;
            lock (_trafficLock) _traffic.Clear();
        }
    }

    public void Dispose() => Stop();
}
