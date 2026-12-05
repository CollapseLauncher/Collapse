using CollapseLauncher.GameManagement.Versioning;
using CollapseLauncher.Helper.LauncherApiLoader;
using CollapseLauncher.Helper.LauncherApiLoader.HoYoPlay;
using CollapseLauncher.Helper.Metadata;
using System;

namespace CollapseLauncher.GameVersioning;

internal class GameTypeHoYoGenericVersion : GameVersionBase
{
    private HypApiLoader               HoYoApi    { get; init; }
    private HypLauncherGameConfigEntry HoYoConfig { get; init; }

    internal GameTypeHoYoGenericVersion(ILauncherApi launcherApi,
                                        PresetConfig presetConfig)
        : base(launcherApi, presetConfig)
    {
        HoYoApi = launcherApi as HypApiLoader
                  ?? throw new InvalidCastException($"Argument: {launcherApi} returns non HypApiLoader API.");

        ArgumentNullException.ThrowIfNull(HoYoApi.LauncherGameConfig);
        ArgumentNullException.ThrowIfNull(HoYoApi.LauncherGameConfig.Data);
        HypLauncherGameConfigData configDataList = HoYoApi.LauncherGameConfig.Data;
        if (!configDataList.TryFindByBizOrId(presetConfig.LauncherBizName,
                                             presetConfig.LauncherGameId,
                                             out HypLauncherGameConfigEntry? configEntry))
        {
            throw new ArgumentNullException($"Cannot find HoYoPlay Game Config entry for GameID: {presetConfig.LauncherGameId} or GameBiz: {presetConfig.LauncherBizName}.");
        }

        HoYoConfig = configEntry;
    }
}
