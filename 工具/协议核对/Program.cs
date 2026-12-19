using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

// Regenerate the numeric traversal table from the matching, locally deployed WPF editor.
// Only WriteTo and MergeFrom are needed. The native Descriptor properties are null.
if (args.Length != 2) throw new ArgumentException("WireSchema <BeyondEditor.dll> <EditorWire73.json>");
var file = Path.GetFullPath(args[0]);
var hash = Convert.ToHexString(MD5.HashData(File.ReadAllBytes(file)));
if (hash != "F139E15C893BAAF7D744BCFBDC747AF1") throw new InvalidDataException("Expected CN 7.3.0.49816948");
var dll = Assembly.LoadFrom(file);
var output = dll.GetType("jE3s4Dk45jkHBi7v6l5.JHv0CdkN9QschMB0DPB", true);
var input = dll.GetType("XwSir1WvfMKqJJH6Do.Vc0ybCV8mUXD96hAZX", true);
var types = new List<Type>();
int Id(Type t)
{
    int id = types.IndexOf(t);
    if (id < 0) { id = types.Count; types.Add(t); }
    return id;
}
// CN 7.3 receiving factory SRRCRWwU1NR4hiNcLLCw
var commands = new SortedDictionary<int,int>
{
    [1010] = Id(dll.GetType("EJmJR988rdlFeLj0SpfW.vk5xyV88ttVyyPKMVWma", true)),
    [1017] = Id(dll.GetType("stWBlE8D4VcKGnvrQaVV.DVJhgh8DN1isWWumodpm", true)),
    [1020] = Id(dll.GetType("EJrtT38aKPEif3kY04Wx.AbPQOA8aY1husq38xh0F", true)),
    [1022] = Id(dll.GetType("XhibR68imHTN5eouEobc.M70xDI8iOOnLLcRDPkc2", true)),
    [1026] = Id(dll.GetType("Usih5E8KJ70WoxUFPPx9.gmX2qM8KAYE0pLPQTQ6T", true)),
    [3003] = Id(dll.GetType("oAt4c1kz7RAeoblAL2tS.vofWx5kzGGeB5Z15D1Ad", true)),
    [3006] = Id(dll.GetType("WS61hF8qmsl6J9yhvggh.IM9GGN8qOkDsnn1vIGpu", true))
};
var rows = new List<string>();
int edges = 0;
for (int i = 0; i < types.Count; i++)
{
    var t = types[i];
    var fields = new SortedDictionary<int,int>();
    foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
    {
        Type v = p.PropertyType;
        bool repeated = typeof(IList).IsAssignableFrom(v);
        if (repeated) v = v.GetGenericArguments().Single();
        bool message = v.GetMethod("MergeFrom", [input]) != null;
        if (!message && !(repeated && (v.IsPrimitive || v.IsEnum)))
        {
            // Strings, byte strings and unknown fields are NOT child messages.
            if (!v.IsPrimitive && !v.IsEnum && v != typeof(string) && v.Name != "qZBFda98A5gUWkY1IJ")
                throw new InvalidDataException($"Unknown property type {v}");
            continue;
        }
        // Serialize a single non-default property, including each alternative of a oneof.
        var msg = Activator.CreateInstance(t);
        object child = message ? Activator.CreateInstance(v) :
            v.IsEnum ? Enum.ToObject(v, 1) : Convert.ChangeType(1, v);
        if (repeated) ((IList)p.GetValue(msg)).Add(child);
        else p.SetValue(msg, child);
        var buffer = new byte[(int)t.GetMethod("CalculateSize").Invoke(msg, null)];
        t.GetMethod("WriteTo", [output]).Invoke(msg, [Activator.CreateInstance(output, [buffer])]);
        using var reader = new BinaryReader(new MemoryStream(buffer));
        int tag = reader.Read7BitEncodedInt();
        if (tag < 8 || (message && (tag & 7) != 2)) throw new InvalidDataException("Unexpected tag");
        var parsed = Activator.CreateInstance(t);
        t.GetMethod("MergeFrom", [input]).Invoke(parsed, [Activator.CreateInstance(input, [buffer])]);
        if (repeated ? ((IList)p.GetValue(parsed)).Count != 1 : p.GetValue(parsed) == null)
            throw new InvalidDataException($"Round trip failed on {t.Name} field {tag >> 3}");
        // Negative values mark packed scalar formats, positive/zero are message indices.
        int target = message ? Id(v) : v == typeof(float) ? -4 : v == typeof(double) ? -8 : -1;
        if (!message && (tag & 7) == 2 && reader.Read7BitEncodedInt() != -target)
            throw new InvalidDataException($"Unexpected packed width on {v}");
        fields.Add(tag >> 3, target);
    }
    edges += fields.Count;
    rows.Add(JsonSerializer.Serialize(fields));
}
File.WriteAllText(args[1], "{\"Commands\":" + JsonSerializer.Serialize(commands) +
    ",\n\"Messages\":[\n" + string.Join(",\n", rows) + "\n]}\n");
Console.WriteLine($"{commands.Count} commands, {rows.Count} message types, {edges} verified fields");