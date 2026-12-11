using System;
using System.IO;
using Microsoft.Win32;

namespace SnakeScheduler
{
    internal sealed class AppSettings
    {
        private const string RunPath=@"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string PreferencePath=@"Software\SnakeScheduler";
        private const string StartupName="SnakeScheduler-Toolbox";
        private const string CloseName="CloseBehavior";
        private readonly string startupCommand;

        internal AppSettings(string executable){startupCommand="\""+Path.GetFullPath(executable)+"\" --at-login";}
        internal string CloseBehavior {get;private set;}

        internal void Load()
        {
            using(var key=Registry.CurrentUser.OpenSubKey(PreferencePath))
                CloseBehavior=key!=null && Object.Equals(key.GetValue(CloseName),"tray")?"tray":"exit";
        }

        internal object Info()
        {
            string cmd;
            using(var key=Registry.CurrentUser.OpenSubKey(RunPath))
                cmd=key==null?null:key.GetValue(StartupName,null,RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            return new {startup=!String.IsNullOrWhiteSpace(cmd),
                startupHere=String.Equals(cmd,startupCommand,StringComparison.OrdinalIgnoreCase),closeBehavior=CloseBehavior};
        }

        internal string SetStartup(bool enabled)
        {
            if(enabled && startupCommand.Length>260)
                throw new InvalidOperationException("程序路径太长，请移到较短的固定路径后再开启自启动。");
            using(var key=enabled?Registry.CurrentUser.CreateSubKey(RunPath):Registry.CurrentUser.OpenSubKey(RunPath,true))
            {
                if(enabled)
                {
                    if(key==null)throw new IOException("无法写入当前账户的启动项。");
                    key.SetValue(StartupName,startupCommand,RegistryValueKind.String);
                    if(!Object.Equals(key.GetValue(StartupName),startupCommand))throw new IOException("无法确认自启动设置。");
                }
                else if(key!=null)
                {
                    key.DeleteValue(StartupName,false);
                    if(key.GetValue(StartupName)!=null)throw new IOException("无法移除自启动项。");
                }
            }
            return enabled?"已开启开机自动启动，下次登录 Windows 后打开。":"已关闭开机自动启动。";
        }

        internal string SetCloseBehavior(string value)
        {
            if(value!="exit" && value!="tray")throw new ArgumentException("关闭行为选项无效。");
            using(var key=Registry.CurrentUser.CreateSubKey(PreferencePath))
            {
                if(key==null)throw new IOException("无法保存关闭行为。");
                key.SetValue(CloseName,value,RegistryValueKind.String);
            }
            CloseBehavior=value;
            return value=="tray"?"已设置：关闭窗口时最小化到系统托盘。":"已设置：关闭窗口时退出程序。";
        }
    }
}
