using CollapseLauncher.GameManagement.WpfPackage;
using CollapseLauncher.GamePlaytime;
using CollapseLauncher.GameSettings;
using CollapseLauncher.GameSettings.Base;
using CollapseLauncher.GameSettings.Genshin;
using CollapseLauncher.GameSettings.Honkai;
using CollapseLauncher.GameSettings.StarRail;
using CollapseLauncher.GameSettings.Zenless;
using CollapseLauncher.GameVersioning;
using CollapseLauncher.Helper.LauncherApiLoader;
using CollapseLauncher.Helper.Metadata;
using CollapseLauncher.InstallManager.Genshin;
using CollapseLauncher.InstallManager.Honkai;
using CollapseLauncher.InstallManager.StarRail;
using CollapseLauncher.InstallManager.Zenless;
using CollapseLauncher.Interfaces;
using CollapseLauncher.Plugins;
using Hi3Helper.Log;
using Hi3Helper.Win32.ManagedTools;
using Hi3Helper.Win32.Native.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using System;
using System.IO;
// ReSharper disable UnusedMember.Global

// ReSharper disable CheckNamespace
// ReSharper disable PartialTypeWithSinglePart

#nullable enable
namespace CollapseLauncher
{
    public sealed partial class GamePresetProperty : IDisposable
    {
        internal static GamePresetProperty Create(UIElement uiElementParent, ILauncherApi? launcherApis, string gameName, string gameRegion)
        {
            if (!MetadataHelper.TryGetGameConfig(gameName, gameRegion, out PresetConfig? gamePreset))
            {
                throw new NullReferenceException($"Cannot find game with name: {gameName} and region: {gameRegion} on the currently loaded metadata config!");
            }

            if (gamePreset.GameType == GameNameType.Plugin &&
                gamePreset is not PluginPresetConfigWrapper)
            {
                throw new InvalidCastException($"[GamePresetProperty.Ctor] The game preset with name: {gameName} and region: {gameRegion} is not a valid PluginPresetConfigWrapper instance!");
            }

            GamePresetProperty property = new();
            switch (gamePreset.GameType)
            {
                case GameNameType.Honkai:
                    property.GameVersion  = new GameTypeHonkaiVersion(launcherApis, gamePreset);
                    property.GameSettings = new HonkaiSettings(property.GameVersion);
                    property.GameCache    = new HonkaiCache(uiElementParent, property.GameVersion, property.GameSettings);
                    property.GameRepair   = new HonkaiRepairV2(uiElementParent, property.GameVersion, property.GameSettings);
                    property.GameInstall  = new HonkaiInstall(uiElementParent, property.GameVersion, property.GameSettings, property.GameRepair);
                    break;
                case GameNameType.StarRail:
                    property.GameVersion  = new GameTypeStarRailVersion(launcherApis, gamePreset);
                    property.GameSettings = new StarRailSettings(property.GameVersion);
                    property.GameInstall  = new StarRailInstall(uiElementParent, property.GameVersion, property.GameSettings);
                    property.GameCache    = new StarRailCacheV2(uiElementParent, property.GameVersion, property.GameSettings);
                    property.GameRepair   = new StarRailRepairV2(uiElementParent, property.GameVersion, property.GameSettings);
                    break;
                case GameNameType.Genshin:
                    property.GameVersion  = new GameTypeGenshinVersion(launcherApis, gamePreset);
                    property.GameSettings = new GenshinSettings(property.GameVersion);
                    property.GameCache    = null;
                    property.GameRepair   = new GenshinRepair(uiElementParent, property.GameVersion, property.GameSettings);
                    property.GameInstall  = new GenshinInstall(uiElementParent, property.GameVersion, property.GameSettings, property.GameRepair);
                    break;
                case GameNameType.Zenless:
                    property.GameVersion  = new GameTypeZenlessVersion(launcherApis, gamePreset);
                    property.GameSettings = new ZenlessSettings(property.GameVersion);
                    property.GameCache    = new ZenlessCache(uiElementParent, property.GameVersion, property.GameSettings);
                    property.GameRepair   = new ZenlessRepair(uiElementParent, property.GameVersion, property.GameSettings);
                    property.GameInstall  = new ZenlessInstall(uiElementParent, property.GameVersion, property.GameSettings);
                    break;
                case GameNameType.HoYoGeneric:
                case GameNameType.NexusAnima:
                case GameNameType.PetitPlanet:
                case GameNameType.NodusFall:
                case GameNameType.Varsapura:
                    property.GameVersion  = new GameTypeHoYoGenericVersion(launcherApis, gamePreset);
                    property.GameSettings = SettingsBase.CreateBaseFrom<DummyGameSettings>(property.GameVersion, true);
                    property.GameCache    = null;
                    property.GameRepair   = null;
                    property.GameInstall  = new HoYoGenericInstall(uiElementParent, property.GameVersion, property.GameSettings);
                    break;
                case GameNameType.Plugin:
                    PluginPresetConfigWrapper pluginPresetConfig = (PluginPresetConfigWrapper)gamePreset;
                    PluginGameVersionWrapper  pluginGameVersion  = new(pluginPresetConfig);

                    property.GameVersion  = pluginGameVersion;
                    property.GameSettings = SettingsBase.CreateBaseFrom<DummyGameSettings>(pluginGameVersion, true);
                    property.GameCache    = null;
                    property.GameRepair   = null;
                    property.GameInstall  = new PluginGameInstallWrapper(uiElementParent, pluginPresetConfig, pluginGameVersion);
                    break;
                case GameNameType.Unknown:
                default:
                    throw new NotSupportedException($"[GamePresetProperty.Ctor] Game type: {gamePreset.GameType} ({gamePreset.ProfileName} - {gamePreset.ZoneName}) is not supported!");
            }

            property.GameWpfContext = new WpfPackageContext(uiElementParent, property.GameVersion);
            property.GamePlaytime   = new Playtime(property.GameVersion, property.GameSettings);
            property.GamePropLogger = ILoggerHelper.GetILogger($"GameProp: {gameName} - {gameRegion}");

            return property;
        }

        internal bool                 IsPlugin       => GamePreset is PluginPresetConfigWrapper;
        internal IGameSettings?       GameSettings   { get; private set; }
        internal IGamePlaytime?       GamePlaytime   { get; private set; }
        internal IRepair?             GameRepair     { get; private set; }
        internal ICache?              GameCache      { get; private set; }
        internal IGameVersion?        GameVersion    { get; private set; }
        internal IGameInstallManager? GameInstall    { get; private set; }
        internal WpfPackageContext?   GameWpfContext { get; private set; }
        internal PresetConfig         GamePreset     => GameVersion?.GamePreset ?? throw new NullReferenceException();

        private ILogger? GamePropLogger { get; set; }

        internal string GameExecutableName => GamePreset.GameExecutableName ?? "";

        internal string GameExecutableNameWithoutExtension => Path.GetFileNameWithoutExtension(GameExecutableName);

        private string GameExecutableDir => GameVersion?.GameDirPath ?? throw new NullReferenceException();

        private string GameExecutablePath => Path.Combine(GameExecutableDir, GameExecutableName);

        internal bool IsGameRunning
        {
            get
            {
                // Try to use plugin's game launch API
                if (GamePreset is PluginPresetConfigWrapper { RunGameContext.IsFeatureAvailable: true } asPluginPresetConfig)
                {
                    return asPluginPresetConfig.RunGameContext.IsGameRunning;
                }

                return ProcessChecker.IsProcessExist(GameExecutableName, out _, out _, GameExecutablePath, GamePropLogger);
            }
        }

        internal bool GetIsGameProcessRunning(int processId)
            => ProcessChecker.IsProcessExist(processId);

        internal bool TryGetGameProcessIdWithActiveWindow(out int processId, out nint windowHandle)
            => ProcessChecker.TryGetProcessIdWithActiveWindow(GameExecutableNameWithoutExtension,
                                                              out processId,
                                                              out windowHandle,
                                                              GameExecutableDir,
                                                              logger: GamePropLogger);

        internal bool TrySetGameProcessPriority(PriorityClass priorityClass = PriorityClass.NORMAL_PRIORITY_CLASS)
            => ProcessChecker.TrySetProcessPriority(GameExecutableNameWithoutExtension,
                                                    priorityClass,
                                                    GameExecutableDir,
                                                    logger: GamePropLogger);

        internal bool TrySetGameProcessPriority(int processId, PriorityClass priorityClass = PriorityClass.NORMAL_PRIORITY_CLASS)
            => ProcessChecker.TrySetProcessPriority(processId, priorityClass, GamePropLogger);

        ~GamePresetProperty()
        {
            Dispose();
        }

        public void Dispose()
        {
            GameRepair?.CancelRoutine();
            GameCache?.CancelRoutine();
            GameInstall?.CancelRoutine();

            GameRepair?.Dispose();
            GameCache?.Dispose();
            GameInstall?.Dispose();
            GamePlaytime?.Dispose();

            GameSettings    = null;
            GameRepair      = null;
            GameCache       = null;
            GameInstall     = null;
            GamePlaytime    = null;

            GC.SuppressFinalize(this);
        #if DEBUG
            string hashID = GameVersion != null ? GamePreset.HashID.ToString() : "null";
            Logger.WriteLine($"[GamePresetProperty::Dispose()] GamePresetProperty has been disposed for Hash ID: {hashID}",
                                LogType.Warning, true);
        #endif
        }
    }
}
