using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using HelixToolkit.Wpf.SharpDX;
using HxOrtho = HelixToolkit.Wpf.SharpDX.OrthographicCamera;
using HxPersp = HelixToolkit.Wpf.SharpDX.PerspectiveCamera;
using HxProjection = HelixToolkit.Wpf.SharpDX.ProjectionCamera;

namespace AMLabSlicer.Controls;

internal readonly record struct ViewportFit(Point3D Center, double Distance, double Width);

internal sealed class ViewportNavigation(Viewport3DX viewport, Func<ViewportFit> fitTarget, Func<bool> reverseZoom)
{
    private enum Gesture { None, Rotate, Pan, Snap }

    private static readonly Vector3D Up = new(0, 0, 1);
    private static readonly Vector3D[] StandardDirections =
        [new(1, 0, 0), new(-1, 0, 0), new(0, 1, 0), new(0, -1, 0), new(0, 0, 1), new(0, 0, -1)];
    private Gesture _gesture;
    private Window? _altGestureWindow;
    private Point _lastPointer;
    private Point3D _pivot;

    public int Revision { get; private set; }

    public void Reset(Point3D center, Vector3D look, bool orthographic = false, double width = 400,
        double near = 0.5, double far = 5000)
    {
        CancelGesture();
        Revision++;
        _pivot = center;
        HxProjection camera = orthographic ? new HxOrtho { Width = width } : new HxPersp { FieldOfView = 45 };
        camera.Position = center - look;
        camera.LookDirection = look;
        camera.UpDirection = Up;
        camera.NearPlaneDistance = near;
        camera.FarPlaneDistance = far;
        viewport.Camera = camera;
    }

    public void MouseDown(MouseButtonEventArgs args)
    {
        if (args.ChangedButton != MouseButton.Middle) return;
        if (BeginGesture(args.GetPosition(viewport), Keyboard.Modifiers))
        {
            if (!viewport.CaptureMouse()) CancelGesture();
            else if (_gesture == Gesture.Snap) SuppressAltMenuActivation();
        }
        args.Handled = true;
    }

    private void SuppressAltMenuActivation()
    {
        if (_altGestureWindow != null || Window.GetWindow(viewport) is not { } window) return;
        _altGestureWindow = window;
        window.PreviewKeyUp += OnAltGestureKeyUp;
        window.Deactivated += OnAltGestureWindowDeactivated;
        viewport.Unloaded += OnAltGestureViewportUnloaded;
    }

    private void OnAltGestureKeyUp(object sender, KeyEventArgs args)
    {
        var key = args.Key == Key.System ? args.SystemKey : args.Key;
        if (key is not (Key.LeftAlt or Key.RightAlt)) return;

        // WPF may enter menu mode on Alt release even after a handled middle-button gesture.
        args.Handled = true;
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) StopSuppressingAltMenuActivation();
    }

    private void OnAltGestureWindowDeactivated(object? sender, EventArgs args) => StopSuppressingAltMenuActivation();

    private void OnAltGestureViewportUnloaded(object sender, RoutedEventArgs args) => StopSuppressingAltMenuActivation();

    private void StopSuppressingAltMenuActivation()
    {
        if (_altGestureWindow is not { } window) return;
        window.PreviewKeyUp -= OnAltGestureKeyUp;
        window.Deactivated -= OnAltGestureWindowDeactivated;
        viewport.Unloaded -= OnAltGestureViewportUnloaded;
        _altGestureWindow = null;
    }

    public void MouseMove(MouseEventArgs args)
    {
        if (_gesture == Gesture.None) return;
        MoveGesture(args.GetPosition(viewport));
        args.Handled = true;
    }

    public void MouseUp(MouseButtonEventArgs args)
    {
        if (args.ChangedButton != MouseButton.Middle || _gesture == Gesture.None) return;
        EndGesture(args.GetPosition(viewport));
        args.Handled = true;
    }

    public void MouseWheel(MouseWheelEventArgs args)
    {
        if (args.Delta == 0) return;
        Zoom(reverseZoom() ? args.Delta > 0 : args.Delta < 0);
        args.Handled = true;
    }

    internal bool BeginGesture(Point pointer, ModifierKeys modifiers)
    {
        Revision++;
        if (modifiers.HasFlag(ModifierKeys.Control))
        {
            var direction = new Vector3D(-1, 1, -1);
            direction.Normalize();
            MoveTo(direction, Up, fitTarget(), animate: true);
            return false;
        }

        _lastPointer = pointer;
        _gesture = modifiers.HasFlag(ModifierKeys.Alt) ? Gesture.Snap
            : modifiers.HasFlag(ModifierKeys.Shift) ? Gesture.Pan : Gesture.Rotate;
        return true;
    }

    internal void MoveGesture(Point pointer)
    {
        if (_gesture is not (Gesture.Rotate or Gesture.Pan)) return;
        var delta = pointer - _lastPointer;
        _lastPointer = pointer;
        if (delta.LengthSquared < 1e-8) return;
        Revision++;
        if (_gesture == Gesture.Rotate) Rotate(delta);
        else Pan(delta);
    }

    internal void EndGesture(Point pointer)
    {
        bool snap = _gesture == Gesture.Snap;
        var delta = pointer - _lastPointer;
        CancelGesture();
        if (!snap) return;
        if (delta.Length < 10) Fit(fitTarget(), animate: true);
        else Swipe(delta);
    }

    public void CancelGesture()
    {
        if (_gesture == Gesture.None) return;
        _gesture = Gesture.None;
        if (viewport.IsMouseCaptured) viewport.ReleaseMouseCapture();
    }

    public void SetProjection(bool orthographic)
    {
        if (viewport.Camera is not HxProjection current || orthographic == (current is HxOrtho)) return;
        Revision++;
        StopTransition(current);
        var look = current.LookDirection;
        double distance = look.Length;
        if (distance < 0.001) return;
        var target = current.Position + look;
        var direction = look / distance;
        HxProjection next;
        if (current is HxOrtho ortho)
        {
            var perspective = new HxPersp { FieldOfView = 45 };
            distance = Math.Max(ortho.Width / (2 * HorizontalTangent(perspective)), 0.001);
            next = perspective;
        }
        else
        {
            double tangent = HorizontalTangent((HxPersp)current);
            next = new HxOrtho { Width = 2 * distance * tangent };
        }
        next.Position = target - direction * distance;
        next.LookDirection = direction * distance;
        next.UpDirection = current.UpDirection;
        next.NearPlaneDistance = current.NearPlaneDistance;
        next.FarPlaneDistance = current.FarPlaneDistance;
        next.CreateLeftHandSystem = current.CreateLeftHandSystem;
        _pivot = target;
        viewport.Camera = next;
    }

    public void SnapTo(Vector3D outward)
    {
        var look = -outward;
        look.Normalize();
        SetProjection(orthographic: true);
        var right = Vector3D.CrossProduct(look, Up);
        var up = right.LengthSquared < 0.001 ? new Vector3D(0, 1, 0) : Vector3D.CrossProduct(right, look);
        up.Normalize();
        MoveTo(look, up, fitTarget(), animate: true);
    }

    public void Fit(ViewportFit target, bool animate = false)
    {
        if (viewport.Camera is not HxProjection camera || camera.LookDirection.LengthSquared < 1e-8) return;
        var look = camera.LookDirection;
        look.Normalize();
        MoveTo(look, camera.UpDirection, target, animate);
    }

    private void Rotate(Vector delta)
    {
        SetProjection(orthographic: false);
        if (viewport.Camera is not HxProjection camera) return;
        StopTransition(camera);
        var look = camera.LookDirection;
        var up = camera.UpDirection;
        up.Normalize();
        var right = Vector3D.CrossProduct(look, up);
        right.Normalize();
        var yaw = new RotateTransform3D(new AxisAngleRotation3D(up, -delta.X * 0.3)).Value;
        var pitch = new RotateTransform3D(new AxisAngleRotation3D(right, -delta.Y * 0.3)).Value;
        camera.LookDirection = pitch.Transform(yaw.Transform(look));
        camera.UpDirection = pitch.Transform(yaw.Transform(up));
        camera.Position = _pivot + pitch.Transform(yaw.Transform(camera.Position - _pivot));
    }

    private void Pan(Vector delta)
    {
        if (viewport.Camera is not HxProjection camera || viewport.ActualWidth <= 0) return;
        StopTransition(camera);
        var look = camera.LookDirection;
        var right = Vector3D.CrossProduct(look, camera.UpDirection);
        right.Normalize();
        var up = Vector3D.CrossProduct(right, look);
        up.Normalize();
        double width = camera is HxOrtho ortho ? ortho.Width : 2 * look.Length * HorizontalTangent((HxPersp)camera);
        var shift = (right * -delta.X + up * delta.Y) * (width / viewport.ActualWidth);
        camera.Position += shift;
        _pivot += shift;
    }

    internal void Zoom(bool zoomIn)
    {
        if (viewport.Camera is not HxProjection camera) return;
        Revision++;
        StopTransition(camera);
        double scale = zoomIn ? 0.85 : 1.15;
        if (camera is HxOrtho ortho)
        {
            ortho.Width = Math.Max(0.1, ortho.Width * scale);
            return;
        }
        var look = camera.LookDirection;
        double distance = look.Length;
        if (distance < 1e-8) return;
        var target = camera.Position + look;
        look *= Math.Max(camera.NearPlaneDistance * 2, distance * scale) / distance;
        camera.Position = target - look;
        camera.LookDirection = look;
        _pivot = target;
    }

    private void Swipe(Vector delta)
    {
        if (viewport.Camera is not HxProjection camera) return;
        var look = camera.LookDirection;
        var up = camera.UpDirection;
        up.Normalize();
        var right = Vector3D.CrossProduct(look, up);
        right.Normalize();
        var swipe = right * delta.X - up * delta.Y;
        var direction = StandardDirections.MaxBy(axis => Vector3D.DotProduct(axis, swipe));
        SnapTo(-direction);
    }

    private double HorizontalTangent(HxPersp camera)
    {
        double aspect = Math.Max(1, viewport.ActualWidth) / Math.Max(1, viewport.ActualHeight);
        var projection = camera.CreateProjectionMatrix(aspect);
        return 1 / projection.M11;
    }

    private void MoveTo(Vector3D look, Vector3D up, ViewportFit target, bool animate)
    {
        if (viewport.Camera is not HxProjection camera) return;
        Revision++;
        StopTransition(camera);
        _pivot = target.Center;
        var oldPosition = camera.Position;
        var oldLook = camera.LookDirection;
        var oldUp = camera.UpDirection;
        var newLook = look * target.Distance;
        var newPosition = target.Center - newLook;
        camera.Position = newPosition;
        camera.LookDirection = newLook;
        camera.UpDirection = up;
        if (animate)
        {
            var easing = new CubicEase { EasingMode = EasingMode.EaseInOut };
            var duration = TimeSpan.FromMilliseconds(300);
            camera.BeginAnimation(HxProjection.PositionProperty, new Point3DAnimation(oldPosition, newPosition, duration) { EasingFunction = easing, FillBehavior = FillBehavior.Stop });
            camera.BeginAnimation(HxProjection.LookDirectionProperty, new Vector3DAnimation(oldLook, newLook, duration) { EasingFunction = easing, FillBehavior = FillBehavior.Stop });
            camera.BeginAnimation(HxProjection.UpDirectionProperty, new Vector3DAnimation(oldUp, up, duration) { EasingFunction = easing, FillBehavior = FillBehavior.Stop });
        }
        if (camera is HxOrtho ortho)
        {
            double oldWidth = ortho.Width;
            ortho.Width = target.Width;
            if (animate)
                ortho.BeginAnimation(HxOrtho.WidthProperty, new DoubleAnimation(oldWidth, target.Width, TimeSpan.FromMilliseconds(300))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }, FillBehavior = FillBehavior.Stop });
        }
    }

    private void StopTransition(HxProjection camera)
    {
        if (!camera.HasAnimatedProperties) return;
        var position = camera.Position;
        var look = camera.LookDirection;
        var up = camera.UpDirection;
        camera.BeginAnimation(HxProjection.PositionProperty, null);
        camera.BeginAnimation(HxProjection.LookDirectionProperty, null);
        camera.BeginAnimation(HxProjection.UpDirectionProperty, null);
        camera.Position = position;
        camera.LookDirection = look;
        camera.UpDirection = up;
        if (camera is HxOrtho ortho)
        {
            double width = ortho.Width;
            ortho.BeginAnimation(HxOrtho.WidthProperty, null);
            ortho.Width = width;
        }
        _pivot = position + look;
    }
}
