using AMLabSlicer.Views;

namespace AMLabSlicer.Amlab_Monitor;

public partial class PrintDecisionSettingsWindow : ThemedWindow
{
    public PrintDecisionSettingsWindow() => InitializeComponent();

    internal PrintDecisionSettingsWindow(Guid selectedProfile) : this()
    {
        var editor = new PrintDecisionSettingsViewModel(selectedProfile);
        editor.Saved += profiles =>
        {
            SavedProfiles = profiles;
            DialogResult = true;
        };
        DataContext = editor;
    }

    internal PrintDecisionProfile[]? SavedProfiles { get; private set; }
}
