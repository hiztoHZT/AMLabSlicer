using AMLabSlicer.Services;
using AMLabSlicer.Controls;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Media3D;
using System.Windows.Media;
using System.Windows;
using HelixToolkit.SharpDX;
using HelixToolkit.Wpf.SharpDX;
using AMLabSlicer.ViewModel;
using HelixToolkit.SharpDX.Model.Scene;
using AMLabSlicer.Commands;
using System.Numerics;
using System.Linq;
using System.Collections.Generic;
using AMLabSlicer.Core.Commands;
using HxMesh = HelixToolkit.SharpDX.MeshGeometry3D;
using HxHit  = HelixToolkit.SharpDX.HitTestResult;
using HxLine = HelixToolkit.SharpDX.LineGeometry3D;

namespace AMLabSlicer.Views
{
    public partial class ModelPreviewView : UserControl
    {
        // ══════════════════════════════════════
        // 依赖属性
        // ══════════════════════════════════════
        public static readonly DependencyProperty SelectedNodeProperty =
            DependencyProperty.Register(nameof(SelectedNode), typeof(SceneNode),
                typeof(ModelPreviewView), new PropertyMetadata(null, OnSelectedNodeChanged));

        public SceneNode? SelectedNode
        {
            get => (SceneNode?)GetValue(SelectedNodeProperty);
            set => SetValue(SelectedNodeProperty, value);
        }

        public static readonly DependencyProperty IsManipulatorVisibleProperty =
            DependencyProperty.Register(nameof(IsManipulatorVisible), typeof(bool),
                typeof(ModelPreviewView), new PropertyMetadata(false));

        public bool IsManipulatorVisible
        {
            get => (bool)GetValue(IsManipulatorVisibleProperty);
            set => SetValue(IsManipulatorVisibleProperty, value);
        }

        public static readonly DependencyProperty ObjectHighlightTransformProperty =
            DependencyProperty.Register(nameof(ObjectHighlightTransform), typeof(System.Windows.Media.Media3D.Transform3D),
                typeof(ModelPreviewView), new PropertyMetadata(System.Windows.Media.Media3D.Transform3D.Identity, OnHighlightBoundsChanged));

        public System.Windows.Media.Media3D.Transform3D ObjectHighlightTransform
        {
            get => (System.Windows.Media.Media3D.Transform3D)GetValue(ObjectHighlightTransformProperty);
            set => SetValue(ObjectHighlightTransformProperty, value);
        }

        public static readonly DependencyProperty ObjectHighlightGeometryProperty =
            DependencyProperty.Register(nameof(ObjectHighlightGeometry), typeof(HxLine),
                typeof(ModelPreviewView), new PropertyMetadata(null, OnHighlightBoundsChanged));

        public HxLine? ObjectHighlightGeometry
        {
            get => (HxLine?)GetValue(ObjectHighlightGeometryProperty);
            set => SetValue(ObjectHighlightGeometryProperty, value);
        }

        public static readonly DependencyProperty IsObjectHighlightVisibleProperty =
            DependencyProperty.Register(nameof(IsObjectHighlightVisible), typeof(bool),
                typeof(ModelPreviewView), new PropertyMetadata(false));

        public bool IsObjectHighlightVisible
        {
            get => (bool)GetValue(IsObjectHighlightVisibleProperty);
            set => SetValue(IsObjectHighlightVisibleProperty, value);
        }

        public static readonly DependencyProperty ModalConstraintGeometryProperty =
            DependencyProperty.Register(nameof(ModalConstraintGeometry), typeof(HxLine),
                typeof(ModelPreviewView), new PropertyMetadata(null));

        public HxLine? ModalConstraintGeometry
        {
            get => (HxLine?)GetValue(ModalConstraintGeometryProperty);
            set => SetValue(ModalConstraintGeometryProperty, value);
        }

        public static readonly DependencyProperty ModalConstraintColorProperty =
            DependencyProperty.Register(nameof(ModalConstraintColor), typeof(System.Windows.Media.Color),
                typeof(ModelPreviewView), new PropertyMetadata(System.Windows.Media.Colors.Transparent));

        public System.Windows.Media.Color ModalConstraintColor
        {
            get => (System.Windows.Media.Color)GetValue(ModalConstraintColorProperty);
            set => SetValue(ModalConstraintColorProperty, value);
        }

        public static readonly DependencyProperty ModeInfoTextProperty =
            DependencyProperty.Register(nameof(ModeInfoText), typeof(string),
                typeof(ModelPreviewView), new PropertyMetadata("模式：物体模式"));

        public string ModeInfoText
        {
            get => (string)GetValue(ModeInfoTextProperty);
            set => SetValue(ModeInfoTextProperty, value);
        }

        public static readonly DependencyProperty SelectionInfoTextProperty =
            DependencyProperty.Register(nameof(SelectionInfoText), typeof(string),
                typeof(ModelPreviewView), new PropertyMetadata(string.Empty));

        public string SelectionInfoText
        {
            get => (string)GetValue(SelectionInfoTextProperty);
            set => SetValue(SelectionInfoTextProperty, value);
        }

        /// <summary>选中节点变化时：更新工具栏/Manipulator 可见性。</summary>
        private static void OnSelectedNodeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var v = (ModelPreviewView)d;
            if (!v._syncingSelection && v.GetVM() is { } workspace)
            {
                workspace.SelectObject(e.NewValue as SceneNode);
                if (!ReferenceEquals(workspace.ActiveSelection?.Node, e.NewValue))
                { v._syncingSelection = true; try { v.SelectedNode = workspace.ActiveSelection?.Node; } finally { v._syncingSelection = false; } return; }
            }
            bool hasNode = e.NewValue != null;

            // 若正在变换，切换/取消选中时先静默还原（不记 Undo）
            if (!string.IsNullOrEmpty(v._activeTransformKey))
                v.DeactivateTransform(commit: false);

            v.IsManipulatorVisible = hasNode;
            v.RefreshToolbarEnabled();


            // 选中新物体后，刷新输入栏到新物体的当前值（若输入栏当前不可见则忽略）
            if (hasNode && v.TransformInputBar.Visibility == Visibility.Visible)
                v.PopulateInputBar();

            v.RefreshObjectHighlight();
            v.UpdateStatusInfo();
        }

        // ══════════════════════════════════════
        // 内部状态
        // ══════════════════════════════════════
        public AMLabSlicer.Core.Commands.CommandManager CommandDispatcher =>
            _attachedWorkspace?.History ?? _detachedHistory;
        private readonly AMLabSlicer.Core.Commands.CommandManager _detachedHistory = new();
        private PrepareWorkspaceViewModel? _attachedWorkspace;

        private readonly ViewportNavigation _navigation;
        private PreferencesViewModel? _prefs;

        // ── Gizmo 位置跟踪 ──────────────────────────
        private bool      _gizmoUpdating;              // 防止 SceneNode 矩阵赋值触发反向回调
        private Matrix4x4 _gizmoLastMatrix = Matrix4x4.Identity; // 上次 GizmoAnchor SceneNode 矩阵
        private bool      _inGizmoDrag;                // 是否正在拖拽 Gizmo


        // ── Blender-style 模态状态 ──
        private bool      _isModalTransformActive = false;
        private string    _modalMode = "";           // "G", "R", "S"
        private string    _modalAxis = "";           // "", "X", "Y", "Z"
        private string    _modalInputBuffer = "";    // 用户敲击的数字缓冲区 "10", "-5.5"
        private Point     _modalInitialMousePos;     // 进入模态时的鼠标位置
        private Matrix4x4 _modalInitialMatrix;       // 进入模态前的物体初始矩阵快照
        private Vector3   _modalPivotCenter;         // 进入模态前的固定几何中心（包围盒中心）
        private Vector3   _modalInitialMouseWorld;   // 进入模态时鼠标在中心平面的世界投影

        // ── UI 工具栏原变换状态 ──
        /// <summary>"G"/"R"/"S"，空字符串代表无活跃变换</summary>
        private string   _activeTransformKey = string.Empty;
        /// <summary>进入 ActivateTransform 时的节点矩阵快照</summary>
        private Matrix4x4 _snapMatrix = Matrix4x4.Identity;
        private bool     _suppressInput;

        // ── 底面拾取 ──


        // ══════════════════════════════════════
        // 初始化
        // ══════════════════════════════════════
        public ModelPreviewView()
        {
            InitializeComponent();
            MainViewport.EffectsManager = new DefaultEffectsManager();
            _navigation = new ViewportNavigation(MainViewport, GetCameraFit, () => _prefs?.ReverseViewZoom ?? true);
            ViewCube.Connect(MainViewport, _navigation, () => _prefs, GetViewDirections);
            MainViewport.LostMouseCapture += (_, args) =>
            {
                if (ReferenceEquals(args.OriginalSource, MainViewport)) _navigation.CancelGesture();
            };
            ApplyCameraMode();
            UpdateStatusInfo();
            Focusable = true;
            PreviewKeyDown     += OnPreviewKeyDown;
            DataContextChanged += OnDataContextChanged;

            Loaded += OnViewLoaded;
            Unloaded += OnViewUnloaded;
        }

        /// <summary>
        /// 将 GizmoAnchor.SceneNode 的当前矩阵与 _gizmoLastMatrix 的增量 delta 应用到 SelectedNode。
        /// 用于 Gizmo 拖拽过程中的实时同步（每次 MouseMove 增量调用）。
        /// </summary>
        private void SyncGizmoToSelectedNode()
        {
            if (_gizmoUpdating) return;
            if (SelectedNode == null) return;
            if (GizmoAnchor.SceneNode is not { } anchorNode) return;

            Matrix4x4 current = anchorNode.ModelMatrix;
            if (!Matrix4x4.Invert(_gizmoLastMatrix, out var lastInv)) return;
            Matrix4x4 delta = lastInv * current;
            if (delta == Matrix4x4.Identity) return;

            _gizmoUpdating = true;
            SelectedNode.ModelMatrix = delta * SelectedNode.ModelMatrix;
            _gizmoLastMatrix = current; // 增量更新，下次只计算新增的 delta
            _gizmoUpdating = false;
        }

        private PrepareWorkspaceViewModel? GetVM() => DataContext as PrepareWorkspaceViewModel;

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (IsLoaded) AttachWorkspace(e.NewValue as PrepareWorkspaceViewModel);
        }

        private void OnViewLoaded(object sender, RoutedEventArgs e)
        {
            AttachWorkspace(GetVM());
        }

        private void OnViewUnloaded(object sender, RoutedEventArgs e)
        {
            _navigation.CancelGesture();
            if (_isModalTransformActive) ExitModalTransform(false);
            DeactivateTransform(false);
            CancelObjectBox();
            AttachWorkspace(null);
            ClearSelectionOutline();
        }

        private void AttachWorkspace(PrepareWorkspaceViewModel? workspace)
        {
            if (ReferenceEquals(_attachedWorkspace, workspace)) return;
            if (_attachedWorkspace != null)
            {
                _attachedWorkspace.SelectionChanged -= WorkspaceSelectionChanged;
                _attachedWorkspace.PropertyChanged -= BuildVolumeChanged;
                _attachedWorkspace.History.CommandExecuted -= HistoryChanged;
                _attachedWorkspace.AppPrefs.PropertyChanged -= PreferencesChanged;
            }
            _attachedWorkspace = workspace;
            _prefs = workspace?.AppPrefs;
            if (workspace != null)
            {
                workspace.SelectionChanged += WorkspaceSelectionChanged;
                workspace.PropertyChanged += BuildVolumeChanged;
                workspace.History.CommandExecuted += HistoryChanged;
                workspace.AppPrefs.PropertyChanged += PreferencesChanged;
                workspace.History.MaxDepth = workspace.AppPrefs.UndoStackDepth;
                ApplyCameraMode();
            }
            WorkspaceSelectionChanged(workspace, EventArgs.Empty);
            RefreshToolbarEnabled();
            UpdateStatusInfo();
        }

        private void PreferencesChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(PreferencesViewModel.UseOrthographic)) ApplyCameraMode();
            if (e.PropertyName == nameof(PreferencesViewModel.ShowSelectionOutline)) RefreshSelectionOutline();
            if (e.PropertyName == nameof(PreferencesViewModel.ShowSelectionAabb))
                IsObjectHighlightVisible = (_prefs?.ShowSelectionAabb ?? true) && SelectedNode != null && ObjectHighlightGeometry != null;
            if (e.PropertyName == nameof(PreferencesViewModel.UndoStackDepth) && _prefs != null)
                CommandDispatcher.MaxDepth = _prefs.UndoStackDepth;
        }

        private void HistoryChanged(object? sender, EventArgs e)
        {
            if (!string.IsNullOrEmpty(_activeTransformKey) && TransformInputBar.Visibility == Visibility.Visible)
                PopulateInputBar();
            RefreshObjectHighlight();
            UpdateStatusInfo();
        }

        // ══════════════════════════════════════
        // 工具栏启用/激活态管理
        // ══════════════════════════════════════
        /// <summary>有选中物体时启用需要选中才能操作的按钮</summary>
        private void RefreshToolbarEnabled()
        {
            bool has = SelectedNode != null;
            foreach (var b in new[] { BtnMove, BtnRotate, BtnScale, BtnFace, BtnSplit, BtnDelete })
                b.IsEnabled = has;
            foreach (var b in new[] { BtnMove, BtnRotate, BtnScale, BtnFace }) b.IsEnabled = has && (GetVM()?.CanTransformSelection ?? true);
            BtnFace.IsEnabled = has && (GetVM()?.CanTransformSelection ?? true) && SelectedObjects().Length == 1;
            BtnSplit.IsEnabled = has && GetVM()?.ActiveSelection?.IsGroup != true;
        }

        /// <summary>设置物体工具栏中的"当前激活"按钮样式（Tag="active"），其余清空</summary>
        private void SetObjectToolActive(string? tag)
        {
            SetActiveToolBtn(tag);
        }

        // ══════════════════════════════════════
        // 键盘路由
        // ══════════════════════════════════════
        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (HandleObjectSelectionKey(e)) return;
            if (Keyboard.FocusedElement is TextBox) return;
            // 快捷键和撤销重做
            // Ctrl+Z / Ctrl+Shift+Z
            if (e.Key == Key.Z && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) CommandDispatcher.Redo();
                else CommandDispatcher.Undo();
                e.Handled = true; return;
            }

            // ── Blender 模态交互接管体系 ──
            if (_isModalTransformActive)
            {
                HandleModalTransformKey(e);
                if (!e.Handled) e.Handled = true; // 吞噬该状态下的所有残余按键
                return;  
            }

            // Escape：退出当前状态
            if (e.Key == Key.Escape)
            {
                if (!string.IsNullOrEmpty(_activeTransformKey))
                    { DeactivateTransform(commit: false); e.Handled = true; return; }
                if (SelectedNode != null)
                    { SelectedNode = null; e.Handled = true; return; }
            }

            HandleObjectModeKey(e);
        }

        internal void HandleOutlinerTransformKey(KeyEventArgs e)
        {
            if (e.Handled || e.OriginalSource is TextBox || Keyboard.FocusedElement is TextBox
                || Keyboard.Modifiers != ModifierKeys.None) return;
            string? mode = e.Key switch { Key.G => "G", Key.R => "R", Key.S => "S", _ => null };
            if (mode == null || SelectedNode == null || GetVM()?.CanTransformSelection == false) return;

            // Continue axis/numeric input and confirmation in the viewport after a list shortcut.
            Focus();
            if (!_isModalTransformActive) EnterModalTransform(mode);
            e.Handled = true;
        }

        private void HandleObjectModeKey(KeyEventArgs e)
        {
            if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.None)
                { ConfirmAndAutoArrange(); e.Handled = true; return; }

            if (SelectedNode == null) return;

            switch (e.Key)
            {
                case Key.G:      EnterModalTransform("G"); e.Handled = true; break;
                case Key.R:      EnterModalTransform("R"); e.Handled = true; break;
                case Key.S when Keyboard.Modifiers == ModifierKeys.None:
                                 EnterModalTransform("S"); e.Handled = true; break;
                case Key.Delete: ConfirmAndDelete();     e.Handled = true; break;
                case Key.F:      AutoLayFlatSelection();    e.Handled = true; break;
                case Key.B:      ConfirmAndSplit();      e.Handled = true; break;
            }
        }

        // ══════════════════════════════════════
        // 工具栏点击：按稳定按钮身份分派，不依赖图标或翻译文字
        // ══════════════════════════════════════
        private void ToolBtn_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn) return;
            string? tag = btn.Name switch
            {
                "BtnMove" => "G", "BtnRotate" => "R", "BtnScale" => "S",
                "BtnFace" => "F", "BtnArrange" => "A", "BtnSplit" => "B",
                "BtnDelete" => "X", _ => null
            };

            switch (tag)
            {
                case "G": ActivateTransform("G"); break;
                case "R": ActivateTransform("R"); break;
                case "S": ActivateTransform("S"); break;
                case "F": AutoLayFlatSelection(); break;
                case "A": ConfirmAndAutoArrange(); break;
                case "B": ConfirmAndSplit(); break;
                case "X": ConfirmAndDelete(); break;

            }
        }

        // ══════════════════════════════════════
        // Blender 风格模态变换逻辑 (G/R/S)
        // ══════════════════════════════════════
        private void EnterModalTransform(string mode)
        {
            if (SelectedNode == null || GetVM()?.CanTransformSelection == false) return;
            // 进入模态前，若已有普通 UI 激活状态，先退出
            if (!string.IsNullOrEmpty(_activeTransformKey))
                DeactivateTransform(commit: true);

            _isModalTransformActive = true;
            _modalMode = mode;
            _modalAxis = "";
            _modalInputBuffer = "";
            _modalInitialMatrix = SelectedNode.ModelMatrix;
            BeginSelectionTransform();
            
            var cmin = new Vector3(float.PositiveInfinity);
            var cmax = new Vector3(float.NegativeInfinity);
            foreach (var node in SelectedObjects())
                if (TryComputeWorldAabb(node, out var lo, out var hi)) { cmin = Vector3.Min(cmin, lo); cmax = Vector3.Max(cmax, hi); }
            _modalPivotCenter = float.IsFinite(cmin.X) ? (cmin + cmax) * 0.5f : Vector3.Zero;
                
            _modalInitialMousePos = Mouse.GetPosition(MainViewport);
            _modalInitialMouseWorld = GetMouseUnprojectedZPlane(_modalInitialMousePos, _modalPivotCenter.Z);
            
            // 改为十字星标
            Mouse.OverrideCursor = Cursors.Cross;
            MainViewport.CaptureMouse();
            
            UpdateModalStatusText();
            UpdateOverlayCanvas();
        }

        private void HandleModalTransformKey(KeyEventArgs e)
        {
            // Escape: 取消
            if (e.Key == Key.Escape)
            {
                ExitModalTransform(commit: false);
                e.Handled = true;
                return;
            }
            
            // Enter 或 Space: 确认
            if (e.Key == Key.Enter || e.Key == Key.Space)
            {
                ExitModalTransform(commit: true);
                e.Handled = true;
                return;
            }
            
            // 轴约束 X/Y/Z
            if (e.Key == Key.X || e.Key == Key.Y || e.Key == Key.Z)
            {
                if (_modalMode == "G" && e.Key == Key.Z) return; // 规则 1: 禁止 GZ 操作
                
                string axis = e.Key.ToString();
                // 连按两次切换约束/取消约束？这里：如果相同则是取消约束
                _modalAxis = _modalAxis == axis ? "" : axis;
                UpdateModalTransform();
                UpdateModalStatusText();
                UpdateOverlayCanvas();
                e.Handled = true;
                return;
            }

            // 处理数字和符号
            HandleModalBufferInput(e);
        }

        private void HandleModalBufferInput(KeyEventArgs e)
        {
            bool changed = false;
            // 屏蔽字母干扰
            if (e.Key >= Key.A && e.Key <= Key.Z) return; 

            if (e.Key == Key.Back || e.Key == Key.Delete)
            {
                if (_modalInputBuffer.Length > 0)
                {
                    _modalInputBuffer = _modalInputBuffer.Substring(0, _modalInputBuffer.Length - 1);
                    changed = true;
                }
            }
            else if (e.Key == Key.OemMinus || e.Key == Key.Subtract)
            {
                if (_modalInputBuffer.StartsWith("-")) _modalInputBuffer = _modalInputBuffer.Substring(1);
                else _modalInputBuffer = "-" + _modalInputBuffer;
                changed = true;
            }
            else if (e.Key == Key.OemPeriod || e.Key == Key.Decimal)
            {
                if (!_modalInputBuffer.Contains('.')) { _modalInputBuffer += "."; changed = true; }
            }
            else
            {
                // D0-D9
                if (e.Key >= Key.D0 && e.Key <= Key.D9)
                {
                    _modalInputBuffer += (e.Key - Key.D0).ToString();
                    changed = true;
                }
                // NumPad0-NumPad9
                else if (e.Key >= Key.NumPad0 && e.Key <= Key.NumPad9)
                {
                    _modalInputBuffer += (e.Key - Key.NumPad0).ToString();
                    changed = true;
                }
            }

            if (changed)
            {
                UpdateModalTransform();
                UpdateModalStatusText();
                e.Handled = true;
            }
        }
        
        private Vector3 GetMouseUnprojectedZPlane(Point mousePos, float targetZ)
        {
            var ray = MainViewport.UnProject(mousePos);
            if (Math.Abs(ray.Direction.Z) < 1e-6f) return Vector3.Zero;
            float t = (targetZ - ray.Position.Z) / ray.Direction.Z;
            return ray.Position + t * ray.Direction;
        }

        private void UpdateModalTransform()
        {
            if (SelectedNode == null) return;
            
            double value = 0;
            bool hasValidInput = false;
            
            if (!string.IsNullOrEmpty(_modalInputBuffer) && _modalInputBuffer != "-")
            {
                if (double.TryParse(_modalInputBuffer, out double parsed))
                {
                    value = parsed;
                    hasValidInput = true;
                }
            }
            
            // 如果没有有效的数字输入，则使用鼠标相对位移！
            Vector3 worldDelta = Vector3.Zero;
            var curPos = Mouse.GetPosition(MainViewport);

            if (!hasValidInput)
            {
                var curWorld = GetMouseUnprojectedZPlane(curPos, _modalPivotCenter.Z);
                worldDelta = curWorld - _modalInitialMouseWorld;
                
                double dx = curPos.X - _modalInitialMousePos.X;
                double dy = curPos.Y - _modalInitialMousePos.Y;
                
                if (_modalMode == "G")
                {
                    if (_modalAxis == "X") value = worldDelta.X;
                    else if (_modalAxis == "Y") value = worldDelta.Y;
                    else if (_modalAxis == "Z") value = 0; // 禁止 Z 使用
                }
                else if (_modalMode == "R")
                {
                    value = (dx - dy) * 0.5; // deg per pixel (用于带约束的旋转)
                }
                else if (_modalMode == "S")
                {
                    value = 1.0 + (dx - dy) * 0.005; 
                }
            }

            // ============ 应用变换！============
            Matrix4x4 newMat = _modalInitialMatrix;
            Vector3 center = _modalPivotCenter;
            
            if (_modalMode == "G")
            {
                float mx = 0, my = 0, mz = 0;
                if (_modalAxis == "X") mx = (float)value;
                else if (_modalAxis == "Y") my = (float)value;
                else if (_modalAxis == "Z") mz = (float)value;
                else 
                {
                    // 无约束时：
                    if (hasValidInput) { mx = (float)value; my = (float)value; }
                    else { mx = worldDelta.X; my = worldDelta.Y; } // 映射到真实 XYZ 平面的平移
                }
                
                newMat.Translation = _modalInitialMatrix.Translation + new Vector3(mx, my, mz);
            }
            else if (_modalMode == "R")
            {
                 float angleRad = (float)(value * Math.PI / 180.0);
                 Matrix4x4 rot = Matrix4x4.Identity;
                 
                 if (_modalAxis == "X") rot = Matrix4x4.CreateRotationX(angleRad);
                 else if (_modalAxis == "Y") rot = Matrix4x4.CreateRotationY(angleRad);
                 else rot = Matrix4x4.CreateRotationZ(angleRad); // 默认数值或默认角
                 
                 newMat = _modalInitialMatrix * Matrix4x4.CreateTranslation(-center) * rot * Matrix4x4.CreateTranslation(center);
            }
            else if (_modalMode == "S")
            {
                 // 缩放
                 float sval = (float)value;
                 if (sval < 0.001f && sval > -0.001f) sval = 0.001f; // 防止缩放为 0 导致逆矩阵失效
                 
                 float sx = 1, sy = 1, sz = 1;
                 if (_modalAxis == "X") sx = sval;
                 else if (_modalAxis == "Y") sy = sval;
                 else if (_modalAxis == "Z") sz = sval;
                 else { sx = sy = sz = sval; }

                 newMat = _modalInitialMatrix * Matrix4x4.CreateTranslation(-center) * Matrix4x4.CreateScale(sx, sy, sz) * Matrix4x4.CreateTranslation(center);
            }

            SelectedNode.ModelMatrix = newMat;
            UpdateSelectionTransform();
            
            UpdateObjectHighlightTransform(_modalInitialMatrix, newMat, SelectedNode);
        }
        
        private void UpdateModalStatusText()
        {
            // 在原输入栏上显示
            TransformInputBar.Visibility = Visibility.Visible;
            string axisStr = string.IsNullOrEmpty(_modalAxis) ? "(自由)" : _modalAxis;
            string dispStr = $"{_modalMode} {axisStr}: {_modalInputBuffer}";
            TransformLabel.Text = dispStr;
            // 隐藏实际的输入框，仅保留标签
            LblX.Visibility = Visibility.Collapsed; TxfX.Visibility = Visibility.Collapsed;
            LblY.Visibility = Visibility.Collapsed; TxfY.Visibility = Visibility.Collapsed;
            LblZ.Visibility = Visibility.Collapsed; TxfZ.Visibility = Visibility.Collapsed;
            RelativeInputRow.Visibility = Visibility.Collapsed;
            ScaleLinkToggle.Visibility = ScaleResetButton.Visibility = Visibility.Collapsed;
        }
        
        private void ExitModalTransform(bool commit)
        {
            _isModalTransformActive = false;
            Mouse.OverrideCursor = null;
            MainViewport.ReleaseMouseCapture();
            var selectedNode = SelectedNode;

            EndSelectionTransform(commit, $"模态 {_modalMode} 变换");

            // 清理状态
            ModalConstraintGeometry = null;
            TransformInputBar.Visibility = Visibility.Collapsed;
            // 恢复 UI 输入栏可见状态为正常
            LblX.Visibility = Visibility.Visible; TxfX.Visibility = Visibility.Visible;
            LblY.Visibility = Visibility.Visible; TxfY.Visibility = Visibility.Visible;
            // Z 轴可见性在打开 ActivateTransform(...) 时重置
            RefreshObjectHighlight();
        }

        private void UpdateOverlayCanvas()
        {
            if (!_isModalTransformActive || string.IsNullOrEmpty(_modalAxis) || SelectedNode == null) 
            {
                ModalConstraintGeometry = null;
                return;
            }

            // 绘制横贯物体的 3D 辅助线，使用固定的进入模态时的几何中心
            Vector3 center = _modalPivotCenter;

            // 构造长线端点（±2000mm）
            float length = 2000f;
            Vector3 p1 = center, p2 = center;
            System.Windows.Media.Color color = System.Windows.Media.Colors.White;

            if (_modalAxis == "X") 
            { 
               p1.X -= length; p2.X += length; 
               color = System.Windows.Media.Colors.Red; 
            }
            else if (_modalAxis == "Y") 
            { 
               p1.Y -= length; p2.Y += length; 
               color = System.Windows.Media.Colors.LimeGreen; 
            }
            else if (_modalAxis == "Z") 
            { 
               p1.Z -= length; p2.Z += length; 
               color = System.Windows.Media.Colors.DodgerBlue; 
            }

            var builder = new LineBuilder();
            builder.AddLine(p1, p2);
            
            ModalConstraintGeometry = builder.ToLineGeometry3D();
            ModalConstraintColor = color;
        }

        // ══════════════════════════════════════
        // ActivateTransform / 输入栏逻辑
        // ══════════════════════════════════════
        private void ActivateTransform(string mode)
        {
            if (SelectedNode == null || GetVM()?.CanTransformSelection == false) return;
            if (_isModalTransformActive) ExitModalTransform(commit: true);
            if (_activeTransformKey == mode) return; // 再次按相同键则关闭

            // 若已有激活状态，先提交
            if (!string.IsNullOrEmpty(_activeTransformKey))
                DeactivateTransform(commit: true);

            _activeTransformKey = mode;
            BeginSelectionTransform();
            _snapMatrix = SelectedNode.ModelMatrix; // 快照，用于 Undo 差分 & Escape 还原

            // Manipulator 仅显示对应轴
            ObjectManipulator.EnableTranslation = mode == "G";
            ObjectManipulator.EnableRotation    = mode == "R";
            ObjectManipulator.EnableScaling     = mode == "S";

            // 修改标签文字
            TransformLabel.Text = mode switch
            {
                "G" => "移动 (mm)", "R" => "旋转 (°)", "S" => "缩放 (×)", _ => ""
            };

            LblZ.Visibility = TxfZ.Visibility = DeltaZLabel.Visibility = DeltaZ.Visibility =
                mode == "G" ? Visibility.Collapsed : Visibility.Visible;
            RelativeInputRow.Visibility = mode == "S" ? Visibility.Collapsed : Visibility.Visible;
            ScaleLinkToggle.Visibility = ScaleResetButton.Visibility = mode == "S" ? Visibility.Visible : Visibility.Collapsed;
            RelativeTransformLabel.Text = mode == "G" ? "相对位移 (mm)" : "相对旋转 (°)";

            PopulateInputBar();
            TransformInputBar.Visibility = Visibility.Visible;

            // 激活工具栏按钮
            SetActiveToolBtn(mode);
        }

        private void TransformBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)  { DeactivateTransform(commit: true);  e.Handled = true; }
            if (e.Key == Key.Escape) { DeactivateTransform(commit: false); e.Handled = true; }
        }

        private void ApplyTransform_Click(object sender, RoutedEventArgs e)
        {
            if (_isModalTransformActive) ExitModalTransform(commit: true);
            else DeactivateTransform(commit: true);
        }

        private void ResetTransform_Click(object sender, RoutedEventArgs e)
        {
            if (SelectedNode == null) return;
            _suppressInput = true;
            switch (_activeTransformKey)
            {
                case "G": TxfX.Text = "0"; TxfY.Text = "0"; break;
                case "R": TxfX.Text = "0"; TxfY.Text = "0"; TxfZ.Text = "0"; break;
                case "S": TxfX.Text = "1"; TxfY.Text = "1"; TxfZ.Text = "1"; break;
            }
            _suppressInput = false;
            // 手动触发一次变换
            TransformBox_Changed(this, null!);
            PopulateInputBar();
        }

        private void CloseInputBar_Click(object sender, RoutedEventArgs e)
        {
            if (_isModalTransformActive) ExitModalTransform(commit: false);
            else DeactivateTransform(commit: false);
        }

        /// <summary>
        /// commit=true：ApplyZFloor → 记录 Undo；commit=false：还原到 _snapMatrix
        /// </summary>
        private void DeactivateTransform(bool commit)
        {
            if (string.IsNullOrEmpty(_activeTransformKey) &&
                TransformInputBar.Visibility != Visibility.Visible) return;

            EndSelectionTransform(commit, LabelFor(_activeTransformKey));

            _activeTransformKey = string.Empty;
            TransformInputBar.Visibility = Visibility.Collapsed;
            ObjectManipulator.EnableTranslation = true;
            ObjectManipulator.EnableRotation    = true;
            ObjectManipulator.EnableScaling     = true;
            SetActiveToolBtn(null);
            RefreshObjectHighlight();
        }

        private static string LabelFor(string key) => key switch
        { "G" => "移动", "R" => "旋转", "S" => "缩放", _ => "变换" };

        /// <summary>设置工具按钮的 active Tag</summary>
        private void SetActiveToolBtn(string? key)
        {
            BtnMove.Tag   = key == "G" ? "active" : null;
            BtnRotate.Tag = key == "R" ? "active" : null;
            BtnScale.Tag  = key == "S" ? "active" : null;
            BtnFace.Tag   = key == "F" ? "active" : null;
        }

        /// <summary>
        /// 仅更新蓝色包围盒线框，不重置 GizmoAnchor.Transform。
        /// 在 Gizmo 拖拽过程中的 MouseMove 里调用，避免复位 GizmoAnchor 干扰正在进行的拖拽。
        /// </summary>
        private void RefreshBoundingBoxOnly()
        {
            if (SelectedNode == null) return;
            if (!TryComputeSelectionAabb(out var min, out var max, true))
            {
                ObjectHighlightGeometry = null;
                ObjectHighlightTransform = System.Windows.Media.Media3D.Transform3D.Identity;
                IsObjectHighlightVisible = false;
                return;
            }

            ObjectHighlightTransform = System.Windows.Media.Media3D.Transform3D.Identity;

            var b = new LineBuilder();
            var p000 = new Vector3(min.X, min.Y, min.Z); var p001 = new Vector3(min.X, min.Y, max.Z);
            var p010 = new Vector3(min.X, max.Y, min.Z); var p011 = new Vector3(min.X, max.Y, max.Z);
            var p100 = new Vector3(max.X, min.Y, min.Z); var p101 = new Vector3(max.X, min.Y, max.Z);
            var p110 = new Vector3(max.X, max.Y, min.Z); var p111 = new Vector3(max.X, max.Y, max.Z);

            b.AddLine(p000, p001); b.AddLine(p001, p011); b.AddLine(p011, p010); b.AddLine(p010, p000);
            b.AddLine(p100, p101); b.AddLine(p101, p111); b.AddLine(p111, p110); b.AddLine(p110, p100);
            b.AddLine(p000, p100); b.AddLine(p001, p101); b.AddLine(p010, p110); b.AddLine(p011, p111);

            ObjectHighlightGeometry = b.ToLineGeometry3D();
            IsObjectHighlightVisible = _prefs?.ShowSelectionAabb ?? GetVM()?.AppPrefs.ShowSelectionAabb ?? true;
        }

        private void UpdateObjectHighlightTransform(Matrix4x4 initialMatrix, Matrix4x4 newMatrix, SceneNode node)
        {
            var parentWorld = node.Parent != null ? GetWorldModelMatrix(node.Parent) : Matrix4x4.Identity;
            Matrix4x4.Invert(parentWorld, out var invParent);
            Matrix4x4.Invert(initialMatrix, out var invInitial);

            var deltaM = invParent * invInitial * newMatrix * parentWorld;
            ObjectHighlightTransform = new System.Windows.Media.Media3D.MatrixTransform3D(
                new System.Windows.Media.Media3D.Matrix3D(
                    deltaM.M11, deltaM.M12, deltaM.M13, deltaM.M14,
                    deltaM.M21, deltaM.M22, deltaM.M23, deltaM.M24,
                    deltaM.M31, deltaM.M32, deltaM.M33, deltaM.M34,
                    deltaM.M41, deltaM.M42, deltaM.M43, deltaM.M44));
        }

        private void RefreshObjectHighlight(bool fast = false)
        {
            RefreshSelectionOutline();
            if (SelectedNode == null)
            {
                ObjectHighlightGeometry = null;
                ObjectHighlightTransform = System.Windows.Media.Media3D.Transform3D.Identity;
                IsObjectHighlightVisible = false;
                IsManipulatorVisible = false;
                _gizmoLastMatrix = Matrix4x4.Identity;
                return;
            }

            if (!TryComputeSelectionAabb(out var min, out var max, fast))
            {
                ObjectHighlightGeometry = null;
                ObjectHighlightTransform = System.Windows.Media.Media3D.Transform3D.Identity;
                IsObjectHighlightVisible = false;
                return;
            }

            ObjectHighlightTransform = System.Windows.Media.Media3D.Transform3D.Identity;

            var b = new LineBuilder();
            var p000 = new Vector3(min.X, min.Y, min.Z);
            var p001 = new Vector3(min.X, min.Y, max.Z);
            var p010 = new Vector3(min.X, max.Y, min.Z);
            var p011 = new Vector3(min.X, max.Y, max.Z);
            var p100 = new Vector3(max.X, min.Y, min.Z);
            var p101 = new Vector3(max.X, min.Y, max.Z);
            var p110 = new Vector3(max.X, max.Y, min.Z);
            var p111 = new Vector3(max.X, max.Y, max.Z);

            b.AddLine(p000, p001); b.AddLine(p001, p011); b.AddLine(p011, p010); b.AddLine(p010, p000);
            b.AddLine(p100, p101); b.AddLine(p101, p111); b.AddLine(p111, p110); b.AddLine(p110, p100);
            b.AddLine(p000, p100); b.AddLine(p001, p101); b.AddLine(p010, p110); b.AddLine(p011, p111);

            ObjectHighlightGeometry = b.ToLineGeometry3D();
            IsObjectHighlightVisible = _prefs?.ShowSelectionAabb ?? GetVM()?.AppPrefs.ShowSelectionAabb ?? true;

            // ── 将 GizmoAnchor 定位到 AABB 几何中心，TransformManipulator3D 会自动同步 ──
            var center = (min + max) * 0.5f;
            float w = max.X - min.X, h = max.Y - min.Y, d = max.Z - min.Z;
            float maxDim = MathF.Max(w, MathF.Max(h, d));
            double gizmoScale = Math.Clamp(maxDim / 4.0, 10.0, 80.0);

            var tx = new System.Windows.Media.Media3D.MatrixTransform3D(
                new System.Windows.Media.Media3D.Matrix3D(
                    1, 0, 0, 0,
                    0, 1, 0, 0,
                    0, 0, 1, 0,
                    center.X, center.Y, center.Z, 1));

            _gizmoUpdating = true;
            GizmoAnchor.Transform = tx;
            _gizmoUpdating = false;

            // 记录 GizmoAnchor SceneNode 当前矩阵，供松手后 delta 计算
            if (GizmoAnchor.SceneNode is { } an)
                _gizmoLastMatrix = an.ModelMatrix;

            ObjectManipulator.SizeScale = gizmoScale;
        }

        private void UpdateStatusInfo()
        {
            ModeInfoText = "模式：物体模式";
            SelectionInfoText = SelectedNode == null ? string.Empty : string.Join("、", SelectedObjects().Select(node => GetVM()?.AllOutlinerItems.FirstOrDefault(x => x.Node == node)?.Name ?? node.Name));
        }

        // ══════════════════════════════════════
        // Z 贴地约束
        // ══════════════════════════════════════
        private static bool TryComputeWorldAabb(SceneNode node, out Vector3 min, out Vector3 max, bool fast = false)
            => SceneTransforms.TryComputeWorldAabb(node, out min, out max, fast);

        private static Matrix4x4 GetWorldModelMatrix(SceneNode node)
            => SceneTransforms.GetWorldMatrix(node);

        private static void ApplyZFloor(SceneNode node)
        {
            try
            {
                if (!TryComputeWorldAabb(node, out var min, out _)) return;

                // worldZ floor -> 把 node 的包围盒最低点压到 Z=0
                float dz = -min.Z;
                if (Math.Abs(dz) > 1e5f) return; // 保护阈值，避免数值异常推飞

                if (Math.Abs(dz) > 0.01f)
                // worldZ floor -> 用“后乘”在世界坐标系推移，因为矩阵是 RowMajor（node.ModelMatrix * T）
                node.ModelMatrix =
                    node.ModelMatrix *
                    Matrix4x4.CreateTranslation(0, 0, dz);
            }
            catch { /* 边界未计算完成时忽略 */ }
        }

        // ══════════════════════════════════════
        // 确认弹窗
        // ══════════════════════════════════════
        private bool RequestConfirm(string message, string title, ref bool prefFlag)
        {
            if (!prefFlag) return true;
            var dlg = new ThemedWindow
            {
                Title = title, Width = 420, SizeToContent = SizeToContent.Height, MinHeight = 190,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = Window.GetWindow(this),
                ResizeMode = ResizeMode.NoResize
            };
            var sp = new StackPanel { Margin = new Thickness(20) };
            var txt = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0,0,0,12) };
            var chk = new CheckBox { Content = "不再显示此提示" };
            var btns = new StackPanel { Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,12,0,0) };
            bool ok = false;
            var yes = new Button { Content = "确定", Width = 72, Margin = new Thickness(0,0,8,0), IsDefault = true };
            var no  = new Button { Content = "取消", Width = 72, IsCancel = true };
            AMLabSlicer.Plugin.Wpf.Localization.UiText.SetText(dlg, Window.TitleProperty, title);
            AMLabSlicer.Plugin.Wpf.Localization.UiText.SetText(txt, TextBlock.TextProperty, message);
            AMLabSlicer.Plugin.Wpf.Localization.UiText.SetText(chk, ContentControl.ContentProperty, "不再显示此提示");
            AMLabSlicer.Plugin.Wpf.Localization.UiText.SetText(yes, ContentControl.ContentProperty, "确定");
            AMLabSlicer.Plugin.Wpf.Localization.UiText.SetText(no, ContentControl.ContentProperty, "取消");
            yes.SetResourceReference(StyleProperty, "PrimaryActionButtonStyle");
            no.SetResourceReference(StyleProperty, "SecondaryActionButtonStyle");
            yes.Click += (_,__) => { ok = true; dlg.Close(); };
            no.Click  += (_,__) => dlg.Close();
            btns.Children.Add(yes); btns.Children.Add(no);
            sp.Children.Add(txt); sp.Children.Add(chk); sp.Children.Add(btns);
            dlg.Content = sp;
            dlg.ShowDialog();
            if (chk.IsChecked == true) prefFlag = false;
            return ok;
        }

        // ══════════════════════════════════════
        // 删除
        // ══════════════════════════════════════
        internal void ConfirmAndDelete()
        {
            if (SelectedNode == null) return;
            bool flag = _prefs?.EnableDeleteConfirm ?? true;
            if (!RequestConfirm("确定删除选中的模型对象？", "删除模型", ref flag)) return;
            if (_prefs != null) _prefs.EnableDeleteConfirm = flag;

            var vm = GetVM();
            foreach (var node in SelectedObjects())
            {
                if (node.Parent is not GroupNode parent) continue;
                parent.RemoveChildNode(node);
                var item = vm?.AllOutlinerItems.FirstOrDefault(x => x.Node == node);
                if (item != null) vm!.SiblingsOf(item).Remove(item);
            }
            vm?.SelectObjects([]);
            SelectedNode = null;
        }

        // ══════════════════════════════════════
        // 选择底面 (F)
        // ══════════════════════════════════════
        private void AutoLayFlatSelection()
        {
            if (_isModalTransformActive) ExitModalTransform(commit: true);
            if (!string.IsNullOrEmpty(_activeTransformKey)) DeactivateTransform(commit: true);
            var command = GetVM()?.AutoLayFlatCommand;
            if (command?.CanExecute(null) == true) command.Execute(null);
        }

        // ══════════════════════════════════════
        // 拆分 (B)
        // ══════════════════════════════════════
        private void ConfirmAndSplit()
        {
            if (SelectedNode == null || GetVM()?.ActiveSelection?.IsGroup == true) return;
            bool flag = _prefs?.EnableSplitConfirm ?? true;
            if (!RequestConfirm(
                "将拆分模型为多个子对象。\n注意：拆分操作默认不可撤销。",
                "拆分模型", ref flag)) return;
            if (_prefs != null) _prefs.EnableSplitConfirm = flag;

            MeshNode? meshNode = SelectedNode as MeshNode
                ?? SelectedNode?.Items?.OfType<MeshNode>().FirstOrDefault();
            if (meshNode?.Geometry is not HxMesh) return;

            var parts = MeshComponentSplitter.Split(meshNode);
            if (parts.Count == 0)
            {
                MessageDialogWindow.ShowMessage(Window.GetWindow(this), "该模型只有一个连通分量，无需拆分。", "拆分");
                return;
            }

            var parentGroup = meshNode.Parent as GroupNode;
            if (parentGroup == null) return;

            var vm = GetVM();
            var rootNode = vm == null ? null : FindRootNode(meshNode, vm.LoadedModel as SceneNodeGroupModel3D);
            var rootOvm = vm?.OutlinerItems.FirstOrDefault(item => item.Node == rootNode);
            if (rootOvm == null) return;

            var command = new SplitMeshCommand(parentGroup, meshNode, parts, rootOvm.Children);
            if (_prefs?.SplitUndoable == true)
                CommandDispatcher.ExecuteCommand(command);
            else
            {
                command.Execute();
                CommandDispatcher.Clear();
            }
            SelectedNode = null;
        }

        // ══════════════════════════════════════
        // 自动摆放 (A)
        // ══════════════════════════════════════
        private void ConfirmAndAutoArrange()
        {
            bool flag = _prefs?.EnableArrangeConfirm ?? true;
            if (!RequestConfirm("围绕平台中心排列模型，锁定模型及包含锁定成员的组保持原位。", "自动摆放", ref flag)) return;
            if (_prefs != null) _prefs.EnableArrangeConfirm = flag;

            GetVM()?.AutoArrangeCommand.Execute(null);
        }

        // ══════════════════════════════════════
        // 鼠标交互
        // ══════════════════════════════════════
        private void MainViewport_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            this.Focus();
            if (_boxSelectionArmed && e.ChangedButton == MouseButton.Left)
            {
                _boxSelectionDragging = true; _boxStart = e.GetPosition(MainViewport);
                ObjectSelectionRectangle.Visibility = Visibility.Visible; UpdateObjectBox(_boxStart);
                MainViewport.CaptureMouse(); e.Handled = true; return;
            }
            if (_boxSelectionArmed && e.ChangedButton == MouseButton.Right) { CancelObjectBox(); e.Handled = true; return; }

            if (_isModalTransformActive)
            {
                if (e.ChangedButton == MouseButton.Left)
                    ExitModalTransform(commit: true);
                else if (e.ChangedButton == MouseButton.Right || e.ChangedButton == MouseButton.Middle)
                    ExitModalTransform(commit: false);
                e.Handled = true;
                return;
            }

            if (e.ChangedButton == MouseButton.Left)
            {
                var pos = e.GetPosition(MainViewport);


                // ── 优先判断是否点击了 Gizmo ──
                if (IsManipulatorVisible && IsGizmoHit(pos))
                {
                    // Gizmo 命中：设置拖拽标志，记录 undo 快照，不做选择逻辑
                    _inGizmoDrag = true;
                    if (SelectedNode != null) _snapMatrix = SelectedNode.ModelMatrix;
                    if (GizmoAnchor.SceneNode is { } an) _gizmoLastMatrix = an.ModelMatrix;
                    return; // 不设 Handled，让 WPF 事件继续传递给 Gizmo 的 Mouse3DDown
                }

                var vm = GetVM();


                // 物体模式：点选（排除 Gizmo 子树，防止点 Gizmo 时清空 SelectedNode）
                var hits = MainViewport.FindHits(pos);
                var manipRoot  = ObjectManipulator.SceneNode;
                var anchorRoot = GizmoAnchor.SceneNode;
                SceneNode? newSel      = null;
                bool       hasGizmoHit = false; // FindHits 是否命中了 Gizmo（但 IsGizmoHit 漏检）

                if (hits != null && hits.Count > 0)
                {
                    foreach (var hit in hits)
                    {
                        if (hit.ModelHit is not SceneNode sn) continue;

                        // 跳过属于 Gizmo 或 GizmoAnchor 子树的命中
                        bool isGizmoSN = (manipRoot  != null && IsInSceneNodeSubtree(sn, manipRoot)) ||
                                         (anchorRoot != null && IsInSceneNodeSubtree(sn, anchorRoot));
                        if (isGizmoSN) { hasGizmoHit = true; continue; }

                        if (sn is MeshNode || sn is GroupNode)
                        {
                            newSel = vm?.FindSelectableObject(sn)?.Node ?? FindRootNode(sn, vm?.LoadedModel as SceneNodeGroupModel3D);
                            if (newSel != null) break;
                        }
                    }
                }

                // 如果 FindHits 命中了 Gizmo（IsGizmoHit 漏检的情况），也当作 Gizmo 拖拽处理
                if (newSel == null && hasGizmoHit && IsManipulatorVisible)
                {
                    _inGizmoDrag = true;
                    if (SelectedNode != null) _snapMatrix = SelectedNode.ModelMatrix;
                    if (GizmoAnchor.SceneNode is { } an) _gizmoLastMatrix = an.ModelMatrix;
                    return;
                }

                if (newSel != null && vm?.AllOutlinerItems.FirstOrDefault(x => x.Node == newSel) is { IsEffectivelyLocked: true }) return;
                if (vm != null) vm.SelectObject(newSel, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
                else if (SelectedNode != newSel) SelectedNode = newSel;
                return;
            }

            _navigation.MouseDown(e);
        }

        private void MainViewport_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (_boxSelectionDragging) { UpdateObjectBox(e.GetPosition(MainViewport)); e.Handled = true; return; }
            // ── Blender 模态交互接管 ──
            if (_isModalTransformActive)
            {
                // 如果没有输入数字，则执行基于鼠标的相对位移！
                if (string.IsNullOrEmpty(_modalInputBuffer) || _modalInputBuffer == "-")
                {
                    UpdateModalTransform();
                }
                e.Handled = true;
                return;
            }

            // ── Gizmo 拖拽：实时将 GizmoAnchor 的增量 delta 同步到 SelectedNode ──
            if (_inGizmoDrag && e.LeftButton == MouseButtonState.Pressed)
            {
                SyncGizmoToSelectedNode();
                // 实时更新蓝色包围盒（不重置 Gizmo 位置，避免干扰正在进行的拖拽）
                RefreshBoundingBoxOnly();
            }

            _navigation.MouseMove(e);
        }

        private void MainViewport_PreviewMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_boxSelectionDragging && e.ChangedButton == MouseButton.Left)
            {
                var box = new Rect(_boxStart, e.GetPosition(MainViewport));
                var vm = GetVM();
                if (vm != null) vm.SelectObjects(vm.OutlinerItems.Where(x => !x.IsEffectivelyLocked && x.IsEffectivelyVisible && ObjectFitsBox(x.Node, box)).ToArray());
                CancelObjectBox(); e.Handled = true; return;
            }


            _navigation.MouseUp(e);

            // ── Gizmo 拖拽结束：最终同步 + Z-Floor + Undo ──
            if (_inGizmoDrag && e.ChangedButton == MouseButton.Left)
            {
                _inGizmoDrag = false;
                SyncGizmoToSelectedNode(); // 最终同步一次（捕获 MouseMove 末帧可能遗漏的 delta）

                if (SelectedNode != null && string.IsNullOrEmpty(_activeTransformKey))
                {
                    var cur = SelectedNode.ModelMatrix;
                    if (cur != _snapMatrix)
                    {
                        ApplyZFloor(SelectedNode);  // 贴地：保持模型底面在 Z=0
                        CommandDispatcher.Push(new TransformCommand(SelectedNode, _snapMatrix, SelectedNode.ModelMatrix, "Gizmo 变换"));
                        _snapMatrix = SelectedNode.ModelMatrix;
                    }
                }
                RefreshObjectHighlight(); // 重置 GizmoAnchor 到新 AABB 中心
                return;
            }

            // 键盘变换（G/R/S）放手后记录 Undo
            if (e.ChangedButton == MouseButton.Left && SelectedNode != null &&
                string.IsNullOrEmpty(_activeTransformKey))
            {
                var cur = SelectedNode.ModelMatrix;
                if (cur != _snapMatrix)
                {
                    ApplyZFloor(SelectedNode);
                    CommandDispatcher.Push(new TransformCommand(SelectedNode, _snapMatrix, SelectedNode.ModelMatrix, "键盘变换"));
                    _snapMatrix = SelectedNode.ModelMatrix;
                    RefreshObjectHighlight();
                }
            }
        }

        private void MainViewport_PreviewMouseWheel(object sender, MouseWheelEventArgs e) => _navigation.MouseWheel(e);

        private void ApplyCameraMode() => _navigation.Reset(new Point3D(112.5, 112.5, 0),
            new Vector3D(-300, 300, -250), _prefs?.UseOrthographic == true);

        private (string? X, string? Y) GetViewDirections()
        {
            var machine = GetVM()?.BuildVolumeProfile?.Machine;
            return (machine?.GetValueOrDefault("machine_x_positive_direction"),
                machine?.GetValueOrDefault("machine_y_positive_direction"));
        }

        private ViewportFit GetCameraFit()
        {
            Vector3 minP, maxP;
            if (SelectedNode != null && TryComputeWorldAabb(SelectedNode, out var min, out var max))
            {
                minP = min;
                maxP = max;
            }
            else
            {
                // 此时0,0原点在左上/前左，平台尺寸依然为 225x225
                minP = new Vector3(0f, 0f, 0f);
                maxP = new Vector3(225f, 225f, 250f);
            }

            var center = (minP + maxP) / 2f;
            var radius = (maxP - minP).Length() / 2f;

            // 根据默认的 45度 FOV 计算完美框显视距 ( d = r / sin(fov/2) )
            double evalDistance = radius / Math.Sin(45.0 / 2.0 * Math.PI / 180.0);
            if (evalDistance < 20) evalDistance = 20;

            double evalWidth = radius * 2.2;
            if (evalWidth < 10) evalWidth = 10;

            return new ViewportFit(new Point3D(center.X, center.Y, center.Z), evalDistance, evalWidth);
        }
        private static SceneNode? FindRootNode(SceneNode node, SceneNodeGroupModel3D? model)
        {
            if (model == null) return null;
            GroupNode? root;
            try { root = model.GroupNode; } catch { return null; }
            if (root == null) return null;
            var cur = node;
            while (cur != null)
            {
                if (cur.Parent == root) return cur;
                cur = cur.Parent;
            }
            return null;
        }

        /// <summary>
        /// 使用 3D 射线检测判断屏幕位置是否命中了 Gizmo（GizmoAnchor 或 ObjectManipulator 的子树）。
        /// Gizmo 在 DirectX 里渲染，不在 WPF VisualTree 中，所以必须用 FindHits 来检测。
        /// </summary>
        private bool IsGizmoHit(Point screenPos)
        {
            // Gizmo 的命中测试根节点：ObjectManipulator 内部 AlwaysHitGroupNode + GizmoAnchor
            var manipNode  = ObjectManipulator.SceneNode;
            var anchorNode = GizmoAnchor.SceneNode;
            if (manipNode == null && anchorNode == null) return false;

            try
            {
                var hits = MainViewport.FindHits(screenPos);
                if (hits == null || hits.Count == 0) return false;

                foreach (var hit in hits)
                {
                    if (hit.ModelHit is not SceneNode sn) continue;
                    if (manipNode  != null && IsInSceneNodeSubtree(sn, manipNode))  return true;
                    if (anchorNode != null && IsInSceneNodeSubtree(sn, anchorNode)) return true;
                }
            }
            catch { }

            return false;
        }

        /// <summary>
        /// 判断 node 是否在以 root 为根的 SceneNode 子树中（含 root 本身）。
        /// </summary>
        private static bool IsInSceneNodeSubtree(SceneNode node, SceneNode root)
        {
            var cur = node;
            while (cur != null)
            {
                if (ReferenceEquals(cur, root)) return true;
                cur = cur.Parent;
            }
            return false;
        }

        private static bool IsDescendantOf(DependencyObject child, DependencyObject ancestor)
        {
            var cur = child;
            while (cur != null)
            {
                if (ReferenceEquals(cur, ancestor)) return true;
                cur = System.Windows.Media.VisualTreeHelper.GetParent(cur);
            }
            return false;
        }

        private static IEnumerable<OutlinerNodeViewModel> FlattenOutliner(OutlinerNodeViewModel root)
        {
            yield return root;
            foreach (var c in root.Children)
                foreach (var d in FlattenOutliner(c)) yield return d;
        }
    }
}
