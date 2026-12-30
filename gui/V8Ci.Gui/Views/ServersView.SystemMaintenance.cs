using System.IO;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    private Button SystemMaintenanceButton(string title, string description, Func<Task> command)
    {
        var button = Button(title, command);
        button.SetResourceReference(ContentTemplateProperty, "ServerMaintenanceButtonLabel");
        button.ToolTip = description;
        ToolTipService.SetShowsToolTipOnKeyboardFocus(button, true);
        return button;
    }

    private Task RunSystemMaintenanceAsync(ServerProfile profile, IServerSsh transport,
        CancellationToken ct, bool update) => RunSystemMaintenanceDialogAsync(profile, transport, ct, update,
            () => selected?.Id == profile.Id && ReferenceEquals(ssh, transport));

    internal Task RunSystemMaintenanceDialogAsync(ServerProfile profile, IServerSsh transport,
        CancellationToken ct, bool update, Func<bool> isCurrent)
    {
        if (Window.GetWindow(this) is not { } owner)
            return Task.CompletedTask;
        var panel = new StackPanel { Margin = new Thickness(20) };
        var dialog = new Window
        {
            Owner = owner, Title = "Управление сервером", ShowInTaskbar = false, Content = panel,
            Width = 530, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        dialog.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        dialog.SetResourceReference(ForegroundProperty, "TextBrush");
        var executing = false;
        var previouslyDisabled = new List<Window>();
        dialog.SourceInitialized += (_, _) =>
        {
            if (Application.Current is not { } application)
                return;
            foreach (var window in application.Windows.OfType<Window>().Where(window => window != dialog && window.IsEnabled))
            {
                window.IsEnabled = false;
                previouslyDisabled.Add(window);
            }
        };
        dialog.Closing += (_, e) => e.Cancel = executing;

        void Header(string title)
        {
            panel.Children.Clear();
            panel.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold });
            panel.Children.Add(Text($"{profile.Name} · {profile.Host}"));
        }

        void Result(string message)
        {
            Header("Результат операции");
            panel.Children.Add(Text(message));
            var close = new Button { Content = "Закрыть", IsCancel = true, Margin = new Thickness(0, 12, 0, 0) };
            panel.Children.Add(Buttons(close));
            close.Focus();
        }

        void Prompt(string title, string message, string action, Func<Task> handler)
        {
            Header(title);
            panel.Children.Add(Text(message));
            var cancel = new Button { Content = "Отмена", IsCancel = true, Margin = new Thickness(0, 10, 8, 0) };
            var confirm = new Button { Content = action, Margin = new Thickness(0, 10, 0, 0) };
            confirm.SetResourceReference(ForegroundProperty, "ErrorBrush");
            confirm.Click += async (_, _) => await handler();
            panel.Children.Add(Buttons(cancel, confirm));
            cancel.Focus();
        }

        void AskReboot(bool required) => Prompt(required ? "Требуется перезагрузка сервера" : "Перезагрузить сервер?",
            (required ? "Пакеты установлены. При отмене сервер можно перезагрузить позже.\n\n" : "")
            + "Соединение прервётся. Работающие процессы и сервисы будут остановлены.",
            "Перезагрузить сервер", () => Execute(reboot: true));

        async Task Execute(bool reboot)
        {
            if (executing)
                return;
            executing = true;
            Header(reboot ? "Перезагрузка сервера" : "Обновление пакетов");
            var status = Text("Проверяем состояние сервера…");
            panel.Children.Add(status);
            panel.Children.Add(new ProgressBar { Height = 6, IsIndeterminate = true, Margin = new Thickness(0, 10, 0, 0) });
            var progress = new Progress<MaintenanceProgress>(value => status.Text = value.Stage);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!isCurrent())
                    throw new IOException("Подключение изменилось. Повторите операцию.");
                var current = CurrentProfile(profile);
                if (!CanRebind(current))
                    throw new IOException("На сервере выполняется операция проекта.");
                var maintenance = new ServerMaintenance(transport, current.BinaryPath);
                if (reboot)
                {
                    await maintenance.RebootAsync(progress, ct, current.StateRoot);
                    Result("Новая загрузка сервера и работа Docker подтверждены.");
                }
                else
                {
                    var need = await maintenance.UpdatePackagesAsync(progress, ct, current.StateRoot);
                    if (need == RebootNeed.Required)
                        AskReboot(required: true);
                    else
                        Result(need == RebootNeed.NotRequired ? "Пакеты обновлены. Перезагрузка не требуется."
                            : "Пакеты обновлены. Необходимость перезагрузки определить не удалось.");
                }
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException
                or OperationCanceledException or Renci.SshNet.Common.SshException)
            {
                Result(error is OperationCanceledException ? "Состояние операции не удалось подтвердить." : error.Message);
            }
            finally { executing = false; }
        }

        dialog.Loaded += (_, _) =>
        {
            if (update)
                Prompt("Обновить пакеты на сервере?",
                    "Обновление может занять несколько минут. Возможен кратковременный перезапуск системных служб и Docker. Сервер не перезагрузится без вашего согласия.",
                    "Продолжить", () => Execute(reboot: false));
            else
                AskReboot(required: false);
        };
        try { dialog.ShowDialog(); }
        finally
        {
            foreach (var window in previouslyDisabled)
                window.IsEnabled = true;
        }
        return Task.CompletedTask;
    }
}
