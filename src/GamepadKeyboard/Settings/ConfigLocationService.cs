using System;
using System.Collections.Generic;
using System.IO;

namespace GamepadKeyboard.Settings
{
    /// <summary>
    /// Where the app keeps its files: settings.json, crash.log and the HidHide
    /// recovery journal. A user-chosen folder cannot be stored inside
    /// settings.json — that file lives in the folder it would name — so a small
    /// pointer file in the FIXED default %APPDATA% folder carries it instead.
    /// Resolution order: pointer file (absolute path whose folder exists) →
    /// default folder. Every path build site goes through this type so a move
    /// keeps settings, crash.log and HidHide flowing.
    /// </summary>
    public static class ConfigLocationService
    {
        public const string DefaultFolderName = "DevelopmentGamepadKeyboard";
        public const string PointerFileName = "config-location.txt";
        public const string SettingsFileName = "settings.json";
        public const string CrashLogFileName = "crash.log";

        private static readonly object ResolveLock = new();
        private static string? _currentFolder;

        /// <summary>%APPDATA%\DevelopmentGamepadKeyboard. Always the place the
        /// pointer file lives, so a moved folder stays discoverable.</summary>
        public static string DefaultFolder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            DefaultFolderName);

        public static string PointerFilePath => Path.Combine(DefaultFolder, PointerFileName);

        /// <summary>Folder in use by this process. Never null and never throws:
        /// a missing, relative or unreadable pointer falls back to the default
        /// folder. Resolved once per process — callers restart after a change.</summary>
        public static string CurrentFolder
        {
            get
            {
                lock (ResolveLock)
                {
                    _currentFolder ??= ResolveFolder();
                    return _currentFolder;
                }
            }
        }

        public static string SettingsFilePath => Path.Combine(CurrentFolder, SettingsFileName);

        public static string CrashLogFilePath => Path.Combine(CurrentFolder, CrashLogFileName);

        /// <summary>
        /// Honest pre-flight for a user-picked folder: it must be an absolute
        /// path, must be creatable and must accept a file — proven by writing a
        /// probe file and deleting it again. <paramref name="problem"/> explains
        /// the refusal in the user's words.
        /// </summary>
        public static bool TryPrepareFolder(string folder, out string problem)
        {
            problem = string.Empty;
            if (string.IsNullOrWhiteSpace(folder))
            {
                problem = "No folder was given.";
                return false;
            }
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(folder.Trim());
            }
            catch (Exception ex)
            {
                problem = "The path is not valid: " + ex.Message;
                return false;
            }
            if (!Path.IsPathFullyQualified(fullPath))
            {
                problem = "The path must be absolute (for example D:\\GamepadKeyboard).";
                return false;
            }
            try
            {
                Directory.CreateDirectory(fullPath);
            }
            catch (Exception ex)
            {
                problem = "The folder cannot be created: " + ex.Message;
                return false;
            }
            string probePath = Path.Combine(fullPath, "config-write-probe.tmp");
            try
            {
                File.WriteAllText(probePath, "probe");
                File.Delete(probePath);
            }
            catch (Exception ex)
            {
                problem = "The folder is not writable: " + ex.Message;
                return false;
            }
            return true;
        }

        /// <summary>
        /// Copies one configuration folder into another. settings.json is copied
        /// only when <paramref name="overwriteSettings"/> is true (the caller asks
        /// the user first); every other file is added only when the target does
        /// not already have it, so nothing already kept there is clobbered. The
        /// pointer file is never copied — it belongs to the default folder only.
        /// </summary>
        public static string CopyFolderContents(string sourceFolder, string targetFolder, bool overwriteSettings)
        {
            if (!Directory.Exists(sourceFolder))
            {
                return "no files copied (the old folder " + sourceFolder + " no longer exists)";
            }
            Directory.CreateDirectory(targetFolder);
            int copied = 0;
            int kept = 0;
            List<string> failures = new();
            foreach (string sourcePath in Directory.EnumerateFiles(sourceFolder))
            {
                string name = Path.GetFileName(sourcePath) ?? string.Empty;
                if (name.Length == 0)
                {
                    continue;
                }
                bool isSettings = string.Equals(name, SettingsFileName, StringComparison.OrdinalIgnoreCase);
                if (string.Equals(name, PointerFileName, StringComparison.OrdinalIgnoreCase))
                {
                    // The pointer belongs to the fixed default folder; copying it
                    // would put a stale location file inside the new folder.
                    continue;
                }
                string targetPath = Path.Combine(targetFolder, name);
                if (File.Exists(targetPath) && !(isSettings && overwriteSettings))
                {
                    kept++;
                    continue;
                }
                try
                {
                    File.Copy(sourcePath, targetPath, overwrite: isSettings && overwriteSettings);
                    copied++;
                }
                catch (Exception ex)
                {
                    failures.Add(name + " (" + ex.Message + ")");
                }
            }
            string summary = "migrated " + copied + " file(s), kept " + kept + " existing file(s)";
            if (failures.Count > 0)
            {
                summary += ", FAILED for " + string.Join(", ", failures);
            }
            return summary;
        }

        /// <summary>
        /// Writes the pointer file (default folder = pointer removed) and adopts
        /// the folder for this process. The caller restarts the app afterwards:
        /// paths already handed out — and the in-memory settings — do not follow
        /// a folder change on their own.
        /// </summary>
        public static bool TrySetCurrentFolder(string folder, out string error)
        {
            error = string.Empty;
            lock (ResolveLock)
            {
                try
                {
                    string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
                    Directory.CreateDirectory(DefaultFolder);
                    if (string.Equals(target, Path.TrimEndingDirectorySeparator(DefaultFolder), StringComparison.OrdinalIgnoreCase))
                    {
                        if (File.Exists(PointerFilePath))
                        {
                            File.Delete(PointerFilePath);
                        }
                        _currentFolder = DefaultFolder;
                        return true;
                    }
                    string temporaryPath = PointerFilePath + ".tmp";
                    File.WriteAllText(temporaryPath, target + Environment.NewLine);
                    File.Move(temporaryPath, PointerFilePath, overwrite: true);
                    _currentFolder = target;
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }
        }

        private static string ResolveFolder()
        {
            try
            {
                string pointerPath = PointerFilePath;
                if (File.Exists(pointerPath))
                {
                    string candidate = File.ReadAllText(pointerPath).Trim();
                    if (candidate.Length > 0
                        && Path.IsPathFullyQualified(candidate)
                        && Directory.Exists(candidate))
                    {
                        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
                    }
                }
                Directory.CreateDirectory(DefaultFolder);
            }
            catch
            {
                // Unreadable pointer, or an APPDATA folder that cannot be created:
                // the default path is returned and the caller's real file
                // operation reports the underlying failure.
            }
            return DefaultFolder;
        }
    }
}
