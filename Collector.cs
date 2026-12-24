using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net.NetworkInformation;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace NetMonitor;

// A single local client can select one adapter. No administrative commands cross this pipe.
internal sealed class Collector : ServiceBase
{
    const string ServiceKey = @"HKEY_LOCAL_MACHINE\SOFTWARE\NetMonitor";
    const string Pipe = "NetMonitor.Counters.1";
    static readonly SecurityIdentifier SystemAccount = new(WellKnownSidType.LocalSystemSid,null);
    static string? Owner => Registry.GetValue(ServiceKey,"Owner",null) as string;
    public static bool Installed => string.Equals(Environment.ProcessPath,
        Registry.GetValue(ServiceKey,"InstallPath",null) as string,StringComparison.OrdinalIgnoreCase);
    public static bool ServiceAvailable
    {
        get {
            try {
                using var service = new ServiceController("NetMonitorCollector");
                return service.Status==ServiceControllerStatus.Running && Registry.GetValue(ServiceKey,"InstallPath",null) is string exe &&
                    File.Exists(exe) && Version.TryParse(System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).FileVersion,out var version) && version>=new Version(0,4,0);
            }
            catch (Exception ex) when(ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
        }
    }
    public static bool UseService => Installed && WindowsIdentity.GetCurrent().User?.Value == Owner;
    public static bool Elevated => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    readonly CancellationTokenSource stop = new();
    Task? server;
    Limiter? limiter;
    public Collector() => ServiceName = "NetMonitorCollector";
    protected override void OnStart(string[] args)
    {
        var user = new SecurityIdentifier(Owner ?? throw new InvalidOperationException("Missing installation owner"));
        limiter = new Limiter(UploadLimits.Read);
        server = Task.Run(()=>Listen(user,stop.Token));
    }
    protected override void OnStop()
    {
        stop.Cancel();
        limiter?.Dispose();
        server?.Wait(TimeSpan.FromSeconds(8));
    }

    internal record Entry(string Name,string Path,long Down,long Up,long Rx,long Tx,long Local);
    internal record Frame(int Lost,Entry[] Rows,string? LimitError);

    async Task Listen(SecurityIdentifier user,CancellationToken token)
    {
        var acl = new PipeSecurity();
        acl.SetOwner(SystemAccount);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),
            PipeAccessRights.FullControl,AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(SystemAccount,PipeAccessRights.FullControl,AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(user,PipeAccessRights.ReadWrite,AccessControlType.Allow));
        while(!token.IsCancellationRequested)
        {
            try
            {
                using var pipe = NamedPipeServerStreamAcl.Create(Pipe,PipeDirection.InOut,1,
                    PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.FirstPipeInstance,4096,65536,acl);
                await pipe.WaitForConnectionAsync(token);
                byte[] selector = new byte[16];
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await pipe.ReadExactlyAsync(selector,timeout.Token);
                var id = new Guid(selector);
                var adapter = id == Guid.Empty ? null : NetworkInterface.GetAllNetworkInterfaces()
                    .First(a=>Guid.TryParse(a.Id,out var guid) && guid==id);
                using var capture = new Traffic {
                    Addresses = adapter?.GetIPProperties().UnicastAddresses.Select(a=>a.Address).ToHashSet()
                };
                capture.Start();
                while(capture.Error==null)
                {
                    await Task.Delay(1000,token);
                    var rows = capture.Sample().Select(r=>new Entry(r.Name,r.Path,r.Down,r.Up,r.Rx,r.Tx,r.Local)).ToArray();
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(new Frame(capture.Lost,rows,limiter?.Error));
                    if(bytes.Length>MaxFrame) throw new InvalidDataException();
                    timeout.CancelAfter(TimeSpan.FromSeconds(8));
                    await pipe.WriteAsync(BitConverter.GetBytes(bytes.Length),timeout.Token);
                    await pipe.WriteAsync(bytes,timeout.Token);
                }
            }
            catch (Exception) when (token.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (ex is not (IOException or OperationCanceledException))
                    try { System.Diagnostics.EventLog.WriteEntry("Application","NetMonitor: "+ex.Message,System.Diagnostics.EventLogEntryType.Warning); }
                    catch (Exception) { }
                await Task.Delay(500);
            }
        }
    }

    const int MaxFrame = 16*1024*1024;
    public static async Task Receive(Guid selector,Action<Frame> update,CancellationToken token)
    {
        using var pipe = new NamedPipeClientStream(".",Pipe,PipeDirection.InOut,
            PipeOptions.Asynchronous,TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(8000,token);
        if(!SystemAccount.Equals(pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier))))
            throw new UnauthorizedAccessException("Unexpected service identity");
        await pipe.WriteAsync(selector.ToByteArray(),token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        byte[] size = new byte[4];
        while(true)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            await pipe.ReadExactlyAsync(size,timeout.Token);
            int count = BitConverter.ToInt32(size);
            if(count is <=0 or >MaxFrame) throw new InvalidDataException();
            var data = new byte[count];
            await pipe.ReadExactlyAsync(data,timeout.Token);
            update(JsonSerializer.Deserialize<Frame>(data) ?? throw new InvalidDataException());
        }
    }
}
