using CollapseLauncher.Helper;
using Hi3Helper.Log;
using Hi3Helper.Win32.Native.Enums;
using Hi3Helper.Win32.Native.LibraryImport;
using Hi3Helper.Win32.Native.Structs;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using System;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Graphics;
using WinRT.Interop;
using NativeRect = Hi3Helper.Win32.Native.Structs.Rect;
using ShellTrayIcon = H.NotifyIcon.Core.TrayIcon;

#nullable enable

namespace CollapseLauncher;

internal sealed partial class TrayMenuHost(MenuFlyout menu, ShellTrayIcon icon, Action updateMenu) : IDisposable
{
    private Window? _window;
    private nint _handle;
    private TaskCompletionSource<XamlRoot>? _anchorReady;

    internal async ValueTask ShowAsync(Point point, ElementTheme theme, FlowDirection flowDirection)
    {
        if (menu.IsOpen || _anchorReady is not null) return;

        Window window = _window ?? CreateWindow();
        var anchor = (FrameworkElement)window.Content;
        anchor.RequestedTheme = theme;
        anchor.FlowDirection = flowDirection;
        anchor.Language = Locale.Current.Lang?.LanguageID ?? string.Empty;

        NativeRect rect = GetAnchorRect(icon.Id, point);
        // Only the windowed flyout should occupy screen space.
        if (!PInvoke.SetWindowPos(_handle, 0, rect.X, rect.Y, 0, 0,
                                  SWP_FLAGS.SWP_NOZORDER | SWP_FLAGS.SWP_NOACTIVATE | SWP_FLAGS.SWP_NOSENDCHANGING))
            throw new InvalidOperationException("Could not position the tray menu anchor.");

        window.Activate();
        if (PInvoke.GetForegroundWindow() != _handle)
            PInvoke.SetForegroundWindow(_handle);

        XamlRoot? root = anchor.XamlRoot;
        if (root is null)
        {
            _anchorReady = new TaskCompletionSource<XamlRoot>(TaskCreationOptions.RunContinuationsAsynchronously);
            anchor.Loaded += OnAnchorLoaded;
            try
            {
                root = await _anchorReady.Task.WaitAsync(TimeSpan.FromSeconds(1));
            }
            finally
            {
                anchor.Loaded -= OnAnchorLoaded;
                _anchorReady = null;
            }
        }

        if (_window != window) return;
        double? scale = IsInWorkArea(rect) ? root.RasterizationScale : null;
        updateMenu();
        menu.ShowAt(anchor, new FlyoutShowOptions
        {
            Position = new Windows.Foundation.Point(0, 0),
            ExclusionRect = scale is { } factor
                ? new Windows.Foundation.Rect(0, 0, rect.Width / factor, rect.Height / factor)
                : null,
            ShowMode = FlyoutShowMode.Standard
        });
        if (!menu.IsOpen)
            throw new InvalidOperationException("The tray menu did not open.");
    }

    private void OnAnchorLoaded(object sender, RoutedEventArgs args)
    {
        if (((FrameworkElement)sender).XamlRoot is { } root)
            _anchorReady?.TrySetResult(root);
    }

    private Window CreateWindow()
    {
        var window = new Window();
        _window = window;
        _handle = WindowNative.GetWindowHandle(window);
        window.Content = new Grid();

        ((OverlappedPresenter)window.AppWindow.Presenter).IsAlwaysOnTop = true;
        HideWindowInTaskbar(_handle);

        // A popup host has no non-client frame, including on Windows 10.
        PInvoke.GetWindowLong(_handle, GWL_INDEX.GWL_STYLE, out WS_STYLE style);
        if (PInvoke.SetWindowLong(_handle, GWL_INDEX.GWL_STYLE,
                                 (style & ~WS_STYLE.WS_OVERLAPPEDWINDOW) | WS_STYLE.WS_POPUP) == 0 &&
            Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (!PInvoke.SetWindowPos(_handle, 0, 0, 0, 0, 0,
                                  SWP_FLAGS.SWP_FRAMECHANGED | SWP_FLAGS.SWP_NOMOVE |
                                  SWP_FLAGS.SWP_NOZORDER | SWP_FLAGS.SWP_NOACTIVATE))
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        menu.ShouldConstrainToRootBounds = false;
        menu.Closed += OnMenuClosed;
        window.Activated += OnWindowActivated;
        return window;
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated && menu.IsOpen && sender is Window window)
            window.DispatcherQueue.TryEnqueue(() =>
            {
                if (_window == window && PInvoke.GetForegroundWindow() != _handle)
                    menu.Hide();
            });
    }

    private void OnMenuClosed(object? sender, object args)
    {
        bool returnFocus = PInvoke.GetForegroundWindow() == _handle;
        _window?.AppWindow.Hide();
        if (!returnFocus || !icon.IsCreated) return;

        try
        {
            icon.SetFocus();
        }
        catch (InvalidOperationException ex)
        {
            Logger.WriteLine($"[TrayIcon] Could not return focus to the notification area. {ex.Message}", LogType.Warning, true);
        }
    }

    public void Dispose()
    {
        if (_window is not { } window) return;

        _window = null;
        _anchorReady?.TrySetCanceled();
        menu.Closed -= OnMenuClosed;
        window.Activated -= OnWindowActivated;
        window.Close();
    }

    private static void HideWindowInTaskbar(nint hwnd)
    {
        PInvoke.GetWindowLong(hwnd, GWL_INDEX.GWL_EXSTYLE, out WS_EX_STYLE style);
        style |= WS_EX_STYLE.WS_EX_TOOLWINDOW;
        style &= ~WS_EX_STYLE.WS_EX_APPWINDOW;

        _ = PInvoke.SetWindowLong(hwnd, GWL_INDEX.GWL_EXSTYLE, style);
    }

    private static unsafe NativeRect GetAnchorRect(Guid id, Point point)
    {
        NOTIFYICONIDENTIFIER identifier = new(id);
        return PInvoke.Shell_NotifyIconGetRect(ref identifier, out NativeRect rect) && rect is { Width: > 0, Height: > 0 }
            ? rect
            : NativeRect.FromXYWH(point.X, point.Y, 0, 0);
    }

    private static bool IsInWorkArea(NativeRect rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return false;

        // WinUI already flips a point anchored outside the work area back inside.
        var display = DisplayArea.GetFromPoint(new PointInt32(rect.X, rect.Y), DisplayAreaFallback.Nearest);
        RectInt32 workArea = display.WorkArea;
        int x = rect.X - workArea.X;
        int y = rect.Y - workArea.Y;
        return x >= 0 && x + rect.Width <= workArea.Width && y >= 0 && y + rect.Height <= workArea.Height;
    }
}
