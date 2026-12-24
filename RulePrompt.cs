using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;

namespace NetMonitor;

internal static class RulePrompt
{
    public static async Task Apply(string path,int level)
    {
        if(Collector.Elevated)
        {
            if(path.Length>0) await WindowsTools.Apply(path,level);
            else foreach(var program in (await WindowsTools.Rules()).Keys) await WindowsTools.Apply(program,0);
            return;
        }
        var info = new ProcessStartInfo(Environment.ProcessPath!) { Verb="runas",UseShellExecute=true };
        info.ArgumentList.Add("--rule");
        info.ArgumentList.Add(level.ToString());
        info.ArgumentList.Add(path.Length==0 ? "all" : Convert.ToBase64String(Encoding.UTF8.GetBytes(path)));
        using var process = Process.Start(info)!;
        await process.WaitForExitAsync();
        if(process.ExitCode!=0) throw new InvalidOperationException(Lang.Pick("Изменение отменено.","Change cancelled."));
    }

    public static int Run(string[] args)
    {
        try
        {
            if(!Collector.Elevated || !int.TryParse(args[1],out int level) || level is <0 or >3) return 2;
            string path = args[2]=="all" ? "" : Encoding.UTF8.GetString(Convert.FromBase64String(args[2]));
            if(path.Length==0 && level!=0 || path.Length>0 && (!Path.IsPathFullyQualified(path) || path.IndexOfAny(Path.GetInvalidPathChars())>=0)) return 2;
            string operation = level switch {
                1=>"5 Mbps",2=>"1 Mbps",3=>Lang.Pick("Блокировка","Block"),
                _=>Lang.Pick("Снять ограничения","Remove limits")
            };
            var target = path.Length==0 ? Lang.Pick("Все правила NetMonitor","All NetMonitor policies") : path;
            if(MessageBox.Show($"{operation}\n{target}", "NetMonitor",MessageBoxButton.YesNo,
                MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes) return 1;
            Task.Run(()=>Apply(path,level)).GetAwaiter().GetResult();
            return 0;
        }
        catch(Exception ex) { MessageBox.Show(ex.Message); return 2; }
    }
}
