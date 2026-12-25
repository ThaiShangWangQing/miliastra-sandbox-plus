using System.IO;
// CN 7.3 WPF, J3if1Rj8mEgWE53g3qnn.WcGGfR0e1kiVHsFp7USd.y1b0e3VihLI().
// Directory identity belongs to the graph family. Node definitions can be
// shared across several families, so a node's key cannot determine the page.
internal static class GraphFamilies
{
    private readonly record struct Binding(ulong Category, ulong Page, ulong GiaCategory, ulong NodeBase);
    private static readonly Dictionary<ulong,Binding> Registry = new()
    {
        [20000] = new( 4,  800,  9, 20000),
        [20001] = new(13, 2100, 10, 20001),
        [20002] = new(14, 2200, 11, 20002),
        [20003] = new(15, 2300, 22, 20000),
        [20004] = new(16, 2400, 23, 20000),
        [20005] = new(20, 4300, 46, 20000),
        [20006] = new(57, 6300, 47, 20001),
        [20007] = new(58, 6600, 51, 20007),
        [20008] = new(59, 6700, 52, 20002),
        [20009] = new(60, 6800, 53, 20007),
        [20010] = new(67, 7400, 64, 20002)
    };
    private static readonly Dictionary<ulong,ulong> ByPage =
        Registry.ToDictionary(p => p.Value.Page, p => p.Key);

    private static Binding Get(ulong family) => Registry.TryGetValue(family, out var entry)
        ? entry : throw new InvalidDataException($"未识别的节点图族 {family}");

    internal static bool IsKnown(ulong family) => Registry.ContainsKey(family);
    internal static bool IsGraphCategory(ulong category) => Registry.Values.Any(v => v.Category == category);
    internal static bool IsServer(ulong family) => Registry.TryGetValue(family, out var entry) && entry.NodeBase == 20000;
    internal static bool IsClient(ulong family) => Registry.TryGetValue(family, out var entry) && entry.NodeBase != 20000;
    internal static ulong Base(ulong family) => Get(family).NodeBase;
    internal static ulong GiaCategory(ulong family) => Get(family).GiaCategory;
    internal static ulong FromPage(ulong page) => ByPage.GetValueOrDefault(page);

    internal static (ulong Category, ulong Page) Directory(ulong family)
    {
        var entry = Get(family);
        return (entry.Category, entry.Page);
    }
}
