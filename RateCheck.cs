using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace NetMonitor;

internal static class RateCheck
{
    const int Size=2_000_000;
    const int TimeoutSeconds=60;

    static async Task Exchange(NetworkStream stream, bool send, int size, CancellationToken token)
    {
        byte[] data=new byte[size], ack=new byte[1];
        if(send)
        {
            await stream.WriteAsync(data,token);
            await stream.ReadExactlyAsync(ack,token);
        }
        else
        {
            await stream.ReadExactlyAsync(data,token);
            await stream.WriteAsync(ack,token);
        }
    }

    public static async Task<int> Measure(string[] args)
    {
        try
        {
            if(args.Length!=5 || args[1]!="sync") return 1;
            int count=int.Parse(args[2]);
            bool down=args[3]=="down";
            int port=int.Parse(args[4]);
            if(count is <1 or >Size) return 1;
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(TimeoutSeconds));
            var token=deadline.Token;
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect=false });
            using var socket=new TcpClient();
            if(port!=0) await socket.ConnectAsync(IPAddress.Loopback,port,token);

            async Task Transfer(int bytes)
            {
                if(port!=0)
                {
                    await Exchange(socket.GetStream(),!down,bytes,token);
                    return;
                }
                if(down)
                {
                    using var download=await client.GetAsync($"https://speed.cloudflare.com/__down?bytes={bytes}",token);
                    download.EnsureSuccessStatusCode();
                    if((await download.Content.ReadAsByteArrayAsync(token)).Length!=bytes) throw new IOException("Incorrect download size");
                    return;
                }
                using var body = new ByteArrayContent(new byte[bytes]);
                using var reply = await client.PostAsync("https://speed.cloudflare.com/__up",body,token);
                reply.EnsureSuccessStatusCode();
            }
            await Transfer(4096);
            Console.WriteLine("ready");
            await Console.Out.FlushAsync();
            if(!long.TryParse(await Console.In.ReadLineAsync(token),out long start)) return -5;
            long wait=start-Environment.TickCount64;
            if(wait is <0 or >10000) return -2;
            await Task.Delay((int)wait,token);
            await Transfer(count);
            return (int)Math.Round(count*8d/Math.Max(1,Environment.TickCount64-start));
        }
        catch(HttpRequestException e) { return -(int)(e.StatusCode ?? HttpStatusCode.BadGateway); }
        catch(OperationCanceledException) { return -3; }
        catch(IOException) { return -4; }
        catch { return -1; }
    }

    // Start only after every client has connected and completed a warm-up exchange.
    sealed class Gate(int participants)
    {
        readonly TaskCompletionSource<long> signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<long> Ready(CancellationToken token)
        {
            if(Interlocked.Decrement(ref participants)==0) signal.TrySetResult(Environment.TickCount64+1200);
            return signal.Task.WaitAsync(token);
        }
        public void Cancel() => signal.TrySetCanceled();
    }

    static async Task<int> Worker(string program,Gate gate,int size,bool down,bool loopback)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(TimeoutSeconds+5));
        var token=deadline.Token;
        using var server=new TcpListener(IPAddress.Loopback,0);
        if(loopback) server.Start(1);
        int port=loopback ? ((IPEndPoint)server.LocalEndpoint).Port : 0;
        string direction=down?"down":"up";
        using var process=Process.Start(new ProcessStartInfo(program,$"--upload-probe sync {size} {direction} {port}") {
            UseShellExecute=false, RedirectStandardOutput=true, RedirectStandardInput=true })!;
        try
        {
            using var peer=loopback ? await server.AcceptTcpClientAsync(token) : null;
            if(peer!=null) await Exchange(peer.GetStream(),down,4096,token);
            if(await process.StandardOutput.ReadLineAsync(token)!="ready")
                throw new IOException($"Worker not ready ({direction})");
            long start=await gate.Ready(token);
            await process.StandardInput.WriteLineAsync(start.ToString());
            process.StandardInput.Close();
            if(peer!=null)
            {
                await Task.Delay((int)Math.Max(0,start-Environment.TickCount64),token);
                await Exchange(peer.GetStream(),down,size,token);
            }
            await process.WaitForExitAsync(token);
            if(process.ExitCode<=1) throw new IOException($"Transfer failed ({direction}, code {process.ExitCode})");
            return process.ExitCode;
        }
        catch
        {
            gate.Cancel();
            process.StandardInput.Close();
            if(!process.HasExited) await process.WaitForExitAsync();
            throw;
        }
    }

    public static async Task<int> Run(bool loopback)
    {
        string host=Environment.ProcessPath!;
        if (!Path.GetFileName(host).StartsWith("NetMonitor-Probe-",StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(Path.GetFileNameWithoutExtension(host)["NetMonitor-Probe-".Length..],"N",out _)) return 2;
        using var log = new StreamWriter(new FileStream(Path.Combine(Path.GetTempPath(),
            $"NetMonitor-rate-{Environment.ProcessId}.txt"),FileMode.CreateNew,FileAccess.Write)) { AutoFlush=true };
        string target=Path.Combine(Path.GetDirectoryName(host)!,"RateWorker-"+Guid.NewGuid().ToString("N")+".exe");
        log.WriteLine(target);
        try
        {
            if ((await WindowsTools.Rules()).ContainsKey(target)) return 3;
            File.Copy(host,target);
            bool passed=true;
            try
            {
                bool service=Collector.ServiceAvailable;
                using var local=service?null:new Limiter(UploadLimits.Read);
                log.WriteLine($"service={service} loopback={loopback}");
                foreach(var policy in new RatePolicy[] { default, new(1,0), new(0,1), new(2,1), new(1,2), default })
                {
                    if(policy.Limited || UploadLimits.Read().ContainsKey(target)) await WindowsTools.Apply(target,policy);
                    await Task.Delay(1200);
                    var gate=new Gate(loopback?6:2);
                    async Task<int> Direction(bool down)
                    {
                        if(!loopback) return await Worker(target,gate,Size,down,false);
                        var rates=await Task.WhenAll(Worker(target,gate,Size/2,down,true),Worker(target,gate,Size/2,down,true));
                        return 2*Math.Min(rates[0],rates[1]);
                    }
                    var result=await Task.WhenAll(Direction(true),Direction(false),
                        loopback?Worker(host,gate,Size,true,true):Task.FromResult(0),
                        loopback?Worker(host,gate,Size,false,true):Task.FromResult(0));
                    bool Matches(int actual,int mode)
                    {
                        int cap=RatePolicy.Mbps(mode)*1000;
                        return cap==0 ? actual>5500 : actual>=cap*0.70 && actual<=cap*1.05;
                    }
                    bool ok=Matches(result[0],policy.Down) && Matches(result[1],policy.Up) &&
                        (!loopback || Matches(result[2],0) && Matches(result[3],0)) && local?.Error==null;
                    string control=loopback ? $" control={result[2]}/{result[3]}" : "";
                    log.WriteLine($"Mbps cap down/up={RatePolicy.Mbps(policy.Down)}/{RatePolicy.Mbps(policy.Up)} Kbps observed={result[0]}/{result[1]}{control} ok={ok} {local?.Error}");
                    passed &= ok;
                }
            }
            finally
            {
                if(UploadLimits.Read().ContainsKey(target)) await WindowsTools.Apply(target,default);
                File.Delete(target);
                log.WriteLine("Cleanup OK");
            }
            return passed?0:4;
        }
        catch (Exception ex) { log.WriteLine(ex); return 1; }
    }
}
