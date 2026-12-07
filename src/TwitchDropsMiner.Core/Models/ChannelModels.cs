using System.Text.Json.Nodes;

namespace TwitchDropsMiner.Core.Models;

public sealed class StreamInfo
{
    public long BroadcastId { get; }
    public GameInfo? Game { get; }
    public int Viewers { get; set; }
    public string Title { get; }
    public bool DropsEnabled { get; set; }
    public Uri? StreamUrl { get; set; }

    public StreamInfo(long broadcastId, GameInfo? game, int viewers, string title, bool dropsEnabled)
    {
        BroadcastId = broadcastId;
        Game = game;
        Viewers = viewers;
        Title = title;
        DropsEnabled = dropsEnabled;
    }

    public static StreamInfo FromGetStream(JsonObject channelData, bool defaultDropsEnabled)
    {
        JsonObject? streamObj = channelData["stream"] as JsonObject;
        JsonObject? settingsObj = channelData["broadcastSettings"] as JsonObject;
        GameInfo? game = ParseGame(settingsObj?["game"] as JsonObject);
        long id = DropsCampaign.ParseLong(streamObj?["id"]);
        int viewers = streamObj?["viewersCount"]?.GetValue<int>() ?? 0;
        string title = settingsObj?["title"]?.GetValue<string>() ?? string.Empty;
        return new StreamInfo(id, game, viewers, title, defaultDropsEnabled);
    }

    public static StreamInfo FromDirectory(JsonObject streamNode, bool dropsEnabled)
    {
        GameInfo? game = ParseGame(streamNode["game"] as JsonObject);
        long id = DropsCampaign.ParseLong(streamNode["id"]);
        int viewers = streamNode["viewersCount"]?.GetValue<int>() ?? 0;
        string title = streamNode["title"]?.GetValue<string>() ?? string.Empty;
        return new StreamInfo(id, game, viewers, title, dropsEnabled);
    }

    private static GameInfo? ParseGame(JsonObject? gameObj)
    {
        if (gameObj is null) return null;
        long id = DropsCampaign.ParseLong(gameObj["id"]);
        string name = gameObj["displayName"]?.GetValue<string>()
            ?? gameObj["name"]?.GetValue<string>()
            ?? string.Empty;
        if (id == 0 && string.IsNullOrEmpty(name)) return null;
        return new GameInfo(id, name, gameObj["slug"]?.GetValue<string>());
    }
}

public sealed class ChannelInfo : IEquatable<ChannelInfo>
{
    public long Id { get; }
    public string Login { get; }
    public string? DisplayName { get; set; }
    public bool AclBased { get; }
    public StreamInfo? Stream { get; set; }
    public bool PendingOnline { get; set; }
    public CancellationTokenSource? PendingOnlineCts { get; set; }

    public ChannelInfo(long id, string login, string? displayName = null, bool aclBased = false)
    {
        Id = id;
        Login = login;
        DisplayName = displayName;
        AclBased = aclBased;
    }

    public string Name => !string.IsNullOrWhiteSpace(DisplayName) ? DisplayName! : Login;
    public bool Online => Stream is not null;
    public bool Offline => Stream is null && !PendingOnline;
    public GameInfo? Game => Stream?.Game;
    public int? Viewers => Stream?.Viewers;
    public bool DropsEnabled => Stream?.DropsEnabled ?? false;

    public static ChannelInfo FromDirectory(JsonObject streamNode, bool dropsEnabled)
    {
        JsonObject? broadcaster = streamNode["broadcaster"] as JsonObject;
        long id = DropsCampaign.ParseLong(broadcaster?["id"]);
        string login = broadcaster?["login"]?.GetValue<string>() ?? string.Empty;
        string? displayName = broadcaster?["displayName"]?.GetValue<string>();
        var channel = new ChannelInfo(id, login, displayName, aclBased: false)
        {
            Stream = StreamInfo.FromDirectory(streamNode, dropsEnabled)
        };
        return channel;
    }

    public void CancelPendingOnline()
    {
        PendingOnline = false;
        if (PendingOnlineCts is not null)
        {
            try { PendingOnlineCts.Cancel(); } catch { }
            PendingOnlineCts.Dispose();
            PendingOnlineCts = null;
        }
    }

    public bool Equals(ChannelInfo? other) => other is not null && Id == other.Id;
    public override bool Equals(object? obj) => obj is ChannelInfo other && Equals(other);
    public override int GetHashCode() => Id.GetHashCode();
    public override string ToString() => $"{Name} ({Id})";
}
