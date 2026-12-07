# Twitch Drops Miner (Windows 11)

Réécriture native **C# / .NET 10 / WinUI 3** de [DevilXD/TwitchDropsMiner](https://github.com/DevilXD/TwitchDropsMiner) conçue pour **Windows 11**, sans aucun prérequis à installer sur un PC vierge (ni Python, ni runtime .NET, ni Windows App Runtime, ni pilote navigateur).

![Aperçu Twitch Drops Miner](apercu.png)

## Points forts

- **Zéro prérequis** : exécutable `win-x64` autonome (`self-contained`) embarquant `.NET 10` et `Windows App SDK / WinUI 3`.
- **Direction artistique Windows 11** : vrai fond **Mica**, barre de titre personnalisée avec navigation par onglets (`Tableau de bord`, `Inventaire`, `Priorités`), mode **Clair / Sombre / Système** mémorisé, cartes Fluent arrondies, chiffres tabulaires et tiroir **Options** inspiré des Paramètres Windows 11.
- **Connexion Twitch native** : fenêtre **WebView2** intégrée (composant natif Windows 11, 2FA/CAPTCHA gérés directement) avec repli **OAuth Device Code** (`twitch.tv/activate`) et stockage sécurisé du jeton par DPAPI Windows.
- **Minage sans flux vidéo/audio** : requêtes `HEAD` sur la playlist HLS toutes les 20 s, suivi temps réel jusqu’à **199 chaînes** via **8 WebSockets PubSub shardés**, bascule automatique et réclamation automatique (**Auto-Claim**) des drops.
- **Intégration Windows complète** : instance unique (ramène la fenêtre au premier plan au second lancement), zone de notification (5 icônes d’état `pickaxe`, `active`, `idle`, `maint`, `error`), notifications Windows lors d’un drop récupéré, démarrage automatique `HKCU\...\Run`, fermeture propre sur arrêt Windows (`WM_QUERYENDSESSION`).
- **Stockage adaptatif (`AppPaths`)** :
  - **Mode portable** : écrit dans le dossier local lorsqu’il est inscriptible.
  - **Installation `Program Files`** : bascule automatiquement vers `%LOCALAPPDATA%\TwitchDropsMiner\` avec migration de la configuration existante.

## Installation (PC vierge)

Exécuter **`dist\TwitchDropsMiner-Setup-2.0.3.exe`** (installateur Inno Setup 6) :

- Installe l’application dans `C:\Program Files\Twitch Drops Miner`.
- Place l’icône directement à la racine du **Menu Démarrer** (sans sous-dossier et sans raccourci « Désinstaller » ; désinstallation propre via **Paramètres Windows → Applications**).
- Propose en option (décochées par défaut) le raccourci Bureau et l’ajout au `PATH` système.
- Arrête proprement les instances en cours avant mise à jour et préserve vos paramètres et sessions utilisateur.

## Fonctionnalités conservées (parité complète)

- **Tableau de bord** : état en direct, progression campagne et drop avec compte à rebours temps réel, statut des 8 WebSockets PubSub (`xx/50` topics), liste des chaînes suivies avec bascule manuelle (`Basculer`), journal d’activité horodaté.
- **Inventaire** : filtres (`Non lié`, `À venir`, `Expiré`, `Exclu`, `Terminé`), recherche par jeu/campagne, jaquettes et icônes de récompenses mises en cache disque (7 jours), liens directs vers la liaison de compte (`accountLinkURL`) et détail des chaînes autorisées (ACL).
- **Priorités & Exclusions** : 3 modes (*Liste de priorité uniquement*, *Se termine le plus tôt*, *Faible disponibilité en premier*), colonne **Jeux disponibles** (recherche, filtre *Liés*, ajout 1-clic), liste de priorité ordonnée (`⇈` `↑` `↓` `⇊` / ajout avec autocomplétion), liste d’exclusion alphabétique.
- **Options** : thème, langue (20+ langues JSON), démarrage avec Windows, démarrage réduit dans le tray, réduire dans le tray à la réduction (`−`), réduire dans le tray à la fermeture (`×`), notifications, proxy HTTP, qualité de connexion (`1..6`), options avancées (`badges/émotes`, `vérification supplémentaire des drops`), révocation de jeton (déconnexion), liens rapides Twitch et aide.
- **Arguments CLI** : `--tray`, `--log`, `--dump`, `-v`..`-vvvv`, `--debug-ws`, `--debug-gql`, `--version`.

## Architecture

```text
twitch-drops-miner\
    Directory.Build.props               Version unique propagée à .NET et à l’installateur
    TwitchDropsMiner.slnx               Solution .NET 10 (x64)
    build.ps1                           Publication self-contained + compilation Inno Setup 6
    apercu.png                          Aperçu de l’interface Windows 11
    src\
        TwitchDropsMiner.Core\          Moteur GQL, PubSub shardé, minage HLS, cache, stockage, i18n
        TwitchDropsMiner.App\           Interface WinUI 3 (Mica, WebView2, Tray natif Win32)
    installer\
        TwitchDropsMiner.iss            Script Inno Setup 6 (lzma2/ultra64)
    assets\
        icons\                          Icônes d’état (.ico / .png)
        lang\                           Fichiers de traduction JSON
    legacy\                             Archive complète de la version Python d’origine
    CHANGELOG.md                        Historique des versions
```

## Recompiler

Prérequis de développement : **SDK .NET 10** (`win-x64`) et **Inno Setup 6**.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Le script lit la version dans `Directory.Build.props`, génère la publication autonome dans `publish\` puis l’installateur `dist\TwitchDropsMiner-Setup-<version>.exe`.

## Crédits

Basé sur le projet open-source [DevilXD/TwitchDropsMiner](https://github.com/DevilXD/TwitchDropsMiner).
