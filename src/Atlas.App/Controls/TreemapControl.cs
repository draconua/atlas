using Atlas.Core.Storage;
using Atlas.Core.Treemap;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Atlas.App.Controls;

/// <summary>
/// Custom hardware-accelerated SpaceSniffer-style squarified treemap control
/// rendered in a calm, matte Qt-inspired dark palette.
/// </summary>
public sealed class TreemapControl : FrameworkElement
{
    public static readonly DependencyProperty RootNodeProperty =
        DependencyProperty.Register(nameof(RootNode), typeof(TreemapNode), typeof(TreemapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnRootChanged));

    public static readonly DependencyProperty FilterTextProperty =
        DependencyProperty.Register(nameof(FilterText), typeof(string), typeof(TreemapControl),
            new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender, OnFilterChanged));

    public static readonly DependencyProperty SelectedNodeProperty =
        DependencyProperty.Register(nameof(SelectedNode), typeof(TreemapNode), typeof(TreemapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CategoryFilterProperty =
        DependencyProperty.Register(nameof(CategoryFilter), typeof(SpaceCategory?), typeof(TreemapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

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

    public event EventHandler<TreemapNode>? DrillDownRequested;
    public event EventHandler<TreemapNode>? OpenInExplorerRequested;
    public event EventHandler<TreemapNode>? CollectRequested;
    public event EventHandler<TreemapNode>? QuarantineRequested;
    public event EventHandler<TreemapNode>? DeleteRequested;
    public event EventHandler<TreemapNode>? CopyPathRequested;

    private List<LayoutTile> _tiles = [];
    private List<LayoutTile> _hitTargets = [];
    private TreemapNode? _hoveredNode;
    private readonly ToolTip _toolTip = new();

    private static readonly Typeface UiTypeface = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface UiBoldTypeface = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    // Matte, serious, non-neon category brushes
    private static readonly Dictionary<SpaceCategory, SolidColorBrush> CategoryFill = new()
    {
        [SpaceCategory.Folder] = FreezeBrush(0x2A, 0x2A, 0x30),
        [SpaceCategory.Video] = FreezeBrush(0x52, 0x45, 0x5E),    // muted plum
        [SpaceCategory.Archive] = FreezeBrush(0x6E, 0x53, 0x38),  // muted bronze
        [SpaceCategory.Program] = FreezeBrush(0x3E, 0x4E, 0x5E),  // muted slate
        [SpaceCategory.Image] = FreezeBrush(0x3F, 0x5A, 0x4B),    // muted sage
        [SpaceCategory.Audio] = FreezeBrush(0x68, 0x4B, 0x45),    // muted terracotta
        [SpaceCategory.Document] = FreezeBrush(0x52, 0x54, 0x46), // muted olive-stone
        [SpaceCategory.Other] = FreezeBrush(0x3B, 0x3B, 0x42)     // neutral graphite
    };

    private static readonly SolidColorBrush BgBrush = FreezeBrush(0x17, 0x17, 0x19);
    private static readonly SolidColorBrush FolderHeaderBrush = FreezeBrush(0x22, 0x22, 0x27);
    private static readonly SolidColorBrush LabelBrush = FreezeBrush(0xEC, 0xEC, 0xF1);
    private static readonly SolidColorBrush SubLabelBrush = FreezeBrush(0xB8, 0xB8, 0xC4);
    private static readonly SolidColorBrush HoverOverlayBrush = FreezeBrushA(0x28, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush DimOverlayBrush = FreezeBrushA(0xA8, 0x12, 0x12, 0x14);
    private static readonly SolidColorBrush SelectedBorderBrush = FreezeBrush(0xC6, 0x8B, 0x4B);
    private static readonly SolidColorBrush HoverBorderBrush = FreezeBrush(0x9A, 0x9A, 0xA8);
    private static readonly SolidColorBrush TileBorderBrush = FreezeBrush(0x17, 0x17, 0x19);

    private static readonly Pen TileBorderPen = FreezePen(TileBorderBrush, 1.0);
    private static readonly Pen FolderFramePen = FreezePen(FreezeBrush(0x3A, 0x3A, 0x44), 1.0);
    private static readonly Pen HoverPen = FreezePen(HoverBorderBrush, 1.5);
    private static readonly Pen SelectedPen = FreezePen(SelectedBorderBrush, 2.0);

    public TreemapControl()
    {
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        Focusable = true;
        ToolTipService.SetShowDuration(this, 12000);
        ToolTipService.SetInitialShowDelay(this, 250);
        ToolTip = _toolTip;
        SizeChanged += (_, _) => RebuildLayout();
    }

    private static void OnRootChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var c = (TreemapControl)d;
        c.RebuildLayout();
    }

    private static void OnFilterChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var c = (TreemapControl)d;
        c.RebuildLayout();
    }

    public void RefreshLayout()
    {
        RebuildLayout();
        InvalidateVisual();
    }

    private void RebuildLayout()
    {
        _tiles = [];
        _hitTargets = [];

        var root = RootNode;
        double w = ActualWidth;
        double h = ActualHeight;
        if (root is null || w < 10 || h < 10) return;

        var filter = (FilterText ?? "").Trim();
        IEnumerable<TreemapNode> source = root.Children;
        if (!string.IsNullOrEmpty(filter))
        {
            source = root.Children.Where(c =>
                c.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                c.FullPath.Contains(filter, StringComparison.OrdinalIgnoreCase));
        }

        var list = source.Where(c => c.SizeBytes > 0).ToList();
        var topTiles = SquarifiedLayout.Compute(list, 2, 2, Math.Max(0, w - 4), Math.Max(0, h - 4), depth: 0, groupSmall: true);

        foreach (var tile in topTiles)
        {
            _tiles.Add(tile);
            if (tile.Node.IsDirectory && !tile.Node.IsSyntheticOther && tile.Node.Children.Count > 0 && tile.Width >= 90 && tile.Height >= 60)
            {
                const double headerH = 20;
                const double pad = 3;
                var inner = SquarifiedLayout.Compute(
                    tile.Node.Children.Take(24).ToList(),
                    tile.X + pad,
                    tile.Y + headerH,
                    Math.Max(0, tile.Width - pad * 2),
                    Math.Max(0, tile.Height - headerH - pad),
                    depth: 1,
                    groupSmall: true);

                foreach (var sub in inner)
                {
                    _tiles.Add(sub);
                    _hitTargets.Add(sub);
                }
            }
            _hitTargets.Add(tile);
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));

        if (RootNode is null)
        {
            DrawCenteredMessage(dc, w, h, "Выберите диск или папку сверху и нажмите «Сканировать»");
            return;
        }

        if (_tiles.Count == 0)
        {
            DrawCenteredMessage(dc, w, h, "Нет файлов для отображения по текущему фильтру");
            return;
        }

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // First draw depth 0 tiles
        foreach (var tile in _tiles)
        {
            if (tile.Depth != 0) continue;
            var rect = new Rect(tile.X + 1, tile.Y + 1, Math.Max(0, tile.Width - 2), Math.Max(0, tile.Height - 2));
            if (rect.Width < 1 || rect.Height < 1) continue;

            var brush = GetBrush(tile.Node);
            dc.DrawRectangle(brush, TileBorderPen, rect);

            if (tile.Node.IsDirectory && !tile.Node.IsSyntheticOther && tile.Width >= 90 && tile.Height >= 60 && tile.Node.Children.Count > 0)
            {
                var headerRect = new Rect(rect.X, rect.Y, rect.Width, Math.Min(19, rect.Height));
                dc.DrawRectangle(FolderHeaderBrush, null, headerRect);
                dc.DrawRectangle(null, FolderFramePen, rect);
                DrawTileText(dc, rect, $"{tile.Node.Name}  •  {PortablePaths.FormatBytes(tile.Node.SizeBytes)}", null, dpi, isHeader: true);
            }
            else
            {
                DrawTileText(dc, rect, tile.Node.Name, PortablePaths.FormatBytes(tile.Node.SizeBytes), dpi, isHeader: false);
            }

            DrawHighlight(dc, rect, tile.Node);
        }

        // Then draw depth 1 nested preview tiles inside folders
        foreach (var tile in _tiles)
        {
            if (tile.Depth != 1) continue;
            var rect = new Rect(tile.X + 0.5, tile.Y + 0.5, Math.Max(0, tile.Width - 1), Math.Max(0, tile.Height - 1));
            if (rect.Width < 2 || rect.Height < 2) continue;

            var brush = GetBrush(tile.Node);
            dc.DrawRectangle(brush, TileBorderPen, rect);
            DrawTileText(dc, rect, tile.Node.Name, PortablePaths.FormatBytes(tile.Node.SizeBytes), dpi, isHeader: false, compact: true);
            DrawHighlight(dc, rect, tile.Node);
        }
    }

    private void DrawHighlight(DrawingContext dc, Rect rect, TreemapNode node)
    {
        var catFilter = CategoryFilter;
        if (catFilter.HasValue && !node.IsDirectory && !node.IsSyntheticOther && node.Category != catFilter.Value)
        {
            dc.DrawRectangle(DimOverlayBrush, null, rect);
        }
        else if (catFilter.HasValue && !node.IsDirectory && node.Category == catFilter.Value)
        {
            dc.DrawRectangle(null, HoverPen, rect);
        }
        if (ReferenceEquals(_hoveredNode, node))
        {
            dc.DrawRectangle(HoverOverlayBrush, HoverPen, rect);
        }
        if (ReferenceEquals(SelectedNode, node))
        {
            dc.DrawRectangle(null, SelectedPen, rect);
        }
    }

    private static SolidColorBrush GetBrush(TreemapNode node)
    {
        if (node.IsSyntheticOther) return CategoryFill[SpaceCategory.Other];
        return CategoryFill.TryGetValue(node.Category, out var b) ? b : CategoryFill[SpaceCategory.Other];
    }

    private static void DrawTileText(DrawingContext dc, Rect rect, string title, string? subtitle, double dpi, bool isHeader, bool compact = false)
    {
        double minW = isHeader ? 60 : (compact ? 42 : 52);
        double minH = isHeader ? 16 : (compact ? 18 : 22);
        if (rect.Width < minW || rect.Height < minH) return;

        double maxTextW = Math.Max(1, rect.Width - 10);
        var ft = new FormattedText(
            title,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            isHeader ? UiBoldTypeface : UiTypeface,
            isHeader ? 11 : (compact ? 10.5 : 11.5),
            LabelBrush,
            dpi)
        {
            MaxTextWidth = maxTextW,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };

        dc.PushClip(new RectangleGeometry(rect));
        if (isHeader)
        {
            dc.DrawText(ft, new Point(rect.X + 5, rect.Y + 2));
        }
        else
        {
            dc.DrawText(ft, new Point(rect.X + 5, rect.Y + 4));
            if (!string.IsNullOrEmpty(subtitle) && rect.Height >= (compact ? 32 : 38))
            {
                var st = new FormattedText(
                    subtitle,
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    UiTypeface,
                    compact ? 9.5 : 10.5,
                    SubLabelBrush,
                    dpi)
                {
                    MaxTextWidth = maxTextW,
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis
                };
                dc.DrawText(st, new Point(rect.X + 5, rect.Y + (compact ? 17 : 20)));
            }
        }
        dc.Pop();
    }

    private static void DrawCenteredMessage(DrawingContext dc, double w, double h, string text)
    {
        var ft = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            UiTypeface,
            13,
            SubLabelBrush,
            1.0);
        dc.DrawText(ft, new Point((w - ft.Width) / 2, (h - ft.Height) / 2));
    }

    private TreemapNode? HitTestNode(Point p)
    {
        // Depth 1 items come before their depth 0 parents in _hitTargets
        foreach (var tile in _hitTargets)
        {
            if (p.X >= tile.X && p.X <= tile.X + tile.Width &&
                p.Y >= tile.Y && p.Y <= tile.Y + tile.Height)
            {
                return tile.Node;
            }
        }
        return null;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hit = HitTestNode(e.GetPosition(this));
        if (!ReferenceEquals(hit, _hoveredNode))
        {
            _hoveredNode = hit;
            if (hit is not null)
            {
                var kind = hit.IsSyntheticOther
                    ? "Сгруппированные мелкие элементы"
                    : (hit.IsDirectory ? "Папка" : TreemapNode.CategoryLabel(hit.Category));
                var extra = hit.IsDirectory ? $"\nФайлов: {hit.FileCount:N0}" : "";
                var path = string.IsNullOrEmpty(hit.FullPath) ? "" : $"\n{hit.FullPath}";
                _toolTip.Content = $"{hit.Name}\n{kind}  •  {PortablePaths.FormatBytes(hit.SizeBytes)}{extra}{path}";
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
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoveredNode = null;
        _toolTip.IsOpen = false;
        Cursor = Cursors.Arrow;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        var hit = HitTestNode(e.GetPosition(this));
        if (hit is null) return;

        SelectedNode = hit;
        if (e.ClickCount == 2 && (hit.IsDirectory || hit.IsSyntheticOther))
        {
            DrillDownRequested?.Invoke(this, hit);
        }
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        var hit = HitTestNode(e.GetPosition(this));
        if (hit is null) return;

        SelectedNode = hit;
        var menu = new ContextMenu();

        if (hit.IsDirectory || hit.IsSyntheticOther)
        {
            var openInside = new MenuItem { Header = "Войти внутрь" };
            openInside.Click += (_, _) => DrillDownRequested?.Invoke(this, hit);
            menu.Items.Add(openInside);
        }

        if (!hit.IsSyntheticOther && !string.IsNullOrWhiteSpace(hit.FullPath))
        {
            var explorer = new MenuItem { Header = "Открыть в Проводнике" };
            explorer.Click += (_, _) => OpenInExplorerRequested?.Invoke(this, hit);
            menu.Items.Add(explorer);

            var copy = new MenuItem { Header = "Скопировать путь" };
            copy.Click += (_, _) => CopyPathRequested?.Invoke(this, hit);
            menu.Items.Add(copy);

            var collect = new MenuItem { Header = "В корзину сбора" };
            collect.Click += (_, _) => CollectRequested?.Invoke(this, hit);
            menu.Items.Add(collect);

            menu.Items.Add(new Separator());

            var quarantine = new MenuItem { Header = "Переместить в карантин" };
            quarantine.Click += (_, _) => QuarantineRequested?.Invoke(this, hit);
            menu.Items.Add(quarantine);

            var delete = new MenuItem { Header = "Удалить навсегда..." };
            delete.Click += (_, _) => DeleteRequested?.Invoke(this, hit);
            menu.Items.Add(delete);
        }

        if (menu.Items.Count > 0)
        {
            menu.PlacementTarget = this;
            menu.IsOpen = true;
        }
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
}
