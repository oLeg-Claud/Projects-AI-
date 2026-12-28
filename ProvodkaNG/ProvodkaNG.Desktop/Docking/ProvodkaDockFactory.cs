using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;
using Dock.Model.Mvvm;
using Dock.Model.Mvvm.Controls;
using ProvodkaNG.Desktop.Services;
using ProvodkaNG.Desktop.ViewModels;

namespace ProvodkaNG.Desktop.Docking;

public enum WorkspaceLayoutPreset
{
    Drilling = 0,
    Static = 1,
    UsoDiagnostics = 2,
    Geomash = 3
}

public static class WorkspaceLayoutPresetHelper
{
    public static WorkspaceLayoutPreset Parse(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return WorkspaceLayoutPreset.Drilling;

        return stored.Trim().ToLowerInvariant() switch
        {
            "geomash" or "геомаш" => WorkspaceLayoutPreset.Geomash,
            "static" or "статика" => WorkspaceLayoutPreset.Static,
            "usodiagnostics" or "uso_diagnostics" or "diagnostics" or "диагностика" or "диагностика усо" => WorkspaceLayoutPreset.UsoDiagnostics,
            _ => WorkspaceLayoutPreset.Drilling
        };
    }

    public static string ToStoredString(WorkspaceLayoutPreset preset) => preset switch
    {
        WorkspaceLayoutPreset.Geomash => "Geomash",
        WorkspaceLayoutPreset.Static => "Static",
        WorkspaceLayoutPreset.UsoDiagnostics => "UsoDiagnostics",
        _ => "Drilling"
    };

    public static string GetDisplayName(WorkspaceLayoutPreset preset) => preset switch
    {
        WorkspaceLayoutPreset.Geomash => "ГЕОМАШ",
        WorkspaceLayoutPreset.Static => "Статика",
        WorkspaceLayoutPreset.UsoDiagnostics => "Диагностика УСО",
        _ => "Бурение"
    };
}

/// <summary>
/// Avalonia Dock Manager layout factory (Dock.Model.Mvvm 12.2.0) with central non-collapsable DocumentDock,
/// built-in workspace presets (Бурение / Статика / Диагностика УСО), strict geometric Auto-Hide zones
/// (Left / Right / Bottom relative to the central DocumentDock), JSON layout capture &amp; restore,
/// and exact Float/Auto-Hide slot restoration.
/// </summary>
public sealed class ProvodkaDockFactory : Factory
{
    private sealed record ProportionalSlotAnchor(
        string ContainerId,
        IProportionalDock? ContainerRef,
        Orientation ContainerOrientation,
        string ChildId,
        double ChildProportion,
        Orientation ChildOrientation,
        int LogicalIndex,
        string? PreviousSiblingId,
        string? NextSiblingId,
        IDock? PreviousSiblingRef = null,
        IDock? NextSiblingRef = null,
        Dictionary<IDock, double>? SiblingProportionsByRef = null,
        Dictionary<string, double>? SiblingProportionsById = null);

    private sealed record LastDockAnchor(
        string ToolDockId,
        IDock? ToolDockRef,
        Alignment Alignment,
        double Proportion,
        int IndexInToolDock,
        List<ProportionalSlotAnchor> Ancestors,
        List<string>? TabOrderIds,
        bool IsDocumentDock);

    private sealed record ClosedPinnedAnchor(
        Alignment Edge,
        int Index,
        IDockable? OriginalOwner);

    private readonly MainWindowViewModel _main;
    private readonly Dictionary<string, IDockable> _panels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LastDockAnchor> _lastDockedAnchors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ClosedPinnedAnchor> _closedPinnedAnchors = new(StringComparer.Ordinal);
    private readonly HashSet<string> _closedPanelIds = new(StringComparer.Ordinal);
    private IRootDock? _mainRootDock;
    private int _generatedDockIdCounter;

    public event EventHandler? PanelsStateChanged;
    internal event Action? BeforePanelOrWindowClose;

    public ProvodkaDockFactory(MainWindowViewModel main)
    {
        _main = main;
    }

    public override void InitLayout(IDockable layout)
    {
        if (layout is IRootDock root && root.Window is null)
        {
            _mainRootDock = root;
        }

        HostWindowLocator = new Dictionary<string, Func<IHostWindow?>>
        {
            [nameof(IDockWindow)] = () =>
            {
                if (Application.Current is not { } app)
                    return null;

                var host = new MainOwnedHostWindow(() =>
                    (app.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow)
                {
                    RequestedThemeVariant = app.RequestedThemeVariant
                };
                if (app.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow.Icon: { } appIcon })
                {
                    host.Icon = appIcon;
                }
                OscilloscopeContextMenuHelper.AttachToWindow(host, _main);
                return host;
            }
        };

        base.InitLayout(layout);

        if (layout is IRootDock rootLayout)
        {
            // Migrate any legacy TopPinnedDockables into BottomPinnedDockables: only Left / Right / Bottom Auto-Hide strips exist.
            if (rootLayout.TopPinnedDockables is { Count: > 0 } legacyTopPinned)
            {
                var mergedBottom = new List<IDockable>();
                if (rootLayout.BottomPinnedDockables is not null)
                    mergedBottom.AddRange(rootLayout.BottomPinnedDockables);
                foreach (IDockable item in legacyTopPinned)
                {
                    if (!mergedBottom.Any(b => IsSameDockable(b, item)))
                        mergedBottom.Add(item);
                }
                rootLayout.BottomPinnedDockables = CreateList<IDockable>(mergedBottom.ToArray());
                rootLayout.TopPinnedDockables = CreateList<IDockable>();
            }

            InitPinnedCollection(rootLayout, rootLayout.LeftPinnedDockables, Alignment.Left);
            InitPinnedCollection(rootLayout, rootLayout.RightPinnedDockables, Alignment.Right);
            InitPinnedCollection(rootLayout, rootLayout.BottomPinnedDockables, Alignment.Bottom);

            if (rootLayout.Window is null)
            {
                if (rootLayout.Windows is { Count: > 0 })
                {
                    foreach (IDockWindow win in rootLayout.Windows)
                    {
                        if (win.Layout is not null)
                        {
                            RestoreFloatingPanelsOriginalOwners(rootLayout, win.Layout);
                        }
                    }
                }

                foreach (string closedId in _closedPanelIds)
                {
                    if (_panels.TryGetValue(closedId, out IDockable? closedPanel))
                    {
                        closedPanel.Factory = this;
                    }
                }
                PanelsStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public override void CloseDockable(IDockable dockable)
    {
        if (!dockable.CanClose)
            return;

        BeforePanelOrWindowClose?.Invoke();
        IRootDock? pinnedRoot = FindPinnedRoot(dockable);
        if (pinnedRoot is not null)
        {
            IDockable? savedOriginalOwner = dockable.OriginalOwner;
            bool removedFromStrip = TryRemoveFromPinnedCollections(
                pinnedRoot,
                dockable,
                out Alignment pinnedEdge,
                out int pinnedIndex);

            if (!removedFromStrip)
            {
                pinnedEdge = ResolvePinnedEdgeFallback(dockable);
                pinnedIndex = int.MaxValue;
            }

            ClosePinnedPreviewIfContains(pinnedRoot, dockable);

            dockable.Owner = null;
            dockable.OriginalOwner = null;
            dockable.Factory = this;
            if (!string.IsNullOrEmpty(dockable.Id) && _panels.ContainsKey(dockable.Id))
            {
                _closedPanelIds.Add(dockable.Id);
                _closedPinnedAnchors[dockable.Id] = new ClosedPinnedAnchor(
                    pinnedEdge,
                    pinnedIndex,
                    savedOriginalOwner);
            }

            OnDockableClosed(dockable);
            PanelsStateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        SyncTreeProportionsFromVisibleBounds(_mainRootDock);

        var closingLeaves = new List<IDockable>();
        CollectLeafPanels(dockable, closingLeaves);
        foreach (IDockable leaf in closingLeaves)
        {
            if (!IsFloatingInWindow(leaf) &&
                (FindContainingToolDock(_mainRootDock, leaf) ?? leaf.Owner as IToolDock) is { } sourceToolDock &&
                !string.IsNullOrEmpty(leaf.Id))
            {
                LastDockAnchor? anchor = CaptureLastDockAnchor(leaf, sourceToolDock);
                if (anchor is not null)
                {
                    _lastDockedAnchors[leaf.Id] = anchor;
                }
            }
        }

        IRootDock? floatingRoot = IsFloatingInWindow(dockable) ? FindRoot(dockable, _ => true) : null;
        IDockWindow? floatingWindow = floatingRoot?.Window;

        base.CloseDockable(dockable);

        if (floatingRoot is not null &&
            !HasAnyLeafPanel(floatingRoot) &&
            floatingWindow is not null &&
            floatingWindow.Owner is not null &&
            _mainRootDock?.Windows?.Contains(floatingWindow) == true)
        {
            RemoveWindow(floatingWindow);
        }

        SyncClosedPanelsAndNotify();
    }

    public override void OnDockableClosed(IDockable? dockable)
    {
        base.OnDockableClosed(dockable);
        SyncClosedPanelsAndNotify();
    }

    public override bool OnWindowClosing(IDockWindow? window)
    {
        BeforePanelOrWindowClose?.Invoke();
        return base.OnWindowClosing(window);
    }

    public override void OnWindowClosed(IDockWindow? window)
    {
        base.OnWindowClosed(window);
        SyncClosedPanelsAndNotify(excludingWindow: window);
    }

    public override void RemoveDockable(IDockable dockable, bool collapse)
    {
        // Resolve the actual parent dock BEFORE calling base.RemoveDockable(..., collapse: false)
        // so we control collapsing ourselves without letting Dock 12.2.0's CleanupProportionalDockTree
        // unwrap single-child ProportionalDocks (e.g. RightSplitDock / BottomZoneSplit) and leak
        // an inner vertical/horizontal Proportion into MainSplitDock / CenterDock.
        IDock? ownerDock = ResolveActualOwnerDock(dockable);

        if (ownerDock is not null && !ReferenceEquals(dockable.Owner, ownerDock))
        {
            dockable.Owner = ownerDock;
        }

        if (ownerDock is IProportionalDock ownerProp &&
            dockable is IDock removedChildDock &&
            removedChildDock is not IProportionalDockSplitter)
        {
            RemoveChildDockFromProportionalDock(ownerProp, removedChildDock, allowCollapseOwner: collapse);
            return;
        }

        base.RemoveDockable(dockable, collapse: false);

        if (collapse &&
            ownerDock is not null &&
            ownerDock.IsCollapsable &&
            (ownerDock.VisibleDockables is null ||
             !ownerDock.VisibleDockables.Any(d => d is not IProportionalDockSplitter)))
        {
            CollapseDock(ownerDock);
        }
    }

    public override void CollapseDock(IDock dock)
    {
        if (!dock.IsCollapsable)
            return;

        if (dock.VisibleDockables is not null &&
            dock.VisibleDockables.Any(d => d is not IProportionalDockSplitter))
        {
            return;
        }

        IProportionalDock? ownerProp = ResolveActualOwnerDock(dock) as IProportionalDock;

        if (ownerProp?.VisibleDockables is null)
        {
            base.CollapseDock(dock);
            return;
        }

        if (!ReferenceEquals(dock.Owner, ownerProp))
        {
            dock.Owner = ownerProp;
        }

        RemoveChildDockFromProportionalDock(ownerProp, dock, allowCollapseOwner: true);
    }

    public override void SplitToWindow(
        IDock dock,
        IDockable dockable,
        double x,
        double y,
        double width,
        double height,
        DockWindowOptions? options)
    {
        var captured = new List<(IDockable Panel, LastDockAnchor Anchor)>();

        if (!IsFloatingInWindow(dockable))
        {
            SyncTreeProportionsFromVisibleBounds(_mainRootDock);
            if (dockable is IDock draggedToolDock && (draggedToolDock is IToolDock or IDocumentDock) && draggedToolDock.VisibleDockables is not null)
            {
                // Dragging an entire ToolDock by its header grip out into a floating HostWindow
                foreach (IDockable child in draggedToolDock.VisibleDockables)
                {
                    if (child is IProportionalDockSplitter)
                        continue;
                    LastDockAnchor? anchor = CaptureLastDockAnchor(child, draggedToolDock);
                    if (anchor is not null && !string.IsNullOrEmpty(child.Id))
                    {
                        _lastDockedAnchors[child.Id] = anchor;
                        captured.Add((child, anchor));
                    }
                }
            }
            else if (IsWorkspaceDocument(dockable) &&
                     (FindContainingDocumentDock(_mainRootDock, dockable) ?? dockable.Owner as IDocumentDock ?? dock as IDocumentDock) is { } sourceDocDock)
            {
                if (!string.IsNullOrEmpty(dockable.Id) && CaptureLastDockAnchor(dockable, sourceDocDock) is { } anchor)
                {
                    _lastDockedAnchors[dockable.Id] = anchor;
                    captured.Add((dockable, anchor));
                }
            }
            else if ((FindContainingToolDock(_mainRootDock, dockable) ?? dockable.Owner as IToolDock ?? dock as IToolDock) is { } sourceToolDock)
            {
                // Floating a single panel via menu ("Float") or dragging a single tab out of its ToolDock
                LastDockAnchor? anchor = CaptureLastDockAnchor(dockable, sourceToolDock);
                if (anchor is not null && !string.IsNullOrEmpty(dockable.Id))
                {
                    _lastDockedAnchors[dockable.Id] = anchor;
                    captured.Add((dockable, anchor));
                }
            }
        }
        else if (!string.IsNullOrEmpty(dockable.Id) &&
                 _lastDockedAnchors.TryGetValue(dockable.Id, out LastDockAnchor? existing))
        {
            captured.Add((dockable, existing));
        }

        base.SplitToWindow(dock, dockable, x, y, width, height, options);

        // Enable the built-in "Dock" MenuItem in ToolChromeControl & ToolTabStripItem across all Dock themes:
        // Dock 12.2.0 binds IsEnabled on "Dock" to (OriginalOwner != null) and executes Factory.PinDockable.
        foreach ((IDockable panel, LastDockAnchor anchor) in captured)
        {
            if (IsFloatingInWindow(panel))
            {
                panel.OriginalOwner = anchor.ToolDockRef;
            }
        }
    }

    public override void FloatAllDockables(IDockable dockable, DockWindowOptions? options)
    {
        var captured = new List<(IDockable Panel, LastDockAnchor Anchor)>();
        IDock? sourceDock = dockable is IToolDock or IDocumentDock
            ? (IDock)dockable
            : (IDock?)FindContainingToolDock(_mainRootDock, dockable)
                ?? FindContainingDocumentDock(_mainRootDock, dockable)
                ?? dockable.Owner as IDock;
        if (!IsFloatingInWindow(dockable) && sourceDock?.VisibleDockables is not null)
        {
            SyncTreeProportionsFromVisibleBounds(_mainRootDock);
            foreach (IDockable child in sourceDock.VisibleDockables)
            {
                if (child is IProportionalDockSplitter)
                    continue;
                LastDockAnchor? anchor = CaptureLastDockAnchor(child, sourceDock);
                if (anchor is not null && !string.IsNullOrEmpty(child.Id))
                {
                    _lastDockedAnchors[child.Id] = anchor;
                    captured.Add((child, anchor));
                }
            }
        }

        base.FloatAllDockables(dockable, options);

        foreach ((IDockable panel, LastDockAnchor anchor) in captured)
        {
            if (IsFloatingInWindow(panel))
            {
                panel.OriginalOwner = anchor.ToolDockRef;
            }
        }
    }

    public override void PinDockable(IDockable? dockable)
    {
        if (dockable is null)
            return;

        IToolDock? passedToolDock = dockable as IToolDock;
        // Unwrap if a Dock theme/chrome passes the ToolDock container (e.g. PinnedDock flyout) instead of its active Tool.
        if (passedToolDock is not null)
        {
            IDockable? unwrapped = passedToolDock.ActiveDockable
                ?? passedToolDock.VisibleDockables?.FirstOrDefault(d => d is not IProportionalDockSplitter);
            if (unwrapped is not null)
            {
                dockable = unwrapped;
            }
        }

        // In Dock 12.2.0 themes (Fluent, Simple, Browser), the "Dock" context menu item invokes PinDockable.
        // When the dockable is currently floating (Tool or Document), dock it cleanly back to its last docked slot.
        if (IsFloatingInWindow(dockable))
        {
            DockFloatingDockable(dockable);
            return;
        }

        // Central Document tabs (IDocument, not ITool) are never Auto-Hidden/pinned.
        if (!dockable.CanPin || IsWorkspaceDocument(dockable))
            return;

        // Unpinning an Auto-Hidden panel (live OriginalOwner, collapsed OriginalOwner, or restored from JSON).
        if (IsPanelPinned(dockable))
        {
            if (TryUnpinDockable(dockable))
            {
                SyncClosedPanelsAndNotify(forceNotify: true);
                return;
            }

            base.PinDockable(dockable);
            SyncClosedPanelsAndNotify(forceNotify: true);
            return;
        }

        // Pinning (Auto-Hide ON) a currently docked tool: resolve its actual live ToolDock from the tree
        // (even if Dock left dockable.Owner stale after SplitToDock or drag-and-drop).
        IToolDock? sourceToolDock = FindContainingToolDock(_mainRootDock, dockable)
            ?? dockable.Owner as IToolDock
            ?? passedToolDock;
        Alignment resolvedPinEdge = ResolvePinEdgeForDock(sourceToolDock, dockable);

        if (sourceToolDock is not null && !string.IsNullOrEmpty(dockable.Id))
        {
            if (!ReferenceEquals(dockable.Owner, sourceToolDock))
            {
                dockable.Owner = sourceToolDock;
            }

            // Enforce strict zone alignment on sourceToolDock so saved LastDockAnchor & OriginalOwner match the geometric edge.
            if (resolvedPinEdge != Alignment.Unset && sourceToolDock.Alignment != resolvedPinEdge)
            {
                sourceToolDock.Alignment = resolvedPinEdge;
            }

            SyncTreeProportionsFromVisibleBounds(_mainRootDock);
            LastDockAnchor? anchor = CaptureLastDockAnchor(dockable, sourceToolDock);
            if (anchor is not null)
            {
                _lastDockedAnchors[dockable.Id] = anchor;
            }

            dockable.GetPinnedBounds(out _, out _, out double pw, out double ph);
            if (!IsValidBoundsSize(pw, ph))
            {
                sourceToolDock.GetVisibleBounds(out double vx, out double vy, out double vw, out double vh);
                if (!IsValidBoundsSize(vw, vh))
                {
                    dockable.GetVisibleBounds(out vx, out vy, out vw, out vh);
                }

                if (IsValidBoundsSize(vw, vh))
                {
                    dockable.SetPinnedBounds(
                        double.IsFinite(vx) ? vx : 0.0,
                        double.IsFinite(vy) ? vy : 0.0,
                        vw,
                        vh);
                }
            }
        }

        if (_mainRootDock is null)
        {
            base.PinDockable(dockable);
            SyncClosedPanelsAndNotify(forceNotify: true);
            return;
        }

        // Remove cleanly with collapse: true instead of calling base.PinDockable, because Dock 12.2.0's
        // base.PinDockable leaves emptied ToolDocks in the tree marked IsEmpty/IsCollapsed (0px) and fails
        // for Alignment.Unset center docks. Collapsing emptied ToolDocks matches CloseDockable/ReopenPanel
        // and guarantees unpinning always restores into a live, visible, properly-proportioned ToolDock.
        if (ContainsReference(_mainRootDock, dockable))
        {
            RemoveDockable(dockable, collapse: true);
        }

        // Ensure an emptied collapsable ToolDock is never left behind as a 0px zombie in the tree,
        // and keep ActiveDockable valid if sibling tabs remain in a multi-tab ToolDock.
        if (sourceToolDock is not null && ContainsReference(_mainRootDock, sourceToolDock))
        {
            if (sourceToolDock.VisibleDockables is null || sourceToolDock.VisibleDockables.Count == 0)
            {
                if (sourceToolDock.IsCollapsable)
                {
                    CollapseDock(sourceToolDock);
                }
            }
            else if (sourceToolDock.ActiveDockable is null || IsSameDockable(sourceToolDock.ActiveDockable, dockable))
            {
                sourceToolDock.ActiveDockable = sourceToolDock.VisibleDockables[0];
            }
        }

        InitDockable(dockable, _mainRootDock);
        dockable.Owner = _mainRootDock;
        dockable.Factory = this;
        dockable.OriginalOwner = (sourceToolDock is not null &&
                                  ContainsReference(_mainRootDock, sourceToolDock) &&
                                  sourceToolDock.VisibleDockables is { Count: > 0 } &&
                                  sourceToolDock.Alignment == resolvedPinEdge)
            ? sourceToolDock
            : new ToolDock
            {
                Id = sourceToolDock?.Id ?? string.Empty,
                Alignment = resolvedPinEdge,
                Factory = this
            };

        InsertIntoPinnedCollection(_mainRootDock, resolvedPinEdge, dockable, int.MaxValue);
        OnDockableAdded(dockable);
        SyncClosedPanelsAndNotify(forceNotify: true);
    }

    public override void OnDockableDocked(IDockable? dockable, DockOperation operation)
    {
        base.OnDockableDocked(dockable, operation);

        // If user manually dragged a floating window back into the main dock tree, clear anchor state.
        // Never wipe anchors while a panel is still pinned (Auto-Hide) or floating.
        if (dockable is not null &&
            operation != DockOperation.Window &&
            !IsFloatingInWindow(dockable) &&
            !IsPanelPinned(dockable))
        {
            if (!string.IsNullOrEmpty(dockable.Id))
            {
                _lastDockedAnchors.Remove(dockable.Id);
                _closedPinnedAnchors.Remove(dockable.Id);
            }

            dockable.OriginalOwner = null;
        }
    }

    /// <summary>
    /// Docks a floating panel back into its exact last docked ToolDock / ProportionalDock slot
    /// (recreating any collapsed parent docks and restoring proportions) and closes its empty HostWindow.
    /// </summary>
    public bool DockFloatingDockable(IDockable dockable)
    {
        if (_mainRootDock is null || !IsFloatingInWindow(dockable))
            return false;

        IRootDock? floatingRoot = FindRoot(dockable, _ => true);
        IDockWindow? floatingWindow = floatingRoot?.Window;

        LastDockAnchor? anchor = null;
        if (!string.IsNullOrEmpty(dockable.Id))
        {
            _lastDockedAnchors.TryGetValue(dockable.Id, out anchor);
        }

        // 1. Detach from floating dock and tear down the floating window if it has no remaining panels.
        RemoveDockable(dockable, collapse: true);

        if (floatingRoot is not null &&
            !HasAnyLeafPanel(floatingRoot) &&
            floatingWindow is not null &&
            floatingWindow.Owner is not null)
        {
            RemoveWindow(floatingWindow);
        }

        // 2. Restore into the exact last docked position inside _mainRootDock.
        bool restored = false;

        SyncTreeProportionsFromVisibleBounds(_mainRootDock);

        if (anchor?.IsDocumentDock == true || (anchor is null && IsWorkspaceDocument(dockable)))
        {
            restored = RestoreFloatingDocument(dockable, anchor);
        }
        else if (anchor is not null)
        {
            // Case A: Original ToolDock is still alive and non-empty in the main layout (e.g., had sibling tabs).
            IToolDock? liveToolDock = FindInTreeStrict<IToolDock>(_mainRootDock, anchor.ToolDockRef as IToolDock, anchor.ToolDockId);
            if (liveToolDock is not null &&
                (liveToolDock.VisibleDockables is null || liveToolDock.VisibleDockables.Count == 0) &&
                liveToolDock.IsCollapsable)
            {
                CollapseDock(liveToolDock);
                liveToolDock = null;
            }

            if (liveToolDock is not null)
            {
                liveToolDock.VisibleDockables ??= CreateList<IDockable>();
                int insertIndex = ResolveLastDockTabIndex(dockable, liveToolDock, anchor);
                InitDockable(dockable, liveToolDock);
                liveToolDock.VisibleDockables.Insert(insertIndex, dockable);
                liveToolDock.ActiveDockable = dockable;
                restored = true;
            }
            else if (anchor.Ancestors.Count > 0)
            {
                // Case B: Original ToolDock (and possibly intermediate ProportionalDocks) collapsed on float.
                restored = RestoreIntoCollapsedHierarchy(dockable, anchor);
            }
        }

        // Case C: Fallback if anchor could not be matched (e.g., layout was heavily reorganized).
        if (!restored)
        {
            restored = RestorePanelToDefaultSlot(dockable);
        }

        if (!restored)
        {
            IToolDock? fallbackToolDock = FindFirstInTree<IToolDock>(_mainRootDock);
            if (fallbackToolDock is not null)
            {
                fallbackToolDock.VisibleDockables ??= CreateList<IDockable>();
                InitDockable(dockable, fallbackToolDock);
                fallbackToolDock.VisibleDockables.Add(dockable);
                fallbackToolDock.ActiveDockable = dockable;
                restored = true;
            }
            else if (_mainRootDock.VisibleDockables?.OfType<IProportionalDock>().FirstOrDefault() is { } rootSplit)
            {
                var newToolDock = CreateRestoredToolDock(dockable, anchor);
                InsertIntoProportionalDock(rootSplit, newToolDock, slot: null);
                restored = true;
            }
        }

        if (!restored)
            return false;

        dockable.OriginalOwner = null;
        if (!string.IsNullOrEmpty(dockable.Id))
        {
            _lastDockedAnchors.Remove(dockable.Id);
        }

        OnDockableAdded(dockable);
        OnDockableDocked(dockable, DockOperation.Fill);
        SetActiveDockable(dockable);
        SetFocusedDockable(_mainRootDock, dockable);
        PanelsStateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool IsFloatingInWindow(IDockable dockable)
    {
        IRootDock? root = FindRoot(dockable, _ => true);
        if (root is null)
            return false;

        if (_mainRootDock is not null && ReferenceEquals(root, _mainRootDock))
            return false;

        return root.Window is not null;
    }

    public override IRootDock CreateLayout()
        => CreateLayout(WorkspaceLayoutPreset.Drilling);

    public IRootDock CreateLayout(WorkspaceLayoutPreset preset)
    {
        _closedPanelIds.Clear();
        _closedPinnedAnchors.Clear();
        _lastDockedAnchors.Clear();
        Dictionary<string, IDockable> pool = CreateAllPanels();

        return preset switch
        {
            WorkspaceLayoutPreset.Geomash => CreateGeomashLayout(),
            WorkspaceLayoutPreset.Static => CreateStaticLayout(pool),
            WorkspaceLayoutPreset.UsoDiagnostics => CreateUsoDiagnosticsLayout(pool),
            _ => CreateDrillingLayout(pool)
        };
    }

    private IRootDock CreateGeomashLayout()
    {
        // Captured from the operator's saved GEOMASH workspace, including auto-hide anchors.
        using var stream = typeof(ProvodkaDockFactory).Assembly.GetManifestResourceStream(
            "ProvodkaNG.Desktop.Docking.Layouts.Geomash.json")
            ?? throw new InvalidOperationException("Missing GEOMASH layout resource.");
        var layout = System.Text.Json.JsonSerializer.Deserialize<DockNodeDto>(stream,
            new System.Text.Json.JsonSerializerOptions
            {
                NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
            });
        return RestoreLayout(layout, preset: WorkspaceLayoutPreset.Geomash)
            ?? throw new InvalidOperationException("Invalid GEOMASH layout resource.");
    }

    private DocumentDock CreateCenterDocumentDock(
        Dictionary<string, IDockable> pool,
        string activeDocId,
        double proportion)
    {
        IDockable activeDoc = pool.TryGetValue(activeDocId, out IDockable? found)
            ? found
            : pool["SurveyTableDoc"];

        return new DocumentDock
        {
            Id = "CenterDocumentDock",
            Proportion = proportion,
            IsCollapsable = false,
            CanCreateDocument = false,
            ActiveDockable = activeDoc,
            VisibleDockables = CreateList<IDockable>(
                pool["SurveyTableDoc"],
                pool["TrajectoryDoc"],
                pool["LogChartDoc"],
                pool["WitsmlProjectDoc"],
                pool["EventLogDoc"],
                pool["CurrentMeasurementsDoc"])
        };
    }

    /// <summary>
    /// Пресет «Бурение» (по умолчанию): классическая IDE-топология вокруг центрального DocumentDock
    /// (Таблицы замеров / Каротаж / WITSML / Журнал), снизу осциллограф и аналитика, слева УСО32, справа Отклонитель + Инклинометрия.
    /// </summary>
    private IRootDock CreateDrillingLayout(Dictionary<string, IDockable> pool)
    {
        var leftDock = new ToolDock
        {
            Id = "LeftToolDock",
            Proportion = 0.20,
            Alignment = Alignment.Left,
            IsCollapsable = true,
            ActiveDockable = pool["UsoControlTool"],
            VisibleDockables = CreateList<IDockable>(pool["UsoControlTool"])
        };

        DocumentDock centerDocumentDock = CreateCenterDocumentDock(pool, "SurveyTableDoc", proportion: 0.54);

        var oscDock = new ToolDock
        {
            Id = "OscilloscopeDock",
            Proportion = 0.45,
            Alignment = Alignment.Bottom,
            IsCollapsable = true,
            ActiveDockable = pool["OscilloscopeDoc"],
            VisibleDockables = CreateList<IDockable>(pool["OscilloscopeDoc"])
        };

        var specDock = new ToolDock
        {
            Id = "SpectrumDock",
            Proportion = 0.50,
            Alignment = Alignment.Bottom,
            IsCollapsable = true,
            ActiveDockable = pool["SpectrumDoc"],
            VisibleDockables = CreateList<IDockable>(pool["SpectrumDoc"])
        };

        var syncCorrDock = new ToolDock
        {
            Id = "SyncCorrelationDock",
            Proportion = 0.50,
            Alignment = Alignment.Bottom,
            IsCollapsable = true,
            ActiveDockable = pool["SyncCorrelationDoc"],
            VisibleDockables = CreateList<IDockable>(
                pool["SyncCorrelationDoc"],
                pool["CorrelationDoc"],
                pool["VectorsTool"])
        };

        var analyticsSplit = new ProportionalDock
        {
            Id = "AnalyticsSplitDock",
            Proportion = 0.55,
            Orientation = Orientation.Horizontal,
            IsCollapsable = true,
            VisibleDockables = CreateList<IDockable>(
                specDock,
                new ProportionalDockSplitter(),
                syncCorrDock)
        };

        var bottomZoneSplit = new ProportionalDock
        {
            Id = "BottomZoneSplit",
            Proportion = 0.46,
            Orientation = Orientation.Horizontal,
            IsCollapsable = true,
            VisibleDockables = CreateList<IDockable>(
                oscDock,
                new ProportionalDockSplitter(),
                analyticsSplit)
        };

        var centerDock = new ProportionalDock
        {
            Id = "CenterDock",
            Proportion = 0.56,
            Orientation = Orientation.Vertical,
            IsCollapsable = true,
            VisibleDockables = CreateList<IDockable>(
                centerDocumentDock,
                new ProportionalDockSplitter(),
                bottomZoneSplit)
        };

        var rightTopDock = new ToolDock
        {
            Id = "RightToolDock",
            Proportion = 0.54,
            Alignment = Alignment.Right,
            IsCollapsable = true,
            ActiveDockable = pool["ToolfaceTool"],
            VisibleDockables = CreateList<IDockable>(pool["ToolfaceTool"])
        };

        var rightBottomDock = new ToolDock
        {
            Id = "RightBottomToolDock",
            Proportion = 0.46,
            Alignment = Alignment.Right,
            IsCollapsable = true,
            ActiveDockable = pool["InclinometryTool"],
            VisibleDockables = CreateList<IDockable>(pool["InclinometryTool"])
        };

        var rightSplit = new ProportionalDock
        {
            Id = "RightSplitDock",
            Proportion = 0.24,
            Orientation = Orientation.Vertical,
            IsCollapsable = true,
            VisibleDockables = CreateList<IDockable>(
                rightTopDock,
                new ProportionalDockSplitter(),
                rightBottomDock)
        };

        var mainSplit = new ProportionalDock
        {
            Id = "MainSplitDock",
            Orientation = Orientation.Horizontal,
            IsCollapsable = false,
            VisibleDockables = CreateList<IDockable>(
                leftDock,
                new ProportionalDockSplitter(),
                centerDock,
                new ProportionalDockSplitter(),
                rightSplit)
        };

        return WrapRoot(mainSplit);
    }

    /// <summary>
    /// Пресет «Статика»: акцент на таблице замеров и инклинометрии/векторах;
    /// панель УСО32 и сигнальные графики аккуратно свёрнуты в Auto-Hide (лево/низ).
    /// </summary>
    private IRootDock CreateStaticLayout(Dictionary<string, IDockable> pool)
    {
        DocumentDock centerDocumentDock = CreateCenterDocumentDock(pool, "SurveyTableDoc", proportion: 0.70);

        var bottomDock = new ToolDock
        {
            Id = "BottomToolDock",
            Proportion = 0.30,
            Alignment = Alignment.Bottom,
            IsCollapsable = true,
            ActiveDockable = pool["VectorsTool"],
            VisibleDockables = CreateList<IDockable>(
                pool["VectorsTool"],
                pool["SyncCorrelationDoc"])
        };

        var centerDock = new ProportionalDock
        {
            Id = "CenterDock",
            Proportion = 0.72,
            Orientation = Orientation.Vertical,
            IsCollapsable = true,
            VisibleDockables = CreateList<IDockable>(
                centerDocumentDock,
                new ProportionalDockSplitter(),
                bottomDock)
        };

        var rightInclDock = new ToolDock
        {
            Id = "RightBottomToolDock",
            Proportion = 0.56,
            Alignment = Alignment.Right,
            IsCollapsable = true,
            ActiveDockable = pool["InclinometryTool"],
            VisibleDockables = CreateList<IDockable>(pool["InclinometryTool"])
        };

        var rightToolfaceDock = new ToolDock
        {
            Id = "RightToolDock",
            Proportion = 0.44,
            Alignment = Alignment.Right,
            IsCollapsable = true,
            ActiveDockable = pool["ToolfaceTool"],
            VisibleDockables = CreateList<IDockable>(pool["ToolfaceTool"])
        };

        var rightSplit = new ProportionalDock
        {
            Id = "RightSplitDock",
            Proportion = 0.28,
            Orientation = Orientation.Vertical,
            IsCollapsable = true,
            VisibleDockables = CreateList<IDockable>(
                rightInclDock,
                new ProportionalDockSplitter(),
                rightToolfaceDock)
        };

        var mainSplit = new ProportionalDock
        {
            Id = "MainSplitDock",
            Orientation = Orientation.Horizontal,
            IsCollapsable = false,
            VisibleDockables = CreateList<IDockable>(
                centerDock,
                new ProportionalDockSplitter(),
                rightSplit)
        };

        IRootDock root = WrapRoot(mainSplit);
        root.LeftPinnedDockables = CreateList<IDockable>(pool["UsoControlTool"]);
        root.BottomPinnedDockables = CreateList<IDockable>(
            pool["OscilloscopeDoc"],
            pool["SpectrumDoc"],
            pool["CorrelationDoc"]);
        return root;
    }

    /// <summary>
    /// Пресет «Диагностика УСО»: расширенный тракт ЦОС (Осциллограф, Спектр, Корреляция СП, Корреляция кодов, Векторы)
    /// с компактной верхней вкладкой документов (активен «Журнал событий»).
    /// </summary>
    private IRootDock CreateUsoDiagnosticsLayout(Dictionary<string, IDockable> pool)
    {
        var leftDock = new ToolDock
        {
            Id = "LeftToolDock",
            Proportion = 0.21,
            Alignment = Alignment.Left,
            IsCollapsable = true,
            ActiveDockable = pool["UsoControlTool"],
            VisibleDockables = CreateList<IDockable>(pool["UsoControlTool"])
        };

        DocumentDock centerDocumentDock = CreateCenterDocumentDock(pool, "EventLogDoc", proportion: 0.24);

        var oscDock = new ToolDock
        {
            Id = "OscilloscopeDock",
            Proportion = 0.44,
            Alignment = Alignment.Bottom,
            IsCollapsable = true,
            ActiveDockable = pool["OscilloscopeDoc"],
            VisibleDockables = CreateList<IDockable>(pool["OscilloscopeDoc"])
        };

        var specDock = new ToolDock
        {
            Id = "SpectrumDock",
            Proportion = 0.36,
            Alignment = Alignment.Bottom,
            IsCollapsable = true,
            ActiveDockable = pool["SpectrumDoc"],
            VisibleDockables = CreateList<IDockable>(pool["SpectrumDoc"])
        };

        var syncCorrDock = new ToolDock
        {
            Id = "SyncCorrelationDock",
            Proportion = 0.32,
            Alignment = Alignment.Bottom,
            IsCollapsable = true,
            ActiveDockable = pool["SyncCorrelationDoc"],
            VisibleDockables = CreateList<IDockable>(pool["SyncCorrelationDoc"])
        };

        var corrDock = new ToolDock
        {
            Id = "CorrelationDock",
            Proportion = 0.32,
            Alignment = Alignment.Bottom,
            IsCollapsable = true,
            ActiveDockable = pool["CorrelationDoc"],
            VisibleDockables = CreateList<IDockable>(pool["CorrelationDoc"])
        };

        var analyticsSplit = new ProportionalDock
        {
            Id = "AnalyticsSplitDock",
            Proportion = 0.36,
            Orientation = Orientation.Horizontal,
            IsCollapsable = true,
            VisibleDockables = CreateList<IDockable>(
                specDock,
                new ProportionalDockSplitter(),
                syncCorrDock,
                new ProportionalDockSplitter(),
                corrDock)
        };

        var vectorsDock = new ToolDock
        {
            Id = "BottomToolDock",
            Proportion = 0.20,
            Alignment = Alignment.Bottom,
            IsCollapsable = true,
            ActiveDockable = pool["VectorsTool"],
            VisibleDockables = CreateList<IDockable>(pool["VectorsTool"])
        };

        var bottomZoneSplit = new ProportionalDock
        {
            Id = "BottomZoneSplit",
            Proportion = 0.76,
            Orientation = Orientation.Vertical,
            IsCollapsable = true,
            VisibleDockables = CreateList<IDockable>(
                oscDock,
                new ProportionalDockSplitter(),
                analyticsSplit,
                new ProportionalDockSplitter(),
                vectorsDock)
        };

        var centerDock = new ProportionalDock
        {
            Id = "CenterDock",
            Proportion = 0.56,
            Orientation = Orientation.Vertical,
            IsCollapsable = true,
            VisibleDockables = CreateList<IDockable>(
                centerDocumentDock,
                new ProportionalDockSplitter(),
                bottomZoneSplit)
        };

        var rightTopDock = new ToolDock
        {
            Id = "RightToolDock",
            Proportion = 0.56,
            Alignment = Alignment.Right,
            IsCollapsable = true,
            ActiveDockable = pool["ToolfaceTool"],
            VisibleDockables = CreateList<IDockable>(pool["ToolfaceTool"])
        };

        var rightBottomDock = new ToolDock
        {
            Id = "RightBottomToolDock",
            Proportion = 0.44,
            Alignment = Alignment.Right,
            IsCollapsable = true,
            ActiveDockable = pool["InclinometryTool"],
            VisibleDockables = CreateList<IDockable>(pool["InclinometryTool"])
        };

        var rightSplit = new ProportionalDock
        {
            Id = "RightSplitDock",
            Proportion = 0.23,
            Orientation = Orientation.Vertical,
            IsCollapsable = true,
            VisibleDockables = CreateList<IDockable>(
                rightTopDock,
                new ProportionalDockSplitter(),
                rightBottomDock)
        };

        var mainSplit = new ProportionalDock
        {
            Id = "MainSplitDock",
            Orientation = Orientation.Horizontal,
            IsCollapsable = false,
            VisibleDockables = CreateList<IDockable>(
                leftDock,
                new ProportionalDockSplitter(),
                centerDock,
                new ProportionalDockSplitter(),
                rightSplit)
        };

        return WrapRoot(mainSplit);
    }

    /// <summary>
    /// Captures the live Dock Manager tree (splits, proportions, tab groupings, active tabs, and Auto-Hide pinned panels)
    /// into a JSON-safe DTO.
    /// </summary>
    public DockNodeDto? CaptureLayout(IRootDock? root)
    {
        if (root is null)
            return null;

        IDockable? primary = root.ActiveDockable ?? root.VisibleDockables?.FirstOrDefault();
        DockNodeDto? dto = primary is not null ? CaptureNode(primary) : null;

        List<string>? leftPinnedIds = CapturePinnedIds(root.LeftPinnedDockables);
        List<string>? rightPinnedIds = CapturePinnedIds(root.RightPinnedDockables);
        List<string>? topPinnedIds = CapturePinnedIds(root.TopPinnedDockables);
        List<string>? bottomPinnedIds = CapturePinnedIds(root.BottomPinnedDockables);
        List<string>? closedPanelIds = CaptureClosedPanelIds(root);
        bool hasFloating = root.Windows is { Count: > 0 };

        if (dto is null)
        {
            bool hasNonMainState = leftPinnedIds is not null ||
                                   rightPinnedIds is not null ||
                                   topPinnedIds is not null ||
                                   bottomPinnedIds is not null ||
                                   closedPanelIds is not null ||
                                   hasFloating;
            if (!hasNonMainState)
                return null;

            dto = new DockNodeDto
            {
                Kind = "Proportional",
                Id = "MainSplitDock",
                Orientation = "Horizontal",
                Children = []
            };
        }

        dto.LeftPinnedIds = leftPinnedIds;
        dto.RightPinnedIds = rightPinnedIds;
        dto.TopPinnedIds = topPinnedIds;
        dto.BottomPinnedIds = bottomPinnedIds;
        dto.ClosedPanelIds = closedPanelIds;
        dto.ClosedPinnedEdges = CaptureClosedPinnedEdges(closedPanelIds);
        dto.PinnedBounds = CaptureAllPinnedBounds(root);
        dto.LastDockedAnchors = CaptureLastDockedAnchors();
        return dto;
    }

    /// <summary>
    /// Captures all currently open floating Dock windows (screen position, size, topmost, title, and nested dock tree).
    /// </summary>
    public List<DockFloatingWindowDto>? CaptureFloatingWindows(IRootDock? root)
    {
        if (root?.Windows is null || root.Windows.Count == 0)
            return null;

        var result = new List<DockFloatingWindowDto>();
        foreach (IDockWindow win in root.Windows)
        {
            if (win.Layout is null)
                continue;

            try
            {
                win.Save();
            }
            catch
            {
                // Ignore HostWindow query issues when running headlessly or during teardown.
            }

            IDockable? winPrimary = win.Layout.ActiveDockable ?? win.Layout.VisibleDockables?.FirstOrDefault();
            DockNodeDto? content = winPrimary is not null ? CaptureNode(winPrimary) : null;
            if (content is null)
                continue;

            double x = win.X;
            double y = win.Y;
            double w = win.Width;
            double h = win.Height;

            if (win.Host is Avalonia.Controls.Window aw &&
                aw.WindowState != Avalonia.Controls.WindowState.Minimized)
            {
                if (!double.IsFinite(x) || x <= -10000.0 || x >= 50000.0)
                    x = aw.Position.X;
                if (!double.IsFinite(y) || y <= -10000.0 || y >= 50000.0)
                    y = aw.Position.Y;
                if (!double.IsFinite(w) || w < 80.0)
                    w = aw.Bounds.Width >= 80.0 ? aw.Bounds.Width : aw.Width;
                if (!double.IsFinite(h) || h < 80.0)
                    h = aw.Bounds.Height >= 80.0 ? aw.Bounds.Height : aw.Height;
            }

            double safeW = double.IsFinite(w) && w >= 120.0 ? Math.Round(w) : 420.0;
            double safeH = double.IsFinite(h) && h >= 100.0 ? Math.Round(h) : 360.0;
            double safeX = double.IsFinite(x) && x > -10000.0 && x < 50000.0 ? Math.Round(x) : 120.0;
            double safeY = double.IsFinite(y) && y > -10000.0 && y < 50000.0 ? Math.Round(y) : 120.0;

            string title = !string.IsNullOrWhiteSpace(win.Title)
                ? win.Title
                : ResolveFloatingWindowTitle(winPrimary!);

            result.Add(new DockFloatingWindowDto
            {
                Id = nameof(IDockWindow),
                Title = title,
                X = safeX,
                Y = safeY,
                Width = safeW,
                Height = safeH,
                Topmost = win.Topmost,
                Content = content
            });
        }

        return result.Count > 0 ? result : null;
    }

    /// <summary>
    /// Presents all restored floating windows in <paramref name="root"/> that are not yet visible,
    /// optionally clamping their screen geometry to visible monitors.
    /// </summary>
    public void PresentFloatingWindows(
        IRootDock? root,
        Func<double, double, double, double, (double X, double Y, double Width, double Height)>? clampBounds = null)
    {
        if (root?.Windows is null || root.Windows.Count == 0)
            return;

        IDockWindow[] snapshot = root.Windows.ToArray();
        foreach (IDockWindow win in snapshot)
        {
            if (win.Layout is null || !HasAnyLeafPanel(win.Layout))
                continue;

            if (IsFloatingHostPresented(win))
                continue;

            double x = double.IsFinite(win.X) ? win.X : 120.0;
            double y = double.IsFinite(win.Y) ? win.Y : 120.0;
            double w = double.IsFinite(win.Width) && win.Width >= 120.0 ? win.Width : 420.0;
            double h = double.IsFinite(win.Height) && win.Height >= 100.0 ? win.Height : 360.0;

            if (clampBounds is not null)
            {
                (x, y, w, h) = clampBounds(x, y, w, h);
            }

            win.Id = nameof(IDockWindow);
            win.Owner = root;
            win.Factory = this;
            win.X = x;
            win.Y = y;
            win.Width = w;
            win.Height = h;

            if (win.Host is null)
            {
                InitDockWindow(win, root);
            }

            if (win.Host is Avalonia.Controls.Window hostWin)
            {
                if (IsFloatingHostPresented(win))
                    continue;

                hostWin.WindowStartupLocation = Avalonia.Controls.WindowStartupLocation.Manual;
                hostWin.Position = new PixelPoint((int)Math.Round(x), (int)Math.Round(y));
                hostWin.Width = w;
                hostWin.Height = h;
                hostWin.Topmost = win.Topmost;
                if (!string.IsNullOrWhiteSpace(win.Title))
                {
                    hostWin.Title = win.Title;
                }
                if (hostWin.Icon is null &&
                    Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow.Icon: { } appIcon })
                {
                    hostWin.Icon = appIcon;
                }
                if (Application.Current is { } app)
                {
                    hostWin.RequestedThemeVariant = app.RequestedThemeVariant;
                }
            }

            RestoreFloatingPanelsOriginalOwners(root, win.Layout);
            win.Present(isDialog: false);
        }
    }

    private static bool IsFloatingHostPresented(IDockWindow window)
        => window.Host is MainOwnedHostWindow owned
            ? owned.IsPresentedWithCurrentOwner
            : window.Host is Avalonia.Controls.Window { IsVisible: true };

    /// <summary>
    /// Cleanly closes all floating HostWindows attached to <paramref name="root"/> (e.g. on shutdown or layout reset).
    /// </summary>
    public void CloseAllFloatingWindows(IRootDock? root)
    {
        if (root?.Windows is null || root.Windows.Count == 0)
            return;

        IDockWindow[] snapshot = root.Windows.ToArray();
        foreach (IDockWindow win in snapshot)
        {
            try
            {
                RemoveWindow(win);
            }
            catch
            {
                // Ignore errors on already-closed floating windows
            }

            if (win.Host is Avalonia.Controls.Window { IsVisible: true } hw)
            {
                try { hw.Close(); } catch { /* ignore */ }
            }
        }
    }

    /// <summary>
    /// Restores a previously saved Dock layout tree including floating windows, last docked anchors,
    /// Auto-Hide pinned strips, closed panels, and panel bounds.
    /// Any newly added panels missing from older saved files (not explicitly closed) are attached automatically.
    /// </summary>
    public IRootDock? RestoreLayout(
        DockNodeDto? savedTree,
        IReadOnlyList<DockFloatingWindowDto>? savedFloatingWindows = null,
        bool attachUnlistedPanels = true,
        WorkspaceLayoutPreset? preset = null)
    {
        if (savedTree is null)
            return null;

        try
        {
            _closedPanelIds.Clear();
            _closedPinnedAnchors.Clear();
            _lastDockedAnchors.Clear();
            Dictionary<string, IDockable> pool = CreateAllPanels(preset);
            ApplySavedPinnedBounds(savedTree.PinnedBounds, pool);
            RestoreSavedLastDockedAnchors(savedTree.LastDockedAnchors);
            if (preset == WorkspaceLayoutPreset.Geomash)
                _lastDockedAnchors.Remove("ToolfaceTool");
            SyncGeneratedDockIdCounterFromDto(savedTree, savedFloatingWindows);

            HashSet<string>? savedClosed = savedTree.ClosedPanelIds is { Count: > 0 }
                ? new HashSet<string>(savedTree.ClosedPanelIds, StringComparer.Ordinal)
                : null;

            var usedIds = new HashSet<string>(StringComparer.Ordinal);
            DocumentDock? firstDocDock = null;
            ToolDock? firstToolDock = null;

            IDockable? built = BuildNode(savedTree, pool, usedIds, ref firstDocDock, ref firstToolDock, isRootContent: true);

            List<IDockable> leftPinned = ResolvePinnedPanels(savedTree.LeftPinnedIds, pool, usedIds);
            List<IDockable> rightPinned = ResolvePinnedPanels(savedTree.RightPinnedIds, pool, usedIds);
            List<IDockable> topPinned = ResolvePinnedPanels(savedTree.TopPinnedIds, pool, usedIds);
            List<IDockable> bottomPinned = ResolvePinnedPanels(savedTree.BottomPinnedIds, pool, usedIds);

            var restoredWindows = new List<IDockWindow>();
            if (savedFloatingWindows is { Count: > 0 })
            {
                foreach (DockFloatingWindowDto winDto in savedFloatingWindows)
                {
                    if (winDto?.Content is null)
                        continue;

                    DocumentDock? winFirstDoc = null;
                    ToolDock? winFirstTool = null;
                    IDockable? winContent = BuildNode(winDto.Content, pool, usedIds, ref winFirstDoc, ref winFirstTool, isRootContent: true);
                    if (winContent is null)
                        continue;

                    IRootDock winRoot = CreateRootDock();
                    winRoot.Id = GenerateUniqueDockId("FloatingRoot");
                    winRoot.IsCollapsable = false;
                    winRoot.ActiveDockable = winContent;
                    winRoot.DefaultDockable = winContent;
                    winRoot.VisibleDockables = CreateList<IDockable>(winContent);

                    IDockWindow dockWin = CreateDockWindow();
                    dockWin.Id = nameof(IDockWindow);
                    dockWin.Title = !string.IsNullOrWhiteSpace(winDto.Title)
                        ? winDto.Title
                        : ResolveFloatingWindowTitle(winContent);
                    dockWin.X = double.IsFinite(winDto.X) ? winDto.X : 120.0;
                    dockWin.Y = double.IsFinite(winDto.Y) ? winDto.Y : 120.0;
                    dockWin.Width = double.IsFinite(winDto.Width) && winDto.Width >= 120.0 ? winDto.Width : 420.0;
                    dockWin.Height = double.IsFinite(winDto.Height) && winDto.Height >= 100.0 ? winDto.Height : 360.0;
                    dockWin.Topmost = false;
                    dockWin.Layout = winRoot;
                    winRoot.Window = dockWin;

                    restoredWindows.Add(dockWin);
                }
            }

            if (usedIds.Count == 0 && (savedClosed is null || savedClosed.Count == 0))
                return null;

            if (built is null)
            {
                built = new ProportionalDock
                {
                    Id = "MainSplitDock",
                    Orientation = Orientation.Horizontal,
                    IsCollapsable = false,
                    VisibleDockables = CreateList<IDockable>()
                };
            }

            // Keep panels explicitly closed by the user closed; auto-attach genuinely new panels missing from older layout files.
            foreach ((string id, IDockable panel) in pool)
            {
                if (usedIds.Contains(id))
                    continue;

                // Introduce newly added documents into older named plans without stealing focus.
                // An explicitly closed document in a newer session still stays closed.
                bool newBuiltInDocument = (id == "CurrentMeasurementsDoc" || id == "TrajectoryDoc") &&
                    (savedClosed is null || !savedClosed.Contains(id));
                if ((!attachUnlistedPanels && !newBuiltInDocument) || (savedClosed is not null && savedClosed.Contains(id)))
                {
                    _closedPanelIds.Add(id);
                    panel.Factory = this;
                    if (savedTree.ClosedPinnedEdges is not null &&
                        savedTree.ClosedPinnedEdges.TryGetValue(id, out string? savedEdgeName) &&
                        Enum.TryParse(savedEdgeName, ignoreCase: true, out Alignment savedEdge) &&
                        savedEdge != Alignment.Unset)
                    {
                        _closedPinnedAnchors[id] = new ClosedPinnedAnchor(savedEdge, int.MaxValue, null);
                    }
                    continue;
                }

                if (IsWorkspaceDocument(panel))
                {
                    firstDocDock ??= EnsureCenterDocumentDockInBuiltTree(built);
                    firstDocDock.VisibleDockables ??= CreateList<IDockable>();
                    firstDocDock.VisibleDockables.Add(panel);
                    firstDocDock.ActiveDockable ??= panel;
                }
                else if (firstToolDock is not null)
                {
                    firstToolDock.VisibleDockables ??= CreateList<IDockable>();
                    firstToolDock.VisibleDockables.Add(panel);
                }
                else if (built is IProportionalDock rootProp)
                {
                    var fallbackToolDock = CreateRestoredToolDock(panel, anchor: null);
                    rootProp.VisibleDockables ??= CreateList<IDockable>();
                    if (rootProp.VisibleDockables.Count > 0)
                        rootProp.VisibleDockables.Add(new ProportionalDockSplitter());
                    rootProp.VisibleDockables.Add(fallbackToolDock);
                    firstToolDock ??= fallbackToolDock;
                }
            }

            IRootDock root = WrapRoot(built);
            if (topPinned.Count > 0)
            {
                // Migrate legacy TopPinnedIds into BottomPinnedDockables: top Auto-Hide strip is forbidden.
                foreach (IDockable item in topPinned)
                {
                    if (!bottomPinned.Any(b => IsSameDockable(b, item)))
                        bottomPinned.Add(item);
                }
            }

            if (leftPinned.Count > 0)
                root.LeftPinnedDockables = CreateList<IDockable>(leftPinned.ToArray());
            if (rightPinned.Count > 0)
                root.RightPinnedDockables = CreateList<IDockable>(rightPinned.ToArray());
            if (bottomPinned.Count > 0)
                root.BottomPinnedDockables = CreateList<IDockable>(bottomPinned.ToArray());

            if (restoredWindows.Count > 0)
            {
                root.Windows = CreateList<IDockWindow>(restoredWindows.ToArray());
                foreach (IDockWindow win in restoredWindows)
                {
                    win.Owner = root;
                    if (win.Layout is not null)
                    {
                        RestoreFloatingPanelsOriginalOwners(root, win.Layout);
                    }
                }
            }

            SyncGeneratedDockIdCounter(root);
            return root;
        }
        catch
        {
            return null;
        }
    }

    public bool IsPanelOpen(string panelId)
    {
        if (!_panels.TryGetValue(panelId, out IDockable? panel))
            return false;

        if (_mainRootDock is null)
            return !_closedPanelIds.Contains(panelId);

        return IsPanelAttachedToWorkspace(panel);
    }

    public bool SetPanelOpen(string panelId, bool isOpen)
    {
        if (!_panels.TryGetValue(panelId, out IDockable? panel))
            return false;

        bool currentlyOpen = IsPanelOpen(panelId);
        if (isOpen == currentlyOpen)
            return true;

        if (isOpen)
            return ReopenPanel(panel, notify: true);

        CloseDockable(panel);
        return true;
    }

    public void ShowAllClosedPanels()
    {
        if (_mainRootDock is null)
            return;

        string[] preferredOrder =
        [
            "SurveyTableDoc",
            "TrajectoryDoc",
            "LogChartDoc",
            "WitsmlProjectDoc",
            "EventLogDoc",
            "CurrentMeasurementsDoc",
            "UsoControlTool",
            "OscilloscopeDoc",
            "SpectrumDoc",
            "SyncCorrelationDoc",
            "CorrelationDoc",
            "InclinometryTool",
            "VectorsTool",
            "ToolfaceTool"
        ];

        bool anyOpened = false;
        foreach (string id in preferredOrder)
        {
            if (!IsPanelOpen(id) && _panels.TryGetValue(id, out IDockable? panel))
            {
                if (ReopenPanel(panel, notify: false))
                    anyOpened = true;
            }
        }

        if (anyOpened)
        {
            PanelsStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool TryActivatePanel(string panelId)
    {
        if (!_panels.TryGetValue(panelId, out IDockable? dockable))
            return false;

        if (!IsPanelOpen(panelId))
        {
            return ReopenPanel(dockable, notify: true);
        }

        if (IsPanelPinned(dockable))
        {
            PinDockable(dockable);
            return true;
        }

        SetActiveDockable(dockable);
        if (dockable.Owner is IDock owner)
        {
            owner.ActiveDockable = dockable;
        }

        if (IsFloatingInWindow(dockable) &&
            FindRoot(dockable, _ => true)?.Window?.Host is Avalonia.Controls.Window hostWin)
        {
            hostWin.Activate();
        }
        return true;
    }

    private bool ReopenPanel(IDockable dockable, bool notify)
    {
        if (_mainRootDock is null)
            return false;

        if (!string.IsNullOrEmpty(dockable.Id) &&
            _closedPinnedAnchors.TryGetValue(dockable.Id, out ClosedPinnedAnchor? pinnedAnchor))
        {
            return ReopenAsPinnedPanel(dockable, pinnedAnchor, notify);
        }

        SyncTreeProportionsFromVisibleBounds(_mainRootDock);
        bool restored = false;

        if (IsWorkspaceDocument(dockable))
        {
            restored = RestoreDocumentToCenterDock(dockable);
        }
        else if (!string.IsNullOrEmpty(dockable.Id) &&
            _lastDockedAnchors.TryGetValue(dockable.Id, out LastDockAnchor? anchor))
        {
            IToolDock? liveToolDock = FindInTreeStrict<IToolDock>(_mainRootDock, anchor.ToolDockRef as IToolDock, anchor.ToolDockId);
            if (liveToolDock is not null &&
                (liveToolDock.VisibleDockables is null || liveToolDock.VisibleDockables.Count == 0) &&
                liveToolDock.IsCollapsable)
            {
                CollapseDock(liveToolDock);
                liveToolDock = null;
            }

            if (liveToolDock is not null)
            {
                liveToolDock.VisibleDockables ??= CreateList<IDockable>();
                int insertIndex = Math.Clamp(anchor.IndexInToolDock, 0, liveToolDock.VisibleDockables.Count);
                InitDockable(dockable, liveToolDock);
                liveToolDock.VisibleDockables.Insert(insertIndex, dockable);
                liveToolDock.ActiveDockable = dockable;
                restored = true;
            }
            else if (anchor.Ancestors.Count > 0)
            {
                restored = RestoreIntoCollapsedHierarchy(dockable, anchor);
            }
        }

        if (!restored)
        {
            restored = RestorePanelToDefaultSlot(dockable);
        }

        if (!restored)
        {
            IToolDock? fallbackToolDock = FindFirstInTree<IToolDock>(_mainRootDock);
            if (fallbackToolDock is not null)
            {
                fallbackToolDock.VisibleDockables ??= CreateList<IDockable>();
                InitDockable(dockable, fallbackToolDock);
                fallbackToolDock.VisibleDockables.Add(dockable);
                fallbackToolDock.ActiveDockable = dockable;
                restored = true;
            }
            else if (_mainRootDock.VisibleDockables?.OfType<IProportionalDock>().FirstOrDefault() is { } rootSplit)
            {
                var newToolDock = CreateRestoredToolDock(dockable, anchor: null);
                InsertIntoProportionalDock(rootSplit, newToolDock, slot: null);
                restored = true;
            }
        }

        if (!restored)
            return false;

        if (!string.IsNullOrEmpty(dockable.Id))
        {
            _closedPanelIds.Remove(dockable.Id);
            _lastDockedAnchors.Remove(dockable.Id);
        }
        dockable.OriginalOwner = null;

        OnDockableAdded(dockable);
        OnDockableDocked(dockable, DockOperation.Fill);
        SetActiveDockable(dockable);
        SetFocusedDockable(_mainRootDock, dockable);

        if (notify)
        {
            PanelsStateChanged?.Invoke(this, EventArgs.Empty);
        }
        return true;
    }

    private bool ReopenAsPinnedPanel(IDockable dockable, ClosedPinnedAnchor pinnedAnchor, bool notify)
    {
        if (_mainRootDock is null)
            return false;

        Alignment edge = NormalizeAllowedPinEdge(pinnedAnchor.Edge, dockable);

        InitDockable(dockable, _mainRootDock);
        dockable.Owner = _mainRootDock;
        dockable.Factory = this;
        dockable.OriginalOwner = ResolveRestoredPinnedOriginalOwner(pinnedAnchor, edge);

        InsertIntoPinnedCollection(_mainRootDock, edge, dockable, pinnedAnchor.Index);

        if (!string.IsNullOrEmpty(dockable.Id))
        {
            _closedPanelIds.Remove(dockable.Id);
            _closedPinnedAnchors.Remove(dockable.Id);
        }

        // Keep Auto-Hide collapsed (edge header visible only) and preserve _lastDockedAnchors for future unpinning.
        OnDockableAdded(dockable);

        if (notify)
        {
            PanelsStateChanged?.Invoke(this, EventArgs.Empty);
        }
        return true;
    }

    private IDockable ResolveRestoredPinnedOriginalOwner(ClosedPinnedAnchor anchor, Alignment edge)
    {
        if (anchor.OriginalOwner is IToolDock originalToolDock &&
            originalToolDock.Alignment != Alignment.Unset)
        {
            return originalToolDock;
        }

        return new ToolDock
        {
            Id = string.Empty,
            Alignment = edge,
            Factory = this
        };
    }

    private bool RestorePanelToDefaultSlot(IDockable dockable)
    {
        if (_mainRootDock is null || string.IsNullOrEmpty(dockable.Id))
            return false;

        if (IsWorkspaceDocument(dockable))
        {
            return RestoreDocumentToCenterDock(dockable);
        }

        IProportionalDock? mainSplit = FindInTree<IProportionalDock>(_mainRootDock, null, "MainSplitDock")
            ?? _mainRootDock.VisibleDockables?.OfType<IProportionalDock>().FirstOrDefault();

        switch (dockable.Id)
        {
            case "UsoControlTool":
                return AttachOrInsertToolDock(
                    dockable,
                    dockId: "LeftToolDock",
                    alignment: Alignment.Left,
                    proportion: 0.20,
                    parentContainer: mainSplit,
                    logicalIndex: 0,
                    prevSiblingId: null,
                    nextSiblingId: "CenterDock");

            case "ToolfaceTool":
            {
                IProportionalDock? rightSplit = EnsureRightSplitDock(mainSplit);
                return AttachOrInsertToolDock(
                    dockable,
                    dockId: "RightToolDock",
                    alignment: Alignment.Right,
                    proportion: 0.54,
                    parentContainer: rightSplit ?? mainSplit,
                    logicalIndex: rightSplit is not null ? 0 : int.MaxValue,
                    prevSiblingId: rightSplit is not null ? null : "CenterDock",
                    nextSiblingId: rightSplit is not null ? "RightBottomToolDock" : null);
            }

            case "InclinometryTool":
            {
                IProportionalDock? rightSplit = EnsureRightSplitDock(mainSplit);
                return AttachOrInsertToolDock(
                    dockable,
                    dockId: "RightBottomToolDock",
                    alignment: Alignment.Right,
                    proportion: 0.46,
                    parentContainer: rightSplit ?? mainSplit,
                    logicalIndex: int.MaxValue,
                    prevSiblingId: rightSplit is not null ? "RightToolDock" : "CenterDock",
                    nextSiblingId: null);
            }

            case "OscilloscopeDoc":
            {
                IProportionalDock? centerDock = EnsureCenterDock(mainSplit);
                IProportionalDock? bottomZone = EnsureBottomZoneSplit(centerDock);
                return AttachOrInsertToolDock(
                    dockable,
                    dockId: "OscilloscopeDock",
                    alignment: Alignment.Bottom,
                    proportion: 0.45,
                    parentContainer: bottomZone ?? centerDock,
                    logicalIndex: bottomZone is not null ? 0 : int.MaxValue,
                    prevSiblingId: bottomZone is not null ? null : "CenterDocumentDock",
                    nextSiblingId: bottomZone is not null ? "AnalyticsSplitDock" : null);
            }

            case "SpectrumDoc":
            case "SyncCorrelationDoc":
            case "CorrelationDoc":
            {
                IProportionalDock? centerDock = EnsureCenterDock(mainSplit);
                IProportionalDock? bottomZone = EnsureBottomZoneSplit(centerDock);
                IProportionalDock? analyticsSplit = EnsureAnalyticsSplitDock(bottomZone ?? centerDock);
                if (dockable.Id == "CorrelationDoc" &&
                    FindInTree<IToolDock>(_mainRootDock, null, "CorrelationDock") is null &&
                    FindInTree<IToolDock>(_mainRootDock, null, "SyncCorrelationDock") is { } existingSyncDock)
                {
                    existingSyncDock.VisibleDockables ??= CreateList<IDockable>();
                    InitDockable(dockable, existingSyncDock);
                    existingSyncDock.VisibleDockables.Add(dockable);
                    existingSyncDock.ActiveDockable = dockable;
                    return true;
                }

                (string dockId, double prop, int idx, string? prevId, string? nextId) = dockable.Id switch
                {
                    "SpectrumDoc" => ("SpectrumDock", 0.50, 0, (string?)null, "SyncCorrelationDock"),
                    "SyncCorrelationDoc" => ("SyncCorrelationDock", 0.50, 1, "SpectrumDock", "CorrelationDock"),
                    _ => ("CorrelationDock", 0.34, 2, "SyncCorrelationDock", (string?)null)
                };
                return AttachOrInsertToolDock(
                    dockable,
                    dockId: dockId,
                    alignment: Alignment.Bottom,
                    proportion: prop,
                    parentContainer: analyticsSplit,
                    logicalIndex: idx,
                    prevSiblingId: prevId,
                    nextSiblingId: nextId);
            }

            case "VectorsTool":
            {
                IToolDock? existingBottom = FindInTree<IToolDock>(_mainRootDock, null, "BottomToolDock")
                    ?? FindInTree<IToolDock>(_mainRootDock, null, "SyncCorrelationDock");
                if (existingBottom is not null)
                {
                    existingBottom.VisibleDockables ??= CreateList<IDockable>();
                    existingBottom.VisibleDockables.Add(dockable);
                    existingBottom.ActiveDockable = dockable;
                    InitDockable(dockable, existingBottom);
                    return true;
                }

                IProportionalDock? centerDock = EnsureCenterDock(mainSplit);
                return AttachOrInsertToolDock(
                    dockable,
                    dockId: "BottomToolDock",
                    alignment: Alignment.Bottom,
                    proportion: 0.30,
                    parentContainer: centerDock,
                    logicalIndex: int.MaxValue,
                    prevSiblingId: "CenterDocumentDock",
                    nextSiblingId: null);
            }

            default:
                return false;
        }
    }

    private static int ResolveLastDockTabIndex(IDockable panel, IDock dock, LastDockAnchor anchor)
    {
        var tabs = dock.VisibleDockables!;
        if (anchor.TabOrderIds is { } originalOrder && panel.Id is { } panelId &&
            originalOrder.IndexOf(panelId) is int position && position >= 0)
        {
            int afterPredecessor = -1;
            for (int i = 0; i < tabs.Count; i++)
            {
                int siblingPosition = originalOrder.IndexOf(tabs[i].Id ?? string.Empty);
                if (siblingPosition > position)
                    return i;
                if (siblingPosition >= 0)
                    afterPredecessor = i + 1;
            }
            if (afterPredecessor >= 0)
                return afterPredecessor;
        }
        return Math.Clamp(anchor.IndexInToolDock, 0, tabs.Count);
    }

    private bool RestoreFloatingDocument(IDockable dockable, LastDockAnchor? anchor)
    {
        if (_mainRootDock is null)
            return false;

        if (anchor is not null)
        {
            if (FindInTreeStrict<IDocumentDock>(_mainRootDock, anchor.ToolDockRef as IDocumentDock, anchor.ToolDockId) is { } docDock)
            {
                docDock.VisibleDockables ??= CreateList<IDockable>();
                InitDockable(dockable, docDock);
                docDock.VisibleDockables.Insert(ResolveLastDockTabIndex(dockable, docDock, anchor), dockable);
                docDock.ActiveDockable = dockable;
                return true;
            }
            if (RestoreIntoCollapsedHierarchy(dockable, anchor))
                return true;
        }

        return RestoreDocumentToCenterDock(dockable);
    }

    private bool RestoreDocumentToCenterDock(IDockable dockable)
    {
        if (_mainRootDock is null)
            return false;

        IDocumentDock? docDock = FindInTree<IDocumentDock>(_mainRootDock, null, "CenterDocumentDock")
            ?? FindFirstInTree<IDocumentDock>(_mainRootDock);

        if (docDock is null)
        {
            IProportionalDock? mainSplit = FindInTree<IProportionalDock>(_mainRootDock, null, "MainSplitDock")
                ?? _mainRootDock.VisibleDockables?.OfType<IProportionalDock>().FirstOrDefault();
            IProportionalDock? centerDock = EnsureCenterDock(mainSplit);
            if (centerDock is null)
                return false;

            var createdDocDock = new DocumentDock
            {
                Id = "CenterDocumentDock",
                Proportion = 0.54,
                IsCollapsable = false,
                CanCreateDocument = false,
                VisibleDockables = CreateList<IDockable>(dockable),
                ActiveDockable = dockable
            };

            var slot = new ProportionalSlotAnchor(
                ContainerId: centerDock.Id ?? "CenterDock",
                ContainerRef: centerDock,
                ContainerOrientation: centerDock.Orientation,
                ChildId: "CenterDocumentDock",
                ChildProportion: 0.54,
                ChildOrientation: Orientation.Horizontal,
                LogicalIndex: 0,
                PreviousSiblingId: null,
                NextSiblingId: "BottomZoneSplit");

            InsertIntoProportionalDock(centerDock, createdDocDock, slot);
            return true;
        }

        docDock.VisibleDockables ??= CreateList<IDockable>();
        if (FindIndexInList(docDock.VisibleDockables, dockable) < 0)
        {
            int targetIdx = ComputeCanonicalDocumentInsertIndex(docDock.VisibleDockables, dockable.Id);
            InitDockable(dockable, docDock);
            docDock.VisibleDockables.Insert(targetIdx, dockable);
        }
        else
        {
            InitDockable(dockable, docDock);
        }
        docDock.ActiveDockable = dockable;
        return true;
    }

    private static int ComputeCanonicalDocumentInsertIndex(IList<IDockable> existing, string? docId)
    {
        string[] order = ["SurveyTableDoc", "TrajectoryDoc", "LogChartDoc", "WitsmlProjectDoc", "EventLogDoc", "CurrentMeasurementsDoc"];
        int targetRank = Array.IndexOf(order, docId ?? string.Empty);
        if (targetRank < 0)
            return existing.Count;

        for (int i = 0; i < existing.Count; i++)
        {
            int rank = Array.IndexOf(order, existing[i].Id ?? string.Empty);
            if (rank >= 0 && rank > targetRank)
                return i;
        }

        return existing.Count;
    }

    private IProportionalDock? EnsureCenterDock(IProportionalDock? mainSplit)
    {
        if (_mainRootDock is null)
            return null;

        IProportionalDock? existing = FindInTree<IProportionalDock>(_mainRootDock, null, "CenterDock");
        if (existing is not null)
            return existing;

        if (mainSplit is null)
            return null;

        var centerDock = new ProportionalDock
        {
            Id = "CenterDock",
            Proportion = 0.56,
            Orientation = Orientation.Vertical,
            IsCollapsable = true,
            VisibleDockables = CreateList<IDockable>()
        };

        var slot = new ProportionalSlotAnchor(
            ContainerId: mainSplit.Id ?? "MainSplitDock",
            ContainerRef: mainSplit,
            ContainerOrientation: mainSplit.Orientation,
            ChildId: "CenterDock",
            ChildProportion: 0.56,
            ChildOrientation: Orientation.Vertical,
            LogicalIndex: 1,
            PreviousSiblingId: "LeftToolDock",
            NextSiblingId: "RightSplitDock");

        InsertIntoProportionalDock(mainSplit, centerDock, slot);
        return centerDock;
    }

    private IProportionalDock? EnsureRightSplitDock(IProportionalDock? mainSplit)
    {
        if (_mainRootDock is null)
            return null;

        IProportionalDock? existing = FindInTree<IProportionalDock>(_mainRootDock, null, "RightSplitDock");
        if (existing is not null)
            return existing;

        if (mainSplit is null)
            return null;

        var rightSplit = new ProportionalDock
        {
            Id = "RightSplitDock",
            Proportion = 0.24,
            Orientation = Orientation.Vertical,
            IsCollapsable = true,
            VisibleDockables = CreateList<IDockable>()
        };

        var slot = new ProportionalSlotAnchor(
            ContainerId: mainSplit.Id ?? "MainSplitDock",
            ContainerRef: mainSplit,
            ContainerOrientation: mainSplit.Orientation,
            ChildId: "RightSplitDock",
            ChildProportion: 0.24,
            ChildOrientation: Orientation.Vertical,
            LogicalIndex: int.MaxValue,
            PreviousSiblingId: "CenterDock",
            NextSiblingId: null);

        InsertIntoProportionalDock(mainSplit, rightSplit, slot);
        return rightSplit;
    }

    private IProportionalDock? EnsureBottomZoneSplit(IProportionalDock? centerDock)
    {
        if (_mainRootDock is null)
            return null;

        IProportionalDock? existing = FindInTree<IProportionalDock>(_mainRootDock, null, "BottomZoneSplit");
        if (existing is not null)
            return existing;

        if (centerDock is null)
            return null;

        var bottomZone = new ProportionalDock
        {
            Id = "BottomZoneSplit",
            Proportion = 0.46,
            Orientation = Orientation.Horizontal,
            IsCollapsable = true,
            VisibleDockables = CreateList<IDockable>()
        };

        var slot = new ProportionalSlotAnchor(
            ContainerId: centerDock.Id ?? "CenterDock",
            ContainerRef: centerDock,
            ContainerOrientation: centerDock.Orientation,
            ChildId: "BottomZoneSplit",
            ChildProportion: 0.46,
            ChildOrientation: Orientation.Horizontal,
            LogicalIndex: int.MaxValue,
            PreviousSiblingId: "CenterDocumentDock",
            NextSiblingId: null);

        InsertIntoProportionalDock(centerDock, bottomZone, slot);
        return bottomZone;
    }

    private IProportionalDock? EnsureAnalyticsSplitDock(IProportionalDock? parentDock)
    {
        if (_mainRootDock is null)
            return null;

        IProportionalDock? existing = FindInTree<IProportionalDock>(_mainRootDock, null, "AnalyticsSplitDock");
        if (existing is not null)
            return existing;

        if (parentDock is null)
            return null;

        var analyticsSplit = new ProportionalDock
        {
            Id = "AnalyticsSplitDock",
            Proportion = 0.55,
            Orientation = Orientation.Horizontal,
            IsCollapsable = true,
            VisibleDockables = CreateList<IDockable>()
        };

        var slot = new ProportionalSlotAnchor(
            ContainerId: parentDock.Id ?? "BottomZoneSplit",
            ContainerRef: parentDock,
            ContainerOrientation: parentDock.Orientation,
            ChildId: "AnalyticsSplitDock",
            ChildProportion: 0.55,
            ChildOrientation: Orientation.Horizontal,
            LogicalIndex: int.MaxValue,
            PreviousSiblingId: "OscilloscopeDock",
            NextSiblingId: "BottomToolDock");

        InsertIntoProportionalDock(parentDock, analyticsSplit, slot);
        return analyticsSplit;
    }

    private bool AttachOrInsertToolDock(
        IDockable dockable,
        string dockId,
        Alignment alignment,
        double proportion,
        IProportionalDock? parentContainer,
        int logicalIndex,
        string? prevSiblingId,
        string? nextSiblingId)
    {
        if (_mainRootDock is null)
            return false;

        IToolDock? existingDock = FindInTree<IToolDock>(_mainRootDock, null, dockId);
        if (existingDock is not null)
        {
            existingDock.VisibleDockables ??= CreateList<IDockable>();
            InitDockable(dockable, existingDock);
            existingDock.VisibleDockables.Add(dockable);
            existingDock.ActiveDockable = dockable;
            return true;
        }

        if (parentContainer is null)
            return false;

        var toolDock = new ToolDock
        {
            Id = dockId,
            Alignment = alignment,
            Proportion = proportion,
            IsCollapsable = true,
            VisibleDockables = CreateList<IDockable>(dockable),
            ActiveDockable = dockable
        };

        var slot = new ProportionalSlotAnchor(
            ContainerId: parentContainer.Id ?? string.Empty,
            ContainerRef: parentContainer,
            ContainerOrientation: parentContainer.Orientation,
            ChildId: dockId,
            ChildProportion: proportion,
            ChildOrientation: Orientation.Horizontal,
            LogicalIndex: logicalIndex,
            PreviousSiblingId: prevSiblingId,
            NextSiblingId: nextSiblingId);

        InsertIntoProportionalDock(parentContainer, toolDock, slot);
        return true;
    }

    private void SyncClosedPanelsAndNotify(IDockWindow? excludingWindow = null, bool forceNotify = false)
    {
        if (_mainRootDock is null)
            return;

        bool changed = false;
        foreach ((string id, IDockable panel) in _panels)
        {
            bool isOpen = IsPanelAttachedToWorkspace(panel, excludingWindow);
            if (isOpen)
            {
                if (_closedPanelIds.Remove(id))
                    changed = true;
            }
            else
            {
                if (_closedPanelIds.Add(id))
                    changed = true;
            }
        }

        if (changed || forceNotify)
        {
            PanelsStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool IsPanelAttachedToWorkspace(IDockable panel, IDockWindow? excludingWindow = null)
    {
        if (_mainRootDock is null)
            return false;

        if (ContainsReference(_mainRootDock, panel))
            return true;

        if (IsInPinnedCollections(_mainRootDock, panel))
        {
            return true;
        }

        if (_mainRootDock.Windows is not null)
        {
            foreach (IDockWindow win in _mainRootDock.Windows)
            {
                if (excludingWindow is not null && ReferenceEquals(win, excludingWindow))
                    continue;
                if (win.Layout is not null &&
                    (ContainsReference(win.Layout, panel) || IsInPinnedCollections(win.Layout, panel)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool IsPanelPinned(IDockable dockable)
        => FindPinnedRoot(dockable) is not null || IsDockablePinned(dockable);

    private IRootDock? FindPinnedRoot(IDockable dockable)
    {
        if (_mainRootDock is not null && IsInPinnedCollections(_mainRootDock, dockable))
            return _mainRootDock;

        if (_mainRootDock?.Windows is not null)
        {
            foreach (IDockWindow win in _mainRootDock.Windows)
            {
                if (win.Layout is { } winRoot && IsInPinnedCollections(winRoot, dockable))
                    return winRoot;
            }
        }

        return null;
    }

    private static bool IsInPinnedCollections(IRootDock? root, IDockable dockable)
    {
        if (root is null)
            return false;

        return FindIndexInList(root.LeftPinnedDockables, dockable) >= 0 ||
               FindIndexInList(root.RightPinnedDockables, dockable) >= 0 ||
               FindIndexInList(root.TopPinnedDockables, dockable) >= 0 ||
               FindIndexInList(root.BottomPinnedDockables, dockable) >= 0 ||
               FindIndexInList(root.PinnedDock?.VisibleDockables, dockable) >= 0;
    }

    private List<string>? CaptureClosedPanelIds(IRootDock root)
    {
        var closed = new List<string>();
        foreach ((string id, IDockable panel) in _panels)
        {
            bool inMain = ContainsReference(root, panel) ||
                          FindIndexInList(root.LeftPinnedDockables, panel) >= 0 ||
                          FindIndexInList(root.RightPinnedDockables, panel) >= 0 ||
                          FindIndexInList(root.TopPinnedDockables, panel) >= 0 ||
                          FindIndexInList(root.BottomPinnedDockables, panel) >= 0;
            if (!inMain && root.Windows is not null)
            {
                foreach (IDockWindow win in root.Windows)
                {
                    if (win.Layout is not null &&
                        (ContainsReference(win.Layout, panel) || IsInPinnedCollections(win.Layout, panel)))
                    {
                        inMain = true;
                        break;
                    }
                }
            }

            if (!inMain)
            {
                closed.Add(id);
            }
        }
        return closed.Count > 0 ? closed : null;
    }

    private Dictionary<string, string>? CaptureClosedPinnedEdges(List<string>? closedPanelIds)
    {
        if (closedPanelIds is null || closedPanelIds.Count == 0 || _closedPinnedAnchors.Count == 0)
            return null;

        var edges = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string id in closedPanelIds)
        {
            if (_closedPinnedAnchors.TryGetValue(id, out ClosedPinnedAnchor? anchor) &&
                anchor.Edge != Alignment.Unset)
            {
                edges[id] = anchor.Edge.ToString();
            }
        }
        return edges.Count > 0 ? edges : null;
    }

    private static bool ContainsReference(IDockable node, IDockable target)
    {
        if (ReferenceEquals(node, target))
            return true;

        if (node is IDock dock && dock.VisibleDockables is not null)
        {
            foreach (IDockable child in dock.VisibleDockables)
            {
                if (ContainsReference(child, target))
                    return true;
            }
        }

        return false;
    }

    private static void CollectLeafPanels(IDockable node, List<IDockable> output)
    {
        if (node is IProportionalDockSplitter)
            return;

        if (node is IDock dock)
        {
            if (dock.VisibleDockables is null)
                return;
            foreach (IDockable child in dock.VisibleDockables)
            {
                CollectLeafPanels(child, output);
            }
            return;
        }

        output.Add(node);
    }

    private void InitPinnedCollection(IRootDock root, IList<IDockable>? pinned, Alignment edge)
    {
        if (pinned is null)
            return;

        foreach (IDockable item in pinned)
        {
            if (item.Factory is null || item.Owner is null)
            {
                InitDockable(item, root);
            }

            if (item.OriginalOwner is null)
            {
                item.OriginalOwner = new ToolDock
                {
                    Id = string.Empty,
                    Alignment = edge,
                    Factory = this
                };
            }
        }
    }

    private bool TryUnpinDockable(IDockable dockable)
    {
        if (_mainRootDock is null)
            return false;

        IRootDock pinnedRoot = FindPinnedRoot(dockable) ?? _mainRootDock;
        IDockable? savedOriginalOwner = dockable.OriginalOwner;
        LastDockAnchor? anchor = null;
        if (!string.IsNullOrEmpty(dockable.Id))
        {
            _lastDockedAnchors.TryGetValue(dockable.Id, out anchor);
        }

        bool removedFromStrip = TryRemoveFromPinnedCollections(pinnedRoot, dockable, out Alignment pinnedEdge, out int removedIndex);
        bool removedFromPreview = ClosePinnedPreviewIfContains(pinnedRoot, dockable);
        if (!removedFromStrip && !removedFromPreview)
            return false;

        if (!removedFromStrip)
        {
            pinnedEdge = ResolvePinnedEdgeFallback(dockable);
            removedIndex = int.MaxValue;
        }

        SyncTreeProportionsFromVisibleBounds(_mainRootDock);
        bool restored = false;

        // 1. Prefer a live, non-empty original ToolDock (e.g. multi-tab BottomToolDock) still in the tree.
        //    When an in-session anchor exists, require strict reference match (or unique ID match after JSON restore)
        //    so a synthetic OriginalOwner stub can never falsely merge the panel into an unrelated ToolDock.
        IToolDock? liveToolDock = null;
        if (anchor is not null)
        {
            if (anchor.ToolDockRef is IToolDock originalToolDock)
            {
                if (ContainsReference(_mainRootDock, originalToolDock))
                {
                    liveToolDock = originalToolDock;
                }
            }
            else
            {
                liveToolDock = FindInTreeStrict<IToolDock>(_mainRootDock, null, anchor.ToolDockId);
            }
        }
        else if (savedOriginalOwner is IToolDock originalToolDock)
        {
            liveToolDock = FindInTreeStrict<IToolDock>(_mainRootDock, originalToolDock, originalToolDock.Id);
        }

        if (liveToolDock is not null &&
            (liveToolDock.VisibleDockables is null || liveToolDock.VisibleDockables.Count == 0) &&
            liveToolDock.IsCollapsable)
        {
            CollapseDock(liveToolDock);
            liveToolDock = null;
        }

        if (liveToolDock is not null)
        {
            liveToolDock.VisibleDockables ??= CreateList<IDockable>();
            if (FindIndexInList(liveToolDock.VisibleDockables, dockable) < 0)
            {
                int insertIndex = anchor is not null
                    ? Math.Clamp(anchor.IndexInToolDock, 0, liveToolDock.VisibleDockables.Count)
                    : liveToolDock.VisibleDockables.Count;
                InitDockable(dockable, liveToolDock);
                liveToolDock.VisibleDockables.Insert(insertIndex, dockable);
            }
            else
            {
                InitDockable(dockable, liveToolDock);
            }
            liveToolDock.ActiveDockable = dockable;
            restored = true;
        }
        else if (anchor is not null && anchor.Ancestors.Count > 0)
        {
            // 2. Recreate collapsed ToolDock / ProportionalDock hierarchy at its exact prior slot & proportion.
            restored = RestoreIntoCollapsedHierarchy(dockable, anchor);
        }

        if (!restored)
        {
            // 3. Restored-from-JSON panel without in-session anchor: dock to its edge using saved PinnedBounds proportion.
            restored = DockUnpinnedPanelToEdge(dockable, pinnedEdge);
        }

        if (!restored)
        {
            restored = RestorePanelToDefaultSlot(dockable);
        }

        if (!restored)
        {
            // Rollback safety net: keep the panel pinned so it can never disappear.
            InitDockable(dockable, pinnedRoot);
            dockable.Owner = pinnedRoot;
            dockable.Factory = this;
            dockable.OriginalOwner = savedOriginalOwner;
            InsertIntoPinnedCollection(pinnedRoot, pinnedEdge, dockable, removedIndex);
            return false;
        }

        dockable.OriginalOwner = null;
        if (!string.IsNullOrEmpty(dockable.Id))
        {
            _lastDockedAnchors.Remove(dockable.Id);
            _closedPinnedAnchors.Remove(dockable.Id);
            _closedPanelIds.Remove(dockable.Id);
        }

        OnDockableAdded(dockable);
        OnDockableDocked(dockable, DockOperation.Fill);
        SetActiveDockable(dockable);
        SetFocusedDockable(_mainRootDock, dockable);
        return true;
    }

    private bool DockUnpinnedPanelToEdge(IDockable dockable, Alignment edge)
    {
        if (_mainRootDock is null)
            return false;

        IProportionalDock? rootHorizontal = _mainRootDock.VisibleDockables?.OfType<IProportionalDock>().FirstOrDefault();
        IProportionalDock? verticalTarget = edge is Alignment.Top or Alignment.Bottom
            ? (FindInTree<IProportionalDock>(_mainRootDock, null, "CenterDock") ?? rootHorizontal)
            : rootHorizontal;

        if (verticalTarget is not null)
        {
            string dockId = edge switch
            {
                Alignment.Left => "LeftToolDock",
                Alignment.Right => "RightToolDock",
                Alignment.Bottom => "BottomToolDock",
                Alignment.Top => "TopToolDock",
                _ => GenerateUniqueDockId("ToolDock")
            };
            if (FindInTree<IToolDock>(_mainRootDock, null, dockId) is not null)
            {
                dockId = GenerateUniqueDockId("ToolDock");
            }
            double proportion = ResolveUnpinnedProportion(dockable, verticalTarget, edge);

            var toolDock = new ToolDock
            {
                Id = dockId,
                Alignment = edge,
                Proportion = proportion,
                IsCollapsable = true,
                VisibleDockables = CreateList<IDockable>(dockable),
                ActiveDockable = dockable
            };

            int logicalIndex = edge is Alignment.Left or Alignment.Top ? 0 : int.MaxValue;
            var edgeSlot = new ProportionalSlotAnchor(
                ContainerId: verticalTarget.Id ?? string.Empty,
                ContainerRef: verticalTarget,
                ContainerOrientation: verticalTarget.Orientation,
                ChildId: dockId,
                ChildProportion: proportion,
                ChildOrientation: Orientation.Horizontal,
                LogicalIndex: logicalIndex,
                PreviousSiblingId: null,
                NextSiblingId: null);

            InsertIntoProportionalDock(verticalTarget, toolDock, edgeSlot);
            return true;
        }

        IToolDock? fallback = FindFirstInTree<IToolDock>(_mainRootDock);
        if (fallback is null)
            return false;

        fallback.VisibleDockables ??= CreateList<IDockable>();
        fallback.VisibleDockables.Add(dockable);
        fallback.ActiveDockable = dockable;
        InitDockable(dockable, fallback);
        return true;
    }

    private bool TryRemoveFromPinnedCollections(IRootDock root, IDockable dockable, out Alignment edge, out int removedIndex)
    {
        Alignment[] edges = [Alignment.Left, Alignment.Right, Alignment.Top, Alignment.Bottom];
        foreach (Alignment candidate in edges)
        {
            IList<IDockable>? list = GetPinnedCollection(root, candidate);
            int idx = FindIndexInList(list, dockable);
            if (idx >= 0 && list is not null)
            {
                list.RemoveAt(idx);
                var remaining = new List<IDockable>(list.Count);
                foreach (IDockable item in list)
                {
                    if (!IsSameDockable(item, dockable))
                        remaining.Add(item);
                }

                // Reassign a fresh observable collection so RootDock/ToolPinnedControl updates immediately in all Dock themes.
                SetPinnedCollection(root, candidate, CreateList<IDockable>(remaining.ToArray()));
                edge = candidate;
                removedIndex = idx;
                return true;
            }
        }

        edge = Alignment.Left;
        removedIndex = 0;
        return false;
    }

    private void InsertIntoPinnedCollection(IRootDock root, Alignment edge, IDockable dockable, int targetIndex)
    {
        edge = NormalizeAllowedPinEdge(edge, dockable);
        IList<IDockable>? existing = GetPinnedCollection(root, edge);
        var items = new List<IDockable>((existing?.Count ?? 0) + 1);
        if (existing is not null)
        {
            foreach (IDockable item in existing)
            {
                if (!IsSameDockable(item, dockable))
                    items.Add(item);
            }
        }

        int insertIndex = Math.Clamp(targetIndex, 0, items.Count);
        items.Insert(insertIndex, dockable);

        // Assign a fresh observable collection so RootDock fires PropertyChanged and ToolPinnedControl renders the header immediately.
        SetPinnedCollection(root, edge, CreateList<IDockable>(items.ToArray()));
    }

    private static IList<IDockable>? GetPinnedCollection(IRootDock root, Alignment edge)
        => edge switch
        {
            Alignment.Left => root.LeftPinnedDockables,
            Alignment.Right => root.RightPinnedDockables,
            Alignment.Top => root.TopPinnedDockables,
            Alignment.Bottom => root.BottomPinnedDockables,
            _ => root.BottomPinnedDockables
        };

    private static void SetPinnedCollection(IRootDock root, Alignment edge, IList<IDockable> collection)
    {
        switch (edge)
        {
            case Alignment.Left:
                root.LeftPinnedDockables = collection;
                break;
            case Alignment.Right:
                root.RightPinnedDockables = collection;
                break;
            default:
                // Alignment.Bottom (and any legacy Top/Unset) always maps to BottomPinnedDockables.
                root.BottomPinnedDockables = collection;
                break;
        }
    }

    private static bool ClosePinnedPreviewIfContains(IRootDock root, IDockable dockable)
    {
        if (root.PinnedDock is not { } previewDock)
            return false;

        bool removed = false;
        if (previewDock.VisibleDockables is not null)
        {
            for (int i = previewDock.VisibleDockables.Count - 1; i >= 0; i--)
            {
                if (IsSameDockable(previewDock.VisibleDockables[i], dockable))
                {
                    previewDock.VisibleDockables.RemoveAt(i);
                    removed = true;
                }
            }
        }

        if (!removed &&
            previewDock.ActiveDockable is not null &&
            IsSameDockable(previewDock.ActiveDockable, dockable))
        {
            removed = true;
        }

        if (!removed)
            return false;

        bool isEmpty = previewDock.VisibleDockables is null || previewDock.VisibleDockables.Count == 0;
        if (isEmpty)
        {
            previewDock.ActiveDockable = null;
            root.PinnedDock = null;
        }
        else if (previewDock.ActiveDockable is not null && IsSameDockable(previewDock.ActiveDockable, dockable))
        {
            previewDock.ActiveDockable = previewDock.VisibleDockables![0];
        }

        return true;
    }

    /// <summary>
    /// Strict geometric Auto-Hide zone resolver (ONLY Left / Right / Bottom — Top is strictly forbidden):
    /// Determines the pin edge FIRST from the panel's live column position relative to the central
    /// DocumentDock (CenterDocumentDock / CenterDock) inside the outermost Horizontal workspace split,
    /// overriding any stale ToolDock.Alignment left over after dragging or splitting panels.
    /// Any panel inside the central column (below, above, or split beside CenterDocumentDock) ALWAYS pins to Bottom.
    /// </summary>
    private Alignment ResolvePinEdgeForDock(IToolDock? sourceToolDock, IDockable dockable)
    {
        if (_mainRootDock is not null && sourceToolDock is not null)
        {
            Alignment zoneEdge = ResolveZonePinEdge(_mainRootDock, sourceToolDock);
            if (zoneEdge != Alignment.Unset)
                return NormalizeAllowedPinEdge(zoneEdge, dockable);
        }

        if (sourceToolDock is not null && sourceToolDock.Alignment != Alignment.Unset)
            return NormalizeAllowedPinEdge(sourceToolDock.Alignment, dockable);

        return DefaultPinEdgeForPanel(dockable);
    }

    private static Alignment NormalizeAllowedPinEdge(Alignment edge, IDockable? dockable)
        => edge switch
        {
            Alignment.Left => Alignment.Left,
            Alignment.Right => Alignment.Right,
            Alignment.Bottom => Alignment.Bottom,
            Alignment.Top => Alignment.Bottom,
            _ => DefaultPinEdgeForPanel(dockable)
        };

    private static Alignment DefaultPinEdgeForPanel(IDockable? dockable)
        => dockable?.Id switch
        {
            "UsoControlTool" => Alignment.Left,
            "ToolfaceTool" or "InclinometryTool" => Alignment.Right,
            "OscilloscopeDoc" or "SpectrumDoc" or "SyncCorrelationDoc" or "CorrelationDoc" or "VectorsTool" => Alignment.Bottom,
            _ => Alignment.Bottom
        };

    private static Alignment ResolveZonePinEdge(IRootDock root, IDock targetDock)
    {
        IDock? centerAnchor = FindInTree<IDocumentDock>(root, null, "CenterDocumentDock");
        centerAnchor ??= FindFirstInTree<IDocumentDock>(root);
        centerAnchor ??= FindInTree<IProportionalDock>(root, null, "CenterDock");

        if (centerAnchor is not null)
        {
            IProportionalDock? horizontalSplit = FindOutermostHorizontalSplitContaining(root, centerAnchor);
            if (horizontalSplit is not null)
            {
                List<IDock> columns = GetNonSplitterChildren(horizontalSplit);
                int centerColIdx = -1;
                int targetColIdx = -1;

                for (int i = 0; i < columns.Count; i++)
                {
                    if (centerColIdx < 0 && ContainsReference(columns[i], centerAnchor))
                        centerColIdx = i;
                    if (targetColIdx < 0 && ContainsReference(columns[i], targetDock))
                        targetColIdx = i;
                }

                if (centerColIdx >= 0)
                {
                    if (targetColIdx < 0)
                    {
                        // targetDock is outside the horizontal column split (e.g. full-width panel above/below MainSplitDock).
                        // Top Auto-Hide strip is forbidden -> strictly Bottom.
                        return Alignment.Bottom;
                    }

                    // Strictly left of the central workspace column -> Left Auto-Hide strip
                    if (targetColIdx < centerColIdx)
                        return Alignment.Left;

                    // Strictly right of the central workspace column -> Right Auto-Hide strip
                    if (targetColIdx > centerColIdx)
                        return Alignment.Right;

                    // Same column as CenterDocumentDock (below, above, or split horizontally inside CenterDock) -> strictly Bottom!
                    return Alignment.Bottom;
                }
            }

            // No horizontal split around centerAnchor (single-column workspace) -> strictly Bottom (never Top/Left).
            return Alignment.Bottom;
        }

        return Alignment.Unset;
    }

    private static IProportionalDock? FindOutermostHorizontalSplitContaining(IDockable? node, IDock anchor)
    {
        if (node is null || !ContainsReference(node, anchor))
            return null;

        if (node is IProportionalDock prop && prop.Orientation == Orientation.Horizontal)
            return prop;

        if (node is IDock dock && dock.VisibleDockables is not null)
        {
            foreach (IDockable child in dock.VisibleDockables)
            {
                if (child is IProportionalDockSplitter)
                    continue;
                IProportionalDock? hit = FindOutermostHorizontalSplitContaining(child, anchor);
                if (hit is not null)
                    return hit;
            }
        }

        return null;
    }

    private Alignment ResolvePinnedEdgeFallback(IDockable dockable)
    {
        if (dockable.OriginalOwner is IToolDock originalToolDock && originalToolDock.Alignment != Alignment.Unset)
            return NormalizeAllowedPinEdge(originalToolDock.Alignment, dockable);

        if (dockable.Owner is IToolDock ownerToolDock && ownerToolDock.Alignment != Alignment.Unset)
            return NormalizeAllowedPinEdge(ownerToolDock.Alignment, dockable);

        return ResolvePinEdgeForDock(null, dockable);
    }

    private static int FindIndexInList(IList<IDockable>? list, IDockable target)
    {
        if (list is null)
            return -1;

        for (int i = 0; i < list.Count; i++)
        {
            if (IsSameDockable(list[i], target))
                return i;
        }
        return -1;
    }

    private static bool IsSameDockable(IDockable a, IDockable b)
        => ReferenceEquals(a, b) ||
           (!string.IsNullOrEmpty(a.Id) &&
            !string.IsNullOrEmpty(b.Id) &&
            string.Equals(a.Id, b.Id, StringComparison.Ordinal));

    private static List<string>? CapturePinnedIds(IList<IDockable>? pinned)
    {
        if (pinned is null || pinned.Count == 0)
            return null;

        var ids = new List<string>(pinned.Count);
        foreach (IDockable item in pinned)
        {
            if (!string.IsNullOrEmpty(item.Id))
                ids.Add(item.Id);
        }
        return ids.Count > 0 ? ids : null;
    }

    private static List<IDockable> ResolvePinnedPanels(
        List<string>? ids,
        Dictionary<string, IDockable> pool,
        HashSet<string> usedIds)
    {
        var items = new List<IDockable>();
        if (ids is null || ids.Count == 0)
            return items;

        foreach (string id in ids)
        {
            if (!string.IsNullOrEmpty(id) &&
                !usedIds.Contains(id) &&
                pool.TryGetValue(id, out IDockable? panel))
            {
                usedIds.Add(id);
                items.Add(panel);
            }
        }
        return items;
    }

    private Dictionary<string, DockPinnedBoundsDto>? CaptureAllPinnedBounds(IRootDock root)
    {
        var result = new Dictionary<string, DockPinnedBoundsDto>(StringComparer.Ordinal);

        void Collect(IDockable panel, bool isPinned)
        {
            if (string.IsNullOrEmpty(panel.Id) || result.ContainsKey(panel.Id))
                return;

            double x = double.NaN, y = double.NaN, w = double.NaN, h = double.NaN;

            // If currently previewing in PinnedDock, prefer its live visible size so mid-resize changes are captured.
            if (root.PinnedDock is { VisibleDockables: not null } previewDock &&
                previewDock.VisibleDockables.Contains(panel))
            {
                previewDock.GetVisibleBounds(out x, out y, out w, out h);
                if (!IsValidBoundsSize(w, h))
                    previewDock.GetPinnedBounds(out x, out y, out w, out h);
            }

            if (!IsValidBoundsSize(w, h))
            {
                panel.GetPinnedBounds(out x, out y, out w, out h);
            }

            if (!IsValidBoundsSize(w, h) && isPinned)
            {
                panel.GetVisibleBounds(out x, out y, out w, out h);
            }

            if (IsValidBoundsSize(w, h))
            {
                result[panel.Id] = new DockPinnedBoundsDto
                {
                    X = double.IsFinite(x) ? Math.Round(x, 1) : 0.0,
                    Y = double.IsFinite(y) ? Math.Round(y, 1) : 0.0,
                    Width = Math.Round(w, 1),
                    Height = Math.Round(h, 1)
                };
            }
        }

        void CollectList(IList<IDockable>? list)
        {
            if (list is null) return;
            foreach (IDockable item in list)
                Collect(item, isPinned: true);
        }

        CollectList(root.LeftPinnedDockables);
        CollectList(root.RightPinnedDockables);
        CollectList(root.TopPinnedDockables);
        CollectList(root.BottomPinnedDockables);

        foreach (IDockable panel in _panels.Values)
        {
            Collect(panel, isPinned: false);
        }

        return result.Count > 0 ? result : null;
    }

    private static void ApplySavedPinnedBounds(
        Dictionary<string, DockPinnedBoundsDto>? savedBounds,
        Dictionary<string, IDockable> pool)
    {
        if (savedBounds is null || savedBounds.Count == 0)
            return;

        foreach ((string id, DockPinnedBoundsDto b) in savedBounds)
        {
            if (b is not null &&
                IsValidBoundsSize(b.Width, b.Height) &&
                pool.TryGetValue(id, out IDockable? panel))
            {
                panel.SetPinnedBounds(
                    double.IsFinite(b.X) ? b.X : 0.0,
                    double.IsFinite(b.Y) ? b.Y : 0.0,
                    b.Width,
                    b.Height);
            }
        }
    }

    private static double ResolveUnpinnedProportion(IDockable dockable, IProportionalDock targetContainer, Alignment edge)
    {
        dockable.GetPinnedBounds(out _, out _, out double pw, out double ph);
        targetContainer.GetVisibleBounds(out _, out _, out double cw, out double ch);

        if (edge is Alignment.Left or Alignment.Right &&
            IsValidBoundsSize(pw, ph) &&
            double.IsFinite(cw) && cw > 100.0)
        {
            return Math.Clamp(pw / cw, 0.12, 0.60);
        }

        if (edge is Alignment.Top or Alignment.Bottom &&
            IsValidBoundsSize(pw, ph) &&
            double.IsFinite(ch) && ch > 100.0)
        {
            return Math.Clamp(ph / ch, 0.12, 0.60);
        }

        return edge switch
        {
            Alignment.Left => 0.21,
            Alignment.Right => 0.23,
            Alignment.Bottom => 0.30,
            Alignment.Top => 0.30,
            _ => 0.25
        };
    }

    private static bool IsValidBoundsSize(double width, double height)
        => double.IsFinite(width) && width > 10.0 && double.IsFinite(height) && height > 10.0;

    private LastDockAnchor? CaptureLastDockAnchor(IDockable dockable, IDock sourceToolDock)
    {
        string dockIdPrefix = sourceToolDock is IDocumentDock ? "DocumentDock" : "ToolDock";
        EnsureUniqueDockId(sourceToolDock, dockIdPrefix);

        int indexInToolDock = 0;
        if (sourceToolDock.VisibleDockables is not null)
        {
            int idx = sourceToolDock.VisibleDockables.IndexOf(dockable);
            if (idx >= 0)
                indexInToolDock = idx;
        }

        double leafProportion = SanitizeProportion(sourceToolDock.Proportion);
        var ancestors = new List<ProportionalSlotAnchor>();
        var visited = new HashSet<IDock>();
        IDock current = sourceToolDock;
        while (visited.Add(current))
        {
            // Prefer walking the actual live _mainRootDock tree so stale .Owner pointers after SplitToDock
            // can never skip an intermediate ProportionalDock (e.g. a vertically split right column).
            IProportionalDock? parentProp = FindParentProportionalDock(_mainRootDock, current)
                ?? current.Owner as IProportionalDock;
            if (parentProp is null)
                break;

            if (!ReferenceEquals(current.Owner, parentProp))
            {
                current.Owner = parentProp;
            }

            EnsureUniqueDockId(parentProp, "SplitDock");

            List<IDock> siblings = GetNonSplitterChildren(parentProp);
            int logicalIdx = siblings.IndexOf(current);
            if (logicalIdx < 0)
                logicalIdx = 0;

            double[] effectiveProps = ComputeEffectiveSiblingProportions(parentProp, siblings);
            double currentEffectiveProp = logicalIdx < effectiveProps.Length
                ? effectiveProps[logicalIdx]
                : SanitizeProportion(current.Proportion);

            var siblingPropsByRef = new Dictionary<IDock, double>();
            var siblingPropsById = new Dictionary<string, double>(StringComparer.Ordinal);
            for (int i = 0; i < siblings.Count; i++)
            {
                IDock sib = siblings[i];
                if (ReferenceEquals(sib, current))
                    continue;

                EnsureUniqueDockId(sib, sib is IProportionalDock ? "SplitDock" : "ToolDock");
                double sibProp = i < effectiveProps.Length ? effectiveProps[i] : SanitizeProportion(sib.Proportion);
                if (IsValidProportion(sibProp))
                {
                    siblingPropsByRef[sib] = sibProp;
                    if (!string.IsNullOrEmpty(sib.Id))
                        siblingPropsById[sib.Id] = sibProp;
                }
            }

            IDock? prevRef = logicalIdx > 0 ? siblings[logicalIdx - 1] : null;
            IDock? nextRef = logicalIdx + 1 < siblings.Count ? siblings[logicalIdx + 1] : null;
            string? prevId = prevRef?.Id;
            string? nextId = nextRef?.Id;
            Orientation childOrientation = current is IProportionalDock childProp
                ? childProp.Orientation
                : Orientation.Horizontal;

            var slot = new ProportionalSlotAnchor(
                ContainerId: parentProp.Id ?? string.Empty,
                ContainerRef: parentProp,
                ContainerOrientation: parentProp.Orientation,
                ChildId: current.Id ?? string.Empty,
                ChildProportion: SanitizeProportion(currentEffectiveProp),
                ChildOrientation: childOrientation,
                LogicalIndex: logicalIdx,
                PreviousSiblingId: prevId,
                NextSiblingId: nextId,
                PreviousSiblingRef: prevRef,
                NextSiblingRef: nextRef,
                SiblingProportionsByRef: siblingPropsByRef,
                SiblingProportionsById: siblingPropsById);

            // If sibling(s) in parentProp were already pinned/floated/closed earlier (leaving current alone at 1.0),
            // recover current's true pre-collapse order and proportion from those saved sibling anchors.
            slot = EnrichSlotFromSavedSiblingAnchors(parentProp, current, slot);

            if (ReferenceEquals(current, sourceToolDock) && IsValidProportion(slot.ChildProportion))
            {
                leafProportion = slot.ChildProportion;
            }

            ancestors.Add(slot);
            current = parentProp;
        }

        return new LastDockAnchor(
            ToolDockId: sourceToolDock.Id ?? GenerateUniqueDockId(dockIdPrefix),
            ToolDockRef: sourceToolDock,
            Alignment: sourceToolDock is IToolDock tool ? tool.Alignment : Alignment.Unset,
            Proportion: leafProportion,
            IndexInToolDock: indexInToolDock,
            Ancestors: ancestors,
            TabOrderIds: sourceToolDock.VisibleDockables?.Select(tab => tab.Id).OfType<string>().Where(id => !string.IsNullOrEmpty(id)).ToList(),
            IsDocumentDock: sourceToolDock is IDocumentDock);
    }

    private ProportionalSlotAnchor EnrichSlotFromSavedSiblingAnchors(
        IProportionalDock parentProp,
        IDock current,
        ProportionalSlotAnchor captured)
    {
        if (string.IsNullOrEmpty(current.Id) || _lastDockedAnchors.Count == 0)
            return captured;

        string? prevId = captured.PreviousSiblingId;
        string? nextId = captured.NextSiblingId;
        IDock? prevRef = captured.PreviousSiblingRef;
        IDock? nextRef = captured.NextSiblingRef;
        int logicalIdx = captured.LogicalIndex;
        double childProp = captured.ChildProportion;
        Dictionary<string, double> sibPropsById = captured.SiblingProportionsById is not null
            ? new Dictionary<string, double>(captured.SiblingProportionsById, StringComparer.Ordinal)
            : new Dictionary<string, double>(StringComparer.Ordinal);
        bool enriched = false;

        foreach (LastDockAnchor otherAnchor in _lastDockedAnchors.Values)
        {
            foreach (ProportionalSlotAnchor otherSlot in otherAnchor.Ancestors)
            {
                bool sameContainer =
                    (otherSlot.ContainerRef is not null && ReferenceEquals(otherSlot.ContainerRef, parentProp)) ||
                    (!IsGenericDockId(parentProp.Id) &&
                     !IsGenericDockId(otherSlot.ContainerId) &&
                     string.Equals(otherSlot.ContainerId, parentProp.Id, StringComparison.Ordinal));
                if (!sameContainer)
                    continue;

                if (string.Equals(otherSlot.ChildId, current.Id, StringComparison.Ordinal))
                    continue;

                bool currentWasNext =
                    (otherSlot.NextSiblingRef is not null && ReferenceEquals(otherSlot.NextSiblingRef, current)) ||
                    (!IsGenericDockId(otherSlot.NextSiblingId) &&
                     string.Equals(otherSlot.NextSiblingId, current.Id, StringComparison.Ordinal));

                bool currentWasPrev =
                    (otherSlot.PreviousSiblingRef is not null && ReferenceEquals(otherSlot.PreviousSiblingRef, current)) ||
                    (!IsGenericDockId(otherSlot.PreviousSiblingId) &&
                     string.Equals(otherSlot.PreviousSiblingId, current.Id, StringComparison.Ordinal));

                if (!currentWasNext && !currentWasPrev)
                    continue;

                if (currentWasNext && string.IsNullOrEmpty(prevId) && !IsGenericDockId(otherSlot.ChildId))
                {
                    prevId = otherSlot.ChildId;
                    logicalIdx = Math.Max(logicalIdx, otherSlot.LogicalIndex + 1);
                    enriched = true;
                }

                if (currentWasPrev && string.IsNullOrEmpty(nextId) && !IsGenericDockId(otherSlot.ChildId))
                {
                    nextId = otherSlot.ChildId;
                    logicalIdx = Math.Min(logicalIdx, Math.Max(0, otherSlot.LogicalIndex));
                    enriched = true;
                }

                double savedCurrentProp = double.NaN;
                if (otherSlot.SiblingProportionsByRef is not null &&
                    otherSlot.SiblingProportionsByRef.TryGetValue(current, out double byRef))
                {
                    savedCurrentProp = byRef;
                }
                else if (otherSlot.SiblingProportionsById is not null &&
                         otherSlot.SiblingProportionsById.TryGetValue(current.Id, out double byId))
                {
                    savedCurrentProp = byId;
                }

                if (IsValidProportion(savedCurrentProp) && savedCurrentProp < 0.99 &&
                    (!IsValidProportion(childProp) || childProp > 0.95))
                {
                    childProp = savedCurrentProp;
                    enriched = true;
                }

                if (!IsGenericDockId(otherSlot.ChildId) &&
                    IsValidProportion(otherSlot.ChildProportion) &&
                    !sibPropsById.ContainsKey(otherSlot.ChildId))
                {
                    sibPropsById[otherSlot.ChildId] = otherSlot.ChildProportion;
                    enriched = true;
                }

                if (otherSlot.SiblingProportionsById is not null)
                {
                    foreach ((string sid, double sp) in otherSlot.SiblingProportionsById)
                    {
                        if (!string.Equals(sid, current.Id, StringComparison.Ordinal) &&
                            !IsGenericDockId(sid) &&
                            IsValidProportion(sp) &&
                            !sibPropsById.ContainsKey(sid))
                        {
                            sibPropsById[sid] = sp;
                            enriched = true;
                        }
                    }
                }
            }
        }

        if (!enriched)
            return captured;

        return captured with
        {
            ChildProportion = SanitizeProportion(childProp),
            LogicalIndex = logicalIdx,
            PreviousSiblingId = prevId,
            NextSiblingId = nextId,
            PreviousSiblingRef = prevRef,
            NextSiblingRef = nextRef,
            SiblingProportionsById = sibPropsById.Count > 0 ? sibPropsById : captured.SiblingProportionsById
        };
    }

    private Dictionary<string, DockLastAnchorDto>? CaptureLastDockedAnchors()
    {
        if (_lastDockedAnchors.Count == 0)
            return null;

        var result = new Dictionary<string, DockLastAnchorDto>(StringComparer.Ordinal);
        foreach ((string panelId, LastDockAnchor anchor) in _lastDockedAnchors)
        {
            if (string.IsNullOrEmpty(panelId))
                continue;

            var ancestorsDto = new List<DockSlotAnchorDto>(anchor.Ancestors.Count);
            foreach (ProportionalSlotAnchor slot in anchor.Ancestors)
            {
                Dictionary<string, double>? sibProps = null;
                if (slot.SiblingProportionsById is { Count: > 0 })
                {
                    sibProps = new Dictionary<string, double>(StringComparer.Ordinal);
                    foreach ((string sibId, double p) in slot.SiblingProportionsById)
                    {
                        if (!string.IsNullOrEmpty(sibId) && IsValidProportion(p))
                        {
                            sibProps[sibId] = Math.Round(p, 4);
                        }
                    }
                    if (sibProps.Count == 0)
                        sibProps = null;
                }

                ancestorsDto.Add(new DockSlotAnchorDto
                {
                    ContainerId = slot.ContainerId,
                    ContainerOrientation = slot.ContainerOrientation == Orientation.Vertical ? "Vertical" : "Horizontal",
                    ChildId = slot.ChildId,
                    ChildProportion = IsValidProportion(slot.ChildProportion) ? Math.Round(slot.ChildProportion, 4) : double.NaN,
                    ChildOrientation = slot.ChildOrientation == Orientation.Vertical ? "Vertical" : "Horizontal",
                    LogicalIndex = slot.LogicalIndex,
                    PreviousSiblingId = slot.PreviousSiblingId,
                    NextSiblingId = slot.NextSiblingId,
                    SiblingProportionsById = sibProps
                });
            }

            result[panelId] = new DockLastAnchorDto
            {
                ToolDockId = anchor.ToolDockId,
                Alignment = anchor.Alignment.ToString(),
                Proportion = IsValidProportion(anchor.Proportion) ? Math.Round(anchor.Proportion, 4) : double.NaN,
                IndexInToolDock = anchor.IndexInToolDock,
                TabOrderIds = anchor.TabOrderIds,
                IsDocumentDock = anchor.IsDocumentDock,
                Ancestors = ancestorsDto.Count > 0 ? ancestorsDto : null
            };
        }

        return result.Count > 0 ? result : null;
    }

    private void RestoreSavedLastDockedAnchors(Dictionary<string, DockLastAnchorDto>? savedAnchors)
    {
        if (savedAnchors is null || savedAnchors.Count == 0)
            return;

        foreach ((string panelId, DockLastAnchorDto dto) in savedAnchors)
        {
            if (string.IsNullOrEmpty(panelId) || dto is null)
                continue;

            Alignment alignment = Enum.TryParse(dto.Alignment, ignoreCase: true, out Alignment parsedAlign)
                ? parsedAlign
                : Alignment.Unset;

            var ancestors = new List<ProportionalSlotAnchor>();
            if (dto.Ancestors is { Count: > 0 })
            {
                foreach (DockSlotAnchorDto slotDto in dto.Ancestors)
                {
                    if (slotDto is null)
                        continue;

                    Orientation containerOrient = string.Equals(slotDto.ContainerOrientation, "Vertical", StringComparison.OrdinalIgnoreCase)
                        ? Orientation.Vertical
                        : Orientation.Horizontal;
                    Orientation childOrient = string.Equals(slotDto.ChildOrientation, "Vertical", StringComparison.OrdinalIgnoreCase)
                        ? Orientation.Vertical
                        : Orientation.Horizontal;

                    Dictionary<string, double>? sibProps = null;
                    if (slotDto.SiblingProportionsById is { Count: > 0 })
                    {
                        sibProps = new Dictionary<string, double>(StringComparer.Ordinal);
                        foreach ((string sibId, double p) in slotDto.SiblingProportionsById)
                        {
                            if (!string.IsNullOrEmpty(sibId) && IsValidProportion(p))
                                sibProps[sibId] = p;
                        }
                        if (sibProps.Count == 0)
                            sibProps = null;
                    }

                    ancestors.Add(new ProportionalSlotAnchor(
                        ContainerId: slotDto.ContainerId ?? string.Empty,
                        ContainerRef: null,
                        ContainerOrientation: containerOrient,
                        ChildId: slotDto.ChildId ?? string.Empty,
                        ChildProportion: SanitizeProportion(slotDto.ChildProportion),
                        ChildOrientation: childOrient,
                        LogicalIndex: Math.Max(0, slotDto.LogicalIndex),
                        PreviousSiblingId: slotDto.PreviousSiblingId,
                        NextSiblingId: slotDto.NextSiblingId,
                        PreviousSiblingRef: null,
                        NextSiblingRef: null,
                        SiblingProportionsByRef: null,
                        SiblingProportionsById: sibProps));
                }
            }

            _lastDockedAnchors[panelId] = new LastDockAnchor(
                ToolDockId: dto.ToolDockId ?? string.Empty,
                ToolDockRef: null,
                Alignment: alignment,
                Proportion: SanitizeProportion(dto.Proportion),
                IndexInToolDock: Math.Max(0, dto.IndexInToolDock),
                Ancestors: ancestors,
                TabOrderIds: dto.TabOrderIds,
                IsDocumentDock: dto.IsDocumentDock);
        }
    }

    private void RestoreFloatingPanelsOriginalOwners(IRootDock mainRoot, IRootDock floatingRoot)
    {
        var leaves = new List<IDockable>();
        CollectLeafPanels(floatingRoot, leaves);
        foreach (IDockable panel in leaves)
        {
            if (IsWorkspaceDocument(panel))
            {
                panel.OriginalOwner = FindInTree<IDocumentDock>(mainRoot, null, "CenterDocumentDock")
                    ?? FindFirstInTree<IDocumentDock>(mainRoot)
                    ?? new DocumentDock
                    {
                        Id = "CenterDocumentDock",
                        IsCollapsable = false,
                        CanCreateDocument = false,
                        Factory = this
                    };
                continue;
            }

            IToolDock? resolvedOwner = null;
            if (!string.IsNullOrEmpty(panel.Id) &&
                _lastDockedAnchors.TryGetValue(panel.Id, out LastDockAnchor? anchor))
            {
                resolvedOwner = FindInTreeStrict<IToolDock>(mainRoot, anchor.ToolDockRef as IToolDock, anchor.ToolDockId)
                    ?? new ToolDock
                    {
                        Id = anchor.ToolDockId,
                        Alignment = anchor.Alignment,
                        Factory = this
                    };
            }
            else
            {
                resolvedOwner = new ToolDock
                {
                    Id = string.Empty,
                    Alignment = ResolvePinEdgeForDock(null, panel),
                    Factory = this
                };
            }

            panel.OriginalOwner = resolvedOwner;
        }
    }

    private static string ResolveFloatingWindowTitle(IDockable content)
    {
        if (content is IToolDock td)
        {
            string? activeTitle = td.ActiveDockable?.Title ?? td.VisibleDockables?.FirstOrDefault(d => d is not IProportionalDockSplitter)?.Title;
            if (!string.IsNullOrWhiteSpace(activeTitle))
                return activeTitle;
        }

        var leaves = new List<IDockable>();
        CollectLeafPanels(content, leaves);
        string? firstTitle = leaves.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l.Title))?.Title;
        return !string.IsNullOrWhiteSpace(firstTitle) ? firstTitle : "ПРОВОДКА NG";
    }

    private bool RestoreIntoCollapsedHierarchy(IDockable dockable, LastDockAnchor anchor)
    {
        if (_mainRootDock is null)
            return false;

        // Walk upward to find the nearest surviving IProportionalDock still attached in _mainRootDock.
        int survivingIdx = -1;
        IProportionalDock? survivingParent = null;
        for (int i = 0; i < anchor.Ancestors.Count; i++)
        {
            ProportionalSlotAnchor slot = anchor.Ancestors[i];
            IProportionalDock? match = FindInTreeStrict<IProportionalDock>(_mainRootDock, slot.ContainerRef, slot.ContainerId);
            if (match is not null)
            {
                survivingParent = match;
                survivingIdx = i;
                break;
            }
        }

        if (survivingParent is null || survivingIdx < 0)
            return false;

        // Recreate the leaf and any intermediate split docks between it and survivingParent.
        IDock subtree = anchor.IsDocumentDock
            ? new DocumentDock
            {
                Id = IsGenericDockId(anchor.ToolDockId) ? GenerateUniqueDockId("DocumentDock") : anchor.ToolDockId,
                Proportion = anchor.Proportion,
                IsCollapsable = true,
                CanCreateDocument = false,
                VisibleDockables = CreateList<IDockable>(dockable),
                ActiveDockable = dockable
            }
            : CreateRestoredToolDock(dockable, anchor);
        for (int i = 0; i < survivingIdx; i++)
        {
            // Inside a recreated single-child ProportionalDock, the sole child must fill 100% of it.
            subtree.Proportion = 1.0;

            ProportionalSlotAnchor collapsedLevel = anchor.Ancestors[i];
            var recreatedProp = new ProportionalDock
            {
                Id = IsGenericDockId(collapsedLevel.ContainerId)
                    ? GenerateUniqueDockId("SplitDock")
                    : collapsedLevel.ContainerId,
                Orientation = collapsedLevel.ContainerOrientation,
                IsCollapsable = true,
                VisibleDockables = CreateList<IDockable>(subtree)
            };

            // Copy the collapsed ProportionalDock's saved proportion from its own parent slot (level i + 1).
            ProportionalSlotAnchor parentSlot = anchor.Ancestors[i + 1];
            if (IsValidProportion(parentSlot.ChildProportion))
            {
                recreatedProp.Proportion = parentSlot.ChildProportion;
            }

            subtree = recreatedProp;
        }

        ProportionalSlotAnchor targetSlot = anchor.Ancestors[survivingIdx];
        InsertIntoProportionalDock(survivingParent, subtree, targetSlot);
        return true;
    }

    private ToolDock CreateRestoredToolDock(IDockable dockable, LastDockAnchor? anchor)
    {
        var toolDock = new ToolDock
        {
            Id = IsGenericDockId(anchor?.ToolDockId)
                ? GenerateUniqueDockId("ToolDock")
                : anchor!.ToolDockId,
            Alignment = anchor?.Alignment ?? Alignment.Unset,
            IsCollapsable = true,
            VisibleDockables = CreateList<IDockable>(dockable),
            ActiveDockable = dockable
        };

        if (anchor is not null && IsValidProportion(anchor.Proportion))
        {
            toolDock.Proportion = anchor.Proportion;
        }

        return toolDock;
    }

    private void InsertIntoProportionalDock(IProportionalDock parent, IDock newChild, ProportionalSlotAnchor? slot)
    {
        parent.VisibleDockables ??= CreateList<IDockable>();
        SanitizeSplittersInPlace(parent);
        List<IDock> existingSiblings = GetNonSplitterChildren(parent);

        int targetLogicalIndex = ResolveLogicalInsertIndex(existingSiblings, slot);

        double targetProp = (slot is not null && IsValidProportion(slot.ChildProportion))
            ? slot.ChildProportion
            : (IsValidProportion(newChild.Proportion) ? newChild.Proportion : (1.0 / (existingSiblings.Count + 1)));

        if (existingSiblings.Count == 0)
        {
            newChild.Proportion = 1.0;
            parent.VisibleDockables.Clear();
            InitSubtree(newChild, parent);
            parent.VisibleDockables.Add(newChild);
            return;
        }

        // If all surviving siblings match the exact pre-close snapshot, restore every sibling and newChild to exact saved proportions.
        bool restoredExactProportions = false;
        if (slot is not null &&
            (slot.SiblingProportionsByRef is { Count: > 0 } || slot.SiblingProportionsById is { Count: > 0 }) &&
            IsValidProportion(targetProp))
        {
            double[] matchedSibProps = new double[existingSiblings.Count];
            double sum = targetProp;
            bool allMatched = true;
            for (int i = 0; i < existingSiblings.Count; i++)
            {
                IDock sib = existingSiblings[i];
                double savedSibProp = double.NaN;
                if (slot.SiblingProportionsByRef is not null &&
                    slot.SiblingProportionsByRef.TryGetValue(sib, out double byRef))
                {
                    savedSibProp = byRef;
                }
                else if (slot.SiblingProportionsById is not null &&
                         !IsGenericDockId(sib.Id) &&
                         slot.SiblingProportionsById.TryGetValue(sib.Id!, out double byId))
                {
                    savedSibProp = byId;
                }

                if (!IsValidProportion(savedSibProp))
                {
                    allMatched = false;
                    break;
                }

                matchedSibProps[i] = savedSibProp;
                sum += savedSibProp;
            }

            if (allMatched && sum > 0.0001)
            {
                for (int i = 0; i < existingSiblings.Count; i++)
                {
                    existingSiblings[i].Proportion = matchedSibProps[i] / sum;
                }
                newChild.Proportion = targetProp / sum;
                restoredExactProportions = true;
            }
        }

        if (!restoredExactProportions)
        {
            targetProp = Math.Clamp(targetProp, 0.08, 0.88);
            double remainingProp = 1.0 - targetProp;
            double[] currentSibProps = ComputeEffectiveSiblingProportions(parent, existingSiblings);
            double existingSum = 0.0;
            for (int i = 0; i < currentSibProps.Length; i++)
                existingSum += currentSibProps[i];

            if (existingSum > 0.0001)
            {
                for (int i = 0; i < existingSiblings.Count; i++)
                {
                    existingSiblings[i].Proportion = (currentSibProps[i] / existingSum) * remainingProp;
                }
            }
            else
            {
                double each = remainingProp / existingSiblings.Count;
                foreach (IDock sib in existingSiblings)
                {
                    sib.Proportion = each;
                }
            }

            newChild.Proportion = targetProp;
        }

        // Recursively initialize newChild & splitter BEFORE inserting so Dock controls bind to valid Factory/Owner immediately,
        // and insert IN-PLACE without calling Clear() so existing sibling controls stay mounted in the visual tree.
        InitSubtree(newChild, parent);
        var splitter = new ProportionalDockSplitter();
        InitDockable(splitter, parent);

        if (targetLogicalIndex <= 0)
        {
            int firstIdx = parent.VisibleDockables.IndexOf(existingSiblings[0]);
            if (firstIdx < 0) firstIdx = 0;
            parent.VisibleDockables.Insert(firstIdx, splitter);
            parent.VisibleDockables.Insert(firstIdx, newChild);
        }
        else if (targetLogicalIndex >= existingSiblings.Count)
        {
            int lastIdx = parent.VisibleDockables.IndexOf(existingSiblings[^1]);
            int insertPos = lastIdx >= 0 ? lastIdx + 1 : parent.VisibleDockables.Count;
            parent.VisibleDockables.Insert(insertPos, splitter);
            parent.VisibleDockables.Insert(insertPos + 1, newChild);
        }
        else
        {
            int nextRawIdx = parent.VisibleDockables.IndexOf(existingSiblings[targetLogicalIndex]);
            if (nextRawIdx < 0) nextRawIdx = parent.VisibleDockables.Count;
            parent.VisibleDockables.Insert(nextRawIdx, splitter);
            parent.VisibleDockables.Insert(nextRawIdx, newChild);
        }
    }

    private void InitSubtree(IDockable node, IDockable? owner)
    {
        InitDockable(node, owner);
        if (node is IDock dock && dock.VisibleDockables is not null)
        {
            foreach (IDockable child in dock.VisibleDockables)
            {
                InitSubtree(child, dock);
            }
        }
    }

    private static void SanitizeSplittersInPlace(IProportionalDock parent)
    {
        if (parent.VisibleDockables is null || parent.VisibleDockables.Count == 0)
            return;

        // Remove leading splitters
        while (parent.VisibleDockables.Count > 0 && parent.VisibleDockables[0] is IProportionalDockSplitter)
        {
            parent.VisibleDockables.RemoveAt(0);
        }

        // Remove trailing splitters
        while (parent.VisibleDockables.Count > 0 && parent.VisibleDockables[^1] is IProportionalDockSplitter)
        {
            parent.VisibleDockables.RemoveAt(parent.VisibleDockables.Count - 1);
        }

        // Remove consecutive duplicate splitters
        for (int i = parent.VisibleDockables.Count - 1; i >= 1; i--)
        {
            if (parent.VisibleDockables[i] is IProportionalDockSplitter &&
                parent.VisibleDockables[i - 1] is IProportionalDockSplitter)
            {
                parent.VisibleDockables.RemoveAt(i);
            }
        }
    }

    private static int ResolveLogicalInsertIndex(List<IDock> existingSiblings, ProportionalSlotAnchor? slot)
    {
        if (existingSiblings.Count == 0 || slot is null)
            return existingSiblings.Count;

        if (slot.PreviousSiblingRef is not null)
        {
            int prevRefIdx = existingSiblings.IndexOf(slot.PreviousSiblingRef);
            if (prevRefIdx >= 0)
                return prevRefIdx + 1;
        }

        if (slot.NextSiblingRef is not null)
        {
            int nextRefIdx = existingSiblings.IndexOf(slot.NextSiblingRef);
            if (nextRefIdx >= 0)
                return nextRefIdx;
        }

        if (!IsGenericDockId(slot.PreviousSiblingId))
        {
            int prevIdx = existingSiblings.FindIndex(d => string.Equals(d.Id, slot.PreviousSiblingId, StringComparison.Ordinal));
            if (prevIdx >= 0)
                return prevIdx + 1;
        }

        if (!IsGenericDockId(slot.NextSiblingId))
        {
            int nextIdx = existingSiblings.FindIndex(d => string.Equals(d.Id, slot.NextSiblingId, StringComparison.Ordinal));
            if (nextIdx >= 0)
                return nextIdx;
        }

        return Math.Clamp(slot.LogicalIndex, 0, existingSiblings.Count);
    }

    private string GenerateUniqueDockId(string prefix)
    {
        while (true)
        {
            string candidate = $"{prefix}_{++_generatedDockIdCounter}";
            if (!IsDockIdInUse(candidate))
                return candidate;
        }
    }

    private void EnsureUniqueDockId(IDock dock, string prefix)
    {
        if (IsGenericDockId(dock.Id) || HasDuplicateDockIdInTree(_mainRootDock, dock))
        {
            dock.Id = GenerateUniqueDockId(prefix);
        }
    }

    private bool IsDockIdInUse(string candidate)
    {
        if (_mainRootDock is not null && TreeContainsDockId(_mainRootDock, candidate, excludeRef: null))
            return true;

        if (_mainRootDock?.Windows is not null)
        {
            foreach (IDockWindow win in _mainRootDock.Windows)
            {
                if (win.Layout is not null && TreeContainsDockId(win.Layout, candidate, excludeRef: null))
                    return true;
            }
        }

        foreach (LastDockAnchor anchor in _lastDockedAnchors.Values)
        {
            if (string.Equals(anchor.ToolDockId, candidate, StringComparison.Ordinal))
                return true;
            foreach (ProportionalSlotAnchor slot in anchor.Ancestors)
            {
                if (string.Equals(slot.ContainerId, candidate, StringComparison.Ordinal) ||
                    string.Equals(slot.ChildId, candidate, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasDuplicateDockIdInTree(IDockable? root, IDock target)
        => root is not null &&
           !string.IsNullOrWhiteSpace(target.Id) &&
           TreeContainsDockId(root, target.Id, excludeRef: target);

    private static bool TreeContainsDockId(IDockable node, string id, IDockable? excludeRef)
    {
        if (!ReferenceEquals(node, excludeRef) &&
            node is IDock &&
            string.Equals(node.Id, id, StringComparison.Ordinal))
        {
            return true;
        }

        if (node is IDock dock && dock.VisibleDockables is not null)
        {
            foreach (IDockable child in dock.VisibleDockables)
            {
                if (TreeContainsDockId(child, id, excludeRef))
                    return true;
            }
        }

        return false;
    }

    private void SyncGeneratedDockIdCounterFromDto(
        DockNodeDto? rootDto,
        IReadOnlyList<DockFloatingWindowDto>? floatingDtos)
    {
        void ObserveDto(DockNodeDto? dto)
        {
            if (dto is null)
                return;
            ObserveDockIdSuffix(dto.Id);
            if (dto.Children is not null)
            {
                foreach (DockNodeDto child in dto.Children)
                    ObserveDto(child);
            }
        }

        ObserveDto(rootDto);
        if (floatingDtos is not null)
        {
            foreach (DockFloatingWindowDto win in floatingDtos)
                ObserveDto(win?.Content);
        }

        foreach (LastDockAnchor anchor in _lastDockedAnchors.Values)
        {
            ObserveDockIdSuffix(anchor.ToolDockId);
            foreach (ProportionalSlotAnchor slot in anchor.Ancestors)
            {
                ObserveDockIdSuffix(slot.ContainerId);
                ObserveDockIdSuffix(slot.ChildId);
                ObserveDockIdSuffix(slot.PreviousSiblingId);
                ObserveDockIdSuffix(slot.NextSiblingId);
            }
        }
    }

    private void ObserveDockIdSuffix(string? id)
    {
        if (string.IsNullOrEmpty(id))
            return;
        int sep = id.LastIndexOf('_');
        if (sep > 0 && sep + 1 < id.Length && int.TryParse(id[(sep + 1)..], out int num) && num > _generatedDockIdCounter)
        {
            _generatedDockIdCounter = num;
        }
    }

    private void SyncGeneratedDockIdCounter(IRootDock root)
    {
        void Walk(IDockable node)
        {
            ObserveDockIdSuffix(node.Id);
            if (node is IDock dock && dock.VisibleDockables is not null)
            {
                foreach (IDockable child in dock.VisibleDockables)
                    Walk(child);
            }
        }

        Walk(root);
        if (root.Windows is not null)
        {
            foreach (IDockWindow win in root.Windows)
            {
                if (win.Layout is not null)
                    Walk(win.Layout);
            }
        }

        foreach (LastDockAnchor anchor in _lastDockedAnchors.Values)
        {
            ObserveDockIdSuffix(anchor.ToolDockId);
            foreach (ProportionalSlotAnchor slot in anchor.Ancestors)
            {
                ObserveDockIdSuffix(slot.ContainerId);
                ObserveDockIdSuffix(slot.ChildId);
                ObserveDockIdSuffix(slot.PreviousSiblingId);
                ObserveDockIdSuffix(slot.NextSiblingId);
            }
        }
    }

    private static bool IsWorkspaceDocument(IDockable dockable)
        => dockable is Document || (dockable is IDocument && dockable is not ITool);

    private static IDocumentDock? FindContainingDocumentDock(IDockable? root, IDockable target)
    {
        if (root is null)
            return null;

        if (root is IDocumentDock docDock && docDock.VisibleDockables is not null)
        {
            foreach (IDockable child in docDock.VisibleDockables)
            {
                if (IsSameDockable(child, target))
                    return docDock;
            }
        }

        if (root is IDock dock && dock.VisibleDockables is not null)
        {
            foreach (IDockable child in dock.VisibleDockables)
            {
                IDocumentDock? hit = FindContainingDocumentDock(child, target);
                if (hit is not null)
                    return hit;
            }
        }

        return null;
    }

    private static IToolDock? FindContainingToolDock(IDockable? root, IDockable target)
    {
        if (root is null)
            return null;

        if (root is IToolDock toolDock && toolDock.VisibleDockables is not null)
        {
            foreach (IDockable child in toolDock.VisibleDockables)
            {
                if (IsSameDockable(child, target))
                    return toolDock;
            }
        }

        if (root is IDock dock && dock.VisibleDockables is not null)
        {
            foreach (IDockable child in dock.VisibleDockables)
            {
                IToolDock? hit = FindContainingToolDock(child, target);
                if (hit is not null)
                    return hit;
            }
        }

        return null;
    }

    private static IProportionalDock? FindParentProportionalDock(IDockable? root, IDock target)
    {
        if (root is null)
            return null;

        if (root is IProportionalDock prop && prop.VisibleDockables is not null)
        {
            foreach (IDockable child in prop.VisibleDockables)
            {
                if (ReferenceEquals(child, target))
                    return prop;
            }
        }

        if (root is IDock dock && dock.VisibleDockables is not null)
        {
            foreach (IDockable child in dock.VisibleDockables)
            {
                IProportionalDock? hit = FindParentProportionalDock(child, target);
                if (hit is not null)
                    return hit;
            }
        }

        return null;
    }

    private static bool IsGenericDockId(string? id)
        => string.IsNullOrWhiteSpace(id) ||
           string.Equals(id, "ToolDock", StringComparison.Ordinal) ||
           string.Equals(id, "IToolDock", StringComparison.Ordinal) ||
           string.Equals(id, "SplitDock", StringComparison.Ordinal) ||
           string.Equals(id, "ProportionalDock", StringComparison.Ordinal) ||
           string.Equals(id, "IProportionalDock", StringComparison.Ordinal) ||
           string.Equals(id, "DocumentDock", StringComparison.Ordinal) ||
           string.Equals(id, "IDocumentDock", StringComparison.Ordinal);

    private static T? FindInTreeStrict<T>(IDockable root, T? preferredRef, string? id) where T : class, IDockable
        => FindInTree(root, preferredRef, IsGenericDockId(id) ? null : id);

    private sealed record AncestorProportionSnapshot(
        IProportionalDock Container,
        List<(IDock Child, double Proportion)> Children);

    private void RemoveChildDockFromProportionalDock(
        IProportionalDock ownerProp,
        IDock removedChild,
        bool allowCollapseOwner)
    {
        if (ownerProp.VisibleDockables is null)
            return;

        // 1. Snapshot exact live proportions of EVERY ancestor IProportionalDock strictly above ownerProp
        //    (e.g. MainSplitDock when collapsing inside RightSplitDock, or CenterDock + MainSplitDock
        //    when collapsing inside BottomZoneSplit).
        List<AncestorProportionSnapshot> outerSnapshots = CaptureOuterProportionalSnapshots(ownerProp);

        // 2. Capture ownerProp's exact sibling proportions BEFORE removal so we know the freed share.
        List<IDock> beforeChildren = GetNonSplitterChildren(ownerProp);
        int removedLogicalIdx = beforeChildren.FindIndex(c => ReferenceEquals(c, removedChild));
        double[] beforeProps = beforeChildren.Count > 0
            ? ComputeEffectiveSiblingProportions(ownerProp, beforeChildren)
            : [];
        double freedProportion = (removedLogicalIdx >= 0 && removedLogicalIdx < beforeProps.Length)
            ? beforeProps[removedLogicalIdx]
            : 0.0;

        // 3. Remove removedChild and one adjacent ProportionalDockSplitter IN-PLACE without calling
        //    Dock 12.2.0's CleanupProportionalDockTree (which unwraps 1-child ProportionalDocks and
        //    leaks inner vertical/horizontal proportions into MainSplitDock / CenterDock).
        RemoveChildAndAdjacentSplitter(ownerProp, removedChild);
        SanitizeSplittersInPlace(ownerProp);

        if (ReferenceEquals(ownerProp.ActiveDockable, removedChild))
        {
            ownerProp.ActiveDockable = ownerProp.VisibleDockables.FirstOrDefault(d => d is not IProportionalDockSplitter);
        }
        if (ReferenceEquals(ownerProp.DefaultDockable, removedChild))
        {
            ownerProp.DefaultDockable = ownerProp.ActiveDockable;
        }

        OnDockableRemoved(removedChild);

        List<IDock> remaining = GetNonSplitterChildren(ownerProp);
        if (remaining.Count > 0)
        {
            // Rule §2.1 / §2.2 / §3.3:
            // Redistribute freed space ONLY among remaining siblings inside ownerProp, keeping
            // ownerProp alive in its parent with its exact prior Proportion intact.
            RedistributeProportionsAfterCollapse(beforeChildren, beforeProps, freedProportion, remaining);
            RestoreOuterProportionalSnapshots(outerSnapshots);
            return;
        }

        // ownerProp itself now has ZERO non-splitter children left: only now collapse ownerProp
        // out of its parent (e.g., all panels in the right column or bottom zone are hidden).
        if (allowCollapseOwner && ownerProp.IsCollapsable)
        {
            CollapseDock(ownerProp);
        }
    }

    private IDock? ResolveActualOwnerDock(IDockable dockable)
    {
        if (dockable.Owner is IDock directOwner &&
            directOwner.VisibleDockables is not null &&
            FindIndexInList(directOwner.VisibleDockables, dockable) >= 0)
        {
            return directOwner;
        }

        if (_mainRootDock is not null)
        {
            if (FindContainingToolDock(_mainRootDock, dockable) is IDock toolOwner)
                return toolOwner;

            if (FindContainingDocumentDock(_mainRootDock, dockable) is IDock docOwner)
                return docOwner;

            if (dockable is IDock childDock &&
                FindParentProportionalDock(_mainRootDock, childDock) is IDock propOwner)
            {
                return propOwner;
            }
        }

        return dockable.Owner as IDock;
    }

    private List<AncestorProportionSnapshot> CaptureOuterProportionalSnapshots(IProportionalDock startingContainer)
    {
        var snapshots = new List<AncestorProportionSnapshot>();
        IDock current = startingContainer;
        var visited = new HashSet<IDock> { current };

        while (true)
        {
            IProportionalDock? parentProp = (current.Owner is IProportionalDock directParent &&
                                             directParent.VisibleDockables is not null &&
                                             FindIndexInList(directParent.VisibleDockables, current) >= 0)
                ? directParent
                : (_mainRootDock is not null ? FindParentProportionalDock(_mainRootDock, current) : null);
            if (parentProp is null || !visited.Add(parentProp))
                break;

            List<IDock> children = GetNonSplitterChildren(parentProp);
            if (children.Count > 0)
            {
                double[] props = ComputeEffectiveSiblingProportions(parentProp, children);
                var list = new List<(IDock Child, double Proportion)>(children.Count);
                for (int i = 0; i < children.Count; i++)
                {
                    list.Add((children[i], props[i]));
                }
                snapshots.Add(new AncestorProportionSnapshot(parentProp, list));
            }

            current = parentProp;
        }

        return snapshots;
    }

    private static void RestoreOuterProportionalSnapshots(List<AncestorProportionSnapshot> snapshots)
    {
        foreach (AncestorProportionSnapshot snap in snapshots)
        {
            List<IDock> liveChildren = GetNonSplitterChildren(snap.Container);
            if (liveChildren.Count != snap.Children.Count)
                continue;

            bool allMatch = true;
            for (int i = 0; i < liveChildren.Count; i++)
            {
                if (!ReferenceEquals(liveChildren[i], snap.Children[i].Child))
                {
                    allMatch = false;
                    break;
                }
            }

            if (!allMatch)
                continue;

            for (int i = 0; i < snap.Children.Count; i++)
            {
                double p = snap.Children[i].Proportion;
                if (IsValidProportion(p))
                {
                    snap.Children[i].Child.Proportion = p;
                }
            }
        }
    }

    private static void RemoveChildAndAdjacentSplitter(IProportionalDock parent, IDock target)
    {
        if (parent.VisibleDockables is null)
            return;

        int idx = -1;
        for (int i = 0; i < parent.VisibleDockables.Count; i++)
        {
            if (ReferenceEquals(parent.VisibleDockables[i], target))
            {
                idx = i;
                break;
            }
        }

        if (idx < 0)
            return;

        if (idx > 0 && parent.VisibleDockables[idx - 1] is IProportionalDockSplitter)
        {
            parent.VisibleDockables.RemoveAt(idx);
            parent.VisibleDockables.RemoveAt(idx - 1);
        }
        else if (idx + 1 < parent.VisibleDockables.Count && parent.VisibleDockables[idx + 1] is IProportionalDockSplitter)
        {
            parent.VisibleDockables.RemoveAt(idx + 1);
            parent.VisibleDockables.RemoveAt(idx);
        }
        else
        {
            parent.VisibleDockables.RemoveAt(idx);
        }
    }

    private static void RedistributeProportionsAfterCollapse(
        List<IDock> beforeChildren,
        double[] beforeProps,
        double freedProportion,
        List<IDock> remaining)
    {
        if (remaining.Count == 0)
            return;

        if (remaining.Count == 1)
        {
            remaining[0].Proportion = 1.0;
            return;
        }

        // Map each remaining sibling to its exact pre-collapse effective proportion.
        double[] props = new double[remaining.Count];
        double remainingSum = 0.0;
        bool allHavePreProp = beforeChildren.Count == beforeProps.Length && beforeProps.Length > 0;
        if (allHavePreProp)
        {
            for (int i = 0; i < remaining.Count; i++)
            {
                int prevIdx = beforeChildren.FindIndex(c => ReferenceEquals(c, remaining[i]));
                if (prevIdx >= 0 && IsValidProportion(beforeProps[prevIdx]))
                {
                    props[i] = beforeProps[prevIdx];
                    remainingSum += props[i];
                }
                else
                {
                    allHavePreProp = false;
                    break;
                }
            }
        }

        if (!allHavePreProp || remainingSum <= 0.0001)
        {
            double equal = 1.0 / remaining.Count;
            for (int i = 0; i < remaining.Count; i++)
                remaining[i].Proportion = equal;
            return;
        }

        // If a unique remaining sibling hosts the central DocumentDock (e.g. CenterDock inside MainSplitDock),
        // absorb the collapsed side column's width into the central document branch so opposite sidebars
        // keep their exact user-configured width unchanged.
        int centerBranchIdx = -1;
        int centerMatches = 0;
        for (int i = 0; i < remaining.Count; i++)
        {
            if (FindFirstInTree<IDocumentDock>(remaining[i]) is not null)
            {
                centerBranchIdx = i;
                centerMatches++;
            }
        }

        if (centerMatches == 1 && centerBranchIdx >= 0 && freedProportion > 0.0001)
        {
            props[centerBranchIdx] += freedProportion;
            double total = remainingSum + freedProportion;
            for (int i = 0; i < remaining.Count; i++)
            {
                remaining[i].Proportion = props[i] / total;
            }
            return;
        }

        // Otherwise redistribute proportionally among remaining siblings inside this zone.
        for (int i = 0; i < remaining.Count; i++)
        {
            remaining[i].Proportion = props[i] / remainingSum;
        }
    }

    private static bool TryGetEffectiveVisibleSize(IDockable node, out double width, out double height)
    {
        node.GetVisibleBounds(out _, out _, out double directW, out double directH);
        if (double.IsFinite(directW) && double.IsFinite(directH) && directW > 10.0 && directH > 10.0)
        {
            width = directW;
            height = directH;
            return true;
        }

        if (node is IProportionalDock prop)
        {
            List<IDock> children = GetNonSplitterChildren(prop);
            if (children.Count > 0)
            {
                bool vertical = prop.Orientation == Orientation.Vertical;
                double sumAxis = 0.0;
                double maxCross = 0.0;
                bool allChildrenValid = true;
                foreach (IDock child in children)
                {
                    if (!TryGetEffectiveVisibleSize(child, out double cw, out double ch))
                    {
                        allChildrenValid = false;
                        break;
                    }
                    if (vertical)
                    {
                        sumAxis += ch;
                        if (cw > maxCross) maxCross = cw;
                    }
                    else
                    {
                        sumAxis += cw;
                        if (ch > maxCross) maxCross = ch;
                    }
                }

                if (allChildrenValid && sumAxis > 10.0 && maxCross > 10.0)
                {
                    width = vertical ? maxCross : sumAxis;
                    height = vertical ? sumAxis : maxCross;
                    return true;
                }
            }
        }
        else if (node is IDock dock && dock.VisibleDockables is { Count: > 0 })
        {
            foreach (IDockable child in dock.VisibleDockables)
            {
                if (child is not IProportionalDockSplitter &&
                    TryGetEffectiveVisibleSize(child, out double cw, out double ch))
                {
                    width = cw;
                    height = ch;
                    return true;
                }
            }
        }

        width = 0.0;
        height = 0.0;
        return false;
    }

    private static void SyncTreeProportionsFromVisibleBounds(IDockable? node)
    {
        if (node is null)
            return;

        if (node is IProportionalDock prop)
        {
            List<IDock> children = GetNonSplitterChildren(prop);
            if (children.Count >= 2)
            {
                bool vertical = prop.Orientation == Orientation.Vertical;
                double[] sizes = new double[children.Count];
                double total = 0.0;
                bool allValid = true;
                for (int i = 0; i < children.Count; i++)
                {
                    if (!TryGetEffectiveVisibleSize(children[i], out double cw, out double ch))
                    {
                        allValid = false;
                        break;
                    }
                    double dim = vertical ? ch : cw;
                    if (!double.IsFinite(dim) || dim <= 10.0)
                    {
                        allValid = false;
                        break;
                    }
                    sizes[i] = dim;
                    total += dim;
                }

                if (allValid && total > 20.0)
                {
                    double clampedSum = 0.0;
                    for (int i = 0; i < children.Count; i++)
                    {
                        sizes[i] = Math.Clamp(sizes[i] / total, 0.02, 0.98);
                        clampedSum += sizes[i];
                    }
                    for (int i = 0; i < children.Count; i++)
                    {
                        children[i].Proportion = sizes[i] / clampedSum;
                    }
                }
            }
            else if (children.Count == 1)
            {
                children[0].Proportion = 1.0;
            }
        }

        if (node is IDock dock && dock.VisibleDockables is not null)
        {
            foreach (IDockable child in dock.VisibleDockables)
            {
                if (child is not IProportionalDockSplitter)
                {
                    SyncTreeProportionsFromVisibleBounds(child);
                }
            }
        }
    }

    private static double[] ComputeEffectiveSiblingProportions(IProportionalDock parent, List<IDock> siblings)
    {
        int n = siblings.Count;
        double[] result = new double[n];
        if (n == 0)
            return result;
        if (n == 1)
        {
            result[0] = 1.0;
            return result;
        }

        bool vertical = parent.Orientation == Orientation.Vertical;
        double totalBounds = 0.0;
        bool allBoundsValid = true;
        for (int i = 0; i < n; i++)
        {
            if (!TryGetEffectiveVisibleSize(siblings[i], out double cw, out double ch))
            {
                allBoundsValid = false;
                break;
            }
            double dim = vertical ? ch : cw;
            if (!double.IsFinite(dim) || dim <= 10.0)
            {
                allBoundsValid = false;
                break;
            }
            result[i] = dim;
            totalBounds += dim;
        }

        if (allBoundsValid && totalBounds > 20.0)
        {
            for (int i = 0; i < n; i++)
                result[i] /= totalBounds;
            return result;
        }

        double validSum = 0.0;
        int missingCount = 0;
        for (int i = 0; i < n; i++)
        {
            if (IsValidProportion(siblings[i].Proportion))
            {
                result[i] = siblings[i].Proportion;
                validSum += result[i];
            }
            else
            {
                result[i] = double.NaN;
                missingCount++;
            }
        }

        if (missingCount == n)
        {
            double equal = 1.0 / n;
            for (int i = 0; i < n; i++)
                result[i] = equal;
            return result;
        }

        if (missingCount > 0)
        {
            double remaining = validSum < 0.95 ? (1.0 - validSum) : (validSum / (n - missingCount)) * missingCount;
            double fillEach = Math.Max(0.05, remaining / missingCount);
            double grandTotal = validSum + fillEach * missingCount;
            for (int i = 0; i < n; i++)
            {
                double v = double.IsNaN(result[i]) ? fillEach : result[i];
                result[i] = v / grandTotal;
            }
            return result;
        }

        if (validSum > 0.0001)
        {
            for (int i = 0; i < n; i++)
                result[i] /= validSum;
        }
        return result;
    }

    private static List<IDock> GetNonSplitterChildren(IProportionalDock proportionalDock)
    {
        var list = new List<IDock>();
        if (proportionalDock.VisibleDockables is null)
            return list;

        foreach (IDockable child in proportionalDock.VisibleDockables)
        {
            if (child is IDock childDock && child is not IProportionalDockSplitter)
            {
                list.Add(childDock);
            }
        }
        return list;
    }

    private static bool HasAnyLeafPanel(IDockable node)
    {
        if (node is IProportionalDockSplitter)
            return false;

        if (node is IDock dock)
        {
            if (dock.VisibleDockables is null)
                return false;
            foreach (IDockable child in dock.VisibleDockables)
            {
                if (HasAnyLeafPanel(child))
                    return true;
            }
            return false;
        }

        return true;
    }

    private static T? FindInTree<T>(IDockable root, T? preferredRef, string? id) where T : class, IDockable
    {
        T? byId = null;

        T? Walk(IDockable current)
        {
            if (current is T typed)
            {
                if (preferredRef is not null && ReferenceEquals(typed, preferredRef))
                    return typed;
                if (byId is null && !string.IsNullOrEmpty(id) && string.Equals(typed.Id, id, StringComparison.Ordinal))
                    byId = typed;
            }

            if (current is IDock dock && dock.VisibleDockables is not null)
            {
                foreach (IDockable child in dock.VisibleDockables)
                {
                    T? hit = Walk(child);
                    if (hit is not null)
                        return hit;
                }
            }

            return null;
        }

        return Walk(root) ?? byId;
    }

    private static T? FindFirstInTree<T>(IDockable root) where T : class, IDockable
    {
        if (root is T match)
            return match;

        if (root is IDock dock && dock.VisibleDockables is not null)
        {
            foreach (IDockable child in dock.VisibleDockables)
            {
                T? hit = FindFirstInTree<T>(child);
                if (hit is not null)
                    return hit;
            }
        }

        return null;
    }

    private Dictionary<string, IDockable> CreateAllPanels(WorkspaceLayoutPreset? preset = null)
    {
        _panels.Clear();
        IDockable[] all =
        [
            new SurveyTableDocument(_main),
            new TrajectoryDocument(_main),
            new LogChartDocument(_main),
            new WitsmlProjectDocument(_main),
            new EventLogDocument(_main),
            new CurrentMeasurementsDocument(_main),
            new UsoControlTool(_main),
            new OscilloscopeDocument(_main),
            new SpectrumDocument(_main),
            new SyncCorrelationDocument(_main),
            new CorrelationDocument(_main),
            new InclinometryTool(_main),
            new VectorsTool(_main)
        ];

        foreach (IDockable p in all)
        {
            if (!string.IsNullOrEmpty(p.Id))
                _panels[p.Id] = p;
        }

        // Not just hidden: older GeoMash trees may have it docked, pinned, floated,
        // or explicitly marked for recovery. Excluding it here covers all paths.
        if (preset != WorkspaceLayoutPreset.Geomash)
        {
            var toolface = new ToolfaceTool(_main);
            _panels[toolface.Id!] = toolface;
        }

        return new Dictionary<string, IDockable>(_panels, StringComparer.Ordinal);
    }

    private DocumentDock EnsureCenterDocumentDockInBuiltTree(IDockable built)
    {
        if (FindFirstInTree<DocumentDock>(built) is { } existing)
            return existing;

        var docDock = new DocumentDock
        {
            Id = "CenterDocumentDock",
            Proportion = 0.52,
            IsCollapsable = false,
            CanCreateDocument = false,
            VisibleDockables = CreateList<IDockable>()
        };

        IProportionalDock? centerDock = FindInTree<IProportionalDock>(built, null, "CenterDock");
        if (centerDock is not null && centerDock.Orientation == Orientation.Vertical)
        {
            centerDock.VisibleDockables ??= CreateList<IDockable>();
            List<IDock> existingChildren = GetNonSplitterChildren(centerDock);
            if (existingChildren.Count > 0)
            {
                double[] props = ComputeEffectiveSiblingProportions(centerDock, existingChildren);
                for (int i = 0; i < existingChildren.Count; i++)
                {
                    existingChildren[i].Proportion = props[i] * 0.48;
                }
                centerDock.VisibleDockables.Insert(0, new ProportionalDockSplitter());
                centerDock.VisibleDockables.Insert(0, docDock);
            }
            else
            {
                docDock.Proportion = 1.0;
                centerDock.VisibleDockables.Add(docDock);
            }
            return docDock;
        }

        if (built is IProportionalDock rootProp)
        {
            rootProp.VisibleDockables ??= CreateList<IDockable>();
            var newCenter = new ProportionalDock
            {
                Id = "CenterDock",
                Proportion = 0.52,
                Orientation = Orientation.Vertical,
                IsCollapsable = true,
                VisibleDockables = CreateList<IDockable>(docDock)
            };
            docDock.Proportion = 1.0;

            List<IDock> siblings = GetNonSplitterChildren(rootProp);
            if (siblings.Count == 0)
            {
                newCenter.Proportion = 1.0;
                rootProp.VisibleDockables.Add(newCenter);
            }
            else
            {
                double[] props = ComputeEffectiveSiblingProportions(rootProp, siblings);
                for (int i = 0; i < siblings.Count; i++)
                {
                    siblings[i].Proportion = props[i] * 0.48;
                }

                // Insert center between first and remaining columns when horizontal, otherwise at top.
                int insertAfterIdx = rootProp.Orientation == Orientation.Horizontal && siblings.Count >= 2
                    ? rootProp.VisibleDockables.IndexOf(siblings[0]) + 1
                    : 0;
                if (insertAfterIdx <= 0)
                {
                    rootProp.VisibleDockables.Insert(0, new ProportionalDockSplitter());
                    rootProp.VisibleDockables.Insert(0, newCenter);
                }
                else
                {
                    rootProp.VisibleDockables.Insert(insertAfterIdx, newCenter);
                    rootProp.VisibleDockables.Insert(insertAfterIdx, new ProportionalDockSplitter());
                }
            }
        }

        return docDock;
    }

    private IRootDock WrapRoot(IDockable mainContent)
    {
        var rootDock = CreateRootDock();
        rootDock.Id = "RootDock";
        rootDock.IsCollapsable = false;
        rootDock.ActiveDockable = mainContent;
        rootDock.DefaultDockable = mainContent;
        rootDock.VisibleDockables = CreateList<IDockable>(mainContent);
        return rootDock;
    }

    private static DockNodeDto? CaptureNode(IDockable dockable)
    {
        if (dockable is IProportionalDockSplitter)
            return null;

        if (dockable is IProportionalDock prop)
        {
            var children = new List<DockNodeDto>();
            var liveChildren = new List<IDockable>();
            if (prop.VisibleDockables is not null)
            {
                foreach (IDockable child in prop.VisibleDockables)
                {
                    DockNodeDto? dto = CaptureNode(child);
                    if (dto is not null)
                    {
                        children.Add(dto);
                        liveChildren.Add(child);
                    }
                }
            }
            if (children.Count == 0)
                return null;

            // When Avalonia has arranged the live tree, VisibleBounds holds the exact splitter-adjusted pixel width/height
            // even if a splitter drag left a sibling Proportion stale or NaN.
            if (children.Count >= 2)
            {
                bool vertical = prop.Orientation == Orientation.Vertical;
                double[] sizes = new double[children.Count];
                double total = 0.0;
                bool allValid = true;
                for (int i = 0; i < liveChildren.Count; i++)
                {
                    if (!TryGetEffectiveVisibleSize(liveChildren[i], out double cw, out double ch))
                    {
                        allValid = false;
                        break;
                    }
                    double dim = vertical ? ch : cw;
                    if (!double.IsFinite(dim) || dim <= 10.0)
                    {
                        allValid = false;
                        break;
                    }
                    sizes[i] = dim;
                    total += dim;
                }

                if (allValid && total > 20.0)
                {
                    for (int i = 0; i < children.Count; i++)
                    {
                        children[i].Proportion = Math.Clamp(sizes[i] / total, 0.02, 0.98);
                    }
                }
            }

            return new DockNodeDto
            {
                Kind = "Proportional",
                Id = prop.Id ?? string.Empty,
                Proportion = SanitizeProportion(prop.Proportion),
                Orientation = prop.Orientation == Orientation.Vertical ? "Vertical" : "Horizontal",
                Children = children
            };
        }

        if (dockable is IToolDock toolDock)
        {
            var children = CaptureLeafPanels(toolDock);
            if (children.Count == 0)
                return null;

            return new DockNodeDto
            {
                Kind = "ToolDock",
                Id = toolDock.Id ?? string.Empty,
                Proportion = SanitizeProportion(toolDock.Proportion),
                Alignment = toolDock.Alignment.ToString(),
                ActiveId = toolDock.ActiveDockable?.Id,
                Children = children
            };
        }

        if (dockable is IDocumentDock docDock)
        {
            var children = CaptureLeafPanels(docDock);
            if (children.Count == 0 && docDock.IsCollapsable)
                return null;

            return new DockNodeDto
            {
                Kind = "DocumentDock",
                Id = docDock.Id ?? string.Empty,
                Proportion = SanitizeProportion(docDock.Proportion),
                ActiveId = docDock.ActiveDockable?.Id,
                Children = children
            };
        }

        if (!string.IsNullOrEmpty(dockable.Id))
        {
            return new DockNodeDto
            {
                Kind = "Panel",
                Id = dockable.Id
            };
        }

        return null;
    }

    private static List<DockNodeDto> CaptureLeafPanels(IDock dock)
    {
        var list = new List<DockNodeDto>();
        if (dock.VisibleDockables is null)
            return list;

        foreach (IDockable child in dock.VisibleDockables)
        {
            if (child is IProportionalDockSplitter)
                continue;
            if (!string.IsNullOrEmpty(child.Id))
            {
                list.Add(new DockNodeDto { Kind = "Panel", Id = child.Id });
            }
        }
        return list;
    }

    private IDockable? BuildNode(
        DockNodeDto dto,
        Dictionary<string, IDockable> pool,
        HashSet<string> usedIds,
        ref DocumentDock? firstDocDock,
        ref ToolDock? firstToolDock,
        bool isRootContent = false)
    {
        switch (dto.Kind)
        {
            case "Proportional":
            {
                if (dto.Children is null || dto.Children.Count == 0)
                    return null;

                var builtChildren = new List<IDockable>();
                foreach (DockNodeDto childDto in dto.Children)
                {
                    IDockable? child = BuildNode(childDto, pool, usedIds, ref firstDocDock, ref firstToolDock, isRootContent: false);
                    if (child is not null)
                        builtChildren.Add(child);
                }
                if (builtChildren.Count == 0)
                    return null;

                var withSplitters = CreateList<IDockable>();
                for (int i = 0; i < builtChildren.Count; i++)
                {
                    if (i > 0)
                        withSplitters.Add(new ProportionalDockSplitter());
                    withSplitters.Add(builtChildren[i]);
                }

                var prop = new ProportionalDock
                {
                    Id = IsGenericDockId(dto.Id) ? GenerateUniqueDockId("SplitDock") : dto.Id,
                    Orientation = string.Equals(dto.Orientation, "Vertical", StringComparison.OrdinalIgnoreCase)
                        ? Orientation.Vertical
                        : Orientation.Horizontal,
                    IsCollapsable = !isRootContent,
                    VisibleDockables = withSplitters
                };
                if (IsValidProportion(dto.Proportion))
                    prop.Proportion = dto.Proportion;
                return prop;
            }

            case "DocumentDock":
            {
                var items = ResolveLeafPanels(dto.Children, pool, usedIds);
                bool isCenterDocumentDock = string.Equals(dto.Id, "CenterDocumentDock", StringComparison.Ordinal);
                bool allDocuments = items.Count > 0 && items.All(IsWorkspaceDocument);

                // Real central DocumentDock (or empty non-collapsable CenterDocumentDock): restore as IDocumentDock.
                if (allDocuments || (isCenterDocumentDock && items.Count == 0))
                {
                    var docDock = new DocumentDock
                    {
                        Id = IsGenericDockId(dto.Id) ? "CenterDocumentDock" : dto.Id,
                        IsCollapsable = false,
                        CanCreateDocument = false,
                        VisibleDockables = CreateList<IDockable>(items.ToArray()),
                        ActiveDockable = items.Count > 0 ? PickActive(items, dto.ActiveId) : null
                    };
                    if (IsValidProportion(dto.Proportion))
                        docDock.Proportion = dto.Proportion;
                    firstDocDock ??= docDock;
                    return docDock;
                }

                // Backward compatibility: migrate legacy v1 DocumentDock containing Tool panels to ToolDock.
                if (items.Count == 0)
                    return null;

                Alignment legacyAlign = Enum.TryParse(dto.Alignment, ignoreCase: true, out Alignment parsedLegacyAlign)
                    ? parsedLegacyAlign
                    : Alignment.Unset;

                var migratedToolDock = new ToolDock
                {
                    Id = IsGenericDockId(dto.Id) ? GenerateUniqueDockId("ToolDock") : dto.Id,
                    Alignment = legacyAlign,
                    IsCollapsable = !isRootContent,
                    VisibleDockables = CreateList<IDockable>(items.ToArray()),
                    ActiveDockable = PickActive(items, dto.ActiveId)
                };
                if (IsValidProportion(dto.Proportion))
                    migratedToolDock.Proportion = dto.Proportion;
                firstToolDock ??= migratedToolDock;
                return migratedToolDock;
            }

            case "ToolDock":
            {
                var items = ResolveLeafPanels(dto.Children, pool, usedIds);
                if (items.Count == 0)
                    return null;

                Alignment align = Enum.TryParse(dto.Alignment, ignoreCase: true, out Alignment parsedAlign)
                    ? parsedAlign
                    : Alignment.Unset;

                var toolDock = new ToolDock
                {
                    Id = IsGenericDockId(dto.Id) ? GenerateUniqueDockId("ToolDock") : dto.Id,
                    Alignment = align,
                    IsCollapsable = !isRootContent,
                    VisibleDockables = CreateList<IDockable>(items.ToArray()),
                    ActiveDockable = PickActive(items, dto.ActiveId)
                };
                if (IsValidProportion(dto.Proportion))
                    toolDock.Proportion = dto.Proportion;
                firstToolDock ??= toolDock;
                return toolDock;
            }

            default:
                return null;
        }
    }

    private static List<IDockable> ResolveLeafPanels(
        List<DockNodeDto>? children,
        Dictionary<string, IDockable> pool,
        HashSet<string> usedIds)
    {
        var items = new List<IDockable>();
        if (children is null)
            return items;

        foreach (DockNodeDto child in children)
        {
            if (!string.IsNullOrEmpty(child.Id) &&
                !usedIds.Contains(child.Id) &&
                pool.TryGetValue(child.Id, out IDockable? panel))
            {
                usedIds.Add(child.Id);
                items.Add(panel);
            }
        }
        return items;
    }

    private static IDockable PickActive(List<IDockable> items, string? activeId)
    {
        if (!string.IsNullOrEmpty(activeId))
        {
            foreach (IDockable item in items)
            {
                if (string.Equals(item.Id, activeId, StringComparison.Ordinal))
                    return item;
            }
        }
        return items[0];
    }

    private static double SanitizeProportion(double value)
        => IsValidProportion(value) ? value : double.NaN;

    private static bool IsValidProportion(double value)
        => double.IsFinite(value) && value > 0.01 && value <= 1.0;
}
