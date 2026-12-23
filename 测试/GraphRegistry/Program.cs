using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

// Use the installed editor's actual registry, never infer a graph family from a node key.
if (args.Length != 2) throw new ArgumentException("GraphRegistry <BeyondEditor.dll> <registry.json>");
var file = Path.GetFullPath(args[0]);
if (Convert.ToHexString(MD5.HashData(File.ReadAllBytes(file))) != "F139E15C893BAAF7D744BCFBDC747AF1")
    throw new InvalidDataException("Expected CN 7.3.0.49816948");
var asm = Assembly.LoadFrom(file);
var type = asm.GetType("A0E22qj8BNkpXqLMxWHK.J3if1Rj8mEgWE53g3qnn+WcGGfR0e1kiVHsFp7USd", true);
var all = (IDictionary)type.GetMethod("y1b0e3VihLI").Invoke(null, null);
var output = new SortedDictionary<ulong,ulong[]>();
foreach (DictionaryEntry entry in all)
{
    ulong family = Convert.ToUInt64(entry.Key);
    var item = entry.Value;
    ulong Read(string name) => Convert.ToUInt64(item.GetType()
        .GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        .GetValue(item));
    ulong cat = Read("jZTjHX872SZ"), page = Read("TJnjH9tY48E");
    ulong node = Read("snWjHLUDDqL"), asset = Read("VUijHcRW9dA");
    if (family != Read("Q7VjH07ycMY") || GraphFamilies.Directory(family) != (cat, page)
        || GraphFamilies.FromPage(page) != family || GraphFamilies.Base(family) != node
        || GraphFamilies.GiaCategory(family) != asset
        || GraphFamilies.IsServer(family) != (Read("GkdjHtoTUkT") == 1)
        || GraphFamilies.IsClient(family) != (Read("f6rjHrKYuUU") == 1))
        throw new InvalidDataException($"Unexpected registration for {family}");
    output.Add(family, [cat, page, asset, node]);
}
var reduced = (IDictionary)type.GetMethod("Err0elXgMta").Invoke(null, [1u]);
if (!output.Keys.Except(reduced.Keys.Cast<object>().Select(Convert.ToUInt64))
    .SequenceEqual(new ulong[]{ 20002, 20004, 20010 }))
    throw new InvalidDataException("Unexpected filtered registry");
File.WriteAllText(args[1], JsonSerializer.Serialize(output));
Console.WriteLine($"WPF and NativeSession agree on {output.Count} families ({reduced.Count} in mode 1)");
