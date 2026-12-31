using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using InFox.Api;
using InFox.Engine;
using InFox.Services;
using InFox.Tray;
using InFox.Views;

namespace InFox
{
    public partial class App : System.Windows.Application
    {
        private static Mutex? _singleInstanceMutex;
        private MainWindow? _mainWindow;
        private AboutWindow? _aboutWindow;

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        private const int HWND_BROADCAST = 0xFFFF;
        public static readonly uint WM_SHOW_INFAUX = RegisterWindowMessage("inFaux_ShowDashboardMessage");

        private static void WriteCrashLog(string msg)
        {
            try
            {
                string dir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "inFaux");
                System.IO.Directory.CreateDirectory(dir);
                string crashLogPath = System.IO.Path.Combine(dir, "crash.log");
                System.IO.File.AppendAllText(crashLogPath, $"[{DateTime.UtcNow:O}] {msg}\n");
            }
            catch { }
        }

        protected override async void OnStartup(StartupEventArgs e)
        {
            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            {
                var ex = args.ExceptionObject as Exception;
                string msg = $"CRASH (AppDomain): {ex?.ToString() ?? args.ExceptionObject?.ToString()}";
                LoggingService.Instance.Error("Crash", msg);
                WriteCrashLog(msg);
            };

            DispatcherUnhandledException += (s, args) =>
            {
                string msg = $"CRASH (Dispatcher): {args.Exception}";
                LoggingService.Instance.Error("Crash", msg);
                WriteCrashLog(msg);
            };

            TaskScheduler.UnobservedTaskException += (s, args) =>
            {
                string msg = $"CRASH (TaskScheduler): {args.Exception}";
                LoggingService.Instance.Error("Crash", msg);
                WriteCrashLog(msg);
            };

            base.OnStartup(e);

            // 0. Parse CLI flags before single-instance mutex so --install / --uninstall work even while running
            bool isInstall = false;
            bool isUninstall = false;
            bool isSilent = false;
            bool isPortable = false;
            bool isHeadless = false;
            bool hasMinFlag = false;
            bool forceShow = false;
            bool startMinimized = ConfigManager.Instance.Config.MinimizeOnStartup;

            foreach (var arg in e.Args)
            {
                if (arg.Equals("--install", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("/install", StringComparison.OrdinalIgnoreCase))
                {
                    isInstall = true;
                }
                else if (arg.Equals("--uninstall", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("/uninstall", StringComparison.OrdinalIgnoreCase))
                {
                    isUninstall = true;
                }
                else if (arg.Equals("--silent", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("/silent", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("/S", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("-s", StringComparison.OrdinalIgnoreCase))
                {
                    isSilent = true;
                }
                else if (arg.Equals("--portable", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("/portable", StringComparison.OrdinalIgnoreCase))
                {
                    isPortable = true;
                }
                else if (arg.Equals("--headless", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("-h", StringComparison.OrdinalIgnoreCase))
                {
                    isHeadless = true;
                    startMinimized = true;
                }
                else if (arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("-m", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("--tray-only", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("/min", StringComparison.OrdinalIgnoreCase))
                {
                    hasMinFlag = true;
                    startMinimized = true;
                }
                else if (arg.Equals("--show", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("/show", StringComparison.OrdinalIgnoreCase))
                {
                    forceShow = true;
                }
            }

            if (forceShow && !isHeadless)
            {
                startMinimized = false;
            }

            if (isInstall)
            {
                bool ok = SelfInstallerService.Install(isSilent, out string err);
                if (!isSilent)
                {
                    if (ok)
                    {
                        SelfInstallerService.LaunchInstalled();
                    }
                    else
                    {
                        System.Windows.MessageBox.Show(
                            $"Installation failed: {err}",
                            "inFaux Setup",
                            MessageBoxButton.OK,
                            MessageBoxImage.Error);
                    }
                }
                Environment.Exit(ok ? 0 : 1);
                return;
            }

            if (isUninstall)
            {
                if (!isSilent)
                {
                    var confirm = System.Windows.MessageBox.Show(
                        "Uninstall inFaux from this PC?\n\nThis removes the Start Menu shortcut, startup task, and program files (your settings are preserved).",
                        "Uninstall inFaux",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);
                    if (confirm != MessageBoxResult.Yes)
                    {
                        Environment.Exit(0);
                        return;
                    }
                }

                bool ok = SelfInstallerService.Uninstall(isSilent, out string err);
                if (!isSilent && !ok)
                {
                    System.Windows.MessageBox.Show(
                        $"Uninstallation failed: {err}",
                        "Uninstall inFaux",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
                Environment.Exit(ok ? 0 : 1);
                return;
            }

            // 0.5. Initialize Active Fox Theme early so any launch mode dialog matches user styling
            try
            {
                ThemeService.Initialize(ConfigManager.Instance.Config.Theme);
            }
            catch (Exception ex)
            {
                LoggingService.Instance.Warning("Theme", $"Failed to initialize theme: {ex.Message}");
            }

            // 0.6. Launch-mode check when double-clicked outside the install directory
            if (!isPortable && !isHeadless && !hasMinFlag)
            {
                var (mode, installedVer, currentVer) = SelfInstallerService.EvaluateLaunchState();
                if (mode != InstallPromptMode.None)
                {
                    var dlg = new LaunchModeWindow(mode, installedVer, currentVer);
                    dlg.ShowDialog();

                    if (dlg.Choice == LaunchModeChoice.Cancel)
                    {
                        Environment.Exit(0);
                        return;
                    }

                    if (dlg.Choice == LaunchModeChoice.PrimaryAction)
                    {
                        if (mode == InstallPromptMode.AlreadyInstalled)
                        {
                            SelfInstallerService.LaunchInstalled();
                            Environment.Exit(0);
                            return;
                        }

                        bool ok = SelfInstallerService.Install(silent: false, out string err);
                        if (ok)
                        {
                            SelfInstallerService.LaunchInstalled();
                        }
                        else
                        {
                            System.Windows.MessageBox.Show(
                                $"Installation failed: {err}",
                                "inFaux Setup",
                                MessageBoxButton.OK,
                                MessageBoxImage.Error);
                        }
                        Environment.Exit(ok ? 0 : 1);
                        return;
                    }
                    if (dlg.Choice == LaunchModeChoice.RunPortable)
                    {
                        startMinimized = false;
                    }
                }
            }

            // 1. Single-Instance Check
            const string mutexName = @"Local\inFaux_SingleInstance_Mutex";
            _singleInstanceMutex = new Mutex(true, mutexName, out bool createdNew);
            if (!createdNew)
            {
                // Silently summon the existing running instance to the foreground
                PostMessage((IntPtr)HWND_BROADCAST, WM_SHOW_INFAUX, IntPtr.Zero, IntPtr.Zero);
                Shutdown();
                return;
            }

            LoggingService.Instance.Info("App", $"=== Starting inFaux {UpdateService.Instance.GetCurrentVersionString()} (FoxDen Software) ===");

            // 2. Initialize Telemetry Engine
            try
            {
                await TelemetryEngine.Instance.StartAsync();
            }
            catch (Exception ex)
            {
                LoggingService.Instance.Error("App", "Failed to start TelemetryEngine", ex);
            }

            // 3. Start Embedded Open API Server
            try
            {
                await InFoxApiServer.Instance.StartAsync();
            }
            catch (Exception ex)
            {
                LoggingService.Instance.Error("App", "Failed to start API Server", ex);
            }

            // 3.5 Initialize Wireless BTHome BLE Room Sensor Service
            try
            {
                BTHomeBleService.Instance.Initialize();
            }
            catch (Exception ex)
            {
                LoggingService.Instance.Warning("App", $"Failed to initialize BTHome BLE service: {ex.Message}");
            }

            // 4. Initialize System Tray Manager (unless running in pure headless mode)
            if (!isHeadless)
            {
                try
                {
                    TrayManager.Instance.Initialize();
                    TrayManager.Instance.OpenDashboardRequested += ShowDashboard;
                    TrayManager.Instance.AboutRequested += ShowAboutWindow;
                    TrayManager.Instance.ExitRequested += ExitApp;
                }
                catch (Exception ex)
                {
                    LoggingService.Instance.Error("App", "Failed to initialize TrayManager", ex);
                }

                // 5. Create Main Dashboard Window
                _mainWindow = new MainWindow();
                // Ensure HWND exists even when starting minimized to tray so WM_SHOW_INFAUX wakeup always works
                new System.Windows.Interop.WindowInteropHelper(_mainWindow).EnsureHandle();

                if (!startMinimized)
                {
                    _mainWindow.Show();
                }
            }
            else
            {
                LoggingService.Instance.Info("App", "Running in pure headless mode (API server only, UI/Tray suppressed).");
            }

            // 6. Background Update Check (Throttled to 24h)
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(5000); // Wait 5s after startup
                    await UpdateService.Instance.CheckForUpdatesAsync(isManual: false);
                }
                catch { }
            });
        }

        private void ShowDashboard()
        {
            if (_mainWindow == null)
            {
                _mainWindow = new MainWindow();
            }

            _mainWindow.Show();
            if (_mainWindow.WindowState == WindowState.Minimized)
            {
                _mainWindow.WindowState = WindowState.Normal;
            }
            _mainWindow.Activate();
        }

        private void ShowAboutWindow()
        {
            Dispatcher.Invoke(() =>
            {
                if (_aboutWindow != null)
                {
                    if (_aboutWindow.WindowState == WindowState.Minimized)
                    {
                        _aboutWindow.WindowState = WindowState.Normal;
                    }
                    _aboutWindow.Activate();
                    return;
                }

                _aboutWindow = new AboutWindow();
                _aboutWindow.Closed += (s, e) => _aboutWindow = null;
                _aboutWindow.Show();
                _aboutWindow.Activate();
            });
        }

        internal void ExitApp()
        {
            LoggingService.Instance.Info("App", "Shutting down inFaux...");
            try
            {
                TrayManager.Instance.Dispose();
                InFoxApiServer.Instance.Dispose();
                TelemetryEngine.Instance.Dispose();
                _singleInstanceMutex?.ReleaseMutex();
                _singleInstanceMutex?.Dispose();
            }
            catch { }

            _mainWindow?.ExitApplication();
            Environment.Exit(0);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                TrayManager.Instance.Dispose();
                InFoxApiServer.Instance.Dispose();
                TelemetryEngine.Instance.Dispose();
                BTHomeBleService.Instance.Stop();
                _singleInstanceMutex?.ReleaseMutex();
                _singleInstanceMutex?.Dispose();
            }
            catch { }

            base.OnExit(e);
        }
    }
}
