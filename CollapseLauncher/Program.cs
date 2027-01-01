using CollapseLauncher.Extension;
using CollapseLauncher.Helper;
using CollapseLauncher.Helper.Database;
using CollapseLauncher.Helper.Image;
using CollapseLauncher.Helper.InternalPInvoke;
using CollapseLauncher.Helper.Update;
using Hi3Helper.Data;
using Hi3Helper.EncTool;
using Hi3Helper.EncTool.Hashes;
using Hi3Helper.Http.Legacy;
using Hi3Helper.Log;
using Hi3Helper.MagicScaler.LibheifCL;
using Hi3Helper.SentryHelper;
using Hi3Helper.Shared.ClassStruct;
using Hi3Helper.Win32.ManagedTools;
using Hi3Helper.Win32.Native.LibraryImport;
using InnoSetupHelper;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Settings;
using Microsoft.Win32;
using PhotoSauce.MagicScaler;
using PhotoSauce.NativeCodecs.Libjxl;
using PhotoSauce.NativeCodecs.Libwebp;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Velopack;
using WinRT;
using static CollapseLauncher.ArgumentParser;
using static CollapseLauncher.InnerLauncherConfig;
using static Hi3Helper.Shared.Region.LauncherConfig;

// ReSharper disable SwitchStatementMissingSomeEnumCasesNoDefault
// ReSharper disable CommentTypo
// ReSharper disable IdentifierTypo
// ReSharper disable StringLiteralTypo
// ReSharper disable UnusedMember.Global

#nullable enable
#pragma warning disable CS0618
namespace CollapseLauncher
{
    public static class MainEntryPoint
    {
        // Decide AUMID string
        public const   string AppAumid = "Collapse";
        public static  int    InstanceCount      { get; private set; }
        private static App?   CurrentAppInstance { get; set; }

        [STAThread]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Main(params string[] args)
        {
            try
            {
                args = KillParentPidIfRestartRequested(args);
                AppCurrentArgument = [.. args];
#if PREVIEW
                IsPreview = true;
#endif

                // Initialize Application Configs and apply default settings.
                InitAppPreset();

                // Handle single-instance + UAC: reuse an already running elevated instance when
                // enabled, otherwise elevate once via runas instead of prompting on every launch.
                if (!SingleInstanceElevation.EnsureSingleInstance(args))
                {
                    return;
                }

                // Use custom Dll import resolver
                NativeLibrary.SetDllImportResolver(Assembly.GetExecutingAssembly(), CollapsePInvoke.DllImportResolver);

                // Initialize Application Icons to Static Variables
                InitAppIcons();

                // Initialize Logger
                Logger.UseConsoleLog(IsConsoleEnabled, AppGameLogsFolder);

                // Initialize Localization Files
                InitLocale();

                // Initialize Critical Modules (Including Sentry SDK and WASDK+WinRT ComWrappers)
                InitCriticalModules();

                // Perform AppActivation Redirection.
                AppActivation.Enable();
                if (AppActivation.DecideRedirection())
                {
                    return; // Rage quit :>
                }

                // Log Application Info
                Logger.WriteLine(string.Format("Running Collapse Launcher [{0}], [{3}], under {1}, as {2}",
                                           LauncherUpdateHelper.LauncherCurrentVersionString,
                                           GetVersionString(),
                                       #if DEBUG
                                           Environment.UserName,
                                       #else
                                           "[REDACTED]",
                                       #endif
                                           IsPreview ? "Preview" : "Stable"), LogType.Scheme, true);

                Logger.WriteLine($"Runtime: {RuntimeInformation.FrameworkDescription} - WindowsAppSDK {WindowsAppSdkVersion}",
                             LogType.Scheme, true);
                Logger.WriteLine($"Built from repo {ThisAssembly.Git.RepositoryUrl}\r\n\t" +
                             $"Branch {ThisAssembly.Git.Branch} - Commit {ThisAssembly.Git.Commit} at {ThisAssembly.Git.CommitDate}",
                             LogType.Scheme, true);

                // Parse arguments for app activation
                ParseArguments(args);

                // Try run and check if the main application can be run (if other modes m_appMode is not set)
                if (!IsRunMainApp())
                {
                    return; // Rage quit :>
                }

                // Now we start the main course :)

                // Reason: These are methods that either has its own error handling and/or not that important,
                // so the execution could continue without anything to worry about **technically**
                CheckRuntimeFeatures();

                InitializeExperimentalWinUIFeatures();
                Application.Start(_ =>
                {
                    DispatcherQueue dispatcherQueue = DispatcherQueue.GetForCurrentThread();
                    DispatcherQueueExtensions.CurrentDispatcherQueue = dispatcherQueue;

                    DispatcherQueueSynchronizationContext context = new(dispatcherQueue);
                    SynchronizationContext.SetSynchronizationContext(context);

                    // ReSharper disable once ObjectCreationAsStatement
                    CurrentAppInstance = new App
                    {
                        HighContrastAdjustment = ApplicationHighContrastAdjustment.None
                    };
                });
            }
#if !DEBUG
            catch (Exception ex)
            {
                if (SentryHelper.IsEnabled && !SentryHelper.IsInitialized)
                {
                    InitSentrySdk();
                }

                SentryHelper.ExceptionHandler(ex, SentryHelper.ExceptionType.UnhandledOther);
                SpawnFatalErrorConsole(ex);
            }
#else
            // ReSharper disable once RedundantCatchClause
            // Reason: warning shaddap-er
            catch (Exception ex)
            {
                if (SentryHelper.IsEnabled && !SentryHelper.IsInitialized)
                {
                    InitSentrySdk();
                }

                SentryHelper.ExceptionHandler(ex, SentryHelper.ExceptionType.UnhandledOther);
                throw;
            }
#endif
            finally
            {
                HttpLogInvoker.DownloadLog -= HttpClientLogWatcher!;
            }
        }

        private static void InitializeExperimentalWinUIFeatures()
        {
            // Self reminder to: @neon-nyan.
            // Make sure that the XamlOptionalChanges APIs are available among 2.3.x releases. If not, then remove them.
            // As per PR below, this opt-in features should be removed in the next release:
            // https://github.com/sundaramramaswamy/microsoft-ui-xaml/blob/069fbc9683b3b07df5549961e00251439a6916cd/specs/XamlOptionalChanges/XamlOptionalChanges-Spec.md#xamlchangeid-enum
            EnableXamlOpts(XamlChangeId.DefaultStyleOptimizations,
                           XamlChangeId.DeferContextFlyoutInit,
                           XamlChangeId.OptimizeApplyStyles);
            return;

            static void EnableXamlOpts(params ReadOnlySpan<XamlChangeId> ids)
            {
                foreach (XamlChangeId id in ids)
                {
                    bool isPreviouslyEnabled = XamlOptionalChanges.IsChangeEnabled(id);
                    try
                    {
                        if (!XamlOptionalChanges.EnableChange(id))
                        {
                            throw new NotSupportedException($"XAML Change ID: {id} is not supported");
                        }
                    }
                    catch (NotSupportedException ex)
                    {
                        Logger.WriteLine("[InitializeExperimentalWinUIFeatures]" + ex.Message, LogType.Scheme, true);
                    }

                    bool isEnabled = XamlOptionalChanges.IsChangeEnabled(id);
                    Logger.WriteLine($"[XAML_EXPERIMENTAL_OPTS]: {id} ({(int)id}) {(isEnabled ? "has been enabled" : "is not supported")} ({(!isPreviouslyEnabled ? "was previously disabled" : "was already enabled")})", LogType.Debug, true);
                }
            }
        }

        // In order to prevent unexpected over-optimization from the JIT, NoInlining is applied.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void InitAppIcons()
        {
            // Extract icons from the executable file
            string mainModulePath = AppExecutablePath;
            uint iconCount = PInvoke.ExtractIconEx(mainModulePath, -1, nint.Zero, nint.Zero, 0);
            if (iconCount > 0)
            {
                nint[] largeIcons = new nint[1];
                nint[] smallIcons = new nint[1];
                nint largeIconsArrayP = Marshal.UnsafeAddrOfPinnedArrayElement(largeIcons, 0);
                nint smallIconsArrayP = Marshal.UnsafeAddrOfPinnedArrayElement(smallIcons, 0);
                PInvoke.ExtractIconEx(mainModulePath, 0, largeIconsArrayP, smallIconsArrayP, 1);
                AppIconLarge = largeIcons[0];
                AppIconSmall = smallIcons[0];
            }
        }

        private static bool IsRunMainApp()
        {
            switch (m_appMode)
            {
                case AppMode.ElevateUpdater:
                    RunElevateUpdate();
                    return false;
                case AppMode.InvokerTakeOwnership:
                    TakeOwnership.StartTakingOwnership(m_arguments.TakeOwnership.AppPath);
                    return false;
                case AppMode.InvokerMigrate:
                    if (m_arguments.Migrate.IsBhi3L)
                    {
                        new Migrate().DoMigrationBHI3L(
                                                       m_arguments.Migrate.GameVer,
                                                       m_arguments.Migrate.RegLoc,
                                                       m_arguments.Migrate.InputPath,
                                                       m_arguments.Migrate.OutputPath);
                    }
                    else
                    {
                        new Migrate().DoMigration(m_arguments.Migrate.InputPath,
                                                  m_arguments.Migrate.OutputPath);
                    }

                    return false;
                case AppMode.InvokerMoveSteam:
                    new Migrate().DoMoveSteam(
                                              m_arguments.Migrate.InputPath,
                                              m_arguments.Migrate.OutputPath,
                                              m_arguments.Migrate.GameVer,
                                              m_arguments.Migrate.KeyName);
                    return false;
                case AppMode.GenerateVelopackMetadata:
                    VelopackLocatorExtension.GenerateVelopackMetadata(AppAumid);
                    return false;
            }

            return true;
        }

        // In order to prevent unexpected over-optimization from the JIT, NoInlining is applied.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void InitCriticalModules()
        {
            /* ---------------------------------------------------------------------------------------------
             * Module: WindowsAppSDK + WinRT
             */

            // Force WinRT's COM Wrappers to be initialized early.
            // The method which this calls placed must not be inlined.
            // So the Main() above has MethodImplOptions.NoInlining applied.
            // 
            // This is a workaround to fix COM 0x80040154 error code under Windows 10 1809 build.
            ComWrappersSupport.InitializeComWrappers(new DefaultComWrappers());

            /* ---------------------------------------------------------------------------------------------
             * Module: Internal Misc. and Callbacks
             */

            // Get how many the same processes are running
            InstanceCount = ProcessChecker.EnumerateInstances(ILoggerHelper.GetILogger());

            // Add callbacks to apply shared settings
            ApplyExternalConfigCallbackList.Add(HttpClientBuilder.ApplyDnsConfigOnAppConfigLoad);

            // Initiate InnoSetupHelper's log event
            InnoSetupLogUpdate.LoggerEvent += InnoSetupLogUpdate_LoggerEvent;
            HttpLogInvoker.DownloadLog     += HttpClientLogWatcher!;

            // Set Priority Boost Enabled by default
            Process.GetCurrentProcess().PriorityBoostEnabled = true;

            // Set ILogger for CDNCacheUtil
            CDNCacheUtil.Logger = ILoggerHelper.GetILogger("CDNCacheUtil");

            /* ---------------------------------------------------------------------------------------------
             * Module: Internal Working Directory Check
             */

            if (Directory.GetCurrentDirectory() != AppExecutableDir)
            {
                Logger.WriteLine($"Force changing the working directory from {Directory.GetCurrentDirectory()} to {AppExecutableDir}!",
                             LogType.Warning, true);
                Directory.SetCurrentDirectory(AppExecutableDir);
            }

            /* ---------------------------------------------------------------------------------------------
             * Module: Libzstd
             */

#if !NET11_0_OR_GREATER
            // Basically, the Libzstd's DLL will be checked if they exist on Non-AOT build.
            // But due to AOT build uses Static Library in favor of Shared ones (that comes
            // with .dll files), the check will be ignored.
            ZstdNet.DllUtils.IsIgnoreMissingLibrary = true;
#endif

            /* ---------------------------------------------------------------------------------------------
             * Module: MagicScaler External Codecs for Image Decoding
             */
            InitMagicScalerExternalCodecs();

            /* ---------------------------------------------------------------------------------------------
             * Module: Velopack
             */

            // Start Updater Hook
            VelopackLocatorExtension.StartUpdaterHook(AppAumid);

            /* ---------------------------------------------------------------------------------------------
             * Module: Other SDKs which can be loaded asynchronously
             */

            new Thread(InitOtherSdkAsync)
            {
                IsBackground = true
            }.Start();
        }

        private static async void InitOtherSdkAsync()
        {
            try
            {
                /* ---------------------------------------------------------------------------------------------
                 * Module: Sentry SDK
                 */

                // Set App information to Sentry SDK
                SentryHelper.IsPreview          = IsPreview;
                SentryHelper.AppBuildCommit     = ThisAssembly.Git.Sha;
                SentryHelper.AppBuildBranch     = ThisAssembly.Git.Branch;
                SentryHelper.AppBuildRepo       = ThisAssembly.Git.RepositoryUrl;
                SentryHelper.AppCdnOptionGetter = () => FallbackCDNUtil.GetPreferredCDN().URLPrefix;

                // Initialize Sentry SDK if enabled
                if (SentryHelper.IsEnabled)
                {
                    InitSentrySdk();
                }

                /* ---------------------------------------------------------------------------------------------
                 * Module: Database Handler for Synchronization
                 */
                await InitDatabaseHandler();

                /* ---------------------------------------------------------------------------------------------
                 * Module: Waifu2X (Start device test in the background and cache it)
                 */
                ImageLoaderHelper.EnsureWaifu2X();
            }
            catch (Exception ex)
            {
                Logger.WriteLine($"[InitSDKAsync] Failed to load some SDKs.\r\n{ex}", LogType.Sentry, true);
            }
        }

        private static void InitMagicScalerExternalCodecs()
        {
            try
            {
                CodecManager.Configure(RegisterExternalCodec);
            }
            catch (Exception ex)
            {
                Logger.WriteLine($"An error has occurred while trying to initialize MagicScaler External codecs {ex}",
                             LogType.Error,
                             true);
            }

            return;

            static void RegisterExternalCodec(CodecCollection codecs)
            {
                // Remove built-in WIC decoder from the list before adding another ones.
                SearchValues<string> searchValues = SearchValues.Create([
                    "Microsoft HEIF",
                    "Microsoft Webp",
                    "Microsoft JPEG-XL",
                    "Microsoft JXL"
                ], StringComparison.OrdinalIgnoreCase);

                List<IImageCodecInfo> toDeleteList = [.. codecs.Where(x => x.Name.ContainsAny(searchValues))];
                foreach (IImageCodecInfo toDelete in toDeleteList)
                {
                    codecs.Remove(toDelete);
                }

                codecs.UseLibwebp();
                codecs.UseLibheifCL();
                codecs.UseLibjxl();
            }
        }

        private static void InitSentrySdk()
        {
            try
            {
                // Sentry SDK Entry
                Logger.WriteLine("[SentrySDKInit] Loading Sentry SDK asynchronously...", LogType.Sentry, true);
                SentryHelper.InitializeSentrySdk();
                Logger.WriteLine("[SentrySDKInit] Setting up global exception handler redirection", LogType.Sentry, true);
                SentryHelper.InitializeExceptionRedirect();
            }
            catch (Exception ex)
            {
                Logger.WriteLine($"[SentrySDKInit] Failed to load Sentry SDK.\r\n{ex}", LogType.Sentry, true);
            }
        }

        private static async Task InitDatabaseHandler()
        {
            try
            {
                await DbHandler.Init();
            }
            catch (Exception e)
            {
                Logger.WriteLine($"There was an error while initializing the database handler!\r\n{e}",
                             LogType.Error, true);
                await SentryHelper.ExceptionHandlerAsync(e);
            }
        }

        private static void InnoSetupLogUpdate_LoggerEvent(object? sender, InnoSetupLogStruct e)
        {
            Logger.WriteLine(
                         e.Message,
                         e.LogType switch
                         {
                             InnoSetupLogType.Warning => LogType.Warning,
                             InnoSetupLogType.Error => LogType.Error,
                             _ => LogType.Default
                         },
                         e.IsWriteToLog);
        }

        public static void SpawnFatalErrorConsole(Exception ex)
        {
            CurrentAppInstance?.Exit();

            Logger.UseConsoleLog(false, AppGameLogsFolder);
            LoggerConsole.AllocateConsole();
            Console.Error.WriteLine($"FATAL ERROR ON APP MAIN() LEVEL AND THE MAIN THREAD HAS BEEN TERMINATED!!!\r\n{ex}");
            Console.Error.WriteLine("\r\nIf you are sure that this is not intended, " +
                                    "please report it to: https://github.com/CollapseLauncher/Collapse/issues");

            ShowAdditionalInfoIfComExceptionNotInstalled(ex);

            Console.Error.WriteLine();
            Console.Error.WriteLine("Activity: Checking for possible fallback/recovery update...");
            Console.Error.WriteLine("Press any key to exit or Press 'R' to restart the main thread app...");

            using CancellationTokenSource tokenSource = new();
            _ = RunCheckForPossibleRecoveryOrFallbackUpdate(tokenSource.Token);

            if (ConsoleKey.R == Console.ReadKey().Key)
            {
                ForceRestart();
            }

            tokenSource.Cancel();
        }

        private static async Task RunCheckForPossibleRecoveryOrFallbackUpdate(CancellationToken token)
        {
            Console.CursorTop--;
            Console.CursorTop--;
            int posV = Console.CursorTop;

            Updater updater = new(IsPreview ? "preview" : "stable");
            if (await TryRunUpdateCheck() is not { } updateInfo ||
                !IsCurrentUpToDate(updateInfo.TargetFullRelease.Version.ToString()))
            {
                PrintAndFlush(Console.Out, "Activity: Fallback/Recovery update is currently not available.");
                return;
            }

            updater.UpdaterProgressChanged += UpdaterUpdaterProgressChanged;
            PrintAndFlush(Console.Out, "Activity: Fallback/Recovery detected! Recovering...");

            await updater.StartUpdate(updateInfo, token);
            PrintAndFlush(Console.Out, "Activity: Fallback/Recovery finished!\r\n");

            int seconds = 5;
            posV = Console.CursorTop;
            while (seconds > 0)
            {
                PrintAndFlush(Console.Out, $"Launcher will be restarted in {seconds}...");
                await Task.Delay(1000, token);
                seconds--;
            }

            await updater.FinishUpdate();

            return;

            static bool IsCurrentUpToDate(string versionString)
            {
                string filePath = AppExecutablePath;
                if (!File.Exists(filePath))
                {
                    return true;
                }

                // Try to get the version info and if the version info is null, return false
                FileVersionInfo toCheckVersionInfo = FileVersionInfo.GetVersionInfo(filePath);

                if (!Version.TryParse(versionString, out Version? latestVersion))
                {
                    return true;
                }

                // Otherwise, try compare the version info.
                if (!Version.TryParse(toCheckVersionInfo.FileVersion, out Version? currentVersion))
                {
                    return true;
                }

                // Try compare. If currentVersion is more or equal to latestVersion, return true. 
                // Otherwise, return false.
                return latestVersion > currentVersion;
            }

            async Task<UpdateInfo?> TryRunUpdateCheck()
            {
                try
                {
                    return await updater.StartCheck();
                }
                catch
                {
                    return null;
                }
            }

            void PrintAndFlush(TextWriter writer, string message)
            {
                // ReSharper disable once AccessToModifiedClosure
                Console.CursorTop = posV;
                int buffSize = Console.BufferWidth - 1;

                if (buffSize <= 0)
                {
                    return;
                }

                writer.Write("\r" + new string(' ', buffSize));
                writer.Write("\r" + message);
            }

            void UpdaterUpdaterProgressChanged(object? sender, Updater.UpdaterProgress? e)
            {
                PrintAndFlush(Console.Out, $"Activity: Fallback/Recovery detected! Recovering ({e?.ProgressPercentage}%)...");
            }
        }

        private static void ShowAdditionalInfoIfComExceptionNotInstalled(Exception? ex)
        {
            if (ex is not COMException ||
                ex.HResult != unchecked((int)0x80040154))
            {
                return;
            }

            bool isLtsc = IsWindowsLtsc();
            bool isRedstone5Update = Environment.OSVersion.Version.Build == 17763;

            if (isRedstone5Update)
            {
                string windowsName = isLtsc
                    ? "Windows 10 Enterprise LTSC Redstone 5 Update (Build 1809)"
                    : "Windows 10 Redstone 5 Update (Build 1809)";

                string recommendedWindowsName = isLtsc
                    ? "Windows 10 Enterprise LTSC November 2021 update (Build 21H2)"
                    : "Windows 10 May 2019 Update (Build 19H1)";

                Console.Error.WriteLine();
                Console.Error.WriteLine("\e[42;1mAdditional Note:\e[0m");
                Console.Error.Write($"We have detected that you're trying to run this launcher under {windowsName}. ");
                Console.Error.WriteLine("This error is expected to happen due to lack of Windows Runtime support for WinUI 3 apps compiled using NativeAOT.\r\n");
                Console.Error.WriteLine($"We are recommending you to update your Windows to at least {recommendedWindowsName} or newer in order to use this launcher.\r\n");
                Console.Error.WriteLine("We apologize for this inconvenience. We will try our best to get our launcher run across any Windows 10 (1809 LTSC/GAC or above) editions or newer in the future.\r\n");

                Console.Error.WriteLine($"Error: {ex}");
            }

            return;

            static bool IsWindowsLtsc()
            {
                RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"Software\Microsoft\Windows NT\CurrentVersion");
                if (key == null)
                {
                    return false;
                }

                if (key.GetValue("EditionID", null) is string editionId &&
                    editionId.StartsWith("Enterprise", StringComparison.OrdinalIgnoreCase) &&
                    editionId.EndsWith("S", StringComparison.OrdinalIgnoreCase)) 
                {
                    return true;
                }

                if (key.GetValue("ProductName", null) is string productName &&
                    productName.Contains("LTSC", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                return false;
            }
        }

        private static void HttpClientLogWatcher(object sender, DownloadLogEvent e)
        {
            LogType severity = e.Severity switch
                               {
                                   DownloadLogSeverity.Warning => LogType.Warning,
                                   DownloadLogSeverity.Error => LogType.Error,
                                   _ => LogType.Default
                               };

            Logger.WriteLine(e.Message, severity, true);
        }

        private static void CheckRuntimeFeatures()
        {
            try
            {
                // RuntimeFeature docs https://learn.microsoft.com/en-us/dotnet/api/system.runtime.compilerservices.runtimefeature?view=net-9.0
                Logger.WriteLine($"Available Runtime Features:\r\n\t" +
                             $"PortablePdb: {RuntimeFeature.IsSupported(RuntimeFeature.PortablePdb)}\r\n\t" +
                             $"IsDynamicCodeCompiled:   {RuntimeFeature.IsDynamicCodeCompiled}\r\n\t" +
                             $"IsDynamicCodeSupported:  {RuntimeFeature.IsDynamicCodeSupported}\r\n\t" +
                             $"UnmanagedSignatureCallingConventions:    {RuntimeFeature.IsSupported(RuntimeFeature.UnmanagedSignatureCallingConvention)}",
                             LogType.Debug, true);
            }
            catch (Exception ex)
            {
                SentryHelper.ExceptionHandler(ex, SentryHelper.ExceptionType.UnhandledOther);
                Logger.WriteLine($"[CheckRuntimeFeatures] Failed when enumerating available runtime features!\r\n{ex}",
                             LogType.Error, true);
            }
        }

        private static void InitLocale()
        {
            Locale.Current.InitLocale();
            if (IsFirstInstall)
            {
                string localeFirstInstallName = CultureInfo.CurrentUICulture.Name;
                SetAppConfigValue("AppLanguage", localeFirstInstallName);
            }

            string? localeId = GetAppConfigValue("AppLanguage").ToString();

            if (!Locale.Current.TryLoadLocaleFrom(localeId))
            {
                Locale.Current.TryLoadLocaleFrom(Locale.FallbackLocaleCode);
            }

#if DEBUG
            Locale.Current.EnableLocaleHotReload();
#endif

            string? themeValue = GetAppConfigValue("ThemeMode").ToString();
            if (Enum.TryParse(themeValue, true, out CurrentAppTheme))
            {
                return;
            }

            CurrentAppTheme = AppThemeMode.Dark;
            Logger.WriteLine($"ThemeMode: {themeValue} is invalid! Falling back to Dark-mode (Valid values are: {string.Join(',', Enum.GetNames(typeof(AppThemeMode)))})",
                         LogType.Warning, true);
        }

        private static void RunElevateUpdate()
        {
            Process? elevatedProc = Process.Start(new ProcessStartInfo
            {
                FileName = UpdaterWindow.SourcePath,
                WorkingDirectory = UpdaterWindow.WorkingDir,
                Arguments = $"update --input \"{m_arguments.Updater.AppPath}\" --channel {m_arguments.Updater.UpdateChannel}",
                UseShellExecute = true,
                Verb = "runas"
            });
            elevatedProc?.Start();
        }

        public static string GetVersionString()
        {
            Version version = Environment.OSVersion.Version;
            m_isWindows11 = version.Build >= 22000;
            return m_isWindows11 ? $"Windows 11 (build: {version.Build}.{version.Revision})" : $"Windows {version.Major} (build: {version.Build}.{version.Revision})";
        }

        public static string MD5Hash(string path)
        {
            if (!File.Exists(path))
            {
                return "";
            }

            using FileStream stream = File.OpenRead(path);
            byte[] hash = CryptoHashUtility<MD5>.Shared.GetHashFromStream(stream);
            return Convert.ToHexStringLower(hash);
        }

        private const string RestartedFromPidArgKey = "restartedFromPid";

        public static void ForceRestart()
        {
            // Release the single-instance semaphore first so the restarted process does not
            // mistake this shutting-down instance for an active instance to activate.
            SingleInstanceElevation.ReleaseInstanceSemaphore();

            // Workaround to artificially start new process and wait for the current one to be killed.
            using Process? cmdProc = Process.Start(new ProcessStartInfo
            {
                FileName         = AppExecutablePath,
                WorkingDirectory = Environment.CurrentDirectory,
                Arguments        = $"{RestartedFromPidArgKey}:{Environment.ProcessId} {string.Join(' ', AppCurrentArgument)}",
                UseShellExecute  = true
            });

            Application.Current.Exit();
        }

        private static string[] KillParentPidIfRestartRequested(params string[] args)
        {
            if (args.Length == 0)
            {
                return args;
            }

            string firstArg = args[0];
            if (!firstArg.StartsWith(RestartedFromPidArgKey, StringComparison.OrdinalIgnoreCase))
            {
                return args;
            }

            string[]           otherArgs        = args.Length > 1 ? args[1..] : [];
            ReadOnlySpan<char> restartParentPid = firstArg.GetSplit(1, ":,#$;");

            // Check for PID. If existed, then kill.
            if (!int.TryParse(restartParentPid, out int parentPid) ||
                !ProcessChecker.IsProcessExist(parentPid))
            {
                return otherArgs;
            }

            Logger.WriteLine($"Waiting to kill parent process: {parentPid}", LogType.Debug, true);
            using Process parentProcess = Process.GetProcessById(parentPid);
            parentProcess.Kill();
            parentProcess.WaitForExit();

            return otherArgs;
        }
    }
}