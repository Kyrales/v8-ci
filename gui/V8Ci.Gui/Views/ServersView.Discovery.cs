using System.IO;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    private void AppendServerManagement(ServerProfile profile, IServerSsh transport,
        CancellationToken ct, Func<bool> hasUnsavedPaths)
    {
        var discover = Button("Обнаружить существующую установку v8-ci",
            () => DiscoverInstallationAsync(profile, transport, ct, hasUnsavedPaths));
        discover.ToolTip = "Найти v8-ci на сервере и сравнить пути с настройками профиля";
        ToolTipService.SetShowsToolTipOnKeyboardFocus(discover, true);
        var actions = new StackPanel { Margin = new Thickness(24, 4, 0, 0) };
        actions.Children.Add(Buttons(discover));
        actions.Children.Add(Buttons(
            SystemMaintenanceButton("Обновить пакеты на сервере",
                "Установить системные обновления через пакетный менеджер дистрибутивов",
                () => RunSystemMaintenanceAsync(profile, transport, ct, update: true)),
            SystemMaintenanceButton("Перезагрузить сервер",
                "Перезагрузить сервер. Соединение прервётся, работающие процессы будут остановлены.",
                () => RunSystemMaintenanceAsync(profile, transport, ct, update: false))));
        actions.Children.Add(Buttons(SystemMaintenanceButton("Удалить v8-ci с сервера",
            "Проверить, какие ресурсы v8-ci можно удалить с сервера. Docker останется.",
            () => UninstallAsync(profile, transport, ct))));
        ContentPanel.Children.Add(new Expander
        {
            Header = "Управление", Content = actions, Margin = new Thickness(0, 0, 0, 8)
        });
    }

    private async Task DiscoverInstallationAsync(ServerProfile profile, IServerSsh transport,
        CancellationToken ct, Func<bool> hasUnsavedPaths)
    {
        var owner = Window.GetWindow(this);
        if (owner is null)
            return;
        var panel = new StackPanel { Margin = new Thickness(20) };
        var dialog = new Window
        {
            Owner = owner, Title = "Обнаружение установки v8-ci", ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 620, SizeToContent = SizeToContent.Height, MaxHeight = SystemParameters.WorkArea.Height,
            ResizeMode = ResizeMode.NoResize, Content = new ScrollViewer
            {
                Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            }
        };
        dialog.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        dialog.SetResourceReference(ForegroundProperty, "TextBrush");
        var running = false;
        var saved = false;
        dialog.Closing += (_, e) => e.Cancel = running;

        void Progress(string message)
        {
            panel.Children.Clear();
            panel.Children.Add(Text($"{profile.Name} · {profile.Host}"));
            panel.Children.Add(Text(message));
            panel.Children.Add(new ProgressBar { Height = 6, IsIndeterminate = true, Margin = new Thickness(0, 12, 0, 0) });
        }

        void Result(string message)
        {
            panel.Children.Clear();
            panel.Children.Add(Text(message));
            var close = new Button { Content = "Закрыть", IsCancel = true, Margin = new Thickness(0, 12, 0, 0) };
            panel.Children.Add(close);
            close.Focus();
        }

        async Task SaveAsync(ServerInstallationDiscovery.InstallationPaths paths)
        {
            running = true;
            Progress("Повторно проверяем пути установки…");
            try
            {
                if (hasUnsavedPaths() || selected?.Id != profile.Id || !ReferenceEquals(ssh, transport))
                    throw new IOException("Настройки изменились. Сохраните или отмените правки и повторите поиск.");
                var current = CurrentProfile(profile);
                if (current.BinaryPath != profile.BinaryPath || current.StateRoot != profile.StateRoot
                    || current.PolicyPath != profile.PolicyPath)
                    throw new IOException("Пути профиля изменились. Повторите поиск установки.");
                var verified = await ServerInstallationDiscovery.DiscoverAsync(current, transport, ct);
                if (verified.Issues.Length > 0 || !verified.Alternatives.Contains(paths))
                    throw new IOException("Установка изменилась или недоступна. Повторите поиск.");
                ct.ThrowIfCancellationRequested();
                store.SaveDiscoveredPaths(profile, paths);
                var updated = LoadProfiles();
                selected = updated.First(item => item.Id == profile.Id);
                profiles.Clear();
                profiles.AddRange(updated);
                Shell.RefreshConnectedProfile(selected);
                RefreshServerList(selected);
                saved = true;
                Result("Пути установки сохранены в профиле.");
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or TimeoutException
                or Renci.SshNet.Common.SshException)
            {
                Result(error is OperationCanceledException ? "Сохранение прервано." : error.Message);
            }
            finally { running = false; }
        }

        dialog.Loaded += async (_, _) =>
        {
            running = true;
            Progress("Проверяем пути и настройки служб…");
            try
            {
                var found = await ServerInstallationDiscovery.DiscoverAsync(profile, transport, ct);
                if (found.Issues.Length > 0)
                {
                    Result(string.Join(Environment.NewLine, found.Issues));
                    return;
                }
                if (found.Alternatives.Length == 0)
                {
                    if (found.Current is null && found.Notices.Length > 0)
                    {
                        Result(string.Join(Environment.NewLine, found.Notices));
                        return;
                    }
                    Result(found.Current is null ? "Установка v8-ci не найдена в известных путях и службах."
                        : "Установка v8-ci уже настроена.");
                    return;
                }
                panel.Children.Clear();
                panel.Children.Add(Text(found.Current is null ? "Найдена установка v8-ci." : "Найдена ещё одна установка v8-ci."));
                foreach (var notice in found.Notices)
                    panel.Children.Add(Text(notice));
                var choices = new ComboBox
                {
                    ItemsSource = found.Alternatives, DisplayMemberPath = "BinaryPath",
                    SelectedIndex = found.Alternatives.Length == 1 ? 0 : -1,
                    Margin = new Thickness(0, 8, 0, 8)
                };
                var comparison = Text("");
                var save = new Button { Content = "Сохранить пути в профиле" };
                void Describe()
                {
                    if (choices.SelectedItem is not ServerInstallationDiscovery.InstallationPaths paths)
                    {
                        comparison.Text = "Выберите установку.";
                        save.IsEnabled = false;
                        return;
                    }
                    comparison.Text = $"Программа\n{profile.BinaryPath} → {paths.BinaryPath}\n\n"
                        + $"Каталог данных\n{profile.StateRoot} → {paths.StateRoot}\n\n"
                        + $"Политика\n{profile.PolicyPath} → {paths.PolicyPath}\n\n"
                        + "Новые пути будут использовать все проекты этого профиля.";
                    save.IsEnabled = !hasUnsavedPaths();
                }
                choices.SelectionChanged += (_, _) => Describe();
                save.Click += async (_, _) =>
                {
                    if (choices.SelectedItem is ServerInstallationDiscovery.InstallationPaths paths)
                        await SaveAsync(paths);
                };
                var cancel = new Button { Content = "Отмена", IsCancel = true };
                panel.Children.Add(choices);
                panel.Children.Add(comparison);
                panel.Children.Add(Buttons(cancel, save));
                Describe();
                cancel.Focus();
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or TimeoutException
                or Renci.SshNet.Common.SshException)
            {
                Result(error is OperationCanceledException ? "Поиск прерван." : error.Message);
            }
            finally { running = false; }
        };
        dialog.ShowDialog();
        if (saved)
            ShowCard();
    }
}
