using CollapseLauncher.Helper.JsonConverter;
using System.Collections.Generic;
using System.Text.Json.Serialization;
#pragma warning disable IDE0130

#nullable enable
namespace CollapseLauncher.Helper.LauncherApiLoader.HoYoPlay;

public class HypLauncherGameConfigApi : HypApiResponse<HypLauncherGameConfigData>;

public class HypLauncherGameConfigData : HypApiDataLookupable<HypLauncherGameConfigEntry>
{
    [JsonPropertyName("launch_configs")]
    public override List<HypLauncherGameConfigEntry> List
    {
        get;
        set => field = Init(value);
    } = [];
}

public partial class HypLauncherGameConfigEntry : HypApiIdentifiable
{
    [JsonPropertyName("exe_file_name")]
    public required string ExeFileName { get; init; }

    [JsonPropertyName("installation_dir")]
    public required string InstallationDir { get; init; }

    [JsonConverter(typeof(EmptyStringAsNullConverter))]
    [JsonPropertyName("audio_pkg_scan_dir")]
    public string? AudioPkgScanDir { get; init; }

    [JsonConverter(typeof(EmptyStringAsNullConverter))]
    [JsonPropertyName("audio_pkg_res_dir")]
    public string? AudioPkgResDir { get; init; }

    [JsonConverter(typeof(EmptyStringAsNullConverter))]
    [JsonPropertyName("audio_pkg_cache_dir")]
    public string? AudioPkgCacheDir { get; init; }

    [JsonConverter(typeof(EmptyStringAsNullConverter))]
    [JsonPropertyName("game_cached_res_dir")]
    public string? GameCachedResDir { get; init; }

    [JsonConverter(typeof(EmptyStringAsNullConverter))]
    [JsonPropertyName("game_screenshot_dir")]
    public string? GameScreenshotDir { get; init; }

    [JsonConverter(typeof(EmptyStringAsNullConverter))]
    [JsonPropertyName("game_log_gen_dir")]
    public string? GameLogGenDir { get; init; }

    [JsonConverter(typeof(EmptyStringAsNullConverter))]
    [JsonPropertyName("game_crash_file_gen_dir")]
    public string? GameCrashFileGenDir { get; init; }

    [JsonConverter(typeof(EmptyStringAsNullConverter))]
    [JsonPropertyName("audio_pkg_config_dir")]
    public string? AudioPkgConfigDir { get; init; }

    [JsonConverter(typeof(EmptyStringAsNullConverter))]
    [JsonPropertyName("local_scenario_config_path")]
    public string? LocalScenarioConfigPath { get; init; }

    [JsonConverter(typeof(EmptyStringAsNullConverter))]
    [JsonPropertyName("write_verify_result_path")]
    public string? WriteVerifyResultPath { get; init; }
}