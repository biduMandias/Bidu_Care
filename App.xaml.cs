using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace BiduCare;

public partial class App : Application
{
    private static int _errorShown;

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        Log("app iniciou");
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            Log("criando janela principal");
            var window = new MainWindow();
            Log("janela criada");
            window.Loaded += (_, _) => Log("janela exibida");
            MainWindow = window;
            window.Show();
            Log("janela Show() chamado");
        }
        catch (Exception ex)
        {
            ShowError("Erro ao iniciar o Bidu Care", ex);
            Shutdown(1);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        ShowError("Erro inesperado no Bidu Care", e.Exception);
        e.Handled = true;
    }

    private static void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception
                 ?? new Exception($"Erro desconhecido: {e.ExceptionObject}");
        ShowError("Erro grave no Bidu Care", ex);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        ShowError("Erro em tarefa em segundo plano do Bidu Care", e.Exception);
        e.SetObserved();
    }

    private static void ShowError(string title, Exception ex)
    {
        var path = WriteFile("bidu-care-erro.txt",
            $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} — {title}{Environment.NewLine}{ex}{Environment.NewLine}");
        Log($"ERRO: {title}: {ex.GetType().Name}: {ex.Message} (detalhes em {path})");

        if (Interlocked.Exchange(ref _errorShown, 1) == 1)
            return;

        try
        {
            MessageBox.Show(
                $"Algo deu errado e o Bidu Care não conseguiu continuar normalmente.{Environment.NewLine}{Environment.NewLine}" +
                $"Erro: {ex.Message}{Environment.NewLine}{Environment.NewLine}" +
                $"Os detalhes foram gravados em:{Environment.NewLine}{path}{Environment.NewLine}{Environment.NewLine}" +
                "Manda esse arquivo pra gente olhar.",
                "Bidu Care — erro",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch
        {
            // Se nem a caixa de mensagem abrir, o log já ficou gravado.
        }
    }

    internal static void Log(string message)
    {
        WriteFile("bidu-care-log.txt",
            $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} — {message}{Environment.NewLine}");
    }

    private static string WriteFile(string fileName, string content)
    {
        // Instalado em Program Files, a pasta do exe não é gravável:
        // logs vão pra %LOCALAPPDATA%\BiduCare (com Temp de reserva).
        string dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BiduCare");
        foreach (var dir in new[] { dataDir, AppContext.BaseDirectory, Path.GetTempPath() })
        {
            try
            {
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, fileName);
                File.AppendAllText(path, content);
                return path;
            }
            catch
            {
                // Tenta o próximo local (pasta Temp).
            }
        }
        return fileName;
    }
}
