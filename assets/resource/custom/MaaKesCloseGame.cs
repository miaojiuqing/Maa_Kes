using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using MaaFramework.Binding;
using MaaFramework.Binding.Custom;

namespace MaaKes.Custom;

// 关闭游戏（PC）：向游戏窗口发送 WM_CLOSE 优雅退出；可选同时关闭启动器。
// 启动器采用适配器注册表：当前支持 wegame / direct，后续其它启动器只需新增 ILauncherCloser 注册项。
public sealed class MaaKesCloseGame : IMaaCustomAction
{
    public string Name { get; set; } = "MaaKesCloseGame";

    private const uint WM_CLOSE = 0x0010;
    private const int GameCloseWaitSeconds = 30;
    private const int LauncherCloseWaitSeconds = 8;
    private const string GameClass = "GLFW30";
    private const string GameTitlePattern = "卡厄思梦境|卡厄思夢境|Chaos Zero Nightmare|カオゼロ";
    private const string WeGameClass = "CefTopWindow";
    private const string WeGameTitle = "WeGame";

    private static string LogPrefix = "[MaaKesCloseGame] ";

    public bool Run<T>(T context, in RunArgs args, in RunResults results) where T : IMaaContext
    {
        bool gameWindowClosed = false;
        try
        {
            bool closeLauncher = false;
            string launcher = "auto";
            if (!string.IsNullOrWhiteSpace(args.ActionParam))
            {
                using JsonDocument doc = JsonDocument.Parse(args.ActionParam);
                JsonElement jsonRoot = doc.RootElement;
                if (jsonRoot.TryGetProperty("closeLauncher", out JsonElement cl) && (cl.ValueKind == JsonValueKind.True || cl.ValueKind == JsonValueKind.False))
                    closeLauncher = cl.GetBoolean();
                if (jsonRoot.TryGetProperty("launcher", out JsonElement lp) && lp.ValueKind == JsonValueKind.String)
                    launcher = (lp.GetString() ?? "auto").Trim();
            }

            CloseLogWindow.Reset();
            Log("开始关闭游戏（closeLauncher=" + closeLauncher + "，launcher=" + launcher + "）");
            bool gameClosed = CloseGameGracefully(out gameWindowClosed);
            if (!gameClosed)
            {
                Log("关闭游戏失败：游戏窗口在 " + GameCloseWaitSeconds + " 秒内未退出");
                return false;
            }

            if (!closeLauncher)
                return true;

            string root = FindRootDir();
            LauncherState state = LauncherState.Read(root);
            string target = launcher;
            if (string.IsNullOrEmpty(target) || target.Equals("auto", StringComparison.OrdinalIgnoreCase))
                target = state.Launcher;

            if (string.IsNullOrEmpty(target))
            {
                Log("未找到启动记录，无法自动识别启动器，跳过关闭启动器");
                return true;
            }

            if (!Closers.TryGetValue(target, out ILauncherCloser closer))
            {
                Log("未注册的启动器类型：" + target + "，跳过关闭启动器（可在 MaaKesCloseGame.cs 的 Closers 中扩展）");
                return true;
            }

            closer.Close(state, Log);
            return true;
        }
        catch (Exception exception)
        {
            Log("关闭游戏异常：" + exception.Message);
            return false;
        }
        finally
        {
            CloseLogWindow.Finish();
            PauseLiveViewForTaskCompletion(gameWindowClosed);
        }
    }

    // 同时写入控制台与 MFAAvalonia 右下角日志栏（自定义动作运行在 MFA 进程内，可通过反射调用 MaaProcessor.AddLog）。
    private static void Log(string message)
    {
        Console.WriteLine(LogPrefix + message);
        CloseLogWindow.Append("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + message);
        try
        {
            MethodInfo addLog = FindAddLogMethod(out object processor);
            if (addLog != null && processor != null)
                addLog.Invoke(processor, new object[] { "关闭游戏：" + message, "", "Regular", true, true, false });
        }
        catch
        {
        }
    }

    private static object FindProcessorManager()
    {
        try
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.GetName().Name != "MFAAvalonia.Core")
                    continue;
                Type managerType = assembly.GetType("MFAAvalonia.Extensions.MaaFW.MaaProcessorManager");
                if (managerType == null)
                    continue;
                PropertyInfo instanceProperty = managerType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
                object manager = instanceProperty == null ? null : instanceProperty.GetValue(null, null);
                if (manager != null)
                    return manager;
            }
        }
        catch
        {
        }
        return null;
    }

    // MaaProcessorManager.Current 只是当前选中的配置页，不一定是正在执行任务的配置。
    // 优先取 IsTaskRunActive == true 的处理器，界面当前任务的日志栏才能看到这些日志。
    private static object FindActiveProcessor(object manager, object fallback)
    {
        try
        {
            PropertyInfo instancesProperty = manager.GetType().GetProperty("Instances", BindingFlags.Public | BindingFlags.Instance);
            if (instancesProperty != null && instancesProperty.GetValue(manager, null) is System.Collections.IEnumerable instances)
            {
                object firstActive = null;
                foreach (object candidate in instances)
                {
                    if (candidate == null)
                        continue;
                    PropertyInfo activeProperty = candidate.GetType().GetProperty("IsTaskRunActive", BindingFlags.Public | BindingFlags.Instance);
                    if (activeProperty == null || !(activeProperty.GetValue(candidate, null) is bool active) || !active)
                        continue;
                    if (ReferenceEquals(candidate, fallback))
                        return candidate;
                    if (firstActive == null)
                        firstActive = candidate;
                }
                if (firstActive != null)
                    return firstActive;
            }
        }
        catch
        {
        }
        return fallback;
    }

    private static MethodInfo FindAddLogMethod(out object processor)
    {
        processor = null;
        try
        {
            object manager = FindProcessorManager();
            if (manager == null)
                return null;

            PropertyInfo currentProperty = manager.GetType().GetProperty("Current", BindingFlags.Public | BindingFlags.Instance);
            object current = currentProperty == null ? null : currentProperty.GetValue(manager, null);
            if (current == null)
                return null;
            processor = FindActiveProcessor(manager, current);

            foreach (MethodInfo method in processor.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (method.Name != "AddLog")
                    continue;
                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length == 6
                    && parameters[0].ParameterType == typeof(string)
                    && parameters[1].ParameterType == typeof(string)
                    && parameters[2].ParameterType == typeof(string)
                    && parameters[3].ParameterType == typeof(bool)
                    && parameters[4].ParameterType == typeof(bool)
                    && parameters[5].ParameterType == typeof(bool))
                    return method;
            }
        }
        catch
        {
        }
        processor = null;
        return null;
    }

    // 通过界面当前配置页（Instances.InstanceTabBarViewModel.ActiveTab）判断 ViewModel 是否还在前台。
    // MaaProcessorManager.Current 与正在跑任务的配置可能不同，不能拿它决定是否恢复 LiveView。
    // 返回 null 表示取不到活动标签（旧版 MFA），由调用方退回用 Current 判断。
    private static bool? IsViewModelOnActiveTab(object viewModel)
    {
        try
        {
            object manager = FindProcessorManager();
            if (manager == null)
                return null;
            Type instancesType = manager.GetType().Assembly.GetType("MFAAvalonia.Helper.Instances");
            if (instancesType == null)
                return null;
            PropertyInfo tabBarProperty = instancesType.GetProperty("InstanceTabBarViewModel", BindingFlags.Public | BindingFlags.Static);
            object tabBar = tabBarProperty == null ? null : tabBarProperty.GetValue(null, null);
            if (tabBar == null)
                return null;
            object activeTab = tabBar.GetType().GetProperty("ActiveTab", BindingFlags.Public | BindingFlags.Instance)?.GetValue(tabBar, null);
            if (activeTab == null)
                return false;
            object activeViewModel = activeTab.GetType().GetProperty("TaskQueueViewModel", BindingFlags.Public | BindingFlags.Instance)?.GetValue(activeTab, null);
            if (activeViewModel == null)
                return null;
            return ReferenceEquals(activeViewModel, viewModel);
        }
        catch
        {
            return null;
        }
    }

    // MFAAvalonia 在任务正常结束、断开连接后，LiveView 的定时器还会补记一条“截图超时，已断开连接”
    // （所有任务都有，不是关闭动作失败）。不改 MFA 程序的前提下，在关闭动作即将返回时让实时画面停下：
    // - v2.17.1 之前用 ViewModel.PauseLiveView/ResumeLiveView；
    // - v2.17.1 起旧方法已删除，LiveView 的轮询条件是 ViewModel.IsConnected。此时调用公开的
    //   SetConnected(false) 即可让轮询进入空闲。不能停掉新的 LiveViewScheduler：连接恢复时
    //   MFA 只会把 IsConnected 置回 true，并不会重新启用被停掉的定时器。原定时器保留，下次
    //   SetConnected(true) 后实时画面自动恢复。
    private static void PauseLiveViewForTaskCompletion(bool gameWindowClosed)
    {
        try
        {
            object manager = FindProcessorManager();
            if (manager == null)
                return;
            PropertyInfo currentProperty = manager.GetType().GetProperty("Current", BindingFlags.Public | BindingFlags.Instance);
            object current = currentProperty == null ? null : currentProperty.GetValue(manager, null);
            object processor = FindActiveProcessor(manager, current);
            if (processor == null)
                return;
            PropertyInfo viewModelProperty = processor.GetType().GetProperty("ViewModel", BindingFlags.Public | BindingFlags.Instance);
            object viewModel = viewModelProperty == null ? null : viewModelProperty.GetValue(processor, null);
            if (viewModel == null)
                return;
            MethodInfo pause = viewModel.GetType().GetMethod("PauseLiveView", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            MethodInfo resume = viewModel.GetType().GetMethod("ResumeLiveView", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (pause != null && resume != null)
            {
                pause.Invoke(viewModel, null);

                var resumer = new Thread(() =>
                {
                    try
                    {
                        PropertyInfo activeProperty = processor.GetType().GetProperty("IsTaskRunActive", BindingFlags.Public | BindingFlags.Instance);
                        Stopwatch clock = Stopwatch.StartNew();
                        // 正常情况任务结束后一两秒内 IsTaskRunActive 变 false；上限 15 秒是
                        // 防止「关闭游戏」不是队列最后一个任务时长时间没有实时画面。
                        while (clock.ElapsedMilliseconds < 15000)
                        {
                            Thread.Sleep(100);
                            if (activeProperty == null || !(activeProperty.GetValue(processor, null) is bool active) || !active)
                                break;
                        }
                        Thread.Sleep(400); // 等 MFA 的 Stop/断连日志走完再恢复实时画面
                        bool? onActiveTab = IsViewModelOnActiveTab(viewModel);
                        if (onActiveTab == false)
                            return; // 用户已切到其它配置页，不能把旧配置的 LiveView 再启动
                        if (onActiveTab == null)
                        {
                            // 旧版 MFA 没有 Instances.InstanceTabBarViewModel 时才退回 Current 判断。
                            object latestManager = FindProcessorManager();
                            PropertyInfo latestCurrentProperty = latestManager == null ? null : latestManager.GetType().GetProperty("Current", BindingFlags.Public | BindingFlags.Instance);
                            object latestCurrent = latestCurrentProperty == null ? null : latestCurrentProperty.GetValue(latestManager, null);
                            if (!ReferenceEquals(latestCurrent, processor))
                                return;
                        }
                        // 清掉停止任务期间可能累积的「截图失败待记录」标记，避免恢复后补报旧错误。
                        try
                        {
                            MethodInfo reset = processor.GetType().GetMethod("ResetScreencapFailureLogFlags", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                            reset?.Invoke(processor, null);
                        }
                        catch
                        {
                        }
                        resume.Invoke(viewModel, null);
                    }
                    catch
                    {
                    }
                });
                resumer.IsBackground = true;
                resumer.Name = "MaaKesLiveViewResume";
                resumer.Start();
                return;
            }

            // 新版 MFA：只有本次确实关闭了游戏窗口（控制器即将失效）才标记未连接；
            // 没找到游戏窗口的跳过路径不能把仍正常的实时画面停掉。
            if (!gameWindowClosed)
                return;
            Type viewModelType = viewModel.GetType();
            if (viewModelType.GetField("_liveViewScheduler", BindingFlags.Instance | BindingFlags.NonPublic) == null)
                return;
            MethodInfo setConnected = viewModelType.GetMethod("SetConnected", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(bool) }, null);
            if (setConnected == null)
                return;
            setConnected.Invoke(viewModel, new object[] { false });
        }
        catch
        {
        }
    }

    private static bool CloseGameGracefully(out bool windowClosed)
    {
        windowClosed = false;
        List<IntPtr> windows = FindGameWindows();
        if (windows.Count == 0)
        {
            Log("未检测到游戏窗口，跳过关闭");
            return true;
        }

        CloseLogWindow.Show();
        Log("确认检测到游戏窗口 " + windows.Count + " 个，发送 WM_CLOSE 优雅关闭");
        foreach (IntPtr hWnd in windows)
            Native.PostMessage(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        Log("已发送 WM_CLOSE，等待游戏退出（最多 " + GameCloseWaitSeconds + " 秒）");

        for (int i = 0; i < GameCloseWaitSeconds * 2; i++)
        {
            Thread.Sleep(500);
            if (FindGameWindows().Count == 0)
            {
                Log("确认游戏窗口已关闭");
                windowClosed = true;
                return true;
            }
            if ((i + 1) % 10 == 0)
                Log("等待游戏窗口退出…（已等待 " + ((i + 1) / 2) + " 秒）");
        }
        return false;
    }

    private static List<IntPtr> FindGameWindows()
    {
        var result = new List<IntPtr>();
        Regex titleRegex = new Regex(GameTitlePattern, RegexOptions.IgnoreCase);
        Native.EnumWindows((hWnd, lParam) =>
        {
            string className = Native.GetClassName(hWnd);
            string title = Native.GetWindowText(hWnd);
            if (className == GameClass || titleRegex.IsMatch(title))
                result.Add(hWnd);
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static string FindRootDir()
    {
        string overrideDir = Environment.GetEnvironmentVariable("MAAKES_ROOT");
        if (!string.IsNullOrEmpty(overrideDir) && File.Exists(Path.Combine(overrideDir, "interface.json")))
            return overrideDir;

        var starts = new List<string> { AppContext.BaseDirectory, Environment.CurrentDirectory };
        foreach (string start in starts)
        {
            string dir = start;
            for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
            {
                if (File.Exists(Path.Combine(dir, "interface.json")))
                    return dir;
                DirectoryInfo parent = Directory.GetParent(dir);
                if (parent == null)
                    break;
                dir = parent.FullName;
            }
        }
        return AppContext.BaseDirectory;
    }

    private static readonly Dictionary<string, ILauncherCloser> Closers = new Dictionary<string, ILauncherCloser>(StringComparer.OrdinalIgnoreCase)
    {
        { "wegame", new WeGameCloser() },
        { "direct", new DirectCloser() }
    };

    private interface ILauncherCloser
    {
        string Id { get; }
        void Close(LauncherState state, Action<string> log);
    }

    private sealed class DirectCloser : ILauncherCloser
    {
        public string Id => "direct";
        public void Close(LauncherState state, Action<string> log)
        {
            log("启动方式为直接启动游戏，没有需要关闭的启动器");
        }
    }

    private sealed class WeGameCloser : ILauncherCloser
    {
        public string Id => "wegame";

        public void Close(LauncherState state, Action<string> log)
        {
            // 只按进程判断是否还在运行：WeGame 启动游戏后常常缩到托盘，可见窗口消失但进程仍然存活。
            string processName = "wegame";
            if (!string.IsNullOrEmpty(state.LauncherPath))
            {
                string name = Path.GetFileNameWithoutExtension(state.LauncherPath);
                if (!string.IsNullOrEmpty(name))
                    processName = name;
            }
            string[] processNames = new[] { processName, "wegame_env" };

            List<IntPtr> windows = FindWeGameWindows();
            var windowPids = new HashSet<int>();
            foreach (IntPtr hWnd in windows)
            {
                Native.GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid != 0)
                    windowPids.Add((int)pid);
            }

            var processPids = FindProcessIds(processNames);
            foreach (int pid in windowPids)
                processPids.Add(pid);
            if (windows.Count == 0 && processPids.Count == 0)
            {
                log("未检测到 WeGame 进程，跳过关闭启动器");
                return;
            }

            CloseLogWindow.Show();
            log("确认 WeGame 进程仍在运行（进程数 " + processPids.Count + "），开始关闭启动器");
            foreach (IntPtr hWnd in windows)
            {
                log("向 WeGame 窗口发送 WM_CLOSE：" + hWnd);
                Native.PostMessage(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }

            if (windows.Count > 0)
                log("已向 " + windows.Count + " 个 WeGame 窗口发送 WM_CLOSE，等待退出（最多 " + LauncherCloseWaitSeconds + " 秒）");
            else
                log("未找到 WeGame 窗口（可能已最小化到托盘），等待进程退出（最多 " + LauncherCloseWaitSeconds + " 秒）");

            for (int i = 0; i < LauncherCloseWaitSeconds * 2; i++)
            {
                Thread.Sleep(500);
                if (FindWeGameWindows().Count == 0 && FindProcessIds(processNames).Count == 0)
                {
                    log("确认 WeGame 已关闭");
                    return;
                }
                if ((i + 1) % 10 == 0)
                    log("等待 WeGame 退出…（已等待 " + ((i + 1) / 2) + " 秒）");
            }

            // WeGame 关闭按钮通常会最小化到托盘而不是退出，因此这里补一次结束进程（仅启动器，不影响已关闭的游戏）。
            log("WeGame 未退出（可能最小化到了托盘），结束启动器进程：" + processName);
            foreach (int pid in processPids)
                KillProcess(pid, log);
            foreach (int pid in FindProcessIds(processNames))
                KillProcess(pid, log);

            // Process.Kill 返回时进程可能还留在系统进程表里，稍等它真正消失再下结论。
            Stopwatch exitWait = Stopwatch.StartNew();
            while (FindProcessIds(processNames).Count > 0 && exitWait.ElapsedMilliseconds < 5000)
                Thread.Sleep(100);

            if (FindProcessIds(processNames).Count == 0)
                log("确认 WeGame 已结束");
            else
                log("仍有 WeGame 进程未结束，请手动关闭或以管理员身份运行工具");
        }

        private static HashSet<int> FindProcessIds(string[] names)
        {
            var pids = new HashSet<int>();
            foreach (string name in names)
            {
                try
                {
                    foreach (Process process in Process.GetProcessesByName(name))
                    {
                        pids.Add(process.Id);
                        process.Dispose();
                    }
                }
                catch
                {
                }
            }
            return pids;
        }

        private static void KillProcess(int pid, Action<string> log)
        {
            try
            {
                using Process process = Process.GetProcessById(pid);
                string processName = process.ProcessName;
                if (process.HasExited)
                    return;
                process.Kill(true);
                log("已结束进程：" + processName + "(" + pid + ")");
            }
            catch (ArgumentException)
            {
                // 进程可能已被父进程的 Kill(true) 连带结束，或刚好在检查之前退出，不算失败。
            }
            catch (InvalidOperationException)
            {
                // 进程在检查或 Kill 之前已经退出。
            }
            catch (Exception exception)
            {
                log("结束进程 " + pid + " 失败：" + exception.Message);
            }
        }

        private static List<IntPtr> FindWeGameWindows()
        {
            var result = new List<IntPtr>();
            Native.EnumWindows((hWnd, lParam) =>
            {
                if (Native.GetClassName(hWnd) == WeGameClass && Native.GetWindowText(hWnd) == WeGameTitle)
                    result.Add(hWnd);
                return true;
            }, IntPtr.Zero);
            return result;
        }
    }

    private sealed class LauncherState
    {
        public string Launcher { get; set; } = "";
        public string LauncherPath { get; set; } = "";
        public string GamePath { get; set; } = "";
        public string UpdatedAt { get; set; } = "";

        public static LauncherState Read(string root)
        {
            try
            {
                string path = Path.Combine(root, "config", "maa_kes_launcher.json");
                if (!File.Exists(path))
                    return new LauncherState();
                return JsonSerializer.Deserialize<LauncherState>(File.ReadAllText(path, Encoding.UTF8)) ?? new LauncherState();
            }
            catch
            {
                return new LauncherState();
            }
        }
    }

    private static class Native
    {
        internal delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        internal static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern int GetClassName(IntPtr hWnd, StringBuilder builder, int maxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern int GetWindowText(IntPtr hWnd, StringBuilder builder, int maxCount);

        [DllImport("user32.dll")]
        internal static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        internal static extern bool GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        internal static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        internal static string GetClassName(IntPtr hWnd)
        {
            var builder = new StringBuilder(256);
            GetClassName(hWnd, builder, builder.Capacity);
            return builder.ToString();
        }

        internal static string GetWindowText(IntPtr hWnd)
        {
            var builder = new StringBuilder(512);
            GetWindowText(hWnd, builder, builder.Capacity);
            return builder.ToString();
        }
    }
}

// 关闭游戏/关闭启动器时自带的置顶实时日志浮窗（与启动器浮窗同款；必须与动作类放在同一文件，MFA 逐文件编译自定义类）
/// <summary>
/// 关闭游戏/启动器时的置顶半透明日志浮窗（与启动器浮窗同款，Win32 原生控件实现，不引入额外依赖）。
/// 点击穿透、不抢焦点，日志按到达顺序实时显示；动作结束后停留几秒再自动关闭。
/// </summary>
internal static class CloseLogWindow
{
    private sealed class Native
    {
        internal const uint WM_DESTROY = 0x0002;
        internal const uint WM_TIMER = 0x0113;
        internal const uint WM_CTLCOLORSTATIC = 0x0138;
        internal const uint WM_SETFONT = 0x0030;
        internal const uint WM_GETTEXTLENGTH = 0x000E;
        internal const uint EM_SETSEL = 0x00B1;
        internal const uint EM_REPLACESEL = 0x00C2;
        internal const uint EM_SCROLLCARET = 0x00B7;
        internal const uint WS_POPUP = 0x80000000;
        internal const uint WS_BORDER = 0x00800000;
        internal const uint WS_CHILD = 0x40000000;
        internal const uint WS_VISIBLE = 0x10000000;
        internal const uint WS_VSCROLL = 0x00200000;
        internal const uint WS_EX_TOPMOST = 0x00000008;
        internal const uint WS_EX_TRANSPARENT = 0x00000020;
        internal const uint WS_EX_TOOLWINDOW = 0x00000080;
        internal const uint WS_EX_LAYERED = 0x00080000;
        internal const uint WS_EX_NOACTIVATE = 0x08000000;
        internal const uint ES_MULTILINE = 0x0004;
        internal const uint ES_AUTOVSCROLL = 0x0040;
        internal const uint ES_READONLY = 0x0800;
        internal const uint LWA_ALPHA = 0x00000002;
        internal const int SW_SHOWNOACTIVATE = 4;
        internal const int SM_CXSCREEN = 0;
        internal const int TRANSPARENT = 1;

        [StructLayout(LayoutKind.Sequential)]
        internal struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MSG
        {
            public IntPtr Hwnd;
            public uint Message;
            public IntPtr WParam;
            public IntPtr LParam;
            public uint Time;
            public POINT Pt;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct WNDCLASSEX
        {
            public uint CbSize;
            public uint Style;
            public IntPtr LpfnWndProc;
            public int CbClsExtra;
            public int CbWndExtra;
            public IntPtr HInstance;
            public IntPtr HIcon;
            public IntPtr HCursor;
            public IntPtr HbrBackground;
            public IntPtr LpszMenuName;
            public string LpszClassName;
            public IntPtr HIconSm;
        }

        internal delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern ushort RegisterClassExW(ref WNDCLASSEX lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName,
            uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu,
            IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        internal static extern bool UpdateWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        internal static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        internal static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern bool GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        internal static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr DispatchMessageW(ref MSG lpMsg);

        [DllImport("user32.dll")]
        internal static extern void PostQuitMessage(int nExitCode);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
        internal static extern IntPtr SendMessageText(IntPtr hWnd, uint msg, IntPtr wParam, string lParam);

        [DllImport("user32.dll")]
        internal static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

        [DllImport("user32.dll")]
        internal static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        internal static extern uint GetDpiForSystem();

        [DllImport("gdi32.dll")]
        internal static extern int SetTextColor(IntPtr hdc, int color);

        [DllImport("gdi32.dll")]
        internal static extern int SetBkColor(IntPtr hdc, int color);

        [DllImport("gdi32.dll")]
        internal static extern int SetBkMode(IntPtr hdc, int mode);

        [DllImport("gdi32.dll")]
        internal static extern IntPtr CreateSolidBrush(int color);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr CreateFontW(int nHeight, int nWidth, int nEscapement, int nOrientation,
            int fnWeight, uint fdwItalic, uint fdwUnderline, uint fdwStrikeOut, uint fdwCharSet,
            uint fdwOutputPrecision, uint fdwClipPrecision, uint fdwQuality, uint fdwPitchAndFamily,
            string lpszFace);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr GetModuleHandleW(string lpModuleName);
    }

    private static readonly object Sync = new object();
    private static readonly List<string> PendingLines = new List<string>();
    private static Thread _thread;
    private static volatile bool _closeRequested;
    private static long _closeRequestedAt;
    private static IntPtr _edit;
    private static IntPtr _brush;
    private static Native.WndProcDelegate _wndProcDelegate;

    private const string ClassName = "MaaKesCloseGameLogWindow";
    private const string WindowTitle = "Maa_KES 关闭游戏日志";
    private const int WindowWidth = 640;
    private const int WindowHeight = 380;
    private const int BackgroundColor = 0x00221E1C; // COLORREF: R=28 G=30 B=34
    private const int TextColor = 0x00E8E8E8;
    private const int LingerMs = 3000;

    // 每次动作开始时调用：清空上一条任务遗留的日志。
    internal static void Reset()
    {
        lock (Sync)
        {
            PendingLines.Clear();
            _closeRequested = false;
            _closeRequestedAt = 0;
        }
    }

    internal static void Append(string line)
    {
        lock (Sync)
            PendingLines.Add(line);
    }

    // 只在确实要关闭游戏或启动器时调用，避免无操作时也弹出窗口。
    internal static void Show()
    {
        lock (Sync)
        {
            if (_thread != null && _thread.IsAlive)
                return;
            _thread = new Thread(RunWindowThread)
            {
                IsBackground = true,
                Name = "MaaKesCloseLogWindow"
            };
            _thread.Start();
        }
    }

    // 动作结束后让日志窗口停留几秒供查看，然后自动关闭。
    internal static void Finish()
    {
        Thread thread;
        lock (Sync)
            thread = _thread;
        if (thread == null)
        {
            lock (Sync)
                PendingLines.Clear();
            return;
        }

        // 停留期间窗口线程继续处理消息；计时满 LingerMs 后由 WM_TIMER 关闭窗口。
        _closeRequestedAt = Environment.TickCount64;
        _closeRequested = true;
        thread.Join(LingerMs + 2000);
    }

    private static void RunWindowThread()
    {
        try
        {
            IntPtr hInstance = Native.GetModuleHandleW(null);
            _brush = Native.CreateSolidBrush(BackgroundColor);
            int dpi = (int)Native.GetDpiForSystem();
            if (dpi < 96)
                dpi = 96;
            int Scale(int value) => value * dpi / 96;
            IntPtr font = Native.CreateFontW(-Scale(15), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Microsoft YaHei UI");
            _wndProcDelegate = WndProc;

            Native.WNDCLASSEX wc = new Native.WNDCLASSEX
            {
                CbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEX>(),
                LpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                HInstance = hInstance,
                HbrBackground = _brush,
                LpszClassName = ClassName
            };
            Native.RegisterClassExW(ref wc);

            int width = Scale(WindowWidth);
            int height = Scale(WindowHeight);
            int x = Math.Max(0, Native.GetSystemMetrics(Native.SM_CXSCREEN) - width - Scale(24));
            IntPtr hwnd = Native.CreateWindowExW(
                Native.WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW | Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_NOACTIVATE,
                ClassName, WindowTitle, Native.WS_POPUP | Native.WS_BORDER,
                x, Scale(24), width, height, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
                return;

            Native.SetLayeredWindowAttributes(hwnd, 0, 235, Native.LWA_ALPHA);

            IntPtr header = Native.CreateWindowExW(0, "STATIC", WindowTitle, Native.WS_CHILD | Native.WS_VISIBLE,
                Scale(12), Scale(6), width - Scale(24), Scale(22), hwnd, (IntPtr)100, hInstance, IntPtr.Zero);
            _edit = Native.CreateWindowExW(0, "EDIT", "",
                Native.WS_CHILD | Native.WS_VISIBLE | Native.WS_VSCROLL | Native.ES_MULTILINE | Native.ES_READONLY | Native.ES_AUTOVSCROLL,
                Scale(10), Scale(30), width - Scale(20), height - Scale(40), hwnd, (IntPtr)101, hInstance, IntPtr.Zero);

            if (header != IntPtr.Zero)
                Native.SendMessageW(header, Native.WM_SETFONT, font, (IntPtr)1);
            if (_edit != IntPtr.Zero)
                Native.SendMessageW(_edit, Native.WM_SETFONT, font, (IntPtr)1);

            Native.SetTimer(hwnd, (UIntPtr)1, 100, IntPtr.Zero);
            Native.ShowWindow(hwnd, Native.SW_SHOWNOACTIVATE);
            Native.UpdateWindow(hwnd);

            while (Native.GetMessageW(out Native.MSG msg, IntPtr.Zero, 0, 0))
            {
                Native.TranslateMessage(ref msg);
                Native.DispatchMessageW(ref msg);
            }
        }
        catch
        {
        }
        finally
        {
            _edit = IntPtr.Zero;
            lock (Sync)
            {
                if (ReferenceEquals(_thread, Thread.CurrentThread))
                    _thread = null;
            }
        }
    }

    private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Native.WM_TIMER:
                if (_closeRequested && Environment.TickCount64 - _closeRequestedAt >= LingerMs)
                {
                    Native.DestroyWindow(hWnd);
                    return IntPtr.Zero;
                }
                Drain();
                return IntPtr.Zero;
            case Native.WM_CTLCOLORSTATIC:
                Native.SetTextColor(wParam, TextColor);
                Native.SetBkColor(wParam, BackgroundColor);
                Native.SetBkMode(wParam, Native.TRANSPARENT);
                return _brush;
            case Native.WM_DESTROY:
                Native.PostQuitMessage(0);
                return IntPtr.Zero;
            default:
                return Native.DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    private static void Drain()
    {
        if (_edit == IntPtr.Zero)
            return;

        string[] pending;
        lock (Sync)
        {
            if (PendingLines.Count == 0)
                return;
            pending = PendingLines.ToArray();
            PendingLines.Clear();
        }

        StringBuilder builder = new StringBuilder();
        foreach (string line in pending)
            builder.Append(line).Append("\r\n");

        int length = (int)Native.SendMessageW(_edit, Native.WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero);
        Native.SendMessageW(_edit, Native.EM_SETSEL, (IntPtr)length, (IntPtr)length);
        Native.SendMessageText(_edit, Native.EM_REPLACESEL, IntPtr.Zero, builder.ToString());
        Native.SendMessageW(_edit, Native.EM_SCROLLCARET, IntPtr.Zero, IntPtr.Zero);
    }
}
