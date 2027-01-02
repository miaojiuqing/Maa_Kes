using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MaaFramework.Binding;
using MaaFramework.Binding.Buffers;

namespace MaaKes.Launcher;

internal static class Program
{
    internal const string GameClassRegex = "GLFW30";
    internal const string GameTitleRegex = "卡厄思梦境|卡厄思夢境|Chaos Zero Nightmare|カオゼロ";
    internal const string WeGameClass = "CefTopWindow";
    internal const string WeGameTitle = "WeGame";
    internal const string StateFileName = "maa_kes_launcher.json";

    internal static string RootDir = "";
    internal static string LogFile = "";
    private static readonly object LogLock = new();
    private static readonly StringBuilder PendingLog = new();

    internal static void Log(string message)
    {
        string line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + message;
        Console.WriteLine("[MaaKesLauncher] " + line);
        LogWindow.Append(line);
        lock (LogLock)
        {
            PendingLog.AppendLine(line);
            if (!string.IsNullOrEmpty(LogFile))
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
                    File.WriteAllText(LogFile, PendingLog.ToString(), new UTF8Encoding(false));
                }
                catch
                {
                }
            }
        }
    }

    internal static string FindRootDir()
    {
        string? overrideDir = Environment.GetEnvironmentVariable("MAAKES_ROOT");
        if (!string.IsNullOrEmpty(overrideDir) && File.Exists(Path.Combine(overrideDir, "interface.json")))
            return overrideDir;
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            if (File.Exists(Path.Combine(dir, "interface.json")))
                return dir;
            DirectoryInfo? parent = Directory.GetParent(dir);
            if (parent == null)
                break;
            dir = parent.FullName;
        }
        return AppContext.BaseDirectory;
    }

    internal static void InitLog()
    {
        LogFile = Path.Combine(RootDir, "logs", "MaaKesLauncher.log");
        PendingLog.Clear();
    }

    private static int Main(string[] args)
    {
        try
        {
            LauncherOptions options = LauncherOptions.Parse(args);
            RootDir = FindRootDir();
            InitLog();
            Log("启动器启动，工作目录=" + Directory.GetCurrentDirectory() + "，根目录=" + RootDir);
            Log("启动方式=" + options.Mode + "，启动器路径=" + options.LauncherPath + "，游戏路径=" + options.GamePath);
            if (!TaskSelectionGate.IsStartTaskRequested(out string triggerReason))
            {
                Log("未检测到「打开启动器并启动游戏」的任务启动请求（" + triggerReason + "），跳过启动（本程序只在执行该任务时启动游戏）");
                return 0;
            }
            Log(triggerReason);
            Native.SetProcessDPIAware();
            LogWindow.Start();
            string nativeRid = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "win-arm64",
                _ => "win-x64"
            };
            NativeBindingContext.AppendNativeLibrarySearchPaths(new[]
            {
                Path.Combine(RootDir, "libs"),
                Path.Combine(RootDir, "runtimes", nativeRid, "native")
            });

            if (WindowUtil.TryFindGameWindow(out WindowInfo existing))
            {
                Log("确认游戏窗口已在运行：" + existing.Title + "（句柄=" + existing.Hwnd + "），无需启动游戏");
                return 0;
            }

            switch (options.Mode)
            {
                case "不自动启动":
                case "":
                    Log("启动方式为不自动启动，跳过");
                    return 0;
                case "通过WeGame启动":
                    return new WeGameAdapter().Launch(options);
                case "直接启动游戏":
                    return new DirectGameAdapter().Launch(options);
                case "通过其它启动器":
                    Log("通过其它启动器：当前版本仅预留接口，暂未实现，跳过启动");
                    return 0;
                default:
                    Log("未知启动方式：" + options.Mode + "，跳过启动");
                    return 0;
            }
        }
        catch (Exception exception)
        {
            Log("启动器异常：" + exception);
            return 1;
        }
    }
}

internal static class TaskSelectionGate
{
    internal const string TaskName = "打开启动器并启动游戏";

    /// <summary>
    /// 判断本次启动是否应当执行。
    /// PI 协议约定：宿主在开始执行任务时调用 pretask。因此除 MFAAvalonia 外默认信任调用，
    /// 不按下游客户端名字建立白名单。
    /// 只有 MFAAvalonia 会把 pretask 也用于启动软件/刷新设备时的连接检测，所以仅对它保留
    /// 基于任务队列日志的门控：最近一次「准备执行任务队列」落在本进程启动窗口内、
    /// 队列合并的任务里有「打开启动器并启动游戏」，且该队列之后只执行过一次
    /// LaunchGamePC 的 pretask。
    /// </summary>
    public static bool IsStartTaskRequested(out string reason)
    {
        reason = "";
        string clientName = Environment.GetEnvironmentVariable("PI_CLIENT_NAME") ?? "";
        string interfaceVersion = Environment.GetEnvironmentVariable("PI_INTERFACE_VERSION") ?? "";
        DateTime processStart;
        try
        {
            processStart = Process.GetCurrentProcess().StartTime;
        }
        catch
        {
            processStart = DateTime.Now;
        }

        bool isMfa = string.Equals(clientName, "MFAAvalonia", StringComparison.OrdinalIgnoreCase);
        if (!isMfa && clientName.Length == 0)
        {
            // 旧版 MFAAvalonia 不提供 PI_CLIENT_NAME。若最新 MFA 日志里这次的 pretask
            // 记录刚刚写入，仍按 MFAAvalonia 处理并走日志门控。
            isMfa = HasRecentMfaPretask(processStart);
        }
        if (!isMfa)
        {
            reason = "检测到 PI 宿主调用 pretask（PI_CLIENT_NAME=" +
                (clientName.Length > 0 ? clientName : "未提供") +
                (interfaceVersion.Length > 0 ? "，PI_INTERFACE_VERSION=" + interfaceVersion : "") +
                "），按任务启动请求执行启动流程";
            return true;
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            string? logFile = FindLatestLogFile();
            if (logFile == null)
            {
                reason = "未找到 MFA 日志文件";
                return false;
            }
            List<string> lines = ReadTailLines(logFile, 50000);
            int queueIndex = -1;
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                if (lines[i].Contains("准备执行任务队列", StringComparison.Ordinal))
                {
                    queueIndex = i;
                    break;
                }
            }
            if (queueIndex < 0)
            {
                if (attempt < 2)
                {
                    Thread.Sleep(400);
                    continue;
                }
                reason = "MFA 日志中没有任务队列启动记录（可能是打开软件或刷新设备自动触发的连接）";
                return false;
            }
            if (!TryParseTimestamp(lines[queueIndex], out DateTime queuedAt))
            {
                reason = "无法解析最近一次任务队列的日志时间";
                return false;
            }
            if (queuedAt < processStart.AddSeconds(-60) || queuedAt > processStart.AddSeconds(5))
            {
                reason = "最近一次任务队列启动在 " + queuedAt.ToString("HH:mm:ss") + "，不在本次启动窗口内";
                return false;
            }
            bool includesLauncherTask = false;
            int pretaskCount = 0;
            for (int i = queueIndex + 1; i < lines.Count; i++)
            {
                string line = lines[i];
                if (line.Contains("任务管线合并", StringComparison.Ordinal) &&
                    line.Contains(TaskName, StringComparison.Ordinal))
                    includesLauncherTask = true;
                if (line.Contains("执行 pretask：LaunchGamePC", StringComparison.Ordinal))
                    pretaskCount++;
            }
            if (!includesLauncherTask)
            {
                reason = "最近一次任务队列中没有勾选「" + TaskName + "」";
                return false;
            }
            if (pretaskCount != 1)
            {
                reason = "最近一次任务队列之后执行了 " + pretaskCount + " 次启动前预任务（可能混入了刷新设备等自动触发的连接）";
                return false;
            }
            reason = "检测到任务队列正在执行且包含「" + TaskName + "」，开始执行启动流程";
            return true;
        }
        return false;
    }

    private static bool HasRecentMfaPretask(DateTime processStart)
    {
        string? logFile = FindLatestLogFile();
        if (logFile == null)
            return false;
        List<string> lines = ReadTailLines(logFile, 50000);
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            if (!lines[i].Contains("执行 pretask：LaunchGamePC", StringComparison.Ordinal))
                continue;
            return TryParseTimestamp(lines[i], out DateTime invokedAt) &&
                   invokedAt >= processStart.AddSeconds(-60) && invokedAt <= processStart.AddSeconds(5);
        }
        return false;
    }

    private static string? FindLatestLogFile()
    {
        string logsDir = Path.Combine(Program.RootDir, "logs");
        if (!Directory.Exists(logsDir))
            return null;
        try
        {
            return Directory.GetFiles(logsDir, "log-*.log")
                .OrderByDescending(file => File.GetLastWriteTime(file))
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static List<string> ReadTailLines(string file, int maxLines)
    {
        var lines = new List<string>();
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            var all = new List<string>();
            string? line;
            while ((line = reader.ReadLine()) != null)
                all.Add(line);
            int start = Math.Max(0, all.Count - maxLines);
            for (int i = start; i < all.Count; i++)
                lines.Add(all[i]);
        }
        catch
        {
        }
        return lines;
    }

    private static bool TryParseTimestamp(string line, out DateTime timestamp)
    {
        timestamp = default;
        if (line.Length < 25 || line[0] != '[')
            return false;
        int end = line.IndexOf(']');
        if (end <= 0)
            return false;
        string text = line.Substring(1, end - 1);
        return DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm:ss.fff",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out timestamp);
    }

    /// <summary>
    /// 读取 MFA 实例配置（config/instances/*.json）的 TaskItems，
    /// 判断「打开启动器并启动游戏」当前是否处于勾选状态（default_check）。
    /// MFA 的 pretask 在任务执行初始化时由 Client 拉起，必须由启动器自行判断是否该启动。
    /// </summary>
    public static bool IsTaskChecked()
    {
        string instancesDir = Path.Combine(Program.RootDir, "config", "instances");
        if (!Directory.Exists(instancesDir))
            return false;
        try
        {
            foreach (string file in Directory.GetFiles(instancesDir, "*.json"))
            {
                try
                {
                    using JsonDocument document = JsonDocument.Parse(File.ReadAllText(file));
                    if (!document.RootElement.TryGetProperty("TaskItems", out JsonElement items) ||
                        items.ValueKind != JsonValueKind.Array)
                        continue;
                    foreach (JsonElement item in items.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                            continue;
                        if (!item.TryGetProperty("name", out JsonElement nameElement) ||
                            nameElement.ValueKind != JsonValueKind.String ||
                            nameElement.GetString() != TaskName)
                            continue;
                        if (!item.TryGetProperty("default_check", out JsonElement check))
                            continue;
                        if (check.ValueKind == JsonValueKind.True)
                            return true;
                        if (check.ValueKind == JsonValueKind.String &&
                            string.Equals(check.GetString(), "true", StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
                catch
                {
                }
            }
        }
        catch (Exception exception)
        {
            Program.Log("读取任务勾选状态失败：" + exception.Message);
        }
        return false;
    }
}

internal sealed class LauncherOptions
{
    public string Mode { get; private set; } = "不自动启动";
    public string LauncherPath { get; private set; } = "";
    public string GamePath { get; private set; } = "";

    public static LauncherOptions Parse(string[] args)
    {
        var result = new LauncherOptions();
        try
        {
            for (int i = args.Length - 1; i >= 0; i--)
            {
                string arg = args[i].Trim();
                if (!arg.StartsWith("{") || !arg.EndsWith("}"))
                    continue;
                using JsonDocument document = JsonDocument.Parse(arg);
                JsonElement root = document.RootElement;
                if (root.TryGetProperty("PC启动方式", out JsonElement mode) && mode.ValueKind == JsonValueKind.String)
                    result.Mode = mode.GetString() ?? result.Mode;
                if (root.TryGetProperty("PC启动器路径", out JsonElement launcher) && launcher.ValueKind == JsonValueKind.Object &&
                    launcher.TryGetProperty("launcher_exe", out JsonElement launcherExe) && launcherExe.ValueKind == JsonValueKind.String)
                    result.LauncherPath = launcherExe.GetString()?.Trim() ?? "";
                if (root.TryGetProperty("PC游戏路径", out JsonElement game) && game.ValueKind == JsonValueKind.Object &&
                    game.TryGetProperty("game_exe", out JsonElement gameExe) && gameExe.ValueKind == JsonValueKind.String)
                    result.GamePath = gameExe.GetString()?.Trim() ?? "";
                break;
            }
        }
        catch (Exception exception)
        {
            Program.Log("解析选项 JSON 失败：" + exception.Message);
        }
        return result;
    }
}

internal interface ILauncherAdapter
{
    string Id { get; }
    int Launch(LauncherOptions options);
}

internal sealed class DirectGameAdapter : ILauncherAdapter
{
    public string Id => "direct";

    public int Launch(LauncherOptions options)
    {
        string exe = PathResolver.FindGameExe(options.GamePath);
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            Program.Log("直接启动游戏失败：未找到游戏 exe（" + options.GamePath + "）");
            return 1;
        }

        Program.Log("直接启动游戏：" + exe);
        Process.Start(new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? Program.RootDir,
            UseShellExecute = true
        });
        WeGameAdapter.WriteState("direct", "", exe);

        if (!WindowUtil.WaitForGameWindow(120, out WindowInfo game))
        {
            Program.Log("直接启动游戏后等待游戏窗口超时（120 秒）");
            return 1;
        }
        Program.Log("检测到游戏窗口：" + game.Title + "，启动完成");
        return 0;
    }
}

internal sealed class WeGameAdapter : ILauncherAdapter
{
    public string Id => "wegame";

    public int Launch(LauncherOptions options)
    {
        string launcherExe = PathResolver.FindWeGameExe(options.LauncherPath);
        string gameExe = PathResolver.FindGameExe(options.GamePath);
        Program.Log("解析路径：WeGame=" + (string.IsNullOrEmpty(launcherExe) ? "（未找到）" : launcherExe) +
                    "，游戏=" + (string.IsNullOrEmpty(gameExe) ? "（未找到）" : gameExe));

        if (!WindowUtil.TryFindWeGameWindow(out WindowInfo wegame))
        {
            if (string.IsNullOrEmpty(launcherExe) || !File.Exists(launcherExe))
            {
                Program.Log(string.IsNullOrWhiteSpace(options.LauncherPath)
                    ? "未找到 WeGame 窗口，且自动探测 WeGame 路径失败，请在「PC启动器路径」中手动填写 WeGame 路径"
                    : "未找到 WeGame 窗口，且启动器路径无效，请检查「PC启动器路径」选项（当前：" + options.LauncherPath + "）");
                return 1;
            }
            Program.Log("未检测到 WeGame 窗口，启动 WeGame：" + launcherExe);
            Process.Start(new ProcessStartInfo
            {
                FileName = launcherExe,
                WorkingDirectory = Path.GetDirectoryName(launcherExe) ?? Program.RootDir,
                UseShellExecute = true
            });
            if (!WindowUtil.WaitForWeGameWindow(90, out wegame))
            {
                Program.Log("等待 WeGame 窗口超时（90 秒）");
                return 1;
            }
        }
        else
        {
            Program.Log("检测到 WeGame 窗口已存在：" + wegame.Hwnd);
            if (WindowUtil.IsIconic(wegame.Hwnd))
            {
                Program.Log("WeGame 窗口已最小化，尝试恢复");
                Native.ShowWindow(wegame.Hwnd, 9);
            }
        }

        Program.Log("确认 WeGame 已启动（窗口句柄=" + wegame.Hwnd + "，标题=" + wegame.Title + "）");
        WriteState("wegame", launcherExe, gameExe);
        Program.Log("开始通过 WeGame 启动游戏");
        Native.ForceForeground(wegame.Hwnd);
        Program.Log("确认 WeGame 窗口已切换到前台");

        using var controller = new MaaWin32Controller(
            wegame.Hwnd,
            Win32ScreencapMethods.PrintWindow,
            Win32InputMethod.Seize,
            Win32InputMethod.Seize,
            LinkOption.None,
            CheckStatusOption.ThrowIfNotSucceeded);
        if (controller.LinkStart().Wait() != MaaJobStatus.Succeeded)
        {
            Program.Log("连接 WeGame 窗口失败：请确认以管理员身份运行工具（WeGame 通常以管理员权限运行）");
            return 1;
        }

        using var resource = new MaaResource();
        MaaJobStatus bundle = resource.AppendBundle(Path.Combine(Program.RootDir, "resource")).Wait();
        if (bundle != MaaJobStatus.Succeeded || !resource.IsLoaded)
        {
            Program.Log("加载 OCR 资源失败：" + Path.Combine(Program.RootDir, "resource"));
            return 1;
        }

        using var tasker = new MaaTasker(controller, resource, DisposeOptions.None, false);
        DateTime startedAt = DateTime.Now;
        DateTime deadline = startedAt.AddMinutes(40);
        DateTime lastProgressLog = DateTime.MinValue;
        DateTime lastClickAt = DateTime.MinValue;
        bool updateClicked = false;
        bool downloadClicked = false;
        bool loggedLoginHint = false;
        bool loggedWaitingUpdate = false;
        bool triedMyGames = false;
        bool? lastOnDetailPage = null;
        bool wasWaitingUpdate = false;
        DateTime lastSidebarClickAt = DateTime.MinValue;

        while (DateTime.Now < deadline)
        {
            if (WindowUtil.TryFindGameWindow(out WindowInfo game))
            {
                Program.Log("确认游戏窗口已出现：" + game.Title + "（句柄=" + game.Hwnd + "），WeGame 流程完成");
                return 0;
            }

            if (DateTime.Now < deadline && (DateTime.Now - lastClickAt).TotalMilliseconds < 1800)
            {
                Thread.Sleep(300);
                continue;
            }

            var scan = OcrScanner.Scan(tasker, controller);
            if (scan == null)
            {
                Thread.Sleep(800);
                continue;
            }

            int width = scan.Width;
            int height = scan.Height;

            bool hasNav = scan.Lines.Any(line => line.Norm == "攻略" || line.Norm == "视听" ||
                                                line.Norm == "社区" || line.Norm == "首页");
            OcrLine? sidebarGame = scan.Lines.Where(line => line.Norm == "卡厄思梦境" && line.CenterX < width * 0.25)
                .OrderBy(line => line.CenterY).FirstOrDefault();
            bool sidebarHighlighted = sidebarGame != null && scan.Pixels != null && scan.IsLineHighlighted(sidebarGame);
            bool onDetailPage = hasNav && (sidebarGame == null || scan.Pixels == null || sidebarHighlighted);
            if (lastOnDetailPage != onDetailPage)
            {
                if (onDetailPage)
                {
                    Program.Log("确认已进入「卡厄思梦境」详情页（导航=" + hasNav +
                                "，选中标记=黄色竖杠" + (sidebarHighlighted ? "已识别" : "未识别") + "）");
                }
                else
                {
                    Program.Log("WeGame 当前不在卡厄思梦境详情页（导航=" + hasNav +
                                "，侧栏卡厄思梦境=" + (sidebarGame != null) + "）");
                }
                lastOnDetailPage = onDetailPage;
            }

            if (Environment.GetEnvironmentVariable("MAAKES_DRY_RUN") == "1")
            {
                Program.Log("DRY-RUN 识别文本：" + string.Join(" | ", scan.Lines.Select(line => line.Text)));
                OcrLine dryUpdate = FindMainButton(scan.Lines, width, height, IsUpdateButton);
                if (dryUpdate != null)
                {
                    Program.Log("检测到游戏需要更新，将自动进行更新");
                    return 0;
                }
                OcrLine dryStart = FindMainButton(scan.Lines, width, height, IsStartButton);
                if (dryStart != null)
                {
                    Program.Log("DRY-RUN 检测到「开始游戏/启动」按钮：" + dryStart.Text);
                    return 0;
                }
                Thread.Sleep(1500);
                continue;
            }

            bool waitingUpdate = scan.Lines.Any(line =>
                line.Norm.Contains("暂停") || line.Norm.Contains("正在下载") || line.Norm.Contains("下载中") ||
                line.Norm.Contains("正在更新") || line.Norm.Contains("更新中") || line.Norm.Contains("解压") ||
                line.Norm.Contains("校验") || line.Norm.Contains("安装中") || line.Norm.Contains("正在安装") ||
                line.Norm.Contains("正在计算剩余时间") || line.Norm.Contains("准备中"));
            if (wasWaitingUpdate && !waitingUpdate)
                Program.Log("确认 WeGame 更新/下载已完成");
            wasWaitingUpdate = waitingUpdate;
            if (waitingUpdate)
            {
                OcrLine? resume = FindMainButton(scan.Lines, width, height, text => text == "继续");
                if (resume != null && (updateClicked || downloadClicked))
                {
                    Program.Log("更新/下载已暂停，点击「继续」");
                    if (Native.ClickWindowPoint(wegame.Hwnd, width, height, resume.CenterX, resume.CenterY))
                    {
                        lastClickAt = DateTime.Now;
                        Thread.Sleep(1500);
                    }
                    continue;
                }
                if (!loggedWaitingUpdate || (DateTime.Now - lastProgressLog).TotalSeconds >= 30)
                {
                    Program.Log("正在等待 WeGame 更新/下载完成，请勿关闭 WeGame");
                    lastProgressLog = DateTime.Now;
                    loggedWaitingUpdate = true;
                }
                Thread.Sleep(2000);
                continue;
            }

            if (scan.Lines.Any(line => line.Norm.Contains("扫码登录") || line.Norm.Contains("请登录") ||
                                       line.Norm == "登录" || line.Norm.Contains("账号登录")))
            {
                if (!loggedLoginHint)
                {
                    Program.Log("WeGame 需要登录，请手动完成登录后会自动继续");
                    loggedLoginHint = true;
                }
                Thread.Sleep(2000);
                continue;
            }

            if (onDetailPage)
            {
                OcrLine? start = FindMainButton(scan.Lines, width, height, IsStartButton);
                if (start != null)
                {
                    Program.Log("确认在详情页找到「" + start.Text + "」按钮，点击启动游戏");
                    if (Native.ClickWindowPoint(wegame.Hwnd, width, height, start.CenterX, start.CenterY))
                    {
                        lastClickAt = DateTime.Now;
                        Program.Log("已点击「" + start.Text + "」，等待游戏窗口出现");
                        if (WindowUtil.WaitForGameWindow(45, out WindowInfo launched))
                        {
                            Program.Log("确认游戏窗口已出现：" + launched.Title + "（句柄=" + launched.Hwnd + "），启动完成");
                            return 0;
                        }
                        Program.Log("点击开始游戏后等待游戏窗口超时，将重试");
                    }
                    continue;
                }

                OcrLine? update = FindMainButton(scan.Lines, width, height, IsUpdateButton);
                if (update != null && (!updateClicked || (DateTime.Now - lastClickAt).TotalSeconds >= 15))
                {
                    Program.Log("检测到游戏需要更新，将自动进行更新");
                    if (Native.ClickWindowPoint(wegame.Hwnd, width, height, update.CenterX, update.CenterY))
                    {
                        updateClicked = true;
                        lastClickAt = DateTime.Now;
                        loggedWaitingUpdate = false;
                        Program.Log("已点击「" + update.Text + "」，等待更新完成");
                        Thread.Sleep(1500);
                    }
                    continue;
                }

                OcrLine? download = FindMainButton(scan.Lines, width, height,
                    text => text == "下载" || Regex.IsMatch(text, @"^下载\d"));
                if (download != null && !downloadClicked)
                {
                    Program.Log("检测到游戏尚未安装，将自动开始下载");
                    if (Native.ClickWindowPoint(wegame.Hwnd, width, height, download.CenterX, download.CenterY))
                    {
                        downloadClicked = true;
                        lastClickAt = DateTime.Now;
                        Program.Log("已点击「" + download.Text + "」，等待下载安装完成");
                        Thread.Sleep(1500);
                    }
                    continue;
                }

                OcrLine? resume = FindMainButton(scan.Lines, width, height, text => text == "继续");
                if (resume != null && (updateClicked || downloadClicked))
                {
                    Program.Log("更新/下载已暂停，点击「继续」");
                    if (Native.ClickWindowPoint(wegame.Hwnd, width, height, resume.CenterX, resume.CenterY))
                        lastClickAt = DateTime.Now;
                    continue;
                }
            }
            else
            {
                if (sidebarGame != null)
                {
                    if ((DateTime.Now - lastSidebarClickAt).TotalSeconds >= 8)
                    {
                        Program.Log("未进入详情页，点击 WeGame 侧栏「卡厄思梦境」进入游戏页面");
                        if (Native.ClickWindowPoint(wegame.Hwnd, width, height, sidebarGame.CenterX, sidebarGame.CenterY))
                        {
                            lastSidebarClickAt = DateTime.Now;
                            lastClickAt = DateTime.Now;
                        }
                        Thread.Sleep(2200);
                    }
                    else
                    {
                        Thread.Sleep(600);
                    }
                    continue;
                }

                OcrLine? cardGame = scan.Lines.Where(line => line.Norm == "卡厄思梦境" && line.CenterX >= width * 0.25)
                    .OrderBy(line => line.CenterY).FirstOrDefault();
                if (cardGame != null && !updateClicked && !downloadClicked)
                {
                    Program.Log("未在侧栏找到，点击「我的游戏」页面的「卡厄思梦境」卡片进入游戏页面");
                    if (Native.ClickWindowPoint(wegame.Hwnd, width, height, cardGame.CenterX, cardGame.CenterY))
                        lastClickAt = DateTime.Now;
                    Thread.Sleep(2200);
                    continue;
                }

                if (!triedMyGames && !updateClicked && !downloadClicked)
                {
                    OcrLine? myGames = scan.Lines.Where(line => line.Norm == "我的游戏" && line.CenterX < width * 0.3)
                        .OrderBy(line => line.CenterY).FirstOrDefault();
                    if (myGames != null)
                    {
                        Program.Log("未在侧栏找到「卡厄思梦境」，点击「我的游戏」查找");
                        if (Native.ClickWindowPoint(wegame.Hwnd, width, height, myGames.CenterX, myGames.CenterY))
                            lastClickAt = DateTime.Now;
                        triedMyGames = true;
                        Thread.Sleep(2200);
                        continue;
                    }
                }
            }

            if (!loggedWaitingUpdate || (DateTime.Now - lastProgressLog).TotalSeconds >= 30)
            {
                Program.Log("等待 WeGame 页面就绪，当前画面未识别到「卡厄思梦境」或主按钮");
                lastProgressLog = DateTime.Now;
                loggedWaitingUpdate = true;
            }
            Thread.Sleep(1500);
        }

        Program.Log("确认通过 WeGame 启动游戏超时（40 分钟），请检查 WeGame 页面状态");
        return 1;
    }

    private static bool IsUpdateButton(string text)
    {
        return Regex.IsMatch(text, @"^更新(?:\d+(?:\.\d+)?(?:[KMG]B|B)?)?$");
    }

    private static bool IsStartButton(string text)
    {
        // WeGame 更新完成后按钮文案可能为「启动」或「开始游戏」
        return text == "启动" || text == "开始游戏" || text.StartsWith("开始游戏") ||
               text == "立即启动" || text == "进入游戏";
    }

    private static OcrLine? FindMainButton(List<OcrLine> lines, int width, int height, Func<string, bool> predicate)
    {
        // 主按钮位于窗口右下角，用区域过滤避免把资讯标题里的“更新”当成按钮
        return lines.Where(line => line.CenterX > width * 0.45 && line.CenterY > height * 0.55 && predicate(line.Norm))
            .OrderByDescending(line => line.CenterY)
            .FirstOrDefault();
    }

    public static void WriteState(string launcher, string launcherPath, string gamePath)
    {
        try
        {
            string configDir = Path.Combine(Program.RootDir, "config");
            Directory.CreateDirectory(configDir);
            string statePath = Path.Combine(configDir, Program.StateFileName);
            string json = JsonSerializer.Serialize(new LauncherState
            {
                Launcher = launcher,
                LauncherPath = launcherPath ?? "",
                GamePath = gamePath ?? "",
                UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            File.WriteAllText(statePath, json, new UTF8Encoding(false));
            Program.Log("已记录启动器状态：" + launcher);
        }
        catch (Exception exception)
        {
            Program.Log("写入启动器状态失败：" + exception.Message);
        }
    }
}

internal sealed class LauncherState
{
    public string Launcher { get; set; } = "";
    public string LauncherPath { get; set; } = "";
    public string GamePath { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}

internal static class PathResolver
{
    public static string FindWeGameExe(string configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured.Trim().Trim('"')))
            return configured.Trim().Trim('"');

        string? registered = FromRegistry("wegame");
        if (!string.IsNullOrEmpty(registered) && File.Exists(registered))
            return registered;

        foreach (string drive in new[] { "C", "D", "E", "F", "G", "H" })
        {
            foreach (string relative in new[] { @"\wegame\wegame.exe", @"\Program Files\WeGame\wegame.exe", @"\Program Files (x86)\WeGame\wegame.exe" })
            {
                string candidate = drive + ":" + relative;
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        try
        {
            foreach (Process process in Process.GetProcessesByName("wegame"))
            {
                try
                {
                    string? path = process.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(path) && File.Exists(path))
                        return path;
                }
                catch
                {
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        catch
        {
        }
        return configured?.Trim().Trim('"') ?? "";
    }

    public static string FindGameExe(string configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured.Trim().Trim('"')))
            return configured.Trim().Trim('"');

        string? fromRegistry = FromRegistry("卡厄思梦境");
        if (!string.IsNullOrEmpty(fromRegistry))
        {
            try
            {
                DirectoryInfo? appDir = Directory.GetParent(fromRegistry);
                if (appDir != null)
                {
                    string candidate = Path.Combine(appDir.FullName, "bin", "ssr-xcent.exe");
                    if (File.Exists(candidate))
                        return candidate;
                }
            }
            catch
            {
            }
        }

        string? wegame = FindWeGameExe("");
        if (!string.IsNullOrEmpty(wegame))
        {
            string baseDir = Path.GetDirectoryName(wegame) ?? "";
            string railApps = Path.Combine(baseDir, "WeGameApps", "rail_apps");
            if (Directory.Exists(railApps))
            {
                try
                {
                    foreach (string cznDir in Directory.GetDirectories(railApps, "czn*"))
                    {
                        string candidate = Path.Combine(cznDir, "bin", "ssr-xcent.exe");
                        if (File.Exists(candidate))
                            return candidate;
                    }
                }
                catch
                {
                }
            }
        }
        return configured?.Trim().Trim('"') ?? "";
    }

    private static string? FromRegistry(string keyword)
    {
        try
        {
            using Microsoft.Win32.RegistryKey? baseKey = Microsoft.Win32.Registry.LocalMachine;
            string[] subKeys =
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"
            };
            using Microsoft.Win32.RegistryKey? hkcu = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");

            List<Microsoft.Win32.RegistryKey> roots = new();
            if (baseKey != null)
            {
                foreach (string sub in subKeys.Take(2))
                {
                    using Microsoft.Win32.RegistryKey? key = baseKey.OpenSubKey(sub);
                    if (key == null)
                        continue;
                    foreach (string name in key.GetSubKeyNames())
                    {
                        using Microsoft.Win32.RegistryKey? item = key.OpenSubKey(name);
                        string? found = Match(item, keyword);
                        if (!string.IsNullOrEmpty(found))
                            return found;
                    }
                }
            }
            if (hkcu != null)
            {
                foreach (string name in hkcu.GetSubKeyNames())
                {
                    using Microsoft.Win32.RegistryKey? item = hkcu.OpenSubKey(name);
                    string? found = Match(item, keyword);
                    if (!string.IsNullOrEmpty(found))
                        return found;
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private static string? Match(Microsoft.Win32.RegistryKey? item, string keyword)
    {
        if (item == null)
            return null;
        string? displayName = item.GetValue("DisplayName")?.ToString() ?? "";
        bool isWeGame = keyword.Equals("wegame", StringComparison.OrdinalIgnoreCase) &&
                        displayName.Contains("WeGame", StringComparison.OrdinalIgnoreCase);
        bool isGame = keyword == "卡厄思梦境" && displayName.Contains("卡厄思梦境", StringComparison.Ordinal);
        bool isHelper = displayName.Contains("助手", StringComparison.Ordinal);
        if (!isWeGame && !isGame)
            return null;
        if (isGame && isHelper)
            return null;
        string? icon = item.GetValue("DisplayIcon")?.ToString() ?? "";
        string? uninstall = item.GetValue("UninstallString")?.ToString() ?? "";
        string raw = icon.Length > 0 ? icon : uninstall;
        raw = raw.Trim().Trim('"');
        int comma = raw.IndexOf(',');
        if (comma > 0)
            raw = raw.Substring(0, comma).Trim().Trim('"');
        return raw.Length > 0 ? raw : null;
    }
}

internal sealed class OcrLine
{
    public string Text { get; init; } = "";
    public string Norm { get; init; } = "";
    public double Score { get; init; }
    public int X { get; init; }
    public int Y { get; init; }
    public int W { get; init; }
    public int H { get; init; }
    public int CenterX => X + W / 2;
    public int CenterY => Y + H / 2;
}

internal sealed class OcrScanResult
{
    public int Width { get; init; }
    public int Height { get; init; }
    public List<OcrLine> Lines { get; init; } = new();
    public byte[]? Pixels { get; init; }
    public int PixelWidth { get; init; }
    public int PixelHeight { get; init; }
    public int Channels { get; init; }

    /// <summary>
    /// 判断 WeGame 侧栏某一行是否处于选中状态（不依赖模板匹配，只用截图像素 + OCR 文字坐标）：
    /// 主判据 = 选中行最左侧有一条黄色竖杠（在文字 bbox 左侧区域内，逐列统计黄色像素）；
    /// 辅助判据 = 选中行背景块比未选中行更亮（文字上下方带状区域平均亮度）。
    /// </summary>
    public bool IsLineHighlighted(OcrLine line)
    {
        if (Pixels == null || Channels < 3 || PixelWidth <= 0 || PixelHeight <= 0)
            return false;
        // 只以黄色竖杠为准：鼠标悬停也会让文字变亮或行背景变亮，但不会出现选中竖杠，
        // 用亮度/背景色判定会把悬停误判为选中（这正是之前冷启动反复点击的原因）。
        return HasYellowIndicator(line);
    }

    private bool HasYellowIndicator(OcrLine line)
    {
        // 选中行的黄色竖杠位于文字左侧（实测 1280x720 下 bbox.x=62、竖杠在 x=2..4），
        // 高度约等于文字高度，按列统计黄色像素可稳定区分选中与未选中行。
        int span = Math.Max(48, line.H * 6);
        int x0 = Math.Max(0, line.X - span);
        int x1 = Math.Min(PixelWidth - 1, line.X - 2);
        int y0 = Math.Max(0, line.Y - line.H);
        int y1 = Math.Min(PixelHeight - 1, line.Y + line.H * 2);
        if (x1 <= x0 || y1 <= y0)
            return false;
        int minYellow = Math.Max(8, (int)(line.H * 0.8));
        for (int x = x0; x <= x1; x++)
        {
            int yellow = 0;
            for (int y = y0; y <= y1; y++)
            {
                int index = (y * PixelWidth + x) * Channels;
                int b = Pixels[index];
                int g = Pixels[index + 1];
                int r = Pixels[index + 2];
                if (r >= 190 && g >= 140 && b <= 190 && r - b >= 60 && g - b >= 25)
                    yellow++;
            }
            if (yellow >= minYellow)
                return true;
        }
        return false;
    }

    private bool HasBrighterBackdrop(OcrLine line)
    {
        // 选中行有较亮的圆角背景块；取文字上方 2~8px 与下方 2~8px 的带状区域平均亮度，
        // 实测选中行约 70，未选中行 ≤ 49，阈值 58。
        int x0 = Math.Max(0, line.X - 8);
        int x1 = Math.Min(PixelWidth, line.X + line.W + 12);
        long sum = 0;
        int count = 0;
        for (int band = 0; band < 2; band++)
        {
            int yStart = band == 0 ? line.Y - 8 : line.Y + line.H + 2;
            int yEnd = band == 0 ? line.Y - 2 : line.Y + line.H + 8;
            for (int y = Math.Max(0, yStart); y < Math.Min(PixelHeight, yEnd); y++)
            {
                for (int x = x0; x < x1; x++)
                {
                    int index = (y * PixelWidth + x) * Channels;
                    sum += (Pixels[index] + Pixels[index + 1] + Pixels[index + 2]) / 3;
                    count++;
                }
            }
        }
        return count > 0 && sum / (double)count >= 58.0;
    }
}

internal static class OcrScanner
{
    private const string NodeName = "MaaKesOcrScanner";
    private const string ExpectedJson = "[\"卡厄思梦境\",\"开始游戏\",\"启动\",\"更新\",\"下载\",\"继续\",\"暂停\",\"我的游戏\",\"登录\",\"扫码登录\"]";

    public static OcrScanResult? Scan(MaaTasker tasker, MaaController controller)
    {
        try
        {
            if (controller.Screencap().Wait() != MaaJobStatus.Succeeded)
                return null;
            using var image = new MaaImageBuffer();
            if (!controller.GetCachedImage(image) || image.IsEmpty)
                return null;
            var info = image.GetInfo();
            if (info.Width <= 0 || info.Height <= 0)
                return null;

            byte[]? pixels = null;
            int pixelWidth = info.Width;
            int pixelHeight = info.Height;
            int channels = image.Channels;
            if (channels >= 3 && image.TryGetRawData(out IntPtr rawPointer, out int rawWidth, out int rawHeight, out _) &&
                rawPointer != IntPtr.Zero && rawWidth > 0 && rawHeight > 0)
            {
                pixels = new byte[rawWidth * rawHeight * channels];
                Marshal.Copy(rawPointer, pixels, 0, pixels.Length);
                pixelWidth = rawWidth;
                pixelHeight = rawHeight;
            }

            string pipeline = "{\"" + NodeName + "\":{\"timeout\":2500,\"recognition\":{\"type\":\"OCR\",\"param\":{\"expected\":" +
                              ExpectedJson + "}},\"action\":{\"type\":\"DoNothing\"}}}";
            var job = tasker.AppendTask(NodeName, pipeline);
            if (job.Wait() != MaaJobStatus.Succeeded)
                return null;
            TaskDetail taskDetail = TaskDetail.Query(job.Id, tasker);
            if (taskDetail.NodeIdList == null || taskDetail.NodeIdList.Count == 0)
                return null;
            NodeDetail nodeDetail = NodeDetail.Query(taskDetail.NodeIdList[0], tasker);
            using var rect = new MaaRectBuffer();
            using var raw = new MaaImageBuffer();
            if (!tasker.GetRecognitionDetail(nodeDetail.RecognitionId, out _, out _, out _, rect, out string detailJson, raw, null))
                return null;
            if (string.IsNullOrWhiteSpace(detailJson))
                return null;

            var lines = new List<OcrLine>();
            using JsonDocument document = JsonDocument.Parse(detailJson);
            if (document.RootElement.TryGetProperty("all", out JsonElement all) && all.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in all.EnumerateArray())
                {
                    string text = item.TryGetProperty("text", out JsonElement textElement) ? textElement.GetString() ?? "" : "";
                    double score = item.TryGetProperty("score", out JsonElement scoreElement) && scoreElement.ValueKind == JsonValueKind.Number
                        ? scoreElement.GetDouble() : 0;
                    if (text.Length == 0 || !item.TryGetProperty("box", out JsonElement box) || box.ValueKind != JsonValueKind.Array || box.GetArrayLength() < 4)
                        continue;
                    int x = box[0].GetInt32();
                    int y = box[1].GetInt32();
                    int w = box[2].GetInt32();
                    int h = box[3].GetInt32();
                    lines.Add(new OcrLine
                    {
                        Text = text,
                        Norm = Normalize(text),
                        Score = score,
                        X = x,
                        Y = y,
                        W = w,
                        H = h
                    });
                }
            }
            return new OcrScanResult
            {
                Width = info.Width,
                Height = info.Height,
                Lines = lines,
                Pixels = pixels,
                PixelWidth = pixelWidth,
                PixelHeight = pixelHeight,
                Channels = channels
            };
        }
        catch (Exception exception)
        {
            Program.Log("OCR 识别失败：" + exception.Message);
            return null;
        }
    }

    private static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c) || c == '\u200b' || c == '\ufeff')
                continue;
            builder.Append(char.ToUpperInvariant(c));
        }
        return builder.ToString();
    }
}

internal static class Native
{
    internal delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    internal static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern int GetClassName(IntPtr hWnd, StringBuilder builder, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern int GetWindowText(IntPtr hWnd, StringBuilder builder, int maxCount);

    [DllImport("user32.dll")]
    internal static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    internal static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    internal static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    internal static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    internal static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    internal static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    internal static extern bool ShowWindow(IntPtr hWnd, int command);

    [DllImport("user32.dll")]
    internal static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    internal static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("kernel32.dll")]
    internal static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    internal static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    internal static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    internal static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extraInfo);

    [DllImport("user32.dll")]
    internal static extern bool SetProcessDPIAware();

    internal static void ForceForeground(IntPtr hWnd)
    {
        ShowWindow(hWnd, 9);
        SetWindowPos(hWnd, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0040);
        SetForegroundWindow(hWnd);
        uint tid = GetWindowThreadProcessId(hWnd, out _);
        uint current = GetCurrentThreadId();
        AttachThreadInput(current, tid, true);
        ShowWindow(hWnd, 5);
        SetForegroundWindow(hWnd);
        AttachThreadInput(current, tid, false);
        SetWindowPos(hWnd, new IntPtr(-2), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0040);
    }

    internal static bool ClickWindowPoint(IntPtr hWnd, int imageWidth, int imageHeight, int logicalX, int logicalY)
    {
        if (!GetWindowRect(hWnd, out RECT rect))
            return false;
        int windowWidth = rect.Right - rect.Left;
        int windowHeight = rect.Bottom - rect.Top;
        if (windowWidth <= 0 || windowHeight <= 0 || imageWidth <= 0 || imageHeight <= 0)
            return false;

        int screenX = rect.Left + (int)Math.Round(logicalX * (double)windowWidth / imageWidth);
        int screenY = rect.Top + (int)Math.Round(logicalY * (double)windowHeight / imageHeight);

        ForceForeground(hWnd);
        Thread.Sleep(150);
        IntPtr foreground = GetForegroundWindow();
        if (foreground != hWnd && foreground != IntPtr.Zero)
        {
            ForceForeground(hWnd);
            Thread.Sleep(150);
        }

        POINT point = default;
        bool positioned = false;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (!SetCursorPos(screenX, screenY))
            {
                Program.Log("移动鼠标失败：SetCursorPos(" + screenX + "," + screenY + ") 返回 False");
                Thread.Sleep(200);
                continue;
            }
            Thread.Sleep(300);
            if (GetCursorPos(out point) && Math.Abs(point.X - screenX) <= 12 && Math.Abs(point.Y - screenY) <= 12)
            {
                positioned = true;
                break;
            }
        }
        if (!positioned)
        {
            Program.Log("鼠标位置校验失败：期望(" + screenX + "," + screenY + ")，实际(" + point.X + "," + point.Y + ")");
            return false;
        }

        mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(60);
        mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(150);
        return true;
    }
}

internal sealed class WindowInfo
{
    public IntPtr Hwnd { get; init; }
    public string ClassName { get; init; } = "";
    public string Title { get; init; } = "";
    public Native.RECT Rect { get; init; }
    public int Area => Math.Max(0, Rect.Right - Rect.Left) * Math.Max(0, Rect.Bottom - Rect.Top);
}

internal static class WindowUtil
{
    internal static List<WindowInfo> EnumerateWindows()
    {
        var result = new List<WindowInfo>();
        Native.EnumWindows((hWnd, _) =>
        {
            if (!Native.IsWindowVisible(hWnd))
                return true;
            var className = new StringBuilder(256);
            Native.GetClassName(hWnd, className, 256);
            var title = new StringBuilder(512);
            Native.GetWindowText(hWnd, title, 512);
            Native.GetWindowRect(hWnd, out Native.RECT rect);
            result.Add(new WindowInfo
            {
                Hwnd = hWnd,
                ClassName = className.ToString(),
                Title = title.ToString(),
                Rect = rect
            });
            return true;
        }, IntPtr.Zero);
        return result;
    }

    internal static bool TryFindGameWindow(out WindowInfo info)
    {
        var regexClass = new Regex(Program.GameClassRegex, RegexOptions.IgnoreCase);
        var regexTitle = new Regex(Program.GameTitleRegex, RegexOptions.IgnoreCase);
        info = EnumerateWindows()
            .Where(w => regexClass.IsMatch(w.ClassName) && regexTitle.IsMatch(w.Title) && w.Area > 0)
            .OrderByDescending(w => w.Area)
            .FirstOrDefault()!;
        return info != null;
    }

    internal static bool WaitForGameWindow(int timeoutSeconds, out WindowInfo info)
    {
        DateTime deadline = DateTime.Now.AddSeconds(timeoutSeconds);
        while (true)
        {
            if (TryFindGameWindow(out info))
                return true;
            if (DateTime.Now >= deadline)
                return false;
            Thread.Sleep(1000);
        }
    }

    internal static bool TryFindWeGameWindow(out WindowInfo info)
    {
        info = EnumerateWindows()
            .Where(w => w.ClassName == Program.WeGameClass && w.Title == Program.WeGameTitle && w.Area > 0)
            .OrderByDescending(w => w.Area)
            .FirstOrDefault()!;
        return info != null;
    }

    internal static bool WaitForWeGameWindow(int timeoutSeconds, out WindowInfo info)
    {
        DateTime deadline = DateTime.Now.AddSeconds(timeoutSeconds);
        while (true)
        {
            if (TryFindWeGameWindow(out info))
                return true;
            if (DateTime.Now >= deadline)
                return false;
            Thread.Sleep(800);
        }
    }

    internal static bool IsIconic(IntPtr hWnd) => Native.IsIconic(hWnd);
}
