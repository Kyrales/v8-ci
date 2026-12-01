using System.IO;
using System.Windows;
using V8Ci.Gui.Storage;

namespace V8Ci.Gui;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        try
        {
            StorageMigration.Migrate(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or YamlDotNet.Core.YamlException)
        {
            MessageBox.Show("Не удалось перенести пользовательские данные v8-ci. Исходные данные сохранены.\n\n" + error.Message,
                "Перенос настроек v8-ci", MessageBoxButton.OK, MessageBoxImage.Error);
            StartupUri = null;
            Shutdown(1);
            return;
        }
        base.OnStartup(e);
    }
}
