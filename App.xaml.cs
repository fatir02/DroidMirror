using System.IO;
using System.Windows;

namespace DroidMirror;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, args) =>
        {
            WriteCrash(args.Exception);
            MessageBox.Show(args.Exception.Message, "DroidMirror startup error", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
            Shutdown(1);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception exception) WriteCrash(exception);
        };
        base.OnStartup(e);
    }

    private static void WriteCrash(Exception exception)
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DroidMirror");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "crash.log"), exception.ToString());
        }
        catch { }
    }
}
