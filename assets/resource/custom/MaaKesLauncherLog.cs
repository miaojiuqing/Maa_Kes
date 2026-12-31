using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using MaaFramework.Binding;
using MaaFramework.Binding.Custom;

namespace MaaKes.Custom;

// 把启动器 pretask 写入 logs/MaaKesLauncher.log 的操作日志转发到 MFAAvalonia 右下角日志栏（同时进入 logs/log-*.log）。
// 背景：MFAAvalonia 执行 pretask 时不重定向子进程 stdout/stderr，启动器日志无法直接进入界面日志；
// 因此“打开启动器并启动游戏”任务的第一个 pipeline 节点用本动作回放启动器日志。
public sealed class MaaKesLauncherLog : IMaaCustomAction
{
    public string Name { get; set; } = "MaaKesLauncherLog";

    private const string LogFileName = "MaaKesLauncher.log";
    private const string UiPrefix = "启动器：";
    private const int MinLineIntervalMs = 60;
    private const int MaxLineIntervalMs = 160;
    private const int MaxTotalReplayMs = 6000;
    private static readonly Regex TimestampRegex = new Regex(@"^\[\d{4}-\d{2}-\d{2} (\d{2}:\d{2}:\d{2})\]\s*(.*)$", RegexOptions.Compiled);

    public bool Run<T>(T context, in RunArgs args, in RunResults results) where T : IMaaContext
    {
        try
        {
            string root = FindRootDir();
            string file = Path.Combine(root, "logs", LogFileName);
            if (!File.Exists(file))
                return true;
            string[] rawLines = File.ReadAllLines(file, Encoding.UTF8);
            if (rawLines.Length == 0)
                return true;

            MethodInfo addLog = FindAddLogMethod(out object processor);
            if (addLog != null && processor != null)
            {
                var messages = new List<string>();
                foreach (string rawLine in rawLines)
                {
                    string message = CleanLine(rawLine);
                    if (message.Length > 0)
                        messages.Add(message);
                }
                if (messages.Count == 0)
                    return true;

                // 启动器在 pretask 阶段运行，MFA 不接管其 stdout（无法真正实时）；
                // 这里按原日志顺序逐条回放到界面日志，每条之间留出间隔，避免一次性刷屏。
                int interval = messages.Count > 1
                    ? Math.Min(MaxLineIntervalMs, Math.Max(MinLineIntervalMs, MaxTotalReplayMs / messages.Count))
                    : 0;
                int success = 0;
                foreach (string message in messages)
                {
                    try
                    {
                        addLog.Invoke(processor, new object[] { UiPrefix + message, "", "Regular", true, true, false });
                        success++;
                    }
                    catch
                    {
                    }
                    if (interval > 0)
                        System.Threading.Thread.Sleep(interval);
                }
                if (success > 0)
                    return true;
            }

            // 退路：MFA 内部接口不可用时至少写入 MFA 日志文件，与界面日志使用同一格式。
            string mfaLog = Path.Combine(root, "logs", "log-" + DateTime.Now.ToString("yyyyMMdd") + ".log");
            StringBuilder builder = new StringBuilder();
            string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
            foreach (string rawLine in rawLines)
            {
                string message = CleanLine(rawLine);
                if (message.Length == 0)
                    continue;
                builder.Append('[').Append(now).Append("][INF] [Record] ").Append(UiPrefix).AppendLine(message);
            }
            if (builder.Length > 0)
            {
                using FileStream stream = new FileStream(mfaLog, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                byte[] bytes = new UTF8Encoding(false).GetBytes(builder.ToString());
                stream.Write(bytes, 0, bytes.Length);
            }
            return true;
        }
        catch
        {
            return true;
        }
    }

    private static string CleanLine(string rawLine)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
            return "";
        string line = rawLine.Trim();
        Match match = TimestampRegex.Match(line);
        if (match.Success)
        {
            string body = match.Groups[2].Value.Trim();
            // 保留启动器原始时间（仅时分秒），方便在界面日志里回溯每一步发生的时间。
            return "[" + match.Groups[1].Value + "] " + body;
        }
        return line;
    }

    private static string FindRootDir()
    {
        string overrideDir = Environment.GetEnvironmentVariable("MAAKES_ROOT");
        if (!string.IsNullOrEmpty(overrideDir) && File.Exists(Path.Combine(overrideDir, "interface.json")))
            return overrideDir;

        var starts = new List<string> { AppContext.BaseDirectory, Environment.CurrentDirectory };
        try
        {
            string assemblyDir = Path.GetDirectoryName(typeof(MaaKesLauncherLog).Assembly.Location);
            if (!string.IsNullOrEmpty(assemblyDir))
                starts.Add(assemblyDir);
        }
        catch
        {
        }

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

    // MaaProcessorManager.Current 是当前选中的配置页，不一定是正在执行任务的配置；
    // 优先取 IsTaskRunActive == true 的处理器，日志才会进入当前任务的界面日志栏。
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
}
