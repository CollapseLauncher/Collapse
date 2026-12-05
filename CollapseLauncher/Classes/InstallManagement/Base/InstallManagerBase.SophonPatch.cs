// ReSharper disable IdentifierTypo
// ReSharper disable StringLiteralTypo
// ReSharper disable ForCanBeConvertedToForeach
// ReSharper disable IdentifierTypo
// ReSharper disable CommentTypo
// ReSharper disable InconsistentNaming
// ReSharper disable GrammarMistakeInComment
// ReSharper disable LoopCanBeConvertedToQuery

using CollapseLauncher.Dialogs;
using CollapseLauncher.Extension;
using CollapseLauncher.Helper;
using CollapseLauncher.Helper.LauncherApiLoader.HoYoPlay;
using CollapseLauncher.Helper.Metadata;
using CollapseLauncher.InstallManager.Honkai;
using CollapseLauncher.XAMLs.Theme.ContentDialog;
using Hi3Helper.Data;
using Hi3Helper.Log;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Shared.Region;
using Hi3Helper.Sophon;
using Hi3Helper.Sophon.Structs;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
#pragma warning disable IDE0130

#nullable enable
namespace CollapseLauncher.InstallManager.Base
{
    internal partial class InstallManagerBase
    {
        protected virtual async Task<bool> AlterStartPatchUpdateSophon(HttpClient httpClient,
                                                                       bool isPreloadMode,
                                                                       int maxThread,
                                                                       int maxChunksThread,
                                                                       int maxHttpHandler)
        {
            // Sanity check
            ArgumentNullException.ThrowIfNull(GameVersionManager);
            ArgumentNullException.ThrowIfNull(GameVersionManager.GamePreset.LauncherResourceChunksURL,
                                              nameof(GameVersionManager.GamePreset.LauncherResourceChunksURL));
            ArgumentNullException.ThrowIfNull(GameVersionManager.GamePreset.LauncherResourceChunksURL.BranchUrl,
                                              nameof(GameVersionManager.GamePreset.LauncherResourceChunksURL.BranchUrl));
            ArgumentNullException.ThrowIfNull(GameVersionManager.GamePreset.LauncherBizName,
                                              nameof(GameVersionManager.GamePreset.LauncherBizName));

            // Get GameVersionManager and GamePreset
            PresetConfig gamePreset = GameVersionManager.GamePreset;

            // Gt current and future version
            GameVersion? requestedVersionFrom = GameVersionManager.GetGameExistingVersion() ??
                                                throw new NullReferenceException("Cannot get previous/current version of the game");
            GameVersion? requestedVersionTo = (isPreloadMode ?
                                                  GameVersionManager.GetGameVersionApiPreload() :
                                                  GameVersionManager.GetGameVersionApi()) ??
                                              throw new NullReferenceException("Cannot get next/future version of the game");

            // Assign branch properties
            SophonChunkUrls branchResources = gamePreset.LauncherResourceChunksURL;
            string branchUrl = branchResources.BranchUrl;
            string bizName = gamePreset.LauncherBizName;

            // If patch URL is null, then return false and back to old compare method
            if (string.IsNullOrEmpty(branchResources.PatchUrl))
            {
                return false;
            }

            // Reassociate URL's queries
            await branchResources.EnsureReassociated(httpClient,
                                                     branchUrl,
                                                     bizName,
                                                     isPreloadMode,
                                                     Token!.Token);

            // Fetch manifest info and get patch metadata
            SophonChunkManifestInfoPair patchManifest =
                await SophonPatch.CreateSophonChunkManifestInfoPair(httpClient,
                                                                    url: branchResources.PatchUrl,
                                                                    versionUpdateFrom: requestedVersionFrom.Value.VersionString,
                                                                    matchingField: branchResources.MainBranchMatchingField,
                                                                    token: Token.Token);

            // If the patch metadata is not found, then return false and back to old compare method
            if (!patchManifest.IsFound)
            {
                Logger.WriteLine($"[InstallManagerBase::AlterStartPatchUpdateSophon] Cannot find alternative patch method for version: {requestedVersionFrom} -> {requestedVersionTo}",
                                    LogType.Error,
                                    true);
                return false;
            }

            // Get matching fields from main game and the VO
            List<string> matchingFields =
            [
                GameVersionManager.GamePreset.LauncherResourceChunksURL.MainBranchMatchingField,
                .. await GetAlterSophonPatchVOMatchingFields(Token.Token)
            ];

            // Exclude matching fields from metadata filter
            List<string> excludeMatchingFields = [.. GameVersionManager.GamePreset.LauncherResourceChunksURL.ExcludeMatchingFieldPatch];
            await AddExcludeMatchingFieldsIfScenarioExist(excludeMatchingFields, isPreloadMode);
            matchingFields = [.. matchingFields.WhereMatchPattern(x => x, true, excludeMatchingFields)];

            // Perform check on additional data package (in this case: Zenless Zone Zero has some cutscene files registered)
            await ConfirmAdditionalPatchDataPackageFiles(patchManifest, matchingFields, Token.Token);
            await RemoveExcludedMatchingFields(matchingFields, excludeMatchingFields);

            // Create a sophon download speed limiter instance
            SophonDownloadSpeedLimiter downloadSpeedLimiter =
                SophonDownloadSpeedLimiter.CreateInstance(SpeedLimiterServiceContext);

            // Get the patch assets to download
            (List<SophonPatchAsset> AssetList, List<SophonChunkManifestInfoPair> InfoPairs, bool IsAllowRemoveOldFile) patchAssets =
                await GetAlterSophonPatchAssets(httpClient,
                                                branchResources.PatchUrl,
                                                (isPreloadMode ? branchResources.PreloadUrl : branchResources.MainUrl) ?? "",
                                                matchingFields,
                                                requestedVersionFrom.Value.VersionString,
                                                downloadSpeedLimiter,
                                                Token.Token);

            // Filter asset list from exclusion asset list.
            await FilterAssetList(patchAssets.AssetList, x => x.TargetFilePath, Token.Token);

            // Compare with previous version and filter only the asset which have different hash or presently new.
            await FilterOnlyNewerSophonPatchAssets(httpClient,
                                                   patchAssets.AssetList,
                                                   branchResources.MainUrl!,
                                                   requestedVersionFrom.Value.VersionString,
                                                   Token.Token);

            // Start the patch pipeline
            await StartAlterSophonPatch(httpClient,
                                        isPreloadMode,
                                        patchAssets.AssetList,
                                        patchAssets.InfoPairs,
                                        patchAssets.IsAllowRemoveOldFile,
                                        downloadSpeedLimiter,
                                        maxThread,
                                        Token.Token);

            return true;
        }

        protected virtual async Task FilterOnlyNewerSophonPatchAssets(
            HttpClient             client,
            List<SophonPatchAsset> patchList,
            string                 sophonEndpoint,
            string                 previousVersion,
            CancellationToken      token)
        {
            sophonEndpoint += $"&tag={previousVersion}";
            SophonChunkManifestInfoPair pairs = await SophonManifest
               .CreateSophonChunkManifestInfoPair(client,
                                                  sophonEndpoint,
                                                  token: token,
                                                  matchingField: null);

            if (!pairs.IsFound || pairs.OtherSophonBuildData == null)
                return;

            HashSet<string> assetHashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (SophonManifestBuildIdentity branch in pairs.OtherSophonBuildData.ManifestIdentityList)
            {
                if (string.IsNullOrEmpty(branch.MatchingField))
                {
                    continue;
                }

                SophonChunkManifestInfoPair childPair = pairs.GetOtherManifestInfoPair(branch.MatchingField);
                await foreach (SophonAsset asset in SophonManifest.EnumerateAsync(client, childPair, token: token))
                {
                    assetHashSet.Add(asset.AssetName + asset.AssetHash);
                }
            }

            List<SophonPatchAsset> filteredPatchList = [];
            foreach (SophonPatchAsset patchAsset in patchList.Where(x => x.PatchMethod is SophonPatchMethod.Patch or SophonPatchMethod.CopyOver))
            {
                string lookupKey = patchAsset.TargetFilePath + patchAsset.TargetFileHash;
                if (assetHashSet.Contains(lookupKey))
                {
                    continue;
                }

                filteredPatchList.Add(patchAsset);
            }
            filteredPatchList.AddRange(patchList.Where(x => x.PatchMethod is SophonPatchMethod.DownloadOver));
            filteredPatchList.AddRange(patchList.Where(x => x.PatchMethod is SophonPatchMethod.Remove));

            patchList.Clear();
            patchList.AddRange(filteredPatchList);
        }

        protected virtual Task RemoveExcludedMatchingFields(List<string> matchingFields,
                                                            List<string> excludeMatchingFields)
        {
            HashSet<string> hashSetExclude         = [.. excludeMatchingFields];
            List<string>    filteredMatchingFields = [.. matchingFields.Where(x => !hashSetExclude.Contains(x))];
            matchingFields.Clear();
            matchingFields.AddRange(filteredMatchingFields);

            return Task.CompletedTask;
        }

        protected virtual Task AddExcludeMatchingFieldsIfScenarioExist(List<string> excludeMatchingFields, bool isPreload)
        {
            string gameBiz = GameVersionManager.GameBiz;
            string gameId  = GameVersionManager.GameId;

            if (GameVersionManager.LauncherApi is not HypApiLoader apiLoader ||
                apiLoader.LauncherGameConfig?.Data is not { } hypLauncherGameConfigApi ||
                !hypLauncherGameConfigApi.TryFindByBizOrId(gameBiz, gameId, out HypLauncherGameConfigEntry? entry) ||
                string.IsNullOrEmpty(entry.LocalScenarioConfigPath))
                return Task.CompletedTask;

            if (apiLoader.LauncherGameSophonBranches?.Data is not { } branchApi ||
                !branchApi.TryFindByBizOrId(gameBiz, gameId, out HypLauncherSophonBranchesKind? branchKind))
                return Task.CompletedTask;

            HypGameInfoBranchData? selectedBranch = isPreload ? branchKind.GamePreloadField : branchKind.GameMainField;
            if (selectedBranch == null || selectedBranch.ScenarioCategories?.Count == 0)
                return Task.CompletedTask;

            HoYoGenericInstall.PackageLocalScenarioModel? scenarioModel = null;
            string scenarioFileConfigPath = Path.Combine(GamePath, entry.LocalScenarioConfigPath);
            if (File.Exists(scenarioFileConfigPath))
            {
                try
                {
                    scenarioModel = scenarioFileConfigPath.DeserializeFromFile(HoYoGenericInstall.ConfigModelJsonContext.Default.PackageLocalScenarioModel);
                }
                catch
                {
                    // ignored
                }
            }

            scenarioModel ??= new HoYoGenericInstall.PackageLocalScenarioModel();
            string categoryStringLookup = scenarioModel.PackageType switch
            {
                HoYoGenericInstall.PackageLocalScenarioType.FULL => "CATEGORY_SCENARIO_FULL",
                _ => "CATEGORY_SCENARIO_BASE"
            };

            foreach (HypGameScenarioData scenarioEntry in (selectedBranch.ScenarioCategories ?? []).Where(x => !(x.Scenarios?.Contains(categoryStringLookup) ?? false)))
            {
                excludeMatchingFields.Add(scenarioEntry.MatchingField ?? "");
            }
            return Task.CompletedTask;
        }

        public virtual Task FilterAssetList<T>(
            List<T>           itemList,
            Func<T, string?>  itemPathSelector,
            CancellationToken token)
        {
            // NOP
            return Task.CompletedTask;
        }

        protected virtual async Task ConfirmAdditionalPatchDataPackageFiles(SophonChunkManifestInfoPair patchManifest,
                                                                            List<string> matchingFieldsList,
                                                                            CancellationToken token)
        {
            string currentVersion = GameVersion.ToString();

            List<SophonManifestPatchIdentity> otherManifestIdentity = patchManifest.OtherSophonPatchData!.ManifestIdentityList
                                                                                   .Where(x => !CommonSophonPackageMatchingFields.Contains(x.MatchingField, StringComparer.OrdinalIgnoreCase))
                                                                                   .Where(x => x.MatchingField == null || !IsVoicePackMatchingField(x.MatchingField))
                                                                                   .ToList();

            if (otherManifestIdentity.Count == 0)
            {
                return;
            }

            long sizeCurrentToDownload = patchManifest.OtherSophonPatchData.ManifestIdentityList
                                                      .Where(x => matchingFieldsList.Contains(x.MatchingField, StringComparer.OrdinalIgnoreCase))
                                                      .Sum(x =>
                                                           {
                                                               SophonManifestChunkInfo? firstTag = x.DiffTaggedInfo.FirstOrDefault(y => y.Key == currentVersion).Value;
                                                               return firstTag?.CompressedSize ?? 0;
                                                           });
            long sizeAdditionalToDownload = otherManifestIdentity
                                           .Sum(x =>
                                                {
                                                    SophonManifestChunkInfo? firstTag = x.DiffTaggedInfo.FirstOrDefault(y => y.Key == currentVersion).Value;
                                                    return firstTag?.CompressedSize ?? 0;
                                                });

            if (AskAdditionalSophonPkg)
            {
                bool isDownloadAdditionalData = await SpawnAdditionalPackageDownloadDialog(sizeCurrentToDownload,
                                                                                           sizeAdditionalToDownload,
                                                                                           true,
                                                                                           GetFileDetails);

                if (!isDownloadAdditionalData)
                {
                    return;
                }
            }

            matchingFieldsList.AddRange(otherManifestIdentity.Select(identity => identity.MatchingField ?? ""));
            return;

            string GetFileDetails()
            {
                string filePath = Path.GetTempFileName();
                filePath = Path.Combine(Path.GetDirectoryName(filePath) ?? "", Path.GetFileNameWithoutExtension(filePath) + ".log");
                
                long sizeUncompressed = 0;
                long sizeCompressed   = 0;
                long fileCount        = 0;
                long chunkCount       = 0;

                // ReSharper disable once ConvertToUsingDeclaration
                using (FileStream fileStream = new(filePath, FileMode.Create, FileAccess.Write))
                {
                    using StreamWriter writer = new(fileStream);
                    foreach (SophonManifestPatchIdentity field in otherManifestIdentity)
                    {
                        SophonManifestChunkInfo? fieldInfo = field.DiffTaggedInfo.FirstOrDefault(x => x.Key == currentVersion).Value;
                        if (fieldInfo == null)
                        {
                            continue;
                        }

                        writer.WriteLine($"Additional MatchingField ID: {field.MatchingField} ({field.CategoryName})");
                        writer.WriteLine($"    Patch Size to Download (Compressed): {ConverterTool.SummarizeSizeSimple(fieldInfo.CompressedSize)} ({fieldInfo.CompressedSize} bytes)");
                        writer.WriteLine($"    Patch Size to Download (Uncompressed): {ConverterTool.SummarizeSizeSimple(fieldInfo.UncompressedSize)} ({fieldInfo.UncompressedSize} bytes)");
                        writer.WriteLine($"    Update Chunk Count: {fieldInfo.ChunkCount}");
                        writer.WriteLine($"    File Count: {fieldInfo.FileCount}");
                        writer.WriteLine();

                        sizeCompressed   += fieldInfo.CompressedSize;
                        sizeUncompressed += fieldInfo.UncompressedSize;
                        fileCount        += fieldInfo.FileCount;
                        chunkCount       += fieldInfo.ChunkCount;
                    }

                    writer.WriteLine($"Total Patch Size to Download (Compressed): {ConverterTool.SummarizeSizeSimple(sizeCompressed)} ({sizeCompressed} bytes)");
                    writer.WriteLine($"Total Patch Size to Download (Uncompressed): {ConverterTool.SummarizeSizeSimple(sizeUncompressed)} ({sizeUncompressed} bytes)");
                    writer.WriteLine($"Total Update Chunk Count: {chunkCount}");
                    writer.WriteLine($"Total File Count: {fileCount}");
                }

                return filePath;
            }
        }

        private async Task<bool> SpawnAdditionalPackageDownloadDialog(long baseDownloadSize,
                                                                      long additionalDownloadSize,
                                                                      bool isUpdate,
                                                                      Func<string>? getFileDetailPath)
        {
            Grid grid = UIElementExtensions.CreateGrid()
                .WithRows(GridLength.Auto, new GridLength(1, GridUnitType.Star));

            grid.AddElementToGridRow(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap
            }
           .AddTextBlockLine(Locale.Current.Lang?._Dialogs?.SophonAdditionalPkgAvailableSubtitle1, true)
           .AddTextBlockLine(ConverterTool.SummarizeSizeSimple(additionalDownloadSize), Microsoft.UI.Text.FontWeights.Bold)
           .AddTextBlockLine(Locale.Current.Lang?._Dialogs?.SophonAdditionalPkgAvailableSubtitle2, true)
           .AddTextBlockLine(ConverterTool.SummarizeSizeSimple(baseDownloadSize + additionalDownloadSize), true, Microsoft.UI.Text.FontWeights.Bold)
           .AddTextBlockLine(Locale.Current.Lang?._Dialogs?.SophonAdditionalPkgAvailableSubtitle3)
           .AddTextBlockNewLine(2)
           .AddTextBlockLine(Locale.Current.Lang?._Dialogs?.SophonAdditionalPkgAvailableSubtitle4, true)
           .AddTextBlockLine($"\"{Locale.Current.Lang?._Dialogs?.SophonAdditionalConfirmYesBtn}\"", true, Microsoft.UI.Text.FontWeights.Bold)
           .AddTextBlockLine(Locale.Current.Lang?._Dialogs?.SophonAdditionalPkgAvailableSubtitle5, true)
           .AddTextBlockLine($"\"{Locale.Current.Lang?._Dialogs?.SophonAdditionalConfirmNoBtn}\"", true, Microsoft.UI.Text.FontWeights.Bold)
           .AddTextBlockLine(Locale.Current.Lang?._Dialogs?.SophonAdditionalPkgAvailableSubtitle6, true)
           .AddTextBlockLine(ConverterTool.SummarizeSizeSimple(baseDownloadSize), true, Microsoft.UI.Text.FontWeights.Bold)
           .AddTextBlockLine(Locale.Current.Lang?._Dialogs?.SophonAdditionalPkgAvailableSubtitle7)
           .AddTextBlockNewLine(2)
           .AddTextBlockLine(Locale.Current.Lang?._Dialogs?.SophonAdditionalPkgAvailableFootnote1, true, Microsoft.UI.Text.FontWeights.Bold, size: 12, opacity: 0.75d)
           .AddTextBlockLine(Locale.Current.Lang?._Dialogs?.SophonAdditionalPkgAvailableFootnote2, size: 12, opacity: 0.75d),
           0);

            if (getFileDetailPath != null)
            {
                Button showFileDetails = UIElementExtensions.CreateButtonWithIcon<Button>(Locale.Current.Lang?._Dialogs?.SophonAdditionalPkgSeeDetailsBtn,
                                                                                          iconGlyph: "",
                                                                                          iconFontFamily: "FontAwesomeSolid",
                                                                                          buttonStyle: "AccentButtonStyle",
                                                                                          cornerRadius: new CornerRadius(14));
                showFileDetails.WithMargin(new Thickness(0, 16d, 0, 0));
                showFileDetails.Click += async (sender, _) =>
                                         {
                                             if (sender is not ButtonBase button)
                                             {
                                                 return;
                                             }

                                             button.IsEnabled = false;

                                             string filePath = getFileDetailPath.Invoke();
                                             if (!string.IsNullOrEmpty(filePath))
                                             {
                                                 Process process = new Process
                                                 {
                                                     StartInfo = new ProcessStartInfo
                                                     {
                                                         FileName = filePath,
                                                         UseShellExecute = true
                                                     }
                                                 };
                                                 process.Start();
                                             }

                                             await Task.Delay(TimeSpan.FromSeconds(2));
                                             button.IsEnabled = true;
                                         };

                grid.AddElementToGridRow(showFileDetails, 1);
            }

            ContentDialogResult confirmAdditionalTag = await SimpleDialogs.SpawnDialog(
             isUpdate ? Locale.Current.Lang?._Dialogs?.SophonAdditionalPkgAvailableUpdateTitle : Locale.Current.Lang?._Dialogs?.SophonAdditionalPkgAvailableDownloadTitle,
             grid,
             ParentUI,
             Locale.Current.Lang?._Misc?.Cancel,
             Locale.Current.Lang?._Dialogs?.SophonAdditionalConfirmYesBtn,
             Locale.Current.Lang?._Dialogs?.SophonAdditionalConfirmNoBtn,
             defaultButton: ContentDialogButton.Secondary,
             dialogTheme: ContentDialogTheme.Warning);

            if (confirmAdditionalTag == ContentDialogResult.None)
                throw new OperationCanceledException("Cancelling the download/update");

            return confirmAdditionalTag == ContentDialogResult.Primary;
        }

        protected virtual async Task<(List<SophonPatchAsset> AssetList, List<SophonChunkManifestInfoPair> InfoPairs, bool IsAllowRemoveOldFile)>
            GetAlterSophonPatchAssets(HttpClient                 httpClient,
                                      string                     manifestUrl,
                                      string                     downloadOverUrl,
                                      List<string>               matchingFields,
                                      string                     updateVersionfrom,
                                      SophonDownloadSpeedLimiter downloadLimiter,
                                      CancellationToken          token)
        {
            SophonChunkManifestInfoPair?      rootPatchManifest = null;
            SophonChunkManifestInfoPair?      rootMainManifest  = null;
            List<(SophonChunkManifestInfoPair Patch, SophonChunkManifestInfoPair Main, bool IsCommon)> patchManifestList = [];
            bool isAlowRemoveOldFile = true;

            // Iterate matching fields and get the patch metadata
            foreach (string matchingField in matchingFields)
            {
                bool isCommonPackage = CommonSophonPackageMatchingFields.Contains(matchingField, StringComparer.OrdinalIgnoreCase);

                // Initialize root manifest if it's null
                rootPatchManifest ??= await SophonPatch
                    .CreateSophonChunkManifestInfoPair(httpClient,
                                                       url: manifestUrl,
                                                       versionUpdateFrom: updateVersionfrom,
                                                       matchingField: matchingField,
                                                       token: token);

                rootMainManifest ??= await SophonManifest
                    .CreateSophonChunkManifestInfoPair(httpClient,
                                                       url: downloadOverUrl,
                                                       matchingField: matchingField,
                                                       token: token);

                Logger.WriteLine($"Getting diff for matching field: {matchingField}", LogType.Debug, true);

                // Get the manifest pair based on the matching field
                if (!rootPatchManifest
                       .TryGetOtherPatchInfoPair(matchingField, updateVersionfrom, out var patchManifest))
                {
                    Logger.WriteLine($"[InstallManagerBase::GetAlterSophonPatchAssets] Cannot find past-version patch manifest for matching field: {matchingField}, Skipping!",
                                        LogType.Warning,
                                        true);
                    isAlowRemoveOldFile = false;
                    continue;
                }

                // Get the main manifest pair based on the matching field
                SophonChunkManifestInfoPair mainManifest = rootMainManifest
                    .GetOtherManifestInfoPair(matchingField);

                // If the patch metadata is not found, continue to other manifest pair
                if (!patchManifest.IsFound)
                {
                    Logger.WriteLine($"[InstallManagerBase::GetAlterSophonPatchAssets] Cannot find patch manifest for matching field: {matchingField}",
                                        LogType.Error,
                                        true);
                    continue;
                }

                // Otherwise, add the manifest to the list
                patchManifestList.Add((patchManifest, mainManifest, isCommonPackage));
            }

            // Initialize the return list and iterate the manifests
            List<SophonPatchAsset> patchAssets = [];
            foreach ((SophonChunkManifestInfoPair patch, SophonChunkManifestInfoPair main, _) in patchManifestList)
            {
                // Get the asset and add it to the list
                await foreach (SophonPatchAsset patchAsset in SophonPatch
                                  .EnumerateUpdateAsync(httpClient,
                                                        patch,
                                                        main,
                                                        updateVersionfrom,
                                                        downloadLimiter,
                                                        token))
                {
                    patchAssets.Add(patchAsset);
                }
            }

            // Find the removable assets and compare with the added list.
            List<SophonPatchAsset> removableAssets = [];
            foreach ((SophonChunkManifestInfoPair patch, SophonChunkManifestInfoPair main, _) in patchManifestList)
            {
                // Get the asset and add it to the list
                await foreach (SophonPatchAsset patchAsset in SophonPatch
                                  .EnumerateRemovableAsync(httpClient,
                                                           patch,
                                                           main,
                                                           updateVersionfrom,
                                                           patchAssets,
                                                           token))
                {
                    removableAssets.Add(patchAsset);
                }
            }

            // Add the removable list to patch assets.
            patchAssets.AddRange(removableAssets);

            return (patchAssets, patchManifestList.Select(x => x.Patch).ToList(), isAlowRemoveOldFile);
        }

        protected virtual async Task<List<string>> GetAlterSophonPatchVOMatchingFields(CancellationToken token)
        {
            List<string> voAudioMatchingFields = [];
            if (_gameAudioLangListPathStatic == null)
            {
                return voAudioMatchingFields;
            }

            FileInfo voAudioLangFileInfo = new(_gameAudioLangListPathStatic);
            if (!voAudioLangFileInfo.Exists)
            {
                return voAudioMatchingFields;
            }

            using StreamReader voAudioLangReader = voAudioLangFileInfo.OpenText();
            while (await voAudioLangReader.ReadLineAsync(token) is { } line)
            {
                string? matchingField = GetLanguageLocaleCodeByLanguageString(line);
                if (string.IsNullOrEmpty(matchingField))
                {
                    continue;
                }

                voAudioMatchingFields.Add(matchingField);
            }

            return voAudioMatchingFields;
        }

        protected virtual async Task StartAlterSophonPatch(HttpClient                        httpClient,
                                                           bool                              isPreloadMode,
                                                           List<SophonPatchAsset>            assetList,
                                                           List<SophonChunkManifestInfoPair> patchManifestInfoPairs,
                                                           bool                              isAllowRemoveOldFile,
                                                           SophonDownloadSpeedLimiter        downloadLimiter,
                                                           int                               threadNum,
                                                           CancellationToken                 token)
        {
            List<SophonPatchAsset> patchableAssets =
            [
                .. assetList.Where(x => x.PatchMethod is not SophonPatchMethod.Remove)
            ];
            List<SophonPatchAsset> dedupedDownloadAssets =
            [
                .. patchableAssets.Where(x => x.PatchMethod is SophonPatchMethod.CopyOver or SophonPatchMethod.Patch)
                                  .EnsureOnlyGetDedupPatchAssets()
            ];

            ParallelOptions parallelOptions = new()
            {
                MaxDegreeOfParallelism = threadNum,
                CancellationToken      = token
            };
            
            if (LauncherConfig.GetAppConfigValue("SophonPreloadApplyPerfMode"))
            {
                parallelOptions.MaxDegreeOfParallelism = Environment.ProcessorCount;
            }

            string patchOutputDir = Path.Combine(GamePath, "ldiff");

            // Get download sizes
            long downloadSizeTotalAssetRemote = patchableAssets.Sum(x => x.TargetFileSize);
            long downloadSizePatchOnlyRemote  = dedupedDownloadAssets.Sum(x => x.PatchSize);

            // Ensure disk space sufficiency
            await EnsureDiskSpaceSufficiencyAsync(downloadSizePatchOnlyRemote,
                                                  GamePath,
                                                  dedupedDownloadAssets,
                                                  (asset, _) =>
                                                  {
                                                      if (asset.PatchMethod is not (SophonPatchMethod.Patch or SophonPatchMethod.CopyOver))
                                                      {
                                                          return ValueTask.FromResult(0L);
                                                      }

                                                      string patchFilePath = Path.Combine(patchOutputDir, asset.PatchHash);
                                                      FileInfo patchFileInfo = new(patchFilePath);

                                                      if (!patchFileInfo.Exists)
                                                      {
                                                          return ValueTask.FromResult(asset.PatchSize);
                                                      }

                                                      long patchFileCurrentSize = patchFileInfo.Length;
                                                      long patchFileRemainedSize = asset.PatchSize - patchFileCurrentSize;

                                                      return ValueTask.FromResult(patchFileRemainedSize != 0 ? asset.PatchSize : 0L);
                                                  },
                                                  token);

            ConcurrentDictionary<string, bool> downloadedPatch = [];

            // Assign local download progress
            ProgressAllCountCurrent          = 0;
            ProgressAllCountTotal            = dedupedDownloadAssets.Count;
            ProgressPerFileSizeCurrent       = 0;
            ProgressPerFileSizeTotal         = downloadSizePatchOnlyRemote;
            ProgressAllSizeCurrent           = 0;
            ProgressAllSizeTotal             = downloadSizePatchOnlyRemote;
            Status.IsIncludePerFileIndicator = false;

            // Run parallel pipeline for download
            await Parallel.ForEachAsync(dedupedDownloadAssets, parallelOptions, ImplDownload);

            // Forcely update status
            UpdateCurrentDownloadStatus();
            UpdateSophonFileTotalProgress(0, true);
            UpdateSophonFileDownloadProgress(0, 0);

            // If it's on preload mode, then return as we only need to perform patch download.
            if (isPreloadMode)
            {
                return;
            }

            // If it's not a preload mode (patch mode), then execute the patch pipeline as well
            ProgressAllCountCurrent          = 0;
            ProgressAllCountTotal            = patchableAssets.Count;
            ProgressPerFileSizeCurrent       = 0;
            ProgressPerFileSizeTotal         = downloadSizePatchOnlyRemote;
            ProgressAllSizeCurrent           = 0;
            ProgressAllSizeTotal             = downloadSizeTotalAssetRemote;
            Status.IsIncludePerFileIndicator = true;

            // Run parallel pipeline for patch
            await Parallel.ForEachAsync(patchableAssets, parallelOptions, ImplPatchUpdate);

            // Forcely update status
            UpdateCurrentDownloadStatus();
            UpdateSophonFileTotalProgress(0, true);
            UpdateSophonFileDownloadProgress(0, 0);

            if (_canDeleteZip)
            {
                dedupedDownloadAssets.RemovePatches(patchOutputDir);
                assetList.RemoveOldFiles(GamePath);
            }

            return;

            async ValueTask ImplDownload(SophonPatchAsset patchAsset, CancellationToken innerToken)
            {
                try
                {
                    UpdateCurrentDownloadStatus();
                    await patchAsset.DownloadPatchAsync(httpClient,
                                                        GamePath,
                                                        patchOutputDir,
                                                        true,
                                                        read =>
                                                        {
                                                            UpdateSophonFileTotalProgress(read);
                                                            UpdateSophonFileDownloadProgress(read, read);
                                                        },
                                                        downloadLimiter,
                                                        innerToken);
                }
                finally
                {
                    Logger.WriteLine($"Patch pack file has been downloaded: {patchAsset.PatchNameSource}",
                                     LogType.Debug,
                                     true);
                    Interlocked.Increment(ref ProgressAllCountCurrent);
                    downloadedPatch.TryAdd(patchAsset.PatchNameSource, true);
                }
            }

            async ValueTask ImplPatchUpdate(SophonPatchAsset patchAsset, CancellationToken innerToken)
            {
                UpdateCurrentPatchStatus();
                await patchAsset.ApplyPatchUpdateAsync(httpClient,
                                                       GamePath,
                                                       patchOutputDir,
                                                       isAllowRemoveOldFile,
                                                       read =>
                                                       {
                                                           UpdateSophonFileDownloadProgress(0, read);
                                                       },
                                                       UpdateSophonFileTotalProgress,
                                                       downloadLimiter,
                                                       innerToken);

                (string status, string fileToLog) =
                    patchAsset.PatchMethod switch
                    {
                        SophonPatchMethod.Remove       => ("removed", patchAsset.OriginalFilePath),
                        SophonPatchMethod.CopyOver     => ("created", patchAsset.TargetFilePath),
                        SophonPatchMethod.DownloadOver => ("downloaded", patchAsset.TargetFilePath),
                        _                              => ("patched", patchAsset.TargetFilePath)
                    };
                Logger.WriteLine($"File has been {status} [{patchAsset.PatchMethod}]: {fileToLog}",
                                    LogType.Debug,
                                    true);

                if (patchAsset.PatchMethod is SophonPatchMethod.CopyOver or SophonPatchMethod.Patch &&
                    downloadedPatch.TryRemove(patchAsset.PatchNameSource, out _))
                    Interlocked.Add(ref ProgressPerFileSizeCurrent, patchAsset.PatchSize);
                
                Interlocked.Increment(ref ProgressAllCountCurrent);
            }

            void UpdateCurrentDownloadStatus()
            {
                string perFromToLocale = string.Format(Locale.Current.Lang?._Misc?.PerFromTo ?? "",
                                                       ProgressAllCountCurrent,
                                                       ProgressAllCountTotal);
                Status.ActivityStatus = $"{(IsSophonInPreloadVerifyMode ? Locale.Current.Lang?._Misc?.Verifying : Locale.Current.Lang?._Misc?.Downloading)}: {perFromToLocale}";
                UpdateStatus();
            }

            void UpdateCurrentPatchStatus()
            {
                string perFromToLocale = string.Format(Locale.Current.Lang?._Misc?.PerFromTo ?? "",
                                                       ProgressAllCountCurrent,
                                                       ProgressAllCountTotal);
                Status.ActivityStatus = $"{Locale.Current.Lang?._Misc?.ApplyingPatch}: {perFromToLocale}";
                UpdateStatus();
            }
        }
    }
}
