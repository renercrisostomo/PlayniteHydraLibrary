using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using HydraPlaynite.Models;
using HydraPlaynite.Services;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;

namespace HydraPlaynite.Client
{
    /// <summary>
    /// Controlador de instalação que solicita confirmação ao usuário, abre o cliente Hydra Launcher
    /// sem bloquear a interface do Playnite e monitora a conclusão do download ou vinculação do executável.
    /// </summary>
    public class HydraInstallController : InstallController
    {
        public const int WatcherPollIntervalMilliseconds = 2000;

        private static readonly ConcurrentDictionary<Guid, byte> activeInstallGameIds = new ConcurrentDictionary<Guid, byte>();

        private readonly HydraRepository repository;
        private readonly HydraClient client;
        private readonly HydraLocalizer localizer;
        private readonly ILogger logger;
        private readonly IPlayniteAPI api;
        private readonly Func<bool> confirmationPromptOverride;
        private readonly Func<HydraGameRecord> recordLookupOverride;
        private CancellationTokenSource watcherToken;
        private string lastDatabaseSignature;
        private HydraGameRecord lastDetectedInstalledRecord;

        public bool WasInstalledInvoked { get; private set; }
        public bool WasCancelledByUser { get; private set; }
        public string InstalledDirectoryResult { get; private set; }

        public HydraInstallController(
            Game game,
            HydraRepository repository,
            HydraClient client,
            HydraLocalizer localizer = null,
            ILogger logger = null,
            IPlayniteAPI api = null,
            Func<bool> confirmationPromptOverride = null,
            Func<HydraGameRecord> recordLookupOverride = null) : base(game)
        {
            this.repository = repository;
            this.client = client;
            this.localizer = localizer;
            this.logger = logger;
            this.api = api;
            this.confirmationPromptOverride = confirmationPromptOverride;
            this.recordLookupOverride = recordLookupOverride;
            Name = GetLocalizedText("LOCPlayniteHydra_ActionInstall", "Install using Hydra client");
        }

        public static bool IsInstallActive(Guid gameId)
        {
            return gameId != Guid.Empty && activeInstallGameIds.ContainsKey(gameId);
        }

        public override void Dispose()
        {
            if (Game != null && Game.Id != Guid.Empty)
            {
                byte removed;
                activeInstallGameIds.TryRemove(Game.Id, out removed);
            }

            if (watcherToken != null)
            {
                watcherToken.Cancel();
            }
        }

        public override void Install(InstallActionArgs args)
        {
            Dispose();
            WasInstalledInvoked = false;
            WasCancelledByUser = false;
            InstalledDirectoryResult = null;

            HydraGameRecord alreadyInstalled = TryGetInstalledRecord(forceReloadDb: true);
            if (alreadyInstalled != null)
            {
                CompleteInstallation(alreadyInstalled);
                return;
            }

            if (client == null || !client.IsInstalled)
            {
                ClearInstallingState();
                throw new Exception(GetLocalizedText("LOCPlayniteHydra_ErrorClientNotFound", "Hydra Launcher installation not found."));
            }

            if (!ConfirmOpenHydraForInstall())
            {
                WasCancelledByUser = true;
                ClearInstallingState();
                return;
            }

            if (Game != null && Game.Id != Guid.Empty)
            {
                activeInstallGameIds[Game.Id] = 1;
            }

            Task.Run(() =>
            {
                try
                {
                    client.Open();
                }
                catch (Exception ex)
                {
                    if (logger != null)
                    {
                        logger.Warn(ex, "HydraInstallController: Failed to open Hydra Launcher client.");
                    }
                }
            });

            StartInstallWatcher();
        }

        public async void StartInstallWatcher()
        {
            watcherToken = new CancellationTokenSource();
            CancellationToken token = watcherToken.Token;

            try
            {
                while (!token.IsCancellationRequested)
                {
                    HydraGameRecord installedRecord = null;
                    try
                    {
                        installedRecord = await Task.Run(() => TryGetInstalledRecord(forceReloadDb: false));
                    }
                    catch (Exception ex)
                    {
                        if (logger != null)
                        {
                            logger.Warn(ex, "HydraInstallController: Failed to check install status for game " + (Game != null ? Game.Name : string.Empty));
                        }
                    }

                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    if (installedRecord != null)
                    {
                        CompleteInstallation(installedRecord);
                        return;
                    }

                    try
                    {
                        await Task.Delay(WatcherPollIntervalMilliseconds, token);
                    }
                    catch (TaskCanceledException)
                    {
                        return;
                    }
                }
            }
            finally
            {
                if (Game != null && Game.Id != Guid.Empty && token.IsCancellationRequested)
                {
                    byte removed;
                    activeInstallGameIds.TryRemove(Game.Id, out removed);
                }
            }
        }

        /// <summary>
        /// Retorna o registro instalado do Hydra apenas quando o download foi concluído
        /// e o executável existe fisicamente no disco.
        /// </summary>
        public HydraGameRecord TryGetInstalledRecord(bool forceReloadDb = false)
        {
            if (Game == null)
                return null;

            if (recordLookupOverride != null)
            {
                HydraGameRecord overridden = recordLookupOverride();
                return IsRecordReadyAndInstalled(overridden) ? overridden : null;
            }

            if (repository == null || string.IsNullOrWhiteSpace(Game.GameId))
                return null;

            string currentSignature = repository.GetDatabaseStateSignature();
            if (!forceReloadDb &&
                !string.IsNullOrEmpty(lastDatabaseSignature) &&
                string.Equals(currentSignature, lastDatabaseSignature, StringComparison.Ordinal))
            {
                return IsRecordReadyAndInstalled(lastDetectedInstalledRecord) ? lastDetectedInstalledRecord : null;
            }

            List<HydraGameRecord> records = repository.LoadAllGames();
            lastDatabaseSignature = currentSignature;
            lastDetectedInstalledRecord = null;

            if (records != null)
            {
                foreach (HydraGameRecord rec in records)
                {
                    if (rec != null && string.Equals(rec.UniqueKey, Game.GameId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (IsRecordReadyAndInstalled(rec))
                        {
                            lastDetectedInstalledRecord = rec;
                            return rec;
                        }
                        break;
                    }
                }
            }

            return null;
        }

        private static bool IsRecordReadyAndInstalled(HydraGameRecord record)
        {
            return record != null &&
                   !record.IsDeleted &&
                   !string.IsNullOrWhiteSpace(record.ExecutablePath) &&
                   File.Exists(record.ExecutablePath);
        }

        private bool ConfirmOpenHydraForInstall()
        {
            if (confirmationPromptOverride != null)
            {
                return confirmationPromptOverride();
            }

            if (api == null || api.Dialogs == null)
            {
                return true;
            }

            string gameTitle = Game != null && !string.IsNullOrWhiteSpace(Game.Name)
                ? Game.Name
                : "Game";

            string title = GetLocalizedText(
                "LOCPlayniteHydra_DialogInstallTitle",
                "Install via Hydra");

            bool isRecomp = HydraGameRecord.IsRecompGame(Game);
            string messageTemplate = isRecomp
                ? GetLocalizedText(
                    "LOCPlayniteHydra_DialogInstallMessageRecomp",
                    "To install \"{0}\", download the ROM and install the \"PC version\" in Hydra Launcher. Playnite will mark it as installed automatically once ready.")
                : GetLocalizedText(
                    "LOCPlayniteHydra_DialogInstallMessage",
                    "To install \"{0}\", download the game or select its executable in Hydra Launcher. Playnite will mark it as installed automatically once ready.");

            string message = string.Format(messageTemplate, gameTitle);

            MessageBoxOption openHydraOption = new MessageBoxOption(
                GetLocalizedText("LOCPlayniteHydra_DialogBtnOpenHydra", "Open Hydra"),
                true,
                false);

            MessageBoxOption cancelOption = new MessageBoxOption(
                GetLocalizedText("LOCPlayniteHydra_DialogBtnCancel", "Cancel"),
                false,
                true);

            List<MessageBoxOption> options = new List<MessageBoxOption>
            {
                openHydraOption,
                cancelOption
            };

            MessageBoxOption selected = api.Dialogs.ShowMessage(
                message,
                title,
                MessageBoxImage.Information,
                options);

            return selected != null && !selected.IsCancel && ReferenceEquals(selected, openHydraOption);
        }

        private void ClearInstallingState()
        {
            if (Game == null)
                return;

            RunOnUiThread(() =>
            {
                if (Game != null)
                {
                    Game.IsInstalling = false;
                    UpdateGameInDatabase();
                }
            });

            if (api != null && api.Database != null)
            {
                Task.Run(async () =>
                {
                    await Task.Delay(150);
                    RunOnUiThread(() =>
                    {
                        if (Game != null && Game.IsInstalling)
                        {
                            Game.IsInstalling = false;
                            UpdateGameInDatabase();
                        }
                    });
                });
            }
        }

        private void CompleteInstallation(HydraGameRecord installedRecord)
        {
            string installDir = !string.IsNullOrWhiteSpace(installedRecord.InstallDirectory)
                ? installedRecord.InstallDirectory
                : (!string.IsNullOrWhiteSpace(installedRecord.ExecutablePath) ? Path.GetDirectoryName(installedRecord.ExecutablePath) : null);

            WasInstalledInvoked = true;
            InstalledDirectoryResult = installDir;
            Dispose();

            RunOnUiThread(() =>
            {
                if (Game != null)
                {
                    Game.IsInstalling = false;
                    Game.IsInstalled = true;
                    if (!string.IsNullOrWhiteSpace(installDir))
                    {
                        Game.InstallDirectory = installDir;
                    }
                    if (installedRecord.InstalledSizeInBytes != null && installedRecord.InstalledSizeInBytes > 0)
                    {
                        Game.InstallSize = installedRecord.InstalledSizeInBytes;
                    }
                    UpdateGameInDatabase();
                }

                try
                {
                    GameInstallationData data = new GameInstallationData
                    {
                        InstallDirectory = installDir
                    };
                    InvokeOnInstalled(new GameInstalledEventArgs(data));
                }
                catch (NullReferenceException)
                {
                }
            });
        }

        private void UpdateGameInDatabase()
        {
            if (Game == null || api == null || api.Database == null || api.Database.Games == null)
                return;

            try
            {
                api.Database.Games.Update(Game);
            }
            catch (Exception ex)
            {
                if (logger != null)
                {
                    logger.Warn(ex, "HydraInstallController: Failed to update game state in Playnite database.");
                }
            }
        }

        private static void RunOnUiThread(Action action)
        {
            if (action == null)
                return;

            try
            {
                Application app = Application.Current;
                if (app != null && app.Dispatcher != null && !app.Dispatcher.CheckAccess())
                {
                    app.Dispatcher.BeginInvoke(action);
                    return;
                }
            }
            catch
            {
            }

            action();
        }

        private string GetLocalizedText(string key, string fallback)
        {
            return localizer != null ? localizer.Get(key, fallback) : fallback;
        }
    }
}
