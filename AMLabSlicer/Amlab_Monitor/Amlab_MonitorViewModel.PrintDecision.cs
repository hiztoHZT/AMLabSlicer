using System.IO;
using System.Text.Json;
using System.Windows;
using AMLabSlicer.Amlab_Monitor.Grpc;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AMLabSlicer.Amlab_Monitor;

public partial class Amlab_MonitorViewModel
{
    private readonly PrintDecisionTriggers _decisionTriggers = new();
    private string? _decisionJobFile;
    private int _decisionVersion;
    private bool _refreshingDecisionProfiles;

    private sealed record PrintDecisionContext(PrintDecisionProfile Profile, CancellationTokenSource Monitor, int Version);

    [ObservableProperty] private IReadOnlyList<PrintDecisionProfile> _printDecisionProfiles = [];
    [ObservableProperty] private PrintDecisionProfile? _selectedPrintDecisionProfile;

    private void LoadPrintDecisionProfiles()
    {
        try { SetPrintDecisionProfiles(PrintDecisionStore.Load().Profiles, LoadPrintDecisionSelection()); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            SetPrintDecisionProfiles([], Guid.Empty);
            Amlab_MonitorConsoleStatus = string.Format(Text("无法读取打印决策配置：{0}"), error.Message);
        }
    }

    private Guid LoadPrintDecisionSelection()
    {
        try { return PrintDecisionStore.LoadSelection(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Amlab_MonitorConsoleStatus = string.Format(Text("无法恢复当前打印决策配置：{0}"), error.Message);
            return Guid.Empty;
        }
    }

    private void SavePrintDecisionSelection(Guid id)
    {
        try { PrintDecisionStore.SaveSelection(id); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Amlab_MonitorConsoleStatus = string.Format(Text("无法保存当前打印决策配置：{0}"), error.Message);
        }
    }

    private void SetPrintDecisionProfiles(IEnumerable<PrintDecisionProfile> profiles, Guid selectedId)
    {
        var previous = SelectedPrintDecisionProfile;
        PrintDecisionProfile[] available = [PrintDecisionProfile.Off, .. profiles];
        var selected = available.FirstOrDefault(profile => profile.Id == selectedId) ?? PrintDecisionProfile.Off;
        _refreshingDecisionProfiles = true;
        try
        {
            PrintDecisionProfiles = available;
            SelectedPrintDecisionProfile = selected;
        }
        finally { _refreshingDecisionProfiles = false; }

        if (previous?.Id != selected.Id || !previous.Rules.SequenceEqual(selected.Rules))
            ResetPrintDecisionTriggers();
    }

    partial void OnSelectedPrintDecisionProfileChanged(PrintDecisionProfile? value)
    {
        if (_refreshingDecisionProfiles || value is null)
            return;
        ResetPrintDecisionTriggers();
        SavePrintDecisionSelection(value.Id);
    }

    private void ResetPrintDecisionTriggers()
    {
        _decisionVersion++;
        _decisionTriggers.Reset();
    }

    [RelayCommand]
    private void OpenPrintDecisionSettings()
    {
        var dialog = new PrintDecisionSettingsWindow(SelectedPrintDecisionProfile?.Id ?? Guid.Empty)
        {
            Owner = Application.Current.MainWindow
        };
        if (dialog.ShowDialog() == true && dialog.SavedProfiles is { } profiles)
        {
            var selectedId = SelectedPrintDecisionProfile?.Id ?? Guid.Empty;
            SetPrintDecisionProfiles(profiles, selectedId);
            if (SelectedPrintDecisionProfile?.Id != selectedId)
                SavePrintDecisionSelection(Guid.Empty);
        }
    }

    partial void OnDeviceTelemetryChanged(Services.MoonrakerTelemetry? value)
    {
        if (value is { PrintState: "printing" or "paused", Filename: { Length: > 0 } filename })
        {
            if (_decisionJobFile == filename)
                return;
            _decisionJobFile = filename;
        }
        else if (value?.PrintState is "standby" or "complete" or "cancelled" or "error")
        {
            if (_decisionJobFile is null)
                return;
            _decisionJobFile = null;
        }
        else
            return;

        ResetPrintDecisionTriggers();
    }

    private PrintDecisionContext? CapturePrintDecision() =>
        _deviceMonitor is { } monitor && _decisionJobFile is not null &&
        DeviceTelemetry is { KlipperState: "ready", PrintState: "printing" } &&
        SelectedPrintDecisionProfile is { Rules.Count: > 0 } profile
            ? new PrintDecisionContext(profile, monitor, _decisionVersion) : null;

    private static DetectionOptions GetDecisionInferenceOptions(DetectionOptions options, PrintDecisionContext? decision)
    {
        if (decision is null)
            return options;
        var confidence = decision.Profile.Rules.Min(rule => rule.Confidence);
        if (confidence >= options.Confidence)
            return options;
        var inferenceOptions = options.Clone();
        inferenceOptions.Confidence = confidence;
        return inferenceOptions;
    }

    private async Task ApplyPrintDecisionsAsync(PrintDecisionContext decision, DetectionOptions options,
        DetectionResult result, PrintDecisionTriggers triggers, CancellationToken token)
    {
        bool IsCurrent() => !token.IsCancellationRequested && ReferenceEquals(decision.Monitor, _deviceMonitor) &&
            ReferenceEquals(decision.Profile, SelectedPrintDecisionProfile) && decision.Version == _decisionVersion &&
            DeviceTelemetry is { KlipperState: "ready", PrintState: "printing" } &&
            options.Equals(ReadOptions(reportError: false));

        if (!IsCurrent() || _decisionJobFile is not { } filename)
            return;
        foreach (var rule in triggers.GetCandidates(decision.Profile, result.Defects).ToArray())
        {
            if (!IsCurrent())
                break;
            await TrySendAutomaticCommandAsync(rule.Command, filename, IsCurrent, () => triggers.MarkSent(rule), token);
        }
    }
}
