using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace GamepadKeyboard.Util
{
    /// <summary>
    /// Autostart ("Run on Windows startup") and elevation helpers.
    /// Autostart uses the Startup shell folder (no registry), elevation uses
    /// ShellExecute "runas" verb. Admin-launch persistence uses a Task Scheduler
    /// logon task registered through the ScheduledTasks module, so no UAC prompt
    /// appears on every login and the task is allowed to start on battery and run
    /// without a time limit.
    /// </summary>
    public static class LaunchUtil
    {
        private const string TaskName = "DevelopmentGamepadKeyboard";

        public static bool IsAdmin()
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }

        public static bool RestartElevated()
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;
            try
            {
                return Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = "--elevated-restart",
                    UseShellExecute = true,
                    Verb = "runas"
                }) != null;
            }
            catch { return false; /* user cancelled UAC */ }
        }

        /// <summary>Starts a fresh copy of this exe from the same path with no
        /// extra arguments — the configuration folder changed and the new
        /// process must resolve it from the pointer file. Returns false when
        /// the process could not be started.</summary>
        public static bool StartNewInstance()
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;
            try
            {
                string? directory = Path.GetDirectoryName(exe);
                return Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    UseShellExecute = true,
                    WorkingDirectory = string.IsNullOrEmpty(directory) ? string.Empty : directory
                }) != null;
            }
            catch { return false; }
        }

        public static void RestartAsUser()
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            try
            {
                // relaunch non-elevated via explorer to shed the admin token
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{exe}\"",
                    UseShellExecute = true
                });
            }
            catch { }
        }

        public static bool StartupShortcutExists()
        {
            string link = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                "Development Gamepad Keyboard.lnk");
            return File.Exists(link);
        }

        public static void CreateStartupShortcut()
        {
            string link = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                "Development Gamepad Keyboard.lnk");
            string exe = Environment.ProcessPath ?? "";
            try
            {
                // PowerShell creates a .lnk without needing IWshRuntimeLibrary COM interop
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -WindowStyle Hidden -Command \"$ws = New-Object -ComObject WScript.Shell; $s = $ws.CreateShortcut('{link}'); $s.TargetPath = '{exe}'; $s.Save()\"",
                    UseShellExecute = true,
                    CreateNoWindow = true
                };
                Process.Start(psi)?.WaitForExit(5000);
            }
            catch { }
        }

        public static void RemoveStartupShortcut()
        {
            string link = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                "Development Gamepad Keyboard.lnk");
            try { File.Delete(link); } catch { }
        }

        /// <summary>
        /// Creates or deletes a highest-privileges scheduled task that launches
        /// the app at logon without a UAC prompt (only meaningful when the app
        /// should start elevated).
        /// </summary>
        public static void SetAdminStartup(bool enabled)
        {
            string exe = Environment.ProcessPath ?? "";
            try
            {
                if (enabled)
                {
                    RegisterAdminStartupTask(exe);
                }
                else
                {
                    Run($"schtasks /Delete /F /TN \"{TaskName}\"");
                }
            }
            catch { }
        }

        /// <summary>
        /// Registers the logon task through the ScheduledTasks module. schtasks.exe cannot clear the
        /// two settings Windows defaults a brand new task to - "start the task only if the computer
        /// is on AC power" and "stop the task if it runs longer than three days" - and both are wrong
        /// for something that has to start on a laptop running on battery and stay up all day.
        /// </summary>
        private static void RegisterAdminStartupTask(string exe)
        {
            string directory = Path.GetDirectoryName(exe) ?? string.Empty;
            StringBuilder script = new StringBuilder();
            script.Append("$ErrorActionPreference='Stop';");
            script.Append("$user=\"$env:USERDOMAIN\\$env:USERNAME\";");
            script.Append("$action=New-ScheduledTaskAction -Execute '").Append(EscapeQuotes(exe));
            script.Append("' -WorkingDirectory '").Append(EscapeQuotes(directory)).Append("';");
            script.Append("$trigger=New-ScheduledTaskTrigger -AtLogOn -User $user;");
            script.Append("$principal=New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest;");
            script.Append("$settings=New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries ");
            script.Append("-ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew;");
            script.Append("Register-ScheduledTask -TaskName '").Append(TaskName);
            script.Append("' -Action $action -Trigger $trigger -Principal $principal -Settings $settings ");
            script.Append("-Description 'Development Gamepad Keyboard' -Force | Out-Null;");

            // -EncodedCommand takes UTF-16LE base64, so quotes, spaces and backslashes in the paths
            // never travel through a command line.
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script.ToString()));
            RunProcess("powershell.exe",
                new string[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded },
                30000);
        }

        private static string EscapeQuotes(string value)
        {
            // Inside a PowerShell single-quoted string only the single quote needs doubling.
            return (value ?? string.Empty).Replace("'", "''");
        }

        private static (string output, int exitCode) RunProcess(string fileName, string[] arguments, int timeoutMilliseconds)
        {
            ProcessStartInfo startInfo = new ProcessStartInfo(fileName);
            startInfo.UseShellExecute = false;
            startInfo.CreateNoWindow = true;
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
            foreach (string argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }
            using Process? process = Process.Start(startInfo);
            if (process == null)
            {
                return (string.Empty, -1);
            }
            // Drain both pipes before waiting: a full stderr buffer deadlocks WaitForExit.
            string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit(timeoutMilliseconds);
            return (output, process.ExitCode);
        }

        public static bool AdminStartupExists()
        {
            var (output, code) = Run($"schtasks /Query /TN \"{TaskName}\"");
            return code == 0;
        }

        private static (string output, int exitCode) Run(string arguments)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c {arguments}",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) return ("", -1);
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(10000);
            return (output, p.ExitCode);
        }
    }
}
