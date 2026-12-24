using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace NetMonitor;

internal sealed class Pacer : IDisposable
{
    const string Lib = "WinDivert.dll";
    const string Driver = "WinDivert64.sys";
    static string LibraryFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NetMonitor","WinDivert-2.2.2-A");
    // Pin the verified files against writes and replacement while the driver may be opened.
    static readonly System.Collections.Generic.List<FileStream> Verified = [];
    static readonly Lazy<IntPtr> Module = new(() => {
        static string Verify(string name,string digest)
        {
            string path = Path.Combine(LibraryFolder,name);
            if(!File.Exists(path))
            {
                Directory.CreateDirectory(LibraryFolder);
                using var resource=typeof(Pacer).Assembly.GetManifestResourceStream("NetMonitor.Driver."+name)
                    ?? throw new FileNotFoundException("Run Packaging/PrepareDriver.ps1 before building NetMonitor.",name);
                string temp=path+"."+Guid.NewGuid().ToString("N");
                try
                {
                    using(var output=File.Open(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)) resource.CopyTo(output);
                    try { File.Move(temp,path); }
                    catch(IOException) when(File.Exists(path)) { File.Delete(temp); }
                }
                finally { if(File.Exists(temp)) File.Delete(temp); }
            }
            var file = File.OpenRead(path);
            if(Convert.ToHexString(SHA256.HashData(file))!=digest)
            {
                file.Dispose();
                throw new InvalidDataException(name);
            }
            Verified.Add(file);
            return path;
        }
        Verify(Driver,"8DA085332782708D8767BCACE5327A6EC7283C17CFB85E40B03CD2323A90DDC2");
        var dll = NativeLibrary.Load(Verify(Lib,"C1E060EE19444A259B2162F8AF0F3FE8C4428A1C6F694DCE20DE194AC8D7D9A2"));
        NativeLibrary.SetDllImportResolver(typeof(Pacer).Assembly,(name,_,_)=>name==Lib?dll:IntPtr.Zero);
        return dll;
    });

    [DllImport(Lib, SetLastError=true)]
    static extern IntPtr WinDivertOpen(string filter,int layer,short priority,ulong flags);
    [DllImport(Lib, SetLastError=true)]
    static extern bool WinDivertRecv(IntPtr handle,[Out] byte[] packet,uint capacity,out uint size,[Out] byte[] address);
    [DllImport(Lib, SetLastError=true)]
    static extern bool WinDivertSend(IntPtr handle,byte[] packet,uint size,out uint sent,byte[] address);
    [DllImport(Lib)]
    static extern bool WinDivertShutdown(IntPtr handle,int how);
    [DllImport(Lib)]
    static extern bool WinDivertClose(IntPtr handle);

    public static void Check()
    {
        var h=Open("false");
        WinDivertClose(h);
    }
    static IntPtr Open(string filter,short priority=0)
    {
        _ = Module.Value;
        var h=WinDivertOpen(filter,0,priority,0);
        if(h == new IntPtr(-1) || h == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        return h;
    }

    // One monotonic transmission schedule per executable and direction, shared by all its flows.
    internal sealed class Schedule(int level)
    {
        readonly long bytesPerSecond = level==1 ? 625000 : 125000;
        long next;
        public void Wait(uint size,CancellationToken stop)
        {
            long now=Stopwatch.GetTimestamp();
            long start;
            lock(this)
            {
                // Charge before sending, including the first large loopback segment.
                next=Math.Max(next,now-Stopwatch.Frequency/50)+size*Stopwatch.Frequency/bytesPerSecond;
                start=next;
            }
            if(start>now) stop.WaitHandle.WaitOne((int)Math.Ceiling(1000d*(start-now)/Stopwatch.Frequency));
        }
    }

    readonly IntPtr handle;
    readonly CancellationTokenSource stopping = new();
    readonly Task worker;
    public Exception? Error => worker.Exception?.GetBaseException();

    internal Pacer(PortOwners.Endpoint[] endpoints,Schedule schedule,bool download)
    {
        if(endpoints.Length==0) throw new ArgumentException(nameof(endpoints));
        var match=string.Join(" or ",endpoints.Select(e=>e.Match(download)));
        // WinDivert labels both loopback directions outbound. The destination port
        // identifies delivery to a local client (including a loopback proxy).
        string direction=download ? "(inbound or loopback)" : "outbound";
        handle=Open(direction+" and ((tcp.PayloadLength > 0) or udp) and ("+match+")",download?(short)-10:(short)0);
        worker=Task.Factory.StartNew(()=>Pump(schedule),CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
    }

    void Pump(Schedule schedule)
    {
        byte[] packet=new byte[65575],address=new byte[80];
        while(WinDivertRecv(handle,packet,(uint)packet.Length,out uint size,address))
        {
            if(!stopping.IsCancellationRequested) schedule.Wait(size,stopping.Token);
            // Forward the original bytes without parsing, storing or modifying the payload.
            if(!WinDivertSend(handle,packet,size,out _,address) && !stopping.IsCancellationRequested)
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        if(!stopping.IsCancellationRequested) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public void Dispose()
    {
        stopping.Cancel();
        WinDivertShutdown(handle,1);
        try { worker.GetAwaiter().GetResult(); } catch(Win32Exception) { }
        finally { WinDivertClose(handle); stopping.Dispose(); }
    }
}
