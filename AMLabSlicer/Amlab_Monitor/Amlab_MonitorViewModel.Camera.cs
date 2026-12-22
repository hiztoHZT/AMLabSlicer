using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AMLabSlicer.Amlab_Monitor;

public partial class Amlab_MonitorViewModel
{
    private MvsUsbCamera? _camera;
    private bool _cameraShuttingDown;
    private string? _connectedSerial;

    [ObservableProperty] private IReadOnlyList<MvsCameraDevice> _cameraDevices = [];
    [ObservableProperty] private string _cameraConnectionStatus = "";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCameraCommand))]
    private MvsCameraDevice? _selectedCameraDevice;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditCameraSelection))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCameraCommand), nameof(RefreshCameraDevicesCommand),
        nameof(DisconnectCameraCommand), nameof(Amlab_MonitorStartCameraCommand))]
    private bool _cameraConnectionBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditCameraSelection))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCameraCommand), nameof(RefreshCameraDevicesCommand),
        nameof(DisconnectCameraCommand), nameof(Amlab_MonitorStartCameraCommand))]
    private bool _cameraConnected;

    public bool CanEditCameraSelection => !CameraConnectionBusy && !CameraConnected;

    [RelayCommand]
    private void OpenCameraConnection()
    {
        var dialog = new CameraConnectionWindow
        {
            Owner = Application.Current.MainWindow,
            DataContext = this
        };
        dialog.Loaded += (_, _) =>
        {
            if (RefreshCameraDevicesCommand.CanExecute(null))
                RefreshCameraDevicesCommand.Execute(null);
        };
        dialog.ShowDialog();
    }

    private bool CanRefreshCameraDevices() => CanEditCameraSelection && !_cameraShuttingDown;
    private bool CanConnectCamera() => CanRefreshCameraDevices() && SelectedCameraDevice is not null;
    private bool CanDisconnectCamera() => CameraConnected && !CameraConnectionBusy && !_cameraShuttingDown;

    [RelayCommand(CanExecute = nameof(CanRefreshCameraDevices))]
    private async Task RefreshCameraDevicesAsync()
    {
        CameraConnectionBusy = true;
        CameraConnectionStatus = Text("正在查找 USB 工业相机…");
        try
        {
            var previous = SelectedCameraDevice?.SerialNumber ?? _connectedSerial;
            CameraDevices = await Task.Run(MvsUsbCamera.Enumerate);
            SelectedCameraDevice = CameraDevices.FirstOrDefault(device => device.SerialNumber == previous)
                ?? CameraDevices.FirstOrDefault(device => device.Model.StartsWith("MV-CE120-10UC", StringComparison.OrdinalIgnoreCase))
                ?? CameraDevices.FirstOrDefault();
            CameraConnectionStatus = CameraDevices.Count == 0 ? Text("未发现 USB 工业相机。") : Text("请选择工业相机。");
        }
        catch (Exception error)
        {
            CameraDevices = [];
            SelectedCameraDevice = null;
            CameraConnectionStatus = error.Message;
        }
        finally { CameraConnectionBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanConnectCamera))]
    private async Task ConnectCameraAsync()
    {
        if (SelectedCameraDevice is not { } device)
            return;
        CameraConnectionBusy = true;
        CameraConnectionStatus = Text("正在打开工业相机…");
        try
        {
            _camera = await Task.Run(() => MvsUsbCamera.Open(device));
            _connectedSerial = device.SerialNumber;
            CameraConnected = true;
            CameraConnectionStatus = string.Format(Text("已连接 {0}"), device.DisplayName);
        }
        catch (Exception error) { CameraConnectionStatus = error.Message; }
        finally { CameraConnectionBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanDisconnectCamera))]
    private async Task DisconnectCameraAsync()
    {
        CameraConnectionBusy = true;
        try
        {
            Amlab_MonitorStartCameraCommand.Cancel();
            if (Amlab_MonitorStartCameraCommand.ExecutionTask is { } capture)
                await capture;
            await ReleaseCameraAsync(Text("相机已断开。"));
        }
        finally { CameraConnectionBusy = false; }
    }

    private async Task ReleaseCameraAsync(string status)
    {
        var camera = _camera;
        _camera = null;
        try
        {
            if (camera is not null)
                await Task.Run(camera.Dispose);
        }
        finally
        {
            CameraConnected = false;
            CameraConnectionStatus = status;
        }
    }

    internal async Task CloseMonitoringAsync()
    {
        _cameraShuttingDown = true;
        Amlab_MonitorStopCommand.Execute(null);
        DisconnectDevice();

        if (ConnectCameraCommand.ExecutionTask is { } connecting)
            await connecting;
        if (DisconnectCameraCommand.ExecutionTask is { } disconnecting)
            await disconnecting;
        if (Amlab_MonitorStartCameraCommand.ExecutionTask is { } capture)
            await capture;
        await ReleaseCameraAsync(Text("相机已断开。"));
    }

    private bool CanStartCamera() => Amlab_MonitorCanDetect() && CameraConnected && !CameraConnectionBusy && !_cameraShuttingDown;
}
