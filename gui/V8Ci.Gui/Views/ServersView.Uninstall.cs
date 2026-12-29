using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Servers;
using static V8Ci.Gui.Servers.ServerUninstallPlan;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    private Task UninstallAsync(ServerProfile profile, IServerSsh transport, CancellationToken ct)
    {
        if (Window.GetWindow(this) is not { } owner)
            return Task.CompletedTask;
        var panel = new StackPanel { Margin = new Thickness(20) };
        var dialog = new Window
        {
            Owner = owner, Title = "Удалить v8-ci с сервера", Width = 680, MaxHeight = SystemParameters.WorkArea.Height,
            SizeToContent = SizeToContent.Height, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        dialog.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        dialog.SetResourceReference(ForegroundProperty, "TextBrush");
        var working = false;
        dialog.Closing += (_, e) => e.Cancel = working;

        void Header(string title)
        {
            panel.Children.Clear();
            panel.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold });
            panel.Children.Add(Text($"{profile.Name} · {profile.Host}"));
        }

        void Progress(string message)
        {
            Header(message);
            panel.Children.Add(new ProgressBar { Height = 6, IsIndeterminate = true, Margin = new Thickness(0, 12, 0, 0) });
        }

        void Message(string title, string text)
        {
            Header(title);
            panel.Children.Add(Text(text));
            var close = new Button { Content = "Закрыть", IsCancel = true, Margin = new Thickness(0, 12, 0, 0) };
            panel.Children.Add(Buttons(close));
            close.Focus();
        }

        void Confirm(string action, Action confirm)
        {
            var cancel = new Button { Content = "Отмена", IsCancel = true, Margin = new Thickness(0, 10, 8, 0) };
            var proceed = new Button { Content = action, Margin = new Thickness(0, 10, 0, 0) };
            proceed.SetResourceReference(ForegroundProperty, "ErrorBrush");
            proceed.Click += (_, _) => confirm();
            panel.Children.Add(Buttons(cancel, proceed));
            cancel.Focus();
        }

        static string Describe(IEnumerable<Resource> items) => string.Join(Environment.NewLine,
            items.Select(item => $"{item.Id}{(item.KeepReason is { } reason ? $" · {reason}" : "")}"));

        var operation = new ServerUninstall(profile, transport);
        async Task ApplyAsync(UninstallPlan approved)
        {
            if (working)
                return;
            working = true;
            Progress("Перепроверяем ресурсы и удаляем подтверждённое…");
            try
            {
                ct.ThrowIfCancellationRequested();
                var current = CurrentProfile(profile);
                if (selected?.Id != profile.Id || !ReferenceEquals(ssh, transport) || !CanRebind(current)
                    || current.BinaryPath != profile.BinaryPath || current.PolicyPath != profile.PolicyPath
                    || current.StateRoot != profile.StateRoot)
                    throw new IOException("Состояние профиля изменилось. Повторите обследование.");
                var result = await operation.ExecuteAsync(approved, ct);
                Message("Результат удаления",
                    (result.Verified ? "Подтверждённое удаление проверено." : "Результат удаления не подтверждён.")
                    + "\n\nОтвет сервера об удалении\n" + string.Join(Environment.NewLine, result.Removed)
                    + "\n\nСохранённые объекты\n" + Describe(result.Preserved)
                    + (result.Issues.Length > 0 ? "\n\n" + string.Join(Environment.NewLine, result.Issues) : ""));
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or JsonException
                or OperationCanceledException or TimeoutException or Renci.SshNet.Common.SshException)
            {
                Message("Удаление не подтверждено", error is OperationCanceledException
                    ? "Соединение прервано. Проверьте ресурсы сервера." : error.Message);
            }
            finally { working = false; }
        }

        dialog.Loaded += async (_, _) =>
        {
            working = true;
            Progress("Проверяем ресурсы v8-ci…");
            try
            {
                var plan = await operation.PreviewAsync(ct);
                if (plan.Blockers.Length > 0 || plan.Remove.Length == 0)
                {
                    Message("Удаление недоступно", string.Join(Environment.NewLine, plan.Blockers)
                        + "\n\nНет подтверждённых объектов для удаления.\n\n" + Describe(plan.Keep));
                    return;
                }
                Header("Удалить подтверждённые ресурсы v8-ci?");
                var warning = Text("Удаление необратимо. В этой версии доступно удаление только подтверждённого образа SonarScanner. Обследование серверных файлов и заданий продолжается.");
                warning.SetResourceReference(ForegroundProperty, "ErrorBrush");
                panel.Children.Add(warning);
                panel.Children.Add(Text("Удаляемые объекты\n" + Describe(plan.Remove)));
                panel.Children.Add(Text("Проверенные пути\n" + string.Join(Environment.NewLine, plan.Source.Roots)));
                panel.Children.Add(Text("Сохраняемые объекты\n" + Describe(plan.Keep)));
                Confirm("Удалить подтверждённое", () =>
                {
                    dialog.Width = 430;
                    Header("Подтвердите удаление");
                    panel.Children.Add(Text("Выбранный образ будет удалён с сервера без возможности отмены."));
                    Confirm("Да, удалить", () => _ = ApplyAsync(plan));
                });
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or JsonException
                or OperationCanceledException or TimeoutException or Renci.SshNet.Common.SshException)
            {
                Message("Удаление недоступно", "Не удалось завершить обследование сервера.");
            }
            finally { working = false; }
        };
        dialog.ShowDialog();
        return Task.CompletedTask;
    }
}
