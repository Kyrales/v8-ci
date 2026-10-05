using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;

namespace V8Ci.Gui.Tests;

public sealed class NativePublishTests
{
    private delegate bool WindowCallback(nint window, nint parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int count);

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task PublishedGuiUsesBundledRuntimeAndCreatesNativeWindow()
    {
        var output = Environment.GetEnvironmentVariable("V8CI_GUI_PUBLISH_DIR") ?? throw new InvalidOperationException("Set V8CI_GUI_PUBLISH_DIR.");
        var reportRoot = Environment.GetEnvironmentVariable("V8CI_GUI_NATIVE_REPORT") ?? throw new InvalidOperationException("Set V8CI_GUI_NATIVE_REPORT to a new evidence directory.");
        Assert.False(Directory.Exists(reportRoot));
        Directory.CreateDirectory(reportRoot);
        var executable = Path.Combine(output, "v8-ci_gui.exe");
        var version = FileVersionInfo.GetVersionInfo(executable).ProductVersion;
        var bundle = Path.GetFullPath(Path.Combine(reportRoot, "bundle"));
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = output };
        start.Environment["DOTNET_ROOT"] = Path.Combine(reportRoot, "absent-runtime");
        start.Environment["DOTNET_ROOT_X64"] = start.Environment["DOTNET_ROOT"];
        start.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = bundle;
        using var process = Process.Start(start)!;
        try
        {
            var title = "";
            nint mainWindow = 0;
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(30) && !process.HasExited)
            {
                EnumWindows((window, _) =>
                {
                    GetWindowThreadProcessId(window, out var owner);
                    if (owner == process.Id)
                    {
                        var text = new StringBuilder(512); GetWindowText(window, text, text.Capacity);
                        if (text.ToString() == $"v8-ci {version}") { title = text.ToString(); mainWindow = window; }
                    }
                    return true;
                }, 0);
                if (title.Length > 0) break;
                await Task.Delay(100);
                process.Refresh();
            }
            Assert.False(process.HasExited, "Published GUI exited before its native window was created.");
            Assert.Equal($"v8-ci {version}", title);
            var nativeRoot = AutomationElement.FromHandle(mainWindow);
            var tabs = nativeRoot.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem)).Cast<AutomationElement>().ToArray();
            Assert.Equal(9, tabs.Length);
            var navigationNames = tabs.Select(tab => tab.Current.Name).ToArray();
            Assert.All(navigationNames, name => Assert.False(string.IsNullOrWhiteSpace(name)));
            Assert.All(tabs, tab => Assert.True(tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out _), "Navigation must expose its selection pattern."));
            var repositoryControl = nativeRoot.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.NameProperty, "Полный путь локального репозитория"));
            Assert.NotNull(repositoryControl);
            Assert.True(repositoryControl.TryGetCurrentPattern(ValuePattern.Pattern, out var repositoryPattern));
            Assert.True(((ValuePattern)repositoryPattern).Current.IsReadOnly);
            if (Environment.GetEnvironmentVariable("V8CI_GUI_NATIVE_PROJECT") is { } project)
            {
                var picker = nativeRoot.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "Недавние проекты"));
                Assert.NotNull(picker);
                ((ExpandCollapsePattern)picker.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
                await Task.Delay(300);
                var label = picker.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, project));
                Assert.NotNull(label);
                var item = TreeWalker.ControlViewWalker.GetParent(label);
                Assert.NotNull(item);
                ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
                ((ExpandCollapsePattern)picker.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Collapse();
                ((SelectionItemPattern)tabs[0].GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
                var selectionDeadline = Stopwatch.StartNew();
                while (!process.HasExited && selectionDeadline.Elapsed < TimeSpan.FromSeconds(20))
                {
                    if (((ValuePattern)repositoryControl.GetCurrentPattern(ValuePattern.Pattern)).Current.Value.Equals(project, StringComparison.OrdinalIgnoreCase)) break;
                    await Task.Delay(100);
                }
                Assert.False(process.HasExited, "GUI crashed while selecting the project.");
                Assert.Equal(project, ((ValuePattern)repositoryControl.GetCurrentPattern(ValuePattern.Pattern)).Current.Value, ignoreCase: true);
                await Task.Delay(2000);
                Assert.False(process.HasExited, "GUI crashed after asynchronous project loading.");
                await File.WriteAllTextAsync(Path.Combine(reportRoot, "selected-project.json"), JsonSerializer.Serialize(new
                { project, executable, selectedRepository = ((ValuePattern)repositoryControl.GetCurrentPattern(ValuePattern.Pattern)).Current.Value,
                    aliveAfterLoading = !process.HasExited }));
            }
            process.Refresh();
            var modules = process.Modules.Cast<ProcessModule>().Select(module => module.FileName).ToArray();
            var graphics = Assert.Single(modules, path => Path.GetFileName(path).Equals("wpfgfx_cor3.dll", StringComparison.OrdinalIgnoreCase));
            Assert.StartsWith(bundle + Path.DirectorySeparatorChar, graphics, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(modules, path => path.Contains("\\dotnet\\shared\\", StringComparison.OrdinalIgnoreCase));
            await File.WriteAllTextAsync(Path.Combine(reportRoot, "native-publish.json"), JsonSerializer.Serialize(new
            { executable, version, title, processId = process.Id, bundledGraphics = graphics, modules, runtimeDiscoveryDisabled = true,
                navigationNames, nativeAutomationProvider = true, repositoryReadOnly = true }));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.CloseMainWindow();
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (TimeoutException) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
            }
        }
    }
}
