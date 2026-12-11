using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace SnakeScheduler
{
    public sealed class CpuCore
    {
        public int id, group, tier;
        public int[] logical;
    }
    public sealed class Rule
    {
        public int pid, first = -1, second = -1, cpu = -1, gpu = -1, memory = -1, io = -1;
        public string identity, mode;
        public int[] cores;
        public bool enforce, firstHard;
    }

    internal sealed class Scheduler : IDisposable
    {
        private readonly object gate = new object();
        private readonly int own = Process.GetCurrentProcess().Id;
        private readonly int session = Process.GetCurrentProcess().SessionId;
        private readonly System.Threading.Timer watcher;
        private readonly Func<int,bool> isolationScope;
        private Lease active;
        private CoreIsolation isolation;
        internal readonly CpuCore[] Cores = Win.Cores();
        private string lastNotice = "";
        private int noticeId;
        private bool noticeOk;

        internal Scheduler(Func<int,bool> isolationScope=null)
        {
            this.isolationScope=isolationScope;
            watcher=new System.Threading.Timer(Check,null,1600,1600);
        }

        internal object Overview()
        {
            var procs = new List<object>();
            foreach(var p in Process.GetProcesses())
            using(p)
            {
                try
                {
                    if(p.Id <= 4 || p.Id == own || p.SessionId != session) continue;
                    IntPtr handle=Win.OpenProcess(0x1000,false,p.Id);
                    if(handle==IntPtr.Zero)continue;
                    Instance identity;
                    try{identity=Win.Identity(handle,p.Id);}
                    finally{Win.CloseHandle(handle);}
                    if(identity==null || !AllowedPath(identity.path))continue;
                    string title=p.MainWindowTitle;
                    procs.Add(new {pid=p.Id, name=Path.GetFileName(identity.path), title=title, path=identity.path, identity=identity.time.ToString()});
                }
                catch(InvalidOperationException){}
                catch(Win32Exception){}
            }
            return new {cores=Cores, groups=Cores.Select(c=>c.group).Distinct().Count(), processes=procs, status=Status()};
        }

        private static bool AllowedPath(string path)
        {
            string win=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return !String.IsNullOrEmpty(path) && !path.StartsWith(win.TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase) &&
                !path.StartsWith(@"\\?\",StringComparison.OrdinalIgnoreCase);
        }

        internal object Status()
        {
            lock(gate)
                return new {running=active!=null, pid=active==null?0:active.pid, mode=active==null?"":active.mode, noticeId, noticeOk, noticeMessage=lastNotice,
                    isolation=isolation==null?new int[0]:isolation.ids, affected=isolation==null?0:isolation.Count,
                    exempt=isolation==null?0:isolation.exempt, skipped=isolation==null?0:isolation.Skipped};
        }

        internal bool HasChanges {get {lock(gate)return active!=null || isolation!=null;}}

        private string Report(string message, bool ok=true, bool repeat=true)
        {
            if(repeat || message!=lastNotice || ok!=noticeOk)
            {
                lastNotice=message;
                noticeOk=ok;
                noticeId++;
            }
            return message;
        }

        internal string IsolateLogical(int[] logicalIds, int target, string identity)
        {
            lock(gate)
            {
                if(isolation!=null)throw new InvalidOperationException("请先关闭当前逻辑线程隔离。");
                if(Cores.Length==0 || Cores.Select(c=>c.group).Distinct().Count()!=1)
                    throw new InvalidOperationException("当前仅支持单处理器组的逻辑线程隔离。");
                int[] available=Cores.SelectMany(c=>c.logical).Distinct().ToArray();
                int[] selected=(logicalIds??new int[0]).Distinct().OrderBy(id=>id).ToArray();
                if(selected.Length==0 || selected.Length>=available.Length || selected.Except(available).Any())
                    throw new InvalidOperationException("请选择有效的逻辑线程，并至少留一个 LP 不隔离。");
                if(active!=null)
                {
                    if(target!=0 && target!=active.pid)throw new InvalidOperationException("当前调度目标和要保留的进程不一致。");
                    target=active.pid;
                }
                else if(target!=0)
                {
                    if(String.IsNullOrEmpty(identity))throw new InvalidOperationException("请重新选择调度目标。");
                    var check=Open(target,identity);
                    Win.CloseHandle(check.h);
                }
                var next=new CoreIsolation(selected,Win.Mask(selected),target);
                try { MaintainIsolation(next); }
                catch { next.Release(); throw; }
                if(next.Count==0 && next.Skipped>0)
                    throw new InvalidOperationException("没有可调整的应用完成隔离；"+next.Skipped+" 个应用被拒绝或没有剩余可用核心。");
                isolation=next;
                return Report(next.Skipped==0
                    ? "已确认隔离；本次调整 "+next.Count+" 个应用。"
                    : "隔离已部分应用：已调整 "+next.Count+" 个应用，"+next.Skipped+" 个应用被拒绝或没有剩余可用核心。",next.Skipped==0);
            }
        }

        internal string StopIsolation()
        {
            lock(gate)
            {
                if(isolation==null)return Report("当前没有逻辑线程隔离。");
                var old=isolation;
                string failures=old.Release();
                if(old.Count==0)isolation=null;
                return failures.Length==0?Report("已关闭逻辑线程隔离并还原亲和性。"):Report("部分亲和性没有还原，请再次点关闭隔离："+failures,false);
            }
        }

        private void MaintainIsolation(CoreIsolation lease)
        {
            if(lease.stopping)return;
            foreach(int pid in lease.placements.Where(p=>!p.Value.Alive).Select(p=>p.Key).ToArray())
            {
                Win.CloseHandle(lease.placements[pid].h);
                lease.placements.Remove(pid);
            }
            var seen=new HashSet<int>();
            foreach(var p in Process.GetProcesses())
            using(p)
            {
                if(p.Id<=4 || p.Id==own || p.Id==lease.exempt || lease.placements.ContainsKey(p.Id) ||
                   (isolationScope!=null && !isolationScope(p.Id)))continue;
                try
                {
                    if(p.SessionId!=session || p.ProcessName.Equals("msedgewebview2",StringComparison.OrdinalIgnoreCase))continue;
                    if(lease.rejected.Contains(p.Id)){seen.Add(p.Id);continue;}
                    InstallIsolation(lease,p.Id);
                }
                catch(InvalidOperationException){}
                catch(Win32Exception){}
                if(lease.rejected.Contains(p.Id))seen.Add(p.Id);
            }
            lease.rejected.IntersectWith(seen);
            foreach(var placed in lease.placements.Values.ToArray())
                if(placed.Alive)
                    try{placed.ReassertIsolation(lease.reserve);}
                    catch(Win32Exception){lease.rejected.Add(placed.pid);}
                    catch(InvalidOperationException){lease.rejected.Add(placed.pid);}
        }

        private void InstallIsolation(CoreIsolation lease,int pid)
        {
            IntPtr query=Win.OpenProcess(Win.QueryProcessLimited,false,pid);
            if(query==IntPtr.Zero)return;
            Instance candidate;
            try{candidate=Win.Identity(query,pid);}
            finally{Win.CloseHandle(query);}
            if(candidate==null || !AllowedPath(candidate.path))return;
            IntPtr h=Win.OpenProcess(Win.QueryProcess|Win.SetProcess|Win.Synchronize,false,pid);
            if(h==IntPtr.Zero){lease.rejected.Add(pid);return;}
            bool keep=false;
            try
            {
                var info=Win.Identity(h,pid);
                if(info==null || info.time!=candidate.time || !AllowedPath(info.path))return;
                uint processSession;
                if(!Win.ProcessIdToSessionId((uint)pid,out processSession) || processSession!=(uint)session)return;
                var placement=new ProcessPlacement(h,pid);
                ulong next=placement.originalMask & ~lease.reserve;
                if(next==0){lease.rejected.Add(pid);return;}
                if(next==placement.originalMask)return;
                placement.desired=next;
                try{placement.ApplyMask();}
                catch(Exception error) {
                    if(!(error is InvalidOperationException) && !(error is Win32Exception))throw;
                    if(!placement.TryRestoreMask()) {lease.placements.Add(pid,placement);keep=true;}
                    lease.rejected.Add(pid);
                    return;
                }
                lease.placements.Add(pid,placement);
                keep=true;
            }
            catch(Win32Exception){lease.rejected.Add(pid);}
            finally{if(!keep)Win.CloseHandle(h);}
        }

        internal string Apply(Rule rule)
        {
            lock(gate)
            {
                if(rule==null || rule.pid<5 || rule.pid==own || String.IsNullOrEmpty(rule.identity) || (rule.mode!="s1" && rule.mode!="s2")) throw new InvalidOperationException("请选择应用进程和调度模式。");
                if(active!=null) throw new InvalidOperationException("请先还原当前规则。");
                if(isolation!=null && isolation.exempt!=rule.pid)throw new InvalidOperationException("请先关闭隔离，再以这个进程作为调度目标重新应用隔离。");
                if(Cores.Select(c=>c.group).Distinct().Count()!=1) throw new InvalidOperationException("当前版本仅支持单处理器组，未修改进程。");
                int[] ids=(rule.cores??new int[0]).Distinct().ToArray();
                var pool=Cores.Where(c=>ids.Contains(c.id)).ToArray();
                if(ids.Length!=pool.Length || pool.Length==0) throw new InvalidOperationException("请选择有效的物理核心。");
                var first=pool.FirstOrDefault(c=>c.id==rule.first);
                var second=pool.FirstOrDefault(c=>c.id==rule.second);
                bool dual=rule.mode=="s2";
                if(first==null || (dual && (second==null || second==first))) throw new InvalidOperationException("请选择核心池中的首核。S2 需要两个不同的物理核。");
                if(rule.cpu < -1 || rule.cpu > 4 || rule.gpu < -1 || rule.gpu > 4 ||
                    rule.memory < -1 || rule.memory == 0 || rule.memory > 5 || rule.io < -1 || rule.io > 2)
                    throw new InvalidOperationException("优先级选项无效。");

                var lease=new Lease {pid=rule.pid, mode=rule.mode, enforce=rule.enforce, hard=rule.firstHard || dual};
                try
                {
                    lease.target=Open(rule.pid,rule.identity);
                    lease.target.desired=Win.Mask(pool.SelectMany(c=>c.logical));
                    if((lease.target.desired&lease.target.originalMask)!=lease.target.desired)
                        throw new InvalidOperationException("所选核心不完全在目标原有的允许范围内。可选 LP："+String.Join("、",Enumerable.Range(0,64).Where(n=>(lease.target.originalMask&(1UL<<n))!=0))+"。");
                    var chosen=Win.HotThreads(rule.pid,dual?2:1);
                    if(chosen.Length!=(dual?2:1)) throw new InvalidOperationException("没采到足够的活动线程，请等程序运行后再应用。");
                    for(int i=0;i<chosen.Length;i++)
                        lease.threads.Add(new ThreadPlacement(rule.pid,chosen[i],i==0?first.logical[0]:second.logical[0],lease.hard));
                    lease.target.ApplyMask();
                    if(dual)
                    {
                        var selected=pool.SelectMany(c=> (c==first || c==second) ? c.logical.Take(1) : c.logical)
                            .Where(index=>(lease.target.desired&(1UL<<index))!=0).ToArray();
                        lease.target.SetCpuSets(selected);
                    }
                    foreach(var t in lease.threads)t.Apply();
                    string extras=lease.target.Priorities(rule);
                    active=lease;
                    return Report("已确认进程亲和性："+String.Join("、",pool.Select(c=>"C"+c.id))+"；关键线程 "+String.Join(" / ",chosen)+"。"+extras);
                }
                catch(Exception e)
                {
                    string failed=lease.Release();
                    if(failed.Length>0)throw new InvalidOperationException(e.Message+" 回退时未能恢复："+failed,e);
                    throw;
                }
            }
        }

        private ProcessPlacement Open(int pid,string expected)
        {
            if(pid<=4 || pid==own)throw new InvalidOperationException("请选择用户应用进程。");
            uint sid;
            if(!Win.ProcessIdToSessionId((uint)pid,out sid) || sid!=(uint)session)throw new InvalidOperationException("仅支持当前桌面会话的应用。");
            IntPtr h=Win.OpenProcess(Win.QueryProcess|Win.SetProcess|Win.SetProcessLimited|Win.Synchronize,false,pid);
            if(h==IntPtr.Zero && Marshal.GetLastWin32Error()==5)
                h=Win.OpenProcess(Win.QueryProcess|Win.SetProcess|Win.Synchronize,false,pid);
            if(h==IntPtr.Zero) throw Win.Last("无法调整进程 "+pid);
            try
            {
                var info=Win.Identity(h,pid);
                if(info==null || !AllowedPath(info.path) || (expected!=null && info.time.ToString()!=expected))
                    throw new InvalidOperationException("进程已更换，或不在工具支持范围内。请刷新列表。");
                return new ProcessPlacement(h,pid);
            }
            catch{Win.CloseHandle(h);throw;}
        }

        internal string Stop()
        {
            lock(gate)
            {
                if(active==null)return Report("当前没有运行中的调度规则。");
                var old=active;active=null;
                string failures=old.Release();
                return failures.Length==0?Report("已还原本次调度修改。"):Report("规则已停止，部分设置无法还原："+failures,false);
            }
        }

        private void Check(object state)
        {
            if(!Monitor.TryEnter(gate))return;
            try
            {
                if(isolation!=null)MaintainIsolation(isolation);
                if(active==null)return;
                if(!active.target.Alive){string res=active.Release();active=null;Report("目标应用已退出，规则已停止。"+res,res.Length==0);return;}
                if(!active.enforce && !active.hard)return;
                try
                {
                    if(active.enforce)active.target.Reassert();
                    if(active.hard)
                        foreach(var t in active.threads)
                        {
                            if(!t.Alive)throw new InvalidOperationException("原关键线程已退出，请重新应用规则以采样新线程。");
                            t.Reassert();
                        }
                }
                catch(Exception e)
                {
                    var l=active;active=null;
                    Report("重新绑定失败，规则已停止："+e.Message+" "+l.Release(),false);
                }
            }
            catch(Exception e){Report("调度复查未完成："+e.Message,false,false);}
            finally{Monitor.Exit(gate);}
        }

        public void Dispose(){watcher.Dispose();Stop();StopIsolation();}

        private sealed class CoreIsolation
        {
            internal readonly int[] ids;
            internal readonly ulong reserve;
            internal readonly int exempt;
            internal bool stopping;
            internal readonly Dictionary<int,ProcessPlacement> placements=new Dictionary<int,ProcessPlacement>();
            internal readonly HashSet<int> rejected=new HashSet<int>();
            internal int Count{get{return placements.Count;}}
            internal int Skipped{get{return rejected.Count;}}
            internal CoreIsolation(int[] ids,ulong reserve,int exempt){this.ids=ids;this.reserve=reserve;this.exempt=exempt;}
            internal string Release()
            {
                stopping=true;
                var failed=new List<int>();
                foreach(var pair in placements.ToArray())
                {
                    if(!pair.Value.TryRestoreMask()){failed.Add(pair.Key);continue;}
                    Win.CloseHandle(pair.Value.h);
                    placements.Remove(pair.Key);
                }
                return String.Join("、",failed);
            }
        }

        private sealed class Lease
        {
            public int pid;
            public string mode;
            public bool enforce,hard;
            public ProcessPlacement target;
            public readonly List<ThreadPlacement> threads=new List<ThreadPlacement>();
            public string Release()
            {
                var failed=new List<string>();
                if(target!=null)target.RestoreMask(failed);
                foreach(var t in threads)t.Release(failed);
                if(target!=null)target.Release(failed);
                return String.Join("；",failed.ToArray());
            }
        }
    }

    internal sealed class ProcessPlacement
    {
        internal readonly IntPtr h;
        internal readonly int pid;
        internal readonly ulong originalMask;
        internal ulong desired;
        private bool maskChanged;
        private uint[] priorSets;
        private readonly List<KeyValuePair<string,Func<bool>>> restore=new List<KeyValuePair<string,Func<bool>>>();

        internal ProcessPlacement(IntPtr h,int pid)
        {
            this.h=h;this.pid=pid;
            UIntPtr mask,system;
            if(!Win.GetProcessAffinityMask(h,out mask,out system) || mask==UIntPtr.Zero)throw Win.Last("读取进程核心范围");
            originalMask=mask.ToUInt64();
        }
        internal bool Alive {get{return Win.WaitForSingleObject(h,0)==258;}}
        internal void ApplyMask()
        {
            UIntPtr now,system;
            if(!Win.GetProcessAffinityMask(h,out now,out system))throw Win.Last("读取实际亲和性");
            if(now.ToUInt64()==desired)return;
            if(!Win.SetProcessAffinityMask(h,new UIntPtr(desired)))throw Win.Last("设置进程 "+pid+" 的亲和性");
            maskChanged=true;
            if(!Win.GetProcessAffinityMask(h,out now,out system))throw Win.Last("确认进程亲和性");
            if(now.ToUInt64()!=desired)throw new InvalidOperationException("Windows 未确认全部核心绑定。");
        }
        internal void Reassert()
        {
            UIntPtr now, system;
            if(!Win.GetProcessAffinityMask(h,out now,out system))throw Win.Last("重查进程亲和性");
            if(now.ToUInt64()!=desired)ApplyMask();
        }
        internal void ReassertIsolation(ulong reserve)
        {
            UIntPtr now, system;
            if(!Win.GetProcessAffinityMask(h,out now,out system))throw Win.Last("复查隔离亲和性");
            ulong next=now.ToUInt64() & ~reserve;
            if(next==0)next=desired;
            if(now.ToUInt64()==next)return;
            desired=next;
            ApplyMask();
        }
        private uint[] ReadCpuSets()
        {
            uint count;
            if(!Win.GetProcessDefaultCpuSets(h,null,0,out count) && Marshal.GetLastWin32Error()!=122)
                throw Win.Last("查询 CPU Sets");
            var sets=new uint[count];
            if(count>0 && !Win.GetProcessDefaultCpuSets(h,sets,count,out count))throw Win.Last("读取 CPU Sets");
            return sets.Take((int)count).ToArray();
        }
        private bool CpuSetsMatch(uint[] expected)
        {
            return ReadCpuSets().OrderBy(v=>v).SequenceEqual(expected.OrderBy(v=>v));
        }
        internal void SetCpuSets(int[] logical)
        {
            uint[] old=ReadCpuSets();
            uint[] sets=Win.CpuSets(logical);
            if(sets.Length!=logical.Length)throw new InvalidOperationException("当前系统没有为全部所选逻辑处理器提供 CPU Sets。");
            if(!Win.SetProcessDefaultCpuSets(h,sets,(uint)sets.Length))throw Win.Last("写入 S2 CPU Sets");
            priorSets=old;
            if(!CpuSetsMatch(sets))throw new InvalidOperationException("Windows 未确认 S2 的 CPU Sets。");
        }
        internal string Priorities(Rule r)
        {
            var note=new List<string>();
            uint[] cpu={0x40,0x4000,0x20,0x8000,0x80};
            if(r.cpu>=0)
            {
                uint old=Win.GetPriorityClass(h);
                if(old==0)throw Win.Last("读取 CPU 优先级");
                uint value=cpu[r.cpu];
                if(old!=value)
                {
                    if(!Win.SetPriorityClass(h,value))throw Win.Last("设置 CPU 优先级");
                    restore.Add(Pair("CPU",()=>Win.SetPriorityClass(h,old) && Win.GetPriorityClass(h)==old));
                }
                if(Win.GetPriorityClass(h)!=value)throw new InvalidOperationException("Windows 未确认 CPU 优先级。");
                note.Add("CPU");
            }
            if(r.gpu>=0)
            {
                try
                {
                    int old,actual, value=r.gpu;
                    Win.CheckNt(Win.GpuGet(h,out old),"读取 GPU 优先级");
                    if(old!=value)
                    {
                        Win.CheckNt(Win.GpuSet(h,value),"设置 GPU 优先级");
                        restore.Add(Pair("GPU",()=>{int now;return Win.GpuSet(h,old)==0 && Win.GpuGet(h,out now)==0 && now==old;}));
                    }
                    Win.CheckNt(Win.GpuGet(h,out actual),"确认 GPU 优先级");
                    if(actual!=value)throw new InvalidOperationException("Windows 未确认 GPU 优先级。");
                    note.Add("GPU");
                }
                catch(EntryPointNotFoundException){throw new InvalidOperationException("当前 Windows 或显卡驱动没有提供 GPU 优先级接口。");}
            }
            if(r.memory>=1)
            {
                int old, actual, value=r.memory;
                if(!Win.GetProcessInformation(h,0,out old,4))throw Win.Last("读取内存优先级");
                if(old!=value)
                {
                    if(!Win.SetProcessInformation(h,0,ref value,4))throw Win.Last("设置内存优先级");
                    restore.Add(Pair("内存",()=>{int prev=old,now;return Win.SetProcessInformation(h,0,ref prev,4) &&
                        Win.GetProcessInformation(h,0,out now,4) && now==old;}));
                }
                if(!Win.GetProcessInformation(h,0,out actual,4))throw Win.Last("确认内存优先级");
                if(actual!=r.memory)throw new InvalidOperationException("Windows 未确认内存优先级。");
                note.Add("内存");
            }
            if(r.io>=0)
            {
                int old, actual, len, value=r.io;
                Win.CheckNt(Win.NtQueryInformationProcess(h,33,out old,4,out len),"读取 I/O 优先级");
                if(old!=value)
                {
                    Win.CheckNt(Win.NtSetInformationProcess(h,33,ref value,4),"设置 I/O 优先级");
                    restore.Add(Pair("I/O",()=>{int prev=old,now,bytes;return Win.NtSetInformationProcess(h,33,ref prev,4)==0 &&
                        Win.NtQueryInformationProcess(h,33,out now,4,out bytes)==0 && now==old;}));
                }
                Win.CheckNt(Win.NtQueryInformationProcess(h,33,out actual,4,out len),"确认 I/O 优先级");
                if(actual!=r.io)throw new InvalidOperationException("Windows 未确认 I/O 优先级。");
                note.Add("I/O");
            }
            return note.Count==0?"":" 已确认优先级："+String.Join("、",note)+"。";
        }
        private static KeyValuePair<string,Func<bool>> Pair(string name,Func<bool> f){return new KeyValuePair<string,Func<bool>>(name,f);}
        internal void RestoreMask(List<string> failures)
        {if(!TryRestoreMask()) failures.Add("进程 "+pid+" 核心范围");}
        internal bool TryRestoreMask()
        {
            if(!maskChanged || !Alive)return true;
            UIntPtr now,system;
            return Win.SetProcessAffinityMask(h,new UIntPtr(originalMask)) &&
                Win.GetProcessAffinityMask(h,out now,out system) && now.ToUInt64()==originalMask;
        }
        internal void Release(List<string> failures)
        {
            try
            {
                if(!Alive)return;
                try{
                    if(priorSets!=null && (!Win.SetProcessDefaultCpuSets(h,priorSets.Length==0?null:priorSets,(uint)priorSets.Length)
                        || !CpuSetsMatch(priorSets)))failures.Add("CPU Sets");
                }catch{failures.Add("CPU Sets");}
                for(int i=restore.Count-1;i>=0;i--)
                {
                    var item=restore[i];
                    try{if(!item.Value())failures.Add(item.Key);}catch{failures.Add(item.Key);}
                }
            }
            finally{Win.CloseHandle(h);}
        }
    }

    internal sealed class ThreadPlacement
    {
        private readonly IntPtr h;
        private readonly int tid, cpu;
        private readonly bool hard;
        private Win.ProcessorNumber oldIdeal;
        private UIntPtr oldMask;
        private bool touched;
        internal ThreadPlacement(int pid,int tid,int cpu,bool hard)
        {
            this.tid=tid;this.cpu=cpu;this.hard=hard;
            h=Win.OpenThread(Win.SetThread|Win.QueryThread|Win.Synchronize,false,(uint)tid);
            if(h==IntPtr.Zero)throw Win.Last("打开关键线程 "+tid);
            try
            {
                if(Win.GetProcessIdOfThread(h)!=(uint)pid || !Alive)throw new InvalidOperationException("关键线程已退出。");
                if(hard)
                {
                    Win.GroupAffinity prior;
                    if(!Win.GetThreadGroupAffinity(h,out prior))throw Win.Last("读取线程原有核心范围");
                    if(prior.group!=0 || prior.mask==UIntPtr.Zero)throw new InvalidOperationException("关键线程不在可用的处理器组内。");
                    oldMask=prior.mask;
                }
            }
            catch{Win.CloseHandle(h);throw;}
        }
        internal bool Alive{get{return Win.WaitForSingleObject(h,0)==258;}}
        internal void Apply()
        {
            if(hard)
            {
                if(Win.SetThreadAffinityMask(h,new UIntPtr(1UL<<cpu))==UIntPtr.Zero)throw Win.Last("固定关键线程");
                touched=true;
                if(!HardMatch(1UL<<cpu))throw new InvalidOperationException("Windows 未确认线程 "+tid+" 的核心绑定。");
            }
            else
            {
                var n=new Win.ProcessorNumber{number=(byte)cpu};
                if(!Win.SetThreadIdealProcessorEx(h,ref n,out oldIdeal))throw Win.Last("设置关键线程首选核");
                touched=true;
                if(!IdealMatch(n))throw new InvalidOperationException("Windows 未确认线程 "+tid+" 的首选核。");
            }
        }
        private bool HardMatch(ulong expected)
        {
            Win.GroupAffinity current;
            if(!Win.GetThreadGroupAffinity(h,out current))throw Win.Last("确认关键线程 "+tid+" 的亲和性");
            return current.group==0 && current.mask.ToUInt64()==expected;
        }
        private bool IdealMatch(Win.ProcessorNumber expected)
        {
            Win.ProcessorNumber current;
            if(!Win.GetThreadIdealProcessorEx(h,out current))throw Win.Last("确认关键线程 "+tid+" 的首选核");
            return expected.group==current.group && expected.number==current.number;
        }
        internal void Reassert(){if(hard && !HardMatch(1UL<<cpu))Apply();}
        internal void Release(List<string> failures)
        {
            try
            {
                if(!Alive || !touched)return;
                if(hard)
                {
                    if(Win.SetThreadAffinityMask(h,oldMask)==UIntPtr.Zero || !HardMatch(oldMask.ToUInt64()))failures.Add("线程 "+tid);
                }
                if(!hard && oldIdeal.number<64 && oldIdeal.group==0)
                {
                    Win.ProcessorNumber ignored;
                    if(!Win.SetThreadIdealProcessorEx(h,ref oldIdeal,out ignored) || !IdealMatch(oldIdeal))failures.Add("线程首选核 "+tid);
                }
            }
            catch{failures.Add("线程 "+tid);}
            finally{Win.CloseHandle(h);}
        }
    }

    internal sealed class Instance{internal long time;internal string path;}
    internal static class Win
    {
        internal const uint QueryProcess=0x0400, QueryProcessLimited=0x1000, SetProcess=0x0200, SetProcessLimited=0x2000,
            SetThread=0x0020, QueryThread=0x0040, Synchronize=0x00100000;
        internal static Win32Exception Last(string action)
        {
            int code=Marshal.GetLastWin32Error();
            return Error(action,code);
        }
        internal static Win32Exception Error(string action,int code)
        {
            return new Win32Exception(code,action+"失败（Windows 错误 "+code+"："+new Win32Exception(code).Message+"）。");
        }
        internal static void CheckNt(int status,string action)
        {
            if(status!=0)throw Error(action+"［NTSTATUS 0x"+((uint)status).ToString("X8")+"］",unchecked((int)RtlNtStatusToDosError(status)));
        }
        internal static ulong Mask(IEnumerable<int> nums){ulong result=0;foreach(int n in nums)result|=1UL<<n;return result;}
        internal static CpuCore[] Cores()
        {
            uint size=0; GetLogicalProcessorInformationEx(0,IntPtr.Zero,ref size);
            if(size==0)throw Last("查询处理器拓扑");
            IntPtr p=Marshal.AllocHGlobal((int)size);
            try
            {
                if(!GetLogicalProcessorInformationEx(0,p,ref size))throw Last("读取处理器拓扑");
                var cores=new List<CpuCore>();
                for(int pos=0;pos<size;)
                {
                    int bytes=Marshal.ReadInt32(p,pos+4);
                    if(bytes<48 || pos+bytes>size)break;
                    if(Marshal.ReadInt32(p,pos)==0)
                    {
                        int count=Marshal.ReadInt16(p,pos+30);
                        for(int k=0;k<count && 32+16*(k+1)<=bytes;k++)
                        {
                            int off=pos+32+16*k;
                            ulong mask=unchecked((ulong)Marshal.ReadInt64(p,off));
                            var ids=Enumerable.Range(0,64).Where(i=>(mask&(1UL<<i))!=0).ToArray();
                            if(ids.Length>0)cores.Add(new CpuCore{group=Marshal.ReadInt16(p,off+8),tier=Marshal.ReadByte(p,pos+9),logical=ids});
                        }
                    }
                    pos+=bytes;
                }
                var sorted=cores.OrderBy(c=>c.group).ThenBy(c=>c.logical[0]).ToArray();
                for(int i=0;i<sorted.Length;i++)sorted[i].id=i;
                return sorted;
            }
            finally{Marshal.FreeHGlobal(p);}
        }
        internal static uint[] CpuSets(int[] logical)
        {
            uint size;
            GetSystemCpuSetInformation(IntPtr.Zero,0,out size,IntPtr.Zero,0);
            if(size==0)return new uint[0];
            IntPtr p=Marshal.AllocHGlobal((int)size);
            try
            {
                if(!GetSystemCpuSetInformation(p,size,out size,IntPtr.Zero,0))return new uint[0];
                var ids=new List<uint>();
                for(int pos=0;pos<size;)
                {
                    int bytes=Marshal.ReadInt32(p,pos);
                    if(bytes<20 || pos+bytes>size)break;
                    if(Marshal.ReadInt32(p,pos+4)==0 && Marshal.ReadInt16(p,pos+12)==0 && logical.Contains((int)Marshal.ReadByte(p,pos+14)))
                        ids.Add(unchecked((uint)Marshal.ReadInt32(p,pos+8)));
                    pos+=bytes;
                }
                return ids.Distinct().ToArray();
            }
            finally{Marshal.FreeHGlobal(p);}
        }
        internal static Instance Identity(IntPtr h,int pid)
        {
            int cap=32768;var b=new System.Text.StringBuilder(cap);
            long start,exit,kernel,user;
            if(!QueryFullProcessImageName(h,0,b,ref cap) || !GetProcessTimes(h,out start,out exit,out kernel,out user))return null;
            return new Instance{time=start,path=b.ToString()};
        }
        internal static int[] HotThreads(int pid,int count)
        {
            var first=ThreadTimes(pid);
            for(int tries=0;tries<3;tries++)
            {
                Thread.Sleep(400);
                var second=ThreadTimes(pid);
                var ordered=second.Where(p=>first.ContainsKey(p.Key) && p.Value>first[p.Key])
                    .OrderByDescending(p=>p.Value-first[p.Key]).ThenBy(p=>p.Key).ToArray();
                var chosen=new List<int>();
                int blocked=0;
                foreach(var pair in ordered)
                {
                    IntPtr h=OpenThread(SetThread|QueryThread|Synchronize,false,(uint)pair.Key);
                    if(h==IntPtr.Zero){if(Marshal.GetLastWin32Error()==5)blocked++;continue;}
                    try{if(GetProcessIdOfThread(h)==(uint)pid && WaitForSingleObject(h,0)==258)chosen.Add(pair.Key);}
                    finally{CloseHandle(h);}
                    if(chosen.Count==count)return chosen.ToArray();
                }
                if(tries==2 && blocked>0 && chosen.Count+blocked>=count)
                    throw Error("打开足够数量的可调整关键线程",5);
                first=second;
            }
            return new int[0];
        }
        private static Dictionary<int,ulong> ThreadTimes(int pid)
        {
            var result=new Dictionary<int,ulong>();
            using(var p=Process.GetProcessById(pid))
            foreach(ProcessThread t in p.Threads)
            using(t)
            {
                IntPtr h=OpenThread(0x0800,false,(uint)t.Id);
                if(h==IntPtr.Zero)continue;
                ulong cycles;
                try{if(GetProcessIdOfThread(h)==(uint)pid && QueryThreadCycleTime(h,out cycles)) result[t.Id]=cycles;}
                finally{CloseHandle(h);}
            }
            return result;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct ProcessorNumber {public ushort group;public byte number, reserved;}
        [StructLayout(LayoutKind.Sequential)] internal struct GroupAffinity {public UIntPtr mask;public ushort group,a,b,c;}
        [DllImport("kernel32.dll",SetLastError=true)] internal static extern bool GetLogicalProcessorInformationEx(int rel,IntPtr p,ref uint size);
        [DllImport("kernel32.dll",SetLastError=true)] internal static extern bool GetSystemCpuSetInformation(IntPtr p,uint len,out uint size,IntPtr h,uint flags);
        [DllImport("kernel32.dll",SetLastError=true)] internal static extern bool GetProcessDefaultCpuSets(IntPtr h,[Out] uint[] ids,uint count,out uint needed);
        [DllImport("kernel32.dll",SetLastError=true)] internal static extern bool SetProcessDefaultCpuSets(IntPtr h,uint[] ids,uint count);
        [DllImport("kernel32.dll",SetLastError=true)] internal static extern IntPtr OpenProcess(uint access,bool inherit,int pid);
        [DllImport("kernel32.dll",SetLastError=true)] internal static extern IntPtr OpenThread(uint access,bool inherit,uint tid);
        [DllImport("kernel32.dll")] internal static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] internal static extern uint WaitForSingleObject(IntPtr h,uint timeout);
        [DllImport("kernel32.dll")] internal static extern bool ProcessIdToSessionId(uint pid,out uint sid);
        [DllImport("kernel32.dll")] internal static extern uint GetProcessIdOfThread(IntPtr h);
        [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode)] internal static extern bool QueryFullProcessImageName(IntPtr h,int flags,System.Text.StringBuilder p,ref int size);
        [DllImport("kernel32.dll")] internal static extern bool GetProcessTimes(IntPtr h,out long start,out long end,out long kernel,out long user);
        [DllImport("kernel32.dll")] internal static extern bool QueryThreadCycleTime(IntPtr h,out ulong cycles);
        [DllImport("kernel32.dll",SetLastError=true)] internal static extern bool GetProcessAffinityMask(IntPtr h,out UIntPtr mask,out UIntPtr system);
        [DllImport("kernel32.dll",SetLastError=true)] internal static extern bool SetProcessAffinityMask(IntPtr h,UIntPtr mask);
        [DllImport("kernel32.dll",SetLastError=true)] internal static extern UIntPtr SetThreadAffinityMask(IntPtr h,UIntPtr mask);
        [DllImport("kernel32.dll",SetLastError=true)] internal static extern bool GetThreadGroupAffinity(IntPtr h,out GroupAffinity affinity);
        [DllImport("kernel32.dll",SetLastError=true)] internal static extern bool SetThreadIdealProcessorEx(IntPtr h,ref ProcessorNumber n,out ProcessorNumber old);
        [DllImport("kernel32.dll",SetLastError=true)] internal static extern bool GetThreadIdealProcessorEx(IntPtr h,out ProcessorNumber n);
        [DllImport("kernel32.dll",SetLastError=true)] internal static extern uint GetPriorityClass(IntPtr h);
        [DllImport("kernel32.dll",SetLastError=true)] internal static extern bool SetPriorityClass(IntPtr h,uint cls);
        [DllImport("gdi32.dll",EntryPoint="D3DKMTGetProcessSchedulingPriorityClass")] internal static extern int GpuGet(IntPtr h,out int cls);
        [DllImport("gdi32.dll",EntryPoint="D3DKMTSetProcessSchedulingPriorityClass")] internal static extern int GpuSet(IntPtr h,int cls);
        [DllImport("kernel32.dll",SetLastError=true)] internal static extern bool GetProcessInformation(IntPtr h,int cls,out int info,int size);
        [DllImport("kernel32.dll",SetLastError=true)] internal static extern bool SetProcessInformation(IntPtr h,int cls,ref int info,int size);
        [DllImport("ntdll.dll")] private static extern uint RtlNtStatusToDosError(int status);
        [DllImport("ntdll.dll")] internal static extern int NtQueryInformationProcess(IntPtr h,int cls,out int data,int len,out int returned);
        [DllImport("ntdll.dll")] internal static extern int NtSetInformationProcess(IntPtr h,int cls,ref int data,int len);
    }
}
