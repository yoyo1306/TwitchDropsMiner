using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TwitchDropsMiner.Core.Models;

namespace TwitchDropsMiner.Core.Storage;

public static class SettingsStore
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private static readonly object IoLock = new();

    public static AppSettings Load()
    {
        AppPaths.EnsureInitialized();
        string path = AppPaths.SettingsPath;
        string newPath = path + ".new";

        JsonObject? obj = TryParseJsonObject(newPath) ?? TryParseJsonObject(path);
        var settings = new AppSettings();
        if (obj is null)
        {
            settings.Clamp();
            return settings;
        }

        // Supports both modern clean JSON and legacy Python __type format
        settings.Proxy = ReadTypedString(obj["proxy"]) ?? string.Empty;
        settings.Language = ReadTypedString(obj["language"]) ?? Constants.DefaultLanguage;
        settings.DarkMode = ReadBool(obj["dark_mode"], false);
        settings.Theme = ReadTypedString(obj["theme"]) ?? (obj.ContainsKey("dark_mode") ? (settings.DarkMode ? "Dark" : "Light") : "System");
        settings.AutostartTray = ReadBool(obj["autostart_tray"], false);
        settings.MinimizeToTray = ReadBool(obj["minimize_to_tray"], true);
        settings.CloseToTray = ReadBool(obj["close_to_tray"], true);
        settings.ConnectionQuality = ReadInt(obj["connection_quality"], 1);
        settings.TrayNotifications = ReadBool(obj["tray_notifications"], true);
        settings.EnableBadgesEmotes = ReadBool(obj["enable_badges_emotes"], false);
        settings.AvailableDropsCheck = ReadBool(obj["available_drops_check"], false);
        settings.PriorityMode = ReadPriorityMode(obj["priority_mode"]);

        settings.Priority = ReadStringList(obj["priority"]);
        settings.Exclude = new HashSet<string>(ReadStringList(obj["exclude"]), StringComparer.OrdinalIgnoreCase);

        settings.Clamp();
        return settings;
    }

    public static void Save(AppSettings settings)
    {
        AppPaths.EnsureInitialized();
        settings.Clamp();

        var root = new JsonObject
        {
            ["autostart_tray"] = settings.AutostartTray,
            ["available_drops_check"] = settings.AvailableDropsCheck,
            ["close_to_tray"] = settings.CloseToTray,
            ["connection_quality"] = settings.ConnectionQuality,
            ["dark_mode"] = settings.Theme == "Dark" || settings.DarkMode,
            ["enable_badges_emotes"] = settings.EnableBadgesEmotes,
            ["exclude"] = new JsonArray(settings.Exclude.OrderBy(s => s, StringComparer.Ordinal).Select(s => JsonValue.Create(s)).ToArray<JsonNode?>()),
            ["language"] = settings.Language,
            ["minimize_to_tray"] = settings.MinimizeToTray,
            ["priority"] = new JsonArray(settings.Priority.Select(s => JsonValue.Create(s)).ToArray<JsonNode?>()),
            ["priority_mode"] = (int)settings.PriorityMode,
            ["proxy"] = settings.Proxy,
            ["theme"] = settings.Theme,
            ["tray_notifications"] = settings.TrayNotifications,
        };

        lock (IoLock)
        {
            string path = AppPaths.SettingsPath;
            string newPath = path + ".new";
            File.WriteAllText(newPath, root.ToJsonString(WriteOptions), new UTF8Encoding(false));
            File.Move(newPath, path, overwrite: true);
        }
    }

    private static JsonObject? TryParseJsonObject(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadTypedString(JsonNode? node)
    {
        if (node is JsonValue v && v.TryGetValue(out string? s)) return s;
        if (node is JsonObject obj && obj["data"] is JsonValue dv && dv.TryGetValue(out string? ds)) return ds;
        return null;
    }

    private static bool ReadBool(JsonNode? node, bool fallback)
    {
        if (node is JsonValue v && v.TryGetValue(out bool b)) return b;
        return fallback;
    }

    private static int ReadInt(JsonNode? node, int fallback)
    {
        if (node is JsonValue v && v.TryGetValue(out int i)) return i;
        return fallback;
    }

    private static PriorityMode ReadPriorityMode(JsonNode? node)
    {
        int raw = 0;
        if (node is JsonValue v && v.TryGetValue(out int i))
        {
            raw = i;
        }
        else if (node is JsonObject obj && obj["data"] is JsonValue dv && dv.TryGetValue(out int di))
        {
            raw = di;
        }
        return Enum.IsDefined(typeof(PriorityMode), raw) ? (PriorityMode)raw : PriorityMode.PriorityOnly;
    }

    private static List<string> ReadStringList(JsonNode? node)
    {
        JsonArray? arr = node as JsonArray;
        if (arr is null && node is JsonObject obj)
        {
            arr = obj["data"] as JsonArray;
        }
        if (arr is null) return [];

        var list = new List<string>();
        foreach (JsonNode? item in arr)
        {
            if (item is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
            {
                list.Add(s);
            }
        }
        return list;
    }
}

public static class SessionStore
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private static readonly object IoLock = new();

    public static AuthSession Load()
    {
        AppPaths.EnsureInitialized();
        if (!File.Exists(AppPaths.SessionPath))
        {
            return new AuthSession();
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllText(AppPaths.SessionPath, Encoding.UTF8)) is not JsonObject obj)
            {
                return new AuthSession();
            }

            string token = string.Empty;
            string? protectedB64 = obj["access_token_dpapi"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(protectedB64))
            {
                try
                {
                    byte[] encrypted = Convert.FromBase64String(protectedB64);
                    byte[]? plain = DpapiHelper.Unprotect(encrypted);
                    if (plain is not null)
                    {
                        token = Encoding.UTF8.GetString(plain);
                    }
                }
                catch
                {
                    token = string.Empty;
                }
            }
            if (string.IsNullOrEmpty(token))
            {
                token = obj["access_token"]?.GetValue<string>() ?? string.Empty;
            }

            return new AuthSession
            {
                AccessToken = token,
                DeviceId = obj["device_id"]?.GetValue<string>() ?? string.Empty,
                SessionId = obj["session_id"]?.GetValue<string>() ?? string.Empty,
                UserId = obj["user_id"]?.GetValue<long>() ?? 0,
                UserLogin = obj["user_login"]?.GetValue<string>() ?? string.Empty,
                ClientId = obj["client_id"]?.GetValue<string>() ?? string.Empty,
            };
        }
        catch
        {
            return new AuthSession();
        }
    }

    public static void Save(AuthSession session)
    {
        AppPaths.EnsureInitialized();
        var obj = new JsonObject
        {
            ["device_id"] = session.DeviceId,
            ["session_id"] = session.SessionId,
            ["user_id"] = session.UserId,
            ["user_login"] = session.UserLogin,
            ["client_id"] = session.ClientId,
        };

        if (!string.IsNullOrEmpty(session.AccessToken))
        {
            try
            {
                byte[] plain = Encoding.UTF8.GetBytes(session.AccessToken);
                byte[]? encrypted = DpapiHelper.Protect(plain);
                if (encrypted is not null)
                {
                    obj["access_token_dpapi"] = Convert.ToBase64String(encrypted);
                }
                else
                {
                    obj["access_token"] = session.AccessToken;
                }
            }
            catch
            {
                obj["access_token"] = session.AccessToken;
            }
        }

        lock (IoLock)
        {
            string path = AppPaths.SessionPath;
            string newPath = path + ".new";
            File.WriteAllText(newPath, obj.ToJsonString(WriteOptions), new UTF8Encoding(false));
            File.Move(newPath, path, overwrite: true);
        }
    }

    public static void Delete()
    {
        try
        {
            if (File.Exists(AppPaths.SessionPath)) File.Delete(AppPaths.SessionPath);
            if (File.Exists(AppPaths.LegacyCookiesPath)) File.Delete(AppPaths.LegacyCookiesPath);
        }
        catch
        {
            // Ignore IO errors on cleanup
        }
    }
}

internal static class DpapiHelper
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static byte[]? Protect(byte[] plain)
    {
        var input = new DataBlob
        {
            cbData = plain.Length,
            pbData = Marshal.AllocHGlobal(plain.Length),
        };
        try
        {
            Marshal.Copy(plain, 0, input.pbData, plain.Length);
            if (!CryptProtectData(ref input, "TwitchDropsMiner", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out DataBlob output))
            {
                return null;
            }
            try
            {
                byte[] result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally
            {
                if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input.pbData);
        }
    }

    public static byte[]? Unprotect(byte[] encrypted)
    {
        var input = new DataBlob
        {
            cbData = encrypted.Length,
            pbData = Marshal.AllocHGlobal(encrypted.Length),
        };
        try
        {
            Marshal.Copy(encrypted, 0, input.pbData, encrypted.Length);
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out DataBlob output))
            {
                return null;
            }
            try
            {
                byte[] result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally
            {
                if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input.pbData);
        }
    }
}
