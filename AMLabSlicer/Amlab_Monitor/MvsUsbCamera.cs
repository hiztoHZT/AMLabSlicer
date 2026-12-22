using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AMLabSlicer.Amlab_Monitor;

public sealed record MvsCameraDevice(string Model, string SerialNumber)
{
    public string DisplayName => $"{Model} · {SerialNumber}";
}

internal sealed class MvsCameraException(string operation, int code)
    : IOException($"{operation} (MVS 0x{unchecked((uint)code):X8})");

internal sealed class MvsUsbCamera : IDisposable
{
    private const uint UsbDevice = 4;
    private const uint ExclusiveAccess = 1;
    private const uint LatestImageOnly = 1;
    private const int MaxDevices = 256;
    private const int DeviceTextLength = 64;
    private const int UsbInfoOffset = 32; // MV_CC_DEVICE_INFO.SpecialInfo
    private const int UsbTextOffset = UsbInfoOffset + 12; // MV_USB3_DEVICE_INFO.chDeviceGUID
    private const string Library = "MvCameraControl.dll";
    private static readonly object EnumerationLock = new();
    private static IntPtr _runtime;
    private static bool _sdkInitialized;

    private IntPtr _handle;
    private bool _grabbing;
    private byte[]? _pixels;

    static MvsUsbCamera()
    {
        NativeLibrary.SetDllImportResolver(typeof(MvsUsbCamera).Assembly, (name, _, _) =>
            name == Library ? _runtime : IntPtr.Zero);
    }

    private MvsUsbCamera(IntPtr handle) => _handle = handle;

    internal static IReadOnlyList<MvsCameraDevice> Enumerate()
    {
        lock (EnumerationLock)
            return EnumerateNative().Select(entry => entry.Device).ToArray();
    }

    internal static MvsUsbCamera Open(MvsCameraDevice device)
    {
        IntPtr handle;
        lock (EnumerationLock)
        {
            var address = EnumerateNative().FirstOrDefault(entry => entry.Device == device).Address;
            if (address == IntPtr.Zero)
                throw new IOException(T("所选工业相机已离线，请刷新设备列表。"));
            Check(MV_CC_CreateHandle(out handle, address), "无法创建相机连接");
        }

        try
        {
            Check(MV_CC_OpenDevice(handle, ExclusiveAccess, 0), "无法打开相机");
            return new MvsUsbCamera(handle);
        }
        catch
        {
            MV_CC_DestroyHandle(handle);
            throw;
        }
    }

    internal void Start()
    {
        Check(MV_CC_SetEnumValueByString(_handle, "TriggerMode", "Off"), "无法切换相机到连续取图");
        Check(MV_CC_SetEnumValueByString(_handle, "AcquisitionMode", "Continuous"), "无法设置相机采集模式");
        Check(MV_CC_SetGrabStrategy(_handle, LatestImageOnly), "无法设置相机取图策略");
        Check(MV_CC_GetIntValue(_handle, "Width", out var width), "无法读取相机图像宽度");
        Check(MV_CC_GetIntValue(_handle, "Height", out var height), "无法读取相机图像高度");
        _pixels = new byte[checked((int)(3L * width.Current * height.Current))];
        Check(MV_CC_StartGrabbing(_handle), "无法启动相机采集");
        _grabbing = true;
    }

    internal byte[] ReadJpeg(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pixels = _pixels ?? throw new InvalidOperationException();
        Check(MV_CC_GetImageForBGR(_handle, pixels, (uint)pixels.Length, out var frame, 1500), "无法读取相机图像");
        token.ThrowIfCancellationRequested();

        var stride = frame.Width * 3;
        if (frame.Width == 0 || frame.Height == 0 || (long)stride * frame.Height > pixels.Length)
            throw new InvalidDataException(T("相机返回了无效的图像尺寸。"));

        var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgr24, null, pixels, stride);
        var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var jpeg = new MemoryStream();
        encoder.Save(jpeg);
        if (jpeg.Length > Amlab_MonitorVisionClient.MaxImageBytes)
            throw new InvalidDataException(T("相机图像超过视觉服务的 12 MiB 限制。"));
        return jpeg.ToArray();
    }

    internal void Stop()
    {
        _pixels = null;
        if (!_grabbing)
            return;
        Check(MV_CC_StopGrabbing(_handle), "无法停止相机采集");
        _grabbing = false;
    }

    public void Dispose()
    {
        if (_handle == IntPtr.Zero)
            return;
        if (_grabbing)
            MV_CC_StopGrabbing(_handle);
        MV_CC_CloseDevice(_handle);
        MV_CC_DestroyHandle(_handle);
        _handle = IntPtr.Zero;
        _grabbing = false;
        _pixels = null;
    }

    private static List<(MvsCameraDevice Device, IntPtr Address)> EnumerateNative()
    {
        if (!_sdkInitialized)
        {
            // The initialization export is present in newer versions of MVS.
            if (_runtime == IntPtr.Zero)
                _runtime = LoadRuntime();
            if (NativeLibrary.TryGetExport(_runtime, "MV_CC_Initialize", out _))
                Check(MV_CC_Initialize(), "无法初始化 MVS");
            _sdkInitialized = true;
        }

        DeviceList list = new() { Devices = new IntPtr[MaxDevices] };
        Check(MV_CC_EnumDevices(UsbDevice, ref list), "无法枚举 USB 工业相机");
        var devices = new List<(MvsCameraDevice, IntPtr)>();
        for (var i = 0; i < Math.Min(list.Count, MaxDevices); i++)
        {
            var address = list.Devices[i];
            if (address == IntPtr.Zero || Marshal.ReadInt32(address, 12) != UsbDevice)
                continue;
            var model = ReadDeviceText(address, 2);
            var serial = ReadDeviceText(address, 6);
            if (serial.Length > 0)
                devices.Add((new MvsCameraDevice(model, serial), address));
        }
        return devices;
    }

    private static string ReadDeviceText(IntPtr address, int field) =>
        (Marshal.PtrToStringAnsi(address + UsbTextOffset + field * DeviceTextLength, DeviceTextLength) ?? "")
            .Split('\0', 2)[0].Trim();

    private static IntPtr LoadRuntime()
    {
        if (!Environment.Is64BitProcess)
            throw new DllNotFoundException(T("MVS 摄像头连接需要 64 位 AMLabSlicer。"));

        string?[] roots =
        [
            Environment.GetEnvironmentVariable("MVCAM_COMMON_RUNENV"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86), "MVS", "Runtime"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), "MVS", "Runtime")
        ];
        foreach (var root in roots.Where(root => !string.IsNullOrWhiteSpace(root)))
        {
            var path = Path.Combine(root!, "Win64_x64", Library);
            if (File.Exists(path) && NativeLibrary.TryLoad(path, typeof(MvsUsbCamera).Assembly,
                    DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.SafeDirectories, out var handle))
                return handle;
        }

        throw new DllNotFoundException(T("无法加载 MVS x64 运行库。请确认已安装海康 MVS 和 USB3 Vision 驱动。"));
    }

    private static string T(string key) => AMLabSlicer.Plugin.Wpf.Localization.UiText.Current.Translate(key);

    private static void Check(int code, string operation)
    {
        if (code != 0)
            throw new MvsCameraException(T(operation), code);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceList
    {
        internal int Count;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxDevices)]
        internal IntPtr[] Devices;
    }

    // Only the needed fields of MVCC_INTVALUE and MV_FRAME_OUT_INFO_EX are exposed.
    // The native functions write the entire structures, including reserved fields.
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct IntValue
    {
        [FieldOffset(0)] internal uint Current;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct FrameInfo
    {
        [FieldOffset(0)] internal ushort Width;
        [FieldOffset(2)] internal ushort Height;
    }

    [DllImport(Library, ExactSpelling = true)] private static extern int MV_CC_Initialize();
    [DllImport(Library, ExactSpelling = true)] private static extern int MV_CC_EnumDevices(uint transport, [In, Out] ref DeviceList list);
    [DllImport(Library, ExactSpelling = true)] private static extern int MV_CC_CreateHandle(out IntPtr handle, IntPtr device);
    [DllImport(Library, ExactSpelling = true)] private static extern int MV_CC_OpenDevice(IntPtr handle, uint access, ushort key);
    [DllImport(Library, ExactSpelling = true)] private static extern int MV_CC_CloseDevice(IntPtr handle);
    [DllImport(Library, ExactSpelling = true)] private static extern int MV_CC_DestroyHandle(IntPtr handle);
    [DllImport(Library, ExactSpelling = true, CharSet = CharSet.Ansi)]
    private static extern int MV_CC_SetEnumValueByString(IntPtr handle, string key, string value);
    [DllImport(Library, ExactSpelling = true, CharSet = CharSet.Ansi)]
    private static extern int MV_CC_GetIntValue(IntPtr handle, string key, out IntValue value);
    [DllImport(Library, ExactSpelling = true)] private static extern int MV_CC_SetGrabStrategy(IntPtr handle, uint strategy);
    [DllImport(Library, ExactSpelling = true)] private static extern int MV_CC_StartGrabbing(IntPtr handle);
    [DllImport(Library, ExactSpelling = true)] private static extern int MV_CC_StopGrabbing(IntPtr handle);
    [DllImport(Library, ExactSpelling = true)]
    private static extern int MV_CC_GetImageForBGR(IntPtr handle, [Out] byte[] image, uint size, out FrameInfo info, int timeout);
}
