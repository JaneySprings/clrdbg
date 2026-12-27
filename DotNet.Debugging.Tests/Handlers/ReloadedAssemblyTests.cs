using DotNet.Debugging.Protocol.Models;
using NUnit.Framework;

namespace DotNet.Debugging.Tests;

// The program loads a plugin from memory into collectible load contexts, the way an editor reloads the user's scripts
// after recompiling them: the first copy is unloaded, the second one stays loaded next to the third
public class ReloadedAssemblyTests : BaseDebugTestFixture {
    private string PluginFilePath => Path.Combine(ProjectDirectory, "Plugin", "Script.cs");

    public ReloadedAssemblyTests() : base(nameof(ReloadedAssemblyTests)) { }

    // The plugin builds into its own bin/obj inside the sandbox, which the reuse fingerprint cannot ignore
    protected override bool ReuseSandbox => false;

    protected override string CreateProgramFileContent() {
        return """
        using System.Reflection;
        using System.Runtime.CompilerServices;
        using System.Runtime.Loader;

        var pluginPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Plugin", "bin", "Debug", "net10.0", "Plugin.dll");
        var unloaded = RunAndUnload(pluginPath);
        for (var i = 0; unloaded.IsAlive && i < 100; i++) {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Console.WriteLine($"unloaded: {!unloaded.IsAlive}"); // marker:unloaded
        var second = Load(pluginPath);
        Run(second, 2);
        var third = Load(pluginPath);
        Run(third, 3);
        Console.WriteLine("done"); // marker:done
        GC.KeepAlive(second);
        GC.KeepAlive(third);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference RunAndUnload(string path) {
            var plugin = Load(path);
            Run(plugin, 1);
            var context = AssemblyLoadContext.GetLoadContext(plugin)!;
            context.Unload();
            return new WeakReference(context);
        }
        static Assembly Load(string path) {
            return new AssemblyLoadContext("Plugin", isCollectible: true).LoadFromStream(new MemoryStream(File.ReadAllBytes(path)));
        }
        static void Run(Assembly plugin, int generation) {
            plugin.GetType("Script")!.GetMethod("Run")!.Invoke(null, [generation]);
        }
        """;
    }
    protected override string CreateProjectFileContent() {
        return """
        <Project Sdk="Microsoft.NET.Sdk">
            <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <RollForward>major</RollForward>
            </PropertyGroup>
            <ItemGroup>
                <Compile Remove="Plugin\**" />
                <ProjectReference Include="Plugin\Plugin.csproj" ReferenceOutputAssembly="false" />
            </ItemGroup>
        </Project>
        """;
    }
    protected override void CreateProjectFiles(string projectDirectory) {
        var pluginDirectory = Path.Combine(projectDirectory, "Plugin");
        Directory.CreateDirectory(pluginDirectory);
        File.WriteAllText(Path.Combine(pluginDirectory, "Plugin.csproj"), """
        <Project Sdk="Microsoft.NET.Sdk">
            <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
            </PropertyGroup>
        </Project>
        """);
        File.WriteAllText(Path.Combine(pluginDirectory, "Script.cs"), """
        public static class Script {
            public static int Generation;
            public static void Run(int generation) {
                Generation = generation;
                Console.WriteLine($"generation {generation}"); // marker:run
            }
        }
        """);
    }

    [Test]
    public void SymbolFileCanBeRebuiltDuringTheSessionTest() {
        Launch();
        var line = SetPluginBreakpoint();
        ConfigurationDone();

        var module = WaitForEvent<ModuleEvent>(it => it.Module.Name == "Plugin").Module;
        var stopped = WaitForStopped(StoppedReason.Breakpoint);
        Assert.That(GetTopStackFrame(stopped.ThreadId!.Value).Line, Is.EqualTo(line));
        Assert.That(module.SymbolFilePath, Is.Not.Null);
        // A compiler opens its output this way
        Assert.DoesNotThrow(() => File.Open(module.SymbolFilePath!, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
    }

    [Test]
    public void BreakpointFollowsTheReloadedAssemblyTest() {
        Launch();
        var line = SetPluginBreakpoint();
        SetBreakpoints(GetMarkerLine("marker:unloaded"));
        ConfigurationDone();

        var module = WaitForEvent<ModuleEvent>(it => it.Module.Name == "Plugin").Module;
        WaitForEvent<BreakpointEvent>(it => it.Breakpoint.Verified && it.Breakpoint.Line == line);
        Continue(WaitForStopped(StoppedReason.Breakpoint).ThreadId!.Value);

        var removed = WaitForEvent<ModuleEvent>(it => it.Reason == ModuleEventReason.Removed);
        Assert.That(removed.Module.Id, Is.EqualTo(module.Id));
        var changed = WaitForEvent<BreakpointEvent>();
        Assert.That(changed.Breakpoint.Verified, Is.False);
        Assert.That(changed.Breakpoint.Message, Is.EqualTo(Adapter.Resources.MsgBreakpointUnbound));
        Continue(WaitForStopped(StoppedReason.Breakpoint).ThreadId!.Value);

        WaitForEvent<BreakpointEvent>(it => it.Breakpoint.Verified && it.Breakpoint.Line == line);
        var stopped = WaitForStopped(StoppedReason.Breakpoint);
        Assert.That(GetTopStackFrame(stopped.ThreadId!.Value).Line, Is.EqualTo(line));
        Assert.That(Evaluate("Generation", stopped.ThreadId!.Value).Result, Is.EqualTo("2"));
    }

    [Test]
    public void ExpressionBindsToTheNewestCopyTest() {
        var threadId = LaunchToMarker("marker:done");
        Assert.That(Evaluate("Script.Generation", threadId).Result, Is.EqualTo("3"));
    }

    private int SetPluginBreakpoint() {
        var line = Array.FindIndex(File.ReadAllLines(PluginFilePath), it => it.Contains("marker:run")) + 1;
        Host.SendRequestSync(new SetBreakpointsArguments() {
            Source = new Source() { Path = PluginFilePath },
            Breakpoints = new List<SourceBreakpoint> { new SourceBreakpoint() { Line = line } },
        });
        return line;
    }
}
