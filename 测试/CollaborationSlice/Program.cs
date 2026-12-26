// dotnet run --project 测试/CollaborationSlice -c Release -- [sample.gil ...]
// Runs in memory. Never starts a host or writes to the original project.
using System.Buffers.Binary;
using System.Text.Json;
using static Wire;
using Key = (ulong Family, ulong Id);

static void Assert(bool test, string hint)
{
    if (!test) throw new InvalidDataException(hint);
}
static void Reject(Func<byte[]> project)
{
    try { project(); }
    catch (InvalidDataException) { return; }
    throw new InvalidDataException("An invalid share was accepted.");
}
static byte[] Envelope(byte[] root)
{
    var gil=new byte[24+root.Length];
    BinaryPrimitives.WriteInt32BigEndian(gil.AsSpan(16),root.Length);
    root.CopyTo(gil,20);
    return gil;
}
static byte[] Graph(ulong family, ulong id, string name, bool custom=false)
{
    var key=Join(UInt(1,10000), UInt(2,family), UInt(3,21001), UInt(5,id));
    var def=Join(UInt(1,10001), UInt(2,GraphFamilies.Base(family)), UInt(3,custom?22001UL:22000UL), UInt(5,1));
    return Blob(1,Join(Blob(1,key),Blob(2,System.Text.Encoding.UTF8.GetBytes(name)),Blob(3,Join(UInt(1,1),Blob(2,def)))));
}
static void Verify(byte[] source,HashSet<Key> chosen)
{
    var output=CollaborationSlice.Project(source,chosen);
    var head=new[]{ output.Length-4,1,806,2,output.Length-24 };
    for(int i=0;i<head.Length;i++)
        Assert(BinaryPrimitives.ReadInt32BigEndian(output.AsSpan(i*4))==head[i],"GIL header");
    Assert(BinaryPrimitives.ReadInt32BigEndian(output.AsSpan(output.Length-4))==1657,"GIL trailer");
    var root=Snapshot.ReadRoot(output);
    Assert(Raw(root).Select(f=>f.Field).SequenceEqual([1,2,6,10]),"Unexpected section in the share");
    Assert(Num(root,1)==CollaborationSlice.LevelId && Text(root,2)=="有限协作副本","Level identity");
    Assert(Raw(One(root,10)).All(f=>f.Field==1),"A level definition escaped");
    var original=Proto.Records(One(Snapshot.ReadRoot(source),10),1).ToDictionary(LevelEdits.Key);
    var rows=Proto.Records(One(root,10),1).ToDictionary(LevelEdits.Key);
    Assert(chosen.SetEquals(rows.Keys),"Projection differs from the exact allowlist");
    foreach(var (key,row) in rows)
        Assert(row.AsSpan().SequenceEqual(Blob(1,One(original[key],1))),"Graph body changed or wrapper data escaped");
    var catalog=CollaborationSlice.Catalog(output);
    Assert(catalog.Length==chosen.Count,"Projected catalog");
    var leaves=new HashSet<Key>();
    foreach(var category in Proto.Records(One(root,6),1))
    {
        Assert(Num(One(category,2),3)==1 && Num(One(category,3),3)==2,"Missing standard folders");
        foreach(var entry in Proto.Records(One(category,3),5))
        {
            ulong family=GraphFamilies.FromPage(Num(entry,1));
            Assert(GraphFamilies.Directory(family).Category==Num(category,1),"Incorrect category");
            Assert(leaves.Add((family,Num(entry,2))),"Duplicate directory leaf");
        }
    }
    Assert(leaves.SetEquals(chosen),"Directory leaked an unselected entry");
    var packets=Snapshot.Load(Path.Combine(Path.GetTempPath(),CollaborationSlice.LevelId+".gil"),output);
    var docs=Proto.Records(packets.Single(p=>p.Command==1017).Body,1)
        .SelectMany(g=>Proto.Records(g,3)).SelectMany(d=>Proto.Records(d,20))
        .Select(p=>LevelEdits.Key(One(p,1))).ToArray();
    Assert(docs.Length==chosen.Count && chosen.SetEquals(docs),"WPF snapshot graph mismatch");
    Assert(output.AsSpan().SequenceEqual(CollaborationSlice.Project(output,chosen)),"Projection not stable");
}
var protectedBytes="PRIVATE-DATA-DO-NOT-SHARE"u8.ToArray();
var selected=new HashSet<Key>();
using var graphTable=new MemoryStream();
for(ulong family=20000;family<=20010;family++)
{
    ulong id=(GraphFamilies.IsServer(family)?0x40000001UL:0x40800001UL)+family;
    selected.Add((family,id));
    Proto.Blob(graphTable,1,Join(Graph(family,id,"选中"),Blob(777,protectedBytes)));
}
Proto.Blob(graphTable,1,Graph(20000,77,"PRIVATE-DATA-DO-NOT-SHARE"));
Proto.Blob(graphTable,1,Graph(20000,78,"引用自定义定义",true));
foreach(var tag in new[]{2,3,4,5,6,999})Proto.Blob(graphTable,tag,protectedBytes);
var confidential=Join(UInt(1,123),Blob(2,protectedBytes),Blob(6,protectedBytes),UInt(39,987),
    Blob(50,protectedBytes),Blob(51,protectedBytes),Blob(70,protectedBytes),Blob(10,graphTable.ToArray()));
var input=Envelope(confidential);
Verify(input,selected);
var share=CollaborationSlice.Project(input,selected);
Assert(share.AsSpan().IndexOf(protectedBytes)<0,"Unexpected confidential marker");
Reject(()=>CollaborationSlice.Project(input,new HashSet<Key>()));
Reject(()=>CollaborationSlice.Project(input,new HashSet<Key>{ (20000,78) }));
Reject(()=>CollaborationSlice.Project(input,new HashSet<Key>{ (20000,99) }));
Reject(()=>CollaborationSlice.Project(input,new HashSet<Key>{ (20001,77) }));
Reject(()=>CollaborationSlice.Project(input[..^1],selected));
var duplicate=Envelope(Blob(10,Join(Blob(1,Graph(20000,7,"A")),Blob(1,Graph(20000,7,"B")))));
Reject(()=>CollaborationSlice.Project(duplicate,new HashSet<Key>{ (20000,7) }));
Console.WriteLine("PASS: 11 ordinary graph families, marker exclusion, missing definitions and duplicate IDs");

static string[] Keys(JsonElement e) =>e.GetProperty("dependencies").EnumerateArray().Select(x=>x.GetString()!).ToArray();
static void VerifySelected(byte[] source,HashSet<string> requested,HashSet<string> expected)
{
    var closure=CollaborationSlice.Expand(source,requested);
    Assert(expected.SetEquals(closure),"Unexpected dependency expansion");
    var output=CollaborationSlice.Project(source,requested);
    var fixedScope=CollaborationSlice.ProjectConfirmed(source,closure,out var owners);
    Assert(fixedScope.AsSpan().SequenceEqual(output),"Scope and preview differ");
    if(!requested.SetEquals(expected))
        Reject(()=>CollaborationSlice.ProjectConfirmed(source,requested,out _));
    Assert(CollaborationSlice.Project(output,closure).AsSpan().SequenceEqual(output),"Reprojection differs");
    var catalog=JsonSerializer.SerializeToElement(CollaborationSlice.Catalog(output)).EnumerateArray().ToArray();
    Assert(expected.SetEquals(catalog.Select(e=>e.GetProperty("key").GetString()!)),"Extra or missing resources");
    Assert(catalog.All(e=>Keys(e).All(expected.Contains)),"Unresolved dependency in output");
    var mapped=CollaborationSlice.MapParts(output);
    Assert(expected.SetEquals(mapped.Values) && owners.Count==mapped.Count &&
        owners.All(kv=>mapped.GetValueOrDefault(kv.Key)==kv.Value),"Incorrect part ownership");
    var root=Snapshot.ReadRoot(output);
    Assert(Raw(root).All(f=>f.Field is 1 or 2 or 6 or 10 or 50),"Unexpected root field");
    var table=One(root,10);
    var owned=new HashSet<string>();
    foreach(var field in new[]{1,2,4,6,52,53})
    foreach(var row in Proto.Records(field>50?Proto.Records(table,5).SingleOrDefault()??[]:table,field%10))
        Assert(owned.Add(CollaborationSlice.PartKey(field,row)!),"Duplicate native part key");
    foreach(var script in Proto.Records(root,50).SelectMany(s=>Proto.Records(s,1)))
    {
        Assert(!Proto.Records(script,3).Any(),"Local script path leaked");
        var id=Num(script,1);
        Assert(owned.Add("s/"+id),"Duplicate script");
        var original=Proto.Records(One(Snapshot.ReadRoot(source),50),1).Single(s=>Num(s,1)==id);
        Assert(script.AsSpan().SequenceEqual(Join(Raw(original).Where(f=>f.Field is 1 or 2 or 5 or 7 or 8)
            .OrderBy(f=>f.Field).Select(f=>f.Bytes).ToArray())),"Script projection incomplete");
    }
    Assert(owned.SetEquals(mapped.Keys),"Unmapped payload");
    var packets=Snapshot.Load(Path.Combine(Path.GetTempPath(),CollaborationSlice.LevelId+".gil"),output);
    Assert(packets.Any(p=>p.Command==1017),"WPF snapshot missing");
}

static byte[] KeyBytes(ulong type,ulong id) =>
    Join(UInt(1,type==22001?10001UL:10000UL),UInt(2,20000),UInt(3,type),UInt(5,id));
static byte[] Compound(ulong id,ulong impl) => Blob(2,Blob(1,Join(
    Blob(4,Join(Blob(1,KeyBytes(22001,id)),Blob(2,KeyBytes(22001,id)),Blob(4,KeyBytes(21002,impl)))),
    Blob(107,UInt(1,1000)),Blob(200,"复合"u8.ToArray()))));
static byte[] Call(ulong id,int tag,ulong target) => Blob(tag,Blob(1,Join(
    Blob(1,KeyBytes(tag==1?21001UL:21002UL,id)),Blob(3,Join(UInt(1,1),Blob(2,KeyBytes(22001,target)))))));
static byte[] Template(ulong id,ulong inner=0)
{
    var peer=inner==0?Array.Empty<byte>():Blob(3,Join(Blob(1,Join(UInt(1,26),Blob(2,UInt(2,inner)))),UInt(502,26)));
    var version=Join(UInt(1,id),peer,Blob(501,"结构体"u8.ToArray()));
    return Blob(6,Join(Blob(1,version),Blob(2,version),UInt(3,1)));
}
var structure=Blob(2,Blob(1,Join(Blob(4,Blob(1,KeyBytes(22001,123))),
    Blob(107,Join(UInt(1,1003),Blob(104,UInt(1,41)))))));
var chained=Join(Call(1,1,101),Compound(101,201),Call(201,4,102),Compound(102,202),Call(202,4,123),
    Template(41,42),Template(42),structure,Template(47),Blob(1,Graph(20000,77,"PRIVATE-DATA-DO-NOT-SHARE")));
var script=Join(UInt(1,812),Blob(2,"公开脚本"u8.ToArray()),Blob(3,protectedBytes),
    Blob(5,"-- sample"u8.ToArray()),Blob(777,protectedBytes));
var isolation=Envelope(Join(Blob(10,chained),Blob(50,Join(Blob(1,script),Blob(1,Join(UInt(1,813),Blob(2,protectedBytes)))))));
var expectedSet=new HashSet<string>{"g/20000/1","compound/20000/101","compound/20000/102","struct/41","struct/42"};
VerifySelected(isolation,["g/20000/1"],expectedSet);
VerifySelected(isolation,["s/812"],["s/812"]);
VerifySelected(isolation,["struct/41"],["struct/41","struct/42"]);
Assert(CollaborationSlice.Project(isolation,new HashSet<string>{"g/20000/1","s/812"})
    .AsSpan().IndexOf(protectedBytes)<0,"Private graph, path or unrelated record leaked");
Console.WriteLine("PASS: nested compound and structure closure, exact ownership, fixed scope, script redaction");

int sources=0,resources=0,projections=0;
foreach(string path in args)
{
    var source=File.ReadAllBytes(path);
    var entries=JsonSerializer.SerializeToElement(CollaborationSlice.Catalog(source)).EnumerateArray()
        .ToDictionary(e=>e.GetProperty("key").GetString()!);
    if(entries.Count==0)continue;
    var keys=entries.Keys.ToHashSet();
    Assert(entries.Values.All(e=>e.GetProperty("warning").ValueKind==JsonValueKind.Null),"Incomplete source");
    Assert(entries.Values.All(e=>Keys(e).All(keys.Contains)),"Missing catalog dependency");
    VerifySelected(source,keys,keys);
    projections++;
    // At least one member of every kind, including graphs that reference definitions.
    var samples=entries.GroupBy(p=>(p.Value.GetProperty("group").GetString(),Keys(p.Value).Length!=0)).Select(g=>g.First().Key);
    foreach(string key in samples)
    {
        var expected=new HashSet<string>{key};
        var pending=new Queue<string>(expected);
        while(pending.TryDequeue(out var entry))
            foreach(var dep in Keys(entries[entry]))if(expected.Add(dep))pending.Enqueue(dep);
        VerifySelected(source,[key],expected);
        projections++;
    }
    Assert(source.AsSpan().SequenceEqual(File.ReadAllBytes(path)),"The original changed");
    sources++;resources+=entries.Count;
    Console.WriteLine($"PASS {Path.GetFileName(path)}: {entries.Count} resources, {entries.Values.Sum(e=>Keys(e).Length)} direct links");
}
Console.WriteLine($"PASS: {sources} saves, {resources} resources, {projections} native snapshots");
