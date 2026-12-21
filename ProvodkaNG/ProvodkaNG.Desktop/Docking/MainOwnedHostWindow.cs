using Avalonia.Controls;
using Dock.Avalonia.Controls;
using Dock.Model.Core;

namespace ProvodkaNG.Desktop.Docking;

/// <summary>Own floating tool windows by this application's main window, not by the desktop.</summary>
internal sealed class MainOwnedHostWindow(Func<Window?> getMainWindow) : HostWindow, IHostWindow
{
    internal bool IsPresentedWithCurrentOwner =>
        IsVisible && getMainWindow() is { IsVisible: true } main && ReferenceEquals(Owner, main);

    void IHostWindow.Present(bool isDialog)
    {
        if (isDialog)
        {
            Present(isDialog: true);
            return;
        }

        // Dock may present during layout initialization, before the desktop main
        // window has been assigned or shown. MainWindow.Opened will retry the
        // current layout; never create an ownerless native floating window here.
        if (getMainWindow() is not { IsVisible: true } owner || ReferenceEquals(this, owner))
            return;

        if (IsVisible)
        {
            if (ReferenceEquals(Owner, owner))
                return;
            // Avalonia assigns the owner at Show; hide before re-presenting a
            // host from an older main window instead of closing its dock model.
            Hide();
        }

        // Older layouts could contain a persisted global Topmost flag.
        Topmost = false;
        if (Window is { } model)
            model.Topmost = false;

        // Keep Dock's non-modal lifecycle but use an explicit Avalonia owner. The OS
        // maintains Z-order above the main window without raising us above other apps.
        if (Window is { } window)
        {
            window.Factory?.OnWindowOpened(window);
            if (window.ShowInTaskbar is { } showInTaskbar)
                ShowInTaskbar = showInTaskbar;
        }
        Show(owner);
    }
}
