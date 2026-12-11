using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace SnakeScheduler
{
    internal sealed class OptimizationStore
    {
        private readonly string directory;
        private readonly JavaScriptSerializer json=new JavaScriptSerializer();
        internal OptimizationStore(string directory){this.directory=directory;}
        internal bool Has(string name){return directory!=null && File.Exists(Path.Combine(directory,name));}
        internal T Read<T>(string name) where T:class
        {
            if(!Has(name))return null;
            var file=new FileInfo(Path.Combine(directory,name));
            if((file.Attributes&FileAttributes.ReparsePoint)!=0 || file.Length>65536)throw new IOException("优化备份文件无效。");
            var value=json.Deserialize<T>(File.ReadAllText(file.FullName));
            if(value==null)throw new IOException("优化备份文件无效。");
            return value;
        }
        internal void Save<T>(string name,T value)
        {
            string path=Path.Combine(directory,name), temp=Path.Combine(directory,Guid.NewGuid().ToString("N")+".tmp");
            try
            {
                File.WriteAllText(temp,json.Serialize(value));
                if(File.Exists(path))File.Replace(temp,path,null);else File.Move(temp,path);
            }
            finally{if(File.Exists(temp))File.Delete(temp);}
        }
        internal void Clear(string name){File.Delete(Path.Combine(directory,name));}
    }

    internal sealed class OptimizationTools
    {
        private const string QueueFile="input-queues.json", PowerFile="power-before.json";
        private const string MouseKey=@"SYSTEM\CurrentControlSet\Services\mouclass\Parameters", MouseValue="MouseDataQueueSize";
        private const string KeyboardKey=@"SYSTEM\CurrentControlSet\Services\kbdclass\Parameters", KeyboardValue="KeyboardDataQueueSize";
        private static readonly Guid Amd=new Guid("47159c80-9098-42e5-8fac-3ad353a8b95a"), Intel=new Guid("35808374-e135-4c64-ad69-391576ddbb09");
        private readonly string assets;
        private readonly OptimizationStore store;
        private readonly NvidiaPreset gpu;
        internal OptimizationTools(string directory,string assets)
        {this.assets=assets;store=new OptimizationStore(directory);gpu=new NvidiaPreset(store);}
        internal object Info(){return new{gpu=store.Has(NvidiaPreset.FileName),input=store.Has(QueueFile),power=store.Has(PowerFile)};}
        internal bool NeedsPlanFile(string cmd){return !Installed(cmd=="intelPower"?Intel:Amd);}
        internal OptimizationResult Run(string cmd,string planPath)
        {
            switch(cmd)
            {
                case "gpuOptimize":return gpu.Apply();
                case "gpuRestore":return gpu.Restore();
                case "inputOptimize":return new OptimizationResult(Queues(false));
                case "inputRestore":return new OptimizationResult(Queues(true));
                case "amdPower":return new OptimizationResult(ApplyPower(false,planPath));
                case "intelPower":return new OptimizationResult(ApplyPower(true,planPath));
                case "powerRestore":return new OptimizationResult(RestorePower());
                default:throw new ArgumentException("未知优化项目。");
            }
        }
        public sealed class InputBackup
        {
            public int? Mouse {get;set;}
            public int? Keyboard {get;set;}
        }
        private static int? ReadQueue(RegistryKey key,string name)
        {
            object old=key.GetValue(name,null);
            if(old==null)return null;
            if(key.GetValueKind(name)!=RegistryValueKind.DWord)throw new IOException(name+" 的注册表数据类型异常。");
            return (int)old;
        }
        private static void WriteQueue(RegistryKey key,string name,int? value)
        {
            if(ReadQueue(key,name)==value)return;
            if(value.HasValue)key.SetValue(name,value.Value,RegistryValueKind.DWord);else key.DeleteValue(name,false);
            if(ReadQueue(key,name)!=value)throw new IOException(name+" 写入后校验失败。");
        }
        private string Queues(bool restore)
        {
            var snapshot=store.Read<InputBackup>(QueueFile);
            if(restore && snapshot==null)return "没有需要还原的键鼠队列。";
            using(var mouse=Registry.LocalMachine.OpenSubKey(MouseKey,true))
            using(var keyboard=Registry.LocalMachine.OpenSubKey(KeyboardKey,true))
            {
                if(mouse==null || keyboard==null)throw new IOException("找不到键盘或鼠标驱动的参数项。");
                var before=new InputBackup{Mouse=ReadQueue(mouse,MouseValue),Keyboard=ReadQueue(keyboard,KeyboardValue)};
                var desired=restore?snapshot:new InputBackup{Mouse=16,Keyboard=32};
                if(before.Mouse==desired.Mouse && before.Keyboard==desired.Keyboard)
                {
                    if(restore)store.Clear(QueueFile);
                    return restore?"键鼠队列已经是原值。":"鼠标队列已为 16，键盘队列已为 32。";
                }
                bool created=!restore && snapshot==null;
                if(created)store.Save(QueueFile,before);
                try
                {
                    WriteQueue(mouse,MouseValue,desired.Mouse);
                    WriteQueue(keyboard,KeyboardValue,desired.Keyboard);
                }
                catch(Exception error)
                {
                    bool undone=true;
                    try{WriteQueue(mouse,MouseValue,before.Mouse);}catch{undone=false;}
                    try{WriteQueue(keyboard,KeyboardValue,before.Keyboard);}catch{undone=false;}
                    if(created && undone)store.Clear(QueueFile);
                    if(!undone)throw new IOException(error.Message+" 部分改动未能回退，已保留备份。",error);
                    throw;
                }
            }
            if(restore)store.Clear(QueueFile);
            return restore?"已恢复键鼠队列原值，重启后生效。":"已写入并核对：鼠标队列 16、键盘队列 32。重启后生效。";
        }

        public sealed class PowerBackup {public Guid Original {get;set;}}
        private static string WindowsPowerCommand(string args)
        {
            using(var p=Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"powercfg.exe"),args)
            {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true}))
            {
                if(p==null)throw new IOException("无法启动 Windows 电源计划工具。");
                var output=p.StandardOutput.ReadToEndAsync();
                var error=p.StandardError.ReadToEndAsync();
                if(!p.WaitForExit(15000)){try{p.Kill();}catch{}throw new IOException("Windows 电源计划工具响应超时。");}
                Task.WaitAll(output,error);
                if(p.ExitCode!=0)
                {
                    string details=(error.Result+" "+output.Result).Trim().Replace("\r"," ").Replace("\n"," ");
                    throw new IOException(details.Length>0?details:"Windows 电源计划操作失败，退出码 "+p.ExitCode+"。");
                }
                return output.Result;
            }
        }
        private static bool Installed(Guid target)
        {
            string output=WindowsPowerCommand("/list");
            return output.IndexOf(target.ToString(),StringComparison.OrdinalIgnoreCase)>=0;
        }
        private static Guid Active()
        {
            IntPtr pointer;
            int status=PowerGetActiveScheme(IntPtr.Zero,out pointer);
            if(status!=0 || pointer==IntPtr.Zero)throw Win.Error("读取当前电源计划",status);
            try{return (Guid)Marshal.PtrToStructure(pointer,typeof(Guid));}
            finally{LocalFree(pointer);}
        }
        private static void Activate(Guid id)
        {
            int status=PowerSetActiveScheme(IntPtr.Zero,ref id);
            if(status!=0)throw Win.Error("启用电源计划",status);
            if(Active()!=id)throw new IOException("Windows 未确认已切换电源计划。");
        }
        private string ApplyPower(bool intel,string planPath)
        {
            var id=intel?Intel:Amd;
            string label=intel?"Intel":"AMD";
            var prior=Active();
            if(prior==id)return label+" 电源计划已启用。";
            if(!Installed(id))
            {
                if(String.IsNullOrEmpty(planPath) || !String.Equals(Path.GetExtension(planPath),".pow",StringComparison.OrdinalIgnoreCase))
                    throw new IOException("请选择有效的 Windows 电源计划文件（.pow）。");
                string path=Path.Combine(assets,Guid.NewGuid().ToString("N")+".pow");
                try
                {
                    using(var source=File.OpenRead(planPath))
                    {
                        if(source.Length==0 || source.Length>8*1024*1024)throw new IOException("该电源计划文件的大小不符合要求。");
                        using(var file=File.Open(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))source.CopyTo(file);
                    }
                    WindowsPowerCommand("/import \""+path+"\" "+id);
                }
                finally{if(File.Exists(path))File.Delete(path);}
                if(!Installed(id))throw new IOException("Windows 未确认已导入 "+label+" 电源计划。");
            }
            if(!store.Has(PowerFile))store.Save(PowerFile,new PowerBackup{Original=prior});
            Activate(id);
            return "已启用 "+label+" 电源计划。";
        }
        private string RestorePower()
        {
            var original=store.Read<PowerBackup>(PowerFile);
            if(original==null)return "没有需要还原的电源计划。";
            if(original.Original==Guid.Empty || !Installed(original.Original))throw new IOException("原电源计划已不存在，请在 Windows 电源选项中手动选择。");
            Activate(original.Original);
            store.Clear(PowerFile);
            return "已切回使用本工具前的电源计划。";
        }
        [DllImport("powrprof.dll")] private static extern int PowerGetActiveScheme(IntPtr root,out IntPtr guid);
        [DllImport("powrprof.dll")] private static extern int PowerSetActiveScheme(IntPtr root,ref Guid guid);
        [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr p);
    }
    internal sealed class OptimizationResult
    {
        internal readonly string Text;
        internal readonly bool Full;
        internal OptimizationResult(string text,bool full=true){Text=text;Full=full;}
    }
}
