using System.Globalization;
using System.IO;
using System.Windows;
using AMLabSlicer.Core.Printers;
using AMLabSlicer.Core.Toolpaths;
using AMLabSlicer.Grpc;
using AMLabSlicer.Plugin.Wpf.Localization;
using AMLabSlicer.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace AMLabSlicer.ViewModel;

public partial class PreviewWorkspaceViewModel : ObservableObject
{
    private const string EmptyMessage = "切片后可在这里查看轨迹，也可打开本地 G-code。";
    private readonly PrepareWorkspaceViewModel _prepare;
    private PreviewSource? _latest;
    private PreviewSource? _source;
    private ToolpathPreview? _path;
    private CancellationTokenSource? _update;
    private PreviewScene? _scene;
    private bool _settingSource;

    public PreviewWorkspaceViewModel(PrepareWorkspaceViewModel prepare)
    {
        _prepare = prepare;
        SetFileInfo(null);
    }
    public PreferencesViewModel AppPrefs => _prepare.AppPrefs;

    internal (string? X, string? Y) GetViewDirections()
    {
        if (_source is null)
        {
            var activeMachine = _prepare.BuildVolumeProfile?.Machine;
            return (activeMachine?.GetValueOrDefault("machine_x_positive_direction"),
                activeMachine?.GetValueOrDefault("machine_y_positive_direction"));
        }

        var machine = _source.ShowConfiguredPlatform ? _source.Printer?.MachineParameters : null;
        return (machine?.GetValueOrDefault("machine_x_positive_direction")?.StringValue,
            machine?.GetValueOrDefault("machine_y_positive_direction")?.StringValue);
    }

    [ObservableProperty] private bool _isSourcePanelOpen = true;
    [ObservableProperty] private bool _isInspectorPanelOpen = true;
    internal double SourcePanelWidth { get; set; } = 260;
    internal double InspectorPanelWidth { get; set; } = 256;

    [RelayCommand]
    private void ToggleSourcePanel() => IsSourcePanelOpen = !IsSourcePanelOpen;

    [RelayCommand]
    private void ToggleInspectorPanel() => IsInspectorPanelOpen = !IsInspectorPanelOpen;

    [ObservableProperty] private string _fileName = "";
    [ObservableProperty] private string _status = EmptyMessage;
    [ObservableProperty] private IReadOnlyList<string> _notes = [];
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _canShowWorkpiece;
    [ObservableProperty] private bool _useWorkpiece;
    [ObservableProperty] private bool _showTravel = true;
    [ObservableProperty] private bool _showRewind = true;
    [ObservableProperty] private bool _hasRewind;

    internal PreviewScene? Scene
    {
        get => _scene;
        private set
        {
            if (SetProperty(ref _scene, value))
            {
                OnPropertyChanged(nameof(HasScene));
            }
        }
    }

    public bool HasScene => Scene is not null;
    public bool HasLatest => _latest is not null;
    public int CoordinateViewIndex
    {
        get => UseWorkpiece ? 0 : 1;
        set { if (value is 0 or 1 && CanShowWorkpiece) UseWorkpiece = value == 0; }
    }

    internal void SetLatest(Artifact artifact, SliceRequest request, GCodeFileInfo fileInfo)
    {
        var printer = request.Printer;
        var data = artifact.Data;
        _latest = new(artifact.FileName, fileInfo, printer,
            !artifact.Metadata.ContainsKey("coordinate_space"), token =>
            {
                if (artifact.Kind == "toolpath.xyzab.json")
                {
                    using var stream = new MemoryStream(data.ToByteArray(), writable: false);
                    return XyzabPosePreview.Read(stream, token);
                }
                using var reader = new StringReader(data.ToStringUtf8());
                return GCodePreview.Read(reader, IsKlipper(printer), token);
            });
        OnPropertyChanged(nameof(HasLatest));
        _ = LoadAsync(_latest);
    }

    internal void ClearLatest()
    {
        bool showingLatest = _latest is not null && ReferenceEquals(_source, _latest);
        _latest = null;
        OnPropertyChanged(nameof(HasLatest));
        if (!showingLatest) return;
        _update?.Cancel();
        _update = null;
        _source = null;
        Reset();
        IsBusy = false;
        FileName = "";
        Status = EmptyMessage;
    }

    [RelayCommand]
    private Task ShowLatestAsync() => _latest is { } latest ? LoadAsync(latest) : Task.CompletedTask;

    [RelayCommand]
    private async Task OpenGCodeAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = UiText.Current.Translate("打开 G-code"),
            Filter = "G-code (*.gcode;*.gco;*.gc;*.ngc)|*.gcode;*.gco;*.gc;*.ngc|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog(Application.Current.MainWindow) != true) return;
        await LoadGCodeFileAsync(dialog.FileName);
    }

    internal async Task LoadGCodeFileAsync(string file)
    {
        PrinterConfiguration? printer;
        try
        {
            printer = _prepare.BuildVolumeProfile is { } profile ? PrinterRequestMapper.Snapshot(profile) : null;
        }
        catch (Exception ex)
        {
            Status = $"无法读取预览的打印机配置：{ex.Message}";
            return;
        }
        await LoadAsync(new(Path.GetFileName(file), null, printer, true, token =>
        {
            using var reader = File.OpenText(file);
            return GCodePreview.Read(reader, IsKlipper(printer), token);
        }));
    }

    partial void OnUseWorkpieceChanged(bool value)
    {
        OnPropertyChanged(nameof(CoordinateViewIndex));
        if (!_settingSource && _path is { } path && _source is { } source)
            _ = UpdateProjectionAsync(path, source, value);
    }

    private async Task LoadAsync(PreviewSource source)
    {
        var update = BeginUpdate();
        _source = source;
        Reset();
        FileName = source.FileName;
        SetFileInfo(source.FileInfo);
        try
        {
            var path = await Task.Run(() => source.Read(update.Token), update.Token);
            update.Token.ThrowIfCancellationRequested();
            SetFileInfo(source.FileInfo ?? path.Source?.FileInfo ?? path.PoseFileInfo, path.Source?.FeedEstimateSeconds);
            SetNavigation(path);
            if (path.Moves.Count == 0)
            {
                Status = "文件没有可预览的运动段。";
                return;
            }
            _path = path;
            CanShowWorkpiece = path.HasRotaryAxes && !path.HasOtherAxes &&
                (path.UsesAmlabCradle || IsTrialPrinter(source.Printer));
            _settingSource = true;
            UseWorkpiece = CanShowWorkpiece;
            _settingSource = false;
            var scene = await BuildAsync(path, source, UseWorkpiece, update.Token);
            update.Token.ThrowIfCancellationRequested();
            HasRewind = path.Moves.Any(move => move.Kind == ToolpathMoveKind.Rewind);
            if (scene.Deposit is null)
            {
                if (scene.Travel is not null) ShowTravel = true;
                if (scene.Rewind is not null) ShowRewind = true;
            }
            Scene = scene;
            Notes = Describe(path, CanShowWorkpiece);
            Status = "";
        }
        catch (OperationCanceledException) when (update.IsCancellationRequested) { }
        catch (Exception ex) { if (!update.IsCancellationRequested) Status = $"无法预览轨迹：{ex.Message}"; }
        finally { EndUpdate(update); }
    }

    private async Task UpdateProjectionAsync(ToolpathPreview path, PreviewSource source, bool workpiece)
    {
        var update = BeginUpdate();
        try
        {
            var scene = await BuildAsync(path, source, workpiece, update.Token);
            update.Token.ThrowIfCancellationRequested();
            Scene = scene;
            Status = "";
        }
        catch (OperationCanceledException) when (update.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!update.IsCancellationRequested)
            {
                _settingSource = true;
                UseWorkpiece = Scene?.Workpiece ?? false;
                _settingSource = false;
                Status = $"无法预览轨迹：{ex.Message}";
            }
        }
        finally { EndUpdate(update); }
    }

    private static Task<PreviewScene> BuildAsync(ToolpathPreview path, PreviewSource source, bool workpiece,
        CancellationToken token) => Task.Run(() => ToolpathPreviewGeometry.Build(path, workpiece, source.Printer,
        source.ShowConfiguredPlatform && !path.HasOtherAxes &&
        (!path.UsesAmlabCradle || IsTrialPrinter(source.Printer)) &&
        (!path.HasRotaryAxes || workpiece), token), token);

    private CancellationTokenSource BeginUpdate()
    {
        _update?.Cancel();
        _update = new CancellationTokenSource();
        IsBusy = true;
        Status = "正在生成轨迹预览…";
        return _update;
    }

    private void EndUpdate(CancellationTokenSource update)
    {
        if (ReferenceEquals(_update, update))
        {
            _update = null;
            IsBusy = false;
        }
        update.Dispose();
    }

    private void Reset()
    {
        Scene = null;
        _path = null;
        Notes = [];
        CanShowWorkpiece = HasRewind = false;
        UseWorkpiece = false;
        SetFileInfo(null);
        SetNavigation(null);
    }

    private static IReadOnlyList<string> Describe(ToolpathPreview path, bool canShowWorkpiece)
    {
        var notes = new List<string>();
        if (path.IsOfflinePoseFile) notes.Add("离线位姿文件，区段之间无回绕运动指令。");
        if (path.HasOtherAxes) notes.Add("仅显示 XYZ，文件包含其他轴指令。");
        else if (path.HasRotaryAxes)
        {
            if (!canShowWorkpiece) notes.Add("未识别五轴运动学，显示指令 XYZ 和 A/B 角度。");
            else if (!path.UsesAmlabCradle) notes.Add("外部五轴文件，请核对其坐标约定与所选打印机。");
        }
        if (path.HasUnexpandedMotion) notes.Add("归零和固件宏的运动未展开。");
        if (path.UnsupportedCurves > 0)
            notes.Add(string.Format(CultureInfo.InvariantCulture, "已跳过 {0} 条圆弧或样条指令。", path.UnsupportedCurves));
        return notes;
    }

    private static bool IsTrialPrinter(PrinterConfiguration? printer) =>
        printer is { IsMultiAxis: true } && CradleRelativeKinematics.IsTrialPrinter(printer.Id);

    private static bool IsKlipper(PrinterConfiguration? printer) =>
        printer?.KinematicsParameters.GetValueOrDefault("controller")?.StringValue == "klipper";

    private sealed record PreviewSource(string FileName, GCodeFileInfo? FileInfo, PrinterConfiguration? Printer,
        bool ShowConfiguredPlatform, Func<CancellationToken, ToolpathPreview> Read);
}
