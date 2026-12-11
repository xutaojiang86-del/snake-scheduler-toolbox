using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SnakeScheduler
{
    internal sealed class SystemTools : IDisposable
    {
        private const string PriorityPath=@"SYSTEM\CurrentControlSet\Control\PriorityControl";
        private const string Priority="Win32PrioritySeparation";
        private readonly string backup;
        private uint held;
        internal SystemTools(string data){backup=Path.Combine(data,"win32-priority-original.txt");}
        internal bool HasTimerRequest {get{return held!=0;}}

        internal object Info()
        {
            var p=Registry.GetValue(@"HKEY_LOCAL_MACHINE\"+PriorityPath,Priority,null);
            uint low,high,now;
            bool timed=NtQueryTimerResolution(out low,out high,out now)==0;
            return new {win32=p, hasBackup=File.Exists(backup),
                timer=timed?now/10000.0:0, min=timed?high/10000.0:0, max=timed?low/10000.0:0, held=held/10000.0};
        }

        internal string SetWin32(int value)
        {
            if(value!=2 && value!=26 && value!=40)throw new InvalidOperationException("无效的 Win32 优先级预设。");
            using(var key=Registry.LocalMachine.OpenSubKey(PriorityPath,true))
            {
                if(key==null)throw new InvalidOperationException("不能写入 Win32 优先级。");
                var old=key.GetValue(Priority);
                if(old!=null && key.GetValueKind(Priority)!=RegistryValueKind.DWord)throw new InvalidOperationException("现有值类型异常，未修改。");
                if(!File.Exists(backup))
                {
                    using(var stream=new FileStream(backup,FileMode.CreateNew,FileAccess.Write))
                    using(var writer=new StreamWriter(stream))writer.Write(old==null?"absent":((int)old).ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                key.SetValue(Priority,value,RegistryValueKind.DWord);
                if(!Object.Equals(key.GetValue(Priority),value))throw new IOException("写入后校验失败。");
            }
            return "已保存 Win32 优先级 "+value+"（0x"+value.ToString("X2")+"）；建议注销或重启后对比。";
        }

        internal string RestoreWin32()
        {
            if(!File.Exists(backup))return "没有本工具的 Win32 优先级备份。";
            string original=File.ReadAllText(backup).Trim();
            using(var key=Registry.LocalMachine.OpenSubKey(PriorityPath,true))
            {
                if(key==null)throw new InvalidOperationException("无法写入注册表。");
                if(original=="absent")
                {
                    key.DeleteValue(Priority,false);
                    if(key.GetValue(Priority)!=null)throw new IOException("还原校验失败。");
                }
                else
                {
                    int value;
                    if(!Int32.TryParse(original,out value))throw new IOException("原始备份格式不正确。");
                    key.SetValue(Priority,value,RegistryValueKind.DWord);
                    if(!Object.Equals(key.GetValue(Priority),value))throw new IOException("还原校验失败。");
                }
            }
            File.Delete(backup);
            return "已恢复 Win32 优先级原值。";
        }
        internal string Timer(double ms)
        {
            uint low,high,current;
            if(Double.IsNaN(ms) || Double.IsInfinity(ms) || NtQueryTimerResolution(out low,out high,out current)!=0 ||
               ms<high/10000.0 || ms>low/10000.0)throw new InvalidOperationException("请求值超出系统支持范围。");
            uint desired=(uint)Math.Round(ms*10000.0);
            if(held==desired)return "该计时器请求已在生效。";
            ReleaseTimer();
            if(NtSetTimerResolution(desired,true,out current)!=0)throw new InvalidOperationException("Windows 拒绝计时器请求。");
            held=desired;
            return "已请求 "+ms.ToString("0.###")+" ms，当前系统读数 "+(current/10000.0).ToString("0.####")+" ms。";
        }
        internal string ReleaseTimer()
        {
            if(held==0)return "没有活动计时器请求。";
            uint ignored;
            if(NtSetTimerResolution(held,false,out ignored)!=0)throw new InvalidOperationException("无法释放计时器请求。");
            held=0;
            return "已释放本工具的计时器请求。";
        }
        public void Dispose(){try{ReleaseTimer();}catch {}}
        [DllImport("ntdll.dll")] private static extern int NtQueryTimerResolution(out uint low,out uint high,out uint current);
        [DllImport("ntdll.dll")] private static extern int NtSetTimerResolution(uint request,[MarshalAs(UnmanagedType.U1)] bool enable,out uint current);
    }
}
