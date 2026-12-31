using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.TaskScheduler;

namespace InFox.Services
{
    public enum InstallPromptMode
    {
        None,
        FreshInstall,
        UpgradeAvailable,
        AlreadyInstalled
    }

    public static class SelfInstallerService
    {
        public static string InstallDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "inFaux");

        public static string InstalledExePath =>
            Path.Combine(InstallDir, "inFaux.exe");

        public static string StartMenuShortcutPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Microsoft", "Windows", "Start Menu", "Programs", "inFaux.lnk");

        private const string UninstallRegSubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\inFaux";

        public static string? GetCurrentExecutablePath()
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath))
            {
                try
                {
                    exePath = Process.GetCurrentProcess().MainModule?.FileName;
                }
                catch { }
            }
            return exePath;
        }

        public static bool IsRunningFromInstallDir()
        {
            string? exePath = GetCurrentExecutablePath();
            if (string.IsNullOrEmpty(exePath)) return false;

            try
            {
                return string.Equals(
                    Path.GetFullPath(exePath),
                    Path.GetFullPath(InstalledExePath),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static (InstallPromptMode Mode, string? InstalledVersion, string CurrentVersion) EvaluateLaunchState()
        {
            string currentVer = UpdateService.Instance.GetCurrentVersionString();

            if (IsRunningFromInstallDir())
            {
                return (InstallPromptMode.None, null, currentVer);
            }

            if (!File.Exists(InstalledExePath))
            {
                return (InstallPromptMode.FreshInstall, null, currentVer);
            }

            string installedVer = ReadExeVersion(InstalledExePath);

            if (Version.TryParse(currentVer, out var cur) && Version.TryParse(installedVer, out var inst))
            {
                if (cur > inst)
                {
                    return (InstallPromptMode.UpgradeAvailable, installedVer, currentVer);
                }
            }

            return (InstallPromptMode.AlreadyInstalled, installedVer, currentVer);
        }

        private static string ReadExeVersion(string exePath)
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(exePath);
                string? raw = !string.IsNullOrWhiteSpace(info.ProductVersion)
                    ? info.ProductVersion
                    : info.FileVersion;

                if (!string.IsNullOrWhiteSpace(raw))
                {
                    int plusIdx = raw.IndexOf('+');
                    if (plusIdx > 0) raw = raw.Substring(0, plusIdx);
                    raw = raw.Trim();

                    if (Version.TryParse(raw, out var parsed))
                    {
                        int build = parsed.Build >= 0 ? parsed.Build : 0;
                        return $"{parsed.Major}.{parsed.Minor}.{build}";
                    }
                    return raw;
                }
            }
            catch { }

            return "0.0.0";
        }

        public static bool Install(bool silent, out string error)
        {
            error = string.Empty;

            try
            {
                string? currentExe = GetCurrentExecutablePath();
                if (string.IsNullOrEmpty(currentExe) || !File.Exists(currentExe))
                {
                    error = "Could not determine the path of the running executable.";
                    return false;
                }

                // Stop any other running inFaux / inFox instances so the binary can be overwritten cleanly
                StopOtherInstances();

                Directory.CreateDirectory(InstallDir);

                if (!IsRunningFromInstallDir())
                {
                    bool copied = false;
                    IOException? lastIoEx = null;
                    for (int retry = 0; retry < 15; retry++)
                    {
                        try
                        {
                            File.Copy(currentExe, InstalledExePath, overwrite: true);
                            copied = true;
                            break;
                        }
                        catch (IOException ex)
                        {
                            lastIoEx = ex;
                            Thread.Sleep(250);
                        }
                    }

                    if (!copied)
                    {
                        error = lastIoEx?.Message ?? "Failed to copy inFaux.exe into the install directory (file may be in use).";
                        LoggingService.Instance.Error("SelfInstaller", error, lastIoEx);
                        return false;
                    }
                }

                CreateStartMenuShortcut();
                RegisterUninstallEntry();
                RepairScheduledTaskPathIfPresent();

                LoggingService.Instance.Info("SelfInstaller",
                    $"Successfully installed inFaux v{UpdateService.Instance.GetCurrentVersionString()} to {InstalledExePath} (silent: {silent}).");
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                LoggingService.Instance.Error("SelfInstaller", $"Install failed: {ex.Message}", ex);
                return false;
            }
        }

        public static void LaunchInstalled(bool forceShow = true)
        {
            if (!File.Exists(InstalledExePath)) return;

            Process.Start(new ProcessStartInfo
            {
                FileName = InstalledExePath,
                Arguments = forceShow ? "--show" : string.Empty,
                WorkingDirectory = InstallDir,
                UseShellExecute = true
            });
        }

        public static bool Uninstall(bool silent, out string error)
        {
            error = string.Empty;

            try
            {
                StopOtherInstances();

                // Remove scheduled startup task (current and legacy names)
                try
                {
                    StartupService.SetStartup(false);
                }
                catch { }

                try
                {
                    using var ts = new TaskService();
                    var legacyTask = ts.FindTask("inFox");
                    if (legacyTask != null)
                    {
                        ts.RootFolder.DeleteTask("inFox", false);
                    }
                }
                catch { }

                // Remove Start Menu & Desktop shortcuts
                DeleteFileSafe(StartMenuShortcutPath);

                string legacyStartMenu = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "Microsoft", "Windows", "Start Menu", "Programs", "inFaux.lnk");
                DeleteFileSafe(legacyStartMenu);

                string desktopShortcut = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    "inFaux.lnk");
                DeleteFileSafe(desktopShortcut);

                // Remove Uninstall registry entry immediately so WinGet / Windows sees uninstall completed
                try
                {
                    Registry.CurrentUser.DeleteSubKeyTree(UninstallRegSubKey, throwOnMissingSubKey: false);
                }
                catch (Exception ex)
                {
                    LoggingService.Instance.Warning("SelfInstaller", $"Could not remove Uninstall registry key: {ex.Message}");
                }

                // Best-effort cleanup of non-locked files in InstallDir (skip currently executing binary)
                string? currentExe = GetCurrentExecutablePath();
                string? currentExeFull = !string.IsNullOrEmpty(currentExe) ? Path.GetFullPath(currentExe) : null;

                if (Directory.Exists(InstallDir))
                {
                    foreach (var file in Directory.GetFiles(InstallDir, "*", SearchOption.TopDirectoryOnly))
                    {
                        try
                        {
                            if (currentExeFull != null &&
                                string.Equals(Path.GetFullPath(file), currentExeFull, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                            File.Delete(file);
                        }
                        catch { }
                    }

                    foreach (var dir in Directory.GetDirectories(InstallDir))
                    {
                        try
                        {
                            Directory.Delete(dir, recursive: true);
                        }
                        catch { }
                    }

                    // Spawn detached cleanup command to remove the executable and directory after process exit
                    try
                    {
                        string cmdArgs = $"/c ping 127.0.0.1 -n 2 > nul & del /f /q \"{InstalledExePath}\" & rmdir /s /q \"{InstallDir}\"";
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = "cmd.exe",
                            Arguments = cmdArgs,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            WindowStyle = ProcessWindowStyle.Hidden
                        });
                    }
                    catch (Exception ex)
                    {
                        LoggingService.Instance.Warning("SelfInstaller", $"Could not schedule directory cleanup: {ex.Message}");
                    }
                }

                // User settings in %LOCALAPPDATA%\inFaux\config.json are intentionally preserved
                LoggingService.Instance.Info("SelfInstaller", $"Uninstalled inFaux (silent: {silent}); user config preserved.");
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                LoggingService.Instance.Error("SelfInstaller", $"Uninstall failed: {ex.Message}", ex);
                return false;
            }
        }

        private static void StopOtherInstances()
        {
            int currentPid = Environment.ProcessId;
            foreach (string procName in new[] { "inFaux", "inFox" })
            {
                Process[] procs;
                try
                {
                    procs = Process.GetProcessesByName(procName);
                }
                catch
                {
                    continue;
                }

                foreach (var proc in procs)
                {
                    try
                    {
                        if (proc.Id != currentPid)
                        {
                            proc.Kill();
                            proc.WaitForExit(3000);
                        }
                    }
                    catch { }
                    finally
                    {
                        proc.Dispose();
                    }
                }
            }
        }

        private static void CreateStartMenuShortcut()
        {
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null)
            {
                LoggingService.Instance.Warning("SelfInstaller", "WScript.Shell COM type unavailable; skipping Start Menu shortcut.");
                return;
            }

            string? parentDir = Path.GetDirectoryName(StartMenuShortcutPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell == null) return;

            dynamic shortcut = shell.CreateShortcut(StartMenuShortcutPath);
            shortcut.TargetPath = InstalledExePath;
            shortcut.Arguments = "--show";
            shortcut.WorkingDirectory = InstallDir;
            shortcut.IconLocation = $"{InstalledExePath},0";
            shortcut.Description = "inFaux - Modern Native Hardware Monitor & Open Telemetry Server";
            shortcut.Save();
        }

        private static void RepairScheduledTaskPathIfPresent()
        {
            try
            {
                using var ts = new TaskService();
                var task = ts.FindTask(StartupService.TaskName);
                if (task != null &&
                    task.Definition.Actions.Count > 0 &&
                    task.Definition.Actions[0] is ExecAction execAction &&
                    !string.Equals(execAction.Path, InstalledExePath, StringComparison.OrdinalIgnoreCase))
                {
                    execAction.Path = InstalledExePath;
                    execAction.WorkingDirectory = InstallDir;
                    ts.RootFolder.RegisterTaskDefinition(
                        StartupService.TaskName,
                        task.Definition,
                        TaskCreation.CreateOrUpdate,
                        null,
                        null,
                        TaskLogonType.InteractiveToken);
                    LoggingService.Instance.Info("SelfInstaller", $"Updated existing '{StartupService.TaskName}' scheduled task target to {InstalledExePath}.");
                }
            }
            catch (Exception ex)
            {
                LoggingService.Instance.Warning("SelfInstaller", $"Could not inspect/repair scheduled task path: {ex.Message}");
            }
        }

        private static void RegisterUninstallEntry()
        {
            string version = UpdateService.Instance.GetCurrentVersionString();
            int estimatedSizeKb = 0;
            try
            {
                if (File.Exists(InstalledExePath))
                {
                    estimatedSizeKb = (int)(new FileInfo(InstalledExePath).Length / 1024);
                }
            }
            catch { }

            using var key = Registry.CurrentUser.CreateSubKey(UninstallRegSubKey, writable: true);
            if (key == null) return;

            key.SetValue("DisplayName", "inFaux", RegistryValueKind.String);
            key.SetValue("DisplayVersion", version, RegistryValueKind.String);
            key.SetValue("Publisher", "FoxDen Software", RegistryValueKind.String);
            key.SetValue("DisplayIcon", $"{InstalledExePath},0", RegistryValueKind.String);
            key.SetValue("InstallLocation", InstallDir, RegistryValueKind.String);
            key.SetValue("UninstallString", $"\"{InstalledExePath}\" --uninstall", RegistryValueKind.String);
            key.SetValue("QuietUninstallString", $"\"{InstalledExePath}\" --uninstall --silent", RegistryValueKind.String);
            key.SetValue("URLInfoAbout", "https://github.com/TalviFox/inFaux", RegistryValueKind.String);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            if (estimatedSizeKb > 0)
            {
                key.SetValue("EstimatedSize", estimatedSizeKb, RegistryValueKind.DWord);
            }
        }

        private static void DeleteFileSafe(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch { }
        }
    }
}
