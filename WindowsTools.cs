using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace NetMonitor;

internal record Connection(string Name, int Pid, string Protocol, string Local, string Remote, string State);

internal static class WindowsTools
{
    static async Task<string> Run(string file, params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, file)) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach(var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45)); }
        catch (TimeoutException) { if (!process.HasExited) process.Kill(); throw; }
        if (process.ExitCode != 0)
        {
            string details = (await errors).Trim();
            throw new InvalidOperationException(details.Length > 0 ? details :
                (Lang.English ? $"{Path.GetFileName(file)} exited with code {process.ExitCode}." : $"{Path.GetFileName(file)} завершился с кодом {process.ExitCode}."));
        }
        return await output;
    }

    public static async Task<Connection[]> Connections()
    {
        var raw = await Run("netstat.exe","-ano");
        var names = new Dictionary<int,string>();
        var rows = new List<Connection>();
        foreach(var line in raw.Split('\n'))
        {
            var f = Regex.Split(line.Trim(), @"\s+");
            if (f.Length < 4 || f[0] is not ("TCP" or "UDP") || !int.TryParse(f[^1],out int pid)) continue;
            if (!names.TryGetValue(pid,out string? name))
            {
                try { using var p = Process.GetProcessById(pid); name = p.ProcessName; }
                catch { name = "—"; }
                names[pid] = name;
            }
            rows.Add(new(name,pid,f[0],f[1],f[2],f.Length > 4 ? f[3] : "—"));
        }
        return rows.OrderBy(x => x.Name).ToArray();
    }

    static Task<string> PowerShell(string script) =>
        Run(@"WindowsPowerShell\v1.0\powershell.exe", "-NoProfile","-NonInteractive","-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes("""
                [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
                $ErrorActionPreference = 'Stop'
                $ProgressPreference = 'SilentlyContinue'
                
                try {
                """ + "\n" + script + "\n" + """
                } catch {
                    [Console]::Error.WriteLine($_.Exception.Message)
                    exit 1
                }
                exit 0
                """)));

    public static async Task<Dictionary<string,RatePolicy>> Rules()
    {
        var raw = await PowerShell("""
            Get-NetQosPolicy | Where-Object Name -like 'NetMonitor.v1.*' | ForEach-Object {
                if ($_.ThrottleRate -eq 5000000) { '1' + $_.AppPathName } else { '2' + $_.AppPathName }
            }
            Get-NetFirewallRule -All | Where-Object Group -eq 'NetMonitor.v1' |
              Get-NetFirewallApplicationFilter | ForEach-Object { '3' + $_.Program }
            """);
        var result = new Dictionary<string,RatePolicy>(StringComparer.OrdinalIgnoreCase);
        foreach(var line in raw.Split('\n',StringSplitOptions.TrimEntries))
            if (line.Length > 1 && line[0] is >= '1' and <= '3') result[line[1..]] = line[0]=='3' ? RatePolicy.Block : new RatePolicy(0,line[0]-'0');
        foreach(var pair in UploadLimits.Read()) result[pair.Key]=pair.Value;
        return result;
    }

    public static async Task Apply(string path, RatePolicy level)
    {
        if(!level.Valid) throw new ArgumentOutOfRangeException(nameof(level));
        if(level.Limited) Pacer.Check();
        var previous = (await Rules()).GetValueOrDefault(path);
        bool legacy = previous.Limited && !UploadLimits.Read().ContainsKey(path);
        try
        {
            await SetRule(path,level);
            if ((await Rules()).GetValueOrDefault(path) != level)
                throw new InvalidOperationException(Lang.Pick("Windows не подтвердила применение правила.","Windows did not confirm the policy."));
        }
        catch (Exception error)
        {
            try
            {
                await SetRule(path,previous,legacy);
                if ((await Rules()).GetValueOrDefault(path) != previous)
                    throw new InvalidOperationException(Lang.Pick("Восстановление не подтверждено.","Restore could not be verified."));
            }
            catch (Exception rollback)
            {
                throw new InvalidOperationException((Lang.English ? $"Check Windows rules. {error.Message}\n{rollback.Message}" : $"Проверьте правила Windows. {error.Message}\n{rollback.Message}"), error);
            }
            throw new InvalidOperationException(Lang.Pick("Предыдущий режим восстановлен. ","Previous mode restored. ") + error.Message,error);
        }
    }

    static async Task SetRule(string path, RatePolicy level,bool legacy=false)
    {
        if (!Path.IsPathFullyQualified(path) || !level.Valid) throw new ArgumentException(Lang.Pick("Недопустимое правило","Invalid policy"));
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        var data = Convert.ToBase64String(Encoding.Unicode.GetBytes(path));
        await PowerShell($$"""
            $path = [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('{{data}}'))
            $id = 'NetMonitor.v1.{{id}}'
            $level = {{(legacy ? level.Up : level.Blocked ? 3 : 0)}}
            Get-NetQosPolicy | Where-Object Name -eq $id | Remove-NetQosPolicy -Confirm:$false
            Get-NetFirewallRule -All | Where-Object Group -eq 'NetMonitor.v1' |
              Where-Object Name -in @("$id.Inbound","$id.Outbound") | Remove-NetFirewallRule
            if ($level -eq 3) {
                foreach ($dir in 'Outbound','Inbound') {
                    New-NetFirewallRule -Name "$id.$dir" -DisplayName "NetMonitor $dir $path" -Group 'NetMonitor.v1' -Direction $dir -Action Block -Program $path -Profile Any | Out-Null
                }
            } elseif ($level -gt 0) {
                $rate = if ($level -eq 1) {5000000} else {1000000}
                New-NetQosPolicy -Name $id -AppPathNameMatchCondition $path -ThrottleRateActionBitsPerSecond $rate -NetworkProfile All | Out-Null
            }
            """);
        UploadLimits.Set(id,path,legacy?default:level);
    }
}
