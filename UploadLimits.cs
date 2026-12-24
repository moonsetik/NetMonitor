using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Win32;

namespace NetMonitor;

internal static class UploadLimits
{
    const string Key = @"SOFTWARE\NetMonitor\UploadLimits";
    public static Dictionary<string,int> Read()
    {
        var rules = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        using var key = Registry.LocalMachine.OpenSubKey(Key);
        if(key==null) return rules;
        foreach(var id in key.GetValueNames())
        {
            if(key.GetValue(id) is not string[] pair || pair.Length!=2 ||
                !Path.IsPathFullyQualified(pair[0]) || pair[1] is not ("1" or "2")) continue;
            rules[pair[0]] = pair[1]=="1"?1:2;
        }
        return rules;
    }

    public static void Set(string id,string path,int level)
    {
        if(level is 1 or 2)
        {
            using var key=Registry.LocalMachine.CreateSubKey(Key);
            key.SetValue(id,new[] {path,level.ToString()},RegistryValueKind.MultiString);
        }
        else
        {
            using var key=Registry.LocalMachine.OpenSubKey(Key,true);
            key?.DeleteValue(id,false);
        }
    }
}
