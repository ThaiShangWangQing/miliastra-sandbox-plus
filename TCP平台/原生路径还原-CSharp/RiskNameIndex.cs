using System.Text;

// Resolves resource ids to the names stored beside them in the saved level. The category
// directories only keep (type, id) leaves, but the resource definition records in the same
// file repeat the id next to a display name, so one bounded walk is enough to label the
// validation lists without querying the editor.
internal sealed class RiskNameIndex
{
    private readonly Dictionary<uint, string> names = new();

    internal RiskNameIndex(byte[] root, IReadOnlySet<uint> targets)
    {
        if (targets.Count == 0) return;
        Walk(root, targets, 0);
    }

    internal string Label(ulong id) => id <= uint.MaxValue && names.TryGetValue((uint)id, out var name)
        ? $"{name}（{id}）" : id.ToString();

    private void Walk(byte[] message, IReadOnlySet<uint> targets, int depth)
    {
        if (depth > 7) return;
        (int Field, ulong Number, byte[]? Body)[] fields;
        try { fields = Proto.Fields(message).ToArray(); }
        catch (Exception ex) when (ex is InvalidDataException or OverflowException) { return; }
        if (fields.Length > 400) return;
        uint? hit = null;
        foreach (var field in fields)
            if (field.Body == null && field.Number is > 0 and <= uint.MaxValue && targets.Contains((uint)field.Number))
            {
                hit = (uint)field.Number;
                break;
            }
        if (hit is {} id && !names.ContainsKey(id))
        {
            var name = FirstName(message, 0);
            if (name != null) names[id] = name;
        }
        foreach (var field in fields)
            if (field.Body != null) Walk(field.Body, targets, depth + 1);
    }

    private static string? FirstName(byte[] message, int depth)
    {
        if (depth > 3) return null;
        (int Field, ulong Number, byte[]? Body)[] fields;
        try { fields = Proto.Fields(message).ToArray(); }
        catch (Exception ex) when (ex is InvalidDataException or OverflowException) { return null; }
        foreach (var field in fields)
        {
            if (field.Body == null) continue;
            var text = Text(field.Body);
            if (text != null) return text;
            text = FirstName(field.Body, depth + 1);
            if (text != null) return text;
        }
        return null;
    }

    private static string? Text(byte[] body)
    {
        string text;
        try { text = new UTF8Encoding(false, true).GetString(body).Trim(); }
        catch (DecoderFallbackException) { return null; }
        if (text.Length is 0 or > 60 || text.Contains('<') || text.Contains('>')) return null;
        if (text is "root" or "MPActionGroup" or "GI_RootNode") return null;
        bool cjk = false;
        foreach (var c in text)
        {
            if (char.IsControl(c)) return null;
            if (c >= 0x2E80) cjk = true;
        }
        if (!cjk && text.All(c => char.IsLetterOrDigit(c) || c is '_' or '.')) return null;
        return text;
    }
}
