using System.Collections;
using System.Globalization;
using AMLabSlicer.Core.Toolpaths;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AMLabSlicer.ViewModel;

public sealed partial class PreviewLayer(int index, int number, string title, int first, int end) : ObservableObject
{
    public int Index { get; } = index;
    public int Number { get; } = number;
    public string Title { get; } = title;
    public int First { get; } = first;
    public int End { get; } = end;
    public int Count => End - First;
    [ObservableProperty] private bool _isVisible = true;
}

public sealed record PreviewListingItem(int GroupIndex, int Row, string Text, string SourceNumber,
    string GroupCount = "", bool IsExpanded = false)
{
    public bool IsHeader => Row == 0;
}

public partial class PreviewWorkspaceViewModel
{
    private ToolpathPreview? _navigationPath;
    private bool _expanded;
    private bool[]? _beforeSolo;
    private bool _settingVisibility;
    private int _selectionRevision;
    private int _visibilityRevision;

    [ObservableProperty] private IReadOnlyList<PreviewLayer> _layers = [];
    [ObservableProperty] private IList? _listing;
    [ObservableProperty] private int _selectedGroupIndex = -1;
    [ObservableProperty] private int _lineNumber;
    [ObservableProperty] private string _rawInstruction = "";
    [ObservableProperty] private string _instructionDescription = "";
    [ObservableProperty] private IReadOnlyList<KeyValuePair<string, string>> _instructionValues = [];
    [ObservableProperty] private string _sourceLineLabel = "";
    [ObservableProperty] private string _visibleLayersLabel = "";
    [ObservableProperty] private bool _showDeposit = true;
    [ObservableProperty] private bool _onlyCurrentLayer;
    [ObservableProperty] private string _algorithmName = "";
    [ObservableProperty] private string _algorithmVersion = "";
    [ObservableProperty] private string _printerConfiguration = "";
    [ObservableProperty] private string _algorithmConfiguration = "";
    [ObservableProperty] private string _estimatedTime = "";
    [ObservableProperty] private string _estimatedTimeNote = "";

    public bool HasSource => Layers.Count > 0;
    public bool HasLayers => LayerCount > 0;
    public int LayerCount => Layers.Count == 0 ? 0 : Layers[^1].Number;
    public int LayerMinimum => Layers.Count == 0 ? 0 : Layers[0].Number;
    public int LineCount => SelectedGroup?.Count ?? 0;
    public int LineMinimum => HasSource ? 1 : 0;
    public int LayerNumber
    {
        get => SelectedGroup?.Number ?? 0;
        set
        {
            if (!HasLayers) return;
            SelectGroup(Math.Clamp(value, LayerMinimum, LayerCount) - LayerMinimum);
        }
    }
    public string LayerTitle => SelectedGroup?.Title ?? "";
    public string LayerDisplayTitle => SelectedGroup is { IsVisible: false } ? Format("{0} · 已隐藏", LayerTitle) : LayerTitle;
    public string LineTitle => _navigationPath?.IsOfflinePoseFile == true ? "位姿编号" :
        SelectedGroup?.Number > 0 ? "当前层行号" : "指令行号";
    public string ListingTitle => _navigationPath?.IsOfflinePoseFile == true ? "位姿明细" : "G-code 明细";
    public int ListingIndex => SelectedGroup is { } group ? group.Index + (_expanded ? LineNumber : 0) : -1;
    public int SelectionRevision => _selectionRevision;
    public int VisibilityRevision => _visibilityRevision;
    internal int SelectedMoveIndex { get; private set; } = -1;
    internal int ActiveMoveEnd { get; private set; }
    private PreviewLayer? SelectedGroup => SelectedGroupIndex >= 0 ? Layers[SelectedGroupIndex] : null;

    private static string Format(string key, params object[] values) =>
        string.Format(CultureInfo.CurrentCulture, key, values);

    private void SetFileInfo(GCodeFileInfo? info, double? feedEstimate = null)
    {
        AlgorithmName = Display(info?.Algorithm);
        AlgorithmVersion = Display(info?.Version);
        PrinterConfiguration = Display(info?.Printer);
        AlgorithmConfiguration = Display(info?.Preset);
        bool supplied = info?.EstimatedSeconds is > 0 and < 3.15e10;
        var seconds = supplied ? info!.EstimatedSeconds : feedEstimate;
        if (seconds is > 0 and < 3.15e10)
        {
            var time = TimeSpan.FromSeconds(seconds.Value);
            string label = time.ToString(time.Days > 0 ? @"d\.hh\:mm\:ss" : @"hh\:mm\:ss", CultureInfo.CurrentCulture);
            EstimatedTime = supplied ? label : Format("{0}（按进给估算）", label);
        }
        else EstimatedTime = "—";
        EstimatedTimeNote = seconds.HasValue && !supplied ? "按已识别指令的进给计算，不含加减速、加热、归零和固件宏。" : "";

        static string Display(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
    }

    private void SetNavigation(ToolpathPreview? path)
    {
        foreach (var group in Layers) group.PropertyChanged -= OnLayerVisibilityChanged;
        _navigationPath = path;
        _beforeSolo = null;
        OnlyCurrentLayer = false;
        SelectedGroupIndex = -1;
        int layerNumber = 0;
        if (path?.Groups is { } groups)
        {
            bool grouped = groups.Any(group => group.IsLayer);
            Layers = groups.Select((group, index) =>
            {
                int number = group.IsLayer ? ++layerNumber : 0;
                string label = group.IsLayer ? Format("第 {0} 层", number) :
                    grouped ? "起始指令" : "未分层指令";
                return new PreviewLayer(index, number, label, group.StartLine, group.EndLine);
            }).ToArray();
        }
        else if (path?.Moves.Count > 0)
            Layers = [new(0, 0, "离线位姿", 1, path.Moves.Count + 1)];
        else
            Layers = [];
        foreach (var group in Layers) group.PropertyChanged += OnLayerVisibilityChanged;
        OnPropertyChanged(nameof(HasSource));
        OnPropertyChanged(nameof(HasLayers));
        OnPropertyChanged(nameof(LayerMinimum));
        OnPropertyChanged(nameof(LayerCount));
        OnPropertyChanged(nameof(ListingTitle));
        OnPropertyChanged(nameof(LineMinimum));
        if (HasSource)
            SelectGroup(Layers.Count - 1);
        else
        {
            Listing = null;
            LineNumber = 0;
            NotifyGroupSelection();
            UpdateInstruction();
        }
        NotifyVisibility();
    }

    internal void SelectGroup(int index, bool toggle = false)
    {
        if (index < 0 || index >= Layers.Count) return;
        if (SelectedGroupIndex == index)
        {
            if (toggle || !_expanded)
            {
                _expanded = toggle ? !_expanded : true;
                UpdateListing();
            }
            return;
        }
        SelectedGroupIndex = index;
        _expanded = true;
        var group = Layers[index];
        var path = _navigationPath!;
        int lastMove = FindMoveBefore(path, group.End) - 1;
        int lastLine = path.Source is null ? group.Count :
            lastMove >= 0 && path.Moves[lastMove].SourceLine >= group.First
                ? path.Moves[lastMove].SourceLine - group.First + 1
                : group.Count;
        NotifyGroupSelection();
        int previous = LineNumber;
        LineNumber = lastLine;
        UpdateListing();
        if (previous == LineNumber) UpdateInstruction();
        if (OnlyCurrentLayer) ApplySolo();
    }

    private void NotifyGroupSelection()
    {
        OnPropertyChanged(nameof(LayerNumber));
        OnPropertyChanged(nameof(LayerTitle));
        OnPropertyChanged(nameof(LayerDisplayTitle));
        OnPropertyChanged(nameof(LineTitle));
        OnPropertyChanged(nameof(LineCount));
    }

    internal void SelectListingItem(PreviewListingItem item)
    {
        if (item.IsHeader) SelectGroup(item.GroupIndex, toggle: true);
        else LineNumber = item.Row;
    }

    private void UpdateListing()
    {
        Listing = new ListingRows(_navigationPath!, Layers, SelectedGroupIndex, _expanded);
        OnPropertyChanged(nameof(ListingIndex));
    }

    partial void OnLineNumberChanged(int value)
    {
        int clamped = Math.Clamp(value, LineMinimum, LineCount);
        if (clamped != value)
        {
            LineNumber = clamped;
            return;
        }
        UpdateInstruction();
    }

    internal string? GetLinePreviewText(int row)
    {
        if (_navigationPath is not { } path || SelectedGroup is not { } group || row < 1 || row > group.Count)
            return null;
        int index = group.First + row - 2;
        return path.Source is { } source ? source.Lines[index] : FormatPose(path.Moves[index].To);
    }

    private static string FormatPose(ToolpathPose pose) => FormattableString.Invariant(
        $"X{pose.X:F3} Y{pose.Y:F3} Z{pose.Z:F3} A{pose.A:F3} B{pose.B:F3}");

    private void UpdateInstruction()
    {
        var group = SelectedGroup;
        var path = _navigationPath;
        SelectedMoveIndex = -1;
        ActiveMoveEnd = 0;
        RawInstruction = InstructionDescription = SourceLineLabel = "";
        InstructionValues = [];
        if (group is not null && path is not null && LineNumber > 0)
        {
            int sourceLine = group.First + LineNumber - 1;
            if (path.Source is { } source)
            {
                var raw = source.Lines[sourceLine - 1];
                ActiveMoveEnd = FindMoveBefore(path, sourceLine + 1);
                if (ActiveMoveEnd > 0 && path.Moves[ActiveMoveEnd - 1].SourceLine == sourceLine)
                    SelectedMoveIndex = ActiveMoveEnd - 1;
                var move = SelectedMoveIndex >= 0 ? path.Moves[SelectedMoveIndex] : (ToolpathMove?)null;
                var instruction = GCodePreview.InspectLine(raw, move);
                RawInstruction = raw;
                InstructionDescription = instruction.Description;
                InstructionValues = instruction.Words.Select(word =>
                    new KeyValuePair<string, string>(word.Key, word.Value.ToString("0.#########", CultureInfo.InvariantCulture))).ToArray();
                SourceLineLabel = Format("源文件 L{0}", sourceLine);
            }
            else
            {
                var move = path.Moves[sourceLine - 1];
                SelectedMoveIndex = sourceLine - 1;
                ActiveMoveEnd = sourceLine;
                RawInstruction = $"#{move.SourceLine}";
                InstructionDescription = move.Kind == ToolpathMoveKind.Deposit ? "沉积移动" : "空移";
                InstructionValues = new[] { ("X", move.To.X, "mm"), ("Y", move.To.Y, "mm"), ("Z", move.To.Z, "mm"),
                    ("A", move.To.A, "°"), ("B", move.To.B, "°") }.Select(value =>
                    new KeyValuePair<string, string>(value.Item1, FormattableString.Invariant($"{value.Item2:F3} {value.Item3}"))).ToArray();
            }
        }
        OnPropertyChanged(nameof(ListingIndex));
        _selectionRevision++;
        OnPropertyChanged(nameof(SelectionRevision));
    }

    internal static int FindMoveBefore(ToolpathPreview path, int sourceLine)
    {
        int left = 0, right = path.Moves.Count;
        while (left < right)
        {
            int middle = left + (right - left) / 2;
            if (path.Moves[middle].SourceLine < sourceLine) left = middle + 1;
            else right = middle;
        }
        return left;
    }

    private void OnLayerVisibilityChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (_settingVisibility || args.PropertyName != nameof(PreviewLayer.IsVisible)) return;
        _beforeSolo = null;
        OnlyCurrentLayer = false;
        NotifyVisibility();
    }

    partial void OnOnlyCurrentLayerChanged(bool value)
    {
        if (!HasSource || _beforeSolo is null && !value) return;
        if (value)
        {
            _beforeSolo = Layers.Select(group => group.IsVisible).ToArray();
            ApplySolo();
        }
        else
        {
            var previous = _beforeSolo!;
            _beforeSolo = null;
            SetVisibility(group => previous[group.Index]);
        }
    }

    private void ApplySolo() => SetVisibility(group => group.Index == SelectedGroupIndex);

    [RelayCommand]
    private void ShowAllLayers()
    {
        _beforeSolo = null;
        OnlyCurrentLayer = false;
        SetVisibility(_ => true);
    }

    private void SetVisibility(Func<PreviewLayer, bool> visible)
    {
        _settingVisibility = true;
        foreach (var group in Layers) group.IsVisible = visible(group);
        _settingVisibility = false;
        NotifyVisibility();
    }

    private void NotifyVisibility()
    {
        int visible = Layers.Count(group => group.IsVisible && (!HasLayers || group.Number > 0));
        VisibleLayersLabel = HasSource ? Format("{0} / {1} 可见", visible, HasLayers ? LayerCount : Layers.Count) : "";
        OnPropertyChanged(nameof(LayerDisplayTitle));
        _visibilityRevision++;
        OnPropertyChanged(nameof(VisibilityRevision));
    }

    // The WPF list virtualizes its containers; this indexed view also avoids allocating a row per source line.
    private sealed class ListingRows(ToolpathPreview path, IReadOnlyList<PreviewLayer> groups, int groupIndex,
        bool expanded) : IList
    {
        private int ExpandedCount => expanded ? groups[groupIndex].Count : 0;
        public int Count => groups.Count + ExpandedCount;
        public bool IsReadOnly => true;
        public bool IsFixedSize => true;
        public bool IsSynchronized => false;
        public object SyncRoot => this;

        public object? this[int index]
        {
            get
            {
                if (index < 0 || index >= Count) throw new ArgumentOutOfRangeException(nameof(index));
                if (index <= groupIndex || index > groupIndex + ExpandedCount)
                {
                    int group = index <= groupIndex ? index : index - ExpandedCount;
                    var entry = groups[group];
                    return new PreviewListingItem(group, 0, entry.Title, "",
                        entry.Count.ToString("N0", CultureInfo.CurrentCulture), group == groupIndex && expanded);
                }
                var row = index - groupIndex;
                int sourceIndex = groups[groupIndex].First + row - 2;
                return path.Source is { } source
                    ? new PreviewListingItem(groupIndex, row, source.Lines[sourceIndex], (sourceIndex + 1).ToString(CultureInfo.InvariantCulture))
                    : new PreviewListingItem(groupIndex, row, FormatPose(path.Moves[sourceIndex].To),
                        $"#{path.Moves[sourceIndex].SourceLine}");
            }
            set => throw new NotSupportedException();
        }

        public int IndexOf(object? value)
        {
            if (value is not PreviewListingItem item || item.GroupIndex < 0 || item.GroupIndex >= groups.Count) return -1;
            if (item.Row == 0) return item.GroupIndex + (item.GroupIndex > groupIndex ? ExpandedCount : 0);
            return item.GroupIndex == groupIndex && item.Row <= ExpandedCount ? groupIndex + item.Row : -1;
        }
        public bool Contains(object? value) => IndexOf(value) >= 0;
        public IEnumerator GetEnumerator()
        {
            for (int index = 0; index < Count; index++) yield return this[index];
        }
        public void CopyTo(Array array, int index)
        {
            foreach (var item in this) array.SetValue(item, index++);
        }
        public int Add(object? value) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();
        public void Insert(int index, object? value) => throw new NotSupportedException();
        public void Remove(object? value) => throw new NotSupportedException();
        public void RemoveAt(int index) => throw new NotSupportedException();
    }
}
