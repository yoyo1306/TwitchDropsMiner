using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TwitchDropsMiner.Core.Storage;

public sealed class ImageCacheService : IDisposable
{
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly SemaphoreSlim _downloadSlots = new(6, 6);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<string?>> _inflight = new(StringComparer.Ordinal);
    private bool _dirty;
    private bool _disposed;

    public ImageCacheService()
    {
        AppPaths.EnsureInitialized();
        LoadMappingAndCleanup();
    }

    private void LoadMappingAndCleanup()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.CacheDir);
            if (!File.Exists(AppPaths.CacheMappingPath)) return;

            if (JsonNode.Parse(File.ReadAllText(AppPaths.CacheMappingPath, Encoding.UTF8)) is not JsonObject obj)
            {
                return;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            var activeFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach ((string key, JsonNode? val) in obj)
            {
                if (val is JsonObject entryObj)
                {
                    string? file = entryObj["file"]?.GetValue<string>();
                    string? expStr = entryObj["expires"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(file)
                        && DateTimeOffset.TryParse(expStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset exp))
                    {
                        if (now < exp && File.Exists(Path.Combine(AppPaths.CacheDir, file)))
                        {
                            _entries[key] = exp;
                            activeFiles.Add(file);
                        }
                        else
                        {
                            _dirty = true;
                        }
                    }
                }
            }

            // Cleanup expired or orphaned files
            foreach (string filePath in Directory.GetFiles(AppPaths.CacheDir))
            {
                string fileName = Path.GetFileName(filePath);
                if (fileName.Equals("mapping.json", StringComparison.OrdinalIgnoreCase)) continue;
                if (!activeFiles.Contains(fileName))
                {
                    try { File.Delete(filePath); } catch { }
                }
            }
        }
        catch
        {
            // Non-fatal
        }
    }

    public Task<string?> GetOrDownloadAsync(string url, HttpClient httpClient, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return Task.FromResult<string?>(null);

        string fileName = ComputeFileName(url);
        string localPath = Path.Combine(AppPaths.CacheDir, fileName);

        if (_entries.ContainsKey(url) && File.Exists(localPath))
        {
            _entries[url] = DateTimeOffset.UtcNow + Constants.ImageCacheLifetime;
            _dirty = true;
            return Task.FromResult<string?>(localPath);
        }

        return _inflight.GetOrAdd(url, _ => DownloadInternalAsync(url, localPath, httpClient, ct));
    }

    private async Task<string?> DownloadInternalAsync(string url, string localPath, HttpClient httpClient, CancellationToken ct)
    {
        bool acquired = false;
        try
        {
            await _downloadSlots.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;

            using HttpResponseMessage resp = await httpClient.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length == 0) return null;

            await _ioLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                Directory.CreateDirectory(AppPaths.CacheDir);
                string tmp = localPath + ".tmp";
                await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
                File.Move(tmp, localPath, overwrite: true);
                _entries[url] = DateTimeOffset.UtcNow + Constants.ImageCacheLifetime;
                _dirty = true;
            }
            finally
            {
                _ioLock.Release();
            }

            return localPath;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (acquired) _downloadSlots.Release();
            _inflight.TryRemove(url, out _);
        }
    }

    public void Save(bool force = false)
    {
        if (!_dirty && !force) return;
        try
        {
            _ioLock.Wait();
            try
            {
                var root = new JsonObject();
                foreach ((string url, DateTimeOffset exp) in _entries)
                {
                    root[url] = new JsonObject
                    {
                        ["file"] = ComputeFileName(url),
                        ["expires"] = exp.ToString("O", CultureInfo.InvariantCulture),
                    };
                }

                string tmp = AppPaths.CacheMappingPath + ".new";
                File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                File.Move(tmp, AppPaths.CacheMappingPath, overwrite: true);
                _dirty = false;
            }
            finally
            {
                _ioLock.Release();
            }
        }
        catch
        {
            // Ignore IO errors on shutdown
        }
    }

    private static string ComputeFileName(string url)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(url));
        string hex = Convert.ToHexString(hash)[..24].ToLowerInvariant();
        string ext = ".png";
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            string urlExt = Path.GetExtension(uri.AbsolutePath);
            if (urlExt is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif")
            {
                ext = urlExt;
            }
        }
        return hex + ext;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ioLock.Dispose();
        _downloadSlots.Dispose();
    }
}
