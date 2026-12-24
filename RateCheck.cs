using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;

namespace NetMonitor;

internal static class RateCheck
{
    public static async Task<int> Measure(string[] args)
    {
        try
        {
            long start=long.Parse(args[1]);
            int count=int.Parse(args[2]);
            if(count is <1 or >4_000_000 || Math.Abs(start-Environment.TickCount64)>15000) return 1;
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect=false }) {
                Timeout = TimeSpan.FromSeconds(90)
            };
            async Task Upload(int bytes)
            {
                using var body = new ByteArrayContent(new byte[bytes]);
                using var reply = await client.PostAsync("https://speed.cloudflare.com/__up",body);
                reply.EnsureSuccessStatusCode();
            }
            await Upload(4096);
            long wait=start-Environment.TickCount64;
            if(wait < 0) return 1;
            await Task.Delay((int)wait);
            await Upload(count);
            return (int)Math.Round(count*8d/Math.Max(1,Environment.TickCount64-start));
        }
        catch { return 1; }
    }

    // This test is only available from a uniquely named disposable copy.
    public static async Task<int> Run()
    {
        var path = Environment.ProcessPath!;
        if (!Path.GetFileName(path).StartsWith("NetMonitor-Probe-",StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path)["NetMonitor-Probe-".Length..],"N",out _)) return 2;
        using var log = new StreamWriter(new FileStream(Path.Combine(Path.GetTempPath(),
            $"NetMonitor-rate-{Environment.ProcessId}.txt"),FileMode.CreateNew,FileAccess.Write)) { AutoFlush=true };
        log.WriteLine(path);
        string control=Path.Combine(Path.GetDirectoryName(path)!,"Control-"+Guid.NewGuid().ToString("N")+".exe");
        async Task<int> Upload(string program,long start,int size)
        {
            using var process=Process.Start(new ProcessStartInfo(program,$"--upload-probe {start} {size}") {UseShellExecute=false})!;
            await process.WaitForExitAsync();
            if(process.ExitCode<=1) throw new IOException("Upload failed");
            return process.ExitCode;
        }

        try
        {
            if ((await WindowsTools.Rules()).ContainsKey(path)) return 3;
            File.Copy(path,control);
            bool passed=true;
            try
            {
                bool service=Collector.ServiceAvailable;
                using var local=service?null:new Limiter(UploadLimits.Read);
                log.WriteLine($"service={service}");
                foreach(int level in new[]{0,1,2,0})
                {
                    if(level!=0 || UploadLimits.Read().ContainsKey(path)) await WindowsTools.Apply(path,level);
                    await Task.Delay(1300);
                    long start=Environment.TickCount64+5000;
                    if(level==0)
                    {
                        int baseline=await Upload(path,start,2_000_000);
                        log.WriteLine($"Unlimited: {baseline} Kbps");
                        passed &= baseline>5500;
                        continue;
                    }
                    var rates=await Task.WhenAll(Upload(path,start,1_000_000),Upload(path,start,1_000_000),
                        Upload(control,start,2_000_000));
                    int combined=2*Math.Min(rates[0],rates[1]);
                    int limit=level==1?5000:1000;
                    log.WriteLine($"Limit {limit} Kbps: combined={combined} control={rates[2]} error={local?.Error}");
                    passed &= combined>=limit*0.70 && combined<=limit*1.05 && rates[2]>5500 && local?.Error==null;
                }
            }
            finally
            {
                if(UploadLimits.Read().ContainsKey(path)) await WindowsTools.Apply(path,0);
                File.Delete(control);
                log.WriteLine("Cleanup OK");
            }
            return passed?0:4;
        }
        catch (Exception ex) { log.WriteLine(ex); return 1; }
    }
}
