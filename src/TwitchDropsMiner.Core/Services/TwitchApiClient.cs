using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TwitchDropsMiner.Core.Models;

namespace TwitchDropsMiner.Core.Services;

public sealed record DeviceCodeResponse(
    string DeviceCode,
    string UserCode,
    Uri VerificationUri,
    int IntervalSeconds,
    DateTimeOffset ExpiresAt);

public sealed record TokenValidationResult(
    bool IsValid,
    long UserId,
    string Login,
    string ClientId);

public sealed class GqlException : Exception
{
    public GqlException(string message) : base(message) { }
}

public sealed class TwitchApiClient : IDisposable
{
    private static readonly Regex InvalidUrlKeyRegex = new("\"url\": ?\".+}\",", RegexOptions.Compiled);
    private static readonly Regex AccessTokenFragmentRegex = new(@"#access_token=([A-Za-z0-9]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly RateLimiter _gqlLimiter = new(capacity: 5, window: TimeSpan.FromSeconds(1));
    private readonly CookieContainer _cookies = new();
    private HttpClient _http;
    private HttpClientHandler _handler;

    public ClientInfo Client { get; }
    public AuthSession Session { get; private set; }
    public bool DebugGql { get; set; }

    public event Action<string, string>? LogMessage;

    public TwitchApiClient(AppSettings settings, AuthSession session, ClientInfo? client = null)
    {
        Client = client ?? Constants.CreateAndroidAppClient();
        Session = session;
        (_handler, _http) = CreateHttpClient(settings);
    }

    public HttpClient Http => _http;

    public void ReconfigureHttp(AppSettings settings)
    {
        var oldHttp = _http;
        var oldHandler = _handler;
        (_handler, _http) = CreateHttpClient(settings);

        // Defer disposal briefly so in-flight requests/image downloads finish without ObjectDisposedException
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            try { oldHttp.Dispose(); } catch { }
            try { oldHandler.Dispose(); } catch { }
        });
    }

    private (HttpClientHandler Handler, HttpClient Client) CreateHttpClient(AppSettings settings)
    {
        int quality = Math.Clamp(settings.ConnectionQuality, 1, 6);
        var handler = new HttpClientHandler
        {
            CookieContainer = _cookies,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            MaxConnectionsPerServer = 50,
            UseProxy = false,
        };

        Uri? proxyUri = settings.GetProxyUri();
        if (proxyUri is not null)
        {
            var proxy = new WebProxy(proxyUri);
            if (!string.IsNullOrEmpty(proxyUri.UserInfo))
            {
                string[] parts = proxyUri.UserInfo.Split(':', 2);
                proxy.Credentials = new NetworkCredential(
                    Uri.UnescapeDataString(parts[0]),
                    parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty);
            }
            handler.Proxy = proxy;
            handler.UseProxy = true;
        }

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10 * quality),
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", Client.UserAgent);
        return (handler, client);
    }

    public string BuildWebViewLoginUrl()
    {
        string clientId = Uri.EscapeDataString(Client.ClientId);
        string redirectParams = Uri.EscapeDataString(
            $"client_id={Client.ClientId}&redirect_uri=https%3A%2F%2Fwww.twitch.tv%2F&response_type=token");
        return $"https://www.twitch.tv/login?client_id={clientId}&redirect_params={redirectParams}";
    }

    public static string? TryExtractAccessTokenFromUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!url.StartsWith("https://www.twitch.tv/", StringComparison.OrdinalIgnoreCase)) return null;
        Match match = AccessTokenFragmentRegex.Match(url);
        return match.Success ? match.Groups[1].Value : null;
    }

    public void SeedSessionCookies()
    {
        try
        {
            Uri baseUri = Client.ClientUrl;
            if (!string.IsNullOrWhiteSpace(Session.DeviceId))
            {
                _cookies.Add(baseUri, new Cookie("unique_id", Session.DeviceId, "/", ".twitch.tv"));
            }
            if (!string.IsNullOrWhiteSpace(Session.AccessToken))
            {
                _cookies.Add(baseUri, new Cookie("auth-token", Session.AccessToken, "/", ".twitch.tv"));
            }
            if (Session.UserId > 0)
            {
                _cookies.Add(baseUri, new Cookie("persistent", Session.UserId.ToString(), "/", ".twitch.tv"));
            }
        }
        catch
        {
            // Ignore malformed cookie values
        }
    }

    public async Task EnsureDeviceAndSessionIdsAsync(CancellationToken ct)
    {
        // Always generate a fresh Client-Session-Id per launch so Twitch GQL never serves a stale session cache
        Session.SessionId = CreateHexNonce(16);

        if (string.IsNullOrWhiteSpace(Session.DeviceId))
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, Client.ClientUrl);
                ApplyBaseHeaders(req, gql: false);
                using HttpResponseMessage resp = await SendWithRetryAsync(req, ct).ConfigureAwait(false);
                CookieCollection cookies = _cookies.GetCookies(Client.ClientUrl);
                Cookie? uniqueId = cookies["unique_id"];
                if (uniqueId is not null && !string.IsNullOrWhiteSpace(uniqueId.Value))
                {
                    Session.DeviceId = uniqueId.Value;
                }
            }
            catch
            {
                // Fallback to generated device ID if Twitch homepage cookie wasn't returned
            }

            if (string.IsNullOrWhiteSpace(Session.DeviceId))
            {
                Session.DeviceId = CreateHexNonce(32);
            }
        }
    }

    public async Task<TokenValidationResult> ValidateTokenAsync(string accessToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return new TokenValidationResult(false, 0, string.Empty, string.Empty);
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, Constants.OAuthValidateEndpoint);
        req.Headers.TryAddWithoutValidation("Authorization", $"OAuth {accessToken}");

        using HttpResponseMessage resp = await SendWithRetryAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            return new TokenValidationResult(false, 0, string.Empty, string.Empty);
        }

        if (!resp.IsSuccessStatusCode)
        {
            return new TokenValidationResult(false, 0, string.Empty, string.Empty);
        }

        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (JsonNode.Parse(body) is not JsonObject obj)
        {
            return new TokenValidationResult(false, 0, string.Empty, string.Empty);
        }

        long userId = DropsCampaign.ParseLong(obj["user_id"]);
        string login = obj["login"]?.GetValue<string>() ?? string.Empty;
        string clientId = obj["client_id"]?.GetValue<string>() ?? string.Empty;
        return new TokenValidationResult(userId > 0, userId, login, clientId);
    }

    public async Task<DeviceCodeResponse> RequestDeviceCodeAsync(ClientInfo deviceClient, CancellationToken ct)
    {
        await EnsureDeviceAndSessionIdsAsync(ct).ConfigureAwait(false);
        using var req = new HttpRequestMessage(HttpMethod.Post, Constants.OAuthDeviceEndpoint);
        ApplyDeviceOAuthHeaders(req, deviceClient);
        req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = deviceClient.ClientId,
            ["scopes"] = string.Empty,
        });

        using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        JsonObject json = JsonNode.Parse(body)!.AsObject();
        string deviceCode = json["device_code"]!.GetValue<string>();
        string userCode = json["user_code"]!.GetValue<string>();
        int interval = Math.Max(3, json["interval"]?.GetValue<int>() ?? 5);
        int expiresIn = json["expires_in"]?.GetValue<int>() ?? 1800;
        Uri verificationUri = new(json["verification_uri"]!.GetValue<string>());

        return new DeviceCodeResponse(
            deviceCode,
            userCode,
            verificationUri,
            interval,
            DateTimeOffset.UtcNow.AddSeconds(expiresIn));
    }

    public async Task<string?> PollDeviceTokenAsync(
        ClientInfo deviceClient,
        DeviceCodeResponse code,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < code.ExpiresAt)
        {
            await Task.Delay(TimeSpan.FromSeconds(code.IntervalSeconds), ct).ConfigureAwait(false);

            using var req = new HttpRequestMessage(HttpMethod.Post, Constants.OAuthTokenEndpoint);
            ApplyDeviceOAuthHeaders(req, deviceClient);
            req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = deviceClient.ClientId,
                ["device_code"] = code.DeviceCode,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            });

            using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.OK)
            {
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                JsonObject json = JsonNode.Parse(body)!.AsObject();
                return json["access_token"]?.GetValue<string>();
            }
        }
        return null;
    }

    public async Task<bool> RevokeTokenAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(Session.AccessToken)) return true;
        try
        {
            string clientId = string.IsNullOrWhiteSpace(Session.ClientId) ? Client.ClientId : Session.ClientId;
            using var req = new HttpRequestMessage(HttpMethod.Post, Constants.OAuthRevokeEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["token"] = Session.AccessToken,
                })
            };
            using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<JsonObject> GqlRequestAsync(JsonObject operation, CancellationToken ct)
    {
        JsonNode result = await GqlRequestCoreAsync(operation, ct).ConfigureAwait(false);
        return result.AsObject();
    }

    public async Task<JsonArray> GqlBatchRequestAsync(IReadOnlyList<JsonObject> operations, CancellationToken ct)
    {
        var arr = new JsonArray();
        foreach (JsonObject op in operations)
        {
            arr.Add(op.DeepClone());
        }
        JsonNode result = await GqlRequestCoreAsync(arr, ct).ConfigureAwait(false);
        return result.AsArray();
    }

    private async Task<JsonNode> GqlRequestCoreAsync(JsonNode payload, CancellationToken ct)
    {
        var backoff = new ExponentialBackoff(maximum: 60.0);
        bool singleRetry = true;
        string jsonPayload = payload.ToJsonString();

        if (DebugGql)
        {
            LogMessage?.Invoke("DEBUG", $"GQL Request: {jsonPayload}");
        }

        while (!ct.IsCancellationRequested)
        {
            string responseText;
            using (await _gqlLimiter.AcquireAsync(ct).ConfigureAwait(false))
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, Constants.GqlEndpoint)
                {
                    Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
                };
                ApplyBaseHeaders(req, gql: true);
                using HttpResponseMessage resp = await SendWithRetryAsync(req, ct).ConfigureAwait(false);
                responseText = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }

            if (DebugGql)
            {
                LogMessage?.Invoke("DEBUG", $"GQL Response: {responseText}");
            }

            JsonNode? parsed = JsonNode.Parse(responseText);
            if (parsed is null)
            {
                throw new GqlException("Empty GQL response");
            }

            IEnumerable<JsonObject> items = parsed is JsonArray arr
                ? arr.OfType<JsonObject>()
                : [parsed.AsObject()];

            bool forceRetry = false;
            double delay = backoff.NextSeconds();

            foreach (JsonObject item in items)
            {
                if (item["errors"] is JsonArray errors && errors.Count > 0)
                {
                    bool handled = false;
                    foreach (JsonNode? errNode in errors)
                    {
                        string? msg = errNode?["message"]?.GetValue<string>();
                        if (string.IsNullOrEmpty(msg)) continue;

                        if (singleRetry && (msg is "service error" or "PersistedQueryNotFound"))
                        {
                            string opName = item["extensions"]?["operationName"]?.GetValue<string>() ?? "unknown";
                            LogMessage?.Invoke("WARN", $"GQL retry ({msg}) pour {opName}");
                            singleRetry = false;
                            delay = Math.Max(delay, 5.0);
                            forceRetry = true;
                            handled = true;
                            break;
                        }
                        if (msg == "server error")
                        {
                            if (parsed is JsonObject && singleRetry)
                            {
                                string opName = item["extensions"]?["operationName"]?.GetValue<string>() ?? "unknown";
                                LogMessage?.Invoke("WARN", $"GQL retry (server error) pour {opName}");
                                singleRetry = false;
                                delay = Math.Max(delay, 2.0);
                                forceRetry = true;
                                handled = true;
                                break;
                            }
                            NullifyErrorPath(item, errNode?["path"] as JsonArray);
                            handled = true;
                            break;
                        }
                        if (msg is "service timeout" or "request cancelled" or "service unavailable" or "context deadline exceeded")
                        {
                            forceRetry = true;
                            handled = true;
                            break;
                        }
                    }

                    if (!handled)
                    {
                        throw new GqlException(errors.ToJsonString());
                    }
                }
                else if (item["error"] is not null)
                {
                    throw new GqlException($"{item["error"]}: {item["message"]}");
                }

                if (forceRetry) break;
            }

            if (!forceRetry)
            {
                return parsed;
            }

            await Task.Delay(TimeSpan.FromSeconds(delay), ct).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        throw new OperationCanceledException();
    }

    public async Task<bool> SendWatchAsync(ChannelInfo channel, CancellationToken ct)
    {
        StreamInfo? stream = channel.Stream;
        if (stream is null) return false;

        Uri? streamUrl = await GetOrFetchStreamUrlAsync(channel, stream, ct).ConfigureAwait(false);
        if (streamUrl is null) return false;

        string chunksBody;
        using (var req = new HttpRequestMessage(HttpMethod.Get, streamUrl))
        {
            req.Headers.ConnectionClose = true;
            using HttpResponseMessage resp = await SendWithRetryAsync(req, ct).ConfigureAwait(false);
            if ((int)resp.StatusCode >= 400)
            {
                stream.StreamUrl = null;
                return false;
            }
            chunksBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }

        chunksBody = InvalidUrlKeyRegex.Replace(chunksBody, string.Empty);
        if (TryDetectJsonError(chunksBody, out string? errorMsg))
        {
            if (!string.IsNullOrEmpty(errorMsg))
            {
                LogMessage?.Invoke("WARN", $"SendWatch erreur: {errorMsg}");
            }
            stream.StreamUrl = null;
            return false;
        }

        var chunkUrls = chunksBody
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (chunkUrls.Count == 0) return false;

        foreach (string chunkUrl in chunkUrls)
        {
            using var headReq = new HttpRequestMessage(HttpMethod.Head, chunkUrl);
            using HttpResponseMessage headResp = await SendWithRetryAsync(headReq, ct).ConfigureAwait(false);
            if (headResp.StatusCode != HttpStatusCode.OK)
            {
                return false;
            }
        }

        return true;
    }

    private async Task<Uri?> GetOrFetchStreamUrlAsync(ChannelInfo channel, StreamInfo stream, CancellationToken ct)
    {
        if (stream.StreamUrl is not null) return stream.StreamUrl;

        JsonObject tokenResp = await GqlRequestAsync(
            Constants.GqlOperations.PlaybackAccessToken(channel.Login), ct).ConfigureAwait(false);
        JsonObject? tokenData = tokenResp["data"]?["streamPlaybackAccessToken"] as JsonObject;
        if (tokenData is null) return null;

        string? tokenValue = tokenData["value"]?.GetValue<string>();
        string? tokenSig = tokenData["signature"]?.GetValue<string>();
        if (string.IsNullOrEmpty(tokenValue) || string.IsNullOrEmpty(tokenSig)) return null;

        string hlsUrl = $"https://usher.ttvnw.net/api/channel/hls/{Uri.EscapeDataString(channel.Login)}.m3u8?sig={Uri.EscapeDataString(tokenSig)}&token={Uri.EscapeDataString(tokenValue)}";
        string qualitiesText;
        using (var req = new HttpRequestMessage(HttpMethod.Get, hlsUrl))
        {
            using HttpResponseMessage resp = await SendWithRetryAsync(req, ct).ConfigureAwait(false);
            qualitiesText = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }

        if (TryDetectJsonError(qualitiesText, out string? errorMsg))
        {
            if (!string.IsNullOrEmpty(errorMsg))
            {
                LogMessage?.Invoke("WARN", $"Stream URL erreur ({channel.Name}): {errorMsg}");
            }
            return null;
        }

        string? lastUrl = qualitiesText
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(line => line.StartsWith("http", StringComparison.OrdinalIgnoreCase));

        if (Uri.TryCreate(lastUrl, UriKind.Absolute, out Uri? parsed))
        {
            stream.StreamUrl = parsed;
            return parsed;
        }
        return null;
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(HttpRequestMessage template, CancellationToken ct)
    {
        var backoff = new ExponentialBackoff(maximum: 180.0);
        while (!ct.IsCancellationRequested)
        {
            double delay = backoff.NextSeconds();
            try
            {
                HttpClient client = _http;
                using HttpRequestMessage clone = await CloneRequestAsync(template, ct).ConfigureAwait(false);
                HttpResponseMessage resp = await client.SendAsync(clone, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
                if ((int)resp.StatusCode < 500)
                {
                    return resp;
                }
                resp.Dispose();
                LogMessage?.Invoke("WARN", $"Twitch indisponible (HTTP {(int)resp.StatusCode}), nouvelle tentative dans {Math.Round(delay)} s...");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or ObjectDisposedException)
            {
                if (backoff.Steps > 1)
                {
                    LogMessage?.Invoke("WARN", $"Connexion impossible ({template.RequestUri?.Host}), nouvelle tentative dans {Math.Round(delay)} s...");
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(delay), ct).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        throw new OperationCanceledException();
    }

    private static async Task<HttpRequestMessage> CloneRequestAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var clone = new HttpRequestMessage(req.Method, req.RequestUri);
        foreach (KeyValuePair<string, IEnumerable<string>> header in req.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        if (req.Content is not null)
        {
            byte[] bytes = await req.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var content = new ByteArrayContent(bytes);
            foreach (KeyValuePair<string, IEnumerable<string>> header in req.Content.Headers)
            {
                content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            clone.Content = content;
        }
        return clone;
    }

    private void ApplyBaseHeaders(HttpRequestMessage req, bool gql)
    {
        string activeClientId = !string.IsNullOrWhiteSpace(Session.ClientId) ? Session.ClientId : Client.ClientId;
        req.Headers.TryAddWithoutValidation("Accept", "*/*");
        req.Headers.TryAddWithoutValidation("Accept-Language", "en-US");
        req.Headers.TryAddWithoutValidation("Pragma", "no-cache");
        req.Headers.TryAddWithoutValidation("Cache-Control", "no-cache, no-store, max-age=0");
        req.Headers.TryAddWithoutValidation("Client-Id", activeClientId);
        req.Headers.TryAddWithoutValidation("User-Agent", Client.UserAgent);
        if (!string.IsNullOrWhiteSpace(Session.SessionId))
        {
            req.Headers.TryAddWithoutValidation("Client-Session-Id", Session.SessionId);
        }
        if (!string.IsNullOrWhiteSpace(Session.DeviceId))
        {
            req.Headers.TryAddWithoutValidation("X-Device-Id", Session.DeviceId);
        }
        if (gql)
        {
            string origin = Client.ClientUrl.ToString().TrimEnd('/');
            req.Headers.TryAddWithoutValidation("Origin", origin);
            req.Headers.TryAddWithoutValidation("Referer", origin + "/");
            req.Headers.TryAddWithoutValidation("Authorization", $"OAuth {Session.AccessToken}");
        }
    }

    private void ApplyDeviceOAuthHeaders(HttpRequestMessage req, ClientInfo deviceClient)
    {
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        req.Headers.TryAddWithoutValidation("Accept-Language", "en-US");
        req.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
        req.Headers.TryAddWithoutValidation("Pragma", "no-cache");
        req.Headers.TryAddWithoutValidation("Client-Id", deviceClient.ClientId);
        req.Headers.TryAddWithoutValidation("Origin", deviceClient.ClientUrl.ToString().TrimEnd('/'));
        req.Headers.TryAddWithoutValidation("Referer", deviceClient.ClientUrl.ToString());
        req.Headers.TryAddWithoutValidation("User-Agent", deviceClient.UserAgent);
        if (!string.IsNullOrWhiteSpace(Session.DeviceId))
        {
            req.Headers.TryAddWithoutValidation("X-Device-Id", Session.DeviceId);
        }
    }

    private static void NullifyErrorPath(JsonObject responseObj, JsonArray? path)
    {
        if (path is null || path.Count == 0 || responseObj["data"] is not JsonObject dataObj) return;
        JsonNode? current = dataObj;
        for (int i = 0; i < path.Count - 1; i++)
        {
            string? key = path[i]?.GetValue<string>();
            if (key is null || current is not JsonObject obj || !obj.TryGetPropertyValue(key, out current))
            {
                return;
            }
        }
        string? lastKey = path[^1]?.GetValue<string>();
        if (lastKey is not null && current is JsonObject targetObj)
        {
            targetObj[lastKey] = null;
        }
    }

    private static bool TryDetectJsonError(string text, out string? error)
    {
        error = null;
        string trimmed = text.TrimStart();
        if (trimmed.Length == 0 || (trimmed[0] != '{' && trimmed[0] != '[')) return false;
        try
        {
            JsonNode? node = JsonNode.Parse(trimmed);
            JsonObject? obj = node as JsonObject ?? (node as JsonArray)?.FirstOrDefault() as JsonObject;
            if (obj is not null && obj["error"] is not null)
            {
                error = obj["error"]?.ToString();
                return true;
            }
            return obj is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string CreateHexNonce(int length)
    {
        const string chars = "0123456789abcdef";
        return string.Create(length, chars, static (span, alphabet) =>
        {
            for (int i = 0; i < span.Length; i++)
            {
                span[i] = alphabet[Random.Shared.Next(alphabet.Length)];
            }
        });
    }

    public void Dispose()
    {
        _gqlLimiter.Dispose();
        _http.Dispose();
        _handler.Dispose();
    }
}
