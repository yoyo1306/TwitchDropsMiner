using System.Text.Json;
using System.Text.Json.Nodes;

namespace TwitchDropsMiner.Core.Localization;

public sealed class Translator
{
    private JsonObject _currentJson = new();
    private readonly JsonObject _frenchFallback;
    private readonly JsonObject _englishFallback;

    public string CurrentLanguage { get; private set; } = Constants.DefaultLanguage;
    public IReadOnlyList<string> AvailableLanguages { get; private set; } = ["Français", "English"];

    public Translator()
    {
        _englishFallback = BuildEnglishDefaults();
        _frenchFallback = BuildFrenchDefaults();
        RefreshAvailableLanguages();
        SetLanguage(Constants.DefaultLanguage);
    }

    public void RefreshAvailableLanguages()
    {
        var langs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Français",
            "English",
        };

        if (Directory.Exists(AppPaths.LangDir))
        {
            foreach (string file in Directory.GetFiles(AppPaths.LangDir, "*.json"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    langs.Add(name);
                }
            }
        }

        var ordered = langs
            .Where(l => !l.Equals("Français", StringComparison.OrdinalIgnoreCase)
                        && !l.Equals("English", StringComparison.OrdinalIgnoreCase))
            .OrderBy(l => l, StringComparer.OrdinalIgnoreCase)
            .ToList();
        ordered.Insert(0, "English");
        ordered.Insert(0, "Français");
        AvailableLanguages = ordered;
    }

    public void SetLanguage(string language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            language = Constants.DefaultLanguage;
        }

        string matched = AvailableLanguages.FirstOrDefault(
            l => l.Equals(language, StringComparison.OrdinalIgnoreCase)) ?? Constants.DefaultLanguage;

        CurrentLanguage = matched;

        if (matched.Equals("English", StringComparison.OrdinalIgnoreCase))
        {
            _currentJson = (JsonObject)_englishFallback.DeepClone();
            return;
        }

        string langFile = Path.Combine(AppPaths.LangDir, $"{matched}.json");
        if (File.Exists(langFile))
        {
            try
            {
                string text = File.ReadAllText(langFile);
                if (JsonNode.Parse(text) is JsonObject parsed)
                {
                    _currentJson = parsed;
                    return;
                }
            }
            catch
            {
                // Fallback below
            }
        }

        _currentJson = matched.Equals("Français", StringComparison.OrdinalIgnoreCase)
            ? (JsonObject)_frenchFallback.DeepClone()
            : (JsonObject)_englishFallback.DeepClone();
    }

    public string Get(params string[] path)
    {
        if (TryResolve(_currentJson, path, out string? value) && value is not null)
        {
            return value;
        }
        if (CurrentLanguage.Equals("Français", StringComparison.OrdinalIgnoreCase)
            && TryResolve(_frenchFallback, path, out string? frVal) && frVal is not null)
        {
            return frVal;
        }
        if (TryResolve(_englishFallback, path, out string? enVal) && enVal is not null)
        {
            return enVal;
        }
        return string.Join(".", path);
    }

    public string Format(string[] path, params (string Key, object Value)[] replacements)
    {
        string template = Get(path);
        foreach ((string key, object value) in replacements)
        {
            template = template.Replace($"{{{key}}}", value?.ToString() ?? string.Empty, StringComparison.Ordinal);
        }
        return template;
    }

    private static bool TryResolve(JsonObject root, string[] path, out string? value)
    {
        JsonNode? current = root;
        foreach (string segment in path)
        {
            if (current is JsonObject obj && obj.TryGetPropertyValue(segment, out JsonNode? next))
            {
                current = next;
            }
            else
            {
                value = null;
                return false;
            }
        }

        if (current is JsonValue jv && jv.TryGetValue(out string? str))
        {
            value = str;
            return true;
        }

        value = null;
        return false;
    }

    private static JsonObject BuildFrenchDefaults() => new()
    {
        ["english_name"] = "French",
        ["status"] = new JsonObject
        {
            ["terminated"] = "L'application a été arrêtée. Fermez la fenêtre pour quitter.",
            ["watching"] = "En train de regarder : {channel}",
            ["goes_online"] = "{channel} passe EN LIGNE, bascule...",
            ["goes_offline"] = "{channel} passe HORS LIGNE, bascule...",
            ["claimed_drop"] = "Drop récupéré : {drop}",
            ["no_channel"] = "Aucune chaîne disponible à regarder. En attente d'une chaîne EN LIGNE...",
            ["no_campaign"] = "Aucune campagne active à miner. En attente d'une campagne active...",
        },
        ["login"] = new JsonObject
        {
            ["unexpected_content"] = "Type de contenu inattendu renvoyé. Vérifiez votre connexion Internet.",
            ["browser"] = new JsonObject
            {
                ["startup"] = "Ouverture de la fenêtre de connexion Twitch...",
                ["login_to_complete"] = "Connectez-vous à votre compte Twitch dans la fenêtre prévue.",
                ["no_token"] = "Aucun jeton d'autorisation n'a pu être récupéré.",
                ["closed_window"] = "La fenêtre de connexion a été fermée avant la fin de l'authentification.",
            },
        },
        ["error"] = new JsonObject
        {
            ["captcha"] = "La connexion a été rejetée par CAPTCHA. Veuillez réessayer ultérieurement.",
            ["site_down"] = "Twitch est indisponible. Nouvelle tentative dans {seconds} s...",
            ["no_connection"] = "Impossible de joindre Twitch. Nouvelle tentative dans {seconds} s... ({url})",
        },
        ["gui"] = new JsonObject
        {
            ["output"] = "Journal",
            ["status"] = new JsonObject
            {
                ["name"] = "État",
                ["idle"] = "Inactif",
                ["exiting"] = "Fermeture...",
                ["terminated"] = "Arrêté",
                ["cleanup"] = "Nettoyage des chaînes...",
                ["gathering"] = "Recherche de chaînes en direct...",
                ["switching"] = "Sélection de la chaîne...",
                ["fetching_inventory"] = "Récupération de l'inventaire...",
                ["fetching_campaigns"] = "Récupération des campagnes...",
                ["adding_campaigns"] = "Chargement des campagnes... {counter}",
            },
            ["tabs"] = new JsonObject
            {
                ["main"] = "Tableau de bord",
                ["inventory"] = "Inventaire",
                ["settings"] = "Priorités",
                ["help"] = "Aide",
            },
            ["tray"] = new JsonObject
            {
                ["notification_title"] = "Drop récupéré",
                ["minimize"] = "Réduire dans la zone de notification",
                ["show"] = "Afficher",
                ["quit"] = "Quitter",
            },
            ["login"] = new JsonObject
            {
                ["name"] = "Compte Twitch",
                ["logged_in"] = "Connecté",
                ["logged_out"] = "Déconnecté",
                ["logging_in"] = "Connexion en cours...",
                ["required"] = "Connexion requise",
                ["request"] = "Veuillez vous connecter à Twitch pour commencer le minage.",
                ["button"] = "Se connecter",
            },
            ["websocket"] = new JsonObject
            {
                ["name"] = "État des WebSockets",
                ["websocket"] = "WS #{id}",
                ["initializing"] = "Initialisation...",
                ["connected"] = "Connecté",
                ["disconnected"] = "Déconnecté",
                ["connecting"] = "Connexion...",
                ["disconnecting"] = "Déconnexion...",
                ["reconnecting"] = "Reconnexion...",
            },
            ["progress"] = new JsonObject
            {
                ["name"] = "Progression de la campagne",
                ["drop"] = "Drop actif",
                ["game"] = "Jeu",
                ["campaign"] = "Campagne",
                ["remaining"] = "{time} restant",
                ["drop_progress"] = "Avancement",
                ["campaign_progress"] = "Avancement",
            },
            ["channels"] = new JsonObject
            {
                ["name"] = "Chaînes suivies",
                ["switch"] = "Basculer",
                ["online"] = "EN LIGNE",
                ["pending"] = "EN ATTENTE",
                ["offline"] = "HORS LIGNE",
                ["headings"] = new JsonObject
                {
                    ["channel"] = "Chaîne",
                    ["status"] = "Statut",
                    ["game"] = "Jeu",
                    ["viewers"] = "Spectateurs",
                },
            },
            ["inventory"] = new JsonObject
            {
                ["filter"] = new JsonObject
                {
                    ["name"] = "Filtres",
                    ["show"] = "Afficher :",
                    ["not_linked"] = "Non lié",
                    ["upcoming"] = "À venir",
                    ["expired"] = "Expiré",
                    ["excluded"] = "Exclu",
                    ["finished"] = "Terminé",
                    ["refresh"] = "Actualiser",
                },
                ["status"] = new JsonObject
                {
                    ["linked"] = "Compte lié",
                    ["not_linked"] = "Non lié",
                    ["active"] = "Actif",
                    ["upcoming"] = "À venir",
                    ["expired"] = "Expiré",
                    ["claimed"] = "Récupéré",
                    ["ready_to_claim"] = "Prêt à récupérer",
                },
                ["starts"] = "Début : {time}",
                ["ends"] = "Fin : {time}",
                ["allowed_channels"] = "Chaînes autorisées :",
                ["all_channels"] = "Toutes",
                ["and_more"] = "et {amount} autres...",
                ["percent_progress"] = "{percent} sur {minutes} min",
                ["minutes_progress"] = "{minutes} min",
            },
            ["settings"] = new JsonObject
            {
                ["general"] = new JsonObject
                {
                    ["name"] = "Général",
                    ["autostart"] = "Démarrer avec Windows",
                    ["tray"] = "Démarrer réduit dans la zone de notification",
                    ["tray_notifications"] = "Notifications lors d'un drop récupéré",
                    ["dark_mode"] = "Mode sombre",
                    ["priority_mode"] = "Mode de priorité",
                    ["proxy"] = "Proxy HTTP (nécessite un redémarrage)",
                },
                ["advanced"] = new JsonObject
                {
                    ["name"] = "Avancé",
                    ["warning"] = "Attention",
                    ["warning_text"] = "Ces options peuvent perturber le minage. En cas de souci, désactivez-les.",
                    ["enable_badges_emotes"] = "Support partiel des badges et émotes",
                    ["available_drops_check"] = "Vérification supplémentaire des drops disponibles",
                },
                ["priority_modes"] = new JsonObject
                {
                    ["priority_only"] = "Liste de priorité uniquement",
                    ["ending_soonest"] = "Se termine le plus tôt",
                    ["low_availability"] = "Faible disponibilité en premier",
                },
                ["game_name"] = "Nom du jeu",
                ["priority"] = "Priorité",
                ["exclude"] = "Exclure",
                ["reload"] = "Recharger",
                ["reload_text"] = "Les modifications de listes ou de priorité prennent effet après un rechargement.",
            },
            ["help"] = new JsonObject
            {
                ["links"] = new JsonObject
                {
                    ["name"] = "Liens utiles",
                    ["inventory"] = "Ouvrir l'inventaire Twitch",
                    ["campaigns"] = "Ouvrir les campagnes et comptes liés",
                },
                ["how_it_works"] = "Comment ça fonctionne",
                ["how_it_works_text"] = "Toutes les 20 secondes, l'application simule le visionnage d'un flux en interrogeant ses métadonnées HLS (requêtes HEAD uniquement), sans télécharger ni vidéo ni audio. Les WebSockets PubSub suivent jusqu'à 199 chaînes en temps réel pour détecter les passages en ligne/hors ligne et réclamer automatiquement vos drops.",
                ["getting_started"] = "Premiers pas",
                ["getting_started_text"] = "1. Connectez votre compte Twitch.\n2. Liez vos comptes de jeux sur la page Campagnes Twitch.\n3. Ajoutez vos jeux dans la liste Priorité (ou choisissez un autre mode de priorité) puis cliquez sur Recharger.\n4. L'application mine et réclame vos drops automatiquement en arrière-plan.",
                ["invalidate"] = new JsonObject
                {
                    ["button"] = "Se déconnecter",
                    ["text"] = "Révoquer le jeton d'authentification et changer de compte :",
                },
            },
        },
    };

    private static JsonObject BuildEnglishDefaults() => new()
    {
        ["english_name"] = "English",
        ["status"] = new JsonObject
        {
            ["terminated"] = "Application terminated. Close the window to exit.",
            ["watching"] = "Watching: {channel}",
            ["goes_online"] = "{channel} goes ONLINE, switching...",
            ["goes_offline"] = "{channel} goes OFFLINE, switching...",
            ["claimed_drop"] = "Claimed drop: {drop}",
            ["no_channel"] = "No available channels to watch. Waiting for an ONLINE channel...",
            ["no_campaign"] = "No active campaigns to mine drops for. Waiting for an active campaign...",
        },
        ["login"] = new JsonObject
        {
            ["unexpected_content"] = "Unexpected content type returned. Please check your internet connection.",
            ["browser"] = new JsonObject
            {
                ["startup"] = "Opening Twitch login window...",
                ["login_to_complete"] = "Complete sign-in in the Twitch login window.",
                ["no_token"] = "No authorization token could be found.",
                ["closed_window"] = "The login window was closed before completing authentication.",
            },
        },
        ["error"] = new JsonObject
        {
            ["captcha"] = "Login attempt was denied by CAPTCHA. Please try again later.",
            ["site_down"] = "Twitch is unavailable, retrying in {seconds}s...",
            ["no_connection"] = "Cannot connect to Twitch, retrying in {seconds}s... ({url})",
        },
        ["gui"] = new JsonObject
        {
            ["output"] = "Output",
            ["status"] = new JsonObject
            {
                ["name"] = "Status",
                ["idle"] = "Idle",
                ["exiting"] = "Exiting...",
                ["terminated"] = "Terminated",
                ["cleanup"] = "Cleaning up channels...",
                ["gathering"] = "Gathering channels...",
                ["switching"] = "Switching channel...",
                ["fetching_inventory"] = "Fetching inventory...",
                ["fetching_campaigns"] = "Fetching campaigns...",
                ["adding_campaigns"] = "Adding campaigns... {counter}",
            },
            ["tabs"] = new JsonObject
            {
                ["main"] = "Dashboard",
                ["inventory"] = "Inventory",
                ["settings"] = "Priorities",
                ["help"] = "Help",
            },
            ["tray"] = new JsonObject
            {
                ["notification_title"] = "Mined Drop",
                ["minimize"] = "Minimize to Tray",
                ["show"] = "Show",
                ["quit"] = "Quit",
            },
            ["login"] = new JsonObject
            {
                ["name"] = "Twitch Account",
                ["logged_in"] = "Logged in",
                ["logged_out"] = "Logged out",
                ["logging_in"] = "Logging in...",
                ["required"] = "Login required",
                ["request"] = "Please sign in to Twitch to start mining.",
                ["button"] = "Login",
            },
            ["websocket"] = new JsonObject
            {
                ["name"] = "WebSocket Status",
                ["websocket"] = "WS #{id}",
                ["initializing"] = "Initializing...",
                ["connected"] = "Connected",
                ["disconnected"] = "Disconnected",
                ["connecting"] = "Connecting...",
                ["disconnecting"] = "Disconnecting...",
                ["reconnecting"] = "Reconnecting...",
            },
            ["progress"] = new JsonObject
            {
                ["name"] = "Campaign Progress",
                ["drop"] = "Active Drop",
                ["game"] = "Game",
                ["campaign"] = "Campaign",
                ["remaining"] = "{time} remaining",
                ["drop_progress"] = "Progress",
                ["campaign_progress"] = "Progress",
            },
            ["channels"] = new JsonObject
            {
                ["name"] = "Tracked Channels",
                ["switch"] = "Switch",
                ["online"] = "ONLINE",
                ["pending"] = "PENDING",
                ["offline"] = "OFFLINE",
                ["headings"] = new JsonObject
                {
                    ["channel"] = "Channel",
                    ["status"] = "Status",
                    ["game"] = "Game",
                    ["viewers"] = "Viewers",
                },
            },
            ["inventory"] = new JsonObject
            {
                ["filter"] = new JsonObject
                {
                    ["name"] = "Filters",
                    ["show"] = "Show:",
                    ["not_linked"] = "Not linked",
                    ["upcoming"] = "Upcoming",
                    ["expired"] = "Expired",
                    ["excluded"] = "Excluded",
                    ["finished"] = "Finished",
                    ["refresh"] = "Refresh",
                },
                ["status"] = new JsonObject
                {
                    ["linked"] = "Linked",
                    ["not_linked"] = "Not Linked",
                    ["active"] = "Active",
                    ["upcoming"] = "Upcoming",
                    ["expired"] = "Expired",
                    ["claimed"] = "Claimed",
                    ["ready_to_claim"] = "Ready to claim",
                },
                ["starts"] = "Starts: {time}",
                ["ends"] = "Ends: {time}",
                ["allowed_channels"] = "Allowed Channels:",
                ["all_channels"] = "All",
                ["and_more"] = "and {amount} more...",
                ["percent_progress"] = "{percent} of {minutes} min",
                ["minutes_progress"] = "{minutes} min",
            },
            ["settings"] = new JsonObject
            {
                ["general"] = new JsonObject
                {
                    ["name"] = "General",
                    ["autostart"] = "Start with Windows",
                    ["tray"] = "Start minimized to tray",
                    ["tray_notifications"] = "Drop claimed notifications",
                    ["dark_mode"] = "Dark mode",
                    ["priority_mode"] = "Priority mode",
                    ["proxy"] = "HTTP Proxy (requires restart)",
                },
                ["advanced"] = new JsonObject
                {
                    ["name"] = "Advanced",
                    ["warning"] = "Warning",
                    ["warning_text"] = "These options may cause the miner to misbehave. Disable them if you encounter issues.",
                    ["enable_badges_emotes"] = "Enable partial support for badges and emotes",
                    ["available_drops_check"] = "Enable extra available drops check",
                },
                ["priority_modes"] = new JsonObject
                {
                    ["priority_only"] = "Priority list only",
                    ["ending_soonest"] = "Ending soonest",
                    ["low_availability"] = "Low availability first",
                },
                ["game_name"] = "Game name",
                ["priority"] = "Priority",
                ["exclude"] = "Exclude",
                ["reload"] = "Reload",
                ["reload_text"] = "Most priority and list changes require a reload to take effect immediately.",
            },
            ["help"] = new JsonObject
            {
                ["links"] = new JsonObject
                {
                    ["name"] = "Useful Links",
                    ["inventory"] = "See Twitch inventory",
                    ["campaigns"] = "See all campaigns and manage account links",
                },
                ["how_it_works"] = "How It Works",
                ["how_it_works_text"] = "Every 20 seconds, the app advances drops by fetching stream playlist metadata (HEAD requests only), without downloading video or audio. Sharded PubSub WebSockets track up to 199 live channels and auto-claim drops.",
                ["getting_started"] = "Getting Started",
                ["getting_started_text"] = "1. Sign in to your Twitch account.\n2. Link your game accounts on the Twitch Campaigns page.\n3. Add games to your Priority list (or choose another Priority Mode) and click Reload.\n4. The miner automatically watches eligible streams and claims drops.",
                ["invalidate"] = new JsonObject
                {
                    ["button"] = "Log out",
                    ["text"] = "Invalidate authentication token and switch account:",
                },
            },
        },
    };
}
