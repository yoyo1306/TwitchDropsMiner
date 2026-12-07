using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TwitchDropsMiner.Core.Models;

public sealed class TimedDrop
{
    public string Id { get; }
    public string Name { get; }
    public DropsCampaign Campaign { get; }
    public List<BenefitInfo> Benefits { get; }
    public DateTimeOffset StartsAt { get; }
    public DateTimeOffset EndsAt { get; }
    public List<string> PreconditionDropIds { get; }

    public string? ClaimId { get; set; }
    public bool IsClaimed { get; set; }
    public int RealCurrentMinutes { get; set; }
    public int ExtraCurrentMinutes { get; set; }
    public int RequiredMinutes { get; }

    public TimedDrop(DropsCampaign campaign, JsonObject data, Dictionary<string, DateTimeOffset> claimedBenefits)
    {
        Campaign = campaign;
        Id = data["id"]?.GetValue<string>() ?? string.Empty;
        Name = data["name"]?.GetValue<string>() ?? string.Empty;
        StartsAt = ParseUtc(data["startAt"]?.GetValue<string>());
        EndsAt = ParseUtc(data["endAt"]?.GetValue<string>());
        RequiredMinutes = data["requiredMinutesWatched"]?.GetValue<int>() ?? 0;

        Benefits = [];
        if (data["benefitEdges"] is JsonArray benefitEdges)
        {
            foreach (JsonNode? edgeNode in benefitEdges)
            {
                if (edgeNode?["benefit"] is JsonObject bObj)
                {
                    Benefits.Add(new BenefitInfo(
                        bObj["id"]?.GetValue<string>() ?? string.Empty,
                        bObj["name"]?.GetValue<string>() ?? string.Empty,
                        bObj["distributionType"]?.GetValue<string>(),
                        bObj["imageAssetURL"]?.GetValue<string>() ?? string.Empty));
                }
            }
        }

        PreconditionDropIds = [];
        if (data["preconditionDrops"] is JsonArray preconds)
        {
            foreach (JsonNode? pNode in preconds)
            {
                string? pid = pNode?["id"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(pid))
                {
                    PreconditionDropIds.Add(pid);
                }
            }
        }

        if (data["self"] is JsonObject selfObj)
        {
            ClaimId = selfObj["dropInstanceID"]?.GetValue<string>();
            IsClaimed = selfObj["isClaimed"]?.GetValue<bool>() ?? false;
            RealCurrentMinutes = selfObj["currentMinutesWatched"]?.GetValue<int>() ?? 0;
        }
        else if (Benefits.Count > 0)
        {
            var matchedDates = Benefits
                .Where(b => claimedBenefits.ContainsKey(b.Id))
                .Select(b => claimedBenefits[b.Id])
                .ToList();
            if (matchedDates.Count > 0 && matchedDates.All(dt => StartsAt <= dt && dt < EndsAt))
            {
                IsClaimed = true;
            }
        }

        if (IsClaimed)
        {
            RealCurrentMinutes = RequiredMinutes;
        }
    }

    public int CurrentMinutes => RealCurrentMinutes + ExtraCurrentMinutes;
    public int RemainingMinutes => Math.Max(0, RequiredMinutes - CurrentMinutes);

    public int TotalRequiredMinutes
    {
        get
        {
            int preMax = 0;
            foreach (string pid in PreconditionDropIds)
            {
                if (Campaign.TimedDrops.TryGetValue(pid, out TimedDrop? pDrop))
                {
                    preMax = Math.Max(preMax, pDrop.TotalRequiredMinutes);
                }
            }
            return RequiredMinutes + preMax;
        }
    }

    public int TotalRemainingMinutes
    {
        get
        {
            int preMax = 0;
            foreach (string pid in PreconditionDropIds)
            {
                if (Campaign.TimedDrops.TryGetValue(pid, out TimedDrop? pDrop))
                {
                    preMax = Math.Max(preMax, pDrop.TotalRemainingMinutes);
                }
            }
            return RemainingMinutes + preMax;
        }
    }

    public double Progress
    {
        get
        {
            if (CurrentMinutes <= 0 || RequiredMinutes <= 0) return 0.0;
            if (CurrentMinutes >= RequiredMinutes) return 1.0;
            return (double)CurrentMinutes / RequiredMinutes;
        }
    }

    public double Availability
    {
        get
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (RequiredMinutes > 0 && TotalRemainingMinutes > 0 && now < EndsAt)
            {
                return (EndsAt - now).TotalMinutes / TotalRemainingMinutes;
            }
            return double.PositiveInfinity;
        }
    }

    public bool PreconditionsMet =>
        PreconditionDropIds.All(pid => Campaign.TimedDrops.TryGetValue(pid, out TimedDrop? d) && d.IsClaimed);

    public bool CanClaim =>
        !string.IsNullOrEmpty(ClaimId)
        && !IsClaimed
        && DateTimeOffset.UtcNow < Campaign.EndsAt + TimeSpan.FromHours(24);

    public bool BaseEarnConditions() =>
        PreconditionsMet
        && !IsClaimed
        && RequiredMinutes > 0
        && ExtraCurrentMinutes < Constants.MaxExtraMinutes
        && (Benefits.Count > 0 || Campaign.GetPreconditionsChain().Contains(Id));

    public bool BaseCanEarn()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return BaseEarnConditions() && StartsAt <= now && now < EndsAt;
    }

    public bool CanEarnWithin(DateTimeOffset stamp)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return BaseEarnConditions() && EndsAt > now && StartsAt < stamp;
    }

    public bool CanEarn(ChannelInfo? channel = null, bool ignoreChannelStatus = false) =>
        BaseCanEarn() && Campaign.BaseCanEarn(channel, ignoreChannelStatus);

    public string RewardsText(string delimiter = ", ") =>
        Benefits.Count > 0 ? string.Join(delimiter, Benefits.Select(b => b.Name)) : Name;

    public void UpdateRealMinutesDelta(int delta)
    {
        int next = RealCurrentMinutes + delta;
        if (next < 0)
        {
            RealCurrentMinutes = 0;
        }
        else if (next < RequiredMinutes)
        {
            RealCurrentMinutes = next;
        }
        else
        {
            RealCurrentMinutes = RequiredMinutes;
        }
        ExtraCurrentMinutes = 0;
    }

    public bool BumpMinute(ChannelInfo? channel)
    {
        if (CanEarn(channel))
        {
            ExtraCurrentMinutes++;
            if (ExtraCurrentMinutes >= Constants.MaxExtraMinutes)
            {
                return true;
            }
        }
        return false;
    }

    public void UpdateMinutes(int newMinutes)
    {
        int delta = newMinutes - RealCurrentMinutes;
        if (RealCurrentMinutes + delta < 0)
        {
            delta = -RealCurrentMinutes;
        }
        else if (RealCurrentMinutes + delta > RequiredMinutes)
        {
            delta = RequiredMinutes - RealCurrentMinutes;
        }
        Campaign.UpdateRealMinutesDelta(delta);
    }

    internal static DateTimeOffset ParseUtc(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return DateTimeOffset.MinValue;
        if (DateTimeOffset.TryParse(
                value,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                out DateTimeOffset dt))
        {
            return dt;
        }
        return DateTimeOffset.MinValue;
    }
}

public sealed class DropsCampaign
{
    private static readonly Regex DimsPattern = new(@"-\d+x\d+(?=\.(?:jpg|png|gif)$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly Func<bool> _getEnableBadgesEmotes;
    private readonly bool _valid;

    public string Id { get; }
    public string Name { get; }
    public GameInfo Game { get; }
    public bool Linked { get; }
    public string LinkUrl { get; }
    public string ImageUrl { get; }
    public DateTimeOffset StartsAt { get; }
    public DateTimeOffset EndsAt { get; }
    public List<ChannelInfo> AllowedChannels { get; }
    public Dictionary<string, TimedDrop> TimedDrops { get; }

    public DropsCampaign(
        JsonObject data,
        Dictionary<string, DateTimeOffset> claimedBenefits,
        Func<bool> getEnableBadgesEmotes)
    {
        _getEnableBadgesEmotes = getEnableBadgesEmotes;
        Id = data["id"]?.GetValue<string>() ?? string.Empty;
        Name = data["name"]?.GetValue<string>() ?? string.Empty;

        JsonObject gameObj = data["game"]?.AsObject() ?? new JsonObject();
        long gameId = ParseLong(gameObj["id"]);
        string gameName = gameObj["displayName"]?.GetValue<string>()
            ?? gameObj["name"]?.GetValue<string>()
            ?? string.Empty;
        string? gameSlug = gameObj["slug"]?.GetValue<string>();
        Game = new GameInfo(gameId, gameName, gameSlug);

        Linked = data["self"]?["isAccountConnected"]?.GetValue<bool>() ?? false;
        LinkUrl = data["accountLinkURL"]?.GetValue<string>() ?? "https://www.twitch.tv/drops/campaigns";
        string boxArt = gameObj["boxArtURL"]?.GetValue<string>() ?? string.Empty;
        ImageUrl = DimsPattern.Replace(boxArt, string.Empty);

        StartsAt = TimedDrop.ParseUtc(data["startAt"]?.GetValue<string>());
        EndsAt = TimedDrop.ParseUtc(data["endAt"]?.GetValue<string>());
        _valid = !string.Equals(data["status"]?.GetValue<string>(), "EXPIRED", StringComparison.OrdinalIgnoreCase);

        AllowedChannels = [];
        if (data["allow"] is JsonObject allowObj
            && (allowObj["isEnabled"]?.GetValue<bool>() ?? true)
            && allowObj["channels"] is JsonArray channelsArr)
        {
            foreach (JsonNode? chNode in channelsArr)
            {
                if (chNode is JsonObject chObj)
                {
                    long chId = ParseLong(chObj["id"]);
                    string login = chObj["name"]?.GetValue<string>() ?? string.Empty;
                    string? displayName = chObj["displayName"]?.GetValue<string>();
                    if (chId > 0 && !string.IsNullOrEmpty(login))
                    {
                        AllowedChannels.Add(new ChannelInfo(chId, login, displayName, aclBased: true));
                    }
                }
            }
        }

        TimedDrops = new Dictionary<string, TimedDrop>(StringComparer.Ordinal);
        if (data["timeBasedDrops"] is JsonArray dropsArr)
        {
            foreach (JsonNode? dNode in dropsArr)
            {
                if (dNode is JsonObject dObj)
                {
                    var drop = new TimedDrop(this, dObj, claimedBenefits);
                    if (!string.IsNullOrEmpty(drop.Id))
                    {
                        TimedDrops[drop.Id] = drop;
                    }
                }
            }
        }
    }

    public IEnumerable<TimedDrop> Drops => TimedDrops.Values;

    public HashSet<DateTimeOffset> TimeTriggers
    {
        get
        {
            var set = new HashSet<DateTimeOffset> { StartsAt, EndsAt };
            foreach (TimedDrop drop in TimedDrops.Values)
            {
                set.Add(drop.StartsAt);
                set.Add(drop.EndsAt);
            }
            return set;
        }
    }

    public bool Active
    {
        get
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return _valid && StartsAt <= now && now < EndsAt;
        }
    }

    public bool Upcoming => _valid && DateTimeOffset.UtcNow < StartsAt;
    public bool Expired => !_valid || EndsAt <= DateTimeOffset.UtcNow;

    public bool HasBadgeOrEmote => Drops.Any(d => d.Benefits.Any(b => b.IsBadgeOrEmote));
    public bool Eligible => HasBadgeOrEmote ? _getEnableBadgesEmotes() : Linked;
    public bool Finished => Drops.All(d => d.IsClaimed || d.RequiredMinutes <= 0);

    public int TotalDrops => TimedDrops.Count;
    public int ClaimedDrops => Drops.Count(d => d.IsClaimed);
    public int RemainingDrops => Drops.Count(d => !d.IsClaimed);
    public int RequiredMinutes => Drops.Select(d => d.TotalRequiredMinutes).DefaultIfEmpty(0).Max();
    public int RemainingMinutes => Drops.Select(d => d.TotalRemainingMinutes).DefaultIfEmpty(0).Max();
    public double Progress => TotalDrops > 0 ? Drops.Sum(d => d.Progress) / TotalDrops : 0.0;
    public double Availability => Drops.Select(d => d.Availability).DefaultIfEmpty(double.PositiveInfinity).Min();

    public TimedDrop? FirstDrop =>
        Drops.Where(d => d.CanEarn()).OrderBy(d => d.RemainingMinutes).FirstOrDefault();

    public HashSet<string> GetPreconditionsChain()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (TimedDrop d in Drops)
        {
            if (!d.IsClaimed)
            {
                foreach (string pid in d.PreconditionDropIds)
                {
                    set.Add(pid);
                }
            }
        }
        return set;
    }

    public void UpdateRealMinutesDelta(int delta)
    {
        foreach (TimedDrop drop in Drops)
        {
            drop.UpdateRealMinutesDelta(delta);
        }
    }

    public bool BaseCanEarn(ChannelInfo? channel = null, bool ignoreChannelStatus = false)
    {
        if (!Eligible || !Active) return false;
        if (channel is null) return true;

        bool aclOk = AllowedChannels.Count == 0 || AllowedChannels.Contains(channel);
        if (!aclOk) return false;

        return ignoreChannelStatus
            || (channel.Game is not null && channel.Game.Equals(Game))
            || Game.IsSpecial;
    }

    public bool CanEarn(ChannelInfo? channel = null, bool ignoreChannelStatus = false) =>
        BaseCanEarn(channel, ignoreChannelStatus) && Drops.Any(d => d.BaseCanEarn());

    public bool CanEarnWithin(DateTimeOffset stamp)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return Eligible
            && _valid
            && EndsAt > now
            && StartsAt < stamp
            && Drops.Any(d => d.CanEarnWithin(stamp));
    }

    public bool BumpMinutes(ChannelInfo channel)
    {
        bool hitLimit = false;
        foreach (TimedDrop drop in Drops)
        {
            if (drop.BumpMinute(channel))
            {
                hitLimit = true;
            }
        }
        return hitLimit;
    }

    internal static long ParseLong(JsonNode? node)
    {
        if (node is null) return 0;
        if (node is JsonValue v)
        {
            if (v.TryGetValue(out long l)) return l;
            if (v.TryGetValue(out string? s) && long.TryParse(s, out long parsed)) return parsed;
        }
        return 0;
    }
}
