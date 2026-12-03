using FCatFlasher.Models;
using FCatFlasher.Services;
using System.Windows;

namespace FCatFlasher
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            RegisterCrashHandlers();
            CrashLog.Trace("=== START ===");
            base.OnStartup(e);

            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            var settingsService = new SettingsService();
            AppSettings settings = settingsService.Load();
            var apiService = new ApiService(settings.ApiBaseUrl);
            var localDatabaseService = new LocalDatabaseService();

            localDatabaseService.Initialize();

            var loginWindow = new LoginWindow(
                new AuthenticationService(apiService, localDatabaseService));

            if (loginWindow.ShowDialog() != true || loginWindow.CurrentUser == null)
            {
                Shutdown();
                return;
            }

            var mainWindow = new MainWindow(
                apiService,
                localDatabaseService,
                loginWindow.CurrentUser);

            MainWindow = mainWindow;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            mainWindow.Show();
        }

        /// <summary>
        /// Without these handlers an unhandled exception closed the program without a trace.
        /// Now it goes to %LOCALAPPDATA%\FCatFlasher\crash.log, and an exception on the UI
        /// thread (also from async buttons) is shown instead of closing the program.
        /// A crash inside CubeProgrammer_API.dll cannot be caught: trace.log shows the last call.
        /// </summary>
        private void RegisterCrashHandlers()
        {
            DispatcherUnhandledException += (_, args) =>
            {
                CrashLog.Exception("UI thread", args.Exception);
                args.Handled = true;
                MessageBox.Show(
                    "Неочікувана помилка (програма продовжить роботу):\n\n" + args.Exception.Message +
                    "\n\nДеталі: " + CrashLog.CrashPath,
                    "FCatFlasher", MessageBoxButton.OK, MessageBoxImage.Error);
            };

            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                CrashLog.Exception(
                    args.IsTerminating ? "background thread (terminating)" : "background thread",
                    args.ExceptionObject as Exception);

            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                CrashLog.Exception("unobserved task", args.Exception);
                args.SetObserved();
            };
        }

        protected override void OnExit(ExitEventArgs e)
        {
            CrashLog.Trace($"=== EXIT code {e.ApplicationExitCode} ===");
            base.OnExit(e);
        }
    }
}
