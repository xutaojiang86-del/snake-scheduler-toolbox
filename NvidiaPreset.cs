using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace SnakeScheduler
{
    internal sealed class NvidiaPreset
    {
        internal const string FileName="nvidia-global.json";
        private const int Missing=-160, NotSupported=-104;
        private readonly OptimizationStore store;
        internal NvidiaPreset(OptimizationStore store){this.store=store;}
        internal sealed class Entry
        {
            internal readonly uint Id, Value;
            internal readonly string Name;
            internal Entry(uint id,uint value,string name){Id=id;Value=value;Name=name;}
        }
        // Public setting identifiers and DRS interface definitions: NVIDIA/nvapi.
        // Two older driver settings are checked by enumerating the driver's allowed values.
        internal static readonly Entry[] Settings={
            new Entry(0x0005F543,1,"低延迟模式开启"),
            new Entry(0x0064B541,1,"最高可用刷新率"),
            new Entry(0x00A879CF,0x08416747,"垂直同步强制关闭"),
            new Entry(0x20D690F8,0,"Vulkan/OpenGL 原生呈现"),
            new Entry(0x0019BB68,0,"允许负 LOD 偏移"),
            new Entry(0x0084CD70,0,"关闭各向异性过滤优化"),
            new Entry(0x00E73211,0,"关闭各向异性采样优化"),
            new Entry(0x101E61A9,0,"关闭各向异性过滤级别"),
            new Entry(0x10D2BB16,1,"各向异性过滤使用指定级别"),
            new Entry(0x00AC8497,102400,"着色器缓存上限 100 GB"),
            new Entry(0x1057EB71,1,"最高性能优先"),
            new Entry(0x10ECECC9,1,"CUDA 优先不回退系统内存"),
            new Entry(0x2072C5A3,0,"OpenGL GDI 优先性能")
        };
        public sealed class Original
        {
            public uint Id {get;set;}
            public uint Value {get;set;}
            public bool Override {get;set;}
        }
        public sealed class Backup {public List<Original> Items {get;set;}}
        private static readonly Dictionary<uint,Entry> byId=Settings.ToDictionary(x=>x.Id);
        private Backup ReadBackup()
        {
            var backup=store.Read<Backup>(FileName);
            if(backup!=null && (backup.Items==null || backup.Items.Count==0 || backup.Items.Count>Settings.Length ||
                backup.Items.Any(x=>x==null || !byId.ContainsKey(x.Id)) || backup.Items.Select(x=>x.Id).Distinct().Count()!=backup.Items.Count))
                throw new IOException("显卡备份内容无效。");
            return backup;
        }
        internal OptimizationResult Apply()
        {
            using(var driver=new Driver())
            {
                var previous=ReadBackup();
                var pending=new List<Original>();
                var skipped=new List<string>();
                foreach(var entry in Settings)
                {
                    uint value;bool local;
                    int rc=driver.Read(entry.Id,out value,out local);
                    if(rc==0 && value==entry.Value)continue;
                    if(rc==NotSupported || rc==Missing && !driver.Offers(entry.Id,entry.Value))
                    {skipped.Add(entry.Name);continue;}
                    if(rc!=0 && rc!=Missing)Driver.Check(rc,"读取 "+entry.Name);
                    int written=driver.Write(entry.Id,entry.Value);
                    if(written==Missing || written==NotSupported || written==-5)
                    {skipped.Add(entry.Name);continue;}
                    Driver.Check(written,"设置 "+entry.Name);
                    pending.Add(new Original{Id=entry.Id,Value=value,Override=local});
                }
                if(pending.Count!=0)
                {
                    var saved=previous??new Backup{Items=new List<Original>()};
                    saved.Items.AddRange(pending.Where(x=>!saved.Items.Any(y=>y.Id==x.Id)).ToArray());
                    store.Save(FileName,saved);
                    driver.Commit();
                    driver.Reopen();
                    foreach(var row in pending)
                    {
                        uint value;bool local;
                        if(driver.Read(row.Id,out value,out local)!=0 || !local || value!=byId[row.Id].Value)
                            throw new IOException("驱动未确认「"+byId[row.Id].Name+"」；可用「还原显卡」。");
                    }
                }
                int confirmed=Settings.Length-skipped.Count;
                return new OptimizationResult("显卡设置已确认 "+confirmed+" / "+Settings.Length+" 项"+
                    (skipped.Count==0?"。":"；驱动未提供："+String.Join("、",skipped)+"。"),skipped.Count==0);
            }
        }
        internal OptimizationResult Restore()
        {
            var backup=ReadBackup();
            if(backup==null)return new OptimizationResult("没有需要还原的显卡设置。");
            using(var driver=new Driver())
            {
                bool dirty=false;
                foreach(var row in backup.Items)
                {
                    uint value;bool local;
                    int rc=driver.Read(row.Id,out value,out local);
                    if(rc!=Missing && rc!=0)Driver.Check(rc,"读取 "+byId[row.Id].Name);
                    if(row.Override?rc==0 && local && value==row.Value:rc==Missing || !local)continue;
                    if(rc==0 && (!local || value!=byId[row.Id].Value))
                        throw new IOException("「"+byId[row.Id].Name+"」已被其他程序改动，保留原备份。");
                    if(row.Override)Driver.Check(driver.Write(row.Id,row.Value),"还原 "+byId[row.Id].Name);
                    else driver.Delete(row.Id);
                    dirty=true;
                }
                if(dirty){driver.Commit();driver.Reopen();}
                foreach(var row in backup.Items)
                {
                    uint value;bool local;
                    int rc=driver.Read(row.Id,out value,out local);
                    if(row.Override?rc!=0 || !local || value!=row.Value:rc!=Missing && (rc!=0 || local))
                        throw new IOException("驱动未确认还原「"+byId[row.Id].Name+"」，已保留备份。");
                }
            }
            store.Clear(FileName);
            return new OptimizationResult("已恢复 NVIDIA 全局设置原值。");
        }
        internal sealed class Driver : IDisposable
        {
            // NVDRS_SETTING version 1 uses 2048 UTF-16 characters and 4100-byte value unions.
            private const int Size=12320, Id=4100, Type=4104, Location=4108, Predefined=4112, Current=8220;
            private IntPtr dll,session,profile;
            private Query query;
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Query(uint id);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Initialize();
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Session(out IntPtr session);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Operation(IntPtr session);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Global(IntPtr session,out IntPtr profile);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadSetting(IntPtr session,IntPtr profile,uint id,IntPtr setting);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SetSetting(IntPtr session,IntPtr profile,IntPtr setting);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int DeleteSetting(IntPtr session,IntPtr profile,uint id);
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ListValues(uint id,ref uint count,IntPtr values);
            internal Driver()
            {
                try
                {
                    dll=LoadLibraryEx(Path.Combine(Environment.SystemDirectory,"nvapi64.dll"),IntPtr.Zero,0x800);
                    if(dll==IntPtr.Zero)throw new IOException("未安装支持的 NVIDIA 显卡驱动。");
                    var address=GetProcAddress(dll,"nvapi_QueryInterface");
                    if(address==IntPtr.Zero)throw new IOException("NVIDIA 驱动接口不可用。");
                    query=(Query)Marshal.GetDelegateForFunctionPointer(address,typeof(Query));
                    Check(Api<Initialize>(0x0150e828)(),"初始化 NVIDIA 驱动");
                    Reopen();
                }
                catch{Dispose();throw;}
            }
            private T Api<T>(uint id) where T:class
            {
                var address=query(id);
                if(address==IntPtr.Zero)throw new IOException("当前 NVIDIA 驱动没有所需的设置接口。");
                return Marshal.GetDelegateForFunctionPointer(address,typeof(T)) as T;
            }
            internal static void Check(int result,string label)
            {
                if(result==-175 || result==-137)throw new Win32Exception(5,label+"被驱动拒绝。");
                if(result!=0)throw new IOException(label+"失败（NVIDIA "+result+"）。");
            }
            private static IntPtr Allocate(int size)
            {
                IntPtr p=Marshal.AllocHGlobal(size);
                Marshal.Copy(new byte[size],0,p,size);
                Marshal.WriteInt32(p,size|0x10000);
                return p;
            }
            internal void Reopen()
            {
                if(session!=IntPtr.Zero)
                {
                    Check(Api<Operation>(0xdad9cff8)(session),"关闭驱动会话");
                    session=IntPtr.Zero;
                }
                Check(Api<Session>(0x0694d52e)(out session),"建立驱动会话");
                Check(Api<Operation>(0x375dbd6b)(session),"读取驱动设置");
                Check(Api<Global>(0xda8466a0)(session,out profile),"读取 NVIDIA 全局基础配置");
                if(profile==IntPtr.Zero)throw new IOException("驱动未返回 NVIDIA 全局基础配置。");
            }
            internal int Read(uint id,out uint value,out bool local)
            {
                value=0;local=false;
                var p=Allocate(Size);
                try
                {
                    int rc=Api<ReadSetting>(0x73bf8338)(session,profile,id,p);
                    if(rc!=0)return rc;
                    if(Marshal.ReadInt32(p,Type)!=0)return NotSupported;
                    value=unchecked((uint)Marshal.ReadInt32(p,Current));
                    local=Marshal.ReadInt32(p,Location)==0 && Marshal.ReadInt32(p,Predefined)==0;
                    return 0;
                }
                finally{Marshal.FreeHGlobal(p);}
            }
            internal bool Offers(uint id,uint value)
            {
                const int stride=4100,first=12+stride,max=100;
                var p=Allocate(first+max*stride);
                try
                {
                    uint count=max;
                    if(Api<ListValues>(0x2ec39f90)(id,ref count,p)!=0 || count>max || Marshal.ReadInt32(p,8)!=0)return false;
                    int values=Marshal.ReadInt32(p,4);
                    if(values<1 || values>max)return false;
                    for(int i=0;i<Math.Min(values,(int)count);i++)
                        if(unchecked((uint)Marshal.ReadInt32(p,first+i*stride))==value)return true;
                    return false;
                }
                finally{Marshal.FreeHGlobal(p);}
            }
            internal int Write(uint id,uint value)
            {
                var p=Allocate(Size);
                try
                {
                    Marshal.WriteInt32(p,Id,unchecked((int)id));
                    Marshal.WriteInt32(p,Current,unchecked((int)value));
                    return Api<SetSetting>(0x577dd202)(session,profile,p);
                }
                finally{Marshal.FreeHGlobal(p);}
            }
            internal void Delete(uint id){Check(Api<DeleteSetting>(0xe4a26362)(session,profile,id),"移除工具添加的显卡设置");}
            internal void Commit(){Check(Api<Operation>(0xfcbc7e14)(session),"保存 NVIDIA 驱动设置");}
            public void Dispose()
            {
                if(session!=IntPtr.Zero){try{Api<Operation>(0xdad9cff8)(session);}catch{}session=IntPtr.Zero;}
                if(dll!=IntPtr.Zero){FreeLibrary(dll);dll=IntPtr.Zero;}
            }
            [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern IntPtr LoadLibraryEx(string path,IntPtr file,uint flags);
            [DllImport("kernel32.dll",CharSet=CharSet.Ansi,ExactSpelling=true)] private static extern IntPtr GetProcAddress(IntPtr module,string name);
            [DllImport("kernel32.dll")] private static extern bool FreeLibrary(IntPtr module);
        }
    }
}
