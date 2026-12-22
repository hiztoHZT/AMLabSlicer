using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using AMLabSlicer.Plugin.Wpf.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AMLabSlicer.Amlab_Monitor;

internal sealed partial class PrintDecisionSettingsViewModel : ObservableObject
{
    private readonly string? _snapshot;
    private readonly bool _loaded;

    internal PrintDecisionSettingsViewModel(Guid selectedId)
    {
        try
        {
            var (snapshot, profiles) = PrintDecisionStore.Load();
            _snapshot = snapshot;
            foreach (var profile in profiles)
                Profiles.Add(new PrintDecisionProfileEditor(profile));
            _loaded = true;
            SelectedProfile = Profiles.FirstOrDefault(profile => profile.Id == selectedId) ?? Profiles.FirstOrDefault();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Status = string.Format(Text("无法读取打印决策配置：{0}"), error.Message);
        }
    }

    public ObservableCollection<PrintDecisionProfileEditor> Profiles { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProfile), nameof(HasRule))]
    [NotifyCanExecuteChangedFor(nameof(RemoveProfileCommand), nameof(AddRuleCommand), nameof(RemoveRuleCommand))]
    private PrintDecisionProfileEditor? _selectedProfile;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRule))]
    [NotifyCanExecuteChangedFor(nameof(RemoveRuleCommand))]
    private PrintDecisionRuleEditor? _selectedRule;

    [ObservableProperty] private string _status = "";

    internal event Action<PrintDecisionProfile[]>? Saved;

    partial void OnSelectedProfileChanged(PrintDecisionProfileEditor? value) => SelectedRule = value?.Rules.FirstOrDefault();

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void AddProfile()
    {
        var profile = new PrintDecisionProfileEditor(new(Guid.NewGuid(), Text("新建打印决策配置"), []));
        Profiles.Add(profile);
        SelectedProfile = profile;
        AddRule();
    }

    [RelayCommand(CanExecute = nameof(CanEditProfile))]
    private void RemoveProfile()
    {
        if (SelectedProfile is not { } profile)
            return;
        Profiles.Remove(profile);
        SelectedProfile = Profiles.FirstOrDefault();
    }

    [RelayCommand(CanExecute = nameof(CanEditProfile))]
    private void AddRule()
    {
        if (SelectedProfile is not { } profile)
            return;
        var rule = new PrintDecisionRuleEditor(new("", 0.8f, ""));
        profile.Rules.Add(rule);
        SelectedRule = rule;
    }

    [RelayCommand(CanExecute = nameof(CanEditRule))]
    private void RemoveRule()
    {
        if (SelectedProfile is not { } profile || SelectedRule is not { } rule)
            return;
        profile.Rules.Remove(rule);
        SelectedRule = profile.Rules.FirstOrDefault();
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void Save()
    {
        var profiles = Profiles.Select(profile => profile.Build()).ToArray();
        if (profiles.Any(profile => string.IsNullOrWhiteSpace(profile.Name) || !PrintDecisionStore.HasValidRules(profile.Rules)))
        {
            Status = Text("每个配置需要名称和规则。缺陷类别须唯一，置信度须在 0 到 1 之间，指令须为单行。");
            return;
        }
        try
        {
            if (!PrintDecisionStore.TrySave(_snapshot, profiles))
            {
                Status = Text("打印决策配置已在其他窗口修改，请重新打开。");
                return;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status = string.Format(Text("无法保存打印决策配置：{0}"), error.Message);
            return;
        }

        Saved?.Invoke(profiles);
    }

    private bool CanEdit() => _loaded;
    public bool HasProfile => _loaded && SelectedProfile is not null;
    public bool HasRule => HasProfile && SelectedRule is not null;
    private bool CanEditProfile() => HasProfile;
    private bool CanEditRule() => HasRule;
    private static string Text(string key) => UiText.Current.Translate(key);
}

internal sealed partial class PrintDecisionProfileEditor(PrintDecisionProfile profile) : ObservableObject
{
    public Guid Id => profile.Id;
    [ObservableProperty] private string _name = profile.Name;
    public ObservableCollection<PrintDecisionRuleEditor> Rules { get; } = new(profile.Rules.Select(rule => new PrintDecisionRuleEditor(rule)));

    internal PrintDecisionProfile Build() => new(Id, Name.Trim(), Rules.Select(rule => rule.Build()).ToArray());
}

internal sealed partial class PrintDecisionRuleEditor(PrintDecisionRule rule) : ObservableObject
{
    [ObservableProperty] private string _defectClass = rule.DefectClass;
    [ObservableProperty] private string _confidence = rule.Confidence.ToString("G", CultureInfo.CurrentCulture);
    [ObservableProperty] private string _command = rule.Command;

    internal PrintDecisionRule Build() => new(DefectClass.Trim(),
        float.TryParse(Confidence, NumberStyles.Float, CultureInfo.CurrentCulture, out var confidence) ? confidence : float.NaN,
        Command.Trim());
}
