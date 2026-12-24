using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace NetMonitor;

internal record Usage(string Name, string Path, long Down, long Up, long Rx, long Tx)
{
    public long Total => Down + Up;
    public string Volume => Format(Total);
    public string Mode { get; set; } = Lang.Pick("Без лимита","Unlimited");
    public string Key => Path.Length > 0 ? Path : Name;
    public string Received => Format(Down);
    public string Sent => Format(Up);
    public long Local { get; init; }
    public string Share { get; set; } = "";
    public System.Windows.Media.ImageSource? Icon { get; set; }
    public static bool Bits { get; set; }
    public static string Rate(long bytes) => Bits ? (Lang.English ? $"{bytes / 125000d:0.###} Mbps" : $"{bytes / 125000d:0.###} Мбит/с") : Format(bytes) + Lang.Pick("/с","/s");
    public string Download => Rate(Rx);
    public string Upload => Rate(Tx);
    public static string Format(long bytes)
    {
        string[] units = [Lang.Pick("Б","B"),Lang.Pick("КБ","KB"),Lang.Pick("МБ","MB"),Lang.Pick("ГБ","GB"),Lang.Pick("ТБ","TB"),Lang.Pick("ПБ","PB"),Lang.Pick("ЭБ","EB")];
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
        public long Down, Up, LastDown, LastUp, Local;
    }

    readonly Dictionary<int, Counter> processes = new();
    readonly Dictionary<string, Counter> totals = new(StringComparer.OrdinalIgnoreCase);
    readonly object gate = new();
    readonly Stopwatch timer = Stopwatch.StartNew();
    TraceEventSession? session;
    public volatile string? Error;

    public HashSet<IPAddress>? Addresses { get; init; }
    public Guid? RemoteAdapter { get; init; }
    CancellationTokenSource? reader;
    volatile Usage[] remote = [];
    int remoteLost;
    public volatile string? LimitError;
    public bool Connected { get; private set; }
    public int Lost => session?.EventsLost ?? remoteLost;
    void Connect(Guid adapter)
    {
        reader?.Cancel();
        var current = reader = new CancellationTokenSource();
        Error = null;
        Connected = false;
        var baseline = remote.ToDictionary(r=>r.Key);
        _ = Task.Run(async () => {
            try
            {
                await Collector.Receive(adapter, frame => {
                    if(current != reader) return;
                    var next = new Dictionary<string,Usage>(baseline);
                    foreach(var item in frame.Rows)
                    {
                        var key = item.Path.Length == 0 ? item.Name : item.Path;
                        baseline.TryGetValue(key,out var b);
                        next[key] = new Usage(item.Name,item.Path,item.Down+(b?.Down??0),item.Up+(b?.Up??0),item.Rx,item.Tx)
                        { Local = item.Local+(b?.Local??0) };
                    }
                    remote = next.Values.OrderByDescending(x=>x.Total).ToArray();
                    remoteLost = frame.Lost;
                    LimitError = frame.LimitError;
                    Connected = true;
                },current.Token);
            }
            catch(Exception ex) { if(current == reader && !current.IsCancellationRequested) Error = ex.Message; }
        });
    }
    public void Start()
    {
        if(RemoteAdapter is Guid id) { Connect(id); return; }
        session?.Dispose();
        processes.Clear();
        Error = null;
        session = new TraceEventSession("NetMonitor-" + Environment.ProcessId);
        // Accessing Source starts the session, so the kernel provider must come first.
        session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP | KernelTraceEventParser.Keywords.Process);
        var source = session.Source;
        var k = source.Kernel;
        k.ProcessStart += e => processes.Remove(e.ProcessID);
        k.ProcessStop += e => processes.Remove(e.ProcessID);
        k.TcpIpRecv += e => Count(e.ProcessID, e.size, true, e.saddr, e.daddr);
        k.TcpIpSend += e => Count(e.ProcessID, e.size, false, e.saddr, e.daddr);
        k.UdpIpRecv += e => Count(e.ProcessID, e.size, true, e.saddr, e.daddr);
        k.UdpIpSend += e => Count(e.ProcessID, e.size, false, e.saddr, e.daddr);
        k.TcpIpRecvIPV6 += e => Count(e.ProcessID, e.size, true, e.saddr, e.daddr);
        k.TcpIpSendIPV6 += e => Count(e.ProcessID, e.size, false, e.saddr, e.daddr);
        k.UdpIpRecvIPV6 += e => Count(e.ProcessID, e.size, true, e.saddr, e.daddr);
        k.UdpIpSendIPV6 += e => Count(e.ProcessID, e.size, false, e.saddr, e.daddr);
        timer.Restart();
        var owner = session;
        Task.Run(() => {
            try { source.Process(); if (owner == session) Error = Lang.Pick("Сбор событий завершён","Event capture stopped"); }
            catch (Exception ex) { if (owner == session) Error = ex.Message; }
        });
    }

    internal void Count(int pid, int size, bool incoming, IPAddress? source = null, IPAddress? destination = null)
    {
        if (Addresses != null && !Addresses.Contains((incoming ? destination : source)!)) return;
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
        if (IsLocal(incoming ? source : destination)) Interlocked.Add(ref c.Local,size);
        if (incoming) System.Threading.Interlocked.Add(ref c.Down, size);
        else System.Threading.Interlocked.Add(ref c.Up, size);
    }

    internal static bool IsLocal(IPAddress? address)
    {
        if (address == null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6Multicast) return true;
        Span<byte> b = stackalloc byte[16];
        address.TryWriteBytes(b,out int n);
        if (n == 16) return (b[0] & 0xfe) == 0xfc;
        return b[0] is 0 or 10 or >= 224 || b[0] == 172 && b[1] is >= 16 and <= 31 ||
            b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254;
    }

    public Usage[] Sample()
    {
        if (RemoteAdapter != null) return remote;
        var seconds = Math.Max(.001, timer.Elapsed.TotalSeconds);
        timer.Restart();
        lock (gate)
        {
            return totals.Values.Select(c => {
                long d = System.Threading.Interlocked.Read(ref c.Down), u = System.Threading.Interlocked.Read(ref c.Up);
                var row = new Usage(c.Name,c.Path,d,u,(long)((d-c.LastDown)/seconds),(long)((u-c.LastUp)/seconds)) { Local = Interlocked.Read(ref c.Local) };
                c.LastDown = d;
                c.LastUp = u;
                return row;
            }).OrderByDescending(r => r.Total).ToArray();
        }
    }

    public void Dispose() { reader?.Cancel(); session?.Dispose(); }
}
