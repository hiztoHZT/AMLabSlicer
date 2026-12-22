using System.Net.Http;
using System.Text.RegularExpressions;
using AMLabSlicer.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AMLabSlicer.Amlab_Monitor;

public enum MonitorConsoleKind { Printer, User, Warning, Automatic }

public sealed record MonitorConsoleLine(string Message, MonitorConsoleKind Kind);

public partial class Amlab_MonitorViewModel
{
    private const int ConsoleCapacity = 100;
    private sealed class SentConsoleCommand(string command, bool automatic, bool emergency, double lastObservedTime)
    {
        public string Command { get; } = command;
        public double LastObservedTime { get; } = lastObservedTime;
        public bool Emergency { get; } = emergency;
        public double Time { get; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
        public MoonrakerConsoleEntry? Echo { get; set; }
        public MonitorConsoleLine Display { get; } = new(automatic ? $"[Auto] > {command}" : $"> {command}",
            automatic ? MonitorConsoleKind.Automatic : MonitorConsoleKind.User);
    }

    private IReadOnlyList<MoonrakerConsoleEntry> _consoleHistory = [];
    private double _consoleClockOffset;
    private readonly List<SentConsoleCommand> _sentConsoleCommands = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(Amlab_MonitorSendConsoleCommand))]
    private string _amlab_MonitorConsoleInput = "";

    [ObservableProperty] private IReadOnlyList<MonitorConsoleLine> _amlab_MonitorConsoleLines = [];
    [ObservableProperty] private string? _amlab_MonitorConsoleHistoryError;
    [ObservableProperty] private string? _amlab_MonitorConsoleStatus;

    private bool _amlab_MonitorSendingCommand;
    private bool _amlab_MonitorSendingStop;
    private int _amlab_MonitorConsoleRequest;

    private void ResetAmlab_MonitorConsole()
    {
        _consoleHistory = [];
        _consoleClockOffset = 0;
        _sentConsoleCommands.Clear();
        Amlab_MonitorConsoleLines = [];
        Amlab_MonitorConsoleInput = "";
        Amlab_MonitorConsoleHistoryError = null;
        Amlab_MonitorConsoleStatus = null;
        _amlab_MonitorSendingCommand = false;
        _amlab_MonitorSendingStop = false;
    }

    private async Task MonitorAmlab_MonitorConsoleAsync(MoonrakerClient client, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            do
            {
                if (!Amlab_MonitorConsolePanelOpen)
                    continue;

                using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
                request.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    var (entries, offset) = await client.ReadConsoleHistoryAsync(request.Token);
                    token.ThrowIfCancellationRequested();
                    if (offset.HasValue)
                        _consoleClockOffset = offset.Value.TotalSeconds;
                    if (!_consoleHistory.SequenceEqual(entries))
                    {
                        _consoleHistory = entries;
                        UpdateConsoleLines();
                    }
                    Amlab_MonitorConsoleHistoryError = null;
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    Amlab_MonitorConsoleHistoryError = "无法读取设备消息";
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void UpdateConsoleLines()
    {
        var attributed = _sentConsoleCommands.Where(command => command.Echo is not null)
            .ToDictionary(command => command.Echo!, command => command.Display);
        foreach (var sent in _sentConsoleCommands.Where(command => command.Echo is null && !command.Emergency))
        {
            // Moonraker supplies the command text and server time, without an originating client ID.
            var estimatedServerTime = sent.Time + _consoleClockOffset;
            var echo = _consoleHistory.FirstOrDefault(entry => entry.IsCommand &&
                entry.Message.Trim() == sent.Command && entry.Time > sent.LastObservedTime &&
                entry.Time >= estimatedServerTime - 2 && entry.Time <= estimatedServerTime + 12 && !attributed.ContainsKey(entry));
            if (echo is not null)
            {
                sent.Echo = echo;
                attributed.Add(echo, sent.Display);
            }
        }

        var recent = _consoleHistory.ToHashSet();
        Amlab_MonitorConsoleLines = _consoleHistory
            .SelectMany(entry => FormatDeviceConsoleEntry(entry, attributed).Select(line => (entry.Time, Line: line)))
            .Concat(_sentConsoleCommands.Where(command => command.Echo is null || !recent.Contains(command.Echo))
                .Select(command => (Time: command.Echo?.Time ?? command.Time + _consoleClockOffset, Line: command.Display)))
            .OrderBy(entry => entry.Time).TakeLast(ConsoleCapacity).Select(entry => entry.Line).ToArray();
    }

    private static IEnumerable<MonitorConsoleLine> FormatDeviceConsoleEntry(MoonrakerConsoleEntry entry,
        Dictionary<MoonrakerConsoleEntry, MonitorConsoleLine> attributed)
    {
        if (attributed.TryGetValue(entry, out var sent))
            return [sent];
        if (entry.IsCommand)
            return [new MonitorConsoleLine($"> {entry.Message}", MonitorConsoleKind.Printer)];
        return entry.Message.Split('\n').Select(line =>
        {
            var text = line.TrimStart();
            var type = text.StartsWith("!!", StringComparison.Ordinal) || text.StartsWith("！！", StringComparison.Ordinal)
                ? MonitorConsoleKind.Warning : MonitorConsoleKind.Printer;
            return new MonitorConsoleLine(line.TrimEnd('\r'), type);
        });
    }

    private bool CanSendAmlab_MonitorConsole()
    {
        if (!DeviceMonitoring || _deviceClient is null ||
            string.IsNullOrWhiteSpace(Amlab_MonitorConsoleInput) ||
            Amlab_MonitorConsoleInput.Contains('\r') || Amlab_MonitorConsoleInput.Contains('\n'))
            return false;

        return Amlab_MonitorIsEmergencyStop(Amlab_MonitorConsoleInput.Trim())
            ? !_amlab_MonitorSendingStop
            : !_amlab_MonitorSendingCommand && !_amlab_MonitorSendingStop && DeviceTelemetry?.KlipperState == "ready";
    }

    [RelayCommand(CanExecute = nameof(CanSendAmlab_MonitorConsole), AllowConcurrentExecutions = true)]
    private async Task Amlab_MonitorSendConsoleAsync()
    {
        if (!CanSendAmlab_MonitorConsole() || _deviceClient is not { } client || _deviceMonitor is not { } monitor)
            return;

        var command = Amlab_MonitorConsoleInput.Trim();
        var stop = Amlab_MonitorIsEmergencyStop(command);
        if (stop)
            _amlab_MonitorSendingStop = true;
        else
            _amlab_MonitorSendingCommand = true;

        Amlab_MonitorConsoleInput = "";
        try { await SendAndLogConsoleCommandAsync(client, monitor, command, automatic: false, monitor.Token); }
        finally
        {
            if (ReferenceEquals(_deviceMonitor, monitor))
            {
                if (stop)
                    _amlab_MonitorSendingStop = false;
                else
                    _amlab_MonitorSendingCommand = false;
                Amlab_MonitorSendConsoleCommand.NotifyCanExecuteChanged();
            }
        }
    }

    private async Task TrySendAutomaticCommandAsync(string command, string filename, Func<bool> isCurrent, Action markSent,
        CancellationToken token)
    {
        if (_deviceClient is not { } client || _deviceMonitor is not { } monitor ||
            _amlab_MonitorSendingCommand || _amlab_MonitorSendingStop || !isCurrent())
            return;

        _amlab_MonitorSendingCommand = true;
        Amlab_MonitorSendConsoleCommand.NotifyCanExecuteChanged();
        try
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token, monitor.Token);
            request.CancelAfter(TimeSpan.FromSeconds(5));
            var status = await client.ReadTelemetryAsync(request.Token);
            if (!isCurrent() || _amlab_MonitorSendingStop || status is not { KlipperState: "ready", PrintState: "printing" } ||
                status.Filename != filename)
                return;

            request.CancelAfter(Timeout.InfiniteTimeSpan);
            request.Token.ThrowIfCancellationRequested();
            markSent();
            await SendAndLogConsoleCommandAsync(client, monitor, command, automatic: true, request.Token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || !ReferenceEquals(_deviceMonitor, monitor)) { }
        catch (Exception) when (ReferenceEquals(_deviceMonitor, monitor))
        {
            Amlab_MonitorConsoleStatus = Text("自动指令未发送，无法确认打印机状态。");
        }
        finally
        {
            if (ReferenceEquals(_deviceMonitor, monitor))
            {
                _amlab_MonitorSendingCommand = false;
                Amlab_MonitorSendConsoleCommand.NotifyCanExecuteChanged();
            }
        }
    }

    private async Task SendAndLogConsoleCommandAsync(MoonrakerClient client, CancellationTokenSource monitor, string command,
        bool automatic, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stop = Amlab_MonitorIsEmergencyStop(command);
        _sentConsoleCommands.Add(new SentConsoleCommand(command, automatic, stop, _consoleHistory.LastOrDefault()?.Time ?? 0));
        if (_sentConsoleCommands.Count > ConsoleCapacity)
            _sentConsoleCommands.RemoveAt(0);
        UpdateConsoleLines();

        var request = ++_amlab_MonitorConsoleRequest;
        SetStatus(Text("正在发送命令…"));
        try
        {
            await client.SendConsoleCommandAsync(command, stop, token);
            SetStatus(Text("设备已确认命令"));
        }
        catch (HttpRequestException error) when (error.StatusCode is { } code && (int)code is >= 400 and < 500)
        {
            SetStatus(string.Format(Text("命令被拒绝：{0}"), error.Message));
        }
        catch (Exception)
        {
            SetStatus(Text("未收到命令确认，请先检查设备状态"));
        }

        void SetStatus(string status)
        {
            if (ReferenceEquals(_deviceMonitor, monitor) && request == _amlab_MonitorConsoleRequest)
                Amlab_MonitorConsoleStatus = automatic ? $"[Auto] {status}" : status;
        }
    }

    private static bool Amlab_MonitorIsEmergencyStop(string command) =>
        Regex.IsMatch(command, @"^(?:N\d+\s*)?M112(?=\s|;|\*|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
