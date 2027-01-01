using CollapseLauncher.Extension;
using CollapseLauncher.GameManagement.ImageBackground;
using H.NotifyIcon.Core;
using Hi3Helper.Log;
using Hi3Helper.SentryHelper;
using Hi3Helper.Shared.Region;
using Hi3Helper.Win32.FileDialogCOM;
using Hi3Helper.Win32.ManagedTools;
using Hi3Helper.Win32.Native.Enums;
using Hi3Helper.Win32.Native.LibraryImport;
using Hi3Helper.Win32.Native.Structs;
using Hi3Helper.Win32.Screen;
using Hi3Helper.Win32.TaskbarListCOM;
using Hi3Helper.Win32.WinRT.ToastCOM;
using Hi3Helper.Win32.WinRT.ToastCOM.Notification;
using Microsoft.Extensions.Logging;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Display;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;
using Rect = Windows.Foundation.Rect;
using Size = System.Drawing.Size;
using WindowId = Microsoft.UI.WindowId;
// ReSharper disable InconsistentNaming
// ReSharper disable IdentifierTypo
// ReSharper disable CommentTypo
// ReSharper disable GrammarMistakeInComment
// ReSharper disable UnusedMember.Global
// ReSharper disable MemberCanBePrivate.Global
#pragma warning disable IDE0130

#nullable enable
namespace CollapseLauncher.Helper
{
    internal enum WindowBackdropKind
    {
        Acrylic,
        Mica,
        MicaAlt,
        None
    }

    internal delegate nint WndProcDelegate(nint hwnd, uint msg, nuint wParam, nint lParam);
    internal static class WindowUtility
    {
        private static event EventHandler<RectInt32[]>? DragAreaChangeEvent;
        internal static event Action<string[], PointInt32>? FileDropEvent;

        private static nint _oldMainWndProcPtr;
        private static nint _oldDesktopSiteBridgeWndProcPtr;


        private static readonly TaskbarList Taskbar = new();

        internal static Window? CurrentWindow { get; private set; }

        internal static nint CurrentWindowPtr => WindowNative.GetWindowHandle(CurrentWindow);

        internal static WindowId? CurrentWindowId => Win32Interop.GetWindowIdFromWindow(CurrentWindowPtr);

        internal static AppWindow? CurrentAppWindow => CurrentWindowId.HasValue ? AppWindow.GetFromWindowId(CurrentWindowId.Value) : null;

        internal static InputNonClientPointerSource? CurrentInputNonClientPointerSource => CurrentWindowId.HasValue ? InputNonClientPointerSource.GetForWindowId(CurrentWindowId.Value) : null;

        internal static OverlappedPresenter? CurrentOverlappedPresenter => CurrentAppWindow?.Presenter as OverlappedPresenter;

        internal static DisplayArea? CurrentWindowDisplayArea => !CurrentWindowId.HasValue ? null : DisplayArea.GetFromWindowId(CurrentWindowId.Value, DisplayAreaFallback.Primary);

        internal static DisplayInformation? CurrentWindowDisplayInformation
        {
            get
            {
                try
                {
                    DispatcherQueue dispatcherQueue = DispatcherQueue.GetForCurrentThread();
                    if (dispatcherQueue.HasThreadAccessSafe())
                    {
                        return CurrentWindowId.HasValue
                            ? DisplayInformation.CreateForWindowId(CurrentWindowId.Value)
                            : null;
                    }

                    DisplayInformation? displayInfoInit = null;
                    dispatcherQueue.TryEnqueue(() =>
                                               {
                                                   displayInfoInit = CurrentWindowId.HasValue
                                                       ? DisplayInformation.CreateForWindowId(CurrentWindowId.Value)
                                                       : null;
                                               });
                    return displayInfoInit;
                }
                catch (Exception ex)
                {
                    SentryHelper.ExceptionHandler(ex, SentryHelper.ExceptionType.UnhandledOther);
                    Logger.WriteLine($"An error has occured while getting display information\r\n{ex}", LogType.Error, true);
                }
                return null;
            }
        }

        internal static DisplayAdvancedColorInfo? CurrentWindowDisplayColorInfo
        {
            get
            {
                DisplayInformation? displayInfo = CurrentWindowDisplayInformation;
                return displayInfo == null ? null : displayInfo.GetAdvancedColorInfo();
            }
        }

        internal static bool CurrentWindowIsMaximizable
        {
            get => CurrentOverlappedPresenter != null && CurrentOverlappedPresenter.IsMaximizable;
            set
            {
                if (CurrentOverlappedPresenter == null)
                {
                    return;
                }

                CurrentOverlappedPresenter.IsMaximizable = value;

                if (!value)
                {
                    RestoreMaximizedWindow(CurrentWindowPtr);
                }
            }
        }

        internal static bool CurrentWindowIsResizable
        {
            get => CurrentOverlappedPresenter != null && CurrentOverlappedPresenter.IsResizable;
            set
            {
                if (CurrentOverlappedPresenter == null)
                {
                    return;
                }

                CurrentOverlappedPresenter.IsResizable = value;
            }
        }

        internal static bool CurrentWindowIsVisible
        {
            get
            {
                PInvoke.GetWindowLong(CurrentWindowPtr, GWL_INDEX.GWL_STYLE, out WS_STYLE style);
                bool isHide = style.HasFlag(WS_STYLE.WS_MINIMIZE) || !style.HasFlag(WS_STYLE.WS_VISIBLE);
                return !isHide;
            }
        }

        internal static nint CurrentWindowMonitorPtr
        {
            get
            {
                DisplayArea? displayArea = CurrentWindowDisplayArea;
                if (displayArea == null)
                {
                    return nint.Zero;
                }

                nint monitorPtr = Win32Interop.GetMonitorFromDisplayId(displayArea.DisplayId);
                return monitorPtr;
            }
        }

        internal static uint CurrentWindowMonitorDpi
        {
            get
            {
                const uint defaultDpiValue = 96;
                nint monitorPtr = CurrentWindowMonitorPtr;
                if (monitorPtr == nint.Zero)
                {
                    return defaultDpiValue;
                }

                if (PInvoke.GetDpiForMonitor(monitorPtr, Monitor_DPI_Type.MDT_Default, out uint dpi,
                                                out uint _) == 0)
                {
                    return dpi;
                }

                Logger.WriteLine($"[WindowUtility::CurrentWindowMonitorDpi] Could not get DPI for the current monitor at 0x{monitorPtr:x8}");
                return defaultDpiValue;

            }
        }
        
        // Do not manually change this value.
        // This will be updated by the WindowEventHook handler.
        internal static double CurrentWindowMonitorRefreshRate
        {
            get;
            set;
        }

        internal static double CurrentWindowMonitorScaleFactor
            // Deliberate loss of precision
            // ReSharper disable once PossibleLossOfFraction
            => (CurrentWindowMonitorDpi * 100 + (96 >> 1)) / 96 / 100.0;

        internal static Rect CurrentWindowPosition
        {
            get => CurrentWindow?.Bounds ?? default;
            set
            {
                if (CurrentWindowPtr == nint.Zero || CurrentAppWindow == null)
                {
                    return;
                }

                if (InnerLauncherConfig.m_isWindows11)
                {
                    // We have no title bar
                    int titleBarHeight = PInvoke.GetSystemMetrics(SystemMetric.SM_CYSIZEFRAME) +
                                         PInvoke.GetSystemMetrics(SystemMetric.SM_CYCAPTION) +
                                         PInvoke.GetSystemMetrics(SystemMetric.SM_CXPADDEDBORDER);
                    value.Height -= titleBarHeight;

                    CurrentAppWindow.ResizeClient(new SizeInt32
                    {
                        Width = (int)value.Width,
                        Height = (int)value.Height
                    });
                    CurrentAppWindow.Move(new PointInt32
                    {
                        X = (int)value.X,
                        Y = (int)value.Y
                    });
                }
                else
                {
                    CurrentAppWindow.MoveAndResize(new RectInt32
                    {
                        Width = (int)value.Width,
                        Height = (int)value.Height,
                        X = (int)value.X,
                        Y = (int)value.Y
                    });
                }
            }
        }

        internal static string? CurrentWindowTitle
        {
            get => CurrentAppWindow?.Title;
            set
            {
                if (CurrentAppWindow == null)
                {
                    return;
                }

                CurrentAppWindow.Title = value;
            }
        }

        internal static bool CurrentWindowTitlebarExtendContent
        {
            get => CurrentWindow?.ExtendsContentIntoTitleBar ?? false;
            set
            {
                if (CurrentWindow == null)
                {
                    return;
                }

                CurrentWindow.ExtendsContentIntoTitleBar = value;
            }
        }

        internal static TitleBarHeightOption CurrentWindowTitlebarHeightOption
        {
            get => CurrentAppWindow?.TitleBar.PreferredHeightOption ?? TitleBarHeightOption.Standard;
            set
            {
                if (CurrentAppWindow == null)
                {
                    return;
                }

                CurrentAppWindow.TitleBar.PreferredHeightOption = value;
            }
        }

        internal static IconShowOptions CurrentWindowTitlebarIconShowOption
        {
            get => CurrentAppWindow?.TitleBar.IconShowOptions ?? IconShowOptions.ShowIconAndSystemMenu;
            set
            {
                if (CurrentAppWindow == null)
                {
                    return;
                }

                CurrentAppWindow.TitleBar.IconShowOptions = value;
            }
        }

        internal static Guid? CurrentAumidInGuid
        {
            get => field ??= Extensions.GetGuidFromString(CurrentAumid ?? "");
            private set;
        }

        internal static string? CurrentAumid
        {
            get
            {
                if (field == null)
                {
                    PInvoke.GetProcessAumid(out field);
                }

                return field;
            }
            set
            {
                if (value == null)
                {
                    return;
                }

                field = value;
                PInvoke.SetProcessAumid(value);
                CurrentAumidInGuid = Extensions.GetGuidFromString(value);
            }
        }

        internal static NotificationService? CurrentToastNotificationService
        {
            [method: MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
            get
            {
                // If toast notification service field is null, then initialize
                if (field != null)
                {
                    return field;
                }

                try
                {
                    // Get Icon location paths
                    (string iconLocationStartMenu, _)
                        = TaskSchedulerHelper.GetIconLocationPaths(out string? appAumidFromShortcut,
                                                                   out _,
                                                                   out string? executablePath,
                                                                   out _);

                    // Register notification service
                    ILogger logger = ILoggerHelper.GetILogger("ToastCOM");
                    field = new NotificationService(logger);

                    // Borrow existing guid from TrayIcon shell
                    Guid existingAumidGuidFromShell = TrayIcon.Current.CollapseTaskbar.Id;

                    // Use custom defined path for the Toast icon
                    string iconPath = Path.Combine(LauncherConfig.AppAssetsFolder, "CollapseLauncherLogoSmall.png");

                    // Initialize Toast Notification service
                    CurrentAumidInGuid = field.Initialize(appAumidFromShortcut ?? MainEntryPoint.AppAumid,
                                                          executablePath ?? "",
                                                          iconLocationStartMenu,
                                                          applicationId: existingAumidGuidFromShell,
                                                          toastIconPngPath: iconPath
                                                         );

                    // Subscribe ToastCallback
                    field.ToastCallback += Service_ToastNotificationCallback;
                }
                catch (Exception ex)
                {
                    Logger.WriteLine($"Notification service initialization has failed, ignoring!\r\n{ex}", LogType.Error, true);
                    return null;
                }

                return field;
            }
        }

        internal static void RegisterWindow(this Window window)
        {
            // Uninstall existing drag area change
            UninstallDragAreaChangeMonitor();

            CurrentWindow = window;
            if (!CurrentWindowId.HasValue)
            {
                throw new NullReferenceException($"Window ID cannot be retrieved from pointer: 0x{CurrentWindowPtr:x8}");
            }

            // Install WndProc callback
            _oldMainWndProcPtr = InstallWndProcCallback(CurrentWindowPtr, MainWndProc);

            // Install WinEventHook callback
            InstallWinEventHookCallback(MainWinEventHook);
            CurrentWindowMonitorRefreshRate = ScreenProp.GetCurrentDisplayRefreshRate(CurrentWindowPtr, out _);

            // Install Drag Area Change monitor
            InstallDragAreaChangeMonitor();

            // Apply fix for mouse event
            ApplyWindowTitlebarContextFix();

            // Apply fix for Window border on Windows 10
            ApplyWindowBorderFix();

            // Initialize FileDialogHandler
            FileDialogNative.InitHandlerPointer(CurrentWindowPtr);
        }

        private static void RestoreMaximizedWindow(nint hwnd)
        {
            // IsMaximizable only hides the affordances; it does not undo an applied maximize.
            CurrentOverlappedPresenter?.Restore();

            PInvoke.GetWindowLong(hwnd, GWL_INDEX.GWL_STYLE, out WS_STYLE style);
            if ((style & WS_STYLE.WS_MAXIMIZE) != 0)
            {
                PInvoke.ShowWindowAsync(hwnd, HandleEnum.SW_SHOWNORMAL);
            }
        }

        internal static void SetFileDropEnabled(bool isEnabled)
        {
            const uint WM_COPYDATA       = 0x004A;
            const uint WM_COPYGLOBALDATA = 0x0049;
            const uint WM_DROPFILES      = 0x0233;
            const uint MSGFLT_RESET      = 0;
            const uint MSGFLT_ALLOW      = 1;

            nint windowHandle = CurrentWindowPtr;
            if (windowHandle == nint.Zero)
            {
                return;
            }

            uint messageFilterAction = isEnabled ? MSGFLT_ALLOW : MSGFLT_RESET;
            PInvoke.ChangeWindowMessageFilterEx(windowHandle, WM_DROPFILES,      messageFilterAction, nint.Zero);
            PInvoke.ChangeWindowMessageFilterEx(windowHandle, WM_COPYDATA,       messageFilterAction, nint.Zero);
            PInvoke.ChangeWindowMessageFilterEx(windowHandle, WM_COPYGLOBALDATA, messageFilterAction, nint.Zero);
            PInvoke.DragAcceptFiles(windowHandle, isEnabled);
        }

        internal static bool TryGetExternalDragPosition(out PointInt32 dragPosition)
        {
            const int VK_LBUTTON = 0x01;
            const int VK_RBUTTON = 0x02;
            const int KeyPressed = 0x8000;

            dragPosition = default;
            nint windowHandle = CurrentWindowPtr;
            if (windowHandle == nint.Zero)
            {
                return false;
            }

            bool isMouseButtonPressed = (PInvoke.GetAsyncKeyState(VK_LBUTTON) & KeyPressed) != 0 ||
                                        (PInvoke.GetAsyncKeyState(VK_RBUTTON) & KeyPressed) != 0;
            if (!isMouseButtonPressed || !PInvoke.GetCursorPos(out POINTL cursorPosition))
            {
                return false;
            }

            PInvoke.ScreenToClient(windowHandle, ref cursorPosition);
            dragPosition = new PointInt32(cursorPosition.x, cursorPosition.y);
            return true;
        }

        #region Drag Area Handler

        private static void InstallDragAreaChangeMonitor()
        {
            DragAreaChangeEvent += WindowDragAreaChangeEventHandler;
        }

        private static void UninstallDragAreaChangeMonitor()
        {
            DragAreaChangeEvent -= WindowDragAreaChangeEventHandler;
        }

        private static void WindowDragAreaChangeEventHandler(object? sender, RectInt32[] dragArea)
        {
            if (sender is AppWindow appWindow)
            {
                appWindow.TitleBar.SetDragRectangles(dragArea);
            }
        }

        #endregion

        #region WinEventHook Handler

        private static void InstallWinEventHookCallback(WinEventDelegate winEventDelegate)
        {
            const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B;
            const uint WINEVENT_OUTOFCONTEXT = 0x0000;

            PInvoke.SetWinEventHook(EVENT_SYSTEM_MOVESIZEEND,
                                    EVENT_SYSTEM_MOVESIZEEND,
                                    nint.Zero,
                                    winEventDelegate,
                                    (uint)Environment.ProcessId,
                                    0,
                                    WINEVENT_OUTOFCONTEXT);
        }

        private static void MainWinEventHook(nint hook,
                                             uint evt,
                                             nint hwnd,
                                             int idObject,
                                             int idChild,
                                             uint thread,
                                             uint time)
        {
            if (hwnd == CurrentWindowPtr)
            {
                CurrentWindowMonitorRefreshRate = ScreenProp.GetCurrentDisplayRefreshRate(hwnd, out string? monitorPath);
#if DEBUG
                Logger.WriteLine($"[WindowUtility::MainWinEventHook] Current Window Refresh Rate is: {CurrentWindowMonitorRefreshRate}hz at Monitor: {monitorPath}",
                                    LogType.Debug,
                                    true);
#endif
            }
        }

        #endregion

        #region WndProc Handler

        private static nint InstallWndProcCallback(nint hwnd, WndProcDelegate wndProc)
        {
            // Install WndProc hook
            const int GWLP_WNDPROC = -4;
            nint    pWndProc     = Marshal.GetFunctionPointerForDelegate(wndProc);
            return PInvoke.SetWindowLongPtr(hwnd, GWLP_WNDPROC, pWndProc);
        }

        private static nint MainWndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
        {
            const uint WM_SYSCOMMAND      = 0x0112;
            const uint WM_SHOWWINDOW      = 0x0018;
            const uint WM_NCHITTEST       = 0x0084;
            const uint WM_NCCALCSIZE      = 0x0083;
            const uint WM_SETTINGCHANGE   = 0x001A;
            const uint WM_ACTIVATE        = 0x0006;
            const uint WM_QUERYENDSESSION = 0x0011;
            const uint WM_ENDSESSION      = 0x0016;
            const uint WM_DROPFILES       = 0x0233;
            const uint WM_SIZE            = 0x0005;

            switch (msg)
            {
                case WM_SIZE:
                    {
                        const uint SIZE_RESTORED  = 0;
                        const uint SIZE_MINIMIZED = 1;
                        const uint SIZE_MAXIMIZED = 2;

                        if (wParam == SIZE_MINIMIZED)
                        {
                            // SC_MINIMIZE / WM_SHOWWINDOW already handle collapsing; only run once.
                            if (CurrentWindow?.Content is { Visibility: not Visibility.Collapsed })
                            {
                                ImageBackgroundManager.Shared.SetWindowMinimizeEvent();
                                InnerLauncherConfig.m_homePage?.StopCarouselSlideshow();
                                ToggleDeferVisibility(Visibility.Collapsed, FlushSharedCanvasDevice);
                            }
                        }
                        else if (wParam == SIZE_RESTORED || wParam == SIZE_MAXIMIZED)
                        {
                            // Restoring via ShowWindow(SW_RESTORE), taskbar click or Alt+Tab does not send
                            // SC_RESTORE, so restore collapsed content when the window comes back.
                            if (CurrentWindow?.Content is { Visibility: not Visibility.Visible })
                            {
                                ImageBackgroundManager.Shared.SetWindowRestoreEvent();
                                InnerLauncherConfig.m_homePage?.StartCarouselSlideshow();
                                ToggleDeferVisibility(Visibility.Visible);
                            }
                        }

                        break;
                    }
                case WM_ACTIVATE:
                    {
                        switch (wParam)
                        {
                            case 1 when lParam == 0:
                                ImageBackgroundManager.Shared.SetWindowFocusedEvent();
                                InnerLauncherConfig.m_homePage?.StartCarouselSlideshow();
                                break;
                            case 0 when lParam == 0:
                                ImageBackgroundManager.Shared.SetWindowUnfocusedEvent();
                                InnerLauncherConfig.m_homePage?.StopCarouselSlideshow();
                                break;
                        }

                        break;
                    }
                case WM_SYSCOMMAND:
                    {
                        const uint SC_MAXIMIZE = 0xF030;
                        const uint SC_MINIMIZE = 0xF020;
                        const uint SC_RESTORE = 0xF120;
                        const uint SC_CLOSE = 0xF060;
                        switch (wParam)
                        {
                            case SC_CLOSE:
                                {
                                    // Deal with close message from system shell.
                                    if (CurrentWindow is MainWindow mainWindow)
                                    {
                                        _ = mainWindow.CloseApp();
                                    }
                                    return 0;
                                }
                            case SC_MAXIMIZE:
                                {
                                    // TODO: Apply to force disable the "double-click to maximize" feature.
                                    //       The feature should expect to be disabled while m_presenter.IsResizable and IsMaximizable
                                    //       set to false. But the feature is still not respecting the changes in WindowsAppSDK 1.4.
                                    //
                                    //       Issues have been described here:
                                    //       https://github.com/microsoft/microsoft-ui-xaml/issues/8666
                                    //       https://github.com/microsoft/microsoft-ui-xaml/issues/8783

                                    // Ignore WM_SYSCOMMAND SC_MAXIMIZE message
                                    // Thank you, Microsoft :)
                                    return 0;
                                }
                            case SC_MINIMIZE:
                                {
                                    ImageBackgroundManager.Shared.SetWindowMinimizeEvent();
                                    InnerLauncherConfig.m_homePage?.StopCarouselSlideshow();
                                    ToggleDeferVisibility(Visibility.Collapsed, FlushSharedCanvasDevice);
                                    break;
                                }
                            case SC_RESTORE:
                                {
                                    ImageBackgroundManager.Shared.SetWindowRestoreEvent();
                                    InnerLauncherConfig.m_homePage?.StartCarouselSlideshow();
                                    ToggleDeferVisibility(Visibility.Visible);
                                    break;
                                }
                        }

                        break;
                    }
                case WM_SHOWWINDOW:
                    {
                        if (wParam == 0)
                        {
                            ImageBackgroundManager.Shared.SetWindowMinimizeEvent();
                            InnerLauncherConfig.m_homePage?.StopCarouselSlideshow();
                            ToggleDeferVisibility(Visibility.Collapsed, FlushSharedCanvasDevice);
                        }
                        else
                        {
                            ImageBackgroundManager.Shared.SetWindowRestoreEvent();
                            InnerLauncherConfig.m_homePage?.StartCarouselSlideshow();
                            ToggleDeferVisibility(Visibility.Visible);
                        }
                        break;
                    }
                case WM_NCHITTEST:
                    {
                        const int HTCLIENT = 1;
                        const int HTCAPTION = 2;
                        const int HTMINBUTTON = 8;
                        const int HTMAXBUTTON = 9;
                        const int HTRIGHT = 11;
                        const int HTTOP = 12;
                        const int HTTOPRIGHT = 14;
                        const int HTCLOSE = 20;

                        nint result = PInvoke.CallWindowProc(_oldMainWndProcPtr, hwnd, msg, wParam, lParam);
                        return result switch
                        {
                            // Hide all system buttons
                            HTMINBUTTON => HTCLIENT,
                            HTMAXBUTTON => HTCLIENT,
                            HTCLOSE => HTCLIENT,
                            // Fix "Caption Resize" issue
                            HTRIGHT => HTCAPTION,
                            HTTOP => HTCAPTION,
                            HTTOPRIGHT => HTCAPTION,
                            _ => result
                        };
                    }
                case WM_NCCALCSIZE:
                    {
                        if (!InnerLauncherConfig.m_isWindows11 && wParam != 0)
                        {
                            return 0;
                        }

                        break;
                    }
                case WM_SETTINGCHANGE:
                    {
                        string? setting = Marshal.PtrToStringAnsi(lParam);
                        if (setting == "ImmersiveColorSet")
                        {
                            PInvoke.SetPreferredAppMode(PInvoke.ShouldAppsUseDarkMode()
                                                               ? PreferredAppMode.AllowDark
                                                               : PreferredAppMode.Default);
                        }

                        break;
                    }
                case WM_QUERYENDSESSION:
                    // Return FALSE (0) to prevent shutdown if critical operation is in progress
                    if (MainWindow.IsCriticalOpInProgress)
                    {
                        return 0;
                    }
                    // Let Windows continue shutdown if no critical operation
                    break;
            
                case WM_ENDSESSION:
                    // wParam is TRUE if session is ending
                    if (wParam != nuint.Zero)
                    {
                        if (MainWindow.IsCriticalOpInProgress)
                        {
                            // Still try to block it at this stage
                            return 0;
                        }
                
                        // No critical operation, calling app close method
                        (CurrentWindow as MainWindow)?.CloseApp();
                    }
                    break;
                case WM_DROPFILES:
                    if (NativeFileDrop.TryHandleFileDrop((nint)wParam,
                                                         out string[]? files,
                                                         out POINTL dropPoint,
                                                         out Exception? ex))
                    {
                        FileDropEvent?.Invoke(files, new PointInt32(dropPoint.x, dropPoint.y));
                    }

                    if (ex != null)
                    {
                        ErrorSender.SendException(ex);
                        SentryHelper.ExceptionHandler(ex);
                    }
                    return 0;
            }

            return PInvoke.CallWindowProc(_oldMainWndProcPtr, hwnd, msg, wParam, lParam);

            static void FlushSharedCanvasDevice()
            {
                CanvasDevice sharedDevice = CanvasDevice.GetSharedDevice();
                sharedDevice.Trim();
            }

            static void ToggleDeferVisibility(Visibility visibility, Action? runActionBeforeGC = null)
            {
                if (CurrentWindow.IsObjectDisposed() ||
                    CurrentWindow is not { } currentWindow)
                {
                    return;
                }

                ref SystemBackdrop? lastBackdrop =
                    ref CollectionsMarshal.GetValueRefOrAddDefault(_windowBackdrops, currentWindow.GetHashCode(), out _);

                // Cache the non-null backdrop before clearing it so restore can actually put it back.
                if (visibility == Visibility.Collapsed)
                {
                    lastBackdrop ??= currentWindow.SystemBackdrop;
                }

                currentWindow.SystemBackdrop     = visibility == Visibility.Collapsed
                    ? null
                    : lastBackdrop ?? currentWindow.SystemBackdrop;
                currentWindow.Content.Visibility = visibility;

                CancellationTokenSource newCts = new();
                CancellationTokenSource? oldCts = Interlocked.Exchange(ref _gcJobMinimizedCts, newCts);
                oldCts?.Cancel();
                oldCts?.Dispose();

                if (visibility == Visibility.Collapsed)
                {
                    // Run GC collection task in the background for 300 seconds approx.
                    // This however shouldn't bother any functionality of the launcher as the task will be cancelled
                    // immediately as the token is renewed and cancelled.
                    StartAggressiveGCCollectTask(10, 30, runActionBeforeGC, newCts.Token);
                }
            }

            static async void StartAggressiveGCCollectTask(double delayIntervalSec, int attempt, Action? runActionBeforeGC = null, CancellationToken token = default)
            {
                try
                {
                    int attemptT = attempt;
                    while (--attempt >= 0)
                    {
                        if (token.IsCancellationRequested)
                        {
                            return;
                        }

                        await Task.Delay(TimeSpan.FromSeconds(delayIntervalSec), token);
                        runActionBeforeGC?.Invoke();

                        GC.Collect(GC.MaxGeneration,
                                   GCCollectionMode.Forced,
                                   blocking: true,
                                   compacting: true);

                        GC.WaitForPendingFinalizers();
                    }

                    Logger.WriteLine($"[StartAggressiveGCCollectTask] Background GC Collection has been finished executing in: {attemptT * delayIntervalSec} seconds",
                                        LogType.Info,
                                        true);
                }
                catch (OperationCanceledException)
                {
                    Logger.WriteLine("[StartAggressiveGCCollectTask] Background GC Collection Task was cancelled.",
                                        LogType.Warning,
                                        true);
                }
                catch (Exception ex)
                {
                    Logger.WriteLine($"[StartAggressiveGCCollectTask] {ex}", LogType.Error, true);
                }
            }
        }

        private static readonly Dictionary<int, SystemBackdrop?> _windowBackdrops = [];
        private static          CancellationTokenSource?         _gcJobMinimizedCts;

        #endregion

        #region Titlebar Methods
        private static void ApplyWindowTitlebarContextFix()
        {
            if (!CurrentWindowId.HasValue)
            {
                return;
            }

            InputNonClientPointerSource? incps = CurrentInputNonClientPointerSource;
            incps?.SetRegionRects(NonClientRegionKind.Close,    null);
            incps?.SetRegionRects(NonClientRegionKind.Minimize, null);
            EnableWindowNonClientArea();
        }

        internal static void ApplyWindowTitlebarLegacyColor()
        {
            UIElementExtensions.SetApplicationResource("WindowCaptionForeground",
                                                       InnerLauncherConfig.IsAppThemeLight
                                                           ? new Color { A = 255, B = 0, G = 0, R = 0 }
                                                           : new Color { A = 255, B = 255, G = 255, R = 255 });
            UIElementExtensions.SetApplicationResource("WindowCaptionBackground",
                                                       new SolidColorBrush(new Color { A = 0, B = 0, G = 0, R = 0 }));
            UIElementExtensions.SetApplicationResource("WindowCaptionBackgroundDisabled",
                                                       new SolidColorBrush(new Color { A = 0, B = 0, G = 0, R = 0 }));
        }

        internal static void SetWindowBackdrop(WindowBackdropKind kind)
        {
            if (CurrentWindow == null)
            {
                return;
            }

            CurrentWindow.SystemBackdrop = kind switch
            {
                WindowBackdropKind.Acrylic => new DesktopAcrylicBackdrop(),
                WindowBackdropKind.Mica => !InnerLauncherConfig.m_isWindows11
                    ? new DesktopAcrylicBackdrop()
                    : new MicaBackdrop(),
                WindowBackdropKind.MicaAlt => !InnerLauncherConfig.m_isWindows11
                    ? new DesktopAcrylicBackdrop()
                    : new MicaBackdrop { Kind = MicaKind.BaseAlt },
                _ => null
            };
        }

        internal static void SetWindowTitlebarDefaultDragArea()
        {
            if (CurrentWindow == null)
            {
                return;
            }

            double scaleFactor = CurrentWindowMonitorScaleFactor;
            RectInt32[] dragRects =
                [new(0, 0, (int)(CurrentWindow.Bounds.Width * scaleFactor), (int)(48 * scaleFactor))];

            DragAreaChangeEvent?.Invoke(CurrentAppWindow, dragRects);
        }

        internal static void SetWindowTitlebarDragArea(RectInt32[] dragAreas)
        {
            DragAreaChangeEvent?.Invoke(CurrentAppWindow, dragAreas);
        }

        internal static void SetWindowTitlebarIcon(nint smallIconPtr, nint largeIconPtr)
        {
            if (smallIconPtr == nint.Zero || largeIconPtr == nint.Zero)
            {
                return;
            }

            Windowing.SetWindowIcon(CurrentWindowPtr, smallIconPtr, largeIconPtr);
        }
        #endregion

        #region Window state methods
        private static void ApplyWindowBorderFix()
        {
            // Hide window border but keep drop shadow
            if (!InnerLauncherConfig.m_isWindows11)
            {
                MARGINS margin = new()
                {
                    cyBottomHeight = 1
                };
                PInvoke.DwmExtendFrameIntoClientArea(CurrentWindowPtr, ref margin);

                const SetWindowPosFlags flags = SetWindowPosFlags.SWP_NOSIZE
                                                | SetWindowPosFlags.SWP_NOMOVE
                                                | SetWindowPosFlags.SWP_NOZORDER
                                                | SetWindowPosFlags.SWP_FRAMECHANGED;
                PInvoke.SetWindowPos(CurrentWindowPtr, 0, 0, 0, 0, 0, flags);
            }

            nint desktopSiteBridgeHwnd = PInvoke.FindWindowEx(CurrentWindowPtr, 0, "Microsoft.UI.Content.DesktopChildSiteBridge", "");
            _oldDesktopSiteBridgeWndProcPtr = InstallWndProcCallback(desktopSiteBridgeHwnd, DesktopSiteBridgeWndProc);
        }

        private static nint DesktopSiteBridgeWndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
        {
            const uint WM_WINDOWPOSCHANGING = 0x0046;

            switch (msg)
            {
                case WM_WINDOWPOSCHANGING:
                    {
                        // Fix the weird 1px offset
                        WINDOWPOS windowPos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                        if (windowPos is { x: 0, y: 1 } &&
                            windowPos.cx == (int)(WindowSize.WindowSize.CurrentWindowSize.WindowBounds.Width * CurrentWindowMonitorScaleFactor) &&
                            windowPos.cy == (int)(WindowSize.WindowSize.CurrentWindowSize.WindowBounds.Height * CurrentWindowMonitorScaleFactor) - 1)
                        {
                            windowPos.y = 0;
                            windowPos.cy += 1;
                            Marshal.StructureToPtr(windowPos, lParam, false);
                        }

                        break;
                    }
            }

            return PInvoke.CallWindowProc(_oldDesktopSiteBridgeWndProcPtr, hwnd, msg, wParam, lParam);
        }

        internal static void SetWindowSize(int width, int height)
        {
            if (CurrentWindowPtr == nint.Zero)
                return;

            // Get the scale factor and calculate the size and offset
            double scaleFactor = CurrentWindowMonitorScaleFactor;
            int lastWindowWidth = (int)(width * scaleFactor);
            int lastWindowHeight = (int)(height * scaleFactor);

            Size desktopSize = ScreenProp.CurrentResolution;
            int xOff = desktopSize.Width / 2 - lastWindowWidth / 2;
            int yOff = desktopSize.Height / 2 - lastWindowHeight / 2;

            // Use CurrentWindowPosition to change the size and position
            CurrentWindowPosition = new Rect
            { Height = lastWindowHeight, Width = lastWindowWidth, X = xOff, Y = yOff };
        }

        internal static void WindowMinimize(bool sendToTray = true)
        {
            if (CurrentWindowPtr == nint.Zero)
            {
                return;
            }

            if (LauncherConfig.GetAppConfigValue("MinimizeToTray").ToBool() && sendToTray)
            {
                // If minimize to tray is enabled, toggle the tray icon visibility
                // This will also handle the carousel visibility
                // If the tray icon is not initialized, call the null handler
                {
                    // Carousel is handled inside WM_SHOWWINDOW message for minimize to tray
                    if (CurrentWindow is MainWindow mainWindow && mainWindow._TrayIcon != null)
                    {
                        mainWindow._TrayIcon.ToggleAllVisibility();
                    }
                    else TrayNullHandler("WindowUtility.MainWndProc");
                    return; // Early return to prevent double minimize call
                }
            }

            const uint WM_SYSCOMMAND = 0x0112;
            const uint SC_MINIMIZE   = 0xF020;
            PInvoke.SendMessage(CurrentWindowPtr, WM_SYSCOMMAND, SC_MINIMIZE, 0);
        }

        internal static void WindowRestore()
        {
            if (CurrentWindowPtr == nint.Zero)
            {
                return;
            }

            const uint WM_SYSCOMMAND = 0x0112;
            const uint SC_RESTORE = 0xF120;
            PInvoke.SendMessage(CurrentWindowPtr, WM_SYSCOMMAND, SC_RESTORE, 0);
        }

        internal static void EnableWindowNonClientArea()
        {
            // Do early check to prevent null reference exception
            if (CurrentWindow == null || CurrentAppWindow == null) return;
            
            if (!CurrentWindowId.HasValue) return;

            double                       scaleFactor = CurrentWindowMonitorScaleFactor;
            InputNonClientPointerSource? incps       = CurrentInputNonClientPointerSource;
            RectInt32[] safeArea =
            [
                new(CurrentAppWindow.Size.Width - (int)((144 + 12) * scaleFactor), 0, (int)((144 + 12) * scaleFactor),
                    (int)(48 * scaleFactor))
            ];
            incps?.SetRegionRects(NonClientRegionKind.Passthrough, safeArea);
        }

        internal static void DisableWindowNonClientArea()
        {
            if (CurrentWindow == null || CurrentAppWindow == null) return;
            
            if (!CurrentWindowId.HasValue) return;

            double                       scaleFactor = CurrentWindowMonitorScaleFactor;
            InputNonClientPointerSource? incps       = CurrentInputNonClientPointerSource;
            RectInt32[] safeArea =
            [
                new(0, 0, CurrentAppWindow.Size.Width, (int)(48 * scaleFactor))
            ];
            incps?.SetRegionRects(NonClientRegionKind.Passthrough, safeArea);
        }

        internal static bool IsCurrentWindowInFocus()
        {
            nint currentForegroundWindow = PInvoke.GetForegroundWindow();
            return CurrentWindowPtr == currentForegroundWindow;
        }
        #endregion

        #region Tray Icon Invoker
        /// <summary>
        /// Brings the main window back to the foreground, restoring it from the tray or from a minimized state.
        /// Also used when a second launcher instance activates the already-running elevated instance.
        /// </summary>
        public static void BringMainWindowToForeground()
        {
            if (CurrentWindow is not { } currentWindow || currentWindow.IsObjectDisposed())
            {
                return;
            }

            nint windowHandle = CurrentWindowPtr;
            if (windowHandle == nint.Zero)
            {
                return;
            }

            if (currentWindow is MainWindow { _TrayIcon: { } trayIcon })
            {
                trayIcon.BringToForeground();
            }
            else
            {
                PInvoke.ShowWindow(windowHandle, 9); // SW_RESTORE
                PInvoke.SetForegroundWindow(windowHandle);
            }

            // ShowWindow(SW_RESTORE) does not send WM_SYSCOMMAND/SC_RESTORE (nor WM_SHOWWINDOW) to this
            // window, so content collapsed on minimize/hide would remain hidden as a blank white window.
            // Restore it explicitly and unconditionally (the restore is idempotent).
            RestoreMainWindowContentFromMinimize();
        }

        private static void RestoreMainWindowContentFromMinimize()
        {
            if (CurrentWindow is not { } currentWindow || currentWindow.IsObjectDisposed())
            {
                return;
            }

            ref SystemBackdrop? lastBackdrop =
                ref CollectionsMarshal.GetValueRefOrAddDefault(_windowBackdrops, currentWindow.GetHashCode(), out _);

            // Only fill in a missing backdrop from cache; never overwrite a valid backdrop with null.
            if (currentWindow.SystemBackdrop == null && lastBackdrop != null)
            {
                currentWindow.SystemBackdrop = lastBackdrop;
            }

            currentWindow.Content.Visibility = Visibility.Visible;

            CancellationTokenSource newCts = new();
            CancellationTokenSource? oldCts = Interlocked.Exchange(ref _gcJobMinimizedCts, newCts);
            oldCts?.Cancel();
            oldCts?.Dispose();

            ImageBackgroundManager.Shared.SetWindowRestoreEvent();
            InnerLauncherConfig.m_homePage?.StartCarouselSlideshow();
        }

        /// <summary>
        ///     <inheritdoc cref="TrayIcon.ToggleMainVisibility" />
        /// </summary>
        public static void ToggleToTray_MainWindow()
        {
            if (CurrentWindow is not MainWindow window) return;

            if (window._TrayIcon != null) window._TrayIcon.ToggleMainVisibility();
            else TrayNullHandler(nameof(Tray_ShowNotification));
        }

        /// <summary>
        ///     <inheritdoc cref="TrayIcon.ToggleAllVisibility" />
        /// </summary>
        public static void ToggleToTray_AllWindow()
        {
            if (CurrentWindow is not MainWindow window) return;

            if (window._TrayIcon != null) window._TrayIcon.ToggleAllVisibility();
            else TrayNullHandler(nameof(Tray_ShowNotification));
        }

        /// <summary>
        ///  <inheritdoc cref="TrayIcon.ShowNotification"/>
        /// </summary>
        /// <param name="title">The title to display on the balloon tip.</param>
        /// <param name="message">The text to display on the balloon tip.</param>
        /// <param name="icon">A symbol that indicates the severity.</param>
        /// <param name="customIconHandle">A custom icon.</param>
        /// <param name="largeIcon">True to allow large icons (Windows Vista and later).</param>
        /// <param name="sound">If false do not play the associated sound.</param>
        /// <param name="respectQuietTime">
        /// Do not display the balloon notification if the current user is in "quiet time", 
        /// which is the first hour after a new user logs into his or her account for the first time. 
        /// During this time, most notifications should not be sent or shown. 
        /// This lets a user become accustomed to a new computer system without those distractions. 
        /// Quiet time also occurs for each user after an operating system upgrade or clean installation. 
        /// A notification sent with this flag during quiet time is not queued; 
        /// it is simply dismissed unshown. The application can resend the notification later 
        /// if it is still valid at that time. <br/>
        /// Because an application cannot predict when it might encounter quiet time, 
        /// we recommended that this flag always be set on all appropriate notifications 
        /// by any application that means to honor quiet time. <br/>
        /// During quiet time, certain notifications should still be sent because 
        /// they are expected by the user as feedback in response to a user action, 
        /// for instance when he or she plugs in a USB device or prints a document.<br/>
        /// If the current user is not in quiet time, this flag has no effect.
        /// </param>
        /// <param name="realtime">
        /// Windows Vista and later. <br/>
        /// If the balloon notification cannot be displayed immediately, discard it. 
        /// Use this flag for notifications that represent real-time information 
        /// which would be meaningless or misleading if displayed at a later time.  <br/>
        /// For example, a message that states "Your telephone is ringing."
        /// </param>
        // Taken from H.NotifyIcon.TrayIcon.ShowNotification docs
        // https://github.com/HavenDV/H.NotifyIcon/blob/89356c52bedae45b1fd451531e8ac8cfe8b13086/src/libs/H.NotifyIcon.Shared/TaskbarIcon.Notifications.cs#L14
        public static void Tray_ShowNotification(string title,
                                                 string message,
                                                 NotificationIcon icon = NotificationIcon.None,
                                                 nint? customIconHandle = null,
                                                 bool largeIcon = false,
                                                 bool sound = true,
                                                 bool respectQuietTime = true,
                                                 bool realtime = false)
        {
            if (CurrentWindow is not MainWindow window) return;

            if (window._TrayIcon != null)
                window._TrayIcon.ShowNotification(title, message, icon, customIconHandle, largeIcon, sound,
                                                  respectQuietTime, realtime);
            else TrayNullHandler(nameof(Tray_ShowNotification));
        }

        private static void TrayNullHandler(string caller)
        {
            Logger.WriteLine($"TrayIcon is null/not initialized!\r\n\tCalled by: {caller}");
        }

        private static void Service_ToastNotificationCallback(string app, string arg, Dictionary<string, string?>? userInputData)
        {
            if (CurrentWindow is not MainWindow window) return;

            // If the MainWindow is currently active, then set the window
            // to foreground.
            window._TrayIcon?.ToggleMainVisibility(true);

            nint consoleWindowHandle = PInvoke.GetConsoleWindow();
            if (LauncherConfig.GetAppConfigValue("EnableConsole") && PInvoke.IsWindowVisible(consoleWindowHandle))
            {
                window._TrayIcon?.ToggleConsoleVisibility(true);
            }

            // TODO: Make the callback actually usable on elevated app
            // 2025-03-09 11:08 PM+7 by neon-nyan: I FINALLY DID IT YO HOOOOOOOOOOOOOOO
        }
        #endregion

        #region Taskbar Methods
        public static int SetTaskBarState(nint hwnd, TaskbarState state)
        {
            return Taskbar.SetProgressState(hwnd, state);
        }

        public static int SetProgressValue(nint hwnd, ulong completed, ulong total)
        {
            return Taskbar.SetProgressValue(hwnd, completed, total);
        }

        public static int SetTaskBarState(TaskbarState state)
        {
            return Taskbar.SetProgressState(CurrentWindowPtr, state);
        }

        public static int SetProgressValue(ulong completed, ulong total)
        {
            return Taskbar.SetProgressValue(CurrentWindowPtr, completed, total);
        }
        #endregion
    }
}
