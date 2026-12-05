using CollapseLauncher.Helper.LauncherApiLoader.HoYoPlay;
using CollapseLauncher.Helper.Metadata;
using CollapseLauncher.InstallManager.Base;
using CollapseLauncher.Interfaces;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Utility.Json.Converters;
using Microsoft.UI.Xaml;
using System;
using System.Text.Json.Serialization;
// ReSharper disable InconsistentNaming

#pragma warning disable IDE0130
#pragma warning disable IDE0290

#nullable enable
namespace CollapseLauncher.InstallManager.Honkai;

internal partial class HoYoGenericInstall : InstallManagerBase
{
    private HypApiLoader               HoYoApi    { get; init; }
    private HypLauncherGameConfigEntry HoYoConfig { get; init; }

    #region Property Overrides

    protected override bool _canDeltaPatch => false;

    #endregion

    public HoYoGenericInstall(UIElement parentUI, IGameVersion gameVersionManager, IGameSettings gameSettings)
        : base(parentUI, gameVersionManager, gameSettings)
    {
        HoYoApi = gameVersionManager.LauncherApi as HypApiLoader
                  ?? throw new InvalidCastException($"Argument: {gameVersionManager} returns non HypApiLoader API.");

        PresetConfig config = gameVersionManager.GamePreset;

        ArgumentNullException.ThrowIfNull(HoYoApi.LauncherGameConfig);
        ArgumentNullException.ThrowIfNull(HoYoApi.LauncherGameConfig.Data);
        HypLauncherGameConfigData configDataList = HoYoApi.LauncherGameConfig.Data;
        if (!configDataList.TryFindByBizOrId(config.LauncherBizName,
                                             config.LauncherGameId,
                                             out HypLauncherGameConfigEntry? configEntry))
        {
            throw new ArgumentNullException($"Cannot find HoYoPlay Game Config entry for GameID: {config.LauncherGameId} or GameBiz: {config.LauncherBizName}.");
        }

        HoYoConfig = configEntry;
    }

    #region Config Model

    public class FileVerifyModel
    {
        [JsonPropertyName("game_version")]
        [JsonConverter(typeof(Utf8SpanParsableJsonConverter<GameVersion>))]
        public GameVersion GameVersion { get; set; }

        [JsonPropertyName("verify_result")]
        public string? VerifyResult { get; set; }

        [JsonPropertyName("verify_time")]
        public DateTime VerifyTime { get; set; }
    }

    public class PackageLocalScenarioModel
    {
        [JsonPropertyName("packageType")]
        public PackageLocalScenarioType PackageType { get; set; } = PackageLocalScenarioType.FULL;
    }

    [JsonConverter(typeof(JsonStringEnumConverter<PackageLocalScenarioType>))]
    public enum PackageLocalScenarioType
    {
        FULL,
        BASE
    }

    #endregion

    #region Config Model Context

    [JsonSerializable(typeof(FileVerifyModel))]
    [JsonSerializable(typeof(PackageLocalScenarioModel))]
    public partial class ConfigModelJsonContext : JsonSerializerContext;

    #endregion
}
