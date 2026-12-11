# 蛇蝎调度工具箱

适用于 Windows 10/11 x64 的进程调度与系统设置工具。界面基于 WebView2，调度通过 Windows 的进程和线程接口完成。

## 功能

- S1 单首核、S2 主副核；可选择核心池、进程强绑、首核强绑与各项优先级。
- 目标预设为永劫无间 `NarakaBladepoint.exe`。AMD、Intel 通用预设首选物理核心 C4、C3，可手动调整。
- 按逻辑线程隔离；支持 Win32 前台优先级、计时器分辨率和保留调度设置。
- NVIDIA 全局驱动预设、鼠标队列 16 / 键盘队列 32、AMD 和 Intel 电源计划导入。

普通启动可读取进程和设置。部分操作需要通过窗口底部「以管理员重启」授权。键鼠队列在重启 Windows 后生效；显卡预设会单独报告驱动不提供的项目。

## 开源版与原 3.0 的区别

本仓库的 3.0 开源版保留电源计划导入功能。第一次点 AMD 或 Intel 电源计划时，会请你选择自己的 `.pow` 文件；之后可以点击同一按钮启用已导入的计划。仓库和开源版 EXE 均未内置原本附带的电源计划。

## 构建

在 Windows PowerShell 下运行：

```powershell
.\build.ps1
```

脚本使用 Windows 的 x64 .NET Framework C# 编译器，并从 NuGet 下载固定版本的 Microsoft WebView2 SDK，生成 `SnakeSchedulerToolbox.exe`。运行需要 Microsoft Edge WebView2 Runtime。

如已下载 SDK，可把 `Microsoft.Web.WebView2.Core.dll`、`Microsoft.Web.WebView2.WinForms.dll` 和 x64 `WebView2Loader.dll` 放在同一个目录，再执行 `.\build.ps1 -SdkRoot C:\path\to\sdk`。

## 许可

项目代码使用 [MIT 许可](LICENSE)。第三方组件见 [第三方许可](THIRD-PARTY-NOTICES.md)。
