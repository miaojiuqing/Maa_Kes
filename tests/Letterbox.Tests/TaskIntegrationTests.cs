using MaaFramework.Binding;
using MaaFramework.Binding.Buffers;
using MaaFramework.Binding.Custom;
using MaaKes.Custom;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace MaaKes.Letterbox.Tests;

public partial class LetterboxTests
{
    [Fact]
    public void CustomTaskAffectsFollowingPipelineAndCanRestoreOriginal()
    {
        var fixture = new TaskFixture();
        using (fixture)
        {
            Assert.Equal(MaaJobStatus.Succeeded, fixture.Run(true));
            var wrapped = fixture.Tasker.Controller;
            Assert.NotSame(fixture.Original, wrapped);
            Assert.Equal(MaaJobStatus.Succeeded, fixture.Tasker.AppendTask("StartVerify").Wait());
            Assert.Contains((600, 480), fixture.Raw.Points);
            Assert.Empty(fixture.Before.Points);
            Assert.Equal(MaaJobStatus.Succeeded, fixture.Run(true));
            Assert.Same(wrapped, fixture.Tasker.Controller);
            Assert.Equal(1, fixture.Created);
            Assert.Equal(MaaJobStatus.Succeeded, fixture.Run(false));
            Assert.Same(fixture.Original, fixture.Tasker.Controller);
            Assert.Equal(1, fixture.Raw.DisposeCount);
            Assert.Equal(0, fixture.Before.DisposeCount);
            Assert.Equal(MaaJobStatus.Succeeded, fixture.Original.Screencap().Wait());
            using var image = new MaaImageBuffer();
            Assert.True(fixture.Original.GetCachedImage(image));
            Assert.Equal((1152, 720), (image.Width, image.Height));
        }
        Assert.Equal(1, fixture.Before.DisposeCount);
        Assert.Equal(1, fixture.Raw.DisposeCount);
    }

    [Fact]
    public void InvalidBarsBlockInputAndRecoverBeforeDisabling()
    {
        using var fixture = new TaskFixture();
        fixture.Raw.ValidBars = false;
        Assert.Equal(MaaJobStatus.Failed, fixture.Run(true));
        Assert.NotSame(fixture.Original, fixture.Tasker.Controller);
        Assert.Equal(MaaJobStatus.Failed, fixture.Tasker.Controller.TouchDown(0, 100, 100).Wait());
        Assert.Empty(fixture.Before.Points);
        Assert.Empty(fixture.Raw.Points);
        fixture.Raw.ValidBars = true;
        Assert.Equal(MaaJobStatus.Succeeded, fixture.Run(false));
        Assert.Same(fixture.Original, fixture.Tasker.Controller);
    }

    [Fact]
    public void InstancesAndControllerLifetimeStayIndependent()
    {
        var first = new TaskFixture();
        var second = new TaskFixture();
        using (first)
        using (second)
        {
            Assert.Equal(MaaJobStatus.Succeeded, first.Run(true));
            Assert.Same(second.Original, second.Tasker.Controller);
            Assert.Equal(MaaJobStatus.Succeeded, second.Run(true));
            Assert.NotSame(first.Tasker.Controller, second.Tasker.Controller);
            Assert.Equal(MaaJobStatus.Succeeded, first.Run(false));
            Assert.NotSame(second.Original, second.Tasker.Controller);
        }
        Assert.Equal(1, first.Before.DisposeCount);
        Assert.Equal(1, first.Raw.DisposeCount);
        Assert.Equal(1, second.Before.DisposeCount);
        Assert.Equal(1, second.Raw.DisposeCount);
    }

    [Fact]
    public async Task ConcurrentEnablesOnlyCreateOneOwnedWrapper()
    {
        using var fixture = new TaskFixture(factoryDelay: true);
        using var start = new ManualResetEventSlim();
        var token = TestContext.Current.CancellationToken;
        var calls = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            start.Wait(token);
            return fixture.Action.SetEnabled(fixture.Tasker, true);
        }, token)).ToArray();
        start.Set();
        Assert.All(await Task.WhenAll(calls), Assert.True);
        Assert.Equal(1, fixture.Created);
        Assert.True(fixture.Action.SetEnabled(fixture.Tasker, false));
        Assert.Same(fixture.Original, fixture.Tasker.Controller);
        Assert.Equal(1, fixture.Raw.DisposeCount);
        Assert.Equal(0, fixture.Before.DisposeCount);
    }

    [Fact]
    public void RelinkingSameControllerKeepsAdaptationUntilExplicitlyDisabled()
    {
        using var fixture = new TaskFixture();
        Assert.Equal(MaaJobStatus.Succeeded, fixture.Run(true));
        var wrapped = fixture.Tasker.Controller;
        Assert.Equal(MaaJobStatus.Succeeded, wrapped.LinkStart().Wait());
        Assert.Same(wrapped, fixture.Tasker.Controller);
        Assert.Equal(MaaJobStatus.Succeeded, fixture.Tasker.AppendTask("StartVerify").Wait());
        Assert.Equal(MaaJobStatus.Succeeded, fixture.Run(false));
        Assert.Same(fixture.Original, fixture.Tasker.Controller);
        Assert.Equal(MaaJobStatus.Succeeded, fixture.Run(true)); // 恢复后重新开启要重新包装。
        Assert.Equal(2, fixture.Created);
    }

    [Fact]
    public void ShippedInterfaceCarriesLetterboxOptionInsideEnterGameTask()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "shipped");
        var settings = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip };
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "interface.json")), documentOptions: settings)!;
        var imports = manifest["import"]!.AsArray().Select(i => i!.GetValue<string>()).ToArray();
        Assert.Contains("tasks/进入游戏.json", imports);
        Assert.DoesNotContain("tasks/黑边适配.json", imports);
        var taskFile = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "tasks", "进入游戏.json")))!;
        var task = taskFile["task"]![0]!;
        Assert.True(task["default_check"]!.GetValue<bool>());
        Assert.Contains(LetterboxOptionName, task["option"]!.AsArray().Select(o => o!.GetValue<string>()));
        var option = LetterboxOption(taskFile);
        Assert.Equal("桌面端", Assert.Single(option["controller"]!.AsArray())!.GetValue<string>());
        Assert.Equal("No", option["default_case"]!.GetValue<string>());
        var enabled = Choice(option, "Yes")["pipeline_override"]!.AsObject();
        Assert.Equal(task["entry"]!.GetValue<string>(), enabled.Select(pair => pair.Key).Single());
        // 关闭分支不改写管线：默认路径不能依赖自定义动作是否注册成功。
        Assert.Null(Choice(option, "No")["pipeline_override"]);
    }

    private const string LetterboxOptionName = "黑边适配";

    private static JsonNode LetterboxOption(JsonNode taskFile)
    {
        var task = taskFile["task"]![0]!;
        var name = task["option"]!.AsArray()
            .Select(o => o!.GetValue<string>())
            .Single(o => o == LetterboxOptionName);
        return taskFile["option"]![name]!;
    }

    private static JsonNode Choice(JsonNode option, string caseName)
        => option["cases"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == caseName)!;

    private static string Override(JsonNode option, string caseName, string entry, bool skipNext = false)
    {
        var node = Choice(option, caseName)["pipeline_override"]?.DeepClone()?.AsObject() ?? new JsonObject();
        // 只验证开关本身时掐掉 next，避免把进入游戏的识别链拖进测试。
        if (skipNext && node[entry] is JsonObject target) target["next"] = new JsonArray();
        return node.ToJsonString();
    }

    /// <summary>关闭会话用的恢复动作，发布配置的 No 分支不承载它。</summary>
    private static string RecoverOverride(string entry) => new JsonObject
    {
        [entry] = new JsonObject
        {
            ["action"] = "Custom",
            ["custom_action"] = "MaaKesLetterbox",
            ["custom_action_param"] = new JsonObject { ["enabled"] = false },
        },
    }.ToJsonString();

    private sealed class VerifyFrame : IMaaCustomRecognition
    {
        public string Name { get; set; } = "VerifyFrame";
        public bool Analyze<T>(T context, in AnalyzeArgs args, in AnalyzeResults results) where T : IMaaContext
        {
            return args.Image.Width == 1280 && args.Image.Height == 720
                && results.Box.TrySetValues(300, 200, 1, 1)
                && results.Detail.TrySetValue("{}");
        }
    }

    private sealed class TaskFixture : IDisposable
    {
        public readonly FakeController Before = new();
        public readonly FakeController Raw = new();
        public readonly MaaCustomController Original;
        public readonly MaaTasker Tasker;
        public readonly MaaKesLetterbox Action;
        public int Created;
        private readonly JsonNode _option;
        private readonly string _entry;
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "MaaKesLetterboxTests", Guid.NewGuid().ToString("N"));

        public TaskFixture(bool factoryDelay = false)
        {
            var shipped = Path.Combine(AppContext.BaseDirectory, "shipped");
            var taskFile = JsonNode.Parse(File.ReadAllText(Path.Combine(shipped, "tasks", "进入游戏.json")))!;
            _entry = taskFile["task"]![0]!["entry"]!.GetValue<string>();
            _option = LetterboxOption(taskFile);
            Directory.CreateDirectory(Path.Combine(_directory, "pipeline"));
            // 只挂一条同名的空动作节点，让发布配置的 override 有落脚点。
            var pipeline = new JsonObject
            {
                [_entry] = new JsonObject { ["action"] = "DoNothing" },
                ["StartVerify"] = new JsonObject { ["next"] = new JsonArray("Verify"), ["timeout"] = 1000 },
                ["Verify"] = new JsonObject
                {
                    ["recognition"] = "Custom",
                    ["custom_recognition"] = "VerifyFrame",
                    ["action"] = "Click",
                    ["target"] = new JsonArray(300, 200, 1, 1),
                },
            };
            File.WriteAllText(Path.Combine(_directory, "pipeline", "test.json"), pipeline.ToJsonString());
            var resource = new MaaResource(_directory);
            Action = new MaaKesLetterbox(_ =>
            {
                Interlocked.Increment(ref Created);
                if (factoryDelay) Thread.Sleep(40); // Widen concurrent callers' ownership race.
                return new LetterboxController(new MaaCustomController(Raw), () => (Raw.Width, Raw.Height));
            });
            Assert.True(resource.Register(Action));
            Assert.True(resource.Register(new VerifyFrame()));
            Original = new MaaCustomController(Before);
            Assert.True(Original.SetOption_ScreenshotTargetShortSide(720));
            Tasker = new MaaTasker(Original, resource, DisposeOptions.Controller | DisposeOptions.Resource);
        }

        public MaaJobStatus Run(bool enabled)
        {
            // 显式选中 Yes；关闭走同款恢复动作，不再把 default_case 当成“启用”。
            var pipelineOverride = enabled ? Override(_option, "Yes", _entry) : RecoverOverride(_entry);
            return Tasker.AppendTask(_entry, pipelineOverride).Wait();
        }

        public void Dispose()
        {
            Tasker.Dispose();
            // Only this fixture's freshly created directory can be removed.
            var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "MaaKesLetterboxTests")) + Path.DirectorySeparatorChar;
            var target = Path.GetFullPath(_directory);
            if (target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) Directory.Delete(target, true);
        }
    }
}
