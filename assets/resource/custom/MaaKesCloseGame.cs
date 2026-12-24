using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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

            Log("开始关闭游戏（closeLauncher=" + closeLauncher + "，launcher=" + launcher + "）");
            bool gameClosed = CloseGameGracefully();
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
    }

    private static void Log(string message)
    {
        Console.WriteLine(LogPrefix + message);
    }

    private static bool CloseGameGracefully()
    {
        List<IntPtr> windows = FindGameWindows();
        if (windows.Count == 0)
        {
            Log("未检测到游戏窗口，跳过关闭");
            return true;
        }

        Log("检测到游戏窗口 " + windows.Count + " 个，发送 WM_CLOSE 优雅关闭");
        foreach (IntPtr hWnd in windows)
            Native.PostMessage(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);

        for (int i = 0; i < GameCloseWaitSeconds * 2; i++)
        {
            Thread.Sleep(500);
            if (FindGameWindows().Count == 0)
            {
                Log("游戏窗口已关闭");
                return true;
            }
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
            List<IntPtr> windows = FindWeGameWindows();
            var pids = new HashSet<int>();
            foreach (IntPtr hWnd in windows)
            {
                Native.GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid != 0)
                    pids.Add((int)pid);
                log("向 WeGame 窗口发送 WM_CLOSE：" + hWnd);
                Native.PostMessage(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }

            for (int i = 0; i < LauncherCloseWaitSeconds * 2; i++)
            {
                Thread.Sleep(500);
                if (FindWeGameWindows().Count == 0 && !IsAnyProcessAlive(pids))
                {
                    log("WeGame 已关闭");
                    return;
                }
            }

            // WeGame 关闭按钮通常会最小化到托盘而不是退出，因此这里补一次结束进程（仅启动器，不影响已关闭的游戏）。
            string processName = "wegame";
            if (!string.IsNullOrEmpty(state.LauncherPath))
            {
                string name = Path.GetFileNameWithoutExtension(state.LauncherPath);
                if (!string.IsNullOrEmpty(name))
                    processName = name;
            }
            log("WeGame 未退出（可能最小化到了托盘），结束启动器进程：" + processName);
            foreach (int pid in pids)
                KillProcess(pid, log);
            foreach (string name in new[] { processName, "wegame_env" })
            {
                foreach (Process process in Process.GetProcessesByName(name))
                    KillProcess(process.Id, log);
            }
        }

        private static bool IsAnyProcessAlive(HashSet<int> pids)
        {
            foreach (int pid in pids)
            {
                try
                {
                    Process process = Process.GetProcessById(pid);
                    if (!process.HasExited)
                        return true;
                }
                catch
                {
                }
            }
            return false;
        }

        private static void KillProcess(int pid, Action<string> log)
        {
            try
            {
                using Process process = Process.GetProcessById(pid);
                if (process.HasExited)
                    return;
                process.Kill(true);
                log("已结束进程：" + process.ProcessName + "(" + pid + ")");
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
                if (Native.GetClassName(hWnd) == WeGameClass && Native.GetWindowText(hWnd) == WeGameTitle && Native.IsWindowVisible(hWnd))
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
