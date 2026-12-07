using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using TwitchDropsMiner.Core.Models;
using Windows.UI;
using Windows.UI.Text;

namespace TwitchDropsMiner.App.ViewModels;

public abstract class NotifyBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

public sealed class BenefitIconVm : NotifyBase
{
    private ImageSource? _image;
    private Brush _frameBackground = new SolidColorBrush(Colors.Transparent);

    public string Name { get; }
    public string ImageUrl { get; }
    public double IconSize { get; }
    public double FrameSize { get; }
    public bool ShowFrame { get; }
    public bool ImageLoadStarted { get; set; }

    public ImageSource? Image
    {
        get => _image;
        set => SetField(ref _image, value);
    }

    public Brush FrameBackground
    {
        get => _frameBackground;
        set => SetField(ref _frameBackground, value);
    }

    public BenefitIconVm(BenefitInfo benefit, double iconSize, bool showFrame)
    {
        Name = benefit.Name;
        ImageUrl = benefit.ImageUrl;
        IconSize = iconSize;
        ShowFrame = showFrame;
        FrameSize = showFrame ? iconSize + 6 : iconSize;
    }
}

public sealed class DropCardVm : NotifyBase
{
    private string _progressText = string.Empty;
    private Brush _progressForeground = new SolidColorBrush(Colors.Gray);
    private double _progressFillWidth;
    private Brush _cardBackground = new SolidColorBrush(Colors.Transparent);
    private Brush _cardBorder = new SolidColorBrush(Colors.Transparent);
    private Brush _trackBackground = new SolidColorBrush(Colors.Transparent);
    private Brush _fillBrush = new SolidColorBrush(Color.FromArgb(255, 145, 70, 255));
    private Brush _extraBadgeBackground = new SolidColorBrush(Colors.Transparent);
    private Brush _extraBadgeForeground = new SolidColorBrush(Colors.Gray);
    private FontWeight _statusWeight = FontWeights.Normal;

    public TimedDrop Drop { get; }
    public string DropId => Drop.Id;
    public string RewardsText { get; }
    public List<BenefitIconVm> Benefits { get; }
    public int ExtraBenefitsCount { get; }
    public string ExtraBenefitsText { get; }
    public string ExtraBenefitsTooltip { get; }
    public Visibility ExtraBenefitsVisibility => ExtraBenefitsCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProgressBarVisibility => Drop.RequiredMinutes > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string ProgressText { get => _progressText; set => SetField(ref _progressText, value); }
    public Brush ProgressForeground { get => _progressForeground; set => SetField(ref _progressForeground, value); }
    public double ProgressFillWidth { get => _progressFillWidth; set => SetField(ref _progressFillWidth, value); }
    public Brush CardBackground { get => _cardBackground; set => SetField(ref _cardBackground, value); }
    public Brush CardBorder { get => _cardBorder; set => SetField(ref _cardBorder, value); }
    public Brush TrackBackground { get => _trackBackground; set => SetField(ref _trackBackground, value); }
    public Brush FillBrush { get => _fillBrush; set => SetField(ref _fillBrush, value); }
    public Brush ExtraBadgeBackground { get => _extraBadgeBackground; set => SetField(ref _extraBadgeBackground, value); }
    public Brush ExtraBadgeForeground { get => _extraBadgeForeground; set => SetField(ref _extraBadgeForeground, value); }
    public FontWeight StatusWeight { get => _statusWeight; set => SetField(ref _statusWeight, value); }

    public DropCardVm(TimedDrop drop, bool dark)
    {
        Drop = drop;
        RewardsText = drop.RewardsText();

        int total = drop.Benefits.Count;
        double iconSize = total switch
        {
            <= 1 => 48,
            2 => 40,
            3 => 32,
            _ => 26,
        };
        bool showFrame = total > 1;
        Benefits = drop.Benefits.Take(3).Select(b => new BenefitIconVm(b, iconSize, showFrame)).ToList();

        ExtraBenefitsCount = Math.Max(0, total - 3);
        ExtraBenefitsText = ExtraBenefitsCount > 0 ? $"+{ExtraBenefitsCount}" : string.Empty;
        ExtraBenefitsTooltip = ExtraBenefitsCount > 0
            ? string.Join("\n", drop.Benefits.Skip(3).Select(b => $"• {b.Name}"))
            : string.Empty;

        ApplyThemeAndProgress(dark);
    }

    public void ApplyThemeAndProgress(bool dark)
    {
        CardBackground = new SolidColorBrush(dark ? Color.FromArgb(145, 31, 31, 31) : Color.FromArgb(190, 245, 247, 250));
        CardBorder = new SolidColorBrush(dark ? Color.FromArgb(26, 255, 255, 255) : Color.FromArgb(22, 0, 0, 0));
        TrackBackground = new SolidColorBrush(dark ? Color.FromArgb(40, 255, 255, 255) : Color.FromArgb(26, 0, 0, 0));
        FillBrush = new SolidColorBrush(dark ? Color.FromArgb(255, 169, 112, 255) : Color.FromArgb(255, 119, 44, 232));

        var iconFrameBg = new SolidColorBrush(dark ? Color.FromArgb(30, 255, 255, 255) : Color.FromArgb(14, 0, 0, 0));
        var transparentBg = new SolidColorBrush(Colors.Transparent);
        foreach (BenefitIconVm b in Benefits)
        {
            b.FrameBackground = b.ShowFrame ? iconFrameBg : transparentBg;
        }
        ExtraBadgeBackground = new SolidColorBrush(dark ? Color.FromArgb(42, 255, 255, 255) : Color.FromArgb(22, 0, 0, 0));
        ExtraBadgeForeground = new SolidColorBrush(dark ? Color.FromArgb(255, 215, 215, 215) : Color.FromArgb(255, 72, 72, 72));

        var mutedFg = new SolidColorBrush(dark ? Color.FromArgb(255, 175, 175, 175) : Color.FromArgb(255, 94, 94, 94));
        if (Drop.IsClaimed)
        {
            ProgressText = "Récupéré ✓";
            ProgressForeground = new SolidColorBrush(dark ? Color.FromArgb(255, 134, 239, 172) : Color.FromArgb(255, 21, 128, 61));
            StatusWeight = FontWeights.SemiBold;
            FillBrush = new SolidColorBrush(Color.FromArgb(255, 34, 197, 94));
        }
        else if (Drop.CanClaim)
        {
            ProgressText = "Prêt à récupérer";
            ProgressForeground = new SolidColorBrush(dark ? Color.FromArgb(255, 252, 211, 77) : Color.FromArgb(255, 146, 64, 14));
            StatusWeight = FontWeights.SemiBold;
            FillBrush = new SolidColorBrush(Color.FromArgb(255, 245, 158, 11));
        }
        else if (Drop.CurrentMinutes > 0 || Drop.CanEarn())
        {
            ProgressText = $"{Drop.Progress * 100.0:0.0} % · {Drop.RequiredMinutes} min";
            ProgressForeground = mutedFg;
            StatusWeight = FontWeights.Normal;
        }
        else
        {
            ProgressText = Drop.RequiredMinutes > 0 ? $"{Drop.RequiredMinutes} min" : "Abonnement";
            ProgressForeground = mutedFg;
            StatusWeight = FontWeights.Normal;
        }

        ProgressFillWidth = Math.Round(Math.Clamp(Drop.Progress, 0.0, 1.0) * 132.0);
    }
}

public sealed class CampaignCardVm : NotifyBase
{
    private ImageSource? _boxArtImage;
    private Brush _cardBackground = new SolidColorBrush(Colors.Transparent);
    private Brush _cardBorder = new SolidColorBrush(Colors.Transparent);
    private Brush _boxFrameBackground = new SolidColorBrush(Colors.Transparent);
    private Brush _mutedForeground = new SolidColorBrush(Colors.Gray);
    private Brush _statusPillBackground = new SolidColorBrush(Colors.Transparent);
    private Brush _statusPillForeground = new SolidColorBrush(Colors.Gray);
    private Brush _linkPillBackground = new SolidColorBrush(Colors.Transparent);
    private Brush _linkPillForeground = new SolidColorBrush(Colors.Gray);

    public DropsCampaign Campaign { get; }
    public string CampaignId => Campaign.Id;
    public string GameName => Campaign.Game.Name;
    public string CampaignName => Campaign.Name;
    public string ImageUrl => Campaign.ImageUrl;
    public string LinkUrl => Campaign.LinkUrl;
    public bool IsEligible => Campaign.Eligible;
    public string StatusText { get; }
    public string DatesText { get; }
    public string AclSummary { get; }
    public Visibility LinkedPillVisibility => IsEligible ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LinkButtonVisibility => IsEligible ? Visibility.Collapsed : Visibility.Visible;

    public List<DropCardVm> AllDrops { get; }
    public List<List<DropCardVm>> DropRows { get; }
    public bool ImagesLoadStarted { get; set; }

    public ImageSource? BoxArtImage { get => _boxArtImage; set => SetField(ref _boxArtImage, value); }
    public Brush CardBackground { get => _cardBackground; set => SetField(ref _cardBackground, value); }
    public Brush CardBorder { get => _cardBorder; set => SetField(ref _cardBorder, value); }
    public Brush BoxFrameBackground { get => _boxFrameBackground; set => SetField(ref _boxFrameBackground, value); }
    public Brush MutedForeground { get => _mutedForeground; set => SetField(ref _mutedForeground, value); }
    public Brush StatusPillBackground { get => _statusPillBackground; set => SetField(ref _statusPillBackground, value); }
    public Brush StatusPillForeground { get => _statusPillForeground; set => SetField(ref _statusPillForeground, value); }
    public Brush LinkPillBackground { get => _linkPillBackground; set => SetField(ref _linkPillBackground, value); }
    public Brush LinkPillForeground { get => _linkPillForeground; set => SetField(ref _linkPillForeground, value); }

    public CampaignCardVm(DropsCampaign campaign, bool dark)
    {
        Campaign = campaign;
        StatusText = campaign.Active ? "Actif" : campaign.Upcoming ? "À venir" : "Expiré";
        DatesText = $"Début : {SafeLocalDate(campaign.StartsAt)}\nFin : {SafeLocalDate(campaign.EndsAt)}";
        AclSummary = campaign.AllowedChannels.Count == 0
            ? "Chaînes autorisées : Toutes"
            : campaign.AllowedChannels.Count <= 4
                ? "Chaînes : " + string.Join(", ", campaign.AllowedChannels.Select(c => c.Name))
                : $"Chaînes : {string.Join(", ", campaign.AllowedChannels.Take(3).Select(c => c.Name))} (+{campaign.AllowedChannels.Count - 3})";

        AllDrops = campaign.Drops.Select(d => new DropCardVm(d, dark)).ToList();
        // Fixed chunks of 4 drops per row: zero nested ScrollViewer -> zero LayoutCycleException!
        DropRows = AllDrops.Chunk(4).Select(chunk => chunk.ToList()).ToList();

        ApplyTheme(dark);
    }

    public void ApplyTheme(bool dark)
    {
        CardBackground = new SolidColorBrush(dark ? Color.FromArgb(196, 42, 42, 42) : Color.FromArgb(228, 255, 255, 255));
        CardBorder = new SolidColorBrush(dark ? Color.FromArgb(28, 255, 255, 255) : Color.FromArgb(22, 0, 0, 0));
        BoxFrameBackground = new SolidColorBrush(dark ? Color.FromArgb(145, 31, 31, 31) : Color.FromArgb(190, 245, 247, 250));
        MutedForeground = new SolidColorBrush(dark ? Color.FromArgb(255, 175, 175, 175) : Color.FromArgb(255, 94, 94, 94));

        (Color stBg, Color stFg) = Campaign.Active
            ? (dark ? Color.FromArgb(46, 34, 197, 94) : Color.FromArgb(28, 22, 163, 74),
               dark ? Color.FromArgb(255, 134, 239, 172) : Color.FromArgb(255, 21, 128, 61))
            : Campaign.Upcoming
                ? (dark ? Color.FromArgb(46, 245, 158, 11) : Color.FromArgb(28, 217, 119, 6),
                   dark ? Color.FromArgb(255, 252, 211, 77) : Color.FromArgb(255, 146, 64, 14))
                : (dark ? Color.FromArgb(46, 239, 68, 68) : Color.FromArgb(28, 220, 38, 38),
                   dark ? Color.FromArgb(255, 252, 165, 165) : Color.FromArgb(255, 185, 28, 28));
        StatusPillBackground = new SolidColorBrush(stBg);
        StatusPillForeground = new SolidColorBrush(stFg);

        (Color lkBg, Color lkFg) = IsEligible
            ? (dark ? Color.FromArgb(46, 34, 197, 94) : Color.FromArgb(28, 22, 163, 74),
               dark ? Color.FromArgb(255, 134, 239, 172) : Color.FromArgb(255, 21, 128, 61))
            : (dark ? Color.FromArgb(46, 239, 68, 68) : Color.FromArgb(28, 220, 38, 38),
               dark ? Color.FromArgb(255, 252, 165, 165) : Color.FromArgb(255, 185, 28, 28));
        LinkPillBackground = new SolidColorBrush(lkBg);
        LinkPillForeground = new SolidColorBrush(lkFg);

        foreach (DropCardVm drop in AllDrops)
        {
            drop.ApplyThemeAndProgress(dark);
        }
    }

    private static string SafeLocalDate(DateTimeOffset dt)
    {
        if (dt.Year <= 1970 || dt.Year >= 9999) return "—";
        try { return dt.ToLocalTime().ToString("dd/MM/yyyy HH:mm"); }
        catch { return dt.ToString("dd/MM/yyyy HH:mm"); }
    }
}

public sealed class ChannelRowVm : NotifyBase
{
    private static readonly CultureInfo FrCulture = CultureInfo.GetCultureInfo("fr-FR");

    private string _name = string.Empty;
    private string _statusText = string.Empty;
    private Brush _statusDotBrush = new SolidColorBrush(Colors.Gray);
    private string _gameName = "—";
    private string _dropsText = "—";
    private Brush _dropsBrush = new SolidColorBrush(Colors.Gray);
    private string _viewersText = "—";
    private string _aclText = "—";
    private Brush _aclBrush = new SolidColorBrush(Colors.Gray);
    private Visibility _watchedIconVisibility = Visibility.Collapsed;
    private FontWeight _nameWeight = FontWeights.Normal;
    private Brush _rowBackground = new SolidColorBrush(Colors.Transparent);
    private Brush _rowBorder = new SolidColorBrush(Colors.Transparent);
    private Thickness _rowBorderThickness = new(1);
    private Brush _accentBrush = new SolidColorBrush(Color.FromArgb(220, 145, 70, 255));

    private bool _initialized;
    private bool _lastDark;
    private bool _lastWatched;
    private bool _lastSelected;
    private int _lastStatusKind = -1;
    private bool _lastDropsEnabled;
    private bool _lastAclBased;

    public long ChannelId { get; }

    public string Name { get => _name; private set => SetField(ref _name, value); }
    public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }
    public Brush StatusDotBrush { get => _statusDotBrush; private set => SetField(ref _statusDotBrush, value); }
    public string GameName { get => _gameName; private set => SetField(ref _gameName, value); }
    public string DropsText { get => _dropsText; private set => SetField(ref _dropsText, value); }
    public Brush DropsBrush { get => _dropsBrush; private set => SetField(ref _dropsBrush, value); }
    public string ViewersText { get => _viewersText; private set => SetField(ref _viewersText, value); }
    public string AclText { get => _aclText; private set => SetField(ref _aclText, value); }
    public Brush AclBrush { get => _aclBrush; private set => SetField(ref _aclBrush, value); }
    public Visibility WatchedIconVisibility { get => _watchedIconVisibility; private set => SetField(ref _watchedIconVisibility, value); }
    public FontWeight NameWeight { get => _nameWeight; private set => SetField(ref _nameWeight, value); }
    public Brush RowBackground { get => _rowBackground; private set => SetField(ref _rowBackground, value); }
    public Brush RowBorder { get => _rowBorder; private set => SetField(ref _rowBorder, value); }
    public Thickness RowBorderThickness { get => _rowBorderThickness; private set => SetField(ref _rowBorderThickness, value); }
    public Brush AccentBrush { get => _accentBrush; private set => SetField(ref _accentBrush, value); }

    public ChannelRowVm(ChannelInfo ch, bool isWatched, bool isSelected, bool dark)
    {
        ChannelId = ch.Id;
        Update(ch, isWatched, isSelected, dark);
    }

    public void Update(ChannelInfo ch, bool isWatched, bool isSelected, bool dark)
    {
        Name = ch.Name;
        GameName = ch.Game?.Name ?? "—";
        DropsText = ch.DropsEnabled ? "✓" : "—";
        AclText = ch.AclBased ? "✓" : "—";
        ViewersText = ch.Viewers.HasValue
            ? ch.Viewers.Value.ToString("N0", FrCulture)
            : "—";

        bool themeChanged = !_initialized || _lastDark != dark;
        int statusKind = ch.Online ? 2 : ch.PendingOnline ? 1 : 0;

        SolidColorBrush? mutedFg = null;
        SolidColorBrush GetMuted() =>
            mutedFg ??= new SolidColorBrush(dark ? Color.FromArgb(255, 175, 175, 175) : Color.FromArgb(255, 95, 95, 95));

        if (themeChanged)
        {
            AccentBrush = new SolidColorBrush(dark ? Color.FromArgb(220, 169, 112, 255) : Color.FromArgb(210, 119, 44, 232));
        }

        if (!_initialized || _lastStatusKind != statusKind)
        {
            (string stText, Color stColor) = statusKind switch
            {
                2 => ("EN LIGNE", Color.FromArgb(255, 34, 197, 94)),
                1 => ("EN ATTENTE", Color.FromArgb(255, 245, 158, 11)),
                _ => ("HORS LIGNE", Color.FromArgb(255, 156, 163, 175)),
            };
            StatusText = stText;
            StatusDotBrush = new SolidColorBrush(stColor);
            _lastStatusKind = statusKind;
        }

        if (themeChanged || _lastDropsEnabled != ch.DropsEnabled)
        {
            DropsBrush = ch.DropsEnabled ? new SolidColorBrush(Color.FromArgb(255, 34, 197, 94)) : GetMuted();
            _lastDropsEnabled = ch.DropsEnabled;
        }

        if (themeChanged || _lastAclBased != ch.AclBased)
        {
            AclBrush = ch.AclBased ? AccentBrush : GetMuted();
            _lastAclBased = ch.AclBased;
        }

        if (themeChanged || _lastWatched != isWatched)
        {
            WatchedIconVisibility = isWatched ? Visibility.Visible : Visibility.Collapsed;
            NameWeight = isWatched ? FontWeights.SemiBold : FontWeights.Normal;
            RowBackground = new SolidColorBrush(isWatched
                ? (dark ? Color.FromArgb(65, 145, 70, 255) : Color.FromArgb(32, 119, 44, 232))
                : (dark ? Color.FromArgb(120, 34, 34, 34) : Color.FromArgb(170, 248, 249, 252)));
            _lastWatched = isWatched;
        }

        if (themeChanged || _lastSelected != isSelected)
        {
            RowBorder = isSelected
                ? AccentBrush
                : new SolidColorBrush(dark ? Color.FromArgb(22, 255, 255, 255) : Color.FromArgb(18, 0, 0, 0));
            RowBorderThickness = new Thickness(isSelected ? 1.5 : 1);
            _lastSelected = isSelected;
        }

        _lastDark = dark;
        _initialized = true;
    }
}

public sealed class AvailableGameVm : NotifyBase
{
    public string GameName { get; }
    public string MetaText { get; }
    public bool IsLinked { get; }
    public bool HasActive { get; }
    public bool InPriority { get; }
    public bool InExclude { get; }

    public string StateBadgeText { get; }
    public Visibility StateBadgeVisibility { get; }
    public Brush StateBadgeBackground { get; }
    public Brush StateBadgeForeground { get; }
    public Brush RowBackground { get; }
    public Brush RowBorder { get; }
    public Brush MutedForeground { get; }
    public bool CanAddPriority => !InPriority;
    public bool CanAddExclude => !InExclude;

    public AvailableGameVm(
        string gameName,
        int campaignCount,
        bool hasActive,
        bool isLinked,
        int priorityRank,
        bool inExclude,
        bool dark)
    {
        GameName = gameName;
        HasActive = hasActive;
        IsLinked = isLinked;
        InPriority = priorityRank > 0;
        InExclude = inExclude;

        string campWord = campaignCount <= 1 ? "campagne" : "campagnes";
        string linkWord = isLinked ? "Lié" : "Non lié";
        string actWord = hasActive ? "Actif" : "À venir";
        MetaText = $"{campaignCount} {campWord} · {actWord} · {linkWord}";

        RowBackground = new SolidColorBrush(dark ? Color.FromArgb(125, 34, 34, 34) : Color.FromArgb(190, 255, 255, 255));
        RowBorder = new SolidColorBrush(dark ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(20, 0, 0, 0));
        MutedForeground = new SolidColorBrush(dark ? Color.FromArgb(255, 174, 174, 174) : Color.FromArgb(255, 96, 96, 96));

        if (InPriority)
        {
            StateBadgeText = $"Priorité #{priorityRank}";
            StateBadgeVisibility = Visibility.Visible;
            StateBadgeBackground = new SolidColorBrush(dark ? Color.FromArgb(65, 145, 70, 255) : Color.FromArgb(30, 119, 44, 232));
            StateBadgeForeground = new SolidColorBrush(dark ? Color.FromArgb(255, 216, 180, 254) : Color.FromArgb(255, 107, 33, 168));
        }
        else if (InExclude)
        {
            StateBadgeText = "Exclu";
            StateBadgeVisibility = Visibility.Visible;
            StateBadgeBackground = new SolidColorBrush(dark ? Color.FromArgb(46, 239, 68, 68) : Color.FromArgb(26, 220, 38, 38));
            StateBadgeForeground = new SolidColorBrush(dark ? Color.FromArgb(255, 252, 165, 165) : Color.FromArgb(255, 185, 28, 28));
        }
        else
        {
            StateBadgeText = string.Empty;
            StateBadgeVisibility = Visibility.Collapsed;
            StateBadgeBackground = new SolidColorBrush(Colors.Transparent);
            StateBadgeForeground = MutedForeground;
        }
    }
}
