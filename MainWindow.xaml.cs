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
    Traffic traffic = new() { RemoteAdapter = Collector.UseService ? Guid.Empty : null };
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    DateTime started = DateTime.Now;
    readonly Dictionary<string,long> quotas = new();
    Dictionary<string,RatePolicy> paced = new(StringComparer.OrdinalIgnoreCase);
    Dictionary<string,RatePolicy> rules = new(StringComparer.OrdinalIgnoreCase);
    Usage[] rows = [];
    Limiter? limiter;
    bool refreshing, busy, loadedRules, updatingLinks;
    DateTime nextUpdate;
    string? failure;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--service") && !Environment.UserInteractive)
        {
            System.ServiceProcess.ServiceBase.Run(new Collector());
            return 0;
        }
        if (args.Contains("--upload-probe")) return RateCheck.Measure(args).GetAwaiter().GetResult();
        if (args.Contains("--check-bandwidth")) return RateCheck.Run(args.Contains("--local")).GetAwaiter().GetResult();
        var app = new Application();
        if (args.Length == 3 && args[0]=="--rule") return RulePrompt.Run(args);
        if (args.Contains("--check-desktop")) return app.Run(new MainWindow { DesktopCheck = true });
        if (args.Contains("--check")) return Checks.Run();
        if (args.Contains("--check-policies")) return Checks.CheckPolicies();
        if (args.Contains("--check-live")) return LiveCheck.Run(args.Contains("--quic"));
        if (!Collector.UseService && !Collector.Elevated)
        {
            try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { Verb="runas", UseShellExecute=true }); }
            catch (System.ComponentModel.Win32Exception ex) { if(ex.NativeErrorCode != 1223) MessageBox.Show(ex.Message); }
            return 0;
        }
        using var mutex = new System.Threading.Mutex(true,@"Local\NetMonitor-9FD5801D",out bool first);
        if (!first) { MessageBox.Show(Lang.Pick("NetMonitor уже запущен.","NetMonitor is already running.")); return 0; }
        return app.Run(new MainWindow());
    }

    public MainWindow()
    {
        InitializeComponent();
        Dark.IsChecked = Registry.GetValue(Prefs,"Dark",0) is 1;
        Startup.IsChecked = Registry.GetValue(@"HKEY_CURRENT_USER\"+RunKey,"NetMonitor",null) != null;
        InitializeDashboard();
        ClearPolicies.IsEnabled = false;
        Theme();
        Actions.IsEnabled = false;
        timer.Tick += (_,_) => Tick();
        Loaded += async (_,_) => {
            if (!Collector.Installed && !Collector.ServiceAvailable) limiter = new Limiter(UploadLimits.Read);
            StartDesktop();
            StartCapture();
            Tick();
            timer.Start();
            await ReadRules();
            if (DesktopCheck) await CheckDesktop();
        };
        Closed += (_,_) => { timer.Stop(); limiter?.Dispose(); StopDesktop(); traffic.Dispose(); FinishUpdate(); };
        Closing += (_,e) => { if(busy) { e.Cancel = true; MessageBox.Show(Lang.Pick("Дождитесь применения правила.","Please wait until the policy is applied.")); } };
    }

    void Theme()
    {
        Dark.IsEnabled = SystemTheme.IsChecked != true;
        bool dark = Dark.IsEnabled ? Dark.IsChecked == true : Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize","AppsUseLightTheme",1) is 0;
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
            if (sender is CheckBox setting && sender != Startup)
            {
                Registry.SetValue(Prefs,setting.Name,setting.IsChecked == true ? 1 : 0);
                Usage.Bits = UseBits.IsChecked == true;
                Theme();
                forceRefresh = true;
            }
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
        if (Overview.IsVisible) { RefreshTable(); Draw(); }
    }

    async void UpdateLinks()
    {
        if (updatingLinks) return;
        updatingLinks = true;
        try { connections = await Task.Run(WindowsTools.Connections); FilterLinks(); }
        catch(Exception ex) { Links.ItemsSource = null; Status.Text = ex.Message; }
        finally { nextUpdate = DateTime.Now.AddSeconds(3); updatingLinks = false; }
    }

    void Tick()
    {
        RecoverCapture();
        var live = traffic.Sample();
        var now = DateTime.Now;
        Record(now,live);
        Duration.Text = Lang.Pick("Сеанс   ","Session   ") + (now-started).ToString(@"d\.hh\:mm\:ss");
        Status.Text = (failure ?? traffic.Error) is string error ? Lang.Pick("Сбор остановлен · ","Monitoring stopped · ") + error :
            traffic.RemoteAdapter != null && !traffic.Connected ? Lang.Pick("Подключение к службе…","Connecting to service…") : busy ? Lang.Pick("Применяю правило…","Applying policy…") : lost > 0 ? (Lang.English ? $"ETW events lost: {lost}" : $"Пропущено событий ETW: {lost}") : Lang.Pick("●  Мониторинг активен","●  Monitoring active");
        if ((limiter?.Error ?? traffic.LimitError) is string limitError)
            Status.Text = Lang.Pick("Ошибка ограничения скорости: ","Rate limiter error: ")+limitError;
        Status.ToolTip = Status.Text;
        rows = live;
        if (Overview.IsVisible && IsVisible && WindowState != WindowState.Minimized) { RefreshTable(); Draw(); }
        if(Sockets.IsVisible && now >= nextUpdate) UpdateLinks();
        var alerts = live.Where(x => quotas.TryGetValue(x.Key,out var max) && x.Total >= max).ToArray();
        foreach(var r in alerts) {
            quotas.Remove(r.Key);
            if ((Apps.SelectedItem as Usage)?.Key == r.Key) Quota.Clear();
        }
        if(alerts.Length > 0) Notify(Lang.Pick("Достигнут лимит трафика","Usage threshold reached"),string.Join("\n",alerts.Select(x=>x.Name+" — "+Usage.Format(x.Total))));
    }

    string sortBy = nameof(Usage.Total);
    bool ascending;

    void SortApps(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        ascending = sortBy == e.Column.SortMemberPath && !ascending;
        sortBy = e.Column.SortMemberPath;
        if (IsLoaded)
        {
            Registry.SetValue(Prefs,"Sort",sortBy);
            Registry.SetValue(Prefs,"Ascending",ascending ? 1 : 0);
        }
        RefreshTable();
    }

    void RefreshTable()
    {
        var key = (Apps.SelectedItem as Usage)?.Key;
        refreshing = true;
        var all = rows.Concat(rules.Keys.Where(p=>!rows.Any(x=>StringComparer.OrdinalIgnoreCase.Equals(x.Path,p)))
            .Select(p=>new Usage(System.IO.Path.GetFileName(p),p,0,0,0,0))).ToArray();
        long total = rows.Sum(r=>r.Total);
        all = all.Where(r=>r.Name.Contains(Query.Text.Trim(),StringComparison.CurrentCultureIgnoreCase)
            && (ActiveOnly.IsChecked != true || r.Rx > 0 || r.Tx > 0)).ToArray();
        foreach(var r in all)
        {
            r.Mode = loadedRules ? rules.GetValueOrDefault(r.Path).Label : "—";
            if(loadedRules && rules.GetValueOrDefault(r.Path).Limited && !paced.ContainsKey(r.Path)) r.Mode="QoS · "+r.Mode;
            if(loadedRules && overruns.Contains(r.Path)) r.Mode = "⚠ " + r.Mode;
            r.Share = total == 0 ? "—" : $"{100d*r.Total/total:0.#}%";
            r.Icon = IconFor(r.Path);
        }
        var scroll = Apps.Template?.FindName("DG_ScrollViewer",Apps) as ScrollViewer;
        double offset = scroll?.VerticalOffset ?? 0;
        long Value(Usage r) => sortBy switch {
            nameof(Usage.Rx) => r.Rx, nameof(Usage.Tx) => r.Tx,
            nameof(Usage.Down) => r.Down, nameof(Usage.Up) => r.Up,
            _ => r.Total
        };
        var sorted = (ascending ? all.OrderBy(Value) : all.OrderByDescending(Value))
            .ThenBy(r => r.Name).ToArray();
        for(int i=0;i<sorted.Length;i++)
        {
            if(i>=visible.Count) visible.Add(sorted[i]);
            else if(forceRefresh || visible[i]!=sorted[i]) visible[i]=sorted[i];
        }
        while(visible.Count > sorted.Length) visible.RemoveAt(visible.Count-1);
        forceRefresh = false;
        foreach (var column in Apps.Columns)
            column.SortDirection = column.SortMemberPath != sortBy ? null :
                ascending ? ListSortDirection.Ascending : ListSortDirection.Descending;
        Apps.SelectedItem = visible.FirstOrDefault(x=>x.Key==key);
        if (offset > 0) scroll?.ScrollToVerticalOffset(offset);
        refreshing = false;
        if(Apps.SelectedItem == null) Selection();
    }

    void Selected(object sender, SelectionChangedEventArgs e) { if(!refreshing) { Selection(); Draw(); } }

    void Selection()
    {
        var row = Apps.SelectedItem as Usage;
        Actions.IsEnabled = row != null && !busy;
        PathLabel.Text = row == null ? Lang.Pick("Выберите приложение для настройки лимитов","Select an application to configure limits") :
            row.Path.Length > 0 ? row.Path : Lang.Pick("Путь недоступен. Можно задать уведомление.","Path unavailable. Alerts are still available.");
        PathLabel.ToolTip = PathLabel.Text;
        var policy = rules.GetValueOrDefault(row?.Path ?? "");
        DownloadLevel.SelectedIndex = policy.Down;
        UploadLevel.SelectedIndex = policy.Up;
        BlockAll.IsChecked = policy.Blocked;
        PolicyControls.IsEnabled = loadedRules && row?.Path.Length > 0;
        SetDirectionState();
        Quota.Text = row != null && quotas.TryGetValue(row.Key,out var q) ? (q/1_000_000).ToString() : "";
    }

    void BlockChanged(object sender,RoutedEventArgs e) => SetDirectionState();

    void SetDirectionState() =>
        DownloadLevel.IsEnabled = UploadLevel.IsEnabled = BlockAll.IsChecked!=true;

    RatePolicy ChosenPolicy => BlockAll.IsChecked==true ? RatePolicy.Block :
        new RatePolicy(DownloadLevel.SelectedIndex,UploadLevel.SelectedIndex);

    void SetQuota(object sender,RoutedEventArgs e)
    {
        if(Apps.SelectedItem is not Usage row) return;
        if(string.IsNullOrWhiteSpace(Quota.Text)) quotas.Remove(row.Key);
        else if(int.TryParse(Quota.Text,out int mb) && mb>0) quotas[row.Key] = mb*1_000_000L;
        else { MessageBox.Show(Lang.Pick("Введите целое положительное число МБ.","Enter a positive whole number of MB.")); return; }
        Notify("NetMonitor",Lang.Pick("Порог уведомления сохранён на текущий сеанс.","Alert saved for this session."));
    }

    async Task ReadRules()
    {
        try { rules = await WindowsTools.Rules(); paced=UploadLimits.Read(); loadedRules = true; }
        catch(Exception ex) { loadedRules = false; MessageBox.Show(Lang.Pick("Не удалось прочитать правила Windows.\n","Could not read Windows policies.\n")+ex.Message); }
        overruns.Clear();
        ClearPolicies.IsEnabled = loadedRules && rules.Count > 0;
        forceRefresh = true;
        RefreshTable();
        Selection();
    }

    async void Apply(object sender,RoutedEventArgs e)
    {
        if(Apps.SelectedItem is not Usage row || !loadedRules || busy) return;
        var level = ChosenPolicy;
        if(MessageBox.Show(this,(Lang.English ? $"{row.Path}\n{level.Label}\n\nApplies to all users. Speed limits use the WinDivert driver and include local connections. Portable limits require NetMonitor to be running. Apply?" : $"{row.Path}\n{level.Label}\n\nДля всех пользователей. Лимиты скорости используют драйвер WinDivert и распространяются на локальные соединения. В portable для ограничения скорости нужно оставить NetMonitor открытым. Применить?"),
            Lang.Pick("Изменение правил Windows","Windows policies"),MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
        busy = true;
        Actions.IsEnabled = false;
        try { await RulePrompt.Apply(row.Path,level); }
        catch(Exception ex) { Log(ex.Message); MessageBox.Show(ex.Message); }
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
