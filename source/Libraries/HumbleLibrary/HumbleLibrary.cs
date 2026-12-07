using HumbleLibrary.Models;
using HumbleLibrary.Services;
using Playnite.Common;
using Playnite.SDK;
using Playnite.SDK.Data;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using PlayniteExtensions.Common;

namespace HumbleLibrary
{
    public class ImportableTroveGame : GameMetadata
    {
        public TroveGame TroveData { get; set; }
    }

    public class InstalledTroveGame : Game
    {
        public string Executable { get; set; }
    }

    public static class Extensions
    {
        public static bool SupportsHumbleApp(this Game game)
        {
            return game.GameId.EndsWith("_trove", StringComparison.OrdinalIgnoreCase) || game.GameId.EndsWith("_collection", StringComparison.OrdinalIgnoreCase);
        }
    }

    [LoadPlugin]
    public class HumbleLibrary : LibraryPluginBase<HumbleLibrarySettingsViewModel>
    {
        public string UserAgent { get; }

        public string ExtrasFile { get; set; }

        public string PlatformCacheFile { get; set; }

        public const string ExtrasPrefix = "humble_extras";

        public const string ExtrasSource = "Humble Extras";

        public const string LibraryLinkName = "Humble Library";

        public const string LibraryUrl = @"https://www.humblebundle.com/home/library";

        public HumbleLibrary(IPlayniteAPI api) : base(
            "Humble",
            Guid.Parse("96e8c4bc-ec5c-4c8b-87e7-18ee5a690626"),
            new LibraryPluginProperties { CanShutdownClient = false, HasCustomizedGameImport = true, HasSettings = true },
            new HumbleClient(),
            Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), "Resources", "icon.png"),
            (_) => new HumbleLibrarySettingsView(),
            api)
        {
            SettingsViewModel = new HumbleLibrarySettingsViewModel(this, PlayniteApi);
            UserAgent = $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/96.0.4664.110 Safari/537.36 Playnite/{api.ApplicationInfo.ApplicationVersion.ToString(2)}";
            ExtrasFile = Path.Combine(GetPluginUserDataPath(), "extras.dat");
            PlatformCacheFile = Path.Combine(GetPluginUserDataPath(), "platforms.json");
        }

        public List<InstalledTroveGame> GetInstalledGames()
        {
            if (!Client.IsInstalled)
            {
                throw new Exception("Humble App installation not found.");
            }

            var configPath = HumbleClient.HumbleConfigPath;
            if (!File.Exists(configPath))
            {
                throw new Exception("Humble config file not found.");
            }

            HumbleAppConfig appConfig = null;
            try
            {
                appConfig = Serialization.FromJsonFile<HumbleAppConfig>(configPath);
            }
            catch (Exception e)
            {
                Logger.Error(e, "Failed read Humble App config.");
                throw new Exception("Failed read Humble App config.");
            }

            var games = new List<InstalledTroveGame>();
            foreach (var entry in appConfig.GameCollection4.Where(a => a.status == "downloaded" || a.status == "installed"))
            {
                string exePath = string.Empty;
                if (!entry.filePath.IsNullOrEmpty())
                {
                    exePath = Paths.FixSeparators(Path.Combine(entry.filePath, entry.executablePath));
                }
                else
                {
                    // This is for installs created by older Humble App versions
                    exePath = Paths.FixSeparators(Path.Combine(entry.downloadFilePath, entry.machineName, entry.executablePath));
                }

                var installDir = Path.GetDirectoryName(exePath);
                if (!Directory.Exists(installDir))
                {
                    continue;
                }

                games.Add(new InstalledTroveGame
                {
                    Name = entry.gameName,
                    GameId = entry.machineName,
                    InstallDirectory = installDir,
                    Executable = exePath,
                    IsInstalled = true
                });
            }

            return games;
        }

        /// <summary>
        /// Games from the redesigned library are keyed by Humble's content id, which is the same for every owner of
        /// the product. Before 2026 the id was "{machine_name}_{human_name}"; the new site no longer exposes machine
        /// names, so those entries are matched by name and moved to the new id (see AdoptOldEntry).
        /// </summary>
        private static string GetGameId(LibraryItem item)
        {
            return item.contentId.IsNullOrEmpty() ? item.id : item.contentId;
        }

        private static string GetOldTroveGameId(TroveGame troveGame)
        {
            return $"{troveGame.machine_name}_{troveGame.human_name}_TROVE";
        }

        public List<ImportableTroveGame> GetTroveGames()
        {
            var catalogUrlBase = @"https://humblebundle.com/client/catalog?index=";
            var games = new List<ImportableTroveGame>();
            using (var webClient = new WebClient { Encoding = Encoding.UTF8 })
            {
                webClient.Headers["User-Agent"] = UserAgent;
                var index = 0;
                string pageData;
                try
                {
                    pageData = webClient.DownloadString(catalogUrlBase + index);
                }
                catch (WebException e)
                {
                    // Humble ended Trove; the redesigned site no longer serves the catalog.
                    Logger.Warn($"Humble Trove catalog is not available ({e.Message}); no Trove games imported.");
                    return games;
                }

                while (!pageData.IsNullOrEmpty())
                {
                    if (Serialization.TryFromJson<List<TroveGame>>(pageData, out var troveGames))
                    {
                        if (!troveGames.HasItems())
                        {
                            break;
                        }

                        foreach (var troveGame in troveGames)
                        {
                            var game = new ImportableTroveGame
                            {
                                TroveData = troveGame,
                                Name = troveGame.human_name.RemoveTrademarks(),
                                GameId = troveGame.machine_name,
                                Description = troveGame.description_text,
                                Publishers = troveGame.publishers?.Select(a => new MetadataNameProperty(a.publisher_name)).Cast<MetadataProperty>().ToHashSet(),
                                Developers = troveGame.developers?.Select(a => new MetadataNameProperty(a.developer_name)).Cast<MetadataProperty>().ToHashSet(),
                                Source = new MetadataNameProperty("Humble"),
                                Platforms = new HashSet<MetadataProperty> { new MetadataSpecProperty("pc_windows") }
                            };

                            games.Add(game);
                        }
                    }
                    else
                    {
                        Logger.Error("Failed to parse trove games page data:");
                        Logger.Debug(pageData);
                        break;
                    }

                    index++;
                    pageData = webClient.DownloadString(catalogUrlBase + index);
                }
            }

            return games.OrderBy(a => a.Name).ToList();
        }

        /// <summary>
        /// The DRM-free games to import: DRM-free items with a Windows download. With "ignore third-party store
        /// games" on, a game that also came with a store key (Steam, GOG, ...) is left to that store's library, unless
        /// "import DRM-free versions" is on too.
        /// </summary>
        public List<LibraryItem> GetLibraryGames(List<LibraryItem> items)
        {
            var keyTitles = new HashSet<string>(
                items.Where(a => a.IsKey && !a.title.IsNullOrEmpty()).Select(a => NormalizeTitle(a.title)),
                StringComparer.OrdinalIgnoreCase);
            var selected = new List<LibraryItem>();
            var addedTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items.Where(a => a.IsDrmFree && !a.title.IsNullOrEmpty()))
            {
                if (item.platforms?.Contains("windows") != true)
                {
                    continue;
                }

                var title = NormalizeTitle(item.title);
                if (SettingsViewModel.Settings.IgnoreThirdPartyStoreGames &&
                    !SettingsViewModel.Settings.ImportThirdPartyDrmFree &&
                    keyTitles.Contains(title))
                {
                    continue;
                }

                if (addedTitles.Add(title))
                {
                    selected.Add(item);
                }
            }

            return selected;
        }

        // Key titles often carry a suffix the DRM-free title doesn't ("Game Steam Key", "Game (Steam)").
        private static string NormalizeTitle(string title)
        {
            var name = title.RemoveTrademarks().Trim();
            name = Regex.Replace(name, @"\s*\(?(Steam|GOG|Epic|Origin|Uplay|Ubisoft)\)?\s*(Key)?$", string.Empty, RegexOptions.IgnoreCase);
            name = Regex.Replace(name, @"\s+Key$", string.Empty, RegexOptions.IgnoreCase);
            return name.Trim();
        }

        /// <summary>
        /// Moves an entry imported before 2026 ("{machine_name}_{human_name}") to the new content id, so its
        /// playtime, categories and install state are kept.
        /// </summary>
        private Game AdoptOldEntry(LibraryItem item, string gameId)
        {
            var suffix = "_" + item.title;
            var old = PlayniteApi.Database.Games.FirstOrDefault(a =>
                a.PluginId == Id &&
                a.GameId != gameId &&
                !a.GameId.StartsWith(ExtrasPrefix) &&
                !a.SupportsHumbleApp() &&
                a.GameId.EndsWith(suffix, StringComparison.Ordinal));
            if (old == null)
            {
                return null;
            }

            Logger.Info($"Humble: {old.GameId} -> {gameId}");
            old.GameId = gameId;
            PlayniteApi.Database.Games.Update(old);
            return old;
        }

        private Dictionary<string, List<string>> LoadPlatformCache()
        {
            try
            {
                if (File.Exists(PlatformCacheFile))
                {
                    return Serialization.FromJsonFile<Dictionary<string, List<string>>>(PlatformCacheFile) ?? new Dictionary<string, List<string>>();
                }
            }
            catch (Exception e)
            {
                Logger.Warn(e, "Humble platform cache could not be read; content pages will be read again.");
            }

            return new Dictionary<string, List<string>>();
        }

        private void SavePlatformCache(Dictionary<string, List<string>> cache)
        {
            try
            {
                FileSystem.PrepareSaveFile(PlatformCacheFile);
                File.WriteAllText(PlatformCacheFile, Serialization.ToJson(cache));
            }
            catch (Exception e)
            {
                Logger.Warn(e, "Humble platform cache could not be saved.");
            }
        }

        private List<LibraryItem> GetLibraryItems(CancellationToken cancellationToken)
        {
            using (var view = PlayniteApi.WebViews.CreateOffscreenView(
                       new WebViewSettings
                       {
                           JavaScriptEnabled = true,
                           UserAgent = UserAgent
                       }))
            {
                var api = new HumbleAccountClient(view);
                var cache = LoadPlatformCache();
                var items = api.GetLibrary(true, cache, cancellationToken);
                SavePlatformCache(cache);
                return items;
            }
        }

        public override IEnumerable<Game> ImportGames(LibraryImportGamesArgs args)
        {
            var importedGames = new List<Game>();
            Exception importError = null;
            if (!SettingsViewModel.Settings.ConnectAccount)
            {
                return importedGames;
            }

            try
            {
                using (PlayniteApi.Database.BufferedUpdate())
                {
                    if (SettingsViewModel.Settings.ImportGeneralLibrary)
                    {
                        var items = GetLibraryItems(args.CancelToken);
                        var gameItems = GetLibraryGames(items);
                        foreach (var item in gameItems)
                        {
                            var gameId = GetGameId(item);
                            if (PlayniteApi.ApplicationSettings.GetGameExcludedFromImport(gameId, Id))
                            {
                                continue;
                            }

                            var alreadyImported = PlayniteApi.Database.Games.FirstOrDefault(a => a.PluginId == Id && a.GameId == gameId)
                                ?? AdoptOldEntry(item, gameId);
                            if (alreadyImported == null)
                            {
                                importedGames.Add(PlayniteApi.Database.ImportGame(new GameMetadata()
                                {
                                    Name = item.title.RemoveTrademarks(),
                                    GameId = gameId,
                                    Source = new MetadataNameProperty("Humble"),
                                    Platforms = new HashSet<MetadataProperty> { new MetadataSpecProperty("pc_windows") },
                                    Links = new List<Link> { new Link(LibraryLinkName, HumbleAccountClient.ContentUrlPrefix + item.id) }
                                }, this));
                            }
                        }

                        Logger.Info($"Humble: {items.Count(a => a.IsDrmFree)} DRM-free items, {gameItems.Count} Windows games, {importedGames.Count} new.");
                    }
                }
            }
            catch (Exception e)
            {
                Logger.Error(e, "Failed to import general library Humble games.");
                importError = e;
            }

            try
            {
                if (SettingsViewModel.Settings.ImportTroveGames)
                {
                    using (PlayniteApi.Database.BufferedUpdate())
                    {
                        // Trove games can be listed without the Humble App; only install state needs it.
                        var installedGames = Client.IsInstalled ? GetInstalledGames() : new List<InstalledTroveGame>();
                        foreach (var troveGame in GetTroveGames())
                        {
                            var installed = installedGames.FirstOrDefault(a => a.GameId == troveGame.GameId);
                            if (installed != null)
                            {
                                troveGame.IsInstalled = installed.IsInstalled;
                                troveGame.InstallDirectory = installed.InstallDirectory;
                            }

                            var alreadyImported = PlayniteApi.Database.Games.FirstOrDefault(a => a.PluginId == Id && a.GameId == troveGame.GameId);
                            if (alreadyImported == null)
                            {
                                // Need to check for old pre-Humble App trove IDs and fix them
                                var oldId = GetOldTroveGameId(troveGame.TroveData);
                                alreadyImported = PlayniteApi.Database.Games.FirstOrDefault(a => a.PluginId == Id && a.GameId == oldId);
                                if (alreadyImported != null)
                                {
                                    Logger.Warn($"{alreadyImported.GameId} -> {troveGame.GameId}");
                                    alreadyImported.GameId = troveGame.GameId;
                                    PlayniteApi.Database.Games.Update(alreadyImported);
                                }
                            }

                            if (alreadyImported == null)
                            {
                                if (PlayniteApi.ApplicationSettings.GetGameExcludedFromImport(troveGame.GameId, Id))
                                {
                                    continue;
                                }

                                importedGames.Add(PlayniteApi.Database.ImportGame(troveGame, this));
                            }
                            else
                            {
                                if (installed != null && (alreadyImported.IsInstalled != troveGame.IsInstalled || alreadyImported.InstallDirectory != troveGame.InstallDirectory))
                                {
                                    alreadyImported.IsInstalled = troveGame.IsInstalled;
                                    alreadyImported.InstallDirectory = troveGame.InstallDirectory;
                                    PlayniteApi.Database.Games.Update(alreadyImported);
                                }
                                else if (installed == null && alreadyImported.IsInstalled)
                                {
                                    alreadyImported.IsInstalled = false;
                                    alreadyImported.InstallDirectory = null;
                                    PlayniteApi.Database.Games.Update(alreadyImported);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Logger.Error(e, "Failed to import Humble Trove games.");
                importError = e;
            }

            if (importError != null)
            {
                PlayniteApi.Notifications.Add(new NotificationMessage(
                    ImportErrorMessageId,
                    string.Format(PlayniteApi.Resources.GetString("LOCLibraryImportError"), Name) +
                    System.Environment.NewLine + importError.Message,
                    NotificationType.Error,
                    () => OpenSettingsView()));
            }
            else
            {
                PlayniteApi.Notifications.Remove(ImportErrorMessageId);
            }

            return importedGames;
        }

        public override ISettings GetSettings(bool firstRunSettings)
        {
            return SettingsViewModel;
        }

        public override IEnumerable<PlayController> GetPlayActions(GetPlayActionsArgs args)
        {
            if (args.Game.PluginId != Id)
            {
                yield break;
            }

            if (args.Game.SupportsHumbleApp())
            {
                if (SettingsViewModel.Settings.LaunchViaHumbleApp)
                {
                    yield return new AutomaticPlayController(args.Game)
                    {
                        Type = AutomaticPlayActionType.Url,
                        TrackingMode = TrackingMode.Directory,
                        TrackingPath = args.Game.InstallDirectory,
                        Name = ResourceProvider.GetString(LOC.HumbleStartUsingClient).Format("Humble"),
                        Path = $"humble://launch/{args.Game.GameId}"
                    };
                }
                else
                {
                    var installed = GetInstalledGames().FirstOrDefault(a => a.GameId == args.Game.GameId);
                    if (installed != null)
                    {
                        yield return new AutomaticPlayController(args.Game)
                        {
                            Type = AutomaticPlayActionType.File,
                            TrackingMode = TrackingMode.Directory,
                            TrackingPath = installed.InstallDirectory,
                            Name = $"Start {args.Game.Name}",
                            WorkingDir = installed.InstallDirectory,
                            Path = installed.Executable
                        };
                    }
                }
            }
        }

        public override IEnumerable<InstallController> GetInstallActions(GetInstallActionsArgs args)
        {
            if (args.Game.PluginId != Id)
            {
                yield break;
            }

            yield return new HumbleInstallController(args.Game, this);
        }

        public override IEnumerable<UninstallController> GetUninstallActions(GetUninstallActionsArgs args)
        {
            if (args.Game.PluginId != Id)
            {
                yield break;
            }

            yield return new HumbleUninstallController(args.Game, this);
        }
    }
}
