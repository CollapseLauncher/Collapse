#if !DISABLEDISCORD
using CollapseLauncher.DiscordPresence;
#endif
using CollapseLauncher.Helper;
using CollapseLauncher.Helper.Animation;
using CollapseLauncher.Helper.LauncherApiLoader.HoYoPlay;
using CollapseLauncher.Helper.Metadata;
using CollapseLauncher.Helper.StreamUtility;
using CollapseLauncher.Interfaces;
using CollapseLauncher.Plugins;
using H.NotifyIcon;
using Hi3Helper.EncTool.WindowTool;
using Hi3Helper.Log;
using Hi3Helper.Plugin.Core.Utility;
using Hi3Helper.SentryHelper;
using Hi3Helper.Shared.ClassStruct;
using Hi3Helper.Win32.ManagedTools;
using Hi3Helper.Win32.Native.Enums;
using Hi3Helper.Win32.Native.LibraryImport;
using Hi3Helper.Win32.Native.Structs;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using static CollapseLauncher.InnerLauncherConfig;
using static Hi3Helper.Data.ConverterTool;
using static Hi3Helper.Shared.Region.LauncherConfig;

// ReSharper disable InconsistentNaming
// ReSharper disable SwitchStatementHandlesSomeKnownEnumValuesWithDefault
// ReSharper disable AsyncVoidMethod
// ReSharper disable StringLiteralTypo
// ReSharper disable IdentifierTypo
// ReSharper disable CommentTypo
// ReSharper disable SwitchStatementMissingSomeEnumCasesNoDefault
// ReSharper disable CheckNamespace

namespace CollapseLauncher.Pages;

public partial class HomePage
{
    #region Game Start/Stop Method

    private CancellationTokenSource WatchOutputLog = new();
    private CancellationTokenSource ResizableWindowHookToken;

#nullable enable
    private async void StartGame(object? sender, RoutedEventArgs? e)
    {
        // Initialize values
        IGameSettings? _Settings   = CurrentGameProperty.GameSettings;
        PresetConfig   _gamePreset = CurrentGameProperty.GameVersion!.GamePreset;

        bool usePluginGameLaunchApi = _gamePreset is PluginPresetConfigWrapper { RunGameContext.IsFeatureAvailable: true };

        bool isGenshin  = CurrentGameProperty.GameVersion.GameType == GameNameType.Genshin;
        bool giForceHDR = false;

        // Stop update check
        IsSkippingUpdateCheck = true;
        Process? proc           = null;
        bool     isUseGameBoost = _Settings?.SettingsCollapseMisc is { UseGameBoost: true };

        try
        {
            if (!await CheckMediaPackInstalled()) return;

            if (isGenshin)
            {
                giForceHDR = GetAppConfigValue("ForceGIHDREnable").ToBool();
                if (giForceHDR) GenshinHDREnforcer(_Settings);
            }

            if (_Settings is { SettingsCollapseMisc: { UseAdvancedGameSettings: true, UseGamePreLaunchCommand: true } })
            {
                int delay = _Settings.SettingsCollapseMisc.GameLaunchDelay;
                PreLaunchCommand(_Settings);
                if (delay > 0)
                    await Task.Delay(delay);
            }
                
            int height = _Settings?.SettingsScreen?.height ?? 0;
            int width  = _Settings?.SettingsScreen?.width ?? 0;

            var additionalArguments = _Settings?.GetLaunchArguments(CurrentGameProperty) ?? "";

            if (!usePluginGameLaunchApi)
            {
                var exePath = Path.Combine(NormalizePath(GameDirPath), _gamePreset.GameExecutableName!);
                string workingDir;
                Logger.WriteLine($"[HomePage::StartGame()] Running game with parameters:\r\n{additionalArguments}");
                if (File.Exists(Path.Combine(GameDirPath, "@AltLaunchMode")))
                {
                    Logger.WriteLine("[HomePage::StartGame()] Using alternative launch method!", LogType.Warning, true);
                    workingDir = CurrentGameProperty!.GameVersion.GamePreset.ZoneName == "Bilibili" ||
                                 (isGenshin && giForceHDR) ? NormalizePath(GameDirPath) :
                        Path.GetDirectoryName(NormalizePath(GameDirPath))!;
                }
                else
                {
                    workingDir = NormalizePath(GameDirPath);
                }

                if (CurrentGameProperty!.GameSettings?.SettingsCollapseMisc.RunWithExplorerAsParent ?? true)
                {
                    var pid = CreateProcessWithParent("explorer", exePath, additionalArguments, workingDir);
                    if (pid > 0)
                    {
                        proc = Process.GetProcessById(pid);
                    }
                    else
                    {
                        Logger.WriteLine("[HomePage::StartGame()] Failed to start process with parent, falling back to normal process start.", LogType.Warning, true);
                    }
                }
                
                if (proc == null)
                {
                    proc = new Process();
                    proc.StartInfo.FileName = exePath;
                    proc.StartInfo.Arguments = additionalArguments;
                    proc.StartInfo.WorkingDirectory = workingDir;
                    proc.Start();
                }
            }
            else
            {
                _ = ((PluginPresetConfigWrapper)_gamePreset)
                   .UseToggledGameLaunchContext()
                   .RunGameFromGameManagerAsync(additionalArguments,
                                                isUseGameBoost,
                                                isUseGameBoost
                                                    ? ProcessPriorityClass.AboveNormal
                                                    : ProcessPriorityClass.Normal);
            }

            if (!usePluginGameLaunchApi)
            {
                if (GetAppConfigValue("EnableConsole").ToBool())
                {
                    WatchOutputLog = new CancellationTokenSource();
                    ReadOutputLog();
                }
            }

            if ((_Settings?.SettingsCollapseScreen.UseCustomResolution ?? false) && height != 0 && width != 0)
            {
                SetBackScreenSettings(_Settings, height, width, CurrentGameProperty);
            }

            GameRunningWatcher(_Settings);
            GameLaunchedBehavior behavior = GetAppConfigValue("GameLaunchedBehavior").ToEnum<GameLaunchedBehavior>();

            switch (behavior)
            {
                case GameLaunchedBehavior.ToTray:
                    WindowUtility.ToggleToTray_MainWindow();
                    break;
                case GameLaunchedBehavior.Nothing:
                    break;
                // ReSharper disable once RedundantCaseLabel
                case GameLaunchedBehavior.Minimize:
                default:
                    WindowUtility.WindowMinimize(false);
                    break;
            }

            if (GetAppConfigValue("LowerCollapsePrioOnGameLaunch").ToBool())
            {
                if (usePluginGameLaunchApi)
                {
                    CollapsePrioControl(((PluginPresetConfigWrapper)_gamePreset)
                                       .RunGameContext.WaitRunningGameAsync);
                }
                else
                {
                    CollapsePrioControl(x => proc?.WaitForExitAsync(x) ?? Task.CompletedTask);
                }
            }

            // Set game process priority to Above Normal when GameBoost is on
            if (isUseGameBoost && !usePluginGameLaunchApi)
            {
                _ = Task.FromResult(_ = GameBoost_Invoke(CurrentGameProperty));
            }

            // Run game process watcher
            await CheckRunningGameInstance(_gamePreset, PageToken.Token);
        }
        catch (Win32Exception ex)
        {
            Logger.WriteLine($"There is a problem while trying to launch Game with Region: {_gamePreset.ZoneName}\r\nTraceback: {ex}", LogType.Error, true);
            ErrorSender.SendException(new Win32Exception($"There was an error while trying to launch the game!\r\tThrow: {ex}", ex));
            IsSkippingUpdateCheck = false;
        }
    }

    private static int CreateProcessWithParent(string parent, string applicationPath, string arguments,
                                                  string workingDirectory)
    {
        var parentHandle = nint.Zero;
        var hToken = nint.Zero;
        var hDuplicateToken = nint.Zero;
        var attributeList = nint.Zero;
        var pHandle = nint.Zero;

        try
        {
            // Get the handle of the parent process
            var parentProc = Process.GetProcessesByName(parent).FirstOrDefault();
            if (parentProc == null)
                return -1;
            const int PROCESS_CREATE_PROCESS = 0x0080;
            parentHandle = PInvoke.OpenProcess(PROCESS_CREATE_PROCESS, false, parentProc.Id);
            if (parentHandle == nint.Zero)
                return -1;

            // Obtain the current process token
            if (!PInvoke.OpenProcessToken(Process.GetCurrentProcess().Handle, TOKEN_ACCESS.TOKEN_ALL_ACCESS, out hToken))
                return -1;
            if (!PInvoke.DuplicateTokenEx(hToken, TOKEN_ACCESS.TOKEN_ALL_ACCESS, nint.Zero,
                                          SECURITY_IMPERSONATION_LEVEL.SecurityImpersonation, TOKEN_TYPE.TokenPrimary,
                                          out hDuplicateToken))
                return -1;

            // Initialize the attribute list with the parent process
            var siex = new STARTUPINFOEX();
            siex.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
            var attributeSize = nint.Zero;
            PInvoke.InitializeProcThreadAttributeList(nint.Zero, 1, 0, ref attributeSize);
            attributeList = Marshal.AllocHGlobal(attributeSize);
            if (!PInvoke.InitializeProcThreadAttributeList(attributeList, 1, 0, ref attributeSize))
                return -1;
            pHandle = Marshal.AllocHGlobal(nint.Size);
            Marshal.WriteIntPtr(pHandle, parentHandle);
            if (!PInvoke.UpdateProcThreadAttribute(attributeList, 0, PROC_THREAD_ATTRIBUTE.PARENT_PROCESS, pHandle, nint.Size,
                                                   nint.Zero, nint.Zero))
                return -1;
            siex.lpAttributeList = attributeList;

            // Create the new process as a child of the specified parent process, and with our process user token
            var ok = PInvoke.CreateProcessAsUser(hDuplicateToken, applicationPath, arguments, nint.Zero, nint.Zero, false,
                                                 ProcessCreationFlags.EXTENDED_STARTUPINFO_PRESENT, nint.Zero, workingDirectory, ref siex,
                                                  out var pi);
            if (!ok)
                return -1;

            PInvoke.CloseHandle(pi.hProcess);
            PInvoke.CloseHandle(pi.hThread);

            // The parent process is not us, so the new process cannot set the foreground window on its own.
            // Allow it explicitly, so it can bring its own window to the front.
            PInvoke.AllowSetForegroundWindow((int) pi.dwProcessId);

            return (int) pi.dwProcessId;
        }
        finally
        {
            if (hDuplicateToken != nint.Zero)
                PInvoke.CloseHandle(hDuplicateToken);

            if (hToken != nint.Zero)
                PInvoke.CloseHandle(hToken);

            if (pHandle != nint.Zero)
                Marshal.FreeHGlobal(pHandle);

            if (attributeList != nint.Zero)
            {
                PInvoke.DeleteProcThreadAttributeList(attributeList);
                Marshal.FreeHGlobal(attributeList);
            }

            if (parentHandle != nint.Zero)
                PInvoke.CloseHandle(parentHandle);
        }
    }

    // Use this method to do something when game is closed
    private async void GameRunningWatcher(IGameSettings? _settings)
    {
        ArgumentNullException.ThrowIfNull(_settings);

        await Task.Delay(5000);
        while (_cachedIsGameRunning)
        {
            await Task.Delay(3000);
        }

        if (ResizableWindowHookToken != null)
        {
            await ResizableWindowHookToken.CancelAsync();
            ResizableWindowHookToken.Dispose();
        }

        // Stopping GameLogWatcher
        if (GetAppConfigValue("EnableConsole").ToBool())
        {
            if (WatchOutputLog == null) return;
            await WatchOutputLog.CancelAsync();
        }

        // Stop PreLaunchCommand process
        if (_settings.SettingsCollapseMisc!.GamePreLaunchExitOnGameStop) PreLaunchCommand_ForceClose();

        // Window manager on game closed
        switch (GetAppConfigValue("GameLaunchedBehavior").ToString())
        {
            case "Minimize":
                WindowUtility.WindowRestore();
                break;
            case "ToTray":
                WindowUtility.CurrentWindow?.Show();
                WindowUtility.WindowRestore();
                break;
            case "Nothing":
                break;
            default:
                WindowUtility.WindowRestore();
                break;
        }

        // Run Post Launch Command
        if (_settings.SettingsCollapseMisc.UseAdvancedGameSettings && _settings.SettingsCollapseMisc.UseGamePostExitCommand) PostExitCommand(_settings);

        // Re-enable update check
        IsSkippingUpdateCheck = false;
    }

    private static void StopGame(PresetConfig gamePreset)
    {
        ArgumentNullException.ThrowIfNull(gamePreset);
        try
        {
            if (gamePreset is PluginPresetConfigWrapper { RunGameContext.IsFeatureAvailable: true } pluginGamePreset)
            {
                Logger.WriteLine("Trying to stop game process from plugin...", LogType.Scheme, true);
                pluginGamePreset.RunGameContext.KillRunningGame(out _, out _, out _);
            }
            else
            {
                Process[] gameProcess = Process.GetProcessesByName(gamePreset.GameExecutableName!.Split('.')[0]);
                foreach (Process p in gameProcess)
                {
                    Logger.WriteLine($"Trying to stop game process {gamePreset.GameExecutableName.Split('.')[0]} at PID {p.Id}", LogType.Scheme, true);
                    p.Kill();
                    p.Dispose();
                }
            }
        }
        catch (Win32Exception ex)
        {
            SentryHelper.ExceptionHandler(ex, SentryHelper.ExceptionType.UnhandledOther);
            Logger.WriteLine($"There is a problem while trying to stop Game with Region: {gamePreset.ZoneName}\r\nTraceback: {ex}", LogType.Error, true);
        }
    }
#nullable restore
    #endregion

    #region Game Launch Argument Builder

    public string CustomArgsValue
    {
        get => CurrentGameProperty?.GameSettings?.SettingsCustomArgument.CustomArgumentValue;
        set
        {
            if (CurrentGameProperty.GameSettings == null)
                return;

            CurrentGameProperty.GameSettings.SettingsCustomArgument.CustomArgumentValue = value;
        }
    }

    public bool UseCustomArgs
    {
        get => CurrentGameProperty?.GameSettings?.SettingsCollapseMisc.UseCustomArguments ?? false;
        set
        {
            if (CurrentGameProperty.GameSettings == null)
                return;

            CustomArgsTextBox.IsEnabled                                              = CustomStartupArgsSwitch.IsOn;
            CurrentGameProperty.GameSettings.SettingsCollapseMisc.UseCustomArguments = value;
        } 
            
    }
        
    public bool UseCustomBGRegion
    {
        get
        {
            bool value = CurrentGameProperty?.GameSettings?.SettingsCollapseMisc?.UseCustomRegionBG ?? false;
            ChangeGameBGButton.IsEnabled = value;
            string path = CurrentGameProperty?.GameSettings?.SettingsCollapseMisc?.CustomRegionBGPath ?? "";
            BGPathDisplay.Text = Path.GetFileName(path);
            return value;
        }
        set
        {
            ChangeGameBGButton.IsEnabled = value;

            if (CurrentGameProperty?.GameSettings == null)
                return;

            var regionBgPath = CurrentGameProperty.GameSettings.SettingsCollapseMisc.CustomRegionBGPath;
            if (string.IsNullOrEmpty(regionBgPath) || !File.Exists(regionBgPath))
            {
                regionBgPath = Path.GetFileName(GetAppConfigValue("CustomBGPath").ToString());
                CurrentGameProperty.GameSettings.SettingsCollapseMisc
                                   .CustomRegionBGPath = regionBgPath;
            }

            CurrentGameProperty.GameSettings.SettingsCollapseMisc.UseCustomRegionBG = value;
            CurrentGameProperty.GameSettings.SaveBaseSettings();

            BGPathDisplay.Text = Path.GetFileName(regionBgPath);
        } 
    }
    #endregion

    #region Game Log Method
    private async void ReadOutputLog()
    {
        var saveGameLog = GetAppConfigValue("IncludeGameLogs").ToBool();
        InitializeConsoleValues();
            
        // JUST IN CASE
        // Sentry issue ref : COLLAPSE-LAUNCHER-55; Event ID: 13059407
        if (int.IsNegative(barWidth)) barWidth = 30;
            
        Logger.WriteLine($"Are Game logs getting saved to Collapse logs: {saveGameLog}", LogType.Scheme, true);
            
        try
        {
            var gameDirAppDataPath = CurrentGameProperty.GameVersion?.GameDirAppDataPath;
            var gameOutputLogName = CurrentGameProperty.GameVersion?.GameOutputLogName;
            if (string.IsNullOrEmpty(gameDirAppDataPath) || string.IsNullOrEmpty(gameOutputLogName))
            {
                Logger.WriteLine("Game log path is not set! Cannot read game logs!", LogType.Error, saveGameLog);
                return;
            }
            string logPath = Path.Combine(gameDirAppDataPath, gameOutputLogName);
            if (!Directory.Exists(Path.GetDirectoryName(logPath)))
                Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);

            List<Task> readLogTasks = [];

            if (CurrentGameProperty.GamePreset.GameType == GameNameType.Zenless)
            {
                string logDir = Path.Combine(CurrentGameProperty.GameVersion.GameDirPath, @"ZenlessZoneZero_Data\Persistent\LogDir\");
                string engineLogDir = null;
                if (CurrentGameLauncherApi is HypApiLoader { LauncherGameConfig.Data: { } hypLauncherConfig } &&
                    hypLauncherConfig.TryFindByBizOrId(CurrentGameProperty.GameVersion.GameBiz,
                                                       CurrentGameProperty.GameVersion.GameId,
                                                       out HypLauncherGameConfigEntry hypLauncherConfigEntry) &&
                    hypLauncherConfigEntry.GameLogGenDir != null)
                {
                    engineLogDir = Path.Combine(Environment.ExpandEnvironmentVariables(hypLauncherConfigEntry.GameLogGenDir), "Player.log");
                }

                _ = Directory.CreateDirectory(logDir); // Always ensure that the LogDir will always be created.

                bool newLog = await FileUtility.WaitForNewFileAsync(logDir, 20000, WatchOutputLog.Token);
                if (!newLog)
                {
                    Logger.WriteLine("Cannot get Zenless' log file due to timeout! Your computer too fast XD",
                                 LogType.Warning, saveGameLog);
                    return;
                }

                string logPat = FileUtility.GetLatestFile(logDir, "NAP_*.log");

                if (!string.IsNullOrEmpty(logPat)) logPath = logPat;
                if (!string.IsNullOrEmpty(engineLogDir))
                {
                    readLogTasks.Add(TailLogFileFromPathAsync(engineLogDir,
                                                              saveGameLog,
                                                              token: WatchOutputLog.Token));
                }
            }
            else
            {
                // If the log file exist beforehand, move it and make a new one
                if (File.Exists(logPath))
                {
                    FileUtility.RenameFileWithPrefix(logPath, "-old", true);
                } 
            }

            bool requireWindowExclusivePayload =
                CurrentGameProperty.GameSettings?.SettingsCollapseScreen.UseExclusiveFullscreen ?? false;

            readLogTasks.Add(TailLogFileFromPathAsync(logPath,
                                                      saveGameLog,
                                                      requireWindowExclusivePayload
                                                          ? ExclusiveWindowPayloadReader
                                                          : null,
                                                      token: WatchOutputLog.Token)
                            );

            await Task.WhenAll(readLogTasks);

            void ExclusiveWindowPayloadReader(string line)
            {
                if (!requireWindowExclusivePayload || line != "MoleMole.MonoGameEntry:Awake()")
                {
                    return;
                }

                StartExclusiveWindowPayload();
                Interlocked.Exchange(ref requireWindowExclusivePayload, false);
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore when cancelled
        }
        catch (Exception ex)
        {
            await SentryHelper.ExceptionHandlerAsync(ex, SentryHelper.ExceptionType.UnhandledOther);
            Logger.WriteLine($"There were a problem in Game Log Reader\r\n{ex}", LogType.Error);
        }
    }

    private static async Task TailLogFileFromPathAsync(string            path,
                                                       bool              isCopyToLauncherLog,
                                                       Action<string>?   lineConsumer  = null,
                                                       int               waitPoolingMs = 200,
                                                       CancellationToken token         = default)
    {
        Logger.WriteLine($"Reading Game's log file from {path}", LogType.Default, isCopyToLauncherLog);
        await using FileStream fs = new(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using StreamReader reader = new(fs);

        while (true)
        {
            token.ThrowIfCancellationRequested();
            while (await reader.ReadLineAsync(token) is { } line)
            {
                lineConsumer?.Invoke(line);
                Logger.WriteLine(line, LogType.Game, isCopyToLauncherLog);
            }

            await Task.Delay(waitPoolingMs, token);
        }

        // ReSharper disable once FunctionNeverReturns
    }
    #endregion

    #region Exclusive Window Payload
    private async void StartExclusiveWindowPayload()
    {
        nint _windowPtr = ProcessChecker.GetProcessWindowHandle(CurrentGameProperty.GameVersion?.GamePreset.GameExecutableName ?? "");
        await Task.Delay(1000);
        Windowing.HideWindow(_windowPtr);
        await Task.Delay(1000);
        Windowing.ShowWindow(_windowPtr);
    }
    #endregion

    #region Game Resizable Window Payload
    private async void StartResizableWindowPayload(string                 executableName,
                                                   IGameSettingsUniversal settings,
                                                   PresetConfig           gamePreset,
                                                   int?                   height,
                                                   int?                   width)
    {
        try
        {
            GameNameType gameType = gamePreset.GameType;

            // Check if the game is using Resizable Window settings
            if (!settings.SettingsCollapseScreen.UseResizableWindow) return;
            ResizableWindowHookToken = new CancellationTokenSource();

            while (!ResizableWindowHookToken.IsCancellationRequested &&
                   !CurrentGameProperty.TryGetGameProcessIdWithActiveWindow(out _, out _))
            {
                await Task.Delay(200, ResizableWindowHookToken.Token);
            }

            string gameExecutablePath = Path.Combine(CurrentGameProperty.GameVersion?.GameDirPath.NormalizePath() ?? "",
                                                     executableName.NormalizePath());
            executableName = Path.GetFileNameWithoutExtension(gameExecutablePath);
            var gameExecutableDirectory = Path.GetDirectoryName(gameExecutablePath);
            if (string.IsNullOrEmpty(gameExecutableDirectory))
            {
                Logger.WriteLine("Game executable directory is not set! Cannot start Resizable Window payload!", LogType.Error);
                return;
            }

            if (gameType is GameNameType.Plugin)
            {
                await Task.Run(() => ((PluginPresetConfigWrapper)gamePreset)
                  .UseToggledGameLaunchContext()
                  .StartResizableWindowHookAsync(executableName,
                                                 height,
                                                 width,
                                                 gameExecutableDirectory,
                                                 ResizableWindowHookToken.Token));
                return;
            }

            // Set the pos + size reinitialization to true if the game is Honkai: Star Rail or ZZZ
            // This is required for Honkai: Star Rail or ZZZ since the game will reset its pos + size. Making
            // it impossible to use custom resolution (but since you are using Collapse, it's now
            // possible :teriStare:)
            bool isNeedToResetPos = gameType is GameNameType.StarRail or GameNameType.Zenless;
            await Task.Run(() => ResizableWindowHook.StartHook(executableName,
                                                               height,
                                                               width,
                                                               isNeedToResetPos,
                                                               ILoggerHelper.GetILogger(),
                                                               gameExecutableDirectory,
                                                               ResizableWindowHookToken.Token));
        }
        catch (Exception ex)
        {
            Logger.WriteLine($"Error while initializing Resizable Window payload!\r\n{ex}");
            ErrorSender.SendException(ex, ErrorType.GameError);
        }
    }

    private static async void SetBackScreenSettings(IGameSettings      settingsUniversal,
                                                    int                height,
                                                    int                width,
                                                    GamePresetProperty gameProp)
    {
        // Wait for the game to fully initialize
        await Task.Delay(20000);
        try
        {
            settingsUniversal.SettingsScreen.height = height;
            settingsUniversal.SettingsScreen.width  = width;
            settingsUniversal.SettingsScreen.Save();

            // For those stubborn game
            // Kinda unneeded but :FRICK:
            switch (gameProp.GamePreset.GameType)
            {
                case GameNameType.Zenless:
                    var screenManagerZ = GameSettings.Zenless.ScreenManager.Load(settingsUniversal);
                    screenManagerZ.width  = width;
                    screenManagerZ.height = height;
                    screenManagerZ.Save();
                    break;
                    
                case GameNameType.Honkai:
                    var screenManagerH = GameSettings.Honkai.ScreenSettingData.Load(settingsUniversal);
                    screenManagerH.width  = width;
                    screenManagerH.height = height;
                    screenManagerH.Save();
                    break;
            }
                
            Logger.WriteLine($"[SetBackScreenSettings] Completed task! {width}x{height}", LogType.Scheme, true);
        }
        catch(Exception ex)
        {
            await SentryHelper.ExceptionHandlerAsync(ex, SentryHelper.ExceptionType.UnhandledOther);
            Logger.WriteLine($"[SetBackScreenSettings] Failed to set Screen Settings!\r\n{ex}", LogType.Error, true);
        }

    }
    #endregion

    #region Pre/Post Game Launch Command

    private static readonly string CmdPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");

    private Process _procPreGLC;

    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    private async void PreLaunchCommand(IGameSettingsUniversal settings)
    {
        try
        {
            var preGameLaunchCommand = settings?.SettingsCollapseMisc?.GamePreLaunchCommand;
            if (string.IsNullOrEmpty(preGameLaunchCommand)) return;

            Logger.WriteLine($"Using Pre-launch command : {preGameLaunchCommand}\r\n" +
                         $"Game launch is delayed by {settings.SettingsCollapseMisc.GameLaunchDelay} ms\r\n\t" +
                         $"BY USING THIS, NO SUPPORT IS PROVIDED IF SOMETHING HAPPENED TO YOUR ACCOUNT, GAME, OR SYSTEM!",
                         LogType.Warning, true);

            _procPreGLC = new Process();

            _procPreGLC.StartInfo.FileName               = CmdPath;
            _procPreGLC.StartInfo.Arguments              = "/S /C " + "\"" + preGameLaunchCommand + "\"";
            _procPreGLC.StartInfo.CreateNoWindow         = true;
            _procPreGLC.StartInfo.UseShellExecute        = false;
            _procPreGLC.StartInfo.RedirectStandardOutput = true;
            _procPreGLC.StartInfo.RedirectStandardError  = true;

            _procPreGLC.OutputDataReceived += GLC_OutputHandler;
            _procPreGLC.ErrorDataReceived  += GLC_ErrorHandler;

            _procPreGLC.Start();

            _procPreGLC.BeginOutputReadLine();
            _procPreGLC.BeginErrorReadLine();

            await _procPreGLC.WaitForExitAsync();
                
            _procPreGLC.OutputDataReceived -= GLC_OutputHandler;
            _procPreGLC.ErrorDataReceived  -= GLC_ErrorHandler;
        }
        catch (Win32Exception ex)
        {
            Logger.WriteLine($"There is a problem while trying to launch Pre-Game Command with Region: " +
                         $"{CurrentGameProperty.GameVersion?.GamePreset.ZoneName}\r\nTraceback: {ex}", LogType.Error, true);
            ErrorSender.SendException(new Win32Exception($"There was an error while trying to launch Pre-Launch command!\r\tThrow: {ex}", ex));
        }
        finally
        {
            _procPreGLC?.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    private void PreLaunchCommand_ForceClose()
    {
        try
        {
            if (_procPreGLC == null || _procPreGLC.HasExited || _procPreGLC.Id == 0 ) return;

            // Kill main and child processes
            var taskKill = new Process();
            taskKill.StartInfo.FileName =
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "taskkill.exe");
            
            taskKill.StartInfo.Arguments = $"/F /T /PID {_procPreGLC.Id}";
            taskKill.Start();
            taskKill.WaitForExit();

            Logger.WriteLine("Pre-launch command has been forced to close!", LogType.Warning, true);
        }
        // Ignore external errors
        catch (InvalidOperationException ioe)
        {
            SentryHelper.ExceptionHandler(ioe);
        }
        catch (Win32Exception we)
        {
            SentryHelper.ExceptionHandler(we);
        }
        catch (Exception ex)
        {
            SentryHelper.ExceptionHandler(ex, SentryHelper.ExceptionType.UnhandledOther);
            Logger.WriteLine($"Error when trying to close Pre-GLC!\r\n{ex}", LogType.Error, true);
        }
    }

    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    private static async void PostExitCommand(IGameSettingsUniversal settings)
    {
        try
        {
            var postGameExitCommand = settings?.SettingsCollapseMisc?.GamePostExitCommand;
            if (string.IsNullOrEmpty(postGameExitCommand)) return;

            Logger.WriteLine($"Using Post-launch command : {postGameExitCommand}\r\n\t" +
                         $"BY USING THIS, NO SUPPORT IS PROVIDED IF SOMETHING HAPPENED TO YOUR ACCOUNT, GAME, OR SYSTEM!",
                         LogType.Warning, true);

            Process procPostGLC = new Process();

            procPostGLC.StartInfo.FileName               = CmdPath;
            procPostGLC.StartInfo.Arguments              = "/S /C " + "\"" + postGameExitCommand + "\"";
            procPostGLC.StartInfo.CreateNoWindow         = true;
            procPostGLC.StartInfo.UseShellExecute        = false;
            procPostGLC.StartInfo.RedirectStandardOutput = true;
            procPostGLC.StartInfo.RedirectStandardError  = true;

            procPostGLC.OutputDataReceived += GLC_OutputHandler;
            procPostGLC.ErrorDataReceived  += GLC_ErrorHandler;

            procPostGLC.Start();
            procPostGLC.BeginOutputReadLine();
            procPostGLC.BeginErrorReadLine();

            await procPostGLC.WaitForExitAsync();

            procPostGLC.OutputDataReceived -= GLC_OutputHandler;
            procPostGLC.ErrorDataReceived  -= GLC_ErrorHandler;
        }
        catch (Win32Exception ex)
        {
            Logger.WriteLine($"There is a problem while trying to launch Post-Game Command with command:\r\n\t" +
                         $"{settings?.SettingsCollapseMisc?.GamePostExitCommand}\r\n" +
                         $"Traceback: {ex}", LogType.Error, true);
            ErrorSender.SendException(new Win32Exception($"There was an error while trying to launch Post-Exit command\r\tThrow: {ex}", ex));
        }
    }

    private static void GLC_OutputHandler(object _, DataReceivedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.Data)) Logger.WriteLine(e.Data, LogType.GLC, true);
    }

    private static void GLC_ErrorHandler(object _, DataReceivedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.Data)) Logger.WriteLine($"ERROR RECEIVED!\r\n\t" + $"{e.Data}", LogType.GLC, true);
    }
    #endregion

    #region Game Running State
    private async Task CheckRunningGameInstance(PresetConfig presetConfig, CancellationToken token)
    {
        bool usePluginGameLaunchApi = presetConfig is PluginPresetConfigWrapper { RunGameContext.IsFeatureAvailable: true };
        DateTime pluginLaunchedGameTime =
            (presetConfig as PluginPresetConfigWrapper)?.RunGameContext.GameLaunchStartTime ?? default;

        TextBlock startGameBtnText = (StartGameBtn.Content as Grid)!.Children.OfType<TextBlock>().FirstOrDefault();
        FontIcon startGameBtnIcon = (StartGameBtn.Content as Grid)!.Children.OfType<FontIcon>().FirstOrDefault();
        Grid startGameBtnAnimatedIconGrid = (StartGameBtn.Content as Grid)!.Children.OfType<Grid>().FirstOrDefault();
        // AnimatedVisualPlayer    StartGameBtnAnimatedIcon      = StartGameBtnAnimatedIconGrid!.Children.OfType<AnimatedVisualPlayer>().FirstOrDefault();
        string       startGameBtnIconGlyph        = startGameBtnIcon!.Glyph;
        const string startGameBtnRunningIconGlyph = "";

        startGameBtnIcon.EnableSingleImplicitAnimation(VisualPropertyType.Opacity);
        startGameBtnAnimatedIconGrid.EnableSingleImplicitAnimation(VisualPropertyType.Opacity);

        try
        {
            while (CurrentGameProperty.IsGameRunning)
            {
                _cachedIsGameRunning = true;

                StartGameBtn.IsEnabled = false;
                if (startGameBtnText != null && startGameBtnAnimatedIconGrid != null)
                {
                    startGameBtnText.Text                = Locale.Current.Lang?._HomePage?.StartBtnRunning;
                    startGameBtnIcon.Glyph               = startGameBtnRunningIconGlyph;
                    startGameBtnAnimatedIconGrid.Opacity = 0;
                    startGameBtnIcon.Opacity             = 1;

                    startGameBtnText.UpdateLayout();

                    RepairGameButton.IsEnabled       = false;
                    UninstallGameButton.IsEnabled    = false;
                    CustomArgsTextBox.IsEnabled      = false;
                    MoveGameLocationButton.IsEnabled = false;
                    StopGameButton.IsEnabled         = true;

                    PlaytimeIdleStack.Visibility    = Visibility.Collapsed;
                    PlaytimeRunningStack.Visibility = Visibility.Visible;

                    int processId = 0;
                    if ((!usePluginGameLaunchApi && CurrentGameProperty.TryGetGameProcessIdWithActiveWindow(out processId, out _)) ||
                        (usePluginGameLaunchApi && CurrentGameProperty.IsGameRunning))
                    {
                        Logger.WriteLine($"{new string('=', barWidth)} GAME STARTED {new string('=', barWidth)}", LogType.Warning, true);

                        Process currentGameProcess = null!;
                        if (!usePluginGameLaunchApi)
                            currentGameProcess = Process.GetProcessById(processId);

                        Task playtimeTask = Task.CompletedTask;
                        try
                        {
                            // HACK: For some reason, the text still unchanged.
                            //       Make sure the start game button text also changed.
                            startGameBtnText.Text = Locale.Current.Lang?._HomePage?.StartBtnRunning;
                            DateTime fromActivityOffset = currentGameProcess?.StartTime ?? pluginLaunchedGameTime;
                            IGameSettingsUniversal gameSettings = CurrentGameProperty!.GameSettings!.AsIGameSettingsUniversal();
                            PresetConfig gamePreset = CurrentGameProperty.GamePreset;

                        #if !DISABLEDISCORD
                            if (ToggleRegionPlayingRpc)
                                AppDiscordPresence.SetActivity(DiscordActivityType.Play, fromActivityOffset.ToUniversalTime());
                        #endif

                            int height = gameSettings.SettingsScreen?.height ?? 0;
                            int width  = gameSettings.SettingsScreen?.width ?? 0;

                            // Start the resizable window payload
                            StartResizableWindowPayload(gamePreset.GameExecutableName,
                                                        gameSettings,
                                                        gamePreset,
                                                        height,
                                                        width);

                            Task ProcessAwaiter(CancellationToken x) =>
                                // ReSharper disable once AccessToDisposedClosure
                                currentGameProcess?.WaitForExitAsync(x) ?? (!usePluginGameLaunchApi
                                    ? Task.CompletedTask
                                    : ((PluginPresetConfigWrapper)presetConfig).RunGameContext.WaitRunningGameAsync(x));

                            playtimeTask = CurrentGameProperty!.GamePlaytime!.StartSessionFromAwaiter(ProcessAwaiter);

                            await ProcessAwaiter(token);

                            Logger.WriteLine($"{new string('=', barWidth)} GAME STOPPED {new string('=', barWidth)}", LogType.Warning, true);
                        }
                        finally
                        {
                            await playtimeTask;
                            currentGameProcess?.Dispose();
                        }
                    }
                }

                await Task.Delay(RefreshRate, token);
            }

            _cachedIsGameRunning = false;

            StartGameBtn.IsEnabled = true;
            startGameBtnText!.Text = Locale.Current.Lang?._HomePage?.StartBtn;
            startGameBtnIcon.Glyph = startGameBtnIconGlyph;
            if (startGameBtnAnimatedIconGrid != null)
            {
                startGameBtnAnimatedIconGrid.Opacity = 1;
            }

            startGameBtnIcon.Opacity = 0;

            GameStartupSetting.IsEnabled     = true;
            RepairGameButton.IsEnabled       = true;
            MoveGameLocationButton.IsEnabled = true;
            UninstallGameButton.IsEnabled    = true;
            CustomArgsTextBox.IsEnabled      = true;
            StopGameButton.IsEnabled         = false;

            PlaytimeIdleStack.Visibility    = Visibility.Visible;
            PlaytimeRunningStack.Visibility = Visibility.Collapsed;
                
        #if !DISABLEDISCORD
            AppDiscordPresence.SetActivity(DiscordActivityType.Idle);
        #endif
        }
        catch (TaskCanceledException)
        {
            // Ignore
            Logger.WriteLine("Game run watcher has been terminated!");
        }
        catch (Exception ex)
        {
            await SentryHelper.ExceptionHandlerAsync(ex, SentryHelper.ExceptionType.UnhandledOther);
            Logger.WriteLine($"Error when checking if game is running!\r\n{ex}", LogType.Error, true);
        }
    }
    #endregion
}
