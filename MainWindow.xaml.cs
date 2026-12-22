using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace NetMonitor;

public partial class MainWindow : Window
{
    const string Prefs = @"HKEY_CURRENT_USER\Software\NetMonitor";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    readonly Traffic traffic = new();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DateTime started = DateTime.Now;
    readonly Dictionary<string,long> quotas = new();
    readonly Queue<(DateTime time,long down,long up)> history = new();
    Dictionary<string,int> rules = new(StringComparer.OrdinalIgnoreCase);
    Usage[] rows = [];
    bool refreshing, busy, loadedRules, updatingLinks;
    DateTime nextUpdate;
    string? failure;

    [STAThread]
    public static int Main(string[] args)
    {
        var app = new Application();
        if (args.Contains("--check")) return Checks.Run();
        if (args.Contains("--check-policies")) return Checks.CheckPolicies();
        if (args.Contains("--check-live")) return LiveCheck.Run(args.Contains("--quic"));
        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
        {
            try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { Verb="runas", UseShellExecute=true }); }
            catch (System.ComponentModel.Win32Exception ex) { if(ex.NativeErrorCode != 1223) MessageBox.Show(ex.Message); }
            return 0;
        }
        using var mutex = new System.Threading.Mutex(true,@"Local\NetMonitor-9FD5801D",out bool first);
        if (!first) { MessageBox.Show("NetMonitor уже запущен."); return 0; }
        return app.Run(new MainWindow());
    }

    public MainWindow()
    {
        InitializeComponent();
        Dark.IsChecked = Registry.GetValue(Prefs,"Dark",0) is 1;
        Startup.IsChecked = Registry.GetValue(@"HKEY_CURRENT_USER\"+RunKey,"NetMonitor",null) != null;
        Theme();
        Actions.IsEnabled = false;
        timer.Tick += (_,_) => Tick();
        Loaded += async (_,_) => {
            try { traffic.Start(); }
            catch(Exception ex) { failure = ex.Message; }
            Tick();
            timer.Start();
            await ReadRules();
        };
        Closed += (_,_) => { timer.Stop(); traffic.Dispose(); };
        Closing += (_,e) => { if(busy) { e.Cancel = true; MessageBox.Show("Дождитесь применения правила."); } };
    }

    void Theme()
    {
        bool dark = Dark.IsChecked == true;
        string[] keys = ["Bg","Panel","Soft","Ink","Muted","Blue","Green"];
        string[] palette = dark
          ? ["#10141D","#1A202C","#293344","#F1F5FF","#ACB9CF","#7FAAFF","#47D6BB"]
          : ["#F1F4FA","#FFFFFF","#E6ECF6","#16223B","#526580","#255BDD","#007961"];
        for (int i=0;i<keys.Length;i++) Resources[keys[i]] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(palette[i]));
        Highlight();
    }

    void Preferences(object sender,RoutedEventArgs e)
    {
        try {
            if (sender == Dark) { Theme(); Registry.SetValue(Prefs,"Dark",Dark.IsChecked == true ? 1 : 0); }
            else {
                using var key = Registry.CurrentUser.CreateSubKey(RunKey);
                if (Startup.IsChecked == true) key.SetValue("NetMonitor","\""+Environment.ProcessPath+"\"");
                else key.DeleteValue("NetMonitor",false);
            }
        } catch(Exception ex) { MessageBox.Show(ex.Message); }
    }

    void Highlight()
    {
        FrameworkElement[] pages = [Overview,Sockets,Settings];
        for(int i=0;i<3;i++) ((Button)Nav.Children[i]).Background = (Brush)Resources[pages[i].Visibility == Visibility.Visible ? "Soft" : "Bg"];
    }

    void Navigate(object sender,RoutedEventArgs e)
    {
        FrameworkElement[] pages = [Overview,Sockets,Settings];
        for(int i=0;i<3;i++) pages[i].Visibility = sender == Nav.Children[i] ? Visibility.Visible : Visibility.Collapsed;
        Highlight();
        if (Sockets.IsVisible) UpdateLinks();
        if (Overview.IsVisible) Draw();
    }

    async void UpdateLinks()
    {
        if (updatingLinks) return;
        updatingLinks = true;
        try { Links.ItemsSource = await Task.Run(WindowsTools.Connections); }
        catch(Exception ex) { Links.ItemsSource = null; Status.Text = ex.Message; }
        finally { nextUpdate = DateTime.Now.AddSeconds(3); updatingLinks = false; }
    }

    void Tick()
    {
        var live = traffic.Sample();
        var now = DateTime.Now;
        long rx = live.Sum(x=>x.Rx), tx = live.Sum(x=>x.Tx);
        Rx.Text = Usage.Format(rx)+"/с";
        Tx.Text = Usage.Format(tx)+"/с";
        Total.Text = Usage.Format(live.Sum(x=>x.Total));
        Duration.Text = "Сеанс   " + (now-started).ToString(@"d\.hh\:mm\:ss");
        Status.Text = (failure ?? traffic.Error) is string error ? "Сбор остановлен · " + error :
            busy ? "Применяю правило…" : "●  Мониторинг активен";
        Status.ToolTip = Status.Text;
        history.Enqueue((now,rx,tx));
        while(history.Count > 1 && (now-history.Peek().time).TotalSeconds > 60) history.Dequeue();
        if(Overview.IsVisible) Draw();
        if(Sockets.IsVisible && now >= nextUpdate) UpdateLinks();
        rows = live;
        RefreshTable();
        var alerts = live.Where(x => quotas.TryGetValue(x.Key,out var max) && x.Total >= max).ToArray();
        foreach(var r in alerts) {
            quotas.Remove(r.Key);
            if ((Apps.SelectedItem as Usage)?.Key == r.Key) Quota.Clear();
        }
        if(alerts.Length > 0) MessageBox.Show(this,string.Join("\n",alerts.Select(x=>x.Name+" — "+Usage.Format(x.Total))),"Достигнут лимит трафика");
    }

    void Draw()
    {
        Plot.Children.Clear();
        if(history.Count == 0) return;
        var w = Plot.ActualWidth;
        var h = Plot.ActualHeight;
        var top = Math.Max(1000,history.Max(x=>Math.Max(x.down,x.up)));
        Scale.Text = "Верхняя граница   "+Usage.Format(top)+"/с";
        for(int i=0;i<=4;i++) Plot.Children.Add(new Line { X2=w,Y1=i*(h-2)/4+1,Y2=i*(h-2)/4+1,Stroke=(Brush)Resources["Soft"] });
        var end = history.Last().time;
        foreach(bool down in new[]{true,false})
        {
            var curve = new Polyline { Stroke=(Brush)Resources[down?"Blue":"Green"], StrokeThickness=2.4, StrokeLineJoin=PenLineJoin.Round };
            foreach(var s in history) curve.Points.Add(new Point(w*(1-(end-s.time).TotalSeconds/60),h-3-(h-6)*(down?s.down:s.up)/top));
            Plot.Children.Add(curve);
        }
    }

    string sortBy = nameof(Usage.Total);
    bool ascending;

    void SortApps(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        ascending = sortBy == e.Column.SortMemberPath && !ascending;
        sortBy = e.Column.SortMemberPath;
        RefreshTable();
    }

    void RefreshTable()
    {
        var key = (Apps.SelectedItem as Usage)?.Key;
        refreshing = true;
        var all = rows.Concat(rules.Keys.Where(p=>!rows.Any(x=>StringComparer.OrdinalIgnoreCase.Equals(x.Path,p)))
            .Select(p=>new Usage(System.IO.Path.GetFileName(p),p,0,0,0,0))).ToArray();
        string[] modes = ["Без лимита","↑ 5 Мбит/с","↑ 1 Мбит/с","Блокировка"];
        foreach(var r in all) r.Mode = loadedRules ? modes[rules.GetValueOrDefault(r.Path)] : "—";
        var scroll = Apps.Template?.FindName("DG_ScrollViewer",Apps) as ScrollViewer;
        double offset = scroll?.VerticalOffset ?? 0;
        long Value(Usage r) => sortBy switch {
            nameof(Usage.Rx) => r.Rx, nameof(Usage.Tx) => r.Tx,
            nameof(Usage.Down) => r.Down, nameof(Usage.Up) => r.Up,
            _ => r.Total
        };
        Apps.ItemsSource = (ascending ? all.OrderBy(Value) : all.OrderByDescending(Value))
            .ThenBy(r => r.Name).ToArray();
        foreach (var column in Apps.Columns)
            column.SortDirection = column.SortMemberPath != sortBy ? null :
                ascending ? ListSortDirection.Ascending : ListSortDirection.Descending;
        Apps.SelectedItem = all.FirstOrDefault(x=>x.Key==key);
        if (offset > 0) scroll?.ScrollToVerticalOffset(offset);
        refreshing = false;
        if(Apps.SelectedItem == null) Selection();
    }

    void Selected(object sender, SelectionChangedEventArgs e) { if(!refreshing) Selection(); }

    void Selection()
    {
        var row = Apps.SelectedItem as Usage;
        Actions.IsEnabled = row != null && !busy;
        PathLabel.Text = row == null ? "Выберите приложение для настройки лимитов" :
            row.Path.Length > 0 ? row.Path : "Путь недоступен. Можно задать уведомление.";
        PathLabel.ToolTip = PathLabel.Text;
        Level.SelectedIndex = rules.GetValueOrDefault(row?.Path ?? "");
        Level.IsEnabled = loadedRules && row?.Path.Length > 0;
        ApplyButton.IsEnabled = Level.IsEnabled;
        Quota.Text = row != null && quotas.TryGetValue(row.Key,out var q) ? (q/1_000_000).ToString() : "";
    }

    void SetQuota(object sender,RoutedEventArgs e)
    {
        if(Apps.SelectedItem is not Usage row) return;
        if(string.IsNullOrWhiteSpace(Quota.Text)) quotas.Remove(row.Key);
        else if(int.TryParse(Quota.Text,out int mb) && mb>0) quotas[row.Key] = mb*1_000_000L;
        else { MessageBox.Show("Введите целое положительное число МБ."); return; }
        MessageBox.Show("Порог уведомления сохранён на текущий сеанс.");
    }

    async Task ReadRules()
    {
        try { rules = await WindowsTools.Rules(); loadedRules = true; }
        catch(Exception ex) { loadedRules = false; MessageBox.Show("Не удалось прочитать правила Windows.\n"+ex.Message); }
        RefreshTable();
        Selection();
    }

    async void Apply(object sender,RoutedEventArgs e)
    {
        if(Apps.SelectedItem is not Usage row || !loadedRules || busy) return;
        int level = Level.SelectedIndex;
        if(MessageBox.Show(this,$"{row.Path}\n{((ComboBoxItem)Level.SelectedItem).Content}\n\nПравило действует для всех пользователей и после выхода из NetMonitor. Блокировка включает локальную сеть. Применить?",
            "Изменение правил Windows",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
        busy = true;
        Actions.IsEnabled = false;
        try { await WindowsTools.Apply(row.Path,level); }
        catch(Exception ex) { MessageBox.Show("Возможна частичная смена правила.\n"+ex.Message); }
        finally { await ReadRules(); busy = false; Selection(); }
    }

    void Export(object sender,RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter="PDF (*.pdf)|*.pdf", FileName=$"NetMonitor-{DateTime.Now:yyyyMMdd-HHmm}.pdf" };
        if(dialog.ShowDialog(this)!=true) return;
        try {
            using var stream = new MemoryStream();
            Report.Save(stream,started,rows);
            File.WriteAllBytes(dialog.FileName,stream.ToArray());
        }
        catch(Exception ex) { MessageBox.Show(ex.Message); }
    }
}
