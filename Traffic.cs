using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace NetMonitor;

internal record Usage(string Name, string Path, long Down, long Up, long Rx, long Tx)
{
    public long Total => Down + Up;
    public string Volume => Format(Total);
    public string Mode { get; set; } = "Без лимита";
    public string Key => Path.Length > 0 ? Path : Name;
    public string Received => Format(Down);
    public string Sent => Format(Up);
    public string Download => Format(Rx) + "/с";
    public string Upload => Format(Tx) + "/с";
    public static string Format(long bytes)
    {
        string[] units = ["Б","КБ","МБ","ГБ","ТБ","ПБ","ЭБ"];
        double value = bytes;
        int i = 0;
        while (value >= 1000 && i < units.Length-1) { value /= 1000; i++; }
        return $"{value:0.##} {units[i]}";
    }
}

internal sealed class Traffic : IDisposable
{
    sealed class Counter(string name, string path)
    {
        public readonly string Name = name, Path = path;
        public long Down, Up, LastDown, LastUp;
    }

    readonly Dictionary<int, Counter> processes = new();
    readonly Dictionary<string, Counter> totals = new(StringComparer.OrdinalIgnoreCase);
    readonly object gate = new();
    readonly Stopwatch timer = Stopwatch.StartNew();
    TraceEventSession? session;
    public volatile string? Error;

    public void Start()
    {
        session = new TraceEventSession("NetMonitor-" + Environment.ProcessId);
        // Accessing Source starts the session, so the kernel provider must come first.
        session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP | KernelTraceEventParser.Keywords.Process);
        var source = session.Source;
        var k = source.Kernel;
        k.ProcessStart += e => processes.Remove(e.ProcessID);
        k.ProcessStop += e => processes.Remove(e.ProcessID);
        k.TcpIpRecv += e => Count(e.ProcessID, e.size, true);
        k.TcpIpSend += e => Count(e.ProcessID, e.size, false);
        k.UdpIpRecv += e => Count(e.ProcessID, e.size, true);
        k.UdpIpSend += e => Count(e.ProcessID, e.size, false);
        k.TcpIpRecvIPV6 += e => Count(e.ProcessID, e.size, true);
        k.TcpIpSendIPV6 += e => Count(e.ProcessID, e.size, false);
        k.UdpIpRecvIPV6 += e => Count(e.ProcessID, e.size, true);
        k.UdpIpSendIPV6 += e => Count(e.ProcessID, e.size, false);
        timer.Restart();
        Task.Run(() => {
            try { source.Process(); Error = "Сбор событий завершён"; }
            catch (Exception ex) { Error = ex.Message; }
        });
    }

    internal void Count(int pid, int size, bool incoming)
    {
        if (size <= 0) return;
        if (!processes.TryGetValue(pid, out var c))
        {
            string path = "", name = "PID " + pid;
            try {
                using var p = Process.GetProcessById(pid);
                name = p.ProcessName;
                if (pid > 4) path = p.MainModule?.FileName ?? "";
            } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            var key = path.Length > 0 ? path : name;
            lock (gate)
            {
                if (!totals.TryGetValue(key, out c))
                    totals[key] = c = new(path.Length > 0 ? Path.GetFileName(path) : name, path);
            }
            processes[pid] = c;
        }
        if (incoming) System.Threading.Interlocked.Add(ref c.Down, size);
        else System.Threading.Interlocked.Add(ref c.Up, size);
    }

    public Usage[] Sample()
    {
        var seconds = Math.Max(.001, timer.Elapsed.TotalSeconds);
        timer.Restart();
        lock (gate)
        {
            return totals.Values.Select(c => {
                long d = System.Threading.Interlocked.Read(ref c.Down), u = System.Threading.Interlocked.Read(ref c.Up);
                var row = new Usage(c.Name,c.Path,d,u,(long)((d-c.LastDown)/seconds),(long)((u-c.LastUp)/seconds));
                c.LastDown = d;
                c.LastUp = u;
                return row;
            }).OrderByDescending(r => r.Total).ToArray();
        }
    }

    public void Dispose() => session?.Dispose();
}
