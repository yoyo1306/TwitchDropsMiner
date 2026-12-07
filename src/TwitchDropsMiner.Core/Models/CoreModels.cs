using System.Text.RegularExpressions;

namespace TwitchDropsMiner.Core.Models;

public sealed class AppSettings
{
    public string Proxy { get; set; } = string.Empty;
    public string Language { get; set; } = Constants.DefaultLanguage;
    public string Theme { get; set; } = "System"; // "System", "Light", "Dark"
    public bool DarkMode { get; set; }
    public bool AutostartTray { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public int ConnectionQuality { get; set; } = 1; // 1..6
    public bool TrayNotifications { get; set; } = true;
    public bool EnableBadgesEmotes { get; set; }
    public bool AvailableDropsCheck { get; set; }
    public PriorityMode PriorityMode { get; set; } = PriorityMode.PriorityOnly;
    public List<string> Priority { get; set; } = [];
    public HashSet<string> Exclude { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Uri? GetProxyUri()
    {
        if (string.IsNullOrWhiteSpace(Proxy)) return null;
        if (Uri.TryCreate(Proxy.Trim(), UriKind.Absolute, out Uri? uri)
            && !string.IsNullOrWhiteSpace(uri.Host)
            && uri.Port > 0)
        {
            return uri;
        }
        return null;
    }

    public void Clamp()
    {
        ConnectionQuality = Math.Clamp(ConnectionQuality, 1, 6);
        if (string.IsNullOrWhiteSpace(Language))
        {
            Language = Constants.DefaultLanguage;
        }
        if (Theme is not ("System" or "Light" or "Dark"))
        {
            Theme = DarkMode ? "Dark" : "System";
        }
        Priority ??= [];
        Exclude ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Priority = Priority.Where(static s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Exclude = new HashSet<string>(Exclude.Where(static s => !string.IsNullOrWhiteSpace(s)), StringComparer.OrdinalIgnoreCase);
    }
}

public sealed class AuthSession
{
    public string AccessToken { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public long UserId { get; set; }
    public string UserLogin { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;

    public bool IsAuthenticated => !string.IsNullOrWhiteSpace(AccessToken) && UserId > 0;
}

public sealed class GameInfo : IEquatable<GameInfo>
{
    private static readonly Regex ApostropheRegex = new("'", RegexOptions.Compiled);
    private static readonly Regex NonWordRegex = new(@"\W+", RegexOptions.Compiled);
    private static readonly Regex MultiDashRegex = new("-{2,}", RegexOptions.Compiled);

    public long Id { get; }
    public string Name { get; }
    public string Slug { get; }

    public GameInfo(long id, string name, string? slug = null)
    {
        Id = id;
        Name = name;
        Slug = !string.IsNullOrWhiteSpace(slug) ? slug : BuildSlug(name);
    }

    public bool IsSpecial => Constants.SpecialGameIds.Contains(Id);

    private static string BuildSlug(string name)
    {
        string s = ApostropheRegex.Replace(name.ToLowerInvariant(), string.Empty);
        s = NonWordRegex.Replace(s, "-");
        s = MultiDashRegex.Replace(s.Trim('-'), "-");
        return s;
    }

    public bool Equals(GameInfo? other) => other is not null && Id == other.Id;
    public override bool Equals(object? obj) => obj is GameInfo other && Equals(other);
    public override int GetHashCode() => Id.GetHashCode();
    public override string ToString() => Name;
}

public enum BenefitType
{
    Unknown,
    Badge,
    Emote,
    DirectEntitlement,
}

public sealed class BenefitInfo
{
    public string Id { get; }
    public string Name { get; }
    public BenefitType Type { get; }
    public string ImageUrl { get; }

    public BenefitInfo(string id, string name, string? distributionType, string imageUrl)
    {
        Id = id;
        Name = name;
        ImageUrl = imageUrl;
        Type = distributionType?.ToUpperInvariant() switch
        {
            "BADGE" => BenefitType.Badge,
            "EMOTE" => BenefitType.Emote,
            "DIRECT_ENTITLEMENT" => BenefitType.DirectEntitlement,
            _ => BenefitType.Unknown,
        };
    }

    public bool IsBadgeOrEmote => Type is BenefitType.Badge or BenefitType.Emote;
}

public sealed record WebSocketSlotState(int Index, string StatusKey, int TopicCount, int MaxTopics, bool IsActive);

public sealed record LogEntry(DateTime Timestamp, string Level, string Message)
{
    public string FormattedLine => $"{Timestamp:HH:mm:ss}  {Message}";
}
