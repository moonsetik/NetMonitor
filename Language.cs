using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Markup;

namespace NetMonitor;

public sealed class TextExtension : MarkupExtension
{
    public string Ru { get; set; } = "";
    public string En { get; set; } = "";
    public override object ProvideValue(IServiceProvider serviceProvider) => Lang.Pick(Ru,En);
}

internal static class Lang
{
    public static bool English { get; set; } = Registry.GetValue(@"HKEY_CURRENT_USER\Software\NetMonitor","English",0) is 1;
    public static string Pick(string ru,string en) => English ? en : ru;
}

public partial class MainWindow
{
    async void CheckUpdates(object sender,RoutedEventArgs args)
    {
        var button = sender as System.Windows.Controls.Button;
        if (button != null) button.IsEnabled = false;
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("NetMonitor/0.2");
            using var response = await client.GetAsync("https://api.github.com/repos/moonsetik/NetMonitor/releases/latest");
            if(response.StatusCode == HttpStatusCode.NotFound)
            {
                if (button != null) MessageBox.Show(Lang.Pick("Нет опубликованных релизов.","No published releases."));
                return;
            }
            response.EnsureSuccessStatusCode();
            using var release = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            string tag = release.RootElement.GetProperty("tag_name").GetString() ?? "";
            if(!Version.TryParse(tag.TrimStart('v','V'),out var version)) throw new FormatException(tag);
            if(version > typeof(MainWindow).Assembly.GetName().Version)
            {
                if (MessageBox.Show(this,Lang.Pick($"Доступна версия {version}. Открыть GitHub?", $"Version {version} available. Open GitHub?"),
                    "NetMonitor", MessageBoxButton.YesNo)==MessageBoxResult.Yes)
                    Process.Start(new ProcessStartInfo("https://github.com/moonsetik/NetMonitor/releases/latest"){UseShellExecute=true});
            }
            else if (button != null) MessageBox.Show(Lang.Pick("Установлена актуальная версия.","NetMonitor is up to date."));
        }
        catch(Exception ex) { if(button != null) MessageBox.Show(ex.Message); else Log(ex.Message); }
        finally { if(button != null) button.IsEnabled = true; }
    }
}
