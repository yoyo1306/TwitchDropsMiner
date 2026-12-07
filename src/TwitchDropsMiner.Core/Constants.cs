using System.Reflection;
using System.Text.Json.Nodes;

namespace TwitchDropsMiner.Core;

public enum MinerState
{
    Idle,
    InventoryFetch,
    GamesUpdate,
    ChannelsCleanup,
    ChannelsFetch,
    ChannelSwitch,
    Restart,
    Exit,
}

public enum PriorityMode
{
    PriorityOnly = 0,
    EndingSoonest = 1,
    LowAvailabilityFirst = 2,
}

public enum TrayIconState
{
    Pickaxe,
    Active,
    Idle,
    Maintenance,
    Error,
}

public sealed record ClientInfo(Uri ClientUrl, string ClientId, string UserAgent);

public static class Constants
{
    public static string AppVersion { get; } = ResolveAppVersion();
    public const string DefaultLanguage = "Français";

    private static string ResolveAppVersion()
    {
        string? info = typeof(Constants).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+');
            return plus >= 0 ? info[..plus] : info;
        }
        Version? v = typeof(Constants).Assembly.GetName().Version;
        return v is not null ? $"{v.Major}.{v.Minor}.{v.Build}" : "2.0.3";
    }

    public const int MaxExtraMinutes = 15;
    public const int BaseTopics = 2;
    public const int MaxWebSockets = 8;
    public const int WsTopicsLimit = 50;
    public const int TopicsPerChannel = 2;
    public const int MaxTopics = (MaxWebSockets * WsTopicsLimit) - BaseTopics;
    public const int MaxChannels = MaxTopics / TopicsPerChannel; // 199

    public static readonly TimeSpan PingInterval = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan OnlineDelay = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan ImageCacheLifetime = TimeSpan.FromDays(7);

    public static readonly HashSet<long> SpecialGameIds = [509663, 509672];

    public const string GqlEndpoint = "https://gql.twitch.tv/gql";
    public const string PubSubEndpoint = "wss://pubsub-edge.twitch.tv/v1";
    public const string OAuthValidateEndpoint = "https://id.twitch.tv/oauth2/validate";
    public const string OAuthDeviceEndpoint = "https://id.twitch.tv/oauth2/device";
    public const string OAuthTokenEndpoint = "https://id.twitch.tv/oauth2/token";
    public const string OAuthRevokeEndpoint = "https://id.twitch.tv/oauth2/revoke";

    private static readonly string[] AndroidUserAgents =
    [
        "Dalvik/2.1.0 (Linux; U; Android 16; SM-S911B Build/TP1A.220624.014) tv.twitch.android.app/31.8.0/3108006",
        "Dalvik/2.1.0 (Linux; U; Android 16; SM-S938B Build/BP2A.250605.031) tv.twitch.android.app/31.8.0/3108006",
        "Dalvik/2.1.0 (Linux; U; Android 16; SM-X716N Build/UP1A.231005.007) tv.twitch.android.app/31.8.0/3108006",
        "Dalvik/2.1.0 (Linux; U; Android 15; SM-G990B Build/AP3A.240905.015.A2) tv.twitch.android.app/31.8.0/3108006",
        "Dalvik/2.1.0 (Linux; U; Android 15; SM-G970F Build/AP3A.241105.008) tv.twitch.android.app/31.8.0/3108006",
        "Dalvik/2.1.0 (Linux; U; Android 15; SM-A566E Build/AP3A.240905.015.A2) tv.twitch.android.app/31.8.0/3108006",
        "Dalvik/2.1.0 (Linux; U; Android 14; SM-X306B Build/UP1A.231005.007) tv.twitch.android.app/31.8.0/3108006",
    ];

    public static ClientInfo CreateAndroidAppClient()
    {
        string ua = AndroidUserAgents[Random.Shared.Next(AndroidUserAgents.Length)];
        return new ClientInfo(
            new Uri("https://www.twitch.tv"),
            "kd1unb4b3q4t58fwlpcbzcbnm76a8fp",
            ua);
    }

    public static readonly ClientInfo SmartBoxClient = new(
        new Uri("https://android.tv.twitch.tv"),
        "ue6666qo983tsx6so1t0vnawi233wa",
        "Mozilla/5.0 (Linux; Android 7.1; Smart Box C1) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/156.0.0.0 Safari/537.36");

    public static JsonObject BuildPersistedQuery(string operationName, string sha256Hash, JsonObject? variables = null)
    {
        var op = new JsonObject
        {
            ["operationName"] = operationName,
            ["extensions"] = new JsonObject
            {
                ["persistedQuery"] = new JsonObject
                {
                    ["version"] = 1,
                    ["sha256Hash"] = sha256Hash,
                }
            }
        };
        if (variables is not null)
        {
            op["variables"] = variables;
        }
        return op;
    }

    public static class GqlOperations
    {
        public static JsonObject GetStreamInfo(string channelLogin) =>
            BuildPersistedQuery(
                "VideoPlayerStreamInfoOverlayChannel",
                "198492e0857f6aedead9665c81c5a06d67b25b58034649687124083ff288597d",
                new JsonObject { ["channel"] = channelLogin });

        public static JsonObject ClaimDrop(string dropInstanceId) =>
            BuildPersistedQuery(
                "DropsPage_ClaimDropRewards",
                "a455deea71bdc9015b78eb49f4acfbce8baa7ccbedd28e549bb025bd0f751930",
                new JsonObject
                {
                    ["input"] = new JsonObject { ["dropInstanceID"] = dropInstanceId }
                });

        public static JsonObject Inventory() =>
            BuildPersistedQuery(
                "Inventory",
                "8337eb8541b314040b0edde0c09c5c7a2783ba1960aa9edfbf3bac16d0fec404",
                new JsonObject { ["fetchRewardCampaigns"] = false });

        public static JsonObject CurrentDrop(long channelId) =>
            BuildPersistedQuery(
                "DropCurrentSessionContext",
                "4d06b702d25d652afb9ef835d2a550031f1cf762b193523a92166f40ea3d142b",
                new JsonObject
                {
                    ["channelID"] = channelId.ToString(),
                    ["channelLogin"] = "",
                });

        public static JsonObject Campaigns() =>
            BuildPersistedQuery(
                "ViewerDropsDashboard",
                "c16bb890cc8ce7647a96ee69cd313d423a378a3dedadf630a1017cde18975feb",
                new JsonObject { ["fetchRewardCampaigns"] = false });

        public static JsonObject CampaignDetails(long userId, string campaignId) =>
            BuildPersistedQuery(
                "DropCampaignDetails",
                "039277bf98f3130929262cc7c6efd9c141ca3749cb6dca442fc8ead9a53f77c1",
                new JsonObject
                {
                    ["channelLogin"] = userId.ToString(),
                    ["dropID"] = campaignId,
                });

        public static JsonObject AvailableDrops(long channelId) =>
            BuildPersistedQuery(
                "DropsHighlightService_AvailableDrops",
                "782dad0f032942260171d2d80a654f88bdd0c5a9dddc392e9bc92218a0f42d20",
                new JsonObject { ["channelID"] = channelId.ToString() });

        public static JsonObject PlaybackAccessToken(string channelLogin) =>
            BuildPersistedQuery(
                "PlaybackAccessToken",
                "ed230aa1e33e07eebb8928504583da78a5173989fadfb1ac94be06a04f3cdbe9",
                new JsonObject
                {
                    ["isLive"] = true,
                    ["isVod"] = false,
                    ["login"] = channelLogin,
                    ["platform"] = "web",
                    ["playerType"] = "site",
                    ["vodID"] = "",
                });

        public static JsonObject GameDirectory(string slug, int limit = 20, bool dropsEnabled = true)
        {
            var filters = new JsonArray();
            if (dropsEnabled)
            {
                filters.Add("DROPS_ENABLED");
            }

            return BuildPersistedQuery(
                "DirectoryPage_Game",
                "86bcceb4e8b1a51256ff8eed8bd8aae4acacf80d737efe904f84f3aeadf8cafd",
                new JsonObject
                {
                    ["limit"] = limit,
                    ["slug"] = slug,
                    ["imageWidth"] = 50,
                    ["includeCostreaming"] = false,
                    ["options"] = new JsonObject
                    {
                        ["broadcasterLanguages"] = new JsonArray(),
                        ["freeformTags"] = null,
                        ["includeRestricted"] = new JsonArray("SUB_ONLY_LIVE"),
                        ["recommendationsContext"] = new JsonObject { ["platform"] = "web" },
                        ["sort"] = "RELEVANCE",
                        ["systemFilters"] = filters,
                        ["tags"] = new JsonArray(),
                        ["requestID"] = "JIRA-VXP-2397",
                    },
                    ["sortTypeIsRecency"] = false,
                });
        }

        public static JsonObject NotificationsDelete(string notificationId) =>
            BuildPersistedQuery(
                "OnsiteNotifications_DeleteNotification",
                "13d463c831f28ffe17dccf55b3148ed8b3edbbd0ebadd56352f1ff0160616816",
                new JsonObject
                {
                    ["input"] = new JsonObject { ["id"] = notificationId }
                });
    }

    public static class WsTopics
    {
        public static string UserDrops(long userId) => $"user-drop-events.{userId}";
        public static string UserNotifications(long userId) => $"onsite-notifications.{userId}";
        public static string ChannelStreamState(long channelId) => $"video-playback-by-id.{channelId}";
        public static string ChannelStreamUpdate(long channelId) => $"broadcast-settings-update.{channelId}";
    }
}
