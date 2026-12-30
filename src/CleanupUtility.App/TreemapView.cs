using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CleanupUtility.Core;

namespace CleanupUtility.App;

/// <summary>
/// Squarified treemap of a folder, drawn into one bitmap with cushion shading. Every
/// rectangle is a file or folder sized by bytes and colored by file kind.
/// </summary>
public sealed class TreemapView : FrameworkElement
{
    private const uint FolderColor = 0x6A7C99;
    private const uint SmallFilesColor = 0x565C6B;

    private readonly struct RectD
    {
        public readonly double X, Y, W, H;
        public RectD(double x, double y, double w, double h) { X = x; Y = y; W = w; H = h; }
    }

    private readonly struct Leaf
    {
        public readonly int X, Y, W, H;
        public readonly object Item; // DirNode, FileEntry, or SmallFiles
        public readonly DirNode Parent;
        public Leaf(int x, int y, int w, int h, object item, DirNode parent) { X = x; Y = y; W = w; H = h; Item = item; Parent = parent; }
    }

    private sealed record SmallFiles(DirNode Dir, long Size);

    private DirNode? _root;
    private WriteableBitmap? _bitmap;
    private readonly List<Leaf> _leaves = new();
    private int _hover = -1;
    private double _scale = 1;
    private readonly DispatcherTimer _resizeTimer;

    /// <summary>Path, size and whether it is a folder, for the item under the mouse (null when none).</summary>
    public event Action<string?, long, bool>? Hovered;
    /// <summary>Raised on double-click with the folder to zoom into.</summary>
    public event Action<DirNode>? ZoomRequested;

    public DirNode? Root => _root;

    public TreemapView()
    {
        ClipToBounds = true;
        _resizeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _resizeTimer.Tick += (_, _) => { _resizeTimer.Stop(); Rebuild(); };
    }

    public void Show(DirNode? root)
    {
        _root = root;
        Rebuild();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    private void Rebuild()
    {
        _leaves.Clear();
        _hover = -1;
        _scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int w = (int)(ActualWidth * _scale), h = (int)(ActualHeight * _scale);
        if (_root == null || w < 8 || h < 8 || _root.Size <= 0) { _bitmap = null; InvalidateVisual(); return; }

        var pixels = new int[w * h];
        // Gaps between folders show the theme's panel color, not black.
        if (TryFindResource("Panel") is SolidColorBrush panel)
            Array.Fill(pixels, (panel.Color.R << 16) | (panel.Color.G << 8) | panel.Color.B);
        Layout(_root, new RectD(0, 0, w, h), pixels, w);

        _bitmap = new WriteableBitmap(w, h, 96 * _scale, 96 * _scale, PixelFormats.Bgr32, null);
        _bitmap.WritePixels(new Int32Rect(0, 0, w, h), pixels, w * 4, 0);
        _bitmap.Freeze();
        InvalidateVisual();
    }

    private void Layout(DirNode dir, RectD r, int[] px, int stride)
    {
        var items = new List<(double Size, object Item)>();
        foreach (var c in dir.Children) if (c.Size > 0) items.Add((c.Size, c));
        long large = 0;
        if (dir.LargeFiles != null)
            foreach (var f in dir.LargeFiles) { items.Add((f.Size, f)); large += f.Size; }
        long small = dir.OwnSize - large;
        if (small > 0) items.Add((small, new SmallFiles(dir, small)));
        if (items.Count == 0) return;
        items.Sort((a, b) => b.Size.CompareTo(a.Size));

        Squarify(items, r, (item, rr) =>
        {
            if (item is DirNode sub && rr.W >= 6 && rr.H >= 6 && (sub.Children.Count > 0 || sub.LargeFiles != null))
            {
                // A one-pixel gap shows folder edges, as long as the folder is big enough to read.
                double pad = rr.W >= 24 && rr.H >= 24 ? 1 : 0;
                Layout(sub, new RectD(rr.X + pad, rr.Y + pad, rr.W - 2 * pad, rr.H - 2 * pad), px, stride);
            }
            else
            {
                Paint(item, dir, rr, px, stride);
            }
        });
    }

    private void Paint(object item, DirNode parent, RectD r, int[] px, int stride)
    {
        int x0 = (int)Math.Round(r.X), y0 = (int)Math.Round(r.Y);
        int x1 = (int)Math.Round(r.X + r.W), y1 = (int)Math.Round(r.Y + r.H);
        int w = x1 - x0, h = y1 - y0;
        if (w <= 0 || h <= 0) return;
        _leaves.Add(new Leaf(x0, y0, w, h, item, parent));

        uint color = item switch
        {
            FileEntry f => FileKinds.Color(FileKinds.Of(f.Extension)),
            SmallFiles => SmallFilesColor,
            _ => FolderColor,
        };
        int cr = (int)(color >> 16) & 0xFF, cg = (int)(color >> 8) & 0xFF, cb = (int)color & 0xFF;
        int rows = px.Length / stride;

        // Cushion: brightest at the centre, darker toward the edges.
        double hw = w / 2.0, hh = h / 2.0;
        for (int y = y0; y < y1 && y < rows; y++)
        {
            double dy = (y - y0 + 0.5 - hh) / hh;
            int row = y * stride;
            for (int x = x0; x < x1 && x < stride; x++)
            {
                double dx = (x - x0 + 0.5 - hw) / hw;
                double shade = 1.08 - 0.45 * (dx * dx + dy * dy) * 0.5;
                if (x == x0 || y == y0) shade *= 0.8;
                px[row + x] = (Clamp(cr * shade) << 16) | (Clamp(cg * shade) << 8) | Clamp(cb * shade);
            }
        }
    }

    private static int Clamp(double v) => v < 0 ? 0 : v > 255 ? 255 : (int)v;

    /// <summary>Squarified layout (Bruls, Huizing, van Wijk): rows of items with aspect ratios close to 1.</summary>
    private static void Squarify(List<(double Size, object Item)> items, RectD r, Action<object, RectD> emit)
    {
        double total = 0;
        foreach (var it in items) total += it.Size;
        if (total <= 0 || r.W <= 0 || r.H <= 0) return;
        double scale = r.W * r.H / total;
        double x = r.X, y = r.Y, w = r.W, h = r.H;
        int i = 0;

        while (i < items.Count && w > 0 && h > 0)
        {
            double side = Math.Min(w, h);
            int start = i;
            double rowSum = 0, worst = double.MaxValue;
            while (i < items.Count)
            {
                double s = items[i].Size * scale;
                double sum = rowSum + s;
                double max = items[start].Size * scale;
                double ratio = Math.Max(side * side * max / (sum * sum), sum * sum / (side * side * s));
                if (i > start && ratio > worst) break;
                worst = ratio;
                rowSum = sum;
                i++;
            }

            double thick = rowSum / side;
            if (w >= h)
            {
                double yy = y;
                for (int k = start; k < i; k++)
                {
                    double len = items[k].Size * scale / thick;
                    emit(items[k].Item, new RectD(x, yy, thick, len));
                    yy += len;
                }
                x += thick; w -= thick;
            }
            else
            {
                double xx = x;
                for (int k = start; k < i; k++)
                {
                    double len = items[k].Size * scale / thick;
                    emit(items[k].Item, new RectD(xx, y, len, thick));
                    xx += len;
                }
                y += thick; h -= thick;
            }
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(TryFindResource("Panel") as Brush ?? Brushes.Black, null, new Rect(RenderSize));
        if (_bitmap == null) return;
        dc.DrawImage(_bitmap, new Rect(0, 0, _bitmap.PixelWidth / _scale, _bitmap.PixelHeight / _scale));
        if (_hover >= 0 && _hover < _leaves.Count)
        {
            var l = _leaves[_hover];
            var pen = new Pen(Brushes.White, 1.5);
            dc.DrawRectangle(null, pen, new Rect(l.X / _scale, l.Y / _scale, Math.Max(1, l.W / _scale), Math.Max(1, l.H / _scale)));
        }
    }

    private int HitTest(Point p)
    {
        int x = (int)(p.X * _scale), y = (int)(p.Y * _scale);
        for (int i = _leaves.Count - 1; i >= 0; i--)
        {
            var l = _leaves[i];
            if (x >= l.X && x < l.X + l.W && y >= l.Y && y < l.Y + l.H) return i;
        }
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        int hit = HitTest(e.GetPosition(this));
        if (hit == _hover) return;
        _hover = hit;
        InvalidateVisual();
        if (hit < 0) { Hovered?.Invoke(null, 0, false); return; }
        var leaf = _leaves[hit];
        switch (leaf.Item)
        {
            case FileEntry f: Hovered?.Invoke(f.FullPath, f.Size, false); break;
            case DirNode d: Hovered?.Invoke(d.FullPath, d.Size, true); break;
            case SmallFiles s: Hovered?.Invoke(s.Dir.FullPath + "  [small files]", s.Size, true); break;
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _hover = -1;
        InvalidateVisual();
        Hovered?.Invoke(null, 0, false);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || _root == null) return;
        int hit = HitTest(e.GetPosition(this));
        if (hit < 0) return;
        var leaf = _leaves[hit];
        var target = leaf.Item as DirNode ?? leaf.Parent;
        // Zoom one level: the child of the current root that contains the clicked item.
        while (target.Parent != null && target.Parent != _root) target = target.Parent;
        if (target != _root) ZoomRequested?.Invoke(target);
    }

    /// <summary>
    /// The item under the mouse, for context menus. CanRemove is false for the "[small files]"
    /// block, whose path is the folder it sits in: removing that would take the whole folder.
    /// </summary>
    public (string Path, bool IsFolder, long Size, bool CanRemove)? ItemAt(Point p)
    {
        int hit = HitTest(p);
        if (hit < 0) return null;
        return _leaves[hit].Item switch
        {
            FileEntry f => (f.FullPath, false, f.Size, true),
            DirNode d => (d.FullPath, true, d.Size, !d.IsVirtual),
            SmallFiles s => (s.Dir.FullPath, true, s.Size, false),
            _ => null,
        };
    }
}
