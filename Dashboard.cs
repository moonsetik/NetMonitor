using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using FilePath = System.IO.Path;

namespace NetMonitor;

public partial class MainWindow
{
    readonly ObservableCollection<Usage> visible = new();
    readonly Dictionary<string,ImageSource?> icons = new(StringComparer.OrdinalIgnoreCase);
    Forms.NotifyIcon? tray;
    System.Drawing.Icon? appIcon;
    Connection[] connections = [];
    record AdapterChoice(string Label,string? Id);
    string? adapterId;
    bool forceRefresh;
    DateTime retryAt;
    int lost;

    void InitializeDashboard()
    {
        Apps.ItemsSource = visible;
        English.IsChecked = Lang.English;
        foreach(var setting in new[]{ SystemTheme, ToTray, UseBits, AutoCheck, AutoInstall })
            setting.IsChecked = Registry.GetValue(Prefs,setting.Name,setting == ToTray ? 1 : 0) is 1;
        Usage.Bits = UseBits.IsChecked == true;
        sortBy = Registry.GetValue(Prefs,"Sort",nameof(Usage.Total)) as string ?? nameof(Usage.Total);
        ascending = Registry.GetValue(Prefs,"Ascending",0) is 1;
        Adapter.Items.Add(new AdapterChoice(Lang.Pick("Все адаптеры","All adapters"),null));
        foreach(var a in NetworkInterface.GetAllNetworkInterfaces())
            Adapter.Items.Add(new AdapterChoice(a.Name,a.Id));
        Adapter.SelectedIndex = 0;
        Plot.SizeChanged += (_,_)=>Draw();
    }

    void StartDesktop()
    {
        if (AutoCheck.IsChecked == true) CheckUpdates(this,new RoutedEventArgs());
        appIcon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        tray = new Forms.NotifyIcon { Text="NetMonitor", Icon=appIcon, Visible=true, ContextMenuStrip=new Forms.ContextMenuStrip() };
        tray.ContextMenuStrip.Items.Add(Lang.Pick("Открыть","Open"),null,(_,_)=>RestoreWindow());
        tray.ContextMenuStrip.Items.Add(Lang.Pick("Выход","Exit"),null,(_,_)=>Close());
        tray.DoubleClick += (_,_)=>RestoreWindow();
        tray.BalloonTipClicked += (_,_)=>RestoreWindow();
        StateChanged += (_,_)=> {
            if (WindowState == WindowState.Minimized && ToTray.IsChecked == true) Hide();
        };
        SystemEvents.UserPreferenceChanged += WindowsChanged;
    }

    void WindowsChanged(object sender,UserPreferenceChangedEventArgs e) =>
        Dispatcher.InvokeAsync(()=> { if (SystemTheme.IsChecked == true) Theme(); });

    void RestoreWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        RefreshTable();
        Draw();
    }

    void StopDesktop()
    {
        SystemEvents.UserPreferenceChanged -= WindowsChanged;
        tray?.ContextMenuStrip?.Dispose();
        tray?.Dispose();
        appIcon?.Dispose();
    }

    void Notify(string title,string message)
    {
        tray?.ShowBalloonTip(5000,title,message.Length>240 ? message[..239]+"…" : message,Forms.ToolTipIcon.Info);
    }

    ImageSource? IconFor(string path)
    {
        if (string.IsNullOrEmpty(path) || path.StartsWith(@"\\") || !IsLoaded) return Icon;
        if (icons.TryGetValue(path,out var image)) return image;
        try
        {
            using var ico = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (ico != null)
            {
                image = Imaging.CreateBitmapSourceFromHIcon(ico.Handle,Int32Rect.Empty,BitmapSizeOptions.FromWidthAndHeight(18,18));
                image.Freeze();
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException or NotSupportedException) { }
        return icons[path] = image ?? Icon;
    }

    static void Log(string message)
    {
        try
        {
            string dir = FilePath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NetMonitor");
            Directory.CreateDirectory(dir);
            var file = new FileInfo(FilePath.Combine(dir,"errors.log"));
            if (file.Exists && file.Length > 512000) File.Move(file.FullName,file.FullName+".old",true);
            File.AppendAllText(file.FullName,$"{DateTime.Now:s} {message}\n");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
    }

    void StartCapture()
    {
        failure = null;
        try { traffic.Start(); }
        catch(Exception ex) { Failed(ex.Message); }
    }

    void Failed(string message)
    {
        Log(message);
        failure = message;
        retryAt = DateTime.UtcNow.AddSeconds(10);
    }

    void RecoverCapture()
    {
        if(failure == null && traffic.Error is string error) Failed(error);
        if(failure != null)
        {
            if(DateTime.UtcNow >= retryAt) StartCapture();
            return;
        }
        if (DateTime.UtcNow < retryAt) return;
        retryAt = DateTime.UtcNow.AddSeconds(5);
        try { lost = traffic.Lost; }
        catch(Exception ex) { Log(ex.Message); }
    }

    async void RemovePolicies(object sender,RoutedEventArgs e)
    {
        if (busy || !loadedRules || rules.Count == 0) return;
        if (MessageBox.Show(this,Lang.Pick("Снять все созданные NetMonitor ограничения на этом компьютере?",
            "Remove all NetMonitor policies on this computer?"),"NetMonitor",MessageBoxButton.YesNo,
            MessageBoxImage.Warning,MessageBoxResult.No) != MessageBoxResult.Yes) return;
        busy = true;
        ClearPolicies.IsEnabled = false;
        Actions.IsEnabled = false;
        try
        {
            await RulePrompt.Apply("",default);
        }
        catch(Exception ex) { Log(ex.Message); MessageBox.Show(ex.Message); }
        finally { busy = false; await ReadRules(); }
    }

    void SetAdapter(object sender,RoutedEventArgs e)
    {
        var choice = (AdapterChoice)Adapter.SelectedItem;
        if (choice.Id == adapterId || Restart(choice.Id)) return;
        Adapter.SelectedItem = Adapter.Items.Cast<AdapterChoice>().First(a=>a.Id==adapterId);
    }

    void ResetSession(object sender,RoutedEventArgs e) => Restart(adapterId);

    bool Restart(string? id)
    {
        if(busy || MessageBox.Show(this,Lang.Pick("Сбросить статистику, графики и пороги уведомлений? Правила Windows сохранятся.","Reset statistics, charts and alerts? Windows rules will remain active."),
            Lang.Pick("Новый сеанс","New session"),MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes) return false;
        HashSet<IPAddress>? addresses = null;
        if (id != null)
        {
            addresses = NetworkInterface.GetAllNetworkInterfaces().Where(a=>a.Id==id)
                .SelectMany(a=>a.GetIPProperties().UnicastAddresses).Select(a=>a.Address).ToHashSet();
            if(addresses.Count==0) { MessageBox.Show(Lang.Pick("На адаптере нет IP-адресов.","No IP addresses on this adapter.")); return false; }
        }
        traffic.Dispose();
        traffic = new Traffic { Addresses = addresses,
            RemoteAdapter = Collector.UseService ? (id == null ? Guid.Empty : Guid.Parse(id)) : null };
        adapterId = id;
        started = DateTime.Now;
        lost = 0;
        quotas.Clear();
        Quota.Clear();
        history.Clear();
        overruns.Clear();
        icons.Clear();
        Apps.SelectedItem = null;
        StartCapture();
        Tick();
        return true;
    }

    void FilterChanged(object sender,RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        RefreshTable();
        Draw();
    }

    void ShowConnections(object sender,RoutedEventArgs e)
    {
        LinkQuery.Text = Apps.SelectedItem is Usage r ? FilePath.GetFileNameWithoutExtension(r.Name) : "";
        Navigate(Nav.Children[1],e);
    }

    void ClearLinks(object sender,RoutedEventArgs e) => LinkQuery.Clear();
    void LinkFilter(object sender,TextChangedEventArgs e) => FilterLinks();
    void FilterLinks()
    {
        if (Links == null) return;
        string term = LinkQuery.Text.Trim();
        Links.ItemsSource = connections.Where(c=>string.IsNullOrEmpty(term) ||
            $"{c.Name} {c.Pid} {c.Local} {c.Remote} {c.State} {c.Protocol}".Contains(term,StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    record PointSample(DateTime Time,long Rx,long Tx,Dictionary<string,(long Rx,long Tx)> Active);
    readonly Queue<PointSample> history = new();
    readonly HashSet<string> overruns = new(StringComparer.OrdinalIgnoreCase);

    internal static bool AboveLimit(int mode,double bytesPerSecond) =>
        mode is 1 or 2 && bytesPerSecond * 8 > (mode == 1 ? 5_000_000 : 1_000_000) * 1.15;

    void Record(DateTime now,Usage[] samples)
    {
        long rx=samples.Sum(r=>r.Rx),tx=samples.Sum(r=>r.Tx);
        history.Enqueue(new(now,rx,tx,samples.Where(r=>r.Rx!=0 || r.Tx!=0).ToDictionary(r=>r.Key,r=>(r.Rx,r.Tx))));
        while(history.Count>3601 || now-history.Peek().Time>TimeSpan.FromHours(1)) history.Dequeue();
        if(history.Count >= 5 && rules.Count>0)
        {
            var last = history.TakeLast(5).ToArray();
            foreach(var rule in rules)
            {
                bool highDown = AboveLimit(rule.Value.Down,last.Average(s=>s.Active.GetValueOrDefault(rule.Key).Rx));
                bool highUp = AboveLimit(rule.Value.Up,last.Average(s=>s.Active.GetValueOrDefault(rule.Key).Tx));
                if (!(highDown || highUp) || !overruns.Add(rule.Key)) continue;
                var arrows = (highDown ? "↓" : "")+(highUp ? "↑" : "");
                Notify(FilePath.GetFileName(rule.Key),arrows+Lang.Pick(" Превышен лимит скорости."," Speed limit exceeded."));
            }
        }
        if(tray != null) tray.Text = $"NetMonitor   ↓ {Usage.Rate(rx)}   ↑ {Usage.Rate(tx)}";
    }

    void GraphChanged(object sender,RoutedEventArgs e) { if(IsLoaded) Draw(); }
    void Draw()
    {
        if(history.Count == 0 || Plot == null) return;
        var focus = FocusApp.IsChecked == true ? Apps.SelectedItem as Usage : null;
        int minutes = Period.SelectedIndex switch {1=>5,2=>15,3=>60,_=>1};
        StartLabel.Text = (Lang.English ? $"−{minutes} min" : $"−{minutes} мин");
        GraphTitle.Text = focus?.Name ?? (FocusApp.IsChecked==true ? Lang.Pick("Выберите строку ниже","Select a row below") : Lang.Pick("Все приложения","All applications"));
        var end = history.Last().Time;
        var data = history.Where(s=>(end-s.Time).TotalMinutes<=minutes)
            .Select(s=>(s.Time, Rate:focus==null ? (s.Rx,s.Tx) : s.Active.GetValueOrDefault(focus.Key))).ToArray();
        var current = data[^1].Rate;
        Rx.Text = Usage.Rate(current.Item1);
        Tx.Text = Usage.Rate(current.Item2);
        long sum = focus?.Total ?? rows.Sum(r=>r.Total);
        long local = Math.Min(sum,focus?.Local ?? rows.Sum(r=>r.Local));
        Total.Text = Usage.Format(sum);
        var peak = data.Max(p=>p.Rate.Item1+p.Rate.Item2);
        var avg = (long)data.Average(p=>p.Rate.Item1+p.Rate.Item2);
        Summary.Text = (Lang.English ? $"Average ↓↑  {Usage.Rate(avg)}     Peak ↓↑  {Usage.Rate(peak)}     Local ≈ {Usage.Format(local)}     External ≈ {Usage.Format(sum-local)}" : $"Средняя ↓↑  {Usage.Rate(avg)}     Пик ↓↑  {Usage.Rate(peak)}     Локально ≈ {Usage.Format(local)}     Внешний ≈ {Usage.Format(sum-local)}");
        Summary.ToolTip = Summary.Text;
        Plot.Children.Clear();
        double w=Plot.ActualWidth,h=Plot.ActualHeight;
        long top = Math.Max(1000,data.Max(p=>Math.Max(p.Rate.Item1,p.Rate.Item2)));
        Scale.Text = Lang.Pick("Верхняя граница   ","Scale   ")+Usage.Rate(top);
        for(int i=0;i<=4;i++) Plot.Children.Add(new Line { X2=w,Y1=i*(h-2)/4+1,Y2=i*(h-2)/4+1,Stroke=(Brush)Resources["Soft"] });
        foreach(bool down in new[]{true,false})
        {
            var curve = new Polyline { Stroke=(Brush)Resources[down?"Blue":"Green"], StrokeThickness=2.4, StrokeLineJoin=PenLineJoin.Round };
            foreach(var p in data) curve.Points.Add(new Point(w*(1-(end-p.Time).TotalMinutes/minutes),h-3-(h-6)*(down?p.Rate.Item1:p.Rate.Item2)/top));
            Plot.Children.Add(curve);
        }
    }
}
