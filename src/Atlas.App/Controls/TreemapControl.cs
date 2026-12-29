using Atlas.Core.Storage;
using Atlas.Core.Treemap;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Atlas.App.Controls;

/// <summary>
/// Custom hardware-accelerated SpaceSniffer-style squarified treemap control with:
/// - Level-1 preview visible by default, and recursive in-place expansion on double-click
/// - Soft, distinct dark-mode pastel palettes for sibling subfolders
/// - Top-right square diagonal-arrows button to expand a folder to full map area and shrink back to root
/// - Cached vector DrawingGroup base layer so hover/selection repaints are zero-allocation and instant
/// </summary>
public sealed class TreemapControl : FrameworkElement
{
    private const int MaxRenderDepth = 8;
    private const double ZoomedHeaderHeight = 26;
    private const double Depth0HeaderHeight = 22;
    private const double NestedHeaderHeight = 19;
    private const double CornerBtnSize = 16;

    public static readonly DependencyProperty RootNodeProperty =
        DependencyProperty.Register(nameof(RootNode), typeof(TreemapNode), typeof(TreemapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnLayoutPropertyChanged));

    public static readonly DependencyProperty FilterTextProperty =
        DependencyProperty.Register(nameof(FilterText), typeof(string), typeof(TreemapControl),
            new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender, OnLayoutPropertyChanged));

    public static readonly DependencyProperty SelectedNodeProperty =
        DependencyProperty.Register(nameof(SelectedNode), typeof(TreemapNode), typeof(TreemapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSelectedNodeChanged));

    public static readonly DependencyProperty CategoryFilterProperty =
        DependencyProperty.Register(nameof(CategoryFilter), typeof(SpaceCategory?), typeof(TreemapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty IsZoomedProperty =
        DependencyProperty.Register(nameof(IsZoomed), typeof(bool), typeof(TreemapControl),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, OnLayoutPropertyChanged));

    public static readonly DependencyProperty ZoomRootNameProperty =
        DependencyProperty.Register(nameof(ZoomRootName), typeof(string), typeof(TreemapControl),
            new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public TreemapNode? RootNode
    {
        get => (TreemapNode?)GetValue(RootNodeProperty);
        set => SetValue(RootNodeProperty, value);
    }

    public string FilterText
    {
        get => (string)GetValue(FilterTextProperty);
        set => SetValue(FilterTextProperty, value);
    }

    public TreemapNode? SelectedNode
    {
        get => (TreemapNode?)GetValue(SelectedNodeProperty);
        set => SetValue(SelectedNodeProperty, value);
    }

    public SpaceCategory? CategoryFilter
    {
        get => (SpaceCategory?)GetValue(CategoryFilterProperty);
        set => SetValue(CategoryFilterProperty, value);
    }

    public bool IsZoomed
    {
        get => (bool)GetValue(IsZoomedProperty);
        set => SetValue(IsZoomedProperty, value);
    }

    public string ZoomRootName
    {
        get => (string)GetValue(ZoomRootNameProperty);
        set => SetValue(ZoomRootNameProperty, value);
    }

    public event EventHandler<TreemapNode>? DrillDownRequested;
    public event EventHandler? RestoreZoomRequested;
    public event EventHandler<TreemapNode>? OpenInExplorerRequested;
    public event EventHandler<TreemapNode>? CollectRequested;
    public event EventHandler<TreemapNode>? QuarantineRequested;
    public event EventHandler<TreemapNode>? DeleteRequested;
    public event EventHandler<TreemapNode>? CopyPathRequested;

    private readonly record struct RenderedTile(
        TreemapNode Node,
        string NodeKey,
        Rect VisualRect,
        int Depth,
        bool IsExpanded,
        int ColorIndex,
        Rect HeaderRect,
        Rect ZoomButtonRect
    );

    private readonly record struct FolderPalette(
        SolidColorBrush Fill,
        SolidColorBrush Header,
        SolidColorBrush Backdrop,
        Pen BorderPen
    );

    private List<RenderedTile> _renderedTiles = [];
    private DrawingGroup? _baseDrawing;
    private readonly HashSet<string> _expandedKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _collapsedDepth0Keys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _nodeColorCache = new(StringComparer.OrdinalIgnoreCase);

    private string? _hoveredTileKey;
    private string? _selectedTileKey;
    private bool _hoveredOnZoomButton;
    private bool _hoveredOnRestoreButton;
    private bool _suppressLayout;
    private long _lastZoomActionTick;
    private Rect _zoomedHeaderRect = Rect.Empty;
    private Rect _zoomedRestoreButtonRect = Rect.Empty;
    private readonly ToolTip _toolTip = new();

    private static readonly Typeface UiTypeface = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface UiBoldTypeface = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    // 12 calm, soft dark-mode pastel palettes ordered with wide hue jumps so sibling subfolders never blend together
    private static readonly FolderPalette[] FolderPalettes =
    [
        MakeFolderPalette(0x38, 0x4B, 0x5E, 0x42, 0x57, 0x6D, 0x26, 0x33, 0x40, 0x6A, 0x88, 0xA6), // Soft Powder Blue
        MakeFolderPalette(0x5D, 0x46, 0x39, 0x6B, 0x51, 0x42, 0x3E, 0x2F, 0x27, 0x9F, 0x7C, 0x68), // Soft Peach Apricot
        MakeFolderPalette(0x37, 0x54, 0x47, 0x41, 0x62, 0x53, 0x25, 0x38, 0x30, 0x65, 0x91, 0x7D), // Soft Sage Mint
        MakeFolderPalette(0x5A, 0x3D, 0x48, 0x68, 0x47, 0x53, 0x3D, 0x29, 0x31, 0x9A, 0x6D, 0x7E), // Soft Dusty Rose
        MakeFolderPalette(0x49, 0x3F, 0x5E, 0x55, 0x4A, 0x6D, 0x31, 0x2B, 0x3F, 0x80, 0x72, 0xA1), // Soft Lavender
        MakeFolderPalette(0x4A, 0x52, 0x38, 0x56, 0x5F, 0x42, 0x32, 0x38, 0x26, 0x80, 0x8D, 0x65), // Soft Olive Pistachio
        MakeFolderPalette(0x35, 0x4F, 0x55, 0x3F, 0x5D, 0x64, 0x24, 0x35, 0x39, 0x62, 0x8B, 0x94), // Soft Pale Teal
        MakeFolderPalette(0x5C, 0x41, 0x3B, 0x6B, 0x4B, 0x44, 0x3E, 0x2C, 0x28, 0x9E, 0x73, 0x6A), // Soft Terracotta Blush
        MakeFolderPalette(0x3E, 0x44, 0x5F, 0x49, 0x50, 0x6E, 0x2A, 0x2E, 0x40, 0x70, 0x79, 0xA3), // Soft Periwinkle
        MakeFolderPalette(0x3D, 0x52, 0x3E, 0x48, 0x60, 0x49, 0x29, 0x37, 0x2A, 0x6C, 0x8D, 0x6D), // Soft Moss Pastel
        MakeFolderPalette(0x54, 0x3D, 0x54, 0x62, 0x48, 0x62, 0x39, 0x29, 0x39, 0x91, 0x6D, 0x91), // Soft Orchid Mauve
        MakeFolderPalette(0x56, 0x4D, 0x37, 0x64, 0x5A, 0x41, 0x3A, 0x34, 0x25, 0x94, 0x85, 0x63)  // Soft Warm Sand
    ];

    // Matte, serious, non-neon file category brushes
    private static readonly Dictionary<SpaceCategory, SolidColorBrush> CategoryFill = new()
    {
        [SpaceCategory.Folder] = FreezeBrush(0x38, 0x4B, 0x5E),
        [SpaceCategory.Video] = FreezeBrush(0x52, 0x45, 0x5E),    // muted plum
        [SpaceCategory.Archive] = FreezeBrush(0x6E, 0x53, 0x38),  // muted bronze
        [SpaceCategory.Program] = FreezeBrush(0x3E, 0x4E, 0x5E),  // muted slate
        [SpaceCategory.Image] = FreezeBrush(0x3F, 0x5A, 0x4B),    // muted sage
        [SpaceCategory.Audio] = FreezeBrush(0x68, 0x4B, 0x45),    // muted terracotta
        [SpaceCategory.Document] = FreezeBrush(0x52, 0x54, 0x46), // muted olive-stone
        [SpaceCategory.Other] = FreezeBrush(0x3B, 0x3B, 0x42)     // neutral graphite
    };

    private static readonly SolidColorBrush BgBrush = FreezeBrush(0x16, 0x16, 0x19);
    private static readonly SolidColorBrush OtherBackdropBrush = FreezeBrush(0x26, 0x26, 0x2B);
    private static readonly SolidColorBrush OtherHeaderBrush = FreezeBrush(0x32, 0x32, 0x39);
    private static readonly SolidColorBrush LabelBrush = FreezeBrush(0xF3, 0xF3, 0xF7);
    private static readonly SolidColorBrush SubLabelBrush = FreezeBrush(0xCE, 0xCE, 0xD9);
    private static readonly SolidColorBrush GlyphMutedBrush = FreezeBrushA(0xB8, 0xEB, 0xEB, 0xF4);
    private static readonly SolidColorBrush GlyphActiveBrush = FreezeBrush(0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush ZoomBtnBgBrush = FreezeBrushA(0x28, 0x10, 0x10, 0x14);
    private static readonly SolidColorBrush ZoomBtnHoverBgBrush = FreezeBrushA(0x4C, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush HoverOverlayBrush = FreezeBrushA(0x22, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush DimOverlayBrush = FreezeBrushA(0xA8, 0x12, 0x12, 0x14);
    private static readonly SolidColorBrush SelectedBorderBrush = FreezeBrush(0xD4, 0x97, 0x54);
    private static readonly SolidColorBrush HoverBorderBrush = FreezeBrush(0xB4, 0xB4, 0xC4);
    private static readonly SolidColorBrush TileBorderBrush = FreezeBrush(0x17, 0x17, 0x1A);

    private static readonly Pen TileBorderPen = FreezePen(TileBorderBrush, 1.0);
    private static readonly Pen HoverPen = FreezePen(HoverBorderBrush, 1.4);
    private static readonly Pen SelectedPen = FreezePen(SelectedBorderBrush, 2.0);
    private static readonly Pen ZoomBtnBorderPen = FreezePen(FreezeBrushA(0x42, 0xFF, 0xFF, 0xFF), 1.0);
    private static readonly Pen ZoomBtnHoverBorderPen = FreezePen(FreezeBrushA(0xA0, 0xFF, 0xFF, 0xFF), 1.0);
    private static readonly Pen ArrowMutedPen = FreezeRoundPen(GlyphMutedBrush, 1.3);
    private static readonly Pen ArrowActivePen = FreezeRoundPen(GlyphActiveBrush, 1.45);
    private static readonly Pen ChevronPen = FreezeRoundPen(FreezeBrushA(0xC8, 0xEE, 0xEE, 0xF6), 1.3);

    public TreemapControl()
    {
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        Focusable = true;
        ToolTipService.SetShowDuration(this, 12000);
        ToolTipService.SetInitialShowDelay(this, 220);
        ToolTip = _toolTip;
        SizeChanged += (_, _) =>
        {
            RebuildLayout();
            InvalidateVisual();
        };
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        RebuildBaseDrawing();
        InvalidateVisual();
    }

    private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var c = (TreemapControl)d;
        if (!c._suppressLayout) c.RebuildLayout();
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var c = (TreemapControl)d;
        if (!c._suppressLayout) c.RebuildBaseDrawing();
    }

    private static void OnSelectedNodeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var c = (TreemapControl)d;
        var node = e.NewValue as TreemapNode;
        if (node is null)
        {
            c._selectedTileKey = null;
        }
        else if (!node.IsSyntheticOther && !string.IsNullOrWhiteSpace(node.FullPath))
        {
            c._selectedTileKey = node.FullPath.TrimEnd('\\');
        }
        else
        {
            var match = c._renderedTiles.FirstOrDefault(t => ReferenceEquals(t.Node, node));
            c._selectedTileKey = match.Node is not null ? match.NodeKey : null;
        }
    }

    public void SetView(TreemapNode? root, bool isZoomed, string? zoomRootName = null)
    {
        _suppressLayout = true;
        try
        {
            RootNode = root;
            IsZoomed = isZoomed;
            if (zoomRootName is not null)
                ZoomRootName = zoomRootName;
        }
        finally
        {
            _suppressLayout = false;
        }
        RebuildLayout();
        InvalidateVisual();
    }

    public void ResetExpansionState()
    {
        _expandedKeys.Clear();
        _collapsedDepth0Keys.Clear();
        _nodeColorCache.Clear();
        _hoveredTileKey = null;
        _selectedTileKey = null;
        _hoveredOnZoomButton = false;
        _hoveredOnRestoreButton = false;
        RebuildLayout();
        InvalidateVisual();
    }

    public void RefreshLayout()
    {
        RebuildLayout();
        InvalidateVisual();
    }

    private static string GetNodeKey(TreemapNode node, string parentKey)
    {
        if (!node.IsSyntheticOther && !string.IsNullOrWhiteSpace(node.FullPath))
            return node.FullPath.TrimEnd('\\');
        return $"other:{parentKey}:{node.Name}";
    }

    private static int StableHash(string text)
    {
        unchecked
        {
            uint hash = 2166136261u;
            for (int i = 0; i < text.Length; i++)
            {
                hash ^= char.ToLowerInvariant(text[i]);
                hash *= 16777619u;
            }
            return (int)(hash & 0x7FFFFFFFu);
        }
    }

    private int ResolveFolderColorIndex(string nodeKey, string parentKey, int folderSiblingIndex, int parentColorIndex)
    {
        int count = FolderPalettes.Length;
        int colorIdx;
        if (parentColorIndex >= 0)
        {
            // Step across the (count - 1) hues != parentColorIndex, starting 3 wheel-steps away from parent
            // so adjacent columns' primary subfolders also spread cleanly around the pastel color wheel.
            int usable = count - 1;
            int baseStep = (parentColorIndex + 3) % usable;
            int step = (baseStep + folderSiblingIndex) % usable;
            colorIdx = step >= parentColorIndex ? step + 1 : step;
        }
        else
        {
            int startOffset = StableHash(parentKey) % count;
            colorIdx = (startOffset + folderSiblingIndex) % count;
        }

        _nodeColorCache[nodeKey] = colorIdx;
        return colorIdx;
    }

    private int GetRootColorIndex(TreemapNode root)
    {
        var key = GetNodeKey(root, "root");
        if (_nodeColorCache.TryGetValue(key, out int cached))
            return cached;
        return StableHash(key) % FolderPalettes.Length;
    }

    private bool IsNodeExpanded(string nodeKey, int depth)
    {
        if (depth == 0)
            return !_collapsedDepth0Keys.Contains(nodeKey);
        return _expandedKeys.Contains(nodeKey);
    }

    private static bool CanExpandTileInPlace(TreemapNode node, double width, double height, int depth)
    {
        if (!(node.IsDirectory || node.IsSyntheticOther) || node.Children.Count == 0 || depth >= MaxRenderDepth)
            return false;

        if (depth == 0)
            return width >= 82 && height >= 54;

        // User explicitly double-clicked a deeper subfolder — be more generous so nested blocks remain explorable
        return width >= 52 && height >= 40;
    }

    private void RebuildLayout()
    {
        _renderedTiles = [];
        _zoomedHeaderRect = Rect.Empty;
        _zoomedRestoreButtonRect = Rect.Empty;

        var root = RootNode;
        double w = ActualWidth;
        double h = ActualHeight;
        if (root is not null && w >= 10 && h >= 10)
        {
            double contentY = 2;
            double contentH = Math.Max(0, h - 4);
            int rootColorIdx = -1;

            if (IsZoomed && h > ZoomedHeaderHeight + 20)
            {
                rootColorIdx = GetRootColorIndex(root);
                _zoomedHeaderRect = new Rect(2, 2, Math.Max(0, w - 4), ZoomedHeaderHeight);
                double btnSize = 18;
                _zoomedRestoreButtonRect = new Rect(
                    _zoomedHeaderRect.Right - btnSize - 5,
                    _zoomedHeaderRect.Y + (_zoomedHeaderRect.Height - btnSize) / 2,
                    btnSize,
                    btnSize);

                contentY = 2 + ZoomedHeaderHeight + 2;
                contentH = Math.Max(0, h - contentY - 2);
            }

            var filter = (FilterText ?? "").Trim();
            IEnumerable<TreemapNode> source = root.Children;
            if (!string.IsNullOrEmpty(filter))
            {
                source = root.Children.Where(c =>
                    c.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    c.FullPath.Contains(filter, StringComparison.OrdinalIgnoreCase));
            }

            var list = source.Where(c => c.SizeBytes > 0).ToList();
            var rootKey = GetNodeKey(root, "root");
            BuildTilesRecursive(
                nodes: list,
                parentNode: root,
                parentKey: rootKey,
                parentColorIndex: rootColorIdx,
                x: 2,
                y: contentY,
                width: Math.Max(0, w - 4),
                height: contentH,
                depth: 0);
        }

        // Reconcile synthetic/snapshot selection to the newly materialized tile if its key is still visible
        if (_selectedTileKey is not null && SelectedNode is not null)
        {
            foreach (var tile in _renderedTiles)
            {
                if (string.Equals(tile.NodeKey, _selectedTileKey, StringComparison.OrdinalIgnoreCase))
                {
                    if (!ReferenceEquals(SelectedNode, tile.Node))
                        SelectedNode = tile.Node;
                    break;
                }
            }
        }

        RebuildBaseDrawing();

        // Re-evaluate hover under the current cursor so tooltip/cursor/highlight never go stale after layout changes
        if (IsMouseOver)
        {
            UpdateHoverAt(Mouse.GetPosition(this), forceRefresh: true);
        }
        else if (_hoveredTileKey is not null || _hoveredOnZoomButton || _hoveredOnRestoreButton)
        {
            _hoveredTileKey = null;
            _hoveredOnZoomButton = false;
            _hoveredOnRestoreButton = false;
            _toolTip.IsOpen = false;
            Cursor = Cursors.Arrow;
        }
    }

    private void BuildTilesRecursive(
        IReadOnlyList<TreemapNode> nodes,
        TreemapNode parentNode,
        string parentKey,
        int parentColorIndex,
        double x,
        double y,
        double width,
        double height,
        int depth)
    {
        if (width < 4 || height < 4 || nodes.Count == 0) return;

        int maxDirect = depth switch
        {
            0 => SquarifiedLayout.MaxDirectTiles,
            1 => 24,
            2 => 18,
            _ => 14
        };

        var layoutTiles = SquarifiedLayout.Compute(
            nodes, x, y, width, height,
            depth: depth,
            groupSmall: true,
            maxDirectTiles: maxDirect,
            parentNode: parentNode);

        int folderSiblingIdx = 0;
        for (int i = 0; i < layoutTiles.Count; i++)
        {
            var tile = layoutTiles[i];
            var node = tile.Node;
            bool isFolderLike = node.IsDirectory || node.IsSyntheticOther;
            var nodeKey = GetNodeKey(node, parentKey);

            int colorIdx = -1;
            if (node.IsDirectory && !node.IsSyntheticOther)
            {
                colorIdx = ResolveFolderColorIndex(nodeKey, parentKey, folderSiblingIdx++, parentColorIndex);
            }

            double inset = depth == 0 ? 1.0 : 0.75;
            var visualRect = new Rect(
                tile.X + inset,
                tile.Y + inset,
                Math.Max(0, tile.Width - inset * 2),
                Math.Max(0, tile.Height - inset * 2));

            // Keep drawing and hit-testing geometry identical: skip sub-pixel invisible tiles
            if (visualRect.Width < 1.0 || visualRect.Height < 1.0)
                continue;

            bool wantsExpanded = isFolderLike && IsNodeExpanded(nodeKey, depth);
            bool isExpanded = wantsExpanded && CanExpandTileInPlace(node, tile.Width, tile.Height, depth);

            double headerH = depth == 0 ? Depth0HeaderHeight : NestedHeaderHeight;
            Rect headerRect = isExpanded
                ? new Rect(visualRect.X, visualRect.Y, visualRect.Width, Math.Min(headerH, visualRect.Height))
                : Rect.Empty;

            Rect zoomBtnRect = Rect.Empty;
            if (isFolderLike && node.Children.Count > 0)
            {
                if (isExpanded && headerRect.Width >= 52 && headerRect.Height >= 15)
                {
                    double sz = Math.Min(CornerBtnSize, headerRect.Height - 2);
                    zoomBtnRect = new Rect(
                        headerRect.Right - sz - 3,
                        headerRect.Y + (headerRect.Height - sz) / 2,
                        sz,
                        sz);
                }
                else if (!isExpanded && visualRect.Width >= 46 && visualRect.Height >= 28)
                {
                    double sz = CornerBtnSize;
                    zoomBtnRect = new Rect(
                        visualRect.Right - sz - 3,
                        visualRect.Y + 3,
                        sz,
                        sz);
                }
            }

            _renderedTiles.Add(new RenderedTile(
                Node: node,
                NodeKey: nodeKey,
                VisualRect: visualRect,
                Depth: depth,
                IsExpanded: isExpanded,
                ColorIndex: colorIdx,
                HeaderRect: headerRect,
                ZoomButtonRect: zoomBtnRect));

            if (isExpanded)
            {
                double pad = depth == 0 ? 3.0 : 2.5;
                double innerX = visualRect.X + pad;
                double innerY = visualRect.Y + headerRect.Height + 1.5;
                double innerW = Math.Max(0, visualRect.Width - pad * 2);
                double innerH = Math.Max(0, visualRect.Height - headerRect.Height - pad - 1.5);

                if (innerW >= 12 && innerH >= 12)
                {
                    BuildTilesRecursive(
                        nodes: node.Children,
                        parentNode: node,
                        parentKey: nodeKey,
                        parentColorIndex: colorIdx >= 0 ? colorIdx : parentColorIndex,
                        x: innerX,
                        y: innerY,
                        width: innerW,
                        height: innerH,
                        depth: depth + 1);
                }
            }
        }
    }

    private void RebuildBaseDrawing()
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 1 || h < 1)
        {
            _baseDrawing = null;
            return;
        }

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));

            if (RootNode is null)
            {
                DrawCenteredMessage(dc, w, h, "Выберите диск или папку сверху и нажмите «Обновить»", dpi);
            }
            else
            {
                if (IsZoomed && !_zoomedHeaderRect.IsEmpty)
                {
                    DrawZoomedHeaderBase(dc, dpi);
                }

                if (_renderedTiles.Count == 0)
                {
                    DrawCenteredMessage(dc, w, h, "Нет файлов для отображения по текущему фильтру", dpi);
                }
                else
                {
                    for (int i = 0; i < _renderedTiles.Count; i++)
                    {
                        var tile = _renderedTiles[i];
                        DrawTileBase(dc, tile, dpi);
                        if (!tile.ZoomButtonRect.IsEmpty && ShouldShowAmbientZoomButton(tile))
                        {
                            DrawCornerArrowButton(dc, tile.ZoomButtonRect, isRestore: false, isHot: false);
                        }
                    }
                }
            }
        }
        group.Freeze();
        _baseDrawing = group;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_baseDrawing is null)
            RebuildBaseDrawing();

        if (_baseDrawing is not null)
            dc.DrawDrawing(_baseDrawing);

        if (RootNode is null) return;

        // Dynamic overlay: hot restore button on zoomed header
        if (IsZoomed && !_zoomedRestoreButtonRect.IsEmpty && _hoveredOnRestoreButton)
        {
            DrawCornerArrowButton(dc, _zoomedRestoreButtonRect, isRestore: true, isHot: true);
        }

        // Dynamic overlay: hover & selection highlights + interactive corner zoom buttons
        for (int i = 0; i < _renderedTiles.Count; i++)
        {
            var tile = _renderedTiles[i];
            bool isHoveredTile = _hoveredTileKey is not null &&
                                 string.Equals(_hoveredTileKey, tile.NodeKey, StringComparison.OrdinalIgnoreCase);
            bool isSelectedTile = IsTileSelected(tile);

            if (!isHoveredTile && !isSelectedTile)
                continue;

            var rect = tile.VisualRect;
            if (isHoveredTile && !_hoveredOnZoomButton)
            {
                if (tile.IsExpanded && !tile.HeaderRect.IsEmpty)
                {
                    dc.DrawRectangle(HoverOverlayBrush, null, tile.HeaderRect);
                    dc.DrawRectangle(null, HoverPen, rect);
                }
                else
                {
                    dc.DrawRectangle(HoverOverlayBrush, HoverPen, rect);
                }
            }

            if (isSelectedTile)
            {
                dc.DrawRectangle(null, SelectedPen, rect);
            }

            if (!tile.ZoomButtonRect.IsEmpty)
            {
                bool btnHot = isHoveredTile && _hoveredOnZoomButton;
                DrawCornerArrowButton(dc, tile.ZoomButtonRect, isRestore: false, isHot: btnHot);
            }
        }
    }

    private bool IsTileSelected(RenderedTile tile)
    {
        var sel = SelectedNode;
        if (sel is null) return false;
        if (ReferenceEquals(sel, tile.Node)) return true;
        return _selectedTileKey is not null &&
               string.Equals(_selectedTileKey, tile.NodeKey, StringComparison.OrdinalIgnoreCase);
    }

    private void DrawZoomedHeaderBase(DrawingContext dc, double dpi)
    {
        var root = RootNode!;
        var palette = FolderPalettes[GetRootColorIndex(root)];

        dc.DrawRoundedRectangle(palette.Header, palette.BorderPen, _zoomedHeaderRect, 4, 4);

        string rootHint = string.IsNullOrWhiteSpace(ZoomRootName) ? "корневая папка" : ZoomRootName;
        string title = $"{root.Name}  •  {PortablePaths.FormatBytes(root.SizeBytes)}";
        double textRightPad = _zoomedRestoreButtonRect.Width + 14;
        double maxTextW = Math.Max(1, _zoomedHeaderRect.Width - textRightPad - 12);

        var ft = new FormattedText(
            title,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            UiBoldTypeface,
            12,
            LabelBrush,
            dpi)
        {
            MaxTextWidth = maxTextW,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };

        dc.PushClip(new RectangleGeometry(_zoomedHeaderRect));
        dc.DrawText(ft, new Point(_zoomedHeaderRect.X + 9, _zoomedHeaderRect.Y + (_zoomedHeaderRect.Height - ft.Height) / 2));

        double hintSpace = _zoomedHeaderRect.Width - ft.Width - textRightPad - 36;
        if (hintSpace > 130)
        {
            var hintFt = new FormattedText(
                $"Вернуться к {rootHint}",
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                UiTypeface,
                10.5,
                SubLabelBrush,
                dpi)
            {
                MaxTextWidth = hintSpace,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis
            };
            dc.DrawText(hintFt, new Point(
                _zoomedRestoreButtonRect.Left - hintFt.Width - 8,
                _zoomedHeaderRect.Y + (_zoomedHeaderRect.Height - hintFt.Height) / 2));
        }
        dc.Pop();

        if (!_zoomedRestoreButtonRect.IsEmpty)
        {
            DrawCornerArrowButton(dc, _zoomedRestoreButtonRect, isRestore: true, isHot: false);
        }
    }

    private void DrawTileBase(DrawingContext dc, RenderedTile tile, double dpi)
    {
        var rect = tile.VisualRect;
        var node = tile.Node;
        bool isRealFolder = node.IsDirectory && !node.IsSyntheticOther;

        if (tile.IsExpanded)
        {
            if (isRealFolder && tile.ColorIndex >= 0)
            {
                var palette = FolderPalettes[tile.ColorIndex];
                dc.DrawRectangle(palette.Backdrop, palette.BorderPen, rect);
                dc.DrawRectangle(palette.Header, null, tile.HeaderRect);
                dc.DrawLine(palette.BorderPen,
                    new Point(rect.Left + 0.5, tile.HeaderRect.Bottom),
                    new Point(rect.Right - 0.5, tile.HeaderRect.Bottom));
            }
            else
            {
                dc.DrawRectangle(OtherBackdropBrush, TileBorderPen, rect);
                dc.DrawRectangle(OtherHeaderBrush, null, tile.HeaderRect);
            }

            double rightReserve = tile.ZoomButtonRect.IsEmpty ? 6 : (tile.ZoomButtonRect.Width + 9);
            DrawExpandedHeaderContent(dc, tile.HeaderRect, $"{node.Name}  •  {PortablePaths.FormatBytes(node.SizeBytes)}", rightReserve, dpi, tile.Depth > 0);
        }
        else
        {
            Brush fillBrush;
            Pen borderPen;
            if (isRealFolder && tile.ColorIndex >= 0)
            {
                var palette = FolderPalettes[tile.ColorIndex];
                fillBrush = palette.Fill;
                borderPen = palette.BorderPen;
            }
            else
            {
                fillBrush = GetFileBrush(node);
                borderPen = TileBorderPen;
            }

            dc.DrawRectangle(fillBrush, borderPen, rect);

            bool hasExpandableChildren = (node.IsDirectory || node.IsSyntheticOther) && node.Children.Count > 0;
            double rightReserve = !tile.ZoomButtonRect.IsEmpty ? (tile.ZoomButtonRect.Width + 8) : 6;

            DrawCollapsedTileContent(
                dc,
                rect,
                node.Name,
                PortablePaths.FormatBytes(node.SizeBytes),
                hasFolderChevron: hasExpandableChildren,
                rightReserve: rightReserve,
                dpi: dpi,
                compact: tile.Depth > 0);
        }

        // Category filter dimming/highlighting for files
        var catFilter = CategoryFilter;
        if (catFilter.HasValue && !node.IsDirectory && !node.IsSyntheticOther)
        {
            if (node.Category != catFilter.Value)
                dc.DrawRectangle(DimOverlayBrush, null, rect);
            else
                dc.DrawRectangle(null, HoverPen, rect);
        }
    }

    private static bool ShouldShowAmbientZoomButton(RenderedTile tile)
    {
        if (tile.ZoomButtonRect.IsEmpty) return false;
        if (tile.IsExpanded) return true;
        return tile.VisualRect.Width >= 84 && tile.VisualRect.Height >= 44;
    }

    private static void DrawExpandedHeaderContent(DrawingContext dc, Rect headerRect, string title, double rightReserve, double dpi, bool compact)
    {
        if (headerRect.Width < 36 || headerRect.Height < 13) return;

        dc.PushClip(new RectangleGeometry(headerRect));

        double textLeft = headerRect.X + 5;
        if (headerRect.Width >= 56)
        {
            double cx = headerRect.X + 8;
            double cy = headerRect.Y + headerRect.Height / 2;
            dc.DrawLine(ChevronPen, new Point(cx - 2.6, cy - 1.2), new Point(cx, cy + 1.6));
            dc.DrawLine(ChevronPen, new Point(cx, cy + 1.6), new Point(cx + 2.6, cy - 1.2));
            textLeft = headerRect.X + 15;
        }

        double maxTextW = Math.Max(1, headerRect.Right - rightReserve - textLeft);
        var ft = new FormattedText(
            title,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            UiBoldTypeface,
            compact ? 10.5 : 11,
            LabelBrush,
            dpi)
        {
            MaxTextWidth = maxTextW,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };

        dc.DrawText(ft, new Point(textLeft, headerRect.Y + Math.Max(1, (headerRect.Height - ft.Height) / 2)));
        dc.Pop();
    }

    private static void DrawCollapsedTileContent(
        DrawingContext dc,
        Rect rect,
        string title,
        string subtitle,
        bool hasFolderChevron,
        double rightReserve,
        double dpi,
        bool compact)
    {
        double minW = compact ? 38 : 48;
        double minH = compact ? 18 : 22;
        if (rect.Width < minW || rect.Height < minH) return;

        dc.PushClip(new RectangleGeometry(rect));

        double textLeft = rect.X + 5;
        double titleTop = rect.Y + (compact ? 3 : 4);
        if (hasFolderChevron && rect.Width >= 58)
        {
            double cx = rect.X + 8;
            double cy = titleTop + (compact ? 6.5 : 7.5);
            dc.DrawLine(ChevronPen, new Point(cx - 1.3, cy - 2.5), new Point(cx + 1.6, cy));
            dc.DrawLine(ChevronPen, new Point(cx + 1.6, cy), new Point(cx - 1.3, cy + 2.5));
            textLeft = rect.X + 14;
        }

        double maxTitleW = Math.Max(1, rect.Right - rightReserve - textLeft);
        var ft = new FormattedText(
            title,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            hasFolderChevron ? UiBoldTypeface : UiTypeface,
            compact ? 10.5 : 11.5,
            LabelBrush,
            dpi)
        {
            MaxTextWidth = maxTitleW,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };
        dc.DrawText(ft, new Point(textLeft, titleTop));

        if (!string.IsNullOrEmpty(subtitle) && rect.Height >= (compact ? 31 : 36))
        {
            double maxSubW = Math.Max(1, rect.Width - 10);
            var st = new FormattedText(
                subtitle,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                UiTypeface,
                compact ? 9.5 : 10.5,
                SubLabelBrush,
                dpi)
            {
                MaxTextWidth = maxSubW,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis
            };
            dc.DrawText(st, new Point(rect.X + 5, titleTop + (compact ? 13.5 : 16)));
        }

        dc.Pop();
    }

    /// <summary>
    /// Draws a crisp square button containing two diagonal corner arrows:
    /// - Expand (isRestore = false): arrows point outward toward top-right (↗) and bottom-left (↙) corners of the square.
    /// - Restore (isRestore = true): arrows point inward from top-right and bottom-left toward the center.
    /// </summary>
    private static void DrawCornerArrowButton(DrawingContext dc, Rect rect, bool isRestore, bool isHot)
    {
        dc.DrawRoundedRectangle(
            isHot ? ZoomBtnHoverBgBrush : ZoomBtnBgBrush,
            isHot ? ZoomBtnHoverBorderPen : ZoomBtnBorderPen,
            rect,
            3,
            3);

        var pen = isHot ? ArrowActivePen : ArrowMutedPen;
        double pad = Math.Max(3.0, rect.Width * 0.21);
        double x1 = rect.Left + pad;
        double y1 = rect.Top + pad;
        double x2 = rect.Right - pad;
        double y2 = rect.Bottom - pad;
        double cx = (x1 + x2) / 2;
        double cy = (y1 + y2) / 2;
        double arm = Math.Max(2.6, (x2 - x1) * 0.36);

        if (!isRestore)
        {
            // Top-right outward corner arrow (↗)
            dc.DrawLine(pen, new Point(x2 - arm, y1), new Point(x2, y1));
            dc.DrawLine(pen, new Point(x2, y1), new Point(x2, y1 + arm));
            dc.DrawLine(pen, new Point(x2, y1), new Point(cx + 0.9, cy - 0.9));

            // Bottom-left outward corner arrow (↙)
            dc.DrawLine(pen, new Point(x1, y2 - arm), new Point(x1, y2));
            dc.DrawLine(pen, new Point(x1, y2), new Point(x1 + arm, y2));
            dc.DrawLine(pen, new Point(x1, y2), new Point(cx - 0.9, cy + 0.9));
        }
        else
        {
            double inArm = Math.Max(2.5, (x2 - x1) * 0.32);
            // Top-right inward corner arrow (pointing down-left toward center)
            double tx1 = cx + 1.1;
            double ty1 = cy - 1.1;
            dc.DrawLine(pen, new Point(x2, y1), new Point(tx1, ty1));
            dc.DrawLine(pen, new Point(tx1, ty1 - inArm), new Point(tx1, ty1));
            dc.DrawLine(pen, new Point(tx1, ty1), new Point(tx1 + inArm, ty1));

            // Bottom-left inward corner arrow (pointing up-right toward center)
            double tx2 = cx - 1.1;
            double ty2 = cy + 1.1;
            dc.DrawLine(pen, new Point(x1, y2), new Point(tx2, ty2));
            dc.DrawLine(pen, new Point(tx2 - inArm, ty2), new Point(tx2, ty2));
            dc.DrawLine(pen, new Point(tx2, ty2), new Point(tx2, ty2 + inArm));
        }
    }

    private static SolidColorBrush GetFileBrush(TreemapNode node)
    {
        if (node.IsSyntheticOther) return CategoryFill[SpaceCategory.Other];
        return CategoryFill.TryGetValue(node.Category, out var b) ? b : CategoryFill[SpaceCategory.Other];
    }

    private static void DrawCenteredMessage(DrawingContext dc, double w, double h, string text, double dpi)
    {
        var ft = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            UiTypeface,
            13,
            SubLabelBrush,
            dpi);
        dc.DrawText(ft, new Point((w - ft.Width) / 2, (h - ft.Height) / 2));
    }

    private bool IsPointOnZoomedRestoreButton(Point p)
    {
        if (!IsZoomed || _zoomedRestoreButtonRect.IsEmpty) return false;
        var hitRect = _zoomedRestoreButtonRect;
        hitRect.Inflate(3, 3);
        return hitRect.Contains(p);
    }

    private (RenderedTile? Tile, bool OnZoomButton) HitTest(Point p)
    {
        // Reverse order: deepest children come first, then their expanded parents (whose exposed area is their header bar)
        for (int i = _renderedTiles.Count - 1; i >= 0; i--)
        {
            var tile = _renderedTiles[i];
            if (tile.VisualRect.Contains(p))
            {
                bool onZoomBtn = false;
                if (!tile.ZoomButtonRect.IsEmpty)
                {
                    var btnHit = tile.ZoomButtonRect;
                    btnHit.Inflate(2, 2);
                    onZoomBtn = btnHit.Contains(p);
                }
                return (tile, onZoomBtn);
            }
        }
        return (null, false);
    }

    private void ToggleExpandTileInPlace(RenderedTile tile)
    {
        var node = tile.Node;
        if (!(node.IsDirectory || node.IsSyntheticOther) || node.Children.Count == 0)
            return;

        if (tile.IsExpanded)
        {
            _expandedKeys.Remove(tile.NodeKey);
            if (tile.Depth == 0)
                _collapsedDepth0Keys.Add(tile.NodeKey);
            RebuildLayout();
            InvalidateVisual();
            return;
        }

        if (CanExpandTileInPlace(node, tile.VisualRect.Width + 2, tile.VisualRect.Height + 2, tile.Depth))
        {
            _collapsedDepth0Keys.Remove(tile.NodeKey);
            _expandedKeys.Add(tile.NodeKey);
            RebuildLayout();
            InvalidateVisual();
        }
        else
        {
            _lastZoomActionTick = Environment.TickCount64;
            DrillDownRequested?.Invoke(this, node);
        }
    }

    private void UpdateHoverAt(Point pos, bool forceRefresh)
    {
        bool onRestore = IsPointOnZoomedRestoreButton(pos);
        if (onRestore)
        {
            if (forceRefresh || !_hoveredOnRestoreButton || _hoveredTileKey is not null || _hoveredOnZoomButton)
            {
                _hoveredOnRestoreButton = true;
                _hoveredTileKey = null;
                _hoveredOnZoomButton = false;
                string rootLabel = string.IsNullOrWhiteSpace(ZoomRootName) ? "корневой папке" : $"«{ZoomRootName}»";
                _toolTip.Content = $"Сузить обратно к {rootLabel}";
                _toolTip.IsOpen = false;
                Cursor = Cursors.Hand;
                InvalidateVisual();
            }
            return;
        }

        var (hit, onZoomBtn) = HitTest(pos);
        var hitKey = hit?.NodeKey;

        bool changed =
            forceRefresh ||
            _hoveredOnRestoreButton ||
            !string.Equals(hitKey, _hoveredTileKey, StringComparison.OrdinalIgnoreCase) ||
            onZoomBtn != _hoveredOnZoomButton;

        if (!changed) return;

        _hoveredOnRestoreButton = false;
        _hoveredTileKey = hitKey;
        _hoveredOnZoomButton = onZoomBtn;

        if (hit is RenderedTile tile)
        {
            var node = tile.Node;
            if (onZoomBtn)
            {
                _toolTip.Content = $"Развернуть «{node.Name}» на всё пространство";
            }
            else
            {
                var kind = node.IsSyntheticOther
                    ? "Сгруппированные мелкие элементы"
                    : (node.IsDirectory ? "Папка" : TreemapNode.CategoryLabel(node.Category));
                var extra = node.IsDirectory ? $"\nФайлов: {node.FileCount:N0}" : "";
                var hint = (node.IsDirectory || node.IsSyntheticOther) && node.Children.Count > 0
                    ? (tile.IsExpanded
                        ? "\nДвойной клик по шапке — свернуть • ⤢ — на всё окно"
                        : "\nДвойной клик — раскрыть внутри • ⤢ — на всё окно")
                    : "";
                var path = string.IsNullOrEmpty(node.FullPath) ? "" : $"\n{node.FullPath}";
                _toolTip.Content = $"{node.Name}\n{kind}  •  {PortablePaths.FormatBytes(node.SizeBytes)}{extra}{path}{hint}";
            }
            _toolTip.IsOpen = false;
            Cursor = Cursors.Hand;
        }
        else
        {
            _toolTip.IsOpen = false;
            Cursor = Cursors.Arrow;
        }

        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        UpdateHoverAt(e.GetPosition(this), forceRefresh: false);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoveredTileKey = null;
        _hoveredOnZoomButton = false;
        _hoveredOnRestoreButton = false;
        _toolTip.IsOpen = false;
        Cursor = Cursors.Arrow;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();

        // Guard against an accidental double-click on a corner zoom/restore arrow firing a second transition on the newly rebuilt map
        if (e.ClickCount >= 2 && Environment.TickCount64 - _lastZoomActionTick < 500)
        {
            e.Handled = true;
            return;
        }

        var pos = e.GetPosition(this);

        if (IsPointOnZoomedRestoreButton(pos))
        {
            if (e.ClickCount == 1)
            {
                _lastZoomActionTick = Environment.TickCount64;
                RestoreZoomRequested?.Invoke(this, EventArgs.Empty);
            }
            e.Handled = true;
            return;
        }

        var (hit, onZoomBtn) = HitTest(pos);
        if (hit is not RenderedTile tile) return;

        SelectedNode = tile.Node;
        _selectedTileKey = tile.NodeKey;

        if (onZoomBtn)
        {
            if (e.ClickCount == 1)
            {
                _lastZoomActionTick = Environment.TickCount64;
                DrillDownRequested?.Invoke(this, tile.Node);
            }
            e.Handled = true;
            return;
        }

        if (e.ClickCount == 2 && (tile.Node.IsDirectory || tile.Node.IsSyntheticOther))
        {
            ToggleExpandTileInPlace(tile);
            e.Handled = true;
        }
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        var (hit, _) = HitTest(e.GetPosition(this));
        if (hit is not RenderedTile tile) return;

        var node = tile.Node;
        SelectedNode = node;
        _selectedTileKey = tile.NodeKey;
        var menu = new ContextMenu();

        if ((node.IsDirectory || node.IsSyntheticOther) && node.Children.Count > 0)
        {
            var toggleInside = new MenuItem
            {
                Header = tile.IsExpanded ? "Свернуть внутри" : "Раскрыть внутри"
            };
            toggleInside.Click += (_, _) => ToggleExpandTileInPlace(tile);
            menu.Items.Add(toggleInside);

            var openFull = new MenuItem { Header = "Развернуть на всё пространство" };
            openFull.Click += (_, _) =>
            {
                _lastZoomActionTick = Environment.TickCount64;
                DrillDownRequested?.Invoke(this, node);
            };
            menu.Items.Add(openFull);
        }

        if (!node.IsSyntheticOther && !string.IsNullOrWhiteSpace(node.FullPath))
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());

            var explorer = new MenuItem { Header = "Открыть в Проводнике" };
            explorer.Click += (_, _) => OpenInExplorerRequested?.Invoke(this, node);
            menu.Items.Add(explorer);

            var copy = new MenuItem { Header = "Скопировать путь" };
            copy.Click += (_, _) => CopyPathRequested?.Invoke(this, node);
            menu.Items.Add(copy);

            var collect = new MenuItem { Header = "В корзину сбора" };
            collect.Click += (_, _) => CollectRequested?.Invoke(this, node);
            menu.Items.Add(collect);

            menu.Items.Add(new Separator());

            var quarantine = new MenuItem { Header = "Переместить в карантин" };
            quarantine.Click += (_, _) => QuarantineRequested?.Invoke(this, node);
            menu.Items.Add(quarantine);

            var delete = new MenuItem { Header = "Удалить навсегда..." };
            delete.Click += (_, _) => DeleteRequested?.Invoke(this, node);
            menu.Items.Add(delete);
        }

        if (menu.Items.Count > 0)
        {
            menu.PlacementTarget = this;
            menu.IsOpen = true;
        }
    }

    private static FolderPalette MakeFolderPalette(
        byte fr, byte fg, byte fb,
        byte hr, byte hg, byte hb,
        byte br, byte bg, byte bb,
        byte pr, byte pg, byte pb)
    {
        return new FolderPalette(
            Fill: FreezeBrush(fr, fg, fb),
            Header: FreezeBrush(hr, hg, hb),
            Backdrop: FreezeBrush(br, bg, bb),
            BorderPen: FreezePen(FreezeBrush(pr, pg, pb), 1.0)
        );
    }

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private static SolidColorBrush FreezeBrushA(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    private static Pen FreezePen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness);
        pen.Freeze();
        return pen;
    }

    private static Pen FreezeRoundPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return pen;
    }
}
