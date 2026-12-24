using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using FilePath = System.IO.Path;

namespace NetMonitor;

internal sealed record Package(Version Version,string Name,string Digest,long Size,bool Msi)
{
    public static Package? Select(JsonElement release,bool msi,Version current)
    {
        string tag = release.GetProperty("tag_name").GetString()!;
        if(!Version.TryParse(tag.TrimStart('v'),out var version) || tag != $"v{version}" ||
            version.Revision>=0 || version.Build<0) throw new InvalidDataException(tag);
        if(version <= current || release.GetProperty("prerelease").GetBoolean() || release.GetProperty("draft").GetBoolean()) return null;
        string name = $"NetMonitor-{version}-"+(msi ? "x64.msi" : "portable.zip");
        var asset = release.GetProperty("assets").EnumerateArray().Single(a=>a.GetProperty("name").GetString()==name);
        string digest = asset.GetProperty("digest").GetString() ?? "";
        long size = asset.GetProperty("size").GetInt64();
        if(!digest.StartsWith("sha256:",StringComparison.Ordinal) || digest.Length!=71 || size is <1 or > 250_000_000)
            throw new InvalidDataException(name);
        return new(version,name,digest[7..],size,msi);
    }

    public void Verify(Stream data)
    {
        data.Position=0;
        if(data.Length!=Size || !Convert.ToHexString(SHA256.HashData(data)).Equals(Digest,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(Lang.Pick("Контрольная сумма не совпала.","Checksum mismatch."));
        data.Position=0;
    }

    public async Task<string> Download(HttpClient client)
    {
        var folder = Directory.CreateTempSubdirectory("NetMonitor-");
        string file = Path.Combine(folder.FullName,Name);
        try
        {
            using var response = await client.GetAsync($"https://github.com/moonsetik/NetMonitor/releases/download/v{Version}/{Name}",
                HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            if(response.RequestMessage?.RequestUri?.Scheme!="https") throw new InvalidDataException();
            using var stream = new FileStream(file,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,65536,true);
            using var deadline = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(5));
            using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
            byte[] buffer = new byte[65536];
            int count;
            while ((count=await input.ReadAsync(buffer,deadline.Token))>0)
            {
                if(stream.Length+count>Size) throw new InvalidDataException();
                await stream.WriteAsync(buffer.AsMemory(0,count),deadline.Token);
            }
            Verify(stream);
            return file;
        }
        catch { File.Delete(file); throw; }
    }

    public void Install(string file)
    {
        using var stream = File.OpenRead(file);
        Verify(stream);
        if(Msi)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"msiexec.exe"))
                { UseShellExecute=true,Verb="runas" };
            foreach(var arg in new[]{"/i",file,"/passive","/norestart"}) info.ArgumentList.Add(arg);
            Process.Start(info);
            return;
        }
        using var zip = new ZipArchive(stream,ZipArchiveMode.Read);
        var exe = zip.Entries.Single(e=>e.FullName=="NetMonitor.exe");
        if(exe.Length is <1 or > 400_000_000) throw new InvalidDataException(Name);
        string target=Environment.ProcessPath!;
        string staged=target+"."+Guid.NewGuid().ToString("N")+".new";
        string backup=target+"."+Guid.NewGuid().ToString("N")+".previous";
        try
        {
            exe.ExtractToFile(staged);
            var info=FileVersionInfo.GetVersionInfo(staged);
            if(new Version(info.FileMajorPart,info.FileMinorPart,info.FileBuildPart)!=Version ||
                info.ProductName!="NetMonitor") throw new InvalidDataException(Name);
            File.Move(target,backup);
            try { File.Move(staged,target); }
            catch { File.Move(backup,target); throw; }
            var notices = zip.GetEntry("ThirdPartyNotices.txt");
            if(notices!=null && notices.Length<10_000_000)
            {
                string dest=Path.Combine(Path.GetDirectoryName(target)!,"ThirdPartyNotices.txt");
                notices.ExtractToFile(staged);
                File.Move(staged,dest,true);
            }
        }
        finally { if(File.Exists(staged)) File.Delete(staged); }
    }
}

public partial class MainWindow
{
    bool checking;
    (Package Package,string File)? pending;
    async void CheckUpdates(object sender,RoutedEventArgs args)
    {
        if(checking || pending!=null || DesktopCheck) return;
        checking=true;
        bool manual = sender is Button;
        try
        {
            using var client = new HttpClient { Timeout=TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("NetMonitor/0.3");
            using var response = await client.GetAsync("https://api.github.com/repos/moonsetik/NetMonitor/releases/latest");
            if(response.StatusCode==HttpStatusCode.NotFound)
            {
                if(manual) MessageBox.Show(Lang.Pick("Нет опубликованных релизов.","No published releases."));
                return;
            }
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var package = Package.Select(json.RootElement,Collector.Installed,typeof(MainWindow).Assembly.GetName().Version!);
            if(package==null)
            {
                if(manual) MessageBox.Show(Lang.Pick("Установлена актуальная версия.","NetMonitor is up to date."));
                return;
            }
            if(manual || AutoInstall.IsChecked!=true)
            {
                if(MessageBox.Show(this,Lang.Pick($"Загрузить {package.Version} и установить при выходе?", $"Download {package.Version} and install on exit?"),
                    "NetMonitor",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
            }
            var downloaded=await package.Download(client);
            pending=(package,downloaded);
            UpdateState.Text=Lang.Pick("Установка при выходе","Install on exit");
            Notify("NetMonitor",UpdateState.Text);
        }
        catch(Exception ex) { Log(ex.Message); if(manual) MessageBox.Show(ex.Message); }
        finally { checking=false; }
    }

    void FinishUpdate()
    {
        if(pending is not { } item) return;
        try
        {
            item.Package.Install(item.File);
            if(!item.Package.Msi) File.Delete(item.File);
        }
        catch(Exception ex) { Log(ex.Message); MessageBox.Show(ex.Message,"NetMonitor"); }
    }
}
