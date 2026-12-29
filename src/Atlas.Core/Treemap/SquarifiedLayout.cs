namespace Atlas.Core.Treemap;

public enum SpaceCategory
{
    Folder,
    Video,
    Archive,
    Program,
    Image,
    Audio,
    Document,
    Other
}

public sealed class TreemapNode
{
    public string Name { get; init; } = "";
    public string FullPath { get; init; } = "";
    public long SizeBytes { get; set; }
    public long FileCount { get; set; }
    public bool IsDirectory { get; init; }
    public bool IsSyntheticOther { get; init; }
    public SpaceCategory Category { get; init; } = SpaceCategory.Other;
    public DateTime LastModified { get; set; }
    public List<TreemapNode> Children { get; } = [];
    public TreemapNode? Parent { get; set; }

    public TreemapNode ShallowCloneWithChildren(List<TreemapNode> children)
    {
        return new TreemapNode
        {
            Name = Name,
            FullPath = FullPath,
            SizeBytes = SizeBytes,
            FileCount = FileCount,
            IsDirectory = IsDirectory,
            IsSyntheticOther = IsSyntheticOther,
            Category = Category,
            LastModified = LastModified,
            Parent = Parent
        }.WithChildren(children);
    }

    private TreemapNode WithChildren(List<TreemapNode> kids)
    {
        Children.AddRange(kids);
        return this;
    }

    public static SpaceCategory ClassifyExtension(string fileName)
    {
        var ext = System.IO.Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".webm" or ".flv" or ".m4v" or ".ts" => SpaceCategory.Video,
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".xz" or ".iso" or ".cab" or ".bz2" => SpaceCategory.Archive,
            ".exe" or ".dll" or ".msi" or ".msix" or ".sys" or ".pdb" or ".lib" or ".so" or ".appx" => SpaceCategory.Program,
            ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp" or ".tiff" or ".svg" or ".heic" or ".psd" or ".raw" => SpaceCategory.Image,
            ".mp3" or ".flac" or ".wav" or ".ogg" or ".aac" or ".m4a" or ".wma" or ".opus" => SpaceCategory.Audio,
            ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt" or ".md" or ".csv" or ".json" or ".xml" => SpaceCategory.Document,
            _ => SpaceCategory.Other
        };
    }

    public static string CategoryLabel(SpaceCategory cat) => cat switch
    {
        SpaceCategory.Folder => "Папки",
        SpaceCategory.Video => "Видео",
        SpaceCategory.Archive => "Архивы и образы",
        SpaceCategory.Program => "Программы",
        SpaceCategory.Image => "Изображения",
        SpaceCategory.Audio => "Аудио",
        SpaceCategory.Document => "Документы",
        _ => "Прочее"
    };
}

public readonly record struct LayoutTile(
    TreemapNode Node,
    double X,
    double Y,
    double Width,
    double Height,
    int Depth
);

/// <summary>
/// Pure C# squarified treemap layout engine with automatic grouping of tiny tail items
/// into an expandable synthetic "Прочее" tile so rendering stays crisp and fast.
/// </summary>
public static class SquarifiedLayout
{
    public const int MaxDirectTiles = 45;
    public const double MinAreaRatio = 0.004;

    public static List<LayoutTile> Compute(
        IReadOnlyList<TreemapNode> nodes,
        double x,
        double y,
        double width,
        double height,
        int depth = 0,
        bool groupSmall = true,
        int maxDirectTiles = MaxDirectTiles,
        TreemapNode? parentNode = null)
    {
        var result = new List<LayoutTile>();
        if (width < 4 || height < 4 || nodes.Count == 0) return result;

        var ordered = nodes
            .Where(n => n.SizeBytes > 0)
            .OrderByDescending(n => n.SizeBytes)
            .ToList();
        if (ordered.Count == 0) return result;

        long totalBytes = ordered.Sum(n => n.SizeBytes);
        if (totalBytes <= 0) return result;

        int directCap = Math.Max(4, maxDirectTiles);
        int minVisible = Math.Min(8, directCap);

        if (groupSmall && ordered.Count > Math.Min(12, directCap))
        {
            var major = new List<TreemapNode>();
            var minor = new List<TreemapNode>();

            for (int i = 0; i < ordered.Count; i++)
            {
                double ratio = (double)ordered[i].SizeBytes / totalBytes;
                if (i < directCap && (ratio >= MinAreaRatio || i < minVisible))
                    major.Add(ordered[i]);
                else
                    minor.Add(ordered[i]);
            }

            if (minor.Count >= 2)
            {
                var otherNode = new TreemapNode
                {
                    Name = $"Прочее ({minor.Count})",
                    FullPath = "",
                    SizeBytes = minor.Sum(m => m.SizeBytes),
                    FileCount = minor.Sum(m => m.FileCount),
                    IsDirectory = true,
                    IsSyntheticOther = true,
                    Category = SpaceCategory.Other,
                    Parent = parentNode
                };
                otherNode.Children.AddRange(minor);
                major.Add(otherNode);
                ordered = major.OrderByDescending(n => n.SizeBytes).ToList();
                totalBytes = ordered.Sum(n => n.SizeBytes);
            }
        }

        double totalArea = width * height;
        var scaled = ordered.Select(n => (Node: n, Area: n.SizeBytes / (double)totalBytes * totalArea)).ToList();

        Squarify(scaled, [], x, y, width, height, depth, result);
        return result;
    }

    private static void Squarify(
        List<(TreemapNode Node, double Area)> remaining,
        List<(TreemapNode Node, double Area)> row,
        double x,
        double y,
        double w,
        double h,
        int depth,
        List<LayoutTile> output)
    {
        if (remaining.Count == 0)
        {
            LayoutRow(row, x, y, w, h, depth, output);
            return;
        }

        double shortSide = Math.Min(w, h);
        var next = remaining[0];

        if (row.Count == 0)
        {
            row.Add(next);
            remaining.RemoveAt(0);
            Squarify(remaining, row, x, y, w, h, depth, output);
            return;
        }

        double currentWorst = WorstAspectRatio(row, shortSide);
        row.Add(next);
        double nextWorst = WorstAspectRatio(row, shortSide);
        row.RemoveAt(row.Count - 1);

        if (nextWorst <= currentWorst)
        {
            row.Add(next);
            remaining.RemoveAt(0);
            Squarify(remaining, row, x, y, w, h, depth, output);
        }
        else
        {
            var (nx, ny, nw, nh) = LayoutRow(row, x, y, w, h, depth, output);
            row.Clear();
            Squarify(remaining, row, nx, ny, nw, nh, depth, output);
        }
    }

    private static double WorstAspectRatio(List<(TreemapNode Node, double Area)> row, double side)
    {
        if (row.Count == 0 || side <= 0) return double.MaxValue;
        double sum = 0;
        double min = double.MaxValue;
        double max = 0;
        for (int i = 0; i < row.Count; i++)
        {
            double a = row[i].Area;
            sum += a;
            if (a < min) min = a;
            if (a > max) max = a;
        }
        if (min <= 0 || sum <= 0) return double.MaxValue;
        double s2 = side * side;
        double sum2 = sum * sum;
        return Math.Max((s2 * max) / sum2, sum2 / (s2 * min));
    }

    private static (double X, double Y, double W, double H) LayoutRow(
        List<(TreemapNode Node, double Area)> row,
        double x,
        double y,
        double w,
        double h,
        int depth,
        List<LayoutTile> output)
    {
        if (row.Count == 0) return (x, y, w, h);
        double rowArea = row.Sum(r => r.Area);

        if (w >= h)
        {
            double rowWidth = h > 0 ? Math.Min(w, rowArea / h) : 0;
            double cy = y;
            foreach (var (node, area) in row)
            {
                double tileH = rowWidth > 0 ? area / rowWidth : 0;
                if (tileH > 0.5 && rowWidth > 0.5)
                    output.Add(new LayoutTile(node, x, cy, rowWidth, Math.Min(tileH, y + h - cy), depth));
                cy += tileH;
            }
            return (x + rowWidth, y, Math.Max(0, w - rowWidth), h);
        }
        else
        {
            double rowHeight = w > 0 ? Math.Min(h, rowArea / w) : 0;
            double cx = x;
            foreach (var (node, area) in row)
            {
                double tileW = rowHeight > 0 ? area / rowHeight : 0;
                if (tileW > 0.5 && rowHeight > 0.5)
                    output.Add(new LayoutTile(node, cx, y, Math.Min(tileW, x + w - cx), rowHeight, depth));
                cx += tileW;
            }
            return (x, y + rowHeight, w, Math.Max(0, h - rowHeight));
        }
    }
}
