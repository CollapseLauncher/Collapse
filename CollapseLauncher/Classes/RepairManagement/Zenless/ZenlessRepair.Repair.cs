using CollapseLauncher.Helper;
using CollapseLauncher.Helper.StreamUtility;
using Hi3Helper.Data;
using Hi3Helper.Http;
using Hi3Helper.Log;
using Hi3Helper.Shared.ClassStruct;
using Hi3Helper.Sophon;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace CollapseLauncher
{
    internal partial class ZenlessRepair
    {
        private async Task<bool> Repair(List<FilePropertiesRemote> repairAssetIndex, CancellationToken token)
        {
            // Set total activity string as "Waiting for repair process to start..."
            Status.ActivityStatus                = Locale.Current.Lang?._GameRepairPage?.Status11;
            Status.IsProgressAllIndetermined     = true;
            Status.IsProgressPerFileIndetermined = true;
            Status.IsCompleted                   = false;

            try
            {
                // Update status
                UpdateStatus();

                // Initialize new proxy-aware HttpClient
                using HttpClient client = new HttpClientBuilder()
                    .UseLauncherConfig(DownloadThreadWithReservedCount)
                    .SetUserAgent(UserAgent)
                    .SetAllowedDecompression(DecompressionMethods.None)
                    .Create();

                // Use the new DownloadClient instance
                DownloadClient downloadClient = DownloadClient.CreateInstance(client);

                // Iterate repair asset and check it using different method for each type
                ObservableCollection<IAssetProperty> assetProperty = [.. AssetEntry];
                if (IsBurstDownloadEnabled)
                {
                    await Parallel.ForEachAsync(
                        PairEnumeratePropertyAndAssetIndexPackage(
#if ENABLEHTTPREPAIR
                        EnforceHttpSchemeToAssetIndex(repairAssetIndex)
#else
                    repairAssetIndex
#endif
                        , assetProperty),
                        new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = DownloadThreadCount },
                        async (asset, innerToken) =>
                        {
                            // Assign a task depends on the asset type
                            Task assetTask = asset.AssetIndex.AssociatedObject is SophonAsset ?
                                RepairAssetGenericSophonType(downloadClient, asset, innerToken) :
                                RepairAssetTypeGeneric(asset, downloadClient, IsCacheUpdateMode ? _httpClient_UpdateAssetProgress : _httpClient_RepairAssetProgress, innerToken);

                            // Await the task
                            await assetTask;
                        });
                }
                else
                {
                    foreach ((FilePropertiesRemote AssetIndex, IAssetProperty AssetProperty) asset in
                        PairEnumeratePropertyAndAssetIndexPackage(
#if ENABLEHTTPREPAIR
                        EnforceHttpSchemeToAssetIndex(repairAssetIndex)
#else
                    repairAssetIndex
#endif
                        , assetProperty))
                    {
                        // Assign a task depends on the asset type
                        Task assetTask = asset.AssetIndex.AssociatedObject is SophonAsset ?
                            RepairAssetGenericSophonType(downloadClient, asset, token) :
                            RepairAssetTypeGeneric(asset, downloadClient, IsCacheUpdateMode ? _httpClient_UpdateAssetProgress : _httpClient_RepairAssetProgress, token);

                        // Await the task
                        await assetTask;
                    }
                }

                return true;
            }
            finally
            {
                Status.IsCompleted = true;
                Status.IsCanceled  = token.IsCancellationRequested;
                // Update status
                UpdateStatus();
            }
        }

        #region GenericRepair
        // ReSharper disable once FieldCanBeMadeReadOnly.Local
        private ConcurrentDictionary<(FilePropertiesRemote, IAssetProperty), byte> _repairAssetEntry = new();

        private async Task RepairAssetTypeGeneric((FilePropertiesRemote AssetIndex, IAssetProperty AssetProperty) asset, DownloadClient downloadClient, DownloadProgressDelegate downloadProgress, CancellationToken token)
        {
            if (!_repairAssetEntry.TryAdd(asset, 0))
            {
                Logger.WriteLine($"[RepairAssetTypeGeneric] Skipping duplicate assignment for asset:\r\n\tN : {asset.AssetIndex.N}\r\n\tT : {asset.AssetIndex.FT}", LogType.Error, true);
                return;
            }
            // Increment total count current
            ProgressAllCountCurrent++;
            // Set repair activity status
            string timeLeftString = string.Format(Locale.Current.Lang?._Misc?.TimeRemainHMSFormat ?? "", Progress.ProgressAllTimeLeft);
            UpdateRepairStatus(
                string.Format(IsCacheUpdateMode ? Locale.Current.Lang?._Misc?.Downloading + ": {0}" : Locale.Current.Lang?._GameRepairPage?.Status8 ?? "", Path.GetFileName(asset.AssetIndex.N)),
                string.Format(Locale.Current.Lang?._GameRepairPage?.PerProgressSubtitle2 ?? "", ConverterTool.SummarizeSizeSimple(ProgressAllSizeCurrent), ConverterTool.SummarizeSizeSimple(ProgressAllSizeTotal)) + $" | {timeLeftString}",
                true);

            FileInfo fileInfo = new FileInfo(asset.AssetIndex.N!).StripAlternateDataStream().EnsureNoReadOnly();

            // If asset type is unused, then delete it
            if (asset.AssetIndex.FT == FileType.Unused)
            {
                if (fileInfo.Exists)
                {
                    fileInfo.Delete();
                    Logger.WriteLine($"File [T: {asset.AssetIndex.FT}] {(asset.AssetIndex.FT == FileType.Block ? asset.AssetIndex.CRC : asset.AssetIndex.N)} deleted!", LogType.Default, true);
                }
            }
            else
            {
                try
                {
                    // Start asset download task
                    await RunDownloadTask(asset.AssetIndex.S, fileInfo, asset.AssetIndex.RN, downloadClient, downloadProgress, token);
                    Logger.WriteLine($"File [T: {asset.AssetIndex.FT}] {(asset.AssetIndex.FT == FileType.Block ? asset.AssetIndex.CRC : asset.AssetIndex.N)} has been downloaded!", LogType.Default, true);
                }
                catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
                {
                    Logger.WriteLine($"URL for asset {asset.AssetIndex.N} returned 404 Not Found. This may indicate that the asset is no longer available on the server.\r\n" +
                                 $"\t URL: {asset.AssetIndex.GetRemoteURL()}", LogType.Warning, true);
                }
            }

            // Pop repair asset display entry
            PopRepairAssetEntry(asset.AssetProperty);
            _repairAssetEntry.Remove(asset, out _);
        }

        private async Task RepairAssetGenericSophonType(
            DownloadClient                                                  downloadClient,
            (FilePropertiesRemote AssetIndex, IAssetProperty AssetProperty) asset,
            CancellationToken                                               token)
        {
            // Update repair status to the UI
            ProgressAllCountCurrent++;
            // Set repair activity status
            string timeLeftString = string.Format(Locale.Current.Lang?._Misc?.TimeRemainHMSFormat ?? "", Progress.ProgressAllTimeLeft);
            UpdateRepairStatus(
                               string.Format(IsCacheUpdateMode ? Locale.Current.Lang?._Misc?.Downloading + ": {0}" : Locale.Current.Lang?._GameRepairPage?.Status8 ?? "", Path.GetFileName(asset.AssetIndex.N)),
                               string.Format(Locale.Current.Lang?._GameRepairPage?.PerProgressSubtitle2 ?? "", ConverterTool.SummarizeSizeSimple(ProgressAllSizeCurrent), ConverterTool.SummarizeSizeSimple(ProgressAllSizeTotal)) + $" | {timeLeftString}",
                               true);

            try
            {
                string assetPath = Path.Combine(GamePath, asset.AssetIndex.N ?? "");
                FileInfo assetFileInfo = new FileInfo(assetPath)
                                        .StripAlternateDataStream()
                                        .EnsureCreationOfDirectory()
                                        .EnsureNoReadOnly();

                await using FileStream assetFileStream = assetFileInfo
                   .Open(FileMode.Create,
                         FileAccess.Write,
                         FileShare.Write,
                         asset.AssetIndex.S.GetFileStreamBufferSize());

                if (asset.AssetIndex.AssociatedObject is not SophonAsset sophonAsset)
                {
                    throw new InvalidOperationException("Invalid operation! This asset shouldn't have been here! It's not a sophon-based asset!");
                }

                // Download as Sophon asset
                await sophonAsset
                   .WriteToStreamAsync(downloadClient.GetHttpClient(),
                                       assetFileStream,
                                       readBytes => UpdateProgressCounter(readBytes, readBytes),
                                       token: token);
            }
            finally
            {
                // Pop repair asset display entry
                PopRepairAssetEntry(asset.AssetProperty);
                _repairAssetEntry.Remove(asset, out _);
            }
        }

        private double _downloadReadLastSpeed;
        private long _downloadReadLastReceivedBytes;
        private long _downloadReadLastTick;

        private double _dataWriteLastSpeed;
        private long _dataWriteLastReceivedBytes;
        private long _dataWriteLastTick;

        private void UpdateProgressCounter(long dataWrite, long downloadRead)
        {
            double speedAll = CalculateSpeed(dataWrite, // dataWrite used as All Progress overall speed.
                                             ref _dataWriteLastSpeed,
                                             ref _dataWriteLastReceivedBytes,
                                             ref _dataWriteLastTick);

            double speedPerFile = CalculateSpeed(downloadRead, // downloadRead used as Per File Progress overall speed.
                                                 ref _downloadReadLastSpeed,
                                                 ref _downloadReadLastReceivedBytes,
                                                 ref _downloadReadLastTick);

            Interlocked.Add(ref ProgressAllSizeCurrent, dataWrite);
            Interlocked.Add(ref ProgressPerFileSizeCurrent, downloadRead);

            if (!CheckIfNeedRefreshStopwatch())
            {
                return;
            }

            TimeSpan timeLeftSpan = ConverterTool.ToTimeSpanRemain(ProgressAllSizeTotal,
                                                                   ProgressAllSizeCurrent,
                                                                   speedAll);

            double percentPerFile = ProgressPerFileSizeCurrent != 0
                ? ConverterTool.ToPercentage(ProgressPerFileSizeTotal, ProgressPerFileSizeCurrent)
                : 0;
            double percentAll = ProgressAllSizeCurrent != 0
                ? ConverterTool.ToPercentage(ProgressAllSizeTotal, ProgressAllSizeCurrent)
                : 0;

            lock (Progress)
            {
                Progress.ProgressPerFilePercentage = percentPerFile;
                Progress.ProgressPerFileSizeCurrent = ProgressPerFileSizeCurrent;
                Progress.ProgressPerFileSizeTotal = ProgressPerFileSizeTotal;
                Progress.ProgressAllSizeCurrent = ProgressAllSizeCurrent;
                Progress.ProgressAllSizeTotal = ProgressAllSizeTotal;

                // Calculate speed
                Progress.ProgressAllSpeed = speedAll;
                Progress.ProgressAllTimeLeft = timeLeftSpan;

                // Update current progress percentages
                Progress.ProgressAllPercentage = percentAll;
            }

            lock (Status)
            {
                // Update current activity status
                Status.IsProgressAllIndetermined = false;
                Status.IsProgressPerFileIndetermined = false;

                // Set time estimation string
                string timeLeftString = string.Format(Locale.Current.Lang?._Misc?.TimeRemainHMSFormat ?? "", Progress.ProgressAllTimeLeft);

                Status.ActivityPerFile = string.Format(Locale.Current.Lang?._Misc?.Speed ?? "", ConverterTool.SummarizeSizeSimple(speedPerFile));
                Status.ActivityAll = string.Format(Locale.Current.Lang?._GameRepairPage?.PerProgressSubtitle2 ?? "",
                                                   ConverterTool.SummarizeSizeSimple(ProgressAllSizeCurrent),
                                                   ConverterTool.SummarizeSizeSimple(ProgressAllSizeTotal))
                                     + $" | {timeLeftString}"
                                     + $" ({string.Format(Locale.Current.Lang?._Misc?.Speed ?? "", ConverterTool.SummarizeSizeSimple(speedAll))})";

                // Trigger update
                UpdateAll();
            }
        }
        #endregion
    }
}
