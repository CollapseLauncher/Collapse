using CollapseLauncher.GameSettings.Zenless;
using CollapseLauncher.Helper;
using CollapseLauncher.Helper.LauncherApiLoader.HoYoPlay;
using CollapseLauncher.Helper.Metadata;
using CollapseLauncher.InstallManager.Zenless;
using CollapseLauncher.RepairManagement;
using Hi3Helper.Data;
using Hi3Helper.EncTool.Parser.AssetIndex;
using Hi3Helper.EncTool.Parser.Sleepy;
using Hi3Helper.Http;
using Hi3Helper.Log;
using Hi3Helper.Shared.ClassStruct;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
// ReSharper disable StringLiteralTypo
// ReSharper disable CommentTypo
#pragma warning disable IDE0130

namespace CollapseLauncher
{
    internal partial class ZenlessRepair
    {
        #region Main Fetch Routine
        private async Task Fetch(List<FilePropertiesRemote> assetIndex, CancellationToken token)
        {
            // Set total activity string as "Loading Indexes..."
            Status.ActivityStatus = Locale.Current.Lang?._GameRepairPage?.Status2;
            Status.IsProgressAllIndetermined = true;
            UpdateStatus();

            // Initialize new proxy-aware HttpClient
            using HttpClient client = new HttpClientBuilder()
                .UseLauncherConfig(DownloadThreadWithReservedCount)
                .SetUserAgent(UserAgent)
                .SetAllowedDecompression(DecompressionMethods.None)
                .Create();

            // Initialize the new DownloadClient
            DownloadClient downloadClient = DownloadClient.CreateInstance(client);

            // Create a hash set to overwrite local files
            Dictionary<string, FilePropertiesRemote> hashSet = new(StringComparer.OrdinalIgnoreCase);

            try
            {
                // If not in cache mode, then fetch main package
                if (!IsCacheUpdateMode)
                {
                    // Get the primary manifest
                    await GetPrimaryManifest(client, hashSet, assetIndex, token);
                }

                // Execute on non-recover main mode
                if (!IsOnlyRecoverMain)
                {
                    // Get the in-game res manifest
                    await GetResManifest(downloadClient, hashSet, assetIndex,
                                     #if DEBUG
                                         true
                                     #else
                    false
                                     #endif
                                       , token);

                    // Execute plugin things if not in cache mode only
                    if (!IsCacheUpdateMode)
                    {
                        // Force-Fetch the Bilibili SDK (if exist :pepehands:)
                        await FetchBilibiliSdk(token);

                        // Remove plugin from assetIndex
                        // Skip the removal for Delta-Patch
                        EliminatePluginAssetIndex(assetIndex);
                    }
                }

                // Deduplicate first, the exclusion filter below relies on the res entry surviving.
                DeduplicateAssetIndex(assetIndex);
                FilterExcludedAssets(assetIndex);
            }
            finally
            {
                hashSet.Clear();
            }
        }
        #endregion

        #region Duplicate Removal
        // Keep the last entry of each local path: the res manifest is enumerated after the main
        // manifest, and its entry is the one which carries the package matching ids.
        private void DeduplicateAssetIndex(List<FilePropertiesRemote> assetList)
        {
            if (assetList.Count < 2)
            {
                return;
            }

            HashSet<string> seenPaths = new(assetList.Count, StringComparer.OrdinalIgnoreCase);
            List<FilePropertiesRemote> deduplicatedList = new(assetList.Count);
            for (int i = assetList.Count - 1; i >= 0; i--)
            {
                FilePropertiesRemote asset = assetList[i];
                if (seenPaths.Add(asset.N))
                {
                    deduplicatedList.Add(asset);
                }
            }

            if (deduplicatedList.Count == assetList.Count)
            {
                return;
            }

            deduplicatedList.Reverse();

            int removedCount = assetList.Count - deduplicatedList.Count;
            assetList.Clear();
            assetList.AddRange(deduplicatedList);

            Logger.WriteLine($"[ZenlessRepair::DeduplicateAssetIndex] Removed {removedCount} duplicated asset path(s) from the asset index", LogType.Warning, true);
        }
        #endregion

        #region Filter Excluded Assets
        private void FilterExcludedAssets(List<FilePropertiesRemote> assetList)
        {
            string gameExecDataName =
                Path.GetFileNameWithoutExtension(GameVersionManager.GamePreset.GameExecutableName) ?? "ZenlessZoneZero";
            string gameExecDataPath         = $"{gameExecDataName}_Data";
            string gamePersistentDataPath   = Path.Combine(GamePath,               gameExecDataPath, "Persistent");
            string gameExceptMatchFieldFile = Path.Combine(gamePersistentDataPath, "KDelResource");

            if (!File.Exists(gameExceptMatchFieldFile))
            {
                return;
            }

            string exceptMatchFieldContent = File.ReadAllText(gameExceptMatchFieldFile);
            HashSet<string> exceptMatchFieldHashSet = ZenlessInstall.CreateExceptMatchFieldHashSet(exceptMatchFieldContent);

            List<FilePropertiesRemote> filteredList = [];
            foreach (FilePropertiesRemote asset in assetList)
            {
                if (asset.AssociatedObject is not ZenlessResManifestAsset zenlessResAsset ||
                    zenlessResAsset.PackageMatchingIds == null ||
                    zenlessResAsset.PackageMatchingIds.Length == 0)
                {
                    filteredList.Add(asset);
                    continue;
                }

                bool isExceptionFound = zenlessResAsset.PackageMatchingIds.Any(x => exceptMatchFieldHashSet.Contains($"{x}"));
                if (isExceptionFound)
                {
                    continue;
                }
                filteredList.Add(asset);
            }

            assetList.Clear();
            assetList.AddRange(filteredList);
        }
        #endregion

        #region PrimaryManifest
        private async Task GetPrimaryManifest(
            HttpClient                               client,
            Dictionary<string, FilePropertiesRemote> hashSet,
            List<FilePropertiesRemote>               assetIndex,
            CancellationToken                        token)
        {
            // If it's using cache update mode, then return since we don't need to add manifest
            // from pkg_version on cache update mode.
            if (IsCacheUpdateMode)
                return;

            await this.FetchAssetsFromSophonAsync(client,
                                                  assetIndex,
                                                  DetermineFileTypeFromExtension,
                                                  GameVersion,
                                                  ["en-us", "zh-cn", "ja-jp", "ko-kr"],
                                                  token);

            string gamePath = GamePath;

            foreach (FilePropertiesRemote asset in assetIndex)
            {
                hashSet.TryAdd(asset.N.AsSpan().ToString(), asset);
                asset.N = Path.Combine(gamePath, asset.N);
            }
        }

        private static FileType DetermineFileTypeFromExtension(string fileName)
        {
            if (fileName.EndsWith(".blk", StringComparison.OrdinalIgnoreCase))
            {
                return FileType.Block;
            }

            if (fileName.EndsWith(".usm", StringComparison.OrdinalIgnoreCase))
            {
                return FileType.Video;
            }

            if (fileName.EndsWith(".pck", StringComparison.OrdinalIgnoreCase))
            {
                return FileType.Audio;
            }

            return FileType.Generic;
        }
        #endregion

        #region ResManifest
        private async Task GetResManifest(
            DownloadClient                           downloadClient,
            Dictionary<string, FilePropertiesRemote> alternateHashSet,
            List<FilePropertiesRemote>               assetIndex,
            bool                                     throwIfError,
            CancellationToken                        token)
        {
            try
            {
                // Create sleepy property
                PresetConfig gamePreset = GameVersionManagerCast!.GamePreset;
                HttpClient client = downloadClient.GetHttpClient();

                // Get sleepy info
                SleepyInfo sleepyInfo = await TryGetSleepyInfo(
                    client,
                    gamePreset,
                    (GameSettings as ZenlessSettings)?.GeneralData.SelectedServerName,
                    gamePreset.GameDispatchDefaultName,
                    token);

                // Get persistent path
                string persistentPath = GameDataPersistentPath;

                // Get Sleepy Info
                SleepyFileInfoResult infoKindSilence = sleepyInfo.GetFileInfoResult(FileInfoKind.Silence);
                SleepyFileInfoResult infoKindData = sleepyInfo.GetFileInfoResult(FileInfoKind.Data);
                SleepyFileInfoResult infoKindRes = sleepyInfo.GetFileInfoResult(FileInfoKind.Res);
                SleepyFileInfoResult infoKindAudio = sleepyInfo.GetFileInfoResult(FileInfoKind.Audio);
                SleepyFileInfoResult infoKindBase = sleepyInfo.GetFileInfoResult(FileInfoKind.Base);

                // Create non-patch URL
                string baseResUrl = GetBaseResUrl(infoKindBase.BaseUrl, infoKindBase.RevisionStamp);

                // Fetch cache files
                if (IsCacheUpdateMode)
                {
                    IAsyncEnumerable<FilePropertiesRemote> infoSilenceEnumerable = EnumerateResManifestToAssetIndexAsync(
                        infoKindSilence.RegisterSleepyFileInfoToManifest(client, assetIndex, true, persistentPath, token),
                        assetIndex,
                        alternateHashSet,
                        Path.Combine(GamePath, $@"{ExecutableName}_Data\"),
                        infoKindSilence.BaseUrl, baseResUrl);

                    IAsyncEnumerable<FilePropertiesRemote> infoDataEnumerable = EnumerateResManifestToAssetIndexAsync(
                        infoKindData.RegisterSleepyFileInfoToManifest(client, assetIndex, true, persistentPath, token),
                        assetIndex,
                        alternateHashSet,
                        Path.Combine(GamePath, $@"{ExecutableName}_Data\"),
                        infoKindData.BaseUrl, baseResUrl);

                    await foreach (FilePropertiesRemote asset in ZenlessRepairExtensions
                                                                .MergeAsyncEnumerable(infoSilenceEnumerable, infoDataEnumerable)
                                                                .WithCancellation(token))
                    {
                        assetIndex.Add(asset);
                    }

                    // Create base revision file
                    string baseRevisionFile = Path.Combine(persistentPath, "base_revision");
                    await File.WriteAllTextAsync(EnsureCreationOfDirectory(baseRevisionFile), infoKindBase.RevisionStamp, token);
                }
                // Fetch repair files
                else
                {
                    IAsyncEnumerable<FilePropertiesRemote> infoResEnumerable = EnumerateResManifestToAssetIndexAsync(
                        infoKindRes.RegisterSleepyFileInfoToManifest(client, assetIndex, true, persistentPath, token),
                        assetIndex,
                        alternateHashSet,
                        Path.Combine(GamePath, $@"{ExecutableName}_Data\"),
                        infoKindRes.BaseUrl, baseResUrl);

                    IAsyncEnumerable<FilePropertiesRemote> infoAudioEnumerable = GetOnlyInstalledAudioPack(
                            EnumerateResManifestToAssetIndexAsync(
                                                                  infoKindAudio.RegisterSleepyFileInfoToManifest(client, assetIndex, true, persistentPath, token),
                                                                  assetIndex,
                                                                  alternateHashSet,
                                                                  Path.Combine(GamePath, $@"{ExecutableName}_Data\"),
                                                                  infoKindAudio.BaseUrl, baseResUrl)
                        );

                    await foreach (FilePropertiesRemote asset in ZenlessRepairExtensions
                                                                .MergeAsyncEnumerable(infoResEnumerable, infoAudioEnumerable)
                                                                .WithCancellation(token))
                    {
                        assetIndex.Add(asset);
                    }
                }
            }
            catch (Exception ex)
            {
                if (throwIfError)
                    throw;

                Logger.WriteLine($"An error has occurred while trying to fetch Sleepy's res manifest\r\n{ex}", LogType.Error, true);
            }
        }

        private static string GetBaseResUrl(string baseUrl, string stampRevision)
        {
            const string startMark = "output_";
            const string endMark = "/client";

            ReadOnlySpan<char> baseUrlSpan = baseUrl;

            int startMarkOffset = baseUrlSpan.IndexOf(startMark);
            int endMarkOffset = baseUrlSpan.IndexOf(endMark);

            if (startMarkOffset < 0 || endMarkOffset < 0)
                throw new IndexOutOfRangeException($"Start mark offset or End mark offset was not found! Start: {startMarkOffset} End: {endMarkOffset}");

            ReadOnlySpan<char> startMarkSpan = baseUrlSpan[..startMarkOffset];
            ReadOnlySpan<char> endMarkSpan   = baseUrlSpan[endMarkOffset..];

            return ConverterTool.CombineURLFromString(startMarkSpan, $"output_{stampRevision}", endMarkSpan.ToString());
        }

        private async Task<SleepyInfo> TryGetSleepyInfo(HttpClient client, PresetConfig gamePreset, string targetServerName, string fallbackServerName = null, CancellationToken token = default)
        {
            try
            {
                // Get re-associated channel ids
                string dispatchUrlTemplate = ('.' + gamePreset.GameDispatchURLTemplate).AssociateGameAndLauncherId(
                    "channel_id",
                    "sub_channel_id",
                    $"{gamePreset.ChannelID}",
                    $"{gamePreset.SubChannelID}")!.TrimStart('.');
                string gatewayUrlTemplate = ('.' + gamePreset.GameGatewayURLTemplate)!.AssociateGameAndLauncherId(
                    "channel_id",
                    "sub_channel_id",
                    $"{gamePreset.ChannelID}",
                    $"{gamePreset.SubChannelID}")!.TrimStart('.');

                // Initialize property
                SleepyProperty sleepyProperty = SleepyProperty.Create(
                    GameVersionManagerCast!.GetGameExistingVersion()?.VersionString,
                    gamePreset.GameDispatchChannelName,
                    gamePreset.GameDispatchArrayURL![Random.Shared.Next(0, gamePreset.GameDispatchArrayURL.Count - 1)],
                    dispatchUrlTemplate,
                    targetServerName,
                    fallbackServerName,
                    gatewayUrlTemplate,
                    gamePreset.ProtoDispatchKey,
                    SleepyBuildProperty.Create(GameVersionManagerCast.SleepyIdentity, GameVersionManagerCast.SleepyArea)
                    );

                // Create sleepy instance
                SleepyInfo sleepyInfoReturn = SleepyInfo.CreateSleepyInfo(
                    client,
                    GameVersionManagerCast.SleepyInstance,
                    sleepyProperty
                    );

                // Initialize sleepy instance before using
                await sleepyInfoReturn.Initialize(token);

                // Return SleepyInfo
                return sleepyInfoReturn;
            }
            catch (TaskCanceledException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (Exception) when (!string.IsNullOrEmpty(fallbackServerName))
            {
                // If it fails, try to get the SleepyInfo from fallback server name
                return await TryGetSleepyInfo(client, gamePreset, fallbackServerName, null, token);
            }
        }

        private async IAsyncEnumerable<FilePropertiesRemote> GetOnlyInstalledAudioPack(IAsyncEnumerable<FilePropertiesRemote> enumerable)
        {
            const string windowsFullPath = @"Audio\Windows\Full";
            string[] audioList = GetCurrentAudioLangList("Jp");
            SearchValues<string> searchExclude = SearchValues.Create(audioList, StringComparison.OrdinalIgnoreCase);

            await foreach (FilePropertiesRemote asset in enumerable)
            {
                if (IsAudioFileIncluded(windowsFullPath, searchExclude, asset))
                    yield return asset;
            }
        }

        private static bool IsAudioFileIncluded(string windowsFullPath, SearchValues<string> searchInclude, FilePropertiesRemote asset)
        {
            // If it's not audio file, then return
            ReadOnlySpan<char> relPath = asset.GetAssetRelativePath(out RepairAssetType assetType);
            if (relPath.IsEmpty || assetType != RepairAssetType.Audio)
                return true;

            ReadOnlySpan<char> dirRelPath = Path.GetDirectoryName(relPath);
            // If non language audio file, then return
            if (dirRelPath.EndsWith(windowsFullPath))
                return true;

            // Check if non-full path, then return
            int indexOf = dirRelPath.LastIndexOf(windowsFullPath);
            if (indexOf < 0)
                return true;

            // If the index is more than WindowsFullPath.Length (included), then return
            ReadOnlySpan<char> lastSequence = Path.GetFileName(dirRelPath);
            int indexOfAny = lastSequence.IndexOfAny(searchInclude);

            // Otherwise, return false
            return indexOfAny == 0;
        }
        #endregion

        #region Utilities
#nullable enable
        private static async IAsyncEnumerable<FilePropertiesRemote> EnumerateResManifestToAssetIndexAsync(
            IAsyncEnumerable<PkgVersionProperties>   pkgVersion,
            List<FilePropertiesRemote>               assetIndex,
            Dictionary<string, FilePropertiesRemote> alternativeHashSet,
            string                                   baseLocalPath,
            string                                   basePatchUrl,
            string                                   baseResUrl)
        {
            await foreach (FilePropertiesRemote? entry in pkgVersion
                              .RegisterResCategorizedAssetsToHashSetAsync(assetIndex,
                                                                          alternativeHashSet,
                                                                          baseLocalPath,
                                                                          basePatchUrl,
                                                                          baseResUrl))
            {
                // If entry is null (means, an existing entry has been overwritten), then next
                if (entry == null)
                    continue;

                yield return entry;
            }
        }

        private void EliminatePluginAssetIndex(List<FilePropertiesRemote> assetIndex)
        {
            HypLauncherGameResourcePluginApi? pluginApi = GameVersionManager.LauncherApi?.LauncherGameResourcePlugin;
            pluginApi?.Data?.List.ForEach(Impl);

            return;

            void Impl(HypResourcePluginData pluginData)
            {
                if (pluginData.Plugins.Count == 0)
                {
                    return;
                }

                assetIndex.RemoveAll(asset => Remove(pluginData, asset));
            }

            static bool Remove(HypResourcePluginData pluginData, FilePropertiesRemote asset)
            {
                List<HypPluginPackageInfo> pluginList = pluginData.Plugins;
                bool remove = pluginList
                   .Any(plugin =>
                            plugin.PluginPackage?
                                  .PackageAssetValidationList
                                  .Any(validate =>
                                           !string.IsNullOrEmpty(validate.FilePath) &&
                                           asset.N.Contains(validate.FilePath)) ?? false);

                if (remove)
                {
                    Logger.WriteLine($"[EliminatePluginAssetIndex] Removed: {asset.N}", LogType.Warning, true);
                }
                return remove;
            }
        }
#nullable restore

        private string[] GetCurrentAudioLangList(string fallbackCurrentLangName)
        {
            // Initialize the variable.
            string audioLangListPath                  = GameAudioLangListPath;
            string audioLangListPathStatic            = GameAudioLangListPathStatic;
            string audioLangListPathAlternative       = GameAudioLangListPathAlternate;
            string audioLangListPathAlternativeStatic = GameAudioLangListPathAlternateStatic;

            string[] returnValue;
            string fallbackCurrentLangNameNative = fallbackCurrentLangName switch
            {
                "Jp" => "Japanese",
                "En" => "English(US)",
                "Cn" => "Chinese",
                "Kr" => "Korean",
                _ => throw new NotSupportedException()
            };

            // Check if the audioLangListPath is null or the file is not exist,
            // then create a new one from the fallback value
            if (audioLangListPath == null || !File.Exists(audioLangListPathStatic))
            {
                // Try check if the folder is existed. If not, create one.
                string audioLangPathDir = Path.GetDirectoryName(audioLangListPathStatic);
                if (Directory.Exists(audioLangPathDir))
                    Directory.CreateDirectory(audioLangPathDir);

                // Assign the default value and write to the file, then return.
                returnValue = [fallbackCurrentLangName];
                File.WriteAllLines(audioLangListPathStatic, returnValue);
                return returnValue;
            }

            // Read all the lines. If empty, then assign the default value and rewrite it
            returnValue = File.ReadAllLines(audioLangListPathStatic);
            if (returnValue.Length == 0)
            {
                returnValue = [fallbackCurrentLangName];
                File.WriteAllLines(audioLangListPathStatic, returnValue);
            }

            string[] returnValueAlternate;

            // Check if the audioLangListPathAlternative is null or the file is not exist,
            // then create a new one from the fallback value
            if (audioLangListPathAlternative == null || !File.Exists(audioLangListPathAlternativeStatic))
            {
                // Try check if the folder is existed. If not, create one.
                string audioLangPathDir = Path.GetDirectoryName(audioLangListPathAlternativeStatic);
                if (Directory.Exists(audioLangPathDir))
                    Directory.CreateDirectory(audioLangPathDir);

                // Assign the default value and write to the file, then return.
                returnValueAlternate = [fallbackCurrentLangNameNative];
                File.WriteAllLines(audioLangListPathAlternativeStatic, returnValueAlternate);
                return returnValueAlternate;
            }

            // Read all the lines. If empty, then assign the default value and rewrite it
            returnValueAlternate = File.ReadAllLines(audioLangListPathAlternativeStatic);
            if (returnValueAlternate.Length != 0)
            {
                return returnValueAlternate;
            }

            returnValueAlternate = [fallbackCurrentLangNameNative];
            File.WriteAllLines(audioLangListPathAlternativeStatic, returnValueAlternate);

            // Return the value
            return returnValueAlternate;
        }

        private void CountAssetIndex(List<FilePropertiesRemote> assetIndex)
        {
            // Sum the assetIndex size and assign to _progressAllSize
            ProgressAllSizeTotal = assetIndex.Sum(x => x.S);

            // Assign the assetIndex count to _progressAllCount
            ProgressAllCountTotal = assetIndex.Count;
        }
        #endregion
    }
}
