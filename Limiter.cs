using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace NetMonitor;

internal sealed class Limiter : IDisposable
{
    readonly CancellationTokenSource stop = new();
    readonly Task worker;
    public volatile string? Error;

    public Limiter(Func<Dictionary<string,RatePolicy>> read)
    {
        worker=Task.Run(async ()=>{
            var apps=new Dictionary<string,Group>(StringComparer.OrdinalIgnoreCase);
            try
            {
                long refresh=0;
                while(!stop.IsCancellationRequested)
                {
                    try
                    {
                        if(Environment.TickCount64>=refresh)
                        {
                            var limits=read();
                            foreach(var key in apps.Keys.ToArray())
                                if(limits.GetValueOrDefault(key)!=apps[key].Level) { apps[key].Dispose(); apps.Remove(key); }
                            foreach(var pair in limits)
                                if(pair.Value.Limited && !apps.ContainsKey(pair.Key)) apps.Add(pair.Key,new Group(pair.Key,pair.Value));
                            refresh=Environment.TickCount64+750;
                        }
                        string? error=null;
                        foreach(var group in apps.Values)
                        {
                            try { group.Update(); }
                            catch(Exception ex) { group.Clear(); error ??= ex.Message; }
                        }
                        Error=error;
                    }
                    catch(Exception ex) { Error=ex.Message; }
                    await Task.Delay(apps.Count==0 ? 250 : Error==null ? 40 : 1000,stop.Token);
                }
            }
            catch(OperationCanceledException) when(stop.IsCancellationRequested) { }
            finally { foreach(var group in apps.Values) group.Dispose(); }
        });
    }

    sealed class Group(string path,RatePolicy level) : IDisposable
    {
        public RatePolicy Level => level;
        readonly Direction? receive=level.Down==0 ? null : new Direction(level.Down,true);
        readonly Direction? send=level.Up==0 ? null : new Direction(level.Up,false);
        public void Update()
        {
            var endpoints=PortOwners.Find(PortOwners.Processes(path));
            receive?.Update(endpoints);
            send?.Update(endpoints);
        }
        public void Clear() { receive?.Clear(); send?.Clear(); }
        public void Dispose() => Clear();
    }

    sealed class Direction(int level,bool download)
    {
        readonly Pacer.Schedule schedule=new(level);
        readonly Dictionary<PortOwners.Endpoint[],Pacer> pumps=new();
        public void Update(PortOwners.Endpoint[] endpoints)
        {
            var pending = endpoints.ToHashSet();
            // Keep existing schedules and kernel queues alive as new flows appear.
            foreach(var pair in pumps.ToArray())
            {
                if(pair.Value.Error is Exception error) throw error;
                if(pair.Key.All(pending.Contains))
                {
                    pending.ExceptWith(pair.Key);
                    continue;
                }
                pair.Value.Dispose();
                pumps.Remove(pair.Key);
            }
            // Preserve individual queues as short connections come and go.
            // For high fan-out applications batch only the excess endpoints.
            int separate=Math.Max(0,16-pumps.Count);
            foreach(var item in pending.Take(separate).ToArray())
            {
                PortOwners.Endpoint[] single=[item];
                pumps.Add(single,new Pacer(single,schedule,download));
                pending.Remove(item);
            }
            if(pumps.Count>=32 && pending.Count>0)
            {
                foreach(var batch in pumps.Where(p=>p.Key.Length>1).ToArray())
                {
                    pending.UnionWith(batch.Key);
                    batch.Value.Dispose();
                    pumps.Remove(batch.Key);
                }
            }
            foreach(var chunk in pending.Chunk(24)) pumps.Add(chunk,new Pacer(chunk,schedule,download));
        }
        public void Clear()
        {
            foreach(var pump in pumps.Values) pump.Dispose();
            pumps.Clear();
        }
    }
    public void Dispose()
    {
        stop.Cancel();
        worker.GetAwaiter().GetResult();
        stop.Dispose();
    }
}
