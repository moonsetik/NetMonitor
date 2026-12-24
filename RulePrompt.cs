using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;

namespace NetMonitor;

internal static class RulePrompt
{
    public static async Task Apply(string path,RatePolicy level)
    {
        if(Collector.Elevated)
        {
            if(path.Length>0) await WindowsTools.Apply(path,level);
            else foreach(var program in (await WindowsTools.Rules()).Keys) await WindowsTools.Apply(program,default);
            return;
        }
        var info = new ProcessStartInfo(Environment.ProcessPath!) { Verb="runas",UseShellExecute=true };
        info.ArgumentList.Add("--rule");
        info.ArgumentList.Add(level.Code);
        info.ArgumentList.Add(path.Length==0 ? "all" : Convert.ToBase64String(Encoding.UTF8.GetBytes(path)));
        using var process = Process.Start(info)!;
        await process.WaitForExitAsync();
        if(process.ExitCode!=0) throw new InvalidOperationException(Lang.Pick("Изменение отменено.","Change cancelled."));
    }

    public static int Run(string[] args)
    {
        try
        {
            if(!Collector.Elevated || !RatePolicy.Parse(args[1],out var level)) return 2;
            string path = args[2]=="all" ? "" : Encoding.UTF8.GetString(Convert.FromBase64String(args[2]));
            if(path.Length==0 && level!=default || path.Length>0 && (!Path.IsPathFullyQualified(path) || path.IndexOfAny(Path.GetInvalidPathChars())>=0)) return 2;
            string operation = level.Label;
            var target = path.Length==0 ? Lang.Pick("Все правила NetMonitor","All NetMonitor policies") : path;
            if(MessageBox.Show($"{operation}\n{target}", "NetMonitor",MessageBoxButton.YesNo,
                MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes) return 1;
            Task.Run(()=>Apply(path,level)).GetAwaiter().GetResult();
            return 0;
        }
        catch(Exception ex) { MessageBox.Show(ex.Message); return 2; }
    }
}
