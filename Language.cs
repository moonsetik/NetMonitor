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
