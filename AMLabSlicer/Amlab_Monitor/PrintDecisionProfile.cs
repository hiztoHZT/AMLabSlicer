using System.IO;
using System.Text.Json;
using AMLabSlicer.Amlab_Monitor.Grpc;
using AMLabSlicer.Services;

namespace AMLabSlicer.Amlab_Monitor;

public sealed record PrintDecisionRule(string DefectClass, float Confidence, string Command);

public sealed record PrintDecisionProfile(Guid Id, string Name, IReadOnlyList<PrintDecisionRule> Rules)
{
    internal static readonly PrintDecisionProfile Off = new(Guid.Empty, "", []);
}

internal static class PrintDecisionStore
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private static string ConfigDirectory => Path.GetDirectoryName(Amlab_MonitorModelStore.ConfigPath)!;
    private static string ConfigPath => Path.Combine(ConfigDirectory, "print-decisions.json");
    private static string SelectionPath => Path.Combine(ConfigDirectory, "print-decision-selection.json");

    internal static Guid LoadSelection() => Read(SelectionPath) is { } json
        ? JsonSerializer.Deserialize<Guid>(json)
        : Guid.Empty;

    internal static void SaveSelection(Guid id) => LocalJsonFile.Save(SelectionPath, id);

    internal static (string? Snapshot, PrintDecisionProfile[] Profiles) Load()
    {
        var snapshot = Read(ConfigPath);
        if (snapshot is null)
            return (null, []);
        var profiles = JsonSerializer.Deserialize<PrintDecisionProfile[]>(snapshot, Options);
        if (profiles is null || profiles.Any(profile => profile is null || profile.Id == Guid.Empty ||
            string.IsNullOrWhiteSpace(profile.Name) || profile.Rules is null || !HasValidRules(profile.Rules)) ||
            profiles.Select(profile => profile.Id).Distinct().Count() != profiles.Length)
            throw new InvalidDataException("Invalid print decision configuration.");
        return (snapshot, profiles);
    }

    internal static bool HasValidRules(IReadOnlyList<PrintDecisionRule> rules) =>
        rules.Count > 0 &&
        rules.All(rule => rule is not null && !string.IsNullOrWhiteSpace(rule.DefectClass) &&
            float.IsFinite(rule.Confidence) && rule.Confidence is >= 0 and <= 1 &&
            !string.IsNullOrWhiteSpace(rule.Command) && !rule.Command.Any(char.IsControl)) &&
        rules.Select(rule => rule.DefectClass).Distinct(StringComparer.OrdinalIgnoreCase).Count() == rules.Count;

    internal static bool TrySave(string? snapshot, PrintDecisionProfile[] profiles)
    {
        var path = ConfigPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var writerLock = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (!string.Equals(snapshot, Read(path), StringComparison.Ordinal))
            return false;

        LocalJsonFile.Save(path, profiles);
        return true;
    }

    private static string? Read(string path)
    {
        try { return File.ReadAllText(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}

internal sealed class PrintDecisionTriggers
{
    private const int ClearFramesToRearm = 3;
    private readonly Dictionary<PrintDecisionRule, int> _matched = [];

    internal void Reset() => _matched.Clear();

    internal IEnumerable<PrintDecisionRule> GetCandidates(PrintDecisionProfile profile, IEnumerable<DefectBox> defects)
    {
        var confidenceByClass = defects
            .Where(defect => float.IsFinite(defect.Confidence))
            .GroupBy(defect => defect.ClassName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Max(defect => defect.Confidence), StringComparer.OrdinalIgnoreCase);

        foreach (var rule in profile.Rules)
        {
            if (confidenceByClass.TryGetValue(rule.DefectClass, out var confidence) && confidence >= rule.Confidence)
            {
                if (_matched.ContainsKey(rule))
                    _matched[rule] = 0;
                else
                    yield return rule;
            }
            else if (_matched.TryGetValue(rule, out var clearFrames))
            {
                if (clearFrames + 1 >= ClearFramesToRearm)
                    _matched.Remove(rule);
                else
                    _matched[rule] = clearFrames + 1;
            }
        }
    }

    internal void MarkSent(PrintDecisionRule rule) => _matched[rule] = 0;
}
