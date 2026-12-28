namespace GitX.Client;

public static class RepoAccent
{
    public const int PaletteCount = 8;
    public const int DefaultFixedIndex = 1;
    public const string PerRepositoryMode = "perRepository";
    public const string FixedMode = "fixed";

    public static string NormalizeMode(string? mode) =>
        string.Equals(mode, FixedMode, StringComparison.OrdinalIgnoreCase)
            ? FixedMode
            : PerRepositoryMode;

    public static int NormalizeIndex(int index) =>
        (int)(Math.Abs((long)index) % PaletteCount);

    public static int StableHashIndex(string name)
    {
        unchecked
        {
            int hash = 17;
            foreach (char ch in name)
                hash = hash * 31 + char.ToLowerInvariant(ch);
            return NormalizeIndex(hash);
        }
    }

    public static int ResolveIndex(string? mode, int fixedIndex, int repositoryAccentIndex) =>
        NormalizeMode(mode) == FixedMode
            ? NormalizeIndex(fixedIndex)
            : NormalizeIndex(repositoryAccentIndex);

    public static int ResolveIndexForName(string? mode, int fixedIndex, string name) =>
        NormalizeMode(mode) == FixedMode
            ? NormalizeIndex(fixedIndex)
            : StableHashIndex(name);

    public static string Name(int index, bool zh) => NormalizeIndex(index) switch
    {
        0 => zh ? "珊瑚橙红" : "Coral Red",
        1 => zh ? "钴蓝" : "Cobalt Blue",
        2 => zh ? "琥珀橙" : "Amber Orange",
        3 => zh ? "翡翠绿" : "Emerald Green",
        4 => zh ? "青碧" : "Teal",
        5 => zh ? "紫罗兰" : "Violet",
        6 => zh ? "玫粉" : "Rose Pink",
        7 => zh ? "靛蓝" : "Indigo",
        _ => zh ? "钴蓝" : "Cobalt Blue"
    };
}
