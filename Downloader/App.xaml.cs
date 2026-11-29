using System;
using System.Configuration;
using System.Data;
using System.IO;
using System.Windows;

namespace Downloader
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : System.Windows.Application
    {
        public static string AppTempDirectory { get; private set; }
        private CancellationTokenSource? _ipcServerCts;

        protected override void OnStartup(StartupEventArgs e)
        {
            // Check for Browser Native Messaging Host invocation
            bool isNativeHost = false;
            foreach (var arg in e.Args)
            {
                if (arg.Equals("--native-host", StringComparison.OrdinalIgnoreCase) ||
                    arg.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
                    arg.StartsWith("edge-extension://", StringComparison.OrdinalIgnoreCase) ||
                    arg.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase))
                {
                    isNativeHost = true;
                    break;
                }
                if (arg.Equals("--register-native-host", StringComparison.OrdinalIgnoreCase))
                {
                    UniversalDownloader.Services.NativeMessagingHostService.RegisterNativeHostManifest(Environment.ProcessPath ?? AppContext.BaseDirectory);
                    Environment.Exit(0);
                    return;
                }
            }

            if (isNativeHost)
            {
                // Run headless stdio native messaging host bridge and exit
                UniversalDownloader.Services.NativeMessagingHostService.RunHostStdinBridgeAsync().GetAwaiter().GetResult();
                Environment.Exit(0);
                return;
            }

            base.OnStartup(e);

            // Clean up any RUNASADMIN shims placed by Windows Program Compatibility Assistant
            CleanupAppCompatFlags();

            // Register native host manifest so browser extensions can connect
            try
            {
                UniversalDownloader.Services.NativeMessagingHostService.RegisterNativeHostManifest(Environment.ProcessPath ?? AppContext.BaseDirectory);
            }
            catch { }

            // Start background IPC server for browser extension downloads
            _ipcServerCts = new CancellationTokenSource();
            UniversalDownloader.Services.NativeMessagingHostService.StartIpcServer(req =>
            {
                Dispatcher.Invoke(() =>
                {
                    if (MainWindow is UniversalDownloader.MainWindow mainWin)
                    {
                        mainWin.HandleExternalDownloadRequest(req);
                    }
                });
            }, _ipcServerCts.Token);

            // Generate a compact unique temp folder path for this session (prevents MAX_PATH issues with deep paths)
            string tempPath = Path.GetTempPath();
            AppTempDirectory = Path.Combine(tempPath, $"UD_{Guid.NewGuid().ToString("N").Substring(0, 8)}");

            try
            {
                if (!Directory.Exists(AppTempDirectory))
                {
                    Directory.CreateDirectory(AppTempDirectory);
                }
            }
            catch (Exception ex)
            {
                // Fallback to normal temp if access is denied
                AppTempDirectory = tempPath;
                Console.WriteLine($"Failed to create dedicated temp directory: {ex.Message}");
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                _ipcServerCts?.Cancel();
            }
            catch { }
            try
            {
                if (Directory.Exists(AppTempDirectory) && AppTempDirectory != Path.GetTempPath())
                {
                    Directory.Delete(AppTempDirectory, true);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to cleanup temp directory: {ex.Message}");
            }

            base.OnExit(e);
        }

        private static void CleanupAppCompatFlags()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers", true);
                if (key != null)
                {
                    string[] names = key.GetValueNames();
                    foreach (var name in names)
                    {
                        if (name.IndexOf("Universal Downloader", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            try { key.DeleteValue(name, false); } catch { }
                        }
                    }
                }
            }
            catch { }
        }
    }
}