using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace NetMonitor;

// Resolve owners before installing narrowly scoped filters. Never divert all host traffic.
internal static class PortOwners
{
    [DllImport("iphlpapi.dll")]
    static extern int GetExtendedTcpTable(IntPtr table, ref int bytes, bool sorted, int family, int type, int reserved);
    [DllImport("iphlpapi.dll")]
    static extern int GetExtendedUdpTable(IntPtr table, ref int bytes, bool sorted, int family, int type, int reserved);

    internal readonly record struct Endpoint(bool V6,bool Tcp,int Port,int Remote)
    {
        public string Match(bool download)
        {
            string address=V6?"ipv6":"ip";
            string local=download?"DstPort":"SrcPort";
            string peer=download?"SrcPort":"DstPort";
            return Tcp ? $"({address} and tcp.{local} == {Port} and tcp.{peer} == {Remote})"
                       : $"({address} and udp.{local} == {Port})";
        }
    }

    [DllImport("kernel32.dll",SetLastError=true)]
    static extern SafeProcessHandle OpenProcess(uint access,bool inherit,int pid);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(SafeProcessHandle process,int flags,StringBuilder path,ref int length);

    internal static HashSet<int> Processes(string path)
    {
        HashSet<int> ids = [];
        foreach(var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
        {
            using(process)
            {
                try {
                    using var handle = OpenProcess(0x1000,false,process.Id); // PROCESS_QUERY_LIMITED_INFORMATION
                    if(handle.IsInvalid) continue;
                    int length=Math.Max(path.Length+1,512);
                    var actual=new StringBuilder(length);
                    if(QueryFullProcessImageName(handle,0,actual,ref length) &&
                       string.Equals(path,actual.ToString(),StringComparison.OrdinalIgnoreCase)) ids.Add(process.Id);
                }
                catch(Exception e) when(e is Win32Exception or InvalidOperationException or NotSupportedException) { }
            }
        }
        return ids;
    }

    internal static Endpoint[] Find(HashSet<int> ids)
    {
        if(ids.Count==0) return [];
        HashSet<Endpoint> selected = [], shared = [];
        foreach(bool v6 in new[]{false,true})
        foreach(bool tcp in new[]{true,false})
        {
            int bytes=16384;
            for(int attempt=0;attempt<4;attempt++)
            {
                var memory=Marshal.AllocHGlobal(bytes);
                try
                {
                    int error=tcp ? GetExtendedTcpTable(memory,ref bytes,false,v6?23:2,5,0)
                                  : GetExtendedUdpTable(memory,ref bytes,false,v6?23:2,1,0);
                    if(error==122) continue;
                    if(error==232) break;
                    if(error!=0) throw new Win32Exception(error);
                    int stride=tcp ? (v6?56:24) : (v6?28:12);
                    int count=Marshal.ReadInt32(memory);
                    for(int i=0;i<count;i++)
                    {
                        var row=memory+4+i*stride;
                        if(tcp && Marshal.ReadInt32(row,v6?48:0) is not (3 or 4 or 5 or 8)) continue;
                        int Port(int offset) => Marshal.ReadByte(row,offset)*256+Marshal.ReadByte(row,offset+1);
                        var item = new Endpoint(v6,tcp,Port(v6?20:tcp?8:4),tcp?Port(v6?44:16):0);
                        if(item.Port==0 || tcp && item.Remote==0) continue;
                        if(ids.Contains(Marshal.ReadInt32(row,stride-4))) selected.Add(item);
                        else shared.Add(item);
                    }
                    break;
                }
                finally { Marshal.FreeHGlobal(memory); }
            }
        }
        selected.ExceptWith(shared);
        return selected.OrderBy(p=>p.Port).ThenBy(p=>p.Remote).ThenBy(p=>p.V6).ToArray();
    }
}
