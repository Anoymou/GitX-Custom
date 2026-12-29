using System.Text.Json.Serialization;

namespace GitX.Client;

public enum LayoutMetric
{
    Title,
    SectionGap,
    Body,
    RowGap,
    Detail,
    DetailGap,
    Subject,
    HistoryGap,
    Code,
    CodeGap
}

/// Percentages preserve the size hierarchy and the original layout at 100%.
public sealed class InterfaceLayout
{
    public const string SmallPreset = "small";
    public const string MediumPreset = "medium";
    public const string StandardPreset = "standard";
    public const string LargePreset = "large";
    public const string CustomPreset = "custom";

    public static readonly string[] Presets =
    [
        SmallPreset,
        MediumPreset,
        StandardPreset,
        LargePreset,
        CustomPreset
    ];

    public static readonly LayoutMetric[] AllMetrics = Enum.GetValues<LayoutMetric>();

    public static readonly (LayoutMetric Font, LayoutMetric Spacing)[] MetricPairs =
    [
        (LayoutMetric.Title, LayoutMetric.SectionGap),
        (LayoutMetric.Body, LayoutMetric.RowGap),
        (LayoutMetric.Detail, LayoutMetric.DetailGap),
        (LayoutMetric.Subject, LayoutMetric.HistoryGap),
        (LayoutMetric.Code, LayoutMetric.CodeGap)
    ];

    public string Preset { get; set; } = StandardPreset;
    public Dictionary<string, int> Custom { get; set; } = new(StringComparer.Ordinal);

    public static bool IsFont(LayoutMetric key) => key is
        LayoutMetric.Title or
        LayoutMetric.Body or
        LayoutMetric.Detail or
        LayoutMetric.Subject or
        LayoutMetric.Code;

    public static (int Min, int Max) Range(LayoutMetric key) => IsFont(key) ? (80, 125) : (40, 160);

    public static int Clamp(LayoutMetric key, int value)
    {
        var (min, max) = Range(key);
        return Math.Clamp(value, min, max);
    }

    public static string KeyName(LayoutMetric key) => key switch
    {
        LayoutMetric.Title => "title",
        LayoutMetric.SectionGap => "sectionGap",
        LayoutMetric.Body => "body",
        LayoutMetric.RowGap => "rowGap",
        LayoutMetric.Detail => "detail",
        LayoutMetric.DetailGap => "detailGap",
        LayoutMetric.Subject => "subject",
        LayoutMetric.HistoryGap => "historyGap",
        LayoutMetric.Code => "code",
        LayoutMetric.CodeGap => "codeGap",
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };

    public static bool TryParseMetric(string? key, out LayoutMetric metric)
    {
        switch (key)
        {
            case "title": metric = LayoutMetric.Title; return true;
            case "sectionGap": metric = LayoutMetric.SectionGap; return true;
            case "body": metric = LayoutMetric.Body; return true;
            case "rowGap": metric = LayoutMetric.RowGap; return true;
            case "detail": metric = LayoutMetric.Detail; return true;
            case "detailGap": metric = LayoutMetric.DetailGap; return true;
            case "subject": metric = LayoutMetric.Subject; return true;
            case "historyGap": metric = LayoutMetric.HistoryGap; return true;
            case "code": metric = LayoutMetric.Code; return true;
            case "codeGap": metric = LayoutMetric.CodeGap; return true;
            default:
                metric = default;
                return false;
        }
    }

    public static string NormalizePreset(string? preset) => preset switch
    {
        SmallPreset or MediumPreset or StandardPreset or LargePreset or CustomPreset => preset,
        _ => StandardPreset
    };

    public static string PresetTitle(string preset, bool zh) => NormalizePreset(preset) switch
    {
        SmallPreset => zh ? "小" : "Small",
        MediumPreset => zh ? "中" : "Medium",
        StandardPreset => zh ? "默认" : "Default",
        LargePreset => zh ? "大" : "Large",
        CustomPreset => zh ? "自定义" : "Custom",
        _ => zh ? "默认" : "Default"
    };

    public static string MetricTitle(LayoutMetric key, bool zh) => key switch
    {
        LayoutMetric.Title => zh ? "标题字号" : "Title size",
        LayoutMetric.SectionGap => zh ? "区块间距" : "Section spacing",
        LayoutMetric.Body => zh ? "正文字号" : "Body size",
        LayoutMetric.RowGap => zh ? "列表间距" : "Row spacing",
        LayoutMetric.Detail => zh ? "说明字号" : "Description size",
        LayoutMetric.DetailGap => zh ? "说明间距" : "Description gap",
        LayoutMetric.Subject => zh ? "提交描述字号" : "Commit subject size",
        LayoutMetric.HistoryGap => zh ? "提交行距" : "Commit spacing",
        LayoutMetric.Code => zh ? "代码字号" : "Code size",
        LayoutMetric.CodeGap => zh ? "代码行距" : "Code spacing",
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };

    public int this[LayoutMetric key]
    {
        get => Get(key);
        set => Set(key, value);
    }

    public int Get(LayoutMetric key) => NormalizePreset(Preset) switch
    {
        SmallPreset => IsFont(key) ? 85 : 50,
        MediumPreset => IsFont(key) ? 93 : 75,
        StandardPreset => 100,
        LargePreset => IsFont(key) ? 112 : 125,
        CustomPreset => Custom != null && Custom.TryGetValue(KeyName(key), out var value) ? Clamp(key, value) : 100,
        _ => 100
    };

    public void Set(LayoutMetric key, int value)
    {
        Preset = NormalizePreset(Preset);
        Custom ??= new(StringComparer.Ordinal);
        if (Preset != CustomPreset)
        {
            Custom = Snapshot();
            Preset = CustomPreset;
        }
        Custom[KeyName(key)] = Clamp(key, value);
    }

    public void SelectPreset(string? next)
    {
        var normalized = NormalizePreset(next);
        Custom ??= new(StringComparer.Ordinal);
        if (normalized == CustomPreset && Custom.Count == 0)
            Custom = Snapshot();
        Preset = normalized;
    }

    public void Normalize()
    {
        Preset = NormalizePreset(Preset);
        var normalized = new Dictionary<string, int>(StringComparer.Ordinal);
        if (Custom != null)
        {
            foreach (var (key, value) in Custom)
            {
                if (TryParseMetric(key, out var metric))
                    normalized[KeyName(metric)] = Clamp(metric, value);
            }
        }
        Custom = normalized;
    }

    public InterfaceLayout Clone()
    {
        var copy = new InterfaceLayout
        {
            Preset = NormalizePreset(Preset),
            Custom = new(StringComparer.Ordinal)
        };
        if (Custom != null)
        {
            foreach (var (key, value) in Custom)
            {
                if (TryParseMetric(key, out var metric))
                    copy.Custom[KeyName(metric)] = Clamp(metric, value);
            }
        }
        return copy;
    }

    public bool Matches(InterfaceLayout? other)
    {
        if (other == null) return false;
        if (NormalizePreset(Preset) != NormalizePreset(other.Preset)) return false;
        foreach (var metric in AllMetrics)
        {
            if (Get(metric) != other.Get(metric)) return false;
        }
        return true;
    }

    private Dictionary<string, int> Snapshot()
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var metric in AllMetrics)
            map[KeyName(metric)] = Get(metric);
        return map;
    }

    public double Scale(double baseValue, LayoutMetric key) => baseValue * Get(key) / 100.0;

    public double Title(double baseValue) => Scale(baseValue, LayoutMetric.Title);
    public double Body(double baseValue) => Math.Max(Math.Min(baseValue, 9.0), Scale(baseValue, LayoutMetric.Body));
    public double Detail(double baseValue) => Math.Max(Math.Min(baseValue, 9.0), Scale(baseValue, LayoutMetric.Detail));
    public double Section(double baseValue) => Scale(baseValue, LayoutMetric.SectionGap);
    public double Row(double baseValue) => Scale(baseValue, LayoutMetric.RowGap);
    public double DetailGap(double baseValue) => Scale(baseValue, LayoutMetric.DetailGap);

    // Scale whitespace separately from text so tight rows can still fit large fonts.
    public double Subject(double baseValue) => Scale(baseValue, LayoutMetric.Subject);

    [JsonIgnore]
    public double SubjectSize => Subject(12.5);

    public double HistoryGap(double baseValue) => Scale(baseValue, LayoutMetric.HistoryGap);

    [JsonIgnore]
    public double HistoryRowHeight =>
        Math.Round(Math.Max(22.0, Math.Max(SubjectSize * 1.5, Detail(11.5) * 1.5)) + HistoryGap(14.0));

    public double CodeGap(double baseValue) => Scale(baseValue, LayoutMetric.CodeGap);

    [JsonIgnore]
    public double CodeSize => Scale(12.0, LayoutMetric.Code);

    [JsonIgnore]
    public double CodeRowHeight => Math.Round(CodeSize * 1.35 + CodeGap(5.8));

    [JsonIgnore]
    public double CodeVerticalPadding => Math.Max(0.5, Math.Round(CodeGap(2.0), 1));
}
