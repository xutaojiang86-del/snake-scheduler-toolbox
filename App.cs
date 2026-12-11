using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

[assembly: AssemblyTitle("蛇蝎调度工具箱")]
[assembly: AssemblyProduct("蛇蝎调度工具箱")]
[assembly: AssemblyVersion("3.0.0.0")]
[assembly: AssemblyFileVersion("3.0.0.0")]

namespace SnakeScheduler
{
    internal static class App
    {
        internal static string Data, Assets, WebProfile, ImportedProfile;
        internal static readonly bool Admin=new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        private static extern IntPtr LoadLibraryEx(string path,IntPtr file,uint flags);
        [DllImport("kernel32.dll",SetLastError=true)]
        private static extern bool SetDefaultDllDirectories(uint flags);

        [STAThread]
        private static void Main(string[] args)
        {
            try
            {
                bool first;
                string suffix=Admin?"-Administrator":"";
                using(var activate=new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\SnakeScheduler-ShowWindow"+suffix))
                using(var single=new Mutex(true,@"Local\SnakeScheduler-Toolbox"+suffix,out first))
                {
                    if(!first)
                    {
                        if(Array.IndexOf(args,"--at-login")<0)activate.Set();
                        return;
                    }
                    var assembly=Assembly.GetExecutingAssembly();
                    string hash;
                    using(var file=File.OpenRead(assembly.Location))
                    using(var sha=SHA256.Create())hash=BitConverter.ToString(sha.ComputeHash(file),0,8).Replace("-","");
                    Data=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SnakeScheduler");
                    Directory.CreateDirectory(Data);
                    string runtime=Admin?AdminRuntimeRoot():Data;
                    Assets=Path.Combine(runtime,"app-"+hash);
                    EnsurePlainDirectory(Assets);
                    EnsurePlainDirectory(Path.Combine(Assets,"site"));
                    WebProfile=Admin?Path.Combine(runtime,"webview-"+WindowsIdentity.GetCurrent().User.Value):Path.Combine(Data,"webview");
                    EnsurePlainDirectory(WebProfile);
                    if(Admin)PrepareAdminBrowser();
                    if(Admin && args.Length==2 && args[0]=="--restore-draft" && args[1].Length<=16384)
                        ImportedProfile=System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(args[1]));
                    foreach(string file in new[]{"index.html","style.css","app.js","snake.png"})
                        Extract(assembly,file,Path.Combine(Assets,"site",file));
                    foreach(string file in new[]{"Microsoft.Web.WebView2.Core.dll","Microsoft.Web.WebView2.WinForms.dll","WebView2Loader.dll"})
                        Extract(assembly,file,Path.Combine(Assets,file));
                    AppDomain.CurrentDomain.AssemblyResolve+=(sender,request)=>{
                        string n=new AssemblyName(request.Name).Name;
                        return n=="Microsoft.Web.WebView2.Core" || n=="Microsoft.Web.WebView2.WinForms" ?
                            Assembly.LoadFrom(Path.Combine(Assets,n+".dll")):null;
                    };
                    if(!SetDefaultDllDirectories(0x800))
                        throw Win.Last("配置系统组件搜索路径");
                    if(LoadLibraryEx(Path.Combine(Assets,"WebView2Loader.dll"),IntPtr.Zero,0x800|0x100)==IntPtr.Zero)
                        throw Win.Last("加载 WebView2 界面组件");
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Run(activate);
                }
            }
            catch(Exception e){MessageBox.Show(e.Message,"蛇蝎调度工具箱",MessageBoxButtons.OK,MessageBoxIcon.Error);}
        }
        private static void EnsurePlainDirectory(string path)
        {
            Directory.CreateDirectory(path);
            if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
                throw new IOException("组件目录包含重解析点，无法安全启动："+path);
        }
        private static string AdminRuntimeRoot()
        {
            string path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"SnakeScheduler-Runtime");
            var administrators=new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null);
            var system=new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null);
            var acl=new DirectorySecurity();
            acl.SetAccessRuleProtection(true,false);
            acl.SetOwner(administrators);
            foreach(var who in new[]{administrators,system})
                acl.AddAccessRule(new FileSystemAccessRule(who,FileSystemRights.FullControl,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
            Directory.CreateDirectory(path,acl);
            EnsurePlainDirectory(path);
            var actual=Directory.GetAccessControl(path);
            var owner=actual.GetOwner(typeof(SecurityIdentifier));
            if(!actual.AreAccessRulesProtected || (!administrators.Equals(owner) && !system.Equals(owner)))
                throw new IOException("管理员运行目录权限不正确："+path);
            foreach(FileSystemAccessRule rule in actual.GetAccessRules(true,true,typeof(SecurityIdentifier)))
                if(rule.AccessControlType==AccessControlType.Allow && !administrators.Equals(rule.IdentityReference) &&
                    !system.Equals(rule.IdentityReference))
                    throw new IOException("管理员运行目录权限不正确："+path);
            return path;
        }
        private static void PrepareAdminBrowser()
        {
            string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),"Microsoft","EdgeWebView","Application");
            if(!Directory.Exists(root) || (File.GetAttributes(root)&FileAttributes.ReparsePoint)!=0)
                throw new InvalidOperationException("管理员模式需要已为所有用户安装的 Microsoft Edge WebView2 Runtime。");
            var versions=new List<KeyValuePair<Version,string>>();
            foreach(string folder in Directory.GetDirectories(root))
            {
                Version version;
                string exe=Path.Combine(folder,"msedgewebview2.exe");
                if(Version.TryParse(Path.GetFileName(folder),out version) &&
                   (File.GetAttributes(folder)&FileAttributes.ReparsePoint)==0 && File.Exists(exe) &&
                   (File.GetAttributes(exe)&FileAttributes.ReparsePoint)==0)
                    versions.Add(new KeyValuePair<Version,string>(version,folder));
            }
            if(versions.Count==0)throw new InvalidOperationException("找不到系统安装目录中的 Microsoft Edge WebView2 Runtime。");
            foreach(System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                string key=(string)entry.Key;
                if(key.StartsWith("WEBVIEW2_",StringComparison.OrdinalIgnoreCase))Environment.SetEnvironmentVariable(key,null);
            }
            // Keep elevated UI code and browser state out of user-writable locations.
            Environment.SetEnvironmentVariable("WEBVIEW2_BROWSER_EXECUTABLE_FOLDER",versions.OrderByDescending(v=>v.Key).First().Value);
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER",WebProfile);
            Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS","--disable-extensions");
            Environment.SetEnvironmentVariable("WEBVIEW2_RELEASE_CHANNEL_PREFERENCE","0");
        }
        private static void Extract(Assembly assembly,string name,string path)
        {
            using(var input=assembly.GetManifestResourceStream("Pack."+name))
            using(var mem=new MemoryStream())
            {
                input.CopyTo(mem);
                byte[] bytes=mem.ToArray();
                if(File.Exists(path))
                {
                    if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
                        throw new IOException("组件文件包含重解析点："+path);
                    if(System.Linq.Enumerable.SequenceEqual(File.ReadAllBytes(path),bytes))return;
                    File.Delete(path);
                }
                File.WriteAllBytes(path,bytes);
            }
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Run(EventWaitHandle activate){using(var form=new MainWindow(activate))Application.Run(form);}
    }
    internal sealed class MainWindow : GlassWindow
    {
        private const string Home="https://snake.local/index.html";
        private readonly WebView2 browser=new WebView2();
        private readonly StartupSurface startup;
        private readonly Scheduler scheduler=new Scheduler();
        private readonly SystemTools system=new SystemTools(App.Data);
        private readonly OptimizationTools optimizer=new OptimizationTools(App.Admin?Path.GetDirectoryName(App.Assets):null,App.Assets);
        private readonly JavaScriptSerializer json=new JavaScriptSerializer();
        private readonly AppSettings settings=new AppSettings(Application.ExecutablePath);
        private readonly System.Windows.Forms.Timer pulse=new System.Windows.Forms.Timer{Interval=2000};
        private readonly System.Windows.Forms.Timer activation=new System.Windows.Forms.Timer{Interval=350};
        private readonly NotifyIcon tray;
        private readonly ContextMenuStrip trayMenu;
        private readonly bool admin=App.Admin;
        private bool busy, forceExit, hiddenToTray;
        private FormWindowState restoreState;

        internal MainWindow(EventWaitHandle activate)
        {
            Text="蛇蝎调度工具箱";
            Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            using(var stream=typeof(App).Assembly.GetManifestResourceStream("Pack.snake.png"))
            using(var image=new Bitmap(stream))
                BrandImage=new Bitmap(image);
            BackColor=Color.FromArgb(18,12,31);
            MinimumSize=new Size(800,640);
            Size=new Size(1250,800);
            StartPosition=FormStartPosition.CenterScreen;
            browser.DefaultBackgroundColor=BackColor;
            SetContent(browser);
            startup=new StartupSurface(BrandImage);
            SetContent(startup);
            startup.BringToFront();
            settings.Load();
            trayMenu=new ContextMenuStrip();
            trayMenu.Items.Add("打开蛇蝎调度工具箱",null,(sender,args)=>RestoreWindow());
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add("退出程序",null,(sender,args)=>ExitFromTray());
            tray=new NotifyIcon{Icon=Icon,Text="蛇蝎调度工具箱",ContextMenuStrip=trayMenu};
            tray.MouseDoubleClick+=(sender,args)=>{if(args.Button==MouseButtons.Left)RestoreWindow();};
            activation.Tick+=(sender,args)=>{if(activate.WaitOne(0))RestoreWindow();};
            activation.Start();
            Shown+=Start;
            pulse.Tick+=(sender,args)=>{if(!busy)Post(new{kind="status",value=scheduler.Status()});};
            FormClosing+=OnClosing;
            FormClosed+=(sender,args)=>{activation.Dispose();pulse.Dispose();tray.Visible=false;tray.Dispose();trayMenu.Dispose();scheduler.Dispose();system.Dispose();};
        }
        private void RestoreWindow()
        {
            if(hiddenToTray)
            {
                hiddenToTray=false;
                Show();
                WindowState=restoreState;
                tray.Visible=false;
            }
            else if(WindowState==FormWindowState.Minimized)WindowState=FormWindowState.Normal;
            Activate();
        }
        private void ExitFromTray()
        {
            if(busy)
            {
                tray.ShowBalloonTip(2500,"蛇蝎调度工具箱","请等当前操作完成后再退出。",ToolTipIcon.Info);
                return;
            }
            forceExit=true;
            Close();
        }
        private void OnClosing(object sender,FormClosingEventArgs args)
        {
            if(args.CloseReason!=CloseReason.UserClosing)return;
            if(!forceExit && settings.CloseBehavior=="tray")
            {
                args.Cancel=true;
                restoreState=WindowState==FormWindowState.Maximized?FormWindowState.Maximized:FormWindowState.Normal;
                tray.Visible=true;
                hiddenToTray=true;
                Hide();
                return;
            }
            if(busy)
            {
                args.Cancel=true;
                Post(new{kind="notice",message="请等当前操作完成再退出。",ok=false});
            }
        }
        private async void Start(object sender,EventArgs args)
        {
            try
            {
                startup.Update();
                var env=await CoreWebView2Environment.CreateAsync(null,App.WebProfile);
                if(IsDisposed || Disposing)return;
                await browser.EnsureCoreWebView2Async(env);
                if(IsDisposed || Disposing)return;
                var web=browser.CoreWebView2;
                web.SetVirtualHostNameToFolderMapping("snake.local",Path.Combine(App.Assets,"site"),CoreWebView2HostResourceAccessKind.Deny);
                web.Settings.IsStatusBarEnabled=false;
                web.Settings.AreDevToolsEnabled=false;
                web.NavigationStarting+=(s,e)=>{e.Cancel=e.Uri!=Home;};
                web.NewWindowRequested+=(s,e)=>{e.Handled=true;};
                web.DownloadStarting+=(s,e)=>{e.Cancel=true;};
                web.NavigationCompleted+=(s,e)=>{
                    if(e.IsSuccess || IsDisposed || Disposing)return;
                    StartFailed("界面载入失败："+e.WebErrorStatus);
                };
                web.WebMessageReceived+=MessageReceived;
                browser.Source=new Uri(Home);
                pulse.Start();
            }
            catch(Exception e)
            {if(!IsDisposed && !Disposing)StartFailed("无法打开界面，请检查 WebView2 Runtime。\n"+e.Message);}
        }
        private void StartFailed(string message)
        {
            MessageBox.Show(this,message,Text,MessageBoxButtons.OK,MessageBoxIcon.Error);
            forceExit=true;
            Close();
        }
        private void Post(object message)
        {
            if(!IsDisposed && !Disposing && browser.CoreWebView2!=null)
                browser.CoreWebView2.PostWebMessageAsJson(json.Serialize(message));
        }
        private void RestartElevated(Dictionary<string,object> msg)
        {
            if(admin)return;
            if(scheduler.HasChanges || system.HasTimerRequest)
                throw new InvalidOperationException("请先还原调度、关闭隔离并释放计时器，再切换到管理员模式。");
            object profile;
            string args="";
            if(msg.TryGetValue("profile",out profile) && profile is Dictionary<string,object>)
            {
                string encoded=Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json.Serialize(profile)));
                if(encoded.Length<=16384)args="--restore-draft "+encoded;
            }
            using(var process=Process.Start(new ProcessStartInfo(Application.ExecutablePath,args)
                {UseShellExecute=true,Verb="runas",WorkingDirectory=Path.GetDirectoryName(Application.ExecutablePath)}))
                if(process==null)throw new InvalidOperationException("Windows 未能启动管理员实例。");
        }
        private string FailureMessage(Exception error)
        {
            var native=error.GetBaseException() as Win32Exception;
            if(native!=null && native.NativeErrorCode==1223)return "已取消 Windows 管理员授权。";
            bool denied=error is UnauthorizedAccessException || error is System.Security.SecurityException ||
                (native!=null && (native.NativeErrorCode==5 || native.NativeErrorCode==1314));
            if(!denied)return error.Message;
            return error.Message+(admin?" 当前已是管理员；此操作仍受目标进程或系统权限限制。":
                " 当前为普通模式；可点「以管理员重启」后重试。");
        }
        private async void MessageReceived(object sender,CoreWebView2WebMessageReceivedEventArgs e)
        {
            if(e.Source!=Home || busy)return;
            Dictionary<string,object> msg;
            try{msg=json.Deserialize<Dictionary<string,object>>(e.WebMessageAsJson);}catch(ArgumentException){return;}
            object raw;
            if(msg==null || !msg.TryGetValue("cmd",out raw) || !(raw is string))return;
            string cmd=(string)raw;
            busy=true;
            Post(new{kind="busy",on=true});
            try
            {
                string notice=null;
                switch(cmd)
                {
                    case "refresh":
                        var items=await Task.Run(()=>scheduler.Overview());
                        Post(new{kind="overview",value=items,admin,importedProfile=App.ImportedProfile});
                        App.ImportedProfile=null;
                        object report;
                        if(msg.TryGetValue("report",out report) && true.Equals(report))notice="已刷新进程。";
                        break;
                    case "apply":
                        object data;
                        if(!msg.TryGetValue("rule",out data))throw new InvalidOperationException("没有指定调度规则。");
                        Rule r=json.ConvertToType<Rule>(data);
                        await Task.Run(()=>scheduler.Apply(r));
                        break;
                    case "stop": await Task.Run(()=>scheduler.Stop()); break;
                    case "elevate":
                        RestartElevated(msg);
                        if(!admin)
                        {
                            busy=false;
                            forceExit=true;
                            Close();
                            return;
                        }
                        break;
                    case "isolate":
                        int[] logicalIds=json.ConvertToType<int[]>(msg["logicalIds"]);
                        int target=Convert.ToInt32(msg["target"]);
                        string identity=msg.ContainsKey("identity")?Convert.ToString(msg["identity"]):null;
                        await Task.Run(()=>scheduler.IsolateLogical(logicalIds,target,identity));
                        break;
                    case "isolateOff":
                        await Task.Run(()=>scheduler.StopIsolation());
                        break;
                    case "winset":
                    case "winrestore":
                        if(!admin)throw new InvalidOperationException("修改系统 Win32 优先级需要管理员权限。请点「以管理员重启」。");
                        notice=cmd=="winset" ? system.SetWin32(Convert.ToInt32(msg["value"])) : system.RestoreWin32();
                        break;
                    case "timer":
                        notice=system.Timer(Convert.ToDouble(msg["value"],System.Globalization.CultureInfo.InvariantCulture));break;
                    case "timerOff": notice=system.ReleaseTimer();break;
                    case "startup":
                        if(!(msg["value"] is bool))throw new ArgumentException("自启动选项无效。");
                        notice=settings.SetStartup((bool)msg["value"]);break;
                    case "closeBehavior":
                        notice=settings.SetCloseBehavior(Convert.ToString(msg["value"]));break;
                    case "gpuOptimize":
                    case "gpuRestore":
                    case "inputOptimize":
                    case "inputRestore":
                    case "amdPower":
                    case "intelPower":
                    case "powerRestore":
                        if(!admin)throw new UnauthorizedAccessException("此操作需要管理员权限。");
                        string planPath=null;
                        if((cmd=="amdPower" || cmd=="intelPower") && await Task.Run(()=>optimizer.NeedsPlanFile(cmd)))
                        {
                            using(var picker=new OpenFileDialog{Title="选择要导入的电源计划",Filter="Windows 电源计划 (*.pow)|*.pow",CheckFileExists=true,Multiselect=false,RestoreDirectory=true})
                            {
                                if(picker.ShowDialog(this)!=DialogResult.OK)
                                {
                                    Post(new{kind="optimizationResult",message="已取消导入电源计划。",ok=true});
                                    break;
                                }
                                planPath=picker.FileName;
                            }
                        }
                        var result=await Task.Run(()=>optimizer.Run(cmd,planPath));
                        Post(new{kind="optimizationResult",message=result.Text,ok=result.Full});
                        break;
                }
                Post(new{kind="status",value=scheduler.Status()});
                try{Post(new{kind="system",value=system.Info()});}catch(UnauthorizedAccessException){}catch(System.Security.SecurityException){}
                if(notice!=null)Post(new{kind="notice",message=notice,ok=true});
            }
            catch(Exception error){Post(new{kind="notice",message=FailureMessage(error),ok=false});}
            finally
            {
                if(cmd=="refresh" || cmd=="startup" || cmd=="closeBehavior")
                    try{Post(new{kind="settings",value=settings.Info()});}catch(Exception error){Post(new{kind="notice",message=error.Message,ok=false});}
                Post(new{kind="optimizationState",value=optimizer.Info()});
                busy=false;
                Post(new{kind="busy",on=false});
                if(cmd=="refresh" && !startup.IsDisposed)startup.Complete();
            }
        }
    }
}
