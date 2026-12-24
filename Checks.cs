using System;
using System.IO;
using System.Linq;
using System.Windows.Controls;
using PdfSharp.Pdf.IO;

namespace NetMonitor;

internal static class Checks
{
    // Exercise only a new, unused path. Never accept a user-provided program here.
    public static int CheckPolicies()
    {
        var target = Path.Combine(Path.GetTempPath(), $"NetMonitor-{Guid.NewGuid():N}.exe");
        using var log = new StreamWriter(new FileStream(Path.Combine(Path.GetTempPath(),
            $"NetMonitor-rules-{Environment.ProcessId}.txt"),FileMode.CreateNew,FileAccess.Write)) { AutoFlush = true };
        log.WriteLine(target);
        try
        {
            try
            {
                foreach (var level in new RatePolicy[] { new(1,0), new(0,2), new(1,2), new(2,1), RatePolicy.Block })
                {
                    WindowsTools.Apply(target,level).GetAwaiter().GetResult();
                    var policies = WindowsTools.Rules().GetAwaiter().GetResult();
                    if (!policies.TryGetValue(target,out var actual) || actual != level)
                        throw new InvalidOperationException($"Expected {level}, got {actual}");
                    log.WriteLine($"OK {level}");
                }
            }
            finally
            {
                WindowsTools.Apply(target,default).GetAwaiter().GetResult();
                if (WindowsTools.Rules().GetAwaiter().GetResult().ContainsKey(target))
                    throw new InvalidOperationException("Не удалось удалить тестовое правило.");
                log.WriteLine("Cleanup OK");
            }
            return 0;
        } catch (Exception ex) { log.WriteLine(ex); return 1; }
    }

    static void CheckUpdate()
    {
        using var payload = new MemoryStream(new byte[] {1,2,3});
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload));
        using var json = System.Text.Json.JsonDocument.Parse($$"""
        {"tag_name":"v0.3.0","draft":false,"prerelease":false,"assets":[
          {"name":"NetMonitor-0.3.0-portable.zip","digest":"sha256:{{sha}}","size":3},
          {"name":"NetMonitor-0.3.0-x64.msi","digest":"sha256:{{sha}}","size":3}]}
        """);
        foreach(var msi in new[]{true,false})
        {
            var pkg = Package.Select(json.RootElement,msi,new Version(0,2,0))!;
            pkg.Verify(payload);
            if(pkg.Msi!=msi || Package.Select(json.RootElement,msi,new Version(0,3,0))!=null)
                throw new InvalidOperationException("Update version");
            using var changed = new MemoryStream(new byte[] {1,2,4});
            try { pkg.Verify(changed); throw new InvalidOperationException("Update checksum"); }
            catch(InvalidDataException) { }
        }
    }

    public static int Run()
    {
        try {
            if (!PortOwners.Processes(Environment.ProcessPath!).Contains(Environment.ProcessId)) return 16;
            if (typeof(Pacer).Assembly.GetManifestResourceStream("NetMonitor.Driver.WinDivert64.sys") is not { Length: > 0 }) return 17;
            if (!UploadLimits.Decode([Environment.ProcessPath!,"1"],out var old) || old != new RatePolicy(0,1)) return 18;
            foreach(int down in new[]{0,1,2})
            foreach(int up in new[]{0,1,2})
            {
                var pair = new RatePolicy(down,up);
                if(!RatePolicy.Parse(pair.Code,out var decoded) || decoded!=pair) return 19;
                if(pair.Limited && (!UploadLimits.Decode([Environment.ProcessPath!,up.ToString(),down.ToString()],out var saved) || saved!=pair)) return 20;
            }
            CheckUpdate();
            if (!MainWindow.AboveLimit(1,900000) || MainWindow.AboveLimit(2,125000) || MainWindow.AboveLimit(0,900000)) return 15;
            Lang.English = false;
            using var t = new Traffic();
            t.Count(Environment.ProcessId,1000,true);
            t.Count(Environment.ProcessId,512,false);
            t.Count(Environment.ProcessId,1000,true);
            var row = t.Sample().Single();
            if(row.Received!="2 КБ" || row.Up!=512 || row.Total!=2512 || t.Sample().Single().Rx!=0) return 2;
            var sample = new Usage("test","",1_000_000_000,0,1000,1_000_000);
            if(sample.Received!="1 ГБ" || sample.Download!="1 КБ/с" || sample.Upload!="1 МБ/с") return 5;
            var ip = System.Net.IPAddress.Parse("192.168.2.4");
            var remote = System.Net.IPAddress.Parse("1.1.1.1");
            using var filtered = new Traffic { Addresses = [ip] };
            filtered.Count(Environment.ProcessId,100,true,remote,ip);
            filtered.Count(Environment.ProcessId,200,true,ip,remote);
            filtered.Count(Environment.ProcessId,400,false,ip,ip);
            var totals = filtered.Sample().Single();
            if (totals.Total != 500 || totals.Local != 400 || !Traffic.IsLocal(System.Net.IPAddress.IPv6Loopback)) return 7;
            var window = new MainWindow();
            if (window.Icon == null) return 6;
            window.Measure(new System.Windows.Size(1100,770));
            window.Arrange(new System.Windows.Rect(0,0,1100,770));
            window.VerifySorting();
            Lang.English = true;
            var english = new MainWindow();
            if (english.Period.Items[0] is not ComboBoxItem period || !Equals(period.Content,"1 min")) return 8;
            english.VerifySorting();
            Lang.English = false;
            var rows = Enumerable.Range(1,65).Select(i=>row with { Name = $"Тестовое приложение {i}.exe" }).ToArray();
            using var stream = new MemoryStream();
            Report.Save(stream,DateTime.Now,rows);
            stream.Position=0;
            using var pdf = PdfReader.Open(stream,PdfDocumentOpenMode.Import);
            if(pdf.PageCount!=3) return 3;
            if(WindowsTools.Connections().GetAwaiter().GetResult().Length==0) return 4;
            WindowsTools.Rules().GetAwaiter().GetResult();
            if (Microsoft.Diagnostics.Tracing.Session.TraceEventSession.IsElevated() == true)
            {
                using var live = new Traffic();
                live.Start();
                System.Threading.Thread.Sleep(500);
                if (live.Error != null) throw new InvalidOperationException(live.Error);
            }
            return 0;
        } catch(Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}

public partial class MainWindow
{
    bool DesktopCheck { get; init; }

    async System.Threading.Tasks.Task CheckDesktop()
    {
        int exit = 0;
        try
        {
            await System.Threading.Tasks.Task.Delay(1500);
            if (!loadedRules || failure != null || traffic.Error != null || tray?.Visible != true) exit = 10;
            foreach (var tab in new[]{1,2,0})
            {
                Navigate(Nav.Children[tab],new System.Windows.RoutedEventArgs());
                await System.Threading.Tasks.Task.Delay(1000);
            }
            if (traffic.RemoteAdapter!=null && !traffic.Connected) exit = 14;
            if (connections.Length == 0 || history.Count < 3) exit = 11;
            Hide();
            RestoreWindow();
            if (!IsVisible) exit = 12;
        }
        catch (Exception ex) { Log(ex.Message); exit = 13; }
        System.Windows.Application.Current.Shutdown(exit);
    }

    internal void VerifySorting()
    {
        DownloadLevel.SelectedIndex=1;
        UploadLevel.SelectedIndex=2;
        if(ChosenPolicy!=new RatePolicy(1,2)) throw new InvalidOperationException("Directions");
        BlockAll.IsChecked=true;
        SetDirectionState();
        if(ChosenPolicy!=RatePolicy.Block || DownloadLevel.IsEnabled || UploadLevel.IsEnabled) throw new InvalidOperationException("Block");
        BlockAll.IsChecked=false;
        SetDirectionState();
        sortBy = nameof(Usage.Total);
        ascending = false;
        rows = [new("A","",950,2048,123,4096),new("B","",1048576,42,321,1)];
        RefreshTable();
        Record(DateTime.Now,rows);
        Query.Text="b";
        RefreshTable();
        if (visible.Count!=1 || visible[0].Name!="B") throw new InvalidOperationException("Filter");
        Apps.SelectedIndex = 0;
        FocusApp.IsChecked = true;
        Draw();
        if (GraphTitle.Text!="B" || Total.Text!=rows[1].Volume) throw new InvalidOperationException("Chart");
        Query.Clear();
        RefreshTable();
        foreach (var column in Apps.Columns.Where(c => c.CanUserSort))
        {
            var property = typeof(Usage).GetProperty(column.SortMemberPath)!;
            for (int i=0;i<2;i++)
            {
                SortApps(Apps,new DataGridSortingEventArgs(column));
                RefreshTable();
                long first = (long)property.GetValue(Apps.Items[0])!;
                long last = (long)property.GetValue(Apps.Items[1])!;
                if ((first < last) != (i == 1) || column.SortDirection == null)
                    throw new InvalidOperationException(column.SortMemberPath);
            }
        }
    }
}
