using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TwitchDropsMiner.Core.Localization;
using TwitchDropsMiner.Core.Models;
using TwitchDropsMiner.Core.Storage;

namespace TwitchDropsMiner.Core.Services;

public sealed record DropDisplaySnapshot(
    TimedDrop? Drop,
    bool StartCountdown,
    bool SubtractOneMinute);

public sealed record DropClaimedNotification(
    string GameName,
    string RewardsText,
    int ClaimedCount,
    int TotalCount);

public sealed class TwitchMinerEngine : IDisposable
{
    private readonly SemaphoreSlim _stateSignal = new(0, int.MaxValue);
    private readonly SemaphoreSlim _watchRestartSignal = new(0, int.MaxValue);
    private readonly SemaphoreSlim _authReadySignal = new(0, int.MaxValue);
    private readonly object _stateLock = new();
    private readonly object _dataLock = new();

    private CancellationTokenSource? _runCts;
    private CancellationTokenSource? _maintenanceCts;
    private Task? _mainLoopTask;
    private Task? _watchLoopTask;

    private MinerState _state = MinerState.Idle;
    private bool _fullCleanup;
    private long? _manualSelectedChannelId;
    private ChannelInfo? _watchingChannel;
    private DateTimeOffset _lastDropProgressAt = DateTimeOffset.MinValue;

    private readonly List<GameInfo> _wantedGames = [];
    private readonly List<DropsCampaign> _inventory = [];
    private readonly Dictionary<string, TimedDrop> _drops = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DropsCampaign> _campaigns = new(StringComparer.Ordinal);
    private readonly List<ChannelInfo> _channelsOrder = [];
    private readonly Dictionary<long, ChannelInfo> _channelsById = [];
    private readonly Queue<DateTimeOffset> _maintenanceTriggers = new();
    private readonly HashSet<string> _discoveredGameNames = new(StringComparer.Ordinal);

    public AppSettings Settings { get; }
    public CliOptions Cli { get; }
    public Translator T { get; }
    public TwitchApiClient Api { get; }
    public PubSubPool WebSockets { get; }
    public ImageCacheService ImageCache { get; }

    public string CurrentStatusText { get; private set; }
    public TrayIconState CurrentTrayState { get; private set; } = TrayIconState.Pickaxe;
    public ChannelInfo? WatchingChannel { get { lock (_dataLock) return _watchingChannel; } }
    public TimedDrop? ActiveDrop { get; private set; }

    public event Action<string>? StatusChanged;
    public event Action<TrayIconState>? TrayIconChanged;
    public event Action<AuthSession, string>? AuthChanged;
    public event Action? LoginRequired;
    public event Action<DropDisplaySnapshot>? DropDisplayChanged;
    public event Action<IReadOnlyList<DropsCampaign>>? InventoryUpdated;
    public event Action<TimedDrop>? DropProgressUpdated;
    public event Action<IReadOnlyList<ChannelInfo>, long?>? ChannelsUpdated;
    public event Action<WebSocketSlotState>? WebSocketSlotChanged;
    public event Action<LogEntry>? LogAdded;
    public event Action<DropClaimedNotification>? DropClaimed;
    public event Action<IReadOnlyCollection<string>>? DiscoveredGamesUpdated;
    public event Action? DumpFinished;

    public TwitchMinerEngine(AppSettings settings, CliOptions cli, Translator translator)
    {
        Settings = settings;
        Cli = cli;
        T = translator;

        AuthSession savedSession = SessionStore.Load();
        Api = new TwitchApiClient(settings, savedSession)
        {
            DebugGql = cli.DebugGql,
        };
        Api.LogMessage += (lvl, msg) => EmitLog(lvl, msg);

        WebSockets = new PubSubPool(() => Api.Session.AccessToken, () => Settings.GetProxyUri())
        {
            DebugWebSocket = cli.DebugWebSocket,
        };
        WebSockets.SlotChanged += slot => WebSocketSlotChanged?.Invoke(slot);
        WebSockets.LogMessage += (lvl, msg) => EmitLog(lvl, msg);

        ImageCache = new ImageCacheService();
        CurrentStatusText = T.Get("gui", "status", "idle");
    }

    public IReadOnlyList<DropsCampaign> GetInventorySnapshot()
    {
        lock (_dataLock) return [.. _inventory];
    }

    public IReadOnlyList<ChannelInfo> GetChannelsSnapshot()
    {
        lock (_dataLock) return [.. _channelsOrder];
    }

    public IReadOnlyCollection<string> GetDiscoveredGamesSnapshot()
    {
        lock (_dataLock) return _discoveredGameNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void Start()
    {
        if (_mainLoopTask is not null && !_mainLoopTask.IsCompleted) return;
        _runCts = new CancellationTokenSource();
        _mainLoopTask = Task.Run(() => RunOuterLoopAsync(_runCts.Token));
    }

    public async Task StopAsync()
    {
        ChangeState(MinerState.Exit);
        if (_runCts is not null)
        {
            try { _runCts.Cancel(); } catch { }
        }
        CancelMaintenance();

        if (_mainLoopTask is not null)
        {
            try { await _mainLoopTask.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false); }
            catch { }
        }

        await ShutdownSessionAsync().ConfigureAwait(false);
        ImageCache.Save(force: true);
        SettingsStore.Save(Settings);
    }

    public void RequestReload()
    {
        if (!Api.Session.IsAuthenticated)
        {
            LoginRequired?.Invoke();
            return;
        }
        ChangeState(MinerState.InventoryFetch);
    }

    public void SwitchToChannel(long channelId)
    {
        lock (_dataLock)
        {
            _manualSelectedChannelId = channelId;
        }
        ChangeState(MinerState.ChannelSwitch);
    }

    public void NotifyMinuteAlmostDoneSignal()
    {
        // Marker helper if UI wants to force sync
    }

    public void ChangeState(MinerState state)
    {
        lock (_stateLock)
        {
            if (_state == MinerState.Exit && state != MinerState.Exit) return;
            _state = state;
        }
        try { _stateSignal.Release(); } catch (SemaphoreFullException) { }
    }

    public async Task<(bool Ok, string Message)> SubmitAccessTokenAsync(string accessToken, string? clientIdHint = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return (false, T.Get("login", "browser", "no_token"));
        }

        await Api.EnsureDeviceAndSessionIdsAsync(ct).ConfigureAwait(false);
        TokenValidationResult validation = await Api.ValidateTokenAsync(accessToken.Trim(), ct).ConfigureAwait(false);
        if (!validation.IsValid)
        {
            return (false, T.Get("login", "browser", "no_token"));
        }

        Api.Session.AccessToken = accessToken.Trim();
        Api.Session.UserId = validation.UserId;
        Api.Session.UserLogin = validation.Login;
        Api.Session.ClientId = !string.IsNullOrWhiteSpace(validation.ClientId)
            ? validation.ClientId
            : (!string.IsNullOrWhiteSpace(clientIdHint) ? clientIdHint : Api.Client.ClientId);

        SessionStore.Save(Api.Session);
        Api.SeedSessionCookies();
        AuthChanged?.Invoke(Api.Session, T.Get("gui", "login", "logged_in"));
        EmitLog("INFO", $"Connecté à Twitch ({Api.Session.UserLogin} · ID {Api.Session.UserId})");

        try { _authReadySignal.Release(); } catch (SemaphoreFullException) { }
        if (Api.Session.IsAuthenticated && _state == MinerState.Idle)
        {
            ChangeState(MinerState.InventoryFetch);
        }
        return (true, string.Empty);
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        EmitLog("INFO", "Révocation du jeton d'authentification Twitch...");
        await Api.RevokeTokenAsync(ct).ConfigureAwait(false);

        Api.Session.AccessToken = string.Empty;
        Api.Session.UserId = 0;
        Api.Session.UserLogin = string.Empty;
        Api.Session.ClientId = string.Empty;
        SessionStore.Delete();

        AuthChanged?.Invoke(Api.Session, T.Get("gui", "login", "logged_out"));
        ChangeState(MinerState.Restart);
    }

    private async Task RunOuterLoopAsync(CancellationToken ct)
    {
        if (Cli.DumpMode)
        {
            try { File.WriteAllText(AppPaths.DumpPath, string.Empty, Encoding.UTF8); } catch { }
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunSessionLoopAsync(ct).ConfigureAwait(false);
                break;
            }
            catch (RestartEngineException)
            {
                await ShutdownSessionAsync().ConfigureAwait(false);
                lock (_stateLock) { _state = MinerState.Idle; }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                SetTrayState(TrayIconState.Error);
                SetStatus(T.Get("gui", "status", "terminated"));
                EmitLog("ERROR", $"Erreur critique : {ex.Message}");
                break;
            }
        }
    }

    private async Task RunSessionLoopAsync(CancellationToken ct)
    {
        await EnsureAuthenticatedAsync(ct).ConfigureAwait(false);

        WebSockets.Start();
        WebSockets.AddTopics(
        [
            new PubSubTopic(Constants.WsTopics.UserDrops(Api.Session.UserId), ProcessDropsAsync),
            new PubSubTopic(Constants.WsTopics.UserNotifications(Api.Session.UserId), ProcessNotificationsAsync),
        ]);

        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _watchLoopTask = Task.Run(() => WatchLoopAsync(watchCts.Token), watchCts.Token);

        ChangeState(MinerState.InventoryFetch);

        while (!ct.IsCancellationRequested)
        {
            MinerState state;
            lock (_stateLock) { state = _state; }

            switch (state)
            {
                case MinerState.Idle:
                    if (Cli.DumpMode)
                    {
                        DumpFinished?.Invoke();
                        return;
                    }
                    SetTrayState(TrayIconState.Idle);
                    SetStatus(T.Get("gui", "status", "idle"));
                    StopWatching();
                    await _stateSignal.WaitAsync(ct).ConfigureAwait(false);
                    break;

                case MinerState.InventoryFetch:
                    SetTrayState(TrayIconState.Maintenance);
                    WebSockets.Start();
                    await FetchInventoryAsync(ct).ConfigureAwait(false);
                    ImageCache.Save();
                    SettingsStore.Save(Settings);
                    ChangeState(MinerState.GamesUpdate);
                    break;

                case MinerState.GamesUpdate:
                    await HandleGamesUpdateAsync(ct).ConfigureAwait(false);
                    break;

                case MinerState.ChannelsCleanup:
                    HandleChannelsCleanup();
                    break;

                case MinerState.ChannelsFetch:
                    await HandleChannelsFetchAsync(ct).ConfigureAwait(false);
                    break;

                case MinerState.ChannelSwitch:
                    if (Cli.DumpMode)
                    {
                        DumpFinished?.Invoke();
                        return;
                    }
                    HandleChannelSwitch();
                    lock (_stateLock)
                    {
                        if (_state == MinerState.ChannelSwitch)
                        {
                            // Wait for next event
                        }
                    }
                    if (GetCurrentState() == MinerState.ChannelSwitch)
                    {
                        await _stateSignal.WaitAsync(ct).ConfigureAwait(false);
                    }
                    break;

                case MinerState.Restart:
                    watchCts.Cancel();
                    if (_watchLoopTask is not null)
                    {
                        try { await _watchLoopTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
                    }
                    throw new RestartEngineException();

                case MinerState.Exit:
                    SetTrayState(TrayIconState.Pickaxe);
                    SetStatus(T.Get("gui", "status", "exiting"));
                    watchCts.Cancel();
                    if (_watchLoopTask is not null)
                    {
                        try { await _watchLoopTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
                    }
                    return;
            }
        }
    }

    private MinerState GetCurrentState()
    {
        lock (_stateLock) return _state;
    }

    private async Task EnsureAuthenticatedAsync(CancellationToken ct)
    {
        AuthChanged?.Invoke(Api.Session, T.Get("gui", "login", "logging_in"));
        await Api.EnsureDeviceAndSessionIdsAsync(ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(Api.Session.AccessToken))
        {
            EmitLog("INFO", "Vérification de la session Twitch enregistrée...");
            TokenValidationResult validation = await Api.ValidateTokenAsync(Api.Session.AccessToken, ct).ConfigureAwait(false);
            if (validation.IsValid)
            {
                Api.Session.UserId = validation.UserId;
                Api.Session.UserLogin = validation.Login;
                if (!string.IsNullOrWhiteSpace(validation.ClientId))
                {
                    Api.Session.ClientId = validation.ClientId;
                }
                SessionStore.Save(Api.Session);
                Api.SeedSessionCookies();
                AuthChanged?.Invoke(Api.Session, T.Get("gui", "login", "logged_in"));
                EmitLog("INFO", $"Session restaurée : {Api.Session.UserLogin} (ID {Api.Session.UserId})");
                return;
            }

            EmitLog("WARN", "La session enregistrée a expiré. Nouvelle connexion requise.");
            Api.Session.AccessToken = string.Empty;
            Api.Session.UserId = 0;
            SessionStore.Delete();
        }

        SetTrayState(TrayIconState.Idle);
        SetStatus(T.Get("gui", "login", "required"));
        AuthChanged?.Invoke(Api.Session, T.Get("gui", "login", "required"));
        EmitLog("INFO", T.Get("gui", "login", "request"));
        LoginRequired?.Invoke();

        while (!Api.Session.IsAuthenticated && !ct.IsCancellationRequested)
        {
            await _authReadySignal.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task FetchInventoryAsync(CancellationToken ct)
    {
        SetStatus(T.Get("gui", "status", "fetching_inventory"));

        JsonObject? invObj = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            JsonObject invResp = await Api.GqlRequestAsync(Constants.GqlOperations.Inventory(), ct).ConfigureAwait(false);
            invObj = invResp["data"]?["currentUser"]?["inventory"] as JsonObject;
            if (invObj is not null) break;
            if (attempt < 2)
            {
                EmitLog("WARN", "Réponse Inventaire Twitch vide, nouvelle tentative...");
                await Task.Delay(TimeSpan.FromSeconds(1.5 * (attempt + 1)), ct).ConfigureAwait(false);
            }
        }

        JsonArray ongoingArr = invObj?["dropCampaignsInProgress"] as JsonArray ?? [];
        JsonArray gameEventDrops = invObj?["gameEventDrops"] as JsonArray ?? [];

        var claimedBenefits = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (JsonNode? node in gameEventDrops)
        {
            if (node is JsonObject bObj)
            {
                string? bid = bObj["id"]?.GetValue<string>();
                string? awardedAt = bObj["lastAwardedAt"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(bid))
                {
                    DateTimeOffset dt = TimedDrop.ParseUtc(awardedAt);
                    if (!claimedBenefits.TryGetValue(bid, out DateTimeOffset prev) || dt > prev)
                    {
                        claimedBenefits[bid] = dt;
                    }
                }
            }
        }

        var inventoryData = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (JsonNode? node in ongoingArr)
        {
            if (node is JsonObject cObj)
            {
                string? cid = cObj["id"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(cid))
                {
                    inventoryData[cid] = (JsonObject)cObj.DeepClone();
                }
            }
        }

        JsonArray? availArr = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            JsonObject campResp = await Api.GqlRequestAsync(Constants.GqlOperations.Campaigns(), ct).ConfigureAwait(false);
            availArr = campResp["data"]?["currentUser"]?["dropCampaigns"] as JsonArray;
            if (availArr is not null) break;
            if (attempt < 2)
            {
                EmitLog("WARN", "Liste des campagnes Twitch vide, nouvelle tentative...");
                await Task.Delay(TimeSpan.FromSeconds(1.5 * (attempt + 1)), ct).ConfigureAwait(false);
            }
        }
        availArr ??= [];

        var availableCampaigns = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (JsonNode? node in availArr)
        {
            if (node is JsonObject cObj)
            {
                string? cid = cObj["id"]?.GetValue<string>();
                string? status = cObj["status"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(cid) && status is "ACTIVE" or "UPCOMING")
                {
                    availableCampaigns[cid] = (JsonObject)cObj.DeepClone();
                }
            }
        }

        SetStatus(T.Get("gui", "status", "fetching_campaigns"));
        var chunks = availableCampaigns.ToList().Chunk(20).ToList();
        using var batchThrottle = new SemaphoreSlim(2, 2);
        var detailTasks = chunks.Select(async chunk =>
        {
            await batchThrottle.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await FetchCampaignDetailsChunkAsync(chunk, ct).ConfigureAwait(false);
            }
            finally
            {
                batchThrottle.Release();
            }
        }).ToList();
        Dictionary<string, JsonObject>[] chunkResults = await Task.WhenAll(detailTasks).ConfigureAwait(false);

        foreach (Dictionary<string, JsonObject> chunkDict in chunkResults)
        {
            foreach ((string cid, JsonObject mergedCamp) in chunkDict)
            {
                if (inventoryData.TryGetValue(cid, out JsonObject? existing))
                {
                    inventoryData[cid] = DeepMerge(existing, mergedCamp);
                }
                else
                {
                    inventoryData[cid] = mergedCamp;
                }
            }
        }

        // Remove campaigns with null game
        foreach (string cid in inventoryData.Keys.Where(k => inventoryData[k]["game"] is null).ToList())
        {
            inventoryData.Remove(cid);
        }

        if (Cli.DumpMode)
        {
            WriteDumpFile(inventoryData, gameEventDrops);
        }

        var campaigns = inventoryData.Values
            .Select(cObj => new DropsCampaign(cObj, claimedBenefits, () => Settings.EnableBadgesEmotes))
            .OrderByDescending(c => c.Eligible)
            .ThenBy(c => c.Upcoming ? c.StartsAt : c.EndsAt)
            .ThenByDescending(c => c.Active)
            .ToList();

        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset nextHour = now.AddHours(1);
        var switchTriggers = new HashSet<DateTimeOffset>();

        lock (_dataLock)
        {
            _drops.Clear();
            _campaigns.Clear();
            _inventory.Clear();
            _maintenanceTriggers.Clear();

            foreach (DropsCampaign campaign in campaigns)
            {
                _inventory.Add(campaign);
                _campaigns[campaign.Id] = campaign;
                _discoveredGameNames.Add(campaign.Game.Name);

                foreach (TimedDrop drop in campaign.Drops)
                {
                    _drops[drop.Id] = drop;
                }

                if (campaign.CanEarnWithin(nextHour))
                {
                    foreach (DateTimeOffset trig in campaign.TimeTriggers)
                    {
                        if (trig > now) switchTriggers.Add(trig);
                    }
                }
            }

            foreach (DateTimeOffset trig in switchTriggers.OrderBy(t => t))
            {
                _maintenanceTriggers.Enqueue(trig);
            }
        }

        EmitLog("INFO", $"Inventaire synchronisé : {campaigns.Count} campagnes ({ongoingArr.Count} en cours, {claimedBenefits.Count} récompenses récupérées).");
        DiscoveredGamesUpdated?.Invoke(GetDiscoveredGamesSnapshot());
        InventoryUpdated?.Invoke(GetInventorySnapshot());
        RestartMaintenanceTask(ct);
    }

    private async Task<Dictionary<string, JsonObject>> FetchCampaignDetailsChunkAsync(
        KeyValuePair<string, JsonObject>[] chunk,
        CancellationToken ct)
    {
        var fetched = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        List<string> pendingIds = chunk.Select(kv => kv.Key).ToList();

        for (int attempt = 0; attempt < 3 && pendingIds.Count > 0; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(1.0 * attempt), ct).ConfigureAwait(false);
            }

            var ops = pendingIds
                .Select(cid => Constants.GqlOperations.CampaignDetails(Api.Session.UserId, cid))
                .ToList();

            JsonArray responses = await Api.GqlBatchRequestAsync(ops, ct).ConfigureAwait(false);
            foreach (JsonNode? respNode in responses)
            {
                if (respNode?["data"]?["user"]?["dropCampaign"] is JsonObject campObj)
                {
                    string? id = campObj["id"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(id))
                    {
                        fetched[id] = (JsonObject)campObj.DeepClone();
                    }
                }
            }

            pendingIds = pendingIds.Where(id => !fetched.ContainsKey(id)).ToList();
        }

        var merged = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach ((string cid, JsonObject baseObj) in chunk)
        {
            if (fetched.TryGetValue(cid, out JsonObject? detailObj))
            {
                merged[cid] = DeepMerge(baseObj, detailObj);
            }
            else
            {
                merged[cid] = (JsonObject)baseObj.DeepClone();
            }
        }
        return merged;
    }

    private async Task HandleGamesUpdateAsync(CancellationToken ct)
    {
        List<TimedDrop> claimable = [];
        lock (_dataLock)
        {
            foreach (DropsCampaign campaign in _inventory)
            {
                if (!campaign.Upcoming)
                {
                    claimable.AddRange(campaign.Drops.Where(d => d.CanClaim));
                }
            }
        }

        bool claimedAny = false;
        foreach (TimedDrop drop in claimable)
        {
            if (await ClaimDropAsync(drop, ct).ConfigureAwait(false))
            {
                claimedAny = true;
            }
        }
        if (claimedAny)
        {
            InventoryUpdated?.Invoke(GetInventorySnapshot());
        }

        lock (_dataLock)
        {
            _wantedGames.Clear();
            PriorityMode mode = Settings.PriorityMode;
            bool priorityOnly = mode == PriorityMode.PriorityOnly;
            DateTimeOffset nextHour = DateTimeOffset.UtcNow.AddHours(1);

            IEnumerable<DropsCampaign> ordered = _inventory;
            if (!priorityOnly)
            {
                ordered = mode switch
                {
                    PriorityMode.EndingSoonest => ordered.OrderBy(c => c.EndsAt),
                    PriorityMode.LowAvailabilityFirst => ordered.OrderBy(c => c.Availability),
                    _ => ordered,
                };
            }

            ordered = ordered.OrderBy(c =>
            {
                int idx = Settings.Priority.FindIndex(p => p.Equals(c.Game.Name, StringComparison.OrdinalIgnoreCase));
                return idx >= 0 ? idx : int.MaxValue;
            });

            foreach (DropsCampaign campaign in ordered)
            {
                GameInfo game = campaign.Game;
                if (!_wantedGames.Contains(game)
                    && !Settings.Exclude.Contains(game.Name)
                    && (!priorityOnly || Settings.Priority.Contains(game.Name, StringComparer.OrdinalIgnoreCase))
                    && campaign.CanEarnWithin(nextHour))
                {
                    _wantedGames.Add(game);
                }
            }
        }

        _fullCleanup = true;
        RestartWatchingTimer();
        ChangeState(MinerState.ChannelsCleanup);
    }

    private void HandleChannelsCleanup()
    {
        SetStatus(T.Get("gui", "status", "cleanup"));
        List<ChannelInfo> toRemove;
        bool hasWantedGames;

        lock (_dataLock)
        {
            hasWantedGames = _wantedGames.Count > 0;
            if (!hasWantedGames || _fullCleanup)
            {
                toRemove = [.. _channelsOrder];
            }
            else
            {
                toRemove = _channelsOrder
                    .Where(ch => !ch.AclBased && (ch.Offline || ch.Game is null || !_wantedGames.Contains(ch.Game)))
                    .ToList();
            }
            _fullCleanup = false;
        }

        if (toRemove.Count > 0)
        {
            var topicsToRemove = new List<string>(toRemove.Count * 2);
            foreach (ChannelInfo ch in toRemove)
            {
                topicsToRemove.Add(Constants.WsTopics.ChannelStreamState(ch.Id));
                topicsToRemove.Add(Constants.WsTopics.ChannelStreamUpdate(ch.Id));
            }
            WebSockets.RemoveTopics(topicsToRemove);

            lock (_dataLock)
            {
                foreach (ChannelInfo ch in toRemove)
                {
                    ch.CancelPendingOnline();
                    _channelsById.Remove(ch.Id);
                    _channelsOrder.Remove(ch);
                }
            }
            EmitChannelsUpdated();
        }

        if (hasWantedGames)
        {
            ChangeState(MinerState.ChannelsFetch);
        }
        else
        {
            EmitLog("INFO", T.Get("status", "no_campaign"));
            ChangeState(MinerState.Idle);
        }
    }

    private async Task HandleChannelsFetchAsync(CancellationToken ct)
    {
        SetStatus(T.Get("gui", "status", "gathering"));

        var existingChannels = new HashSet<ChannelInfo>();
        var noAclGames = new HashSet<GameInfo>();
        var aclChannels = new HashSet<ChannelInfo>();

        lock (_dataLock)
        {
            foreach (ChannelInfo ch in _channelsOrder) existingChannels.Add(ch);
            _channelsOrder.Clear();
            _channelsById.Clear();

            DateTimeOffset nextHour = DateTimeOffset.UtcNow.AddHours(1);
            foreach (DropsCampaign campaign in _inventory)
            {
                if (_wantedGames.Contains(campaign.Game) && campaign.CanEarnWithin(nextHour))
                {
                    if (campaign.AllowedChannels.Count > 0)
                    {
                        foreach (ChannelInfo aclCh in campaign.AllowedChannels) aclChannels.Add(aclCh);
                    }
                    else
                    {
                        noAclGames.Add(campaign.Game);
                    }
                }
            }
        }

        aclChannels.ExceptWith(existingChannels);
        if (aclChannels.Count > 0)
        {
            try
            {
                await BulkCheckOnlineAsync(aclChannels, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                EmitLog("WARN", $"Impossible de vérifier les chaînes ACL : {ex.Message}");
            }
        }

        var newChannels = new HashSet<ChannelInfo>(existingChannels);
        newChannels.UnionWith(aclChannels);

        foreach (GameInfo game in noAclGames)
        {
            try
            {
                List<ChannelInfo> live = await GetLiveStreamsAsync(game, limit: 20, dropsEnabled: true, ct).ConfigureAwait(false);
                newChannels.UnionWith(live);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                EmitLog("WARN", $"Impossible de lister les streams pour « {game.Name} » : {ex.Message}");
            }
        }

        List<ChannelInfo> ordered = newChannels
            .OrderBy(GetChannelPriority)
            .ThenByDescending(ch => ch.AclBased)
            .ThenByDescending(ch => ch.Viewers ?? -1)
            .ToList();

        List<ChannelInfo> trimmed = ordered.Skip(Constants.MaxChannels).ToList();
        ordered = ordered.Take(Constants.MaxChannels).ToList();

        if (trimmed.Count > 0)
        {
            var topics = trimmed.SelectMany(ch => new[]
            {
                Constants.WsTopics.ChannelStreamState(ch.Id),
                Constants.WsTopics.ChannelStreamUpdate(ch.Id),
            });
            WebSockets.RemoveTopics(topics);
        }

        var topicsToAdd = new List<PubSubTopic>(ordered.Count * 2);
        lock (_dataLock)
        {
            foreach (ChannelInfo ch in ordered)
            {
                _channelsById[ch.Id] = ch;
                _channelsOrder.Add(ch);
                long cid = ch.Id;
                topicsToAdd.Add(new PubSubTopic(Constants.WsTopics.ChannelStreamState(cid), msg => ProcessStreamStateAsync(cid, msg)));
                topicsToAdd.Add(new PubSubTopic(Constants.WsTopics.ChannelStreamUpdate(cid), msg => ProcessStreamUpdateAsync(cid, msg)));
            }
        }

        WebSockets.AddTopics(topicsToAdd);
        EmitChannelsUpdated();

        ChannelInfo? currentWatch = WatchingChannel;
        if (currentWatch is not null)
        {
            ChannelInfo? relinked;
            lock (_dataLock) { _channelsById.TryGetValue(currentWatch.Id, out relinked); }
            if (relinked is not null && CanWatch(relinked))
            {
                WatchChannel(relinked, updateStatus: false);
            }
            else
            {
                StopWatching();
            }
        }

        // Pre-display active drop
        foreach (ChannelInfo ch in ordered)
        {
            if (CanWatch(ch))
            {
                DropsCampaign? activeCamp = GetActiveCampaign(ch);
                TimedDrop? firstDrop = activeCamp?.FirstDrop;
                if (firstDrop is not null)
                {
                    DisplayDrop(firstDrop, startCountdown: false, subtractOneMinute: true);
                }
                break;
            }
        }

        ChangeState(MinerState.ChannelSwitch);
    }

    private void HandleChannelSwitch()
    {
        SetStatus(T.Get("gui", "status", "switching"));

        ChannelInfo? newWatching = null;
        ChannelInfo? selected = null;
        ChannelInfo? currentWatching;

        lock (_dataLock)
        {
            if (_manualSelectedChannelId.HasValue)
            {
                _channelsById.TryGetValue(_manualSelectedChannelId.Value, out selected);
                _manualSelectedChannelId = null;
            }
            currentWatching = _watchingChannel;
        }

        if (selected is not null && CanWatch(selected))
        {
            newWatching = selected;
        }
        else
        {
            List<ChannelInfo> snapshot = GetChannelsSnapshot()
                .OrderBy(GetChannelPriority)
                .ToList();
            foreach (ChannelInfo ch in snapshot)
            {
                if (ShouldSwitch(ch))
                {
                    newWatching = ch;
                    break;
                }
            }
        }

        if (newWatching is not null)
        {
            WatchChannel(newWatching, updateStatus: true);
        }
        else if (currentWatching is not null && CanWatch(currentWatching))
        {
            SetStatus(T.Format(["status", "watching"], ("channel", currentWatching.Name)));
        }
        else
        {
            EmitLog("INFO", T.Get("status", "no_channel"));
            ChangeState(MinerState.Idle);
        }
    }

    private async Task WatchLoopAsync(CancellationToken ct)
    {
        long lastSyncedChannelId = 0;

        while (!ct.IsCancellationRequested)
        {
            ChannelInfo? channel = WatchingChannel;
            if (channel is null)
            {
                lastSyncedChannelId = 0;
                await Task.Delay(500, ct).ConfigureAwait(false);
                continue;
            }

            if (!channel.Online)
            {
                lastSyncedChannelId = 0;
                StopWatching();
                continue;
            }

            // Immediately sync live drop progress on launch or channel switch (bypasses Twitch's cached Inventory GQL)
            if (channel.Id != lastSyncedChannelId)
            {
                lastSyncedChannelId = channel.Id;
                await SyncCurrentDropSessionAsync(channel, ct).ConfigureAwait(false);
            }

            DateTimeOffset started = DateTimeOffset.UtcNow;
            bool ok = false;
            try
            {
                ok = await Api.SendWatchAsync(channel, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                EmitLog("WARN", $"Erreur watch ({channel.Name}) : {ex.Message}");
            }

            if (!ok && Cli.Verbosity >= 3)
            {
                EmitLog("DEBUG", $"Requête watch échouée pour {channel.Name}");
            }

            TimeSpan elapsed = DateTimeOffset.UtcNow - started;
            TimeSpan wait15 = TimeSpan.FromSeconds(15) - elapsed;
            if (wait15 > TimeSpan.Zero)
            {
                await Task.Delay(wait15, ct).ConfigureAwait(false);
            }

            // If no progress update received in the last ~50 seconds, query GQL fallback or bump minutes
            if ((DateTimeOffset.UtcNow - _lastDropProgressAt).TotalSeconds >= 50)
            {
                bool handled = await SyncCurrentDropSessionAsync(channel, ct).ConfigureAwait(false);

                if (!handled)
                {
                    DropsCampaign? activeCampaign = GetActiveCampaign(channel);
                    if (activeCampaign is not null)
                    {
                        bool hitLimit = activeCampaign.BumpMinutes(channel);
                        _lastDropProgressAt = DateTimeOffset.UtcNow;
                        foreach (TimedDrop d in activeCampaign.Drops)
                        {
                            DropProgressUpdated?.Invoke(d);
                        }
                        if (activeCampaign.FirstDrop is { } fd)
                        {
                            DisplayDrop(fd, startCountdown: true, subtractOneMinute: false);
                        }
                        if (hitLimit)
                        {
                            EmitLog("WARN", $"Progression sans retour Twitch sur « {activeCampaign.Name} », changement de chaîne...");
                            ChangeState(MinerState.ChannelSwitch);
                        }
                    }
                }
            }

            TimeSpan totalElapsed = DateTimeOffset.UtcNow - started;
            TimeSpan remaining = Constants.WatchInterval - totalElapsed;
            if (remaining > TimeSpan.Zero)
            {
                try
                {
                    await _watchRestartSignal.WaitAsync(remaining, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private async Task<bool> SyncCurrentDropSessionAsync(ChannelInfo channel, CancellationToken ct)
    {
        try
        {
            JsonObject ctx = await Api.GqlRequestAsync(Constants.GqlOperations.CurrentDrop(channel.Id), ct).ConfigureAwait(false);
            if (ctx["data"]?["currentUser"]?["dropCurrentSession"] is JsonObject dropData)
            {
                string? dropId = dropData["dropID"]?.GetValue<string>();
                int curMins = dropData["currentMinutesWatched"]?.GetValue<int>() ?? 0;
                TimedDrop? gqlDrop = null;
                if (!string.IsNullOrEmpty(dropId))
                {
                    lock (_dataLock) { _drops.TryGetValue(dropId, out gqlDrop); }
                }

                if (gqlDrop is not null && gqlDrop.CanEarn(channel))
                {
                    gqlDrop.UpdateMinutes(curMins);
                    _lastDropProgressAt = DateTimeOffset.UtcNow;
                    foreach (TimedDrop d in gqlDrop.Campaign.Drops)
                    {
                        DropProgressUpdated?.Invoke(d);
                    }
                    if (gqlDrop.Campaign.FirstDrop is { } fd)
                    {
                        DisplayDrop(fd, startCountdown: true, subtractOneMinute: false);
                    }
                    if (curMins >= gqlDrop.RequiredMinutes && !gqlDrop.IsClaimed)
                    {
                        ChangeState(MinerState.InventoryFetch);
                    }
                    return true;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fall through to local bump
        }
        return false;
    }

    private void RestartMaintenanceTask(CancellationToken parentCt)
    {
        CancelMaintenance();
        _maintenanceCts = CancellationTokenSource.CreateLinkedTokenSource(parentCt);
        CancellationToken mntCt = _maintenanceCts.Token;

        _ = Task.Run(async () =>
        {
            DateTimeOffset nextPeriod = DateTimeOffset.UtcNow.AddHours(1);
            try
            {
                while (!mntCt.IsCancellationRequested)
                {
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    if (now >= nextPeriod) break;

                    DateTimeOffset nextTrigger = nextPeriod;
                    lock (_dataLock)
                    {
                        while (_maintenanceTriggers.Count > 0 && _maintenanceTriggers.Peek() <= nextTrigger)
                        {
                            nextTrigger = _maintenanceTriggers.Dequeue();
                        }
                    }

                    TimeSpan delay = nextTrigger - now;
                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay, mntCt).ConfigureAwait(false);
                    }

                    if (DateTimeOffset.UtcNow >= nextPeriod) break;

                    if (nextTrigger != nextPeriod)
                    {
                        ChangeState(MinerState.ChannelsCleanup);
                    }
                }

                if (!mntCt.IsCancellationRequested)
                {
                    ChangeState(MinerState.InventoryFetch);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on reload/shutdown
            }
        }, mntCt);
    }

    private void CancelMaintenance()
    {
        if (_maintenanceCts is not null)
        {
            try { _maintenanceCts.Cancel(); } catch { }
            _maintenanceCts.Dispose();
            _maintenanceCts = null;
        }
    }

    private async Task ProcessStreamStateAsync(long channelId, JsonObject message)
    {
        ChannelInfo? channel;
        lock (_dataLock) { _channelsById.TryGetValue(channelId, out channel); }
        if (channel is null) return;

        string? type = message["type"]?.GetValue<string>();
        switch (type)
        {
            case "viewcount":
                if (!channel.Online)
                {
                    ScheduleOnlineCheck(channel);
                }
                else if (channel.Stream is not null)
                {
                    int newViewers = message["viewers"]?.GetValue<int>() ?? channel.Stream.Viewers;
                    if (newViewers != channel.Stream.Viewers)
                    {
                        channel.Stream.Viewers = newViewers;
                        EmitChannelsUpdated();
                    }
                }
                break;

            case "stream-down":
                SetChannelOffline(channel);
                break;

            case "stream-up":
                ScheduleOnlineCheck(channel);
                break;

            case "commercial":
                break;
        }

        await Task.CompletedTask;
    }

    private Task ProcessStreamUpdateAsync(long channelId, JsonObject message)
    {
        ChannelInfo? channel;
        lock (_dataLock) { _channelsById.TryGetValue(channelId, out channel); }
        if (channel is not null)
        {
            ScheduleOnlineCheck(channel);
        }
        return Task.CompletedTask;
    }

    private void ScheduleOnlineCheck(ChannelInfo channel)
    {
        if (channel.PendingOnline) return;
        channel.PendingOnline = true;
        var cts = new CancellationTokenSource();
        channel.PendingOnlineCts = cts;
        EmitChannelsUpdated();

        CancellationToken rootCt = _runCts?.Token ?? CancellationToken.None;
        _ = Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, rootCt);
            try
            {
                await Task.Delay(Constants.OnlineDelay, linked.Token).ConfigureAwait(false);
                channel.PendingOnline = false;
                StreamInfo? oldStream = channel.Stream;
                StreamInfo? newStream = await FetchChannelStreamAsync(channel, linked.Token).ConfigureAwait(false);
                channel.Stream = newStream;
                OnChannelUpdated(channel, oldStream, newStream);
            }
            catch (OperationCanceledException)
            {
                // Cancelled when offline or cleaned up
            }
            catch
            {
                channel.PendingOnline = false;
            }
        });
    }

    private void SetChannelOffline(ChannelInfo channel)
    {
        bool changed = channel.PendingOnline;
        channel.CancelPendingOnline();
        if (channel.Online)
        {
            StreamInfo? oldStream = channel.Stream;
            channel.Stream = null;
            OnChannelUpdated(channel, oldStream, null);
            return;
        }
        if (changed)
        {
            EmitChannelsUpdated();
        }
    }

    private void OnChannelUpdated(ChannelInfo channel, StreamInfo? before, StreamInfo? after)
    {
        if (before is null)
        {
            if (after is not null && ShouldSwitch(channel))
            {
                EmitLog("INFO", T.Format(["status", "goes_online"], ("channel", channel.Name)));
                WatchChannel(channel, updateStatus: true);
            }
        }
        else
        {
            ChannelInfo? watching = WatchingChannel;
            if (watching is not null && watching.Equals(channel))
            {
                if (!CanWatch(channel))
                {
                    if (after is null)
                    {
                        EmitLog("INFO", T.Format(["status", "goes_offline"], ("channel", channel.Name)));
                    }
                    else
                    {
                        EmitLog("INFO", $"{channel.Name} n'est plus éligible aux drops, changement de chaîne...");
                    }
                    ChangeState(MinerState.ChannelSwitch);
                }
            }
            else if (after is not null && ShouldSwitch(channel))
            {
                WatchChannel(channel, updateStatus: true);
            }
        }

        EmitChannelsUpdated();
    }

    private async Task ProcessDropsAsync(JsonObject message)
    {
        string? msgType = message["type"]?.GetValue<string>();
        if (msgType is not ("drop-progress" or "drop-claim")) return;

        JsonObject? data = message["data"] as JsonObject;
        string? dropId = data?["drop_id"]?.GetValue<string>();
        if (string.IsNullOrEmpty(dropId)) return;

        TimedDrop? drop;
        lock (_dataLock) { _drops.TryGetValue(dropId, out drop); }
        ChannelInfo? watching = WatchingChannel;
        CancellationToken ct = _runCts?.Token ?? CancellationToken.None;

        if (msgType == "drop-claim")
        {
            if (drop is null) return;
            string? claimId = data?["drop_instance_id"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(claimId))
            {
                drop.ClaimId = claimId;
            }

            DropsCampaign campaign = drop.Campaign;
            await ClaimDropAsync(drop, ct).ConfigureAwait(false);
            DisplayDrop(drop, startCountdown: true, subtractOneMinute: false);

            await Task.Delay(TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
            if (watching is not null)
            {
                for (int attempt = 0; attempt < 8; attempt++)
                {
                    try
                    {
                        JsonObject ctx = await Api.GqlRequestAsync(Constants.GqlOperations.CurrentDrop(watching.Id), ct).ConfigureAwait(false);
                        JsonObject? current = ctx["data"]?["currentUser"]?["dropCurrentSession"] as JsonObject;
                        if (current is null || current["dropID"]?.GetValue<string>() != drop.Id)
                        {
                            break;
                        }
                    }
                    catch { break; }
                    await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                }
            }

            if (campaign.CanEarn(watching))
            {
                RestartWatchingTimer();
            }
            else
            {
                ChangeState(MinerState.InventoryFetch);
            }
            return;
        }

        // drop-progress
        if (drop is not null && drop.CanEarn(watching))
        {
            int curMin = data?["current_progress_min"]?.GetValue<int>() ?? drop.RealCurrentMinutes;
            drop.UpdateMinutes(curMin);
            _lastDropProgressAt = DateTimeOffset.UtcNow;
            foreach (TimedDrop d in drop.Campaign.Drops)
            {
                DropProgressUpdated?.Invoke(d);
            }
            if (drop.Campaign.FirstDrop is { } fd)
            {
                DisplayDrop(fd, startCountdown: true, subtractOneMinute: false);
            }
        }
    }

    private async Task ProcessNotificationsAsync(JsonObject message)
    {
        if (message["type"]?.GetValue<string>() != "create-notification") return;
        JsonObject? notif = message["data"]?["notification"] as JsonObject;
        string? notifType = notif?["type"]?.GetValue<string>();
        string? notifId = notif?["id"]?.GetValue<string>();

        if (notifType is "user_drop_reward_reminder_notification" or "quests_viewer_reward_campaign_earned_emote")
        {
            ChangeState(MinerState.InventoryFetch);
            if (!string.IsNullOrEmpty(notifId))
            {
                try
                {
                    await Api.GqlRequestAsync(
                        Constants.GqlOperations.NotificationsDelete(notifId),
                        _runCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }
        }
    }

    private async Task<bool> ClaimDropAsync(TimedDrop drop, CancellationToken ct)
    {
        if (drop.IsClaimed) return true;
        if (!drop.CanClaim || string.IsNullOrEmpty(drop.ClaimId)) return false;

        try
        {
            JsonObject resp = await Api.GqlRequestAsync(Constants.GqlOperations.ClaimDrop(drop.ClaimId), ct).ConfigureAwait(false);
            JsonObject? data = resp["data"] as JsonObject;
            string? status = data?["claimDropRewards"]?["status"]?.GetValue<string>();
            if (status is "ELIGIBLE_FOR_ALL" or "DROP_INSTANCE_ALREADY_CLAIMED")
            {
                drop.IsClaimed = true;
                drop.RealCurrentMinutes = drop.RequiredMinutes;
                drop.ExtraCurrentMinutes = 0;

                DropsCampaign camp = drop.Campaign;
                string rewards = drop.RewardsText();
                string logSummary = $"{camp.Game.Name} — {rewards} ({camp.ClaimedDrops}/{camp.TotalDrops})";
                EmitLog("INFO", T.Format(["status", "claimed_drop"], ("drop", logSummary)));
                DropProgressUpdated?.Invoke(drop);
                DropClaimed?.Invoke(new DropClaimedNotification(camp.Game.Name, rewards, camp.ClaimedDrops, camp.TotalDrops));
                return true;
            }
        }
        catch (Exception ex)
        {
            EmitLog("WARN", $"Échec de réclamation du drop {drop.Name} : {ex.Message}");
        }

        return false;
    }

    private async Task<List<ChannelInfo>> GetLiveStreamsAsync(GameInfo game, int limit, bool dropsEnabled, CancellationToken ct)
    {
        JsonObject resp = await Api.GqlRequestAsync(
            Constants.GqlOperations.GameDirectory(game.Slug, limit, dropsEnabled), ct).ConfigureAwait(false);

        var result = new List<ChannelInfo>();
        if (resp["data"]?["game"]?["streams"]?["edges"] is JsonArray edges)
        {
            foreach (JsonNode? edge in edges)
            {
                if (edge?["node"] is JsonObject node && node["broadcaster"] is JsonObject)
                {
                    result.Add(ChannelInfo.FromDirectory(node, dropsEnabled));
                }
            }
        }
        return result;
    }

    private async Task BulkCheckOnlineAsync(IEnumerable<ChannelInfo> channels, CancellationToken ct)
    {
        var list = channels.ToList();
        if (list.Count == 0) return;

        var streamsMap = new Dictionary<long, JsonObject>();
        foreach (ChannelInfo[] batch in list.Chunk(20))
        {
            var ops = batch.Select(ch => Constants.GqlOperations.GetStreamInfo(ch.Login)).ToList();
            JsonArray responses = await Api.GqlBatchRequestAsync(ops, ct).ConfigureAwait(false);
            foreach (JsonNode? node in responses)
            {
                if (node?["data"]?["user"] is JsonObject userObj)
                {
                    long id = DropsCampaign.ParseLong(userObj["id"]);
                    if (id > 0) streamsMap[id] = userObj;
                }
            }
        }

        var availableDropsMap = new Dictionary<long, JsonArray>();
        if (Settings.AvailableDropsCheck)
        {
            var onlineIds = streamsMap
                .Where(kv => kv.Value["stream"] is JsonObject)
                .Select(kv => kv.Key)
                .ToList();

            foreach (long[] batch in onlineIds.Chunk(20))
            {
                var ops = batch.Select(Constants.GqlOperations.AvailableDrops).ToList();
                JsonArray responses = await Api.GqlBatchRequestAsync(ops, ct).ConfigureAwait(false);
                foreach (JsonNode? node in responses)
                {
                    if (node?["data"]?["channel"] is JsonObject chObj)
                    {
                        long id = DropsCampaign.ParseLong(chObj["id"]);
                        if (id > 0 && chObj["viewerDropCampaigns"] is JsonArray camps)
                        {
                            availableDropsMap[id] = camps;
                        }
                    }
                }
            }
        }

        foreach (ChannelInfo ch in list)
        {
            if (!streamsMap.TryGetValue(ch.Id, out JsonObject? userObj)) continue;
            if (userObj["stream"] is not JsonObject)
            {
                ch.Stream = null;
                continue;
            }

            var stream = StreamInfo.FromGetStream(userObj, defaultDropsEnabled: !Settings.AvailableDropsCheck);
            if (!stream.DropsEnabled && availableDropsMap.TryGetValue(ch.Id, out JsonArray? avail))
            {
                stream.DropsEnabled = CheckDropsEnabled(ch, avail);
            }
            ch.Stream = stream;
        }
    }

    private async Task<StreamInfo?> FetchChannelStreamAsync(ChannelInfo channel, CancellationToken ct)
    {
        JsonObject resp = await Api.GqlRequestAsync(Constants.GqlOperations.GetStreamInfo(channel.Login), ct).ConfigureAwait(false);
        if (resp["data"]?["user"] is not JsonObject userObj) return null;

        if (string.IsNullOrWhiteSpace(channel.DisplayName))
        {
            channel.DisplayName = userObj["displayName"]?.GetValue<string>();
        }
        if (userObj["stream"] is not JsonObject) return null;

        var stream = StreamInfo.FromGetStream(userObj, defaultDropsEnabled: !Settings.AvailableDropsCheck);
        if (!stream.DropsEnabled)
        {
            try
            {
                JsonObject availResp = await Api.GqlRequestAsync(Constants.GqlOperations.AvailableDrops(channel.Id), ct).ConfigureAwait(false);
                if (availResp["data"]?["channel"]?["viewerDropCampaigns"] is JsonArray arr)
                {
                    stream.DropsEnabled = CheckDropsEnabled(channel, arr);
                }
            }
            catch { }
        }
        return stream;
    }

    private bool CheckDropsEnabled(ChannelInfo channel, JsonArray availableCampaigns)
    {
        lock (_dataLock)
        {
            foreach (JsonNode? node in availableCampaigns)
            {
                string? cid = node?["id"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(cid)
                    && _campaigns.TryGetValue(cid, out DropsCampaign? camp)
                    && camp.CanEarn(channel, ignoreChannelStatus: true))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private int GetChannelPriority(ChannelInfo channel)
    {
        if (channel.Game is null) return int.MaxValue;
        lock (_dataLock)
        {
            int idx = _wantedGames.IndexOf(channel.Game);
            return idx >= 0 ? idx : int.MaxValue;
        }
    }

    public bool CanWatch(ChannelInfo channel)
    {
        if (!channel.Online) return false;
        lock (_dataLock)
        {
            foreach (DropsCampaign campaign in _inventory)
            {
                if (campaign.CanEarn(channel)
                    && ((channel.Game is not null && channel.DropsEnabled && _wantedGames.Contains(channel.Game))
                        || campaign.Game.IsSpecial))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private bool ShouldSwitch(ChannelInfo channel)
    {
        if (!CanWatch(channel)) return false;
        ChannelInfo? watching = WatchingChannel;
        if (watching is null || !CanWatch(watching)) return true;

        int chOrder = GetChannelPriority(channel);
        int watchOrder = GetChannelPriority(watching);
        return chOrder < watchOrder || (chOrder == watchOrder && channel.AclBased && !watching.AclBased);
    }

    private DropsCampaign? GetActiveCampaign(ChannelInfo? channel = null)
    {
        ChannelInfo? target = WatchingChannel ?? channel;
        if (target is null) return null;
        lock (_dataLock)
        {
            if (_wantedGames.Count == 0) return null;
            return _inventory
                .Where(c => c.CanEarn(target))
                .OrderBy(c => c.RemainingMinutes)
                .FirstOrDefault();
        }
    }

    private void WatchChannel(ChannelInfo channel, bool updateStatus)
    {
        lock (_dataLock) { _watchingChannel = channel; }
        SetTrayState(TrayIconState.Active);
        EmitChannelsUpdated();
        if (updateStatus)
        {
            string text = T.Format(["status", "watching"], ("channel", channel.Name));
            EmitLog("INFO", text);
            SetStatus(text);
        }
    }

    private void StopWatching()
    {
        lock (_dataLock) { _watchingChannel = null; }
        DisplayDrop(null, startCountdown: false, subtractOneMinute: false);
        EmitChannelsUpdated();
    }

    private void RestartWatchingTimer()
    {
        try { _watchRestartSignal.Release(); } catch (SemaphoreFullException) { }
    }

    private void DisplayDrop(TimedDrop? drop, bool startCountdown, bool subtractOneMinute)
    {
        ActiveDrop = drop;
        DropDisplayChanged?.Invoke(new DropDisplaySnapshot(drop, startCountdown, subtractOneMinute));
    }

    private void SetStatus(string text)
    {
        CurrentStatusText = text;
        StatusChanged?.Invoke(text);
    }

    private void SetTrayState(TrayIconState state)
    {
        CurrentTrayState = state;
        TrayIconChanged?.Invoke(state);
    }

    private void EmitChannelsUpdated()
    {
        ChannelsUpdated?.Invoke(GetChannelsSnapshot(), WatchingChannel?.Id);
    }

    private void EmitLog(string level, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, message);
        if (Cli.EnableLogFile)
        {
            AppPaths.AppendLog($"{level,-5}\t{message}");
        }
        LogAdded?.Invoke(entry);
    }

    private async Task ShutdownSessionAsync()
    {
        CancelMaintenance();
        StopWatching();
        await WebSockets.StopAsync(clearTopics: true).ConfigureAwait(false);
        lock (_dataLock)
        {
            foreach (ChannelInfo ch in _channelsOrder) ch.CancelPendingOnline();
            _drops.Clear();
            _campaigns.Clear();
            _inventory.Clear();
            _channelsById.Clear();
            _channelsOrder.Clear();
            _wantedGames.Clear();
            _maintenanceTriggers.Clear();
        }
        EmitChannelsUpdated();
        InventoryUpdated?.Invoke([]);
    }

    private static JsonObject DeepMerge(JsonObject primary, JsonObject secondary)
    {
        var merged = new JsonObject();
        var keys = new HashSet<string>(primary.Select(kv => kv.Key), StringComparer.Ordinal);
        foreach (var kv in secondary) keys.Add(kv.Key);

        foreach (string key in keys)
        {
            bool inP = primary.TryGetPropertyValue(key, out JsonNode? vp);
            bool inS = secondary.TryGetPropertyValue(key, out JsonNode? vs);

            if (inP && inS)
            {
                if (vp is null)
                {
                    merged[key] = vs?.DeepClone();
                }
                else if (vs is null)
                {
                    merged[key] = vp.DeepClone();
                }
                else if (vp is JsonObject op && vs is JsonObject os)
                {
                    merged[key] = DeepMerge(op, os);
                }
                else
                {
                    merged[key] = vp.DeepClone();
                }
            }
            else if (inP)
            {
                merged[key] = vp?.DeepClone();
            }
            else
            {
                merged[key] = vs?.DeepClone();
            }
        }

        return merged;
    }

    private static void WriteDumpFile(Dictionary<string, JsonObject> inventoryData, JsonArray gameEventDrops)
    {
        try
        {
            var dumpObj = new JsonObject();
            foreach ((string cid, JsonObject camp) in inventoryData.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var clone = (JsonObject)camp.DeepClone();
                if (clone["allow"] is JsonObject allowObj
                    && (allowObj["isEnabled"]?.GetValue<bool>() ?? true)
                    && allowObj["channels"] is JsonArray chArr)
                {
                    allowObj["channels"] = $"{chArr.Count} channels";
                }
                if (clone["timeBasedDrops"] is JsonArray dropsArr)
                {
                    foreach (JsonNode? d in dropsArr)
                    {
                        if (d?["self"] is JsonObject selfObj && selfObj["dropInstanceID"] is not null)
                        {
                            selfObj["dropInstanceID"] = "...";
                        }
                    }
                }
                dumpObj[cid] = clone;
            }

            var opts = new JsonSerializerOptions { WriteIndented = true };
            string content = dumpObj.ToJsonString(opts) + "\n\n" + gameEventDrops.ToJsonString(opts);
            File.WriteAllText(AppPaths.DumpPath, content, new UTF8Encoding(false));
        }
        catch { }
    }

    public void Dispose()
    {
        CancelMaintenance();
        _runCts?.Cancel();
        _runCts?.Dispose();
        WebSockets.Dispose();
        Api.Dispose();
        ImageCache.Dispose();
        _stateSignal.Dispose();
        _watchRestartSignal.Dispose();
        _authReadySignal.Dispose();
    }

    private sealed class RestartEngineException : Exception { }
}
