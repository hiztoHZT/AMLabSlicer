using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;
using AMLabSlicer.Plugin.Wpf.Localization;
using AMLabSlicer.ViewModel;
using HelixToolkit.Wpf.SharpDX;

namespace AMLabSlicer.Controls;

public sealed class ViewportViewCube : Canvas
{
    private Viewport3DX? _viewport;
    private Func<PreferencesViewModel?>? _preferences;
    private Func<(string? X, string? Y)>? _directions;
    private Action<Vector3D>? _snap;
    private (Vector3D Look, Vector3D Up, bool ShowCube, bool ShowAxes, (string? X, string? Y) Directions)? _lastState;

    public ViewportViewCube()
    {
        Width = Height = 100;
        BuildCube();
        Loaded += (_, _) => CompositionTarget.Rendering += RenderCube;
        Unloaded += (_, _) => CompositionTarget.Rendering -= RenderCube;
    }

    internal void Connect(Viewport3DX viewport, ViewportNavigation navigation,
        Func<PreferencesViewModel?> preferences, Func<(string? X, string? Y)> directions)
    {
        _viewport = viewport;
        _preferences = preferences;
        _directions = directions;
        _snap = navigation.SnapTo;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs args)
    {
        base.OnMouseLeftButtonDown(args);
        if (args.OriginalSource is Polygon { Tag: Vector3D zone } && _snap is { } snap)
        {
            snap(zone);
            args.Handled = true;
        }
    }

    private static string FaceLabel(string direction, bool opposite) => (direction, opposite) switch
    {
        ("朝前", false) or ("朝后", true) => "前面",
        ("朝后", false) or ("朝前", true) => "后面",
        ("朝左", false) or ("朝右", true) => "左面",
        _ => "右面"
    };

    private class BaseFace
    {
        public Vector3D Normal;
        public required Polygon Shape;
        public required Vector3D[] Corners;
    }

    private class ZonePoly
    {
        public Vector3D ZoneDir;
        public required Polygon Shape;
        public required Vector3D[] Corners;
    }

    private readonly List<BaseFace> _baseFaces = new();
    private readonly List<ZonePoly> _zonePolys = new();
    private Line _axisX = null!, _axisY = null!, _axisZ = null!;
    private TextBlock _lblX = null!, _lblY = null!, _lblZ = null!;
    private readonly Dictionary<Vector3D, TextBlock> _faceTexts = new();

    private void BuildCube()
    {
        // 1. 生成 6 个基础面（提供立方体的实体感和边缘线）
        Vector3D[][] faceCorners = {
            new Vector3D[] { new(-1,-1,1), new(1,-1,1), new(1,-1,-1), new(-1,-1,-1) }, // 前 (0,-1,0)
            new Vector3D[] { new(1,1,1), new(-1,1,1), new(-1,1,-1), new(1,1,-1) }, // 后 (0,1,0)
            new Vector3D[] { new(-1,-1,1), new(-1,1,1), new(1,1,1), new(1,-1,1) }, // 顶 (0,0,1)
            new Vector3D[] { new(-1,1,-1), new(-1,-1,-1), new(1,-1,-1), new(1,1,-1) }, // 底 (0,0,-1)
            new Vector3D[] { new(1,-1,1), new(1,1,1), new(1,1,-1), new(1,-1,-1) }, // 右 (1,0,0)
            new Vector3D[] { new(-1,1,1), new(-1,-1,1), new(-1,-1,-1), new(-1,1,-1) }  // 左 (-1,0,0)
        };
        Vector3D[] faceNormals = {
            new(0,-1,0), new(0,1,0), new(0,0,1), new(0,0,-1), new(1,0,0), new(-1,0,0)
        };

        for (int i = 0; i < 6; i++)
        {
            var basePoly = new Polygon
            {
                Fill = Brushes.Transparent,
                StrokeThickness = 1.0,
                StrokeLineJoin = PenLineJoin.Round, // 防止锐角产生突出毛刺
                IsHitTestVisible = false // 基础面不接收点击
            };
            basePoly.SetResourceReference(Shape.StrokeProperty, "ViewCubeStrokeBrush");
            _baseFaces.Add(new BaseFace { Normal = faceNormals[i], Shape = basePoly, Corners = faceCorners[i] });
            Children.Add(basePoly);
        }

        // 2. 生成 26 个交互热区（本身隐形，悬停时高亮）
        double threshold = 0.65;
        for (int x = -1; x <= 1; x++)
        {
            for (int y = -1; y <= 1; y++)
            {
                for (int z = -1; z <= 1; z++)
                {
                    if (x == 0 && y == 0 && z == 0) continue;

                    var minX = x == 0 ? -threshold : (x == 1 ? threshold : -1);
                    var maxX = x == 0 ?  threshold : (x == 1 ? 1 : -threshold);
                    var minY = y == 0 ? -threshold : (y == 1 ? threshold : -1);
                    var maxY = y == 0 ?  threshold : (y == 1 ? 1 : -threshold);
                    var minZ = z == 0 ? -threshold : (z == 1 ? threshold : -1);
                    var maxZ = z == 0 ?  threshold : (z == 1 ? 1 : -threshold);

                    var corners = new Vector3D[] {
                        new Vector3D(minX, minY, minZ), new Vector3D(maxX, minY, minZ),
                        new Vector3D(minX, maxY, minZ), new Vector3D(maxX, maxY, minZ),
                        new Vector3D(minX, minY, maxZ), new Vector3D(maxX, minY, maxZ),
                        new Vector3D(minX, maxY, maxZ), new Vector3D(maxX, maxY, maxZ)
                    };

                    var poly = new Polygon
                    {
                        Fill = Brushes.Transparent,
                        Stroke = Brushes.Transparent,
                        StrokeThickness = 0,
                        Cursor = Cursors.Hand,
                        Tag = new Vector3D(x, y, z)
                    };

                    poly.MouseEnter += (sender, _) =>
                    {
                        if (sender is Polygon shape)
                            shape.Fill = new SolidColorBrush(Color.FromArgb(100, 0, 119, 255));
                    };
                    poly.MouseLeave += (sender, _) =>
                    {
                        if (sender is Polygon shape)
                            shape.Fill = Brushes.Transparent;
                    };

                    _zonePolys.Add(new ZonePoly { ZoneDir = new Vector3D(x, y, z), Shape = poly, Corners = corners });
                    Children.Add(poly);
                }
            }
        }

        _axisX = new Line { Stroke = new SolidColorBrush(Color.FromRgb(255, 80, 80)), StrokeThickness = 2, IsHitTestVisible = false };
        _axisY = new Line { Stroke = new SolidColorBrush(Color.FromRgb(80, 220, 80)), StrokeThickness = 2, IsHitTestVisible = false };
        _axisZ = new Line { Stroke = new SolidColorBrush(Color.FromRgb(80, 150, 255)), StrokeThickness = 2, IsHitTestVisible = false };
        Children.Add(_axisX);
        Children.Add(_axisY);
        Children.Add(_axisZ);

        TextBlock CreateLabel(string text, Color c, bool bold = false)
        {
            var tb = new TextBlock { Text = text, Foreground = new SolidColorBrush(c), FontSize = 12, IsHitTestVisible = false, TextAlignment = TextAlignment.Center, Width = 40, Height = 16 };
            UiText.SetText(tb, TextBlock.TextProperty, text);
            if (bold) tb.FontWeight = FontWeights.Bold;
            Children.Add(tb);
            return tb;
        }

        _lblX = CreateLabel("X", Color.FromRgb(255, 80, 80), true);
        _lblY = CreateLabel("Y", Color.FromRgb(80, 200, 80), true);
        _lblZ = CreateLabel("Z", Color.FromRgb(80, 150, 255), true);

        var faceColor = Colors.White;
        _faceTexts[new Vector3D(1, 0, 0)] = CreateLabel("右面", faceColor, true);
        _faceTexts[new Vector3D(-1, 0, 0)] = CreateLabel("左面", faceColor, true);
        _faceTexts[new Vector3D(0, 1, 0)] = CreateLabel("后面", faceColor, true);
        _faceTexts[new Vector3D(0, -1, 0)] = CreateLabel("前面", faceColor, true);
        _faceTexts[new Vector3D(0, 0, 1)] = CreateLabel("顶部", faceColor, true);
        _faceTexts[new Vector3D(0, 0, -1)] = CreateLabel("底部", faceColor, true);
        foreach (var label in _faceTexts.Values)
            label.SetResourceReference(TextBlock.ForegroundProperty, "ViewCubeTextBrush");

    }

    private void RenderCube(object? sender, EventArgs e)
    {
        if (_viewport?.Camera is not { } camera) return;
        var prefs = _preferences?.Invoke();
        bool showCube = prefs?.ShowViewCube != false;
        bool showAxes = prefs?.ShowCoordinateSystem != false;
        var directions = _directions?.Invoke() ?? default;
        var look = camera.LookDirection;
        var up = camera.UpDirection;
        if (look.LengthSquared < 1e-8 || up.LengthSquared < 1e-8) return;
        look.Normalize();
        up.Normalize();
        var right = Vector3D.CrossProduct(look, up);
        if (right.LengthSquared < 1e-8) return;
        right.Normalize();
        var trueUp = Vector3D.CrossProduct(right, look);
        var state = (look, trueUp, showCube, showAxes, directions);
        if (_lastState == state) return;
        if (_lastState is not { } previous || previous.Directions != directions)
        {
            var xDirection = string.IsNullOrWhiteSpace(directions.X) ? "朝右" : directions.X;
            var yDirection = string.IsNullOrWhiteSpace(directions.Y) ? "朝后" : directions.Y;
            UiText.SetText(_faceTexts[new(1, 0, 0)], TextBlock.TextProperty, FaceLabel(xDirection, false));
            UiText.SetText(_faceTexts[new(-1, 0, 0)], TextBlock.TextProperty, FaceLabel(xDirection, true));
            UiText.SetText(_faceTexts[new(0, 1, 0)], TextBlock.TextProperty, FaceLabel(yDirection, false));
            UiText.SetText(_faceTexts[new(0, -1, 0)], TextBlock.TextProperty, FaceLabel(yDirection, true));
        }
        _lastState = state;

        double scale = 22.0;
        double cx = 50.0, cy = 50.0;

        // 沿完美的正交相机坐标系进行二维投影
        Point Project(Vector3D w) => new Point(cx + scale * Vector3D.DotProduct(right, w), cy - scale * Vector3D.DotProduct(trueUp, w));

        // 1. 渲染基础面（实体感与外框线）
        foreach (var bf in _baseFaces)
        {
            double dot = Vector3D.DotProduct(bf.Normal, look);
            if (dot > -0.001 || !showCube)
            {
                bf.Shape.Visibility = Visibility.Collapsed;
                continue;
            }
            bf.Shape.Visibility = Visibility.Visible;
            Canvas.SetZIndex(bf.Shape, (int)(-dot * 100)); // 底层

            var pts = new List<Point>();
            foreach (var c in bf.Corners) pts.Add(Project(c));
            bf.Shape.Points = ConvexHull2D(pts);
        }

        // 2. 渲染交互热区（26 区网格）
        foreach (var zp in _zonePolys)
        {
            double dot = Vector3D.DotProduct(zp.ZoneDir, look);
            if (dot > -0.001 || !showCube) // 同步隐藏判定
            {
                zp.Shape.Visibility = Visibility.Collapsed;
                continue;
            }
            zp.Shape.Visibility = Visibility.Visible;
            Canvas.SetZIndex(zp.Shape, (int)(-dot * 100) + 10); // 浮在基础面上

            var pts = new List<Point>();
            foreach (var c in zp.Corners) pts.Add(Project(c));
            zp.Shape.Points = ConvexHull2D(pts);
        }

        // 将 XYZ 坐标系彻底依附于 ViewCube 真实映射的 3D 原点 (-1, -1, -1)
        var origin3D = new Vector3D(-1, -1, -1);

        _axisX.Visibility = _axisY.Visibility = _axisZ.Visibility = !showAxes ? Visibility.Collapsed : Visibility.Visible;
        _lblX.Visibility = _lblY.Visibility = _lblZ.Visibility = !showAxes ? Visibility.Collapsed : Visibility.Visible;

        var pO = Project(origin3D);
        _axisX.X1 = pO.X; _axisX.Y1 = pO.Y;
        _axisY.X1 = pO.X; _axisY.Y1 = pO.Y;
        _axisZ.X1 = pO.X; _axisZ.Y1 = pO.Y;

        // 线条稍微长出魔方边缘（魔方跨度为 -1 到 1，此处设 1.2 起到突出的参考线效果）
        var pX = Project(new Vector3D(1.2, -1, -1)); _axisX.X2 = pX.X; _axisX.Y2 = pX.Y;
        var pY = Project(new Vector3D(-1, 1.2, -1)); _axisY.X2 = pY.X; _axisY.Y2 = pY.Y;
        var pZ = Project(new Vector3D(-1, -1, 1.2)); _axisZ.X2 = pZ.X; _axisZ.Y2 = pZ.Y;

        // ZIndex 绝对固定：基础面最大不到 100，这里将坐标轴设定在基础面之上，文字图层之下
        Canvas.SetZIndex(_axisX, 150); Canvas.SetZIndex(_axisY, 150); Canvas.SetZIndex(_axisZ, 150);

        void MoveLbl(TextBlock t, Vector3D v) { var p = Project(v); Canvas.SetLeft(t, p.X - 20); Canvas.SetTop(t, p.Y - 8); Canvas.SetZIndex(t, 151); }
        MoveLbl(_lblX, new Vector3D(1.5, -1, -1));
        MoveLbl(_lblY, new Vector3D(-1, 1.5, -1));
        MoveLbl(_lblZ, new Vector3D(-1, -1, 1.5));

        foreach (var kvp in _faceTexts)
        {
            double dot = Vector3D.DotProduct(kvp.Key, look);
            if (dot > -0.001 || !showCube)
            {
                kvp.Value.Visibility = Visibility.Collapsed;
            }
            else
            {
                kvp.Value.Visibility = Visibility.Visible;
                var p = Project(kvp.Key * 1.05);
                Canvas.SetLeft(kvp.Value, p.X - 20);
                Canvas.SetTop(kvp.Value, p.Y - 8);
                // 完全确保所有文本悬浮在坐标轴之上
                Canvas.SetZIndex(kvp.Value, (int)(-dot * 100) + 300);
            }
        }
    }

    private PointCollection ConvexHull2D(List<Point> points)
    {
        if (points.Count <= 3) return new PointCollection(points);
        points = points.OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        var lower = new List<Point>();
        foreach (var p in points)
        {
            while (lower.Count >= 2 && Cross(lower[lower.Count - 2], lower[lower.Count - 1], p) <= 0) lower.RemoveAt(lower.Count - 1);
            lower.Add(p);
        }
        var upper = new List<Point>();
        for (int i = points.Count - 1; i >= 0; i--)
        {
            var p = points[i];
            while (upper.Count >= 2 && Cross(upper[upper.Count - 2], upper[upper.Count - 1], p) <= 0) upper.RemoveAt(upper.Count - 1);
            upper.Add(p);
        }
        lower.RemoveAt(lower.Count - 1);
        upper.RemoveAt(upper.Count - 1);
        lower.AddRange(upper);
        return new PointCollection(lower);
    }

    private double Cross(Point o, Point a, Point b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
}
