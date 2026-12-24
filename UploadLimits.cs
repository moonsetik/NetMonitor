using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Win32;

namespace NetMonitor;

// 0 = unlimited, 1 = 5 Mbps, 2 = 1 Mbps. Retain 0.4's upload indices on disk.
internal readonly record struct RatePolicy(int Down,int Up,bool Blocked=false)
{
    public static RatePolicy Block => new(0,0,true);
    public bool Valid => Down is >=0 and <=2 && Up is >=0 and <=2 && (!Blocked || (Down==0 && Up==0));
    public bool Limited => !Blocked && (Down!=0 || Up!=0);
    public static int Mbps(int index) => index switch { 1=>5,2=>1,_=>0 };
    public string Code => Blocked ? "block" : $"{Down},{Up}";
    public static bool Parse(string text,out RatePolicy policy)
    {
        policy=default;
        if(text=="block") { policy=Block; return true; }
        if(text.Length!=3 || text[1]!=',') return false;
        policy=new(text[0]-'0',text[2]-'0');
        return policy.Valid;
    }

    public string Label
    {
        get
        {
            if(Blocked) return Lang.Pick("Блокировка","Blocked");
            if(!Limited) return Lang.Pick("Без лимита","Unlimited");
            string rates=Down==0 ? $"↑{Mbps(Up)}" : Up==0 ? $"↓{Mbps(Down)}" : $"↓{Mbps(Down)} ↑{Mbps(Up)}";
            return rates + Lang.Pick(" Мбит/с"," Mbps");
        }
    }
}

internal static class UploadLimits
{
    const string Key = @"SOFTWARE\NetMonitor\UploadLimits";
    internal static bool Decode(string[] pair,out RatePolicy policy)
    {
        policy=default;
        return pair.Length is 2 or 3 && Path.IsPathFullyQualified(pair[0]) &&
            RatePolicy.Parse((pair.Length==3 ? pair[2] : "0")+","+pair[1],out policy) && policy.Limited;
    }

    public static Dictionary<string,RatePolicy> Read()
    {
        var rules = new Dictionary<string,RatePolicy>(StringComparer.OrdinalIgnoreCase);
        using var key = Registry.LocalMachine.OpenSubKey(Key);
        if(key==null) return rules;
        foreach(var id in key.GetValueNames())
            if(key.GetValue(id) is string[] pair && Decode(pair,out var policy)) rules[pair[0]]=policy;
        return rules;
    }

    public static void Set(string id,string path,RatePolicy policy)
    {
        if(policy.Limited)
        {
            using var key=Registry.LocalMachine.CreateSubKey(Key);
            key.SetValue(id,new[] {path,policy.Up.ToString(),policy.Down.ToString()},RegistryValueKind.MultiString);
        }
        else
        {
            using var key=Registry.LocalMachine.OpenSubKey(Key,true);
            key?.DeleteValue(id,false);
        }
    }
}
