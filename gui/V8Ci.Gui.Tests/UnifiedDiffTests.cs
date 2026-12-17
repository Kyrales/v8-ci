using System.Text;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class UnifiedDiffTests
{
    [Fact]
    public async Task CompareWithFileUsesCurrentDiskTextAndTheSameDiffView()
    {
        var root = Directory.CreateTempSubdirectory("v8ci-diff-disk-").FullName;
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(path, "version: 2\nscheduling: { max_parallel: 2 }\n");
            var documents = await DocumentSet.LoadAsync(V8Ci.Gui.Projects.ProjectCatalog.Resolve(root), default);
            documents.SetDraft(path, "version: 2\nscheduling: { max_parallel: 6 }\n");
            await File.WriteAllTextAsync(path, "version: 2\nscheduling: { max_parallel: 4 }\n");
            var comparison = await documents.ReadExternalComparisonAsync(path, default);
            Sta.Run(() =>
            {
                var tabs = UnifiedDiffView.CreateTabs(comparison);
                var tab = Assert.IsType<TabItem>(Assert.Single(tabs.Items));
                var panel = Assert.IsType<DockPanel>(tab.Content);
                var reader = Assert.Single(panel.Children.OfType<RichTextBox>());
                var text = new TextRange(reader.Document.ContentStart, reader.Document.ContentEnd).Text;
                Assert.Contains("- scheduling: { max_parallel: 4 }", text);
                Assert.Contains("+ scheduling: { max_parallel: 6 }", text);
                Assert.DoesNotContain("max_parallel: 2", text);
                var rewrite = Assert.IsType<TabItem>(Assert.Single(
                    UnifiedDiffView.CreateRewriteTabs(documents.Get(path), "version: 2\nscheduling: { max_parallel: 7 }\n").Items));
                var rewriteReader = Assert.Single(Assert.IsType<DockPanel>(rewrite.Content).Children.OfType<RichTextBox>());
                var rewriteText = new TextRange(rewriteReader.Document.ContentStart, rewriteReader.Document.ContentEnd).Text;
                Assert.Contains("- scheduling: { max_parallel: 2 }", rewriteText);
                Assert.Contains("+ scheduling: { max_parallel: 7 }", rewriteText);
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ReplacementsKeepNumbersAndSeparateDistantChanges()
    {
        var old = Enumerable.Range(1, 25).Select(n => $"line {n}").ToArray();
        var next = old.ToList();
        next[2] = "changed";
        next[20] = "replacement";
        next.Insert(3, "inserted");
        var diff = UnifiedDiff.Compare(string.Join('\n', old) + "\n", string.Join('\n', next) + "\n");
        Assert.Equal(2, diff.Count);
        Assert.Equal((1, 6, 1, 7), (diff[0].Before, diff[0].BeforeCount, diff[0].After, diff[0].AfterCount));
        Assert.Equal((18, 7, 19, 7), (diff[1].Before, diff[1].BeforeCount, diff[1].After, diff[1].AfterCount));
        Assert.Equal(new[]
        {
            new DiffLine(3, null, "line 3", true),
            new DiffLine(null, 3, "changed", true),
            new DiffLine(null, 4, "inserted", true)
        }, diff[0].Lines.Where(line => line.Changed));
    }

    [Fact]
    public void HandlesEmptyFilesAndEndOfLineChanges()
    {
        var created = Assert.Single(UnifiedDiff.Compare("", "one\n"));
        Assert.Equal((0, 0, 1, 1), (created.Before, created.BeforeCount, created.After, created.AfterCount));
        var removed = Assert.Single(UnifiedDiff.Compare("one\n", ""));
        Assert.Equal((1, 1, 0, 0), (removed.Before, removed.BeforeCount, removed.After, removed.AfterCount));
        Assert.Empty(UnifiedDiff.Compare("one\r\n", "one\n"));
        var trailing = Assert.Single(UnifiedDiff.Compare("one", "one\n"));
        Assert.Equal(new[] { false, true }, trailing.Lines.Select(line => line.EndsWithNewline));
    }

    [Fact]
    public void ViewPreservesYamlLinesAndMasksLiteralSecrets()
    {
        Sta.Run(() =>
        {
            var file = new ConfigurationDocument("v8ci.yaml", DocumentRole.Orchestrator, Encoding.UTF8.GetBytes("""
                version: 2
                default_pipeline: ci-local
                scheduling:
                  max_parallel: 4
                sonar:
                  token: ${SONAR_TOKEN_OLD}
                infobase:
                  password: legacy-canary
                """));
            file.Draft = file.OriginalText.Replace("max_parallel: 4", "max_parallel: 6")
                .Replace("SONAR_TOKEN_OLD", "SONAR_TOKEN_NEW")
                .Replace("legacy-canary", "${IB_PASSWORD}");
            var env = new ConfigurationDocument(".env", DocumentRole.Environment, Encoding.UTF8.GetBytes("APP_TOKEN=original"));
            env.Draft = "APP_TOKEN=changed";
            var tabs = UnifiedDiffView.CreateTabs([file, env], ["server"]);
            tabs.Resources.MergedDictionaries.Insert(0, new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
            tabs.Resources.MergedDictionaries.Insert(1, new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Controls.xaml", UriKind.Relative) });
            var panel = Assert.IsType<DockPanel>(Assert.IsType<TabItem>(tabs.Items[0]).Content);
            var reader = Assert.Single(panel.Children.OfType<RichTextBox>());
            var text = new TextRange(reader.Document.ContentStart, reader.Document.ContentEnd).Text;
            Assert.Contains("-   max_parallel: 4", text);
            Assert.Contains("+   max_parallel: 6", text);
            Assert.Contains("${SONAR_TOKEN_OLD}", text);
            Assert.Contains("${SONAR_TOKEN_NEW}", text);
            Assert.Contains("${IB_PASSWORD}", text);
            Assert.DoesNotContain("legacy-canary", text);
            Assert.True(reader.IsReadOnly);

            var window = new Window { Content = tabs, Width = 1040, Height = 580, ShowInTaskbar = false };
            window.SetResourceReference(Window.BackgroundProperty, "SurfaceBrush");
            try
            {
                window.Show();
                window.UpdateLayout();
                Assert.True(reader.IsVisible);
                if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } output)
                    RunDesignReviewTests.Capture(tabs, output, "unified-diff", (int)tabs.ActualWidth, 1);
                tabs.SelectedIndex = 1;
                window.UpdateLayout();
                var envPanel = Assert.IsType<DockPanel>(tabs.SelectedContent);
                var notice = Assert.IsType<TextBlock>(Assert.Single(envPanel.Children));
                Assert.True(notice.IsVisible);
                Assert.Equal("Настройки окружения: значения скрыты.", notice.Text);
            }
            finally { window.Close(); }
        });
    }
}
