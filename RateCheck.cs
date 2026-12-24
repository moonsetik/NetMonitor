using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;

namespace NetMonitor;

internal static class RateCheck
{
    public static async Task<int> Measure()
    {
        try {
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect=false }) {
                Timeout = TimeSpan.FromSeconds(90)
            };
            async Task Upload(int count)
            {
                using var body = new ByteArrayContent(new byte[count]);
                using var reply = await client.PostAsync("https://speed.cloudflare.com/__up",body);
                reply.EnsureSuccessStatusCode();
            }
            await Upload(4096);
            const int size = 4_000_000;
            var watch = Stopwatch.StartNew();
            await Upload(size);
            return (int)Math.Round(size*8e-3/watch.Elapsed.TotalSeconds);
        } catch { return 1; }
    }

    // Only use a disposable copy. Never modify the policies of the actual application.
    public static async Task<int> Run()
    {
        var path = Environment.ProcessPath!;
        if (!Path.GetFileName(path).StartsWith("NetMonitor-Probe-",StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path)["NetMonitor-Probe-".Length..],"N",out _)) return 2;
        using var log = new StreamWriter(new FileStream(Path.Combine(Path.GetTempPath(),
            $"NetMonitor-rate-{Environment.ProcessId}.txt"),FileMode.CreateNew,FileAccess.Write)) { AutoFlush=true };
        log.WriteLine(path);
        try
        {
            if ((await WindowsTools.Rules()).ContainsKey(path)) return 3;
            try
            {
                foreach (int level in new[] {0,1,2})
                {
                    if (level != 0) await WindowsTools.Apply(path,level);
                    await Task.Delay(2000);
                    using var process = Process.Start(new ProcessStartInfo(path,"--upload-probe"){UseShellExecute=false})!;
                    await process.WaitForExitAsync();
                    if(process.ExitCode <= 0 || process.ExitCode == 1) throw new IOException("Upload failed");
                    log.WriteLine($"level={level} Kbps={process.ExitCode}");
                }
            }
            finally
            {
                await WindowsTools.Apply(path,0);
                log.WriteLine("Cleanup OK");
            }
            return 0;
        }
        catch (Exception ex) { log.WriteLine(ex); return 1; }
    }
}
