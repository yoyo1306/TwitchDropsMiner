# Changelog

## [2.0.3] — 2026-12-08

### Fiabilité, ergonomie & versioning centralisé
- **Versioning centralisé (`Directory.Build.props`)** : une seule source de vérité propagée automatiquement aux projets `.NET` (`Core` + `App`), au badge de la barre de titre, à `--version` et à l’installateur Inno Setup (`build.ps1`).
- **Journal d'activité calé ligne par ligne** : hauteur de ligne fixe (`20 DIP`, `BlockLineHeight`), zone d’affichage de 6 lignes exactes (`120 DIP`) et défilement par cran (molette et barre de défilement) sans jamais couper la ligne du haut ou du bas.
- **Options épurées** : suppression du bloc explicatif « Comment ça fonctionne ».
- **Audit & durcissement complet (13 correctifs)** :
  - **Zone de notification (`TrayIconManager`)** : verrouillage thread-safe + compteur de génération pour éviter qu’une notification de drop ne supprime l’icône si l’app est réduite dans le tray, plus `PostMessage(WM_NULL)` pour fermer proprement le menu contextuel.
  - **Fermeture asynchrone sans blocage UI** : `AppWindow_Closing` passe désormais par `ForceExitAsync()` au lieu de bloquer le thread UI avec `.GetAwaiter().GetResult()`, et `RunSessionLoopAsync` attend l’arrêt propre de `WatchLoopAsync` sur redémarrage/fermeture.
  - **Réseau & PubSub** : horodatages `PING`/`PONG` atomiques (`Interlocked`), libération différée de l’ancien `HttpClient` lors d’un changement de qualité de connexion, protection contre un échec isolé de `GetLiveStreamsAsync`/`BulkCheckOnlineAsync` et champs `broadcastSettings`/`broadcaster` nullables.
  - **Stockage & priorités** : verrous d’écriture atomique sur `log.txt`, `settings.json` et `session.json`, `DateTimeOffset` en `InvariantCulture` dans `ImageCacheService` (`IDisposable`), correspondance insensible à la casse dans Priorités/Exclusions avec retrait mutuel automatique entre les deux listes, mise à jour en direct des libellés du menu tray au changement de langue, et protection contre la fermeture anticipée/presse-papiers dans `TwitchLoginWindow`.

## [2.0.2] — 2026-12-07

### Correctifs zone de notification & icône Fluent 3D
- **Exclusivité barre des tâches / zone de notification** :
  - `MinimizeToTray()` utilise désormais `AppWindow.IsShownInSwitchers = false` + `AppWindow.Hide()` pour retirer proprement l’application de la barre des tâches et d’Alt+Tab.
  - `RestoreFromTray()` masque automatiquement l’icône de la zone de notification (`_tray.Hide()`) et réactive `AppWindow.IsShownInSwitchers = true` + `AppWindow.Show()`.
  - Les notifications de drop affichées alors que la fenêtre est ouverte retirent automatiquement l’icône temporaire après 8 secondes.
- **Nouvelle icône Windows 11 Fluent 3D** (pioche + gemme violette `#9146FF`) et déclinaison des 5 icônes d’état multi-résolutions (`16` à `256 px`).
- **Interface épurée** : suppression de la ligne de sous-titre dans la carte d’état du tableau de bord, de la barre de pied de page inférieure, ainsi que des boutons redondants « Recharger » et « Zone de notification » dans la barre de titre. Le bouton natif **Réduire (`−`)** envoie désormais directement l’application dans la zone de notification (réglage dédié **Réduire dans le tray à la réduction (`−`)** dans les Options, activé par défaut).
- **Correction des scintillements dans « Chaînes suivies »** : synchronisation différentielle sur place (`INotifyPropertyChanged` + `Mode=OneWay`), suppression des transitions d’ajout/suppression du `ListView`, fusion des rafales d’événements PubSub `viewcount` et filtrage des mises à jour sans changement de spectateurs.
- **Cartes de drops multi-récompenses soignées** : redimensionnement adaptatif des icônes (`1` à `3+` récompenses) avec cadre discret, pastille `+N` avec infobulle complète pour les lots de 4+ objets (zéro rognage) et coche monochrome `✓` héritant la couleur du texte.
- **Données à jour et fiables dès le lancement** : initialisation des cookies de session (`unique_id`, `auth-token`, `persistent`), nouveau `Client-Session-Id` par lancement, en-tête `Cache-Control: no-cache, no-store, max-age=0`, nouvelles tentatives automatiques sur les `server error` / réponses nulles d’`Inventory` et de `DropCampaignDetails` (limité à 2 lots simultanés), correction de `DeepMerge` (une clé `null` n’écrase plus une valeur existante) et synchronisation live immédiate via `DropCurrentSessionContext`.

## [2.0.1] — 2026-12-07

### Correctifs de stabilité & ergonomie
- **Correction du crash `LayoutCycleException (0x88000FA8)` dans l’onglet Inventaire** lorsque tous les filtres affichent l’ensemble des campagnes (100+) simultanément :
  - Remplacement du `StackPanel` non virtualisé par un `ListView` virtualisé (`VirtualizingStackPanel`).
  - Suppression des `ScrollViewer` horizontaux imbriqués au profit d’une grille déterministe par rangées de 4 drops et de barres de progression légères.
  - Chargement différé des jaquettes et icônes uniquement pour les cartes visibles (`ContainerContentChanging`), limité à 6 téléchargements concurrents (`ImageCacheService`), avec `DecodePixelWidth` borné en mémoire.
  - Mise à jour ciblée des drops en cours (`INotifyPropertyChanged`) sans reconstruire l’inventaire.
- **Virtualisation de la liste des chaînes suivies** (jusqu’à 199 chaînes) et protection globale `UnhandledException` + `TaskScheduler.UnobservedTaskException` journalisée dans `log.txt`, validation stricte des URLs/dates/presse-papiers.
- **Nouvelle colonne « Jeux disponibles » dans l’onglet Priorités** :
  - Affiche l’ensemble des jeux découverts dans les campagnes avec nombre de campagnes, état (*Actif* / *À venir*, *Lié* / *Non lié*), recherche instantanée, filtre *Liés uniquement* et boutons 1-clic **+ Priorité** et **Exclure**.
  - Ouverture automatique des suggestions dès le focus sur les champs `AutoSuggestBox`.

## [2.0.0] — 2026-12-07

### Modernisation complète Windows 11 (.NET 10 / WinUI 3)
- **Réécriture native C# / .NET 10 (`win-x64`, `self-contained`)** : suppression totale des dépendances Python, Tkinter, PIL, `pystray` et `zendriver`. L’ancienne base Python est archivée dans `legacy/`.
- **Interface WinUI 3 style WinUI Gallery** :
  - Fond **Mica** natif, barre de titre personnalisée (`ExtendsContentIntoTitleBar` + zones `Passthrough` vérifiées) avec navigation intégrée (`Tableau de bord`, `Inventaire`, `Priorités`).
  - Thème **Clair / Sombre / Système** mémorisé avec adaptation dynamique des cartes, bordures et badges.
  - Chiffres tabulaires (`Typography.NumeralAlignment="Tabular"`) à largeur fixe pour les compteurs, pourcentages et temps restants.
  - Tiroir **Options** intégré style Paramètres Windows 11 (`ToggleSwitch`, cartes de réglages, proxy, qualité de connexion, options avancées, déconnexion et aide).
- **Authentification native sans pilote navigateur** :
  - Fenêtre **WebView2** intégrée (composant natif Windows 11) capturant automatiquement le jeton `#access_token`, avec repli **OAuth Device Code** (`twitch.tv/activate`).
  - Chiffrement du jeton enregistré via DPAPI Windows (`CryptProtectData`).
- **Moteur complet (`TwitchDropsMiner.Core`)** :
  - Client GraphQL avec rate limiter (5 req/s), requêtes par lots de 20, backoff exponentiel et gestion des erreurs Twitch.
  - Pool PubSub shardé (jusqu’à 8 WebSockets, 50 topics/socket, 199 chaînes suivies en temps réel).
  - Minage HLS sans vidéo/audio (`HEAD` toutes les 20 s), repli `DropCurrentSessionContext`, chaînes de prérequis, Auto-Claim, tâche de maintenance planifiée et cache d’images disque (7 jours).
- **Intégration Windows & Installateur Inno Setup 6** :
  - Helper `AppPaths` (mode portable vs `%LOCALAPPDATA%\TwitchDropsMiner\` en installation `Program Files`).
  - Instance unique avec mise au premier plan au second lancement, zone de notification Win32 avec les 5 icônes d’état, option *Réduire dans le tray à la fermeture (`×`)* et arrêt propre sur `WM_QUERYENDSESSION`.
  - Script `build.ps1` et installateur `installer/TwitchDropsMiner.iss` (`lzma2/ultra64`, `WizardStyle=modern dynamic`, raccourci racine Menu Démarrer sans sous-dossier ni raccourci Désinstaller).
