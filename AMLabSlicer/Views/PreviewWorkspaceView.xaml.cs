using System.ComponentModel;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using AMLabSlicer.Controls;
using AMLabSlicer.Core.Printers;
using AMLabSlicer.Core.Toolpaths;
using AMLabSlicer.Plugin.Wpf.Localization;
using AMLabSlicer.Models;
using AMLabSlicer.Services;
using AMLabSlicer.ViewModel;
using HelixToolkit.SharpDX;
using HelixToolkit.Wpf.SharpDX;
using MeshGeometry3D = HelixToolkit.SharpDX.MeshGeometry3D;

namespace AMLabSlicer.Views;

public partial class PreviewWorkspaceView : UserControl
{
    private static readonly DependencyProperty DepositPaletteProperty = DependencyProperty.Register(
        "DepositPalette", typeof(DepositPreviewPalette), typeof(PreviewWorkspaceView),
        new PropertyMetadata(null, (owner, args) =>
        {
            if (args.NewValue is DepositPreviewPalette palette)
                ((PreviewWorkspaceView)owner).ApplyDepositPalette(palette);
        }));

    private readonly List<BatchModels> _batches = new();
    private readonly DepositMaterials _depositMaterials = new();
    private readonly ViewportNavigation _navigation;
    private DefaultEffectsManager? _effects;
    private PreviewWorkspaceViewModel? _model;
    private PreviewScene? _scene;
    private ILookup<int, BatchModels>? _layerBatches;
    private int _hoveredLayerIndex = -1;
    private PreviewPositionInput? _wheelTipInput;
    private BatchModels? _partial;
    private MeshGeometryModel3D? _pendingDeposit;
    private (DepositPreviewMesh Batch, int IndexCount, MeshGeometry3D Printed, MeshGeometry3D Pending)? _depositSplit;
    private (PreviewScene Scene, int Start, int End)? _requestedPartial;
    private CancellationTokenSource? _partialBuild;
    private bool _syncingSelection;
    private bool _selectionQueued;
    private ScrollViewer? _sourceScroll;
    private const double SourcePanelMaximum = 520;
    private const double InspectorPanelMaximum = 420;
    private (double Available, double SourceWidth, double InspectorWidth, bool SourceOpen, bool InspectorOpen)? _panelLayout;

    public PreviewWorkspaceView()
    {
        InitializeComponent();
        SetResourceReference(DepositPaletteProperty, "PreviewDepositPalette");
        if (GetValue(DepositPaletteProperty) is not DepositPreviewPalette)
            ApplyDepositPalette(new((Color)FindResource("PreviewDepositColor"), (Color)FindResource("PreviewHoverColor"),
                UserPreferences.DefaultPendingDepositOpacity / 100f));
        _navigation = new ViewportNavigation(Viewport, () => GetCameraFit(includeAuxiliaryMoves: true),
            () => _model?.AppPrefs.ReverseViewZoom ?? true);
        _navigation.Reset(new Point3D(), new Vector3D(-140, 220, -160), near: 0.01);
        ViewCube.Connect(Viewport, _navigation, () => _model?.AppPrefs, () => _model?.GetViewDirections() ?? default);
        Viewport.PreviewMouseDown += (_, args) => _navigation.MouseDown(args);
        Viewport.PreviewMouseMove += (_, args) => _navigation.MouseMove(args);
        Viewport.PreviewMouseUp += (_, args) => _navigation.MouseUp(args);
        Viewport.PreviewMouseWheel += (_, args) => _navigation.MouseWheel(args);
        Viewport.LostMouseCapture += (_, args) =>
        {
            if (ReferenceEquals(args.OriginalSource, Viewport)) _navigation.CancelGesture();
        };
        Loaded += (_, _) =>
        {
            _effects = new DefaultEffectsManager();
            Viewport.EffectsManager = _effects;
            Attach(DataContext as PreviewWorkspaceViewModel);
        };
        Unloaded += (_, _) =>
        {
            _navigation.CancelGesture();
            Attach(null);
            Viewport.EffectsManager = null;
            _effects?.Dispose();
            _effects = null;
        };
        DataContextChanged += (_, args) =>
        {
            if (IsLoaded) Attach(args.NewValue as PreviewWorkspaceViewModel);
        };
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (DataContext is PreviewWorkspaceViewModel model)
            UpdatePanelWidths(model, constraint.Width - PreviewLayout.Margin.Left - PreviewLayout.Margin.Right);
        return base.MeasureOverride(constraint);
    }

    private void UpdatePanelWidths(PreviewWorkspaceViewModel model, double available)
    {
        if (!double.IsFinite(available) || available <= 0) return;
        var layout = (available, model.SourcePanelWidth, model.InspectorPanelWidth, model.IsSourcePanelOpen, model.IsInspectorPanelOpen);
        if (_panelLayout == layout) return;
        _panelLayout = layout;

        double leftDivider = model.IsSourcePanelOpen ? 4 : 0;
        double rightDivider = model.IsInspectorPanelOpen ? 4 : 0;
        double viewportMinimum = ViewportColumn.MinWidth;
        double budget = Math.Max(0, available - viewportMinimum - leftDivider - rightDivider);
        var widths = WorkspacePanelSizing.Fit(available, model.SourcePanelWidth, model.InspectorPanelWidth,
            model.IsSourcePanelOpen, model.IsInspectorPanelOpen, SourcePanelMaximum, viewportMinimum,
            leftMinimum: 195, rightMinimum: 196, rightMaximum: InspectorPanelMaximum);
        SourceSplitterColumn.Width = new GridLength(leftDivider);
        InspectorSplitterColumn.Width = new GridLength(rightDivider);
        SetColumnWidth(SourcePanelColumn, widths.Left, widths.LeftMinimum,
            model.IsSourcePanelOpen ? Math.Min(SourcePanelMaximum, budget - widths.Right) : 0);
        SetColumnWidth(InspectorPanelColumn, widths.Right, widths.RightMinimum,
            model.IsInspectorPanelOpen ? Math.Min(InspectorPanelMaximum, budget - widths.Left) : 0);
    }

    private static void SetColumnWidth(ColumnDefinition column, double width, double minimum, double maximum)
    {
        column.MinWidth = minimum;
        column.MaxWidth = Math.Max(minimum, maximum);
        column.Width = new GridLength(width);
    }

    private void PanelSplitterDragCompleted(object sender, DragCompletedEventArgs args)
    {
        if (!args.Canceled) RememberPanelWidth(sender);
        InvalidateMeasure();
    }

    private void PanelSplitterKeyUp(object sender, KeyEventArgs args)
    {
        if (args.Key is Key.Left or Key.Right) RememberPanelWidth(sender);
    }

    private void RememberPanelWidth(object splitter)
    {
        if (_model is not { } model) return;
        if (ReferenceEquals(splitter, SourceSplitter)) model.SourcePanelWidth = SourcePanelColumn.Width.Value;
        else if (ReferenceEquals(splitter, InspectorSplitter)) model.InspectorPanelWidth = InspectorPanelColumn.Width.Value;
        InvalidateMeasure();
    }

    private void Attach(PreviewWorkspaceViewModel? model)
    {
        if (_model is not null)
        {
            _model.PropertyChanged -= OnModelChanged;
            _model.AppPrefs.PropertyChanged -= OnPreferencesChanged;
        }
        _model = model;
        _panelLayout = null;
        InvalidateMeasure();
        if (model is not null)
        {
            model.PropertyChanged += OnModelChanged;
            model.AppPrefs.PropertyChanged += OnPreferencesChanged;
            _navigation.SetProjection(model.AppPrefs.UseOrthographic);
        }
        _wheelTipInput = null;
        SetScene(model?.Scene);
        UpdateRulerTips();
        UpdatePinnedSourceGroup();
        QueueSelectionSync();
    }

    private void OnPreferencesChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(PreferencesViewModel.UseOrthographic) && _model is { } model)
            _navigation.SetProjection(model.AppPrefs.UseOrthographic);
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(PreviewWorkspaceViewModel.IsSourcePanelOpen)
            or nameof(PreviewWorkspaceViewModel.IsInspectorPanelOpen))
            InvalidateMeasure();
        if (args.PropertyName == nameof(PreviewWorkspaceViewModel.Scene)) SetScene(_model?.Scene);
        else if (args.PropertyName is nameof(PreviewWorkspaceViewModel.SelectionRevision)
            or nameof(PreviewWorkspaceViewModel.VisibilityRevision)) UpdateRange();
        else if (args.PropertyName is nameof(PreviewWorkspaceViewModel.ShowDeposit)
            or nameof(PreviewWorkspaceViewModel.ShowTravel) or nameof(PreviewWorkspaceViewModel.ShowRewind)) SetPoseMarker();
        if (args.PropertyName == nameof(PreviewWorkspaceViewModel.SelectionRevision)) UpdateRulerTips();
        if (args.PropertyName == nameof(PreviewWorkspaceViewModel.Listing)) UpdatePinnedSourceGroup();
        if (args.PropertyName is nameof(PreviewWorkspaceViewModel.ListingIndex)
            or nameof(PreviewWorkspaceViewModel.Listing)) QueueSelectionSync();
    }

    private void QueueSelectionSync()
    {
        if (_selectionQueued) return;
        _selectionQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            _selectionQueued = false;
            if (!IsLoaded || _model is null) return;
            _syncingSelection = true;
            try
            {
                SyncSourceSelection(_model.ListingIndex);
                SyncSelection(LayerList, _model.SelectedGroupIndex);
            }
            finally { _syncingSelection = false; }
        }, DispatcherPriority.DataBind);
    }

    private void SyncSourceSelection(int index)
    {
        bool wasPinned = PinnedSourceGroup.IsVisible;
        if (!SyncSelection(SourceList, index) || wasPinned ||
            SourceList.SelectedItem is not PreviewListingItem { IsHeader: false } item) return;

        // The pinned title reserves a row and can move the selected instruction out of view.
        Dispatcher.InvokeAsync(() =>
        {
            if (PinnedSourceGroup.IsVisible && Equals(SourceList.SelectedItem, item))
                SourceList.ScrollIntoView(item);
        }, DispatcherPriority.ContextIdle);
    }

    private static bool SyncSelection(ListBox list, int index)
    {
        if (index < 0 || index >= list.Items.Count || list.SelectedIndex == index) return false;
        list.SelectedIndex = index;
        list.ScrollIntoView(list.SelectedItem);
        return true;
    }

    private void OnSourceListScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        if (args.OriginalSource is not ScrollViewer scroll) return;
        _sourceScroll = scroll;
        UpdatePinnedSourceGroup();
    }

    private void UpdatePinnedSourceGroup()
    {
        PreviewListingItem? header = null;
        if (_sourceScroll is { } scroll && _model is { Listing: { } listing, SelectedGroupIndex: >= 0 } model)
        {
            int index = model.SelectedGroupIndex;
            if (scroll.VerticalOffset > index && index < listing.Count &&
                listing[index] is PreviewListingItem { IsHeader: true, IsExpanded: true } group)
                header = group;
        }

        if (!Equals(PinnedSourceGroup.Content, header)) PinnedSourceGroup.Content = header;
        PinnedSourceGroup.Visibility = header is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void PinnedSourceGroupClick(object sender, RoutedEventArgs args)
    {
        if (PinnedSourceGroup.Content is not PreviewListingItem header) return;
        if (PinnedSourceGroup.IsKeyboardFocusWithin) SourceList.Focus();
        _model?.SelectGroup(header.GroupIndex, toggle: true);
    }

    private void PinnedSourceGroupWheel(object sender, MouseWheelEventArgs args)
    {
        if (_sourceScroll is not { } scroll) return;
        scroll.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta)
        {
            RoutedEvent = Mouse.MouseWheelEvent
        });
        args.Handled = true;
    }

    private void SourceSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (ReferenceEquals(args.OriginalSource, SourceList) && !_syncingSelection &&
            SourceList.SelectedItem is PreviewListingItem { IsHeader: false } item && _model is { } model)
            model.SelectListingItem(item);
    }

    private void LayerSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (ReferenceEquals(args.OriginalSource, LayerList) && !_syncingSelection &&
            LayerList.SelectedItem is PreviewLayer layer)
            _model?.SelectGroup(layer.Index);
    }

    private void SourceGroupClick(object sender, MouseButtonEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: PreviewListingItem header } && _model is { } model)
        {
            model.SelectGroup(header.GroupIndex, toggle: true);
            args.Handled = true;
        }
    }

    private void SourceKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key is Key.Enter or Key.Space && ToggleSelectedGroup()) args.Handled = true;
    }

    private bool ToggleSelectedGroup()
    {
        if (_syncingSelection || SourceList.SelectedItem is not PreviewListingItem { IsHeader: true } header) return false;
        _model?.SelectGroup(header.GroupIndex, toggle: true);
        return true;
    }

    private void WheelLayer(object sender, MouseWheelEventArgs args)
    {
        if (_model is not { HasLayers: true } model || args.Delta == 0) return;
        (sender as PreviewPositionInput)?.CancelEdit();
        model.LayerNumber += Math.Sign(args.Delta);
        FollowWheelTip(sender, LayerSlider, model.LayerNumber);
        args.Handled = true;
    }

    private void WheelLine(object sender, MouseWheelEventArgs args)
    {
        if (_model is not { HasSource: true } model || args.Delta == 0) return;
        (sender as PreviewPositionInput)?.CancelEdit();
        model.LineNumber += Math.Sign(args.Delta);
        FollowWheelTip(sender, LineSlider, model.LineNumber);
        args.Handled = true;
    }

    private void FollowWheelTip(object sender, PreviewRulerSlider ruler, int value)
    {
        _wheelTipInput = sender as PreviewPositionInput;
        if (_wheelTipInput is null) ruler.FollowWheelSelection(value);
        UpdateRulerTips();
    }

    private void OnRulerInputMouseLeave(object sender, MouseEventArgs args)
    {
        if (!ReferenceEquals(sender, _wheelTipInput)) return;
        _wheelTipInput = null;
        UpdateRulerTips();
    }

    private void OnLayerHoverChanged(object? sender, EventArgs args)
    {
        UpdateHoveredLayer();
        UpdateLayerRulerTip();
    }

    private void OnLineHoverChanged(object? sender, EventArgs args)
    {
        UpdateHoveredPose();
        UpdateLineRulerTip();
    }

    private void RulerPlacementChanged(object sender, SizeChangedEventArgs args) => UpdateRulerTips();

    private void UpdateRulerTips()
    {
        UpdateLayerRulerTip();
        UpdateLineRulerTip();
    }

    private void UpdateLayerRulerTip()
    {
        int? value = null;
        string? text = null;
        if (_model is { HasLayers: true } model)
        {
            value = WheelTipFrom(LayerInput) ? model.LayerNumber : LayerSlider.HoverValue;
            int index = (value ?? -1) - model.LayerMinimum;
            if (index >= 0 && index < model.Layers.Count)
                text = UiText.Current.Translate(model.Layers[index].Title);
        }
        PlaceRulerTip(LayerSlider, LayerRulerTip, LayerRulerTipText, value, text);
    }

    private void UpdateLineRulerTip()
    {
        int? value = _model is { } model ? (WheelTipFrom(LineInput) ? model.LineNumber : LineSlider.HoverValue) : null;
        string? text = value is { } row ? _model?.GetLinePreviewText(row) : null;
        if (text is not null && string.IsNullOrWhiteSpace(text)) text = UiText.Current.Translate("空行");
        PlaceRulerTip(LineSlider, LineRulerTip, LineRulerTipText, value, text);
    }

    private bool WheelTipFrom(PreviewPositionInput input) =>
        _wheelTipInput is { IsVisible: true } && ReferenceEquals(_wheelTipInput, input);

    private void PlaceRulerTip(PreviewRulerSlider slider, Border tip, TextBlock label, int? position, string? text)
    {
        const double edge = 4;
        const double gap = 8;
        if (tip is null || RulerOverlay is null) return;
        double width = RulerOverlay.ActualWidth;
        double height = RulerOverlay.ActualHeight;
        if (text is null || position is not { } value || !slider.IsVisible ||
            width <= 2 * edge || height <= 2 * edge)
        {
            tip.Visibility = Visibility.Collapsed;
            return;
        }

        tip.MaxWidth = Math.Min(width - 2 * edge, (double)FindResource("UiToolTipMaxWidth"));
        tip.MaxHeight = height - 2 * edge;
        label.Text = text;
        tip.Visibility = Visibility.Visible;
        tip.Measure(new Size(tip.MaxWidth, tip.MaxHeight));
        var size = tip.DesiredSize;
        double tick = slider.GetTickPosition(value);
        bool layer = slider.Orientation == Orientation.Vertical;
        var anchor = slider.TranslatePoint(layer ? new Point(slider.ActualWidth + gap, tick) : new Point(tick, -gap), RulerOverlay);
        double left = layer ? anchor.X : anchor.X - size.Width / 2;
        double top = anchor.Y - (layer ? size.Height / 2 : size.Height);
        Canvas.SetLeft(tip, Math.Clamp(left, edge, Math.Max(edge, width - size.Width - edge)));
        Canvas.SetTop(tip, Math.Clamp(top, edge, Math.Max(edge, height - size.Height - edge)));
    }

    private void UpdateHoveredLayer()
    {
        if (_layerBatches is not { } layers || _model is not { } model) return;
        int candidate = LayerSlider.HoverValue is { } number ? number - model.LayerMinimum : -1;
        int group = candidate != model.SelectedGroupIndex && candidate >= 0 && candidate < model.Layers.Count &&
            model.Layers[candidate].IsVisible ? candidate : -1;
        if (group == _hoveredLayerIndex) return;

        foreach (var batch in layers[_hoveredLayerIndex]) batch.SetHovered(false);
        _hoveredLayerIndex = group;
        foreach (var batch in layers[group]) batch.SetHovered(true);
    }

    private void UpdateHoveredPose()
    {
        HoverPoseMarker.Geometry = null;
        if (_scene is not { } scene || _model is not { } model ||
            LineSlider.HoverValue is not { } row || row == model.LineNumber ||
            model.SelectedGroupIndex < 0 || model.SelectedGroupIndex >= model.Layers.Count) return;

        var group = model.Layers[model.SelectedGroupIndex];
        if (!group.IsVisible || row < 1 || row > group.Count) return;
        int sourceLine = group.First + row - 1;
        int moveIndex = scene.Path.Source is null
            ? sourceLine - 1
            : PreviewWorkspaceViewModel.FindMoveBefore(scene.Path, sourceLine);
        if (moveIndex < scene.Path.Moves.Count &&
            (scene.Path.Source is null || scene.Path.Moves[moveIndex].SourceLine == sourceLine))
            HoverPoseMarker.Geometry = CreatePoseMarker(scene, model, moveIndex, scale: 0.75f);
    }

    private void SetScene(PreviewScene? scene)
    {
        ClearPartialRequest();
        _scene = scene;
        _layerBatches = null;
        _hoveredLayerIndex = -1;
        _batches.Clear();
        DepositGroup.Children.Clear();
        _pendingDeposit = null;
        _depositSplit = null;
        TravelGroup.Children.Clear();
        RewindGroup.Children.Clear();
        _partial = null;
        PoseMarker.Geometry = null;
        HoverPoseMarker.Geometry = null;
        Platform.Geometry = scene?.Platform;
        if (scene is null) return;
        foreach (var batch in scene.Batches)
            _batches.Add(AddBatch(batch, Visibility.Collapsed, highlighted: false));
        _pendingDeposit = AddDeposit(null, Visibility.Collapsed);
        _layerBatches = scene.Batches.Select((batch, index) => (batch.GroupIndex, Models: _batches[index]))
            .ToLookup(batch => batch.GroupIndex, batch => batch.Models);
        UpdateRange();
        int cameraRevision = _navigation.Revision;
        Dispatcher.InvokeAsync(() =>
        {
            if (IsLoaded && ReferenceEquals(_scene, scene) && _navigation.Revision == cameraRevision)
                Fit(includeAuxiliaryMoves: false);
        }, DispatcherPriority.Loaded);
    }

    private void UpdateRange()
    {
        ClearPartialRequest();
        RemovePartial();
        if (_scene is not { } scene || _model is not { } model) return;
        int shown = model.ActiveMoveEnd;
        MeshGeometry3D? pending = null;
        for (int i = 0; i < _batches.Count; i++)
        {
            var batch = scene.Batches[i];
            bool visible = batch.GroupIndex < model.Layers.Count && model.Layers[batch.GroupIndex].IsVisible;
            bool selected = visible && batch.GroupIndex == model.SelectedGroupIndex;
            bool printed = batch.End <= shown;
            var geometry = batch.Deposit?.Geometry;
            if (visible && batch.Deposit is { } deposit && batch.Start < shown && shown < batch.End)
            {
                int printedIndices = deposit.IndexEnds[shown - batch.Start];
                int totalIndices = deposit.Geometry.Indices!.Count;
                printed = printedIndices > 0;
                if (printed && printedIndices < totalIndices)
                {
                    if (_depositSplit is not { } split || !ReferenceEquals(split.Batch, deposit) || split.IndexCount != printedIndices)
                        _depositSplit = (deposit, printedIndices, deposit.Slice(0, printedIndices), deposit.Slice(printedIndices, totalIndices));
                    geometry = _depositSplit.Value.Printed;
                    pending = _depositSplit.Value.Pending;
                }
            }
            _batches[i].SetAppearance(visible, selected && batch.End <= shown, printed, geometry);
            if (selected && batch.Start < shown && shown < batch.End && (batch.Travel is not null || batch.Rewind is not null))
                _requestedPartial = (scene, batch.Start, shown);
        }
        if (_pendingDeposit is { } pendingModel)
        {
            if (!ReferenceEquals(pendingModel.Geometry, pending)) pendingModel.Geometry = pending;
            pendingModel.Visibility = pending is null ? Visibility.Collapsed : Visibility.Visible;
        }
        if (pending is null) _depositSplit = null;
        if (_requestedPartial is not null && _partialBuild is null) _ = UpdatePartialAsync();
        UpdateHoveredLayer();
        SetPoseMarker();
    }

    private void ClearPartialRequest()
    {
        _requestedPartial = null;
        _partialBuild?.Cancel();
    }

    private async Task UpdatePartialAsync()
    {
        // Keep one partial build in flight and replace its queued successor with the latest slider value.
        while (_requestedPartial is { } request)
        {
            _requestedPartial = null;
            using var build = new CancellationTokenSource();
            _partialBuild = build;
            try
            {
                var scene = request.Scene;
                var geometry = await Task.Run(() => ToolpathPreviewGeometry.TryBuildBatch(
                    scene.Path, scene.Workpiece, scene.AngleStep, request.Start, request.End, build.Token));
                if (geometry is not null && !build.IsCancellationRequested)
                    _partial = AddBatch(geometry, Visibility.Visible, highlighted: true);
            }
            finally
            {
                _partialBuild = null;
            }
        }
    }

    private void RemovePartial()
    {
        if (_partial is not { } partial) return;
        if (partial.Travel is { } travel) TravelGroup.Children.Remove(travel);
        if (partial.Rewind is { } rewind) RewindGroup.Children.Remove(rewind);
        _partial = null;
    }

    private void SetPoseMarker()
    {
        PoseMarker.Geometry = null;
        if (_scene is { } scene && _model is { SelectedMoveIndex: >= 0 } model &&
            model.SelectedMoveIndex < scene.Path.Moves.Count && model.SelectedGroupIndex >= 0 &&
            model.SelectedGroupIndex < model.Layers.Count && model.Layers[model.SelectedGroupIndex].IsVisible)
            PoseMarker.Geometry = CreatePoseMarker(scene, model, model.SelectedMoveIndex);
        UpdateHoveredPose();
    }

    private static LineGeometry3D? CreatePoseMarker(PreviewScene scene, PreviewWorkspaceViewModel model,
        int moveIndex, float scale = 1)
    {
        var move = scene.Path.Moves[moveIndex];
        bool visible = move.Kind switch
        {
            ToolpathMoveKind.Deposit => model.ShowDeposit,
            ToolpathMoveKind.Travel => model.ShowTravel,
            _ => model.ShowRewind
        };
        if (!visible) return null;
        var pose = move.To;
        var sampler = scene.Workpiece ? new CradleRelativeKinematics.Sampler() : null;
        var (point, axis) = ToolpathPreviewGeometry.Project(pose, sampler);
        var bounds = scene.FitBounds(false, false);
        float size = Math.Clamp((bounds.Maximum - bounds.Minimum).Length() * 0.1f, 2, 12) * scale;
        var lines = new LineBuilder();
        lines.AddLine(point - Vector3.UnitX * size * 0.15f, point + Vector3.UnitX * size * 0.15f);
        lines.AddLine(point - Vector3.UnitY * size * 0.15f, point + Vector3.UnitY * size * 0.15f);
        if (scene.Path.HasRotaryAxes) lines.AddLine(point, point + axis * size);
        else lines.AddLine(point - Vector3.UnitZ * size * 0.15f, point + Vector3.UnitZ * size * 0.15f);
        return lines.ToLineGeometry3D();
    }

    private BatchModels AddBatch(PreviewBatch batch, Visibility visibility, bool highlighted) => new(
        batch.Deposit is { } mesh ? AddDeposit(mesh.Geometry, visibility) : null,
        AddLines(TravelGroup, batch.Travel, highlighted ? "PreviewTravelColor" : "PreviewTravelMutedColor", 1, visibility),
        AddLines(RewindGroup, batch.Rewind, highlighted ? "PreviewRewindColor" : "PreviewRewindMutedColor", 1.4, visibility),
        _depositMaterials);

    private MeshGeometryModel3D AddDeposit(MeshGeometry3D? geometry, Visibility visibility)
    {
        var model = new MeshGeometryModel3D
        {
            Geometry = geometry, Visibility = visibility, IsHitTestVisible = false, IsTransparent = true,
            CullMode = SharpDX.Direct3D11.CullMode.Back, Material = _depositMaterials.Pending
        };
        DepositGroup.Children.Add(model);
        return model;
    }

    private void ApplyDepositPalette(DepositPreviewPalette palette)
    {
        _depositMaterials.Apply(palette);
        Viewport?.InvalidateRender();
    }

    private static LineGeometryModel3D? AddLines(GroupModel3D group, LineGeometry3D? geometry, string color,
        double thickness, Visibility visibility)
    {
        if (geometry is null) return null;
        var model = new LineGeometryModel3D
        {
            Geometry = geometry, Thickness = thickness, Visibility = visibility, IsHitTestVisible = false
        };
        model.SetResourceReference(LineGeometryModel3D.ColorProperty, color);
        group.Children.Add(model);
        return model;
    }

    private void FitPath(object sender, RoutedEventArgs args) => Fit(includeAuxiliaryMoves: true);

    private void Fit(bool includeAuxiliaryMoves)
    {
        if (_scene is not null) _navigation.Fit(GetCameraFit(includeAuxiliaryMoves));
    }

    private ViewportFit GetCameraFit(bool includeAuxiliaryMoves)
    {
        var bounds = _scene?.FitBounds(includeAuxiliaryMoves && _model?.ShowTravel == true,
            includeAuxiliaryMoves && _model?.ShowRewind == true)
            ?? new PreviewBounds(new Vector3(-60, -60, -60), new Vector3(60, 60, 60));
        var center = (bounds.Minimum + bounds.Maximum) / 2;
        double radius = Math.Max(1, (bounds.Maximum - bounds.Minimum).Length() / 2);
        double aspect = Math.Max(1, Viewport.ActualWidth) / Math.Max(1, Viewport.ActualHeight);
        double limitingAngle = Math.Atan(Math.Tan(Math.PI / 8) * Math.Min(1, aspect));
        double distance = radius * 1.12 / Math.Sin(limitingAngle);
        return new ViewportFit(new Point3D(center.X, center.Y, center.Z), distance, 2.24 * radius * Math.Max(1, aspect));
    }

    private sealed class DepositMaterials
    {
        public PhongMaterial Pending { get; } = Create();
        private PhongMaterial Printed { get; } = Create();
        private PhongMaterial PendingHover { get; } = Create();
        private PhongMaterial PrintedHover { get; } = Create();

        public void Apply(DepositPreviewPalette palette)
        {
            SetDiffuse(Printed, palette.Deposit, 1);
            SetDiffuse(Pending, palette.Deposit, palette.PendingOpacity);
            SetDiffuse(PrintedHover, palette.Hover, 1);
            SetDiffuse(PendingHover, palette.Hover, palette.PendingOpacity);
        }

        public PhongMaterial For(bool printed, bool hovered) => (printed, hovered) switch
        {
            (true, true) => PrintedHover,
            (true, false) => Printed,
            (false, true) => PendingHover,
            _ => Pending
        };

        private static void SetDiffuse(PhongMaterial material, Color color, float alpha) =>
            material.DiffuseColor = new(color.R / 255f, color.G / 255f, color.B / 255f, alpha);

        private static PhongMaterial Create() => new()
        {
            AmbientColor = new(.33f, .33f, .33f, 1),
            SpecularColor = new(.08f, .08f, .08f, 1),
            SpecularShininess = 18
        };
    }

    private sealed record BatchModels(MeshGeometryModel3D? Deposit, LineGeometryModel3D? Travel,
        LineGeometryModel3D? Rewind, DepositMaterials Materials)
    {
        private bool _visible;
        private bool _highlighted;
        private bool _hovered;
        private bool _printed;

        public void SetHovered(bool value)
        {
            if (_hovered == value) return;
            _hovered = value;
            ApplyAppearance();
        }

        public void SetAppearance(bool show, bool highlighted, bool printed, MeshGeometry3D? geometry)
        {
            if (Deposit is { } mesh && !ReferenceEquals(mesh.Geometry, geometry)) mesh.Geometry = geometry;
            if (_visible == show && _highlighted == highlighted && _printed == printed) return;
            _visible = show;
            _highlighted = highlighted;
            _printed = printed;
            ApplyAppearance();
        }

        private void ApplyAppearance()
        {
            if (Deposit is { } mesh)
            {
                mesh.Visibility = _visible ? Visibility.Visible : Visibility.Collapsed;
                mesh.IsTransparent = !_printed;
                mesh.Material = Materials.For(_printed, _hovered);
            }
            Set(Travel, "PreviewTravelColor", "PreviewTravelMutedColor", 1);
            Set(Rewind, "PreviewRewindColor", "PreviewRewindMutedColor", 1.4);
            void Set(LineGeometryModel3D? model, string active, string muted, double width)
            {
                if (model is null) return;
                model.Visibility = _visible ? Visibility.Visible : Visibility.Collapsed;
                model.SetResourceReference(LineGeometryModel3D.ColorProperty,
                    _hovered ? "PreviewHoverColor" : _highlighted ? active : muted);
                model.Thickness = _hovered ? Math.Max(1.6, width) : _highlighted ? width : Math.Max(0.65, width - 0.9);
            }
        }
    }
}
