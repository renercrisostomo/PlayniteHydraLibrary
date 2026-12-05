using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using HydraPlaynite.Client;
using HydraPlaynite.Models;
using HydraPlaynite.Services;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using Xunit;

namespace HydraPlaynite.Tests
{
    public class HydraLibraryTests
    {
        [Fact]
        public void SnappyDecompressor_DecodesVarintAndLiteralCopyTags()
        {
            byte[] varintBytes = new byte[] { 0xAC, 0x02 };
            int pos = 0;
            int value = SnappyDecompressor.ReadVarint32(varintBytes, ref pos, varintBytes.Length);
            Assert.Equal(300, value);

            byte[] snappyInput = new byte[] { 8, (3 << 2) | 0, (byte)'A', (byte)'B', (byte)'C', (byte)'D', (0 << 2) | 1, 4 };
            byte[] decompressed = SnappyDecompressor.Decompress(snappyInput, 0, snappyInput.Length);
            Assert.NotNull(decompressed);
            Assert.Equal("ABCDABCD", Encoding.ASCII.GetString(decompressed));
        }

        [Fact]
        public void LevelDbReader_ExtractsGameJsonAndParsesPlaytime()
        {
            string rawJson = "!games!steam:1001\0{\"title\":\"Sample Game\",\"shop\":\"steam\",\"objectId\":\"1001\",\"playTimeInMilliseconds\":3600000}";
            List<string> extracted = LevelDbFileReader.ExtractBalancedJsonObjects(Encoding.UTF8.GetBytes(rawJson));
            Assert.Equal(1, extracted.Count);

            Dictionary<string, string> fields = HydraJsonParser.ParseTopLevelJson(extracted[0]);
            HydraGameRecord rec = HydraGameRecord.FromMergedDictionary("steam:1001", fields, null, null);
            Assert.Equal("steam:1001", rec.UniqueKey);
            Assert.Equal(3600UL, rec.GetPlaytimeInSeconds());
        }

        [Fact]
        public void LevelDbReader_ReconstructsLogRecordSplitAcross32KbBoundary()
        {
            string json = "{\"title\":\"Sample Adventure\",\"shop\":\"steam\",\"objectId\":\"1002\",\"playTimeInMilliseconds\":120000}";
            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
            int firstPartLen = 20;
            int secondPartLen = jsonBytes.Length - firstPartLen;

            byte[] logBuffer = new byte[32768 + 7 + secondPartLen];
            int firstRecordOffset = 32768 - 7 - firstPartLen;

            int padPayloadLen = firstRecordOffset - 7;
            logBuffer[4] = (byte)(padPayloadLen & 0xFF);
            logBuffer[5] = (byte)((padPayloadLen >> 8) & 0xFF);
            logBuffer[6] = 1;

            logBuffer[firstRecordOffset + 4] = (byte)(firstPartLen & 0xFF);
            logBuffer[firstRecordOffset + 5] = (byte)((firstPartLen >> 8) & 0xFF);
            logBuffer[firstRecordOffset + 6] = 2;
            Buffer.BlockCopy(jsonBytes, 0, logBuffer, firstRecordOffset + 7, firstPartLen);

            logBuffer[32768 + 4] = (byte)(secondPartLen & 0xFF);
            logBuffer[32768 + 5] = (byte)((secondPartLen >> 8) & 0xFF);
            logBuffer[32768 + 6] = 4;
            Buffer.BlockCopy(jsonBytes, firstPartLen, logBuffer, 32768 + 7, secondPartLen);

            byte[] reconstructed = LevelDbFileReader.ReadLogPayload(logBuffer);
            List<string> objects = LevelDbFileReader.ExtractBalancedJsonObjects(reconstructed);
            Assert.Equal(1, objects.Count);
            Assert.True(objects[0].Contains("Sample Adventure"));
        }

        [Fact]
        public void RepositoryMerge_PreventsShopAssetsCacheFromOverwritingLibraryRecord()
        {
            var merged = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

            var gameFields = HydraJsonParser.ParseTopLevelJson("{\"title\":\"Sample RPG\",\"shop\":\"steam\",\"objectId\":\"1003\",\"playTimeInMilliseconds\":50000,\"customCoverImageUrl\":\"local:custom_cover.png\"}");
            HydraRepository.MergeRecordFields(merged, "steam:1003", gameFields);

            var assetFields = HydraJsonParser.ParseTopLevelJson("{\"title\":\"Sample RPG (Cache)\",\"shop\":\"steam\",\"objectId\":\"1003\",\"coverImageUrl\":\"https://example.invalid/default.jpg\"}");
            HydraRepository.MergeRecordFields(merged, "steam:1003", assetFields);

            Assert.Equal("Sample RPG", merged["steam:1003"]["title"]);
            Assert.Equal("local:custom_cover.png", merged["steam:1003"]["customCoverImageUrl"]);
        }

        [Fact]
        public void ExecutableScoring_PrefersRootTitleExecutableOverHelperBinaries()
        {
            string tempDir = CreateTempDir("exe_score");
            try
            {
                string rootExe = Path.Combine(tempDir, "SampleGame.exe");
                string uninsExe = Path.Combine(tempDir, "unins000.exe");
                string subDir = Path.Combine(tempDir, "Engine", "Binaries", "Win64");
                Directory.CreateDirectory(subDir);
                string shippingExe = Path.Combine(subDir, "SampleGame-Win64-Shipping.exe");

                File.WriteAllBytes(rootExe, new byte[2048]);
                File.WriteAllBytes(uninsExe, new byte[4096]);
                File.WriteAllBytes(shippingExe, new byte[4096]);

                string best = HydraRepository.FindBestExecutableInFolder(tempDir, "Sample Game");
                Assert.True(string.Equals(best, rootExe, StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public void OriginDetector_ImportsHydraAndRecompGamesWhileSkippingExternalIntegrations()
        {
            var hydraNative = new HydraGameRecord { Shop = "steam", ObjectId = "100", Title = "Sample Native Game" };
            var hydraGog = new HydraGameRecord { Shop = "gog", ObjectId = "200", Title = "Sample GOG Game", HasGogInstallation = true };
            var hydraRecomp = new HydraGameRecord { Shop = "launchbox", ObjectId = "2001", Title = "Sample Recomp Game", IsEmulator = false, HasRecompilation = true };
            var externalSteam = new HydraGameRecord { Shop = "steam", ObjectId = "300", Title = "External Steam Game", HasActiveSteamImport = true };
            var externalEpic = new HydraGameRecord { Shop = "epic", ObjectId = "400", Title = "External Epic Game", HasActiveEpicImport = true };
            var emulatorRom = new HydraGameRecord { Shop = "launchbox", ObjectId = "500", Title = "Sample Emulator ROM", IsEmulator = true, HasRecompilation = false };

            Assert.True(HydraOriginDetector.ShouldImport(hydraNative));
            Assert.True(HydraOriginDetector.ShouldImport(hydraGog));
            Assert.True(HydraOriginDetector.ShouldImport(hydraRecomp));
            Assert.False(HydraOriginDetector.ShouldImport(externalSteam));
            Assert.False(HydraOriginDetector.ShouldImport(externalEpic));
            Assert.False(HydraOriginDetector.ShouldImport(emulatorRom));
        }

        [Fact]
        public void PlayActionFactory_CreatesDynamicHydraUriDirectExeAndRemovedFallbackControllers()
        {
            string tempDir = CreateTempDir("play_actions");
            string fakeExe = Path.Combine(tempDir, "sample_pc.exe");
            File.WriteAllBytes(fakeExe, new byte[] { 0x4D, 0x5A });

            try
            {
                var rec = new HydraGameRecord
                {
                    UniqueKey = "launchbox:2001",
                    Title = "Sample Recomp",
                    Shop = "launchbox",
                    ObjectId = "2001",
                    ExecutablePath = fakeExe,
                    InstallDirectory = tempDir,
                    HasRecompilation = true
                };

                var playniteGame = new Game("Sample Recomp")
                {
                    GameId = "launchbox:2001",
                    InstallDirectory = tempDir,
                    IsInstalled = true
                };

                var controllersProtocol = HydraPlayActionFactory.CreatePlayControllers(playniteGame, rec, launchViaHydraUri: true);
                Assert.Equal(1, controllersProtocol.Count);
                var protoCtrl = controllersProtocol[0] as AutomaticPlayController;
                Assert.NotNull(protoCtrl);
                Assert.Equal(AutomaticPlayActionType.Url, protoCtrl.Type);
                Assert.Equal(15, protoCtrl.InitialTrackingDelay);

                var controllersDirect = HydraPlayActionFactory.CreatePlayControllers(playniteGame, rec, launchViaHydraUri: false);
                Assert.Equal(1, controllersDirect.Count);
                var directCtrl = controllersDirect[0] as AutomaticPlayController;
                Assert.NotNull(directCtrl);
                Assert.Equal(AutomaticPlayActionType.File, directCtrl.Type);
                Assert.Equal(fakeExe, directCtrl.Path);

                var controllersRemoved = HydraPlayActionFactory.CreatePlayControllers(playniteGame, activeHydraRecord: null, launchViaHydraUri: true);
                Assert.Equal(1, controllersRemoved.Count);
                var fallbackCtrl = controllersRemoved[0] as AutomaticPlayController;
                Assert.NotNull(fallbackCtrl);
                Assert.Equal(AutomaticPlayActionType.File, fallbackCtrl.Type);
                Assert.Equal(fakeExe, fallbackCtrl.Path);
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public void Localization_AllDictionariesShareIdenticalKeysAndNonEmptyValues()
        {
            string locDir = FindLocalizationDirectory();
            var en = HydraLocalizer.ReadDictionaryFromXamlFile(Path.Combine(locDir, "en_US.xaml"));
            var pt = HydraLocalizer.ReadDictionaryFromXamlFile(Path.Combine(locDir, "pt_BR.xaml"));
            var ru = HydraLocalizer.ReadDictionaryFromXamlFile(Path.Combine(locDir, "ru_RU.xaml"));

            Assert.True(en.Count >= 24);
            Assert.Equal(en.Count, pt.Count);
            Assert.Equal(en.Count, ru.Count);

            foreach (string key in en.Keys)
            {
                Assert.True(pt.ContainsKey(key) && !string.IsNullOrWhiteSpace(pt[key]));
                Assert.True(ru.ContainsKey(key) && !string.IsNullOrWhiteSpace(ru[key]));
            }
        }

        [Fact]
        public void Uninstall_CancelDialog_ClearsUninstallingStateAndSkipsWatcher()
        {
            string tempDir = CreateTempDir("uninst_cancel");
            string fakeExe = Path.Combine(tempDir, "game.exe");
            File.WriteAllBytes(fakeExe, new byte[] { 0x4D, 0x5A });

            try
            {
                var game = new Game("Sample Game")
                {
                    Id = Guid.NewGuid(),
                    GameId = "steam:1001",
                    InstallDirectory = tempDir,
                    IsInstalled = true,
                    IsUninstalling = true
                };

                var controller = new HydraUninstallController(
                    game,
                    null,
                    new HydraClient(fakeExe),
                    confirmationPromptOverride: () => false,
                    markUninstalledWhenUnlinkedInHydra: false);

                controller.Uninstall(new UninstallActionArgs());

                Assert.True(controller.WasCancelledByUser);
                Assert.False(controller.WasUninstalledInvoked);
                Assert.False(game.IsUninstalling);
                Assert.True(game.IsInstalled);
                Assert.False(HydraUninstallController.IsUninstallActive(game.Id));
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public void Uninstall_DeletingFilesFromDisk_MarksNotInstalledInBothModes()
        {
            string tempDir = CreateTempDir("uninst_files");
            string fakeExe = Path.Combine(tempDir, "sample.exe");
            File.WriteAllBytes(fakeExe, new byte[] { 0x4D, 0x5A });

            try
            {
                var game = new Game("Sample Action Game")
                {
                    Id = Guid.NewGuid(),
                    GameId = "steam:2002",
                    InstallDirectory = tempDir,
                    IsInstalled = true
                };

                var ctrlDefault = new HydraUninstallController(game, null, new HydraClient(fakeExe), markUninstalledWhenUnlinkedInHydra: false);
                var ctrlUnlink = new HydraUninstallController(game, null, new HydraClient(fakeExe), markUninstalledWhenUnlinkedInHydra: true);

                Assert.True(ctrlDefault.IsGameCurrentlyInstalled());
                Assert.True(ctrlUnlink.IsGameCurrentlyInstalled());

                File.Delete(fakeExe);

                Assert.False(ctrlDefault.IsGameCurrentlyInstalled());
                Assert.False(ctrlUnlink.IsGameCurrentlyInstalled());

                var staleRecord = new HydraGameRecord { UniqueKey = "steam:2002", ExecutablePath = fakeExe, InstallDirectory = tempDir };
                bool syncChanged = HydraDatabaseSynchronizer.SyncInstallationState(game, staleRecord, markUninstalledWhenUnlinkedInHydra: false);
                Assert.True(syncChanged);
                Assert.False(game.IsInstalled);
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public void Uninstall_ClearingExecutableInHydra_RespectsUnlinkSetting()
        {
            string tempDir = CreateTempDir("uninst_clear");
            string fakeExe = Path.Combine(tempDir, "sandbox.exe");
            File.WriteAllBytes(fakeExe, new byte[] { 0x4D, 0x5A });

            try
            {
                var merged = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                var ldbFields = HydraJsonParser.ParseTopLevelJson("{\"title\":\"Sample Sandbox\",\"shop\":\"steam\",\"objectId\":\"3001\",\"executablePath\":\"" + fakeExe.Replace("\\", "\\\\") + "\",\"playTimeInMilliseconds\":1000}");
                HydraRepository.MergeRecordFields(merged, "steam:3001", ldbFields, allowExplicitNullClear: false);
                Assert.True(merged["steam:3001"].ContainsKey("executablePath"));

                var logNull = HydraJsonParser.ParseTopLevelJson("{\"title\":\"Sample Sandbox\",\"shop\":\"steam\",\"objectId\":\"3001\",\"executablePath\":null,\"playTimeInMilliseconds\":1000}");
                HydraRepository.MergeRecordFields(merged, "steam:3001", logNull, allowExplicitNullClear: true);
                Assert.False(merged["steam:3001"].ContainsKey("executablePath"));

                HydraRepository.MergeRecordFields(merged, "steam:3001", ldbFields, allowExplicitNullClear: true);
                var logEmpty = HydraJsonParser.ParseTopLevelJson("{\"title\":\"Sample Sandbox\",\"shop\":\"steam\",\"objectId\":\"3001\",\"executablePath\":\"\",\"playTimeInMilliseconds\":1000}");
                HydraRepository.MergeRecordFields(merged, "steam:3001", logEmpty, allowExplicitNullClear: true);
                Assert.False(merged["steam:3001"].ContainsKey("executablePath"));

                HydraRepository.MergeRecordFields(merged, "steam:3001", ldbFields, allowExplicitNullClear: true);
                var logOmitted = HydraJsonParser.ParseTopLevelJson("{\"title\":\"Sample Sandbox\",\"shop\":\"steam\",\"objectId\":\"3001\",\"playTimeInMilliseconds\":1000,\"isDeleted\":false}");
                HydraRepository.MergeRecordFields(merged, "steam:3001", logOmitted, allowExplicitNullClear: true);
                Assert.False(merged["steam:3001"].ContainsKey("executablePath"));

                var completedDl = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "steam:3001", tempDir } };
                var builtRecords = HydraRepository.BuildGameRecords(merged, completedDl);
                Assert.Equal(1, builtRecords.Count);
                Assert.True(string.IsNullOrEmpty(builtRecords[0].ExecutablePath));

                var game = new Game("Sample Sandbox")
                {
                    Id = Guid.NewGuid(),
                    GameId = "steam:3001",
                    InstallDirectory = tempDir,
                    IsInstalled = true
                };

                HydraDatabaseSynchronizer.SyncInstallationState(game, builtRecords[0], markUninstalledWhenUnlinkedInHydra: false);
                Assert.True(game.IsInstalled);

                var controllers = HydraPlayActionFactory.CreatePlayControllers(game, builtRecords[0], launchViaHydraUri: true);
                var directCtrl = controllers.Count == 1 ? controllers[0] as AutomaticPlayController : null;
                Assert.NotNull(directCtrl);
                Assert.Equal(AutomaticPlayActionType.File, directCtrl.Type);
                Assert.Equal(fakeExe, directCtrl.Path);

                HydraDatabaseSynchronizer.SyncInstallationState(game, builtRecords[0], markUninstalledWhenUnlinkedInHydra: true);
                Assert.False(game.IsInstalled);
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public void Uninstall_RemovingFromHydraLibrary_RespectsUnlinkSetting()
        {
            string tempDir = CreateTempDir("uninst_removed");
            string fakeExe = Path.Combine(tempDir, "indie.exe");
            File.WriteAllBytes(fakeExe, new byte[] { 0x4D, 0x5A });

            try
            {
                var game = new Game("Sample Indie")
                {
                    Id = Guid.NewGuid(),
                    GameId = "steam:3002",
                    InstallDirectory = tempDir,
                    IsInstalled = true
                };

                HydraDatabaseSynchronizer.SyncInstallationStateForRemovedHydraGame(game, markUninstalledWhenUnlinkedInHydra: false);
                Assert.True(game.IsInstalled);

                var fallbackControllers = HydraPlayActionFactory.CreatePlayControllers(game, activeHydraRecord: null, launchViaHydraUri: true);
                var fallbackCtrl = fallbackControllers.Count == 1 ? fallbackControllers[0] as AutomaticPlayController : null;
                Assert.NotNull(fallbackCtrl);
                Assert.Equal(AutomaticPlayActionType.File, fallbackCtrl.Type);
                Assert.Equal(fakeExe, fallbackCtrl.Path);

                HydraDatabaseSynchronizer.SyncInstallationStateForRemovedHydraGame(game, markUninstalledWhenUnlinkedInHydra: true);
                Assert.False(game.IsInstalled);

                game.IsInstalled = true;
                File.Delete(fakeExe);
                HydraDatabaseSynchronizer.SyncInstallationStateForRemovedHydraGame(game, markUninstalledWhenUnlinkedInHydra: false);
                Assert.False(game.IsInstalled);
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public void Uninstall_RecompGame_RemainsInstalledUntilPcBuildIsRemoved()
        {
            string tempDir = CreateTempDir("uninst_recomp");
            string recompDir = Path.Combine(tempDir, "recompilations", "sample-recomp-pc");
            string romDir = Path.Combine(tempDir, "downloads", "sample-rom");
            Directory.CreateDirectory(recompDir);
            Directory.CreateDirectory(romDir);

            string recompExe = Path.Combine(recompDir, "sample_recomp.exe");
            string romFile = Path.Combine(romDir, "game.iso");
            File.WriteAllBytes(recompExe, new byte[] { 0x4D, 0x5A });
            File.WriteAllBytes(romFile, new byte[] { 0x01, 0x02 });

            try
            {
                var game = new Game("Sample Recomp")
                {
                    Id = Guid.NewGuid(),
                    GameId = "launchbox:2001",
                    InstallDirectory = recompDir,
                    IsInstalled = true
                };

                var controller = new HydraUninstallController(game, null, new HydraClient(recompExe), markUninstalledWhenUnlinkedInHydra: false);

                File.Delete(romFile);
                Assert.True(controller.IsGameCurrentlyInstalled());

                File.Delete(recompExe);
                Assert.False(controller.IsGameCurrentlyInstalled());
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public void Uninstall_RecoversAbandonedStateAndMigratesLegacyActions()
        {
            string tempDir = CreateTempDir("uninst_recovery");
            string fakeExe = Path.Combine(tempDir, "game.exe");
            File.WriteAllBytes(fakeExe, new byte[] { 0x4D, 0x5A });

            try
            {
                var game = new Game("Sample Recovery Game")
                {
                    Id = Guid.NewGuid(),
                    GameId = "steam:4001",
                    InstallDirectory = tempDir,
                    IsInstalled = true,
                    IsUninstalling = true,
                    IncludeLibraryPluginAction = false,
                    GameActions = new ObservableCollection<GameAction>
                    {
                        new GameAction { Name = "Custom Mod Manager", Type = GameActionType.File, Path = fakeExe },
                        new GameAction { Name = "Play via Hydra", Type = GameActionType.URL, Path = "hydralauncher://run?shop=steam&objectId=4001" }
                    }
                };

                var rec = new HydraGameRecord { UniqueKey = "steam:4001", ExecutablePath = fakeExe, InstallDirectory = tempDir };
                bool recovered = HydraDatabaseSynchronizer.SyncInstallationState(game, rec, markUninstalledWhenUnlinkedInHydra: false);
                Assert.True(recovered);
                Assert.False(game.IsUninstalling);
                Assert.True(game.IsInstalled);

                bool migrated = HydraDatabaseSynchronizer.MigrateLegacyPluginActions(game);
                Assert.True(migrated);
                Assert.True(game.IncludeLibraryPluginAction);
                Assert.Equal(1, game.GameActions.Count);
                Assert.Equal("Custom Mod Manager", game.GameActions[0].Name);

                File.Delete(fakeExe);
                var controller = new HydraUninstallController(
                    game,
                    null,
                    new HydraClient("icon.png"),
                    confirmationPromptOverride: () => { throw new Exception("Dialog should not open when executable is already missing."); });
                controller.Uninstall(new UninstallActionArgs());
                Assert.True(controller.WasUninstalledInvoked);
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public void RecompInstallSize_CombinesRomAndBinaryBytesFromMetadata()
        {
            string json = "{\"title\":\"Sample Recomp\",\"shop\":\"launchbox\",\"objectId\":\"2001\",\"sizeInBytes\":23068672,\"romSizeBytes\":1850000000,\"recompilationSlug\":\"sample-recomp\"}";
            var fields = HydraJsonParser.ParseTopLevelJson(json);

            ulong? resolvedSize = HydraRepository.ResolveInstalledSizeInBytes(fields, hasRecompilation: true);
            Assert.NotNull(resolvedSize);
            Assert.Equal(1850000000UL + 23068672UL, resolvedSize.Value);

            var existingGame = new Game("Sample Recomp") { InstallSize = 23068672UL };
            var updatedRecord = new HydraGameRecord { InstalledSizeInBytes = resolvedSize, PlayTimeInMilliseconds = 0 };
            bool sizeUpdated = HydraDatabaseSynchronizer.SyncPlaytimeAndInstallSize(existingGame, updatedRecord);
            Assert.True(sizeUpdated);
            Assert.Equal(1873068672UL, existingGame.InstallSize.Value);
        }

        [Fact]
        public void Install_CancelDialog_ClearsInstallingStateAndSkipsWatcher()
        {
            string tempDir = CreateTempDir("inst_cancel");
            string fakeHydraExe = Path.Combine(tempDir, "Hydra.exe");
            File.WriteAllBytes(fakeHydraExe, new byte[] { 0x4D, 0x5A });

            try
            {
                var game = new Game("Sample Game")
                {
                    Id = Guid.NewGuid(),
                    GameId = "steam:5001",
                    IsInstalled = false,
                    IsInstalling = true
                };

                var controller = new HydraInstallController(
                    game,
                    null,
                    new HydraClient(fakeHydraExe),
                    confirmationPromptOverride: () => false,
                    recordLookupOverride: () => null);

                controller.Install(new InstallActionArgs());

                Assert.True(controller.WasCancelledByUser);
                Assert.False(controller.WasInstalledInvoked);
                Assert.False(game.IsInstalling);
                Assert.False(game.IsInstalled);
                Assert.False(HydraInstallController.IsInstallActive(game.Id));
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public void Install_AlreadyInstalledGame_CompletesImmediatelyWithoutDialog()
        {
            string tempDir = CreateTempDir("inst_ready");
            string fakeExe = Path.Combine(tempDir, "sample.exe");
            File.WriteAllBytes(fakeExe, new byte[] { 0x4D, 0x5A });

            try
            {
                var game = new Game("Sample Game")
                {
                    Id = Guid.NewGuid(),
                    GameId = "steam:5002",
                    IsInstalled = false,
                    IsInstalling = true
                };

                var readyRecord = new HydraGameRecord
                {
                    UniqueKey = "steam:5002",
                    Title = "Sample Game",
                    ExecutablePath = fakeExe,
                    InstallDirectory = tempDir,
                    InstalledSizeInBytes = 123456789UL
                };

                var controller = new HydraInstallController(
                    game,
                    null,
                    new HydraClient("icon.png"),
                    confirmationPromptOverride: () => { throw new Exception("Dialog should not open when game is already installed."); },
                    recordLookupOverride: () => readyRecord);

                controller.Install(new InstallActionArgs());

                Assert.True(controller.WasInstalledInvoked);
                Assert.True(game.IsInstalled);
                Assert.False(game.IsInstalling);
                Assert.True(string.Equals(controller.InstalledDirectoryResult, tempDir, StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public void Install_ActiveDownload_DoesNotTriggerPrematureCompletion()
        {
            string tempDir = CreateTempDir("inst_downloading");
            string partialExe = Path.Combine(tempDir, "setup.exe");
            File.WriteAllBytes(partialExe, new byte[] { 0x4D, 0x5A });

            try
            {
                var merged = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                var gameFields = HydraJsonParser.ParseTopLevelJson("{\"title\":\"Sample Downloading Game\",\"shop\":\"steam\",\"objectId\":\"5003\",\"playTimeInMilliseconds\":0}");
                HydraRepository.MergeRecordFields(merged, "steam:5003", gameFields, allowExplicitNullClear: true);

                var downloads = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                var activeDl = HydraJsonParser.ParseTopLevelJson("{\"shop\":\"steam\",\"objectId\":\"5003\",\"downloader\":1,\"status\":\"active\",\"progress\":0.42,\"downloadPath\":\"" + Path.GetDirectoryName(tempDir).Replace("\\", "\\\\") + "\",\"folderName\":\"" + Path.GetFileName(tempDir) + "\"}");
                HydraRepository.UpdateDownloadRecord(activeDl, "steam", "5003", downloads);

                Dictionary<string, string> completedFolders;
                HashSet<string> incompleteDownloads;
                HydraRepository.ClassifyDownloads(downloads, out completedFolders, out incompleteDownloads);

                var recordsDuringDownload = HydraRepository.BuildGameRecords(merged, completedFolders, incompleteDownloads);
                Assert.Equal(1, recordsDuringDownload.Count);
                Assert.True(string.IsNullOrEmpty(recordsDuringDownload[0].ExecutablePath));

                var game = new Game("Sample Downloading Game") { Id = Guid.NewGuid(), GameId = "steam:5003", IsInstalled = false };
                var controller = new HydraInstallController(game, null, new HydraClient("icon.png"), recordLookupOverride: () => recordsDuringDownload[0]);
                Assert.Null(controller.TryGetInstalledRecord());
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public void Install_RecoversAbandonedIsInstallingFlagOnSync()
        {
            var game = new Game("Sample Abandoned Install")
            {
                Id = Guid.NewGuid(),
                GameId = "steam:5004",
                IsInstalled = false,
                IsInstalling = true
            };

            var uninstalledRec = new HydraGameRecord { UniqueKey = "steam:5004", ExecutablePath = null };
            bool changed = HydraDatabaseSynchronizer.SyncInstallationState(game, uninstalledRec, markUninstalledWhenUnlinkedInHydra: false);
            Assert.True(changed);
            Assert.False(game.IsInstalling);
            Assert.False(game.IsInstalled);
        }

        [Fact]
        public void ConcurrentWatchers_OperateIndependentlyAcrossGames()
        {
            string tempDir = CreateTempDir("concurrent");
            string exeA = Path.Combine(tempDir, "gameA.exe");
            string exeB = Path.Combine(tempDir, "gameB.exe");
            File.WriteAllBytes(exeA, new byte[] { 0x4D, 0x5A });
            File.WriteAllBytes(exeB, new byte[] { 0x4D, 0x5A });

            try
            {
                var gameA = new Game("Sample Game A") { Id = Guid.NewGuid(), GameId = "steam:6001", InstallDirectory = tempDir, IsInstalled = true };
                var gameB = new Game("Sample Game B") { Id = Guid.NewGuid(), GameId = "steam:6002", InstallDirectory = tempDir, IsInstalled = true };

                var ctrlA = new HydraUninstallController(gameA, null, new HydraClient(exeA), confirmationPromptOverride: () => true);
                var ctrlB = new HydraUninstallController(gameB, null, new HydraClient(exeB), confirmationPromptOverride: () => true);

                try
                {
                    ctrlA.StartUninstallWatcher();
                    ctrlB.StartUninstallWatcher();

                    ctrlA.Dispose();
                    Assert.False(HydraUninstallController.IsUninstallActive(gameA.Id));

                    var installGameC = new Game("Sample Game C") { Id = Guid.NewGuid(), GameId = "steam:6003", IsInstalled = false };
                    var installCtrlC = new HydraInstallController(installGameC, null, new HydraClient(exeA), confirmationPromptOverride: () => false, recordLookupOverride: () => null);
                    installCtrlC.Install(new InstallActionArgs());
                    Assert.False(HydraInstallController.IsInstallActive(installGameC.Id));
                }
                finally
                {
                    ctrlA.Dispose();
                    ctrlB.Dispose();
                }
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public void Install_RecompGame_IgnoresRomOnlyAndCompletesWhenPcBuildExists()
        {
            string tempDir = CreateTempDir("inst_recomp");
            string romDir = Path.Combine(tempDir, "downloads", "sample-console-rom");
            string recompDir = Path.Combine(tempDir, "recompilations", "sample-recomp-pc");
            Directory.CreateDirectory(romDir);
            Directory.CreateDirectory(recompDir);

            string romPkg = Path.Combine(romDir, "game.pkg");
            File.WriteAllBytes(romPkg, new byte[] { 0x01, 0x02, 0x03 });

            try
            {
                var recompGame = new Game("Sample Console Recomp")
                {
                    Id = Guid.NewGuid(),
                    GameId = "launchbox:7001",
                    InstallDirectory = recompDir,
                    IsInstalled = false
                };

                var pcGame = new Game("Sample PC Game")
                {
                    Id = Guid.NewGuid(),
                    GameId = "steam:7002",
                    InstallDirectory = tempDir,
                    IsInstalled = false
                };

                Assert.True(HydraGameRecord.IsRecompGame(recompGame));
                Assert.False(HydraGameRecord.IsRecompGame(pcGame));

                var romOnlyRecord = new HydraGameRecord
                {
                    UniqueKey = "launchbox:7001",
                    Title = "Sample Console Recomp",
                    ExecutablePath = null,
                    InstallDirectory = romDir,
                    HasRecompilation = false,
                    IsEmulator = true
                };

                var ctrlRomOnly = new HydraInstallController(recompGame, null, new HydraClient("icon.png"), recordLookupOverride: () => romOnlyRecord);
                Assert.Null(ctrlRomOnly.TryGetInstalledRecord());

                string recompExe = Path.Combine(recompDir, "sample_recomp_pc.exe");
                File.WriteAllBytes(recompExe, new byte[] { 0x4D, 0x5A });

                var recompReadyRecord = new HydraGameRecord
                {
                    UniqueKey = "launchbox:7001",
                    Title = "Sample Console Recomp",
                    ExecutablePath = recompExe,
                    InstallDirectory = recompDir,
                    HasRecompilation = true,
                    IsEmulator = false
                };

                var ctrlReady = new HydraInstallController(
                    recompGame,
                    null,
                    new HydraClient("icon.png"),
                    confirmationPromptOverride: () => { throw new Exception("Dialog should not open when PC build is already installed."); },
                    recordLookupOverride: () => recompReadyRecord);

                ctrlReady.Install(new InstallActionArgs());
                Assert.True(ctrlReady.WasInstalledInvoked);
                Assert.True(recompGame.IsInstalled);
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public void RepositoryCache_ReusesInMemoryRecordsUntilDatabaseSignatureChanges()
        {
            string tempDir = CreateTempDir("repo_cache");
            string logFile = Path.Combine(tempDir, "000001.log");

            try
            {
                File.WriteAllText(logFile, "{\"title\":\"Sample Cached Game\",\"shop\":\"steam\",\"objectId\":\"8001\",\"playTimeInMilliseconds\":1000}", Encoding.UTF8);

                var repo = new HydraRepository(null);
                string[] dirs = new string[] { tempDir };

                var firstLoad = repo.LoadAllGamesFromDirectoriesCached(dirs);
                Assert.Equal(1, firstLoad.Count);
                Assert.Equal(1, repo.DiskReadCount);
                Assert.Equal(0, repo.CacheHitCount);

                var secondLoad = repo.LoadAllGamesFromDirectoriesCached(dirs);
                Assert.Equal(1, secondLoad.Count);
                Assert.Equal(1, repo.DiskReadCount);
                Assert.Equal(1, repo.CacheHitCount);

                File.AppendAllText(logFile, "\n{\"title\":\"Sample Second Game\",\"shop\":\"steam\",\"objectId\":\"8002\",\"playTimeInMilliseconds\":2000}", Encoding.UTF8);

                var thirdLoad = repo.LoadAllGamesFromDirectoriesCached(dirs);
                Assert.Equal(2, thirdLoad.Count);
                Assert.Equal(2, repo.DiskReadCount);
                Assert.Equal(1, repo.CacheHitCount);
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        private static string CreateTempDir(string prefix)
        {
            string path = Path.Combine(Path.GetTempPath(), "hydra_test_" + prefix + "_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        private static void DeleteTempDir(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                    Directory.Delete(path, true);
            }
            catch
            {
            }
        }

        private static string FindLocalizationDirectory()
        {
            string[] roots = new string[] { Directory.GetCurrentDirectory(), AppDomain.CurrentDomain.BaseDirectory };
            foreach (string start in roots)
            {
                DirectoryInfo dir = new DirectoryInfo(start);
                while (dir != null)
                {
                    string candidate = Path.Combine(dir.FullName, "Localization");
                    if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "en_US.xaml")))
                        return candidate;
                    dir = dir.Parent;
                }
            }
            throw new DirectoryNotFoundException("Localization directory not found.");
        }
    }
}
