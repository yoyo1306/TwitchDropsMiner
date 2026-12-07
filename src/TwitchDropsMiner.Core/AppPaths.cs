using System.Text;

namespace TwitchDropsMiner.Core;

/// <summary>
/// Resolves application data and configuration paths transparently for both
/// portable folders (writable beside the executable) and Program Files installs
/// (%LOCALAPPDATA%\TwitchDropsMiner, since no elevated component is required).
/// </summary>
public static class AppPaths
{
    public const string AppName = "TwitchDropsMiner";
    public const string DisplayName = "Twitch Drops Miner";
    public const string SettingsFileName = "settings.json";
    public const string SessionFileName = "session.json";
    public const string LegacyCookiesFileName = "cookies.jar";
    public const string LogFileName = "log.txt";
    public const string DumpFileName = "dump.dat";

    private static readonly object InitLock = new();
    private static readonly object LogLock = new();
    private static bool _initialized;
    private static string _dataDir = string.Empty;
    private static bool _isPortable;

    public static string AppDir =>
        AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static string AssetsDir => Path.Combine(AppDir, "Assets");
    public static string IconsDir => Path.Combine(AssetsDir, "icons");
    public static string LangDir => Path.Combine(AssetsDir, "lang");
    public static string AppExePath => Path.Combine(AppDir, "TwitchDropsMiner.exe");

    public static bool IsPortable
    {
        get
        {
            EnsureInitialized();
            return _isPortable;
        }
    }

    public static string DataDir
    {
        get
        {
            EnsureInitialized();
            return _dataDir;
        }
    }

    public static string SettingsPath => Path.Combine(DataDir, SettingsFileName);
    public static string SessionPath => Path.Combine(DataDir, SessionFileName);
    public static string LegacyCookiesPath => Path.Combine(DataDir, LegacyCookiesFileName);
    public static string CacheDir => Path.Combine(DataDir, "cache");
    public static string CacheMappingPath => Path.Combine(CacheDir, "mapping.json");
    public static string LogPath => Path.Combine(DataDir, LogFileName);
    public static string DumpPath => Path.Combine(DataDir, DumpFileName);
    public static string WebView2UserDataDir => Path.Combine(DataDir, "webview2");

    public static void EnsureInitialized()
    {
        if (_initialized) return;
        lock (InitLock)
        {
            if (_initialized) return;

            if (IsUnderProgramFiles(AppDir) || !CanWriteToDirectory(AppDir))
            {
                _dataDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    AppName);
                _isPortable = false;
            }
            else
            {
                _dataDir = AppDir;
                _isPortable = true;
            }

            Directory.CreateDirectory(_dataDir);
            Directory.CreateDirectory(Path.Combine(_dataDir, "cache"));

            if (!_isPortable)
            {
                MigrateDefaultIfMissing(SettingsFileName);
                MigrateDefaultIfMissing(SessionFileName);
                MigrateDefaultIfMissing(LegacyCookiesFileName);
            }

            _initialized = true;
        }
    }

    private static void MigrateDefaultIfMissing(string fileName)
    {
        try
        {
            string target = Path.Combine(_dataDir, fileName);
            if (File.Exists(target)) return;

            string source = Path.Combine(AppDir, fileName);
            if (File.Exists(source))
            {
                File.Copy(source, target, overwrite: false);
            }
        }
        catch
        {
            // Non-fatal: defaults will be created on demand.
        }
    }

    private static bool IsUnderProgramFiles(string path)
    {
        string normalized = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        if (!string.IsNullOrEmpty(pf))
        {
            string normPf = Path.GetFullPath(pf).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (normalized.StartsWith(normPf, StringComparison.OrdinalIgnoreCase)) return true;
        }

        if (!string.IsNullOrEmpty(pf86))
        {
            string normPf86 = Path.GetFullPath(pf86).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (normalized.StartsWith(normPf86, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static bool CanWriteToDirectory(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, $".tdm_write_probe_{Environment.ProcessId}.tmp");
            File.WriteAllText(probe, "ok", Encoding.UTF8);
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void AppendLog(string message, long maxBytes = 2 * 1024 * 1024)
    {
        try
        {
            EnsureInitialized();
            lock (LogLock)
            {
                string path = LogPath;
                if (File.Exists(path) && new FileInfo(path).Length > maxBytes)
                {
                    string old = path + ".old";
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(path, old);
                }

                string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}\t{message}{Environment.NewLine}";
                File.AppendAllText(path, line, new UTF8Encoding(false));
            }
        }
        catch
        {
            // Logging must never crash background or UI flows.
        }
    }
}
