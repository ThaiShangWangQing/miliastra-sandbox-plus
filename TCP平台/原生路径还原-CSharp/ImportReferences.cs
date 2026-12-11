internal readonly record struct ImportedAssetKey(ulong Kind,ulong Subtype,ulong Id)
{
    internal static ImportedAssetKey From(byte[] key)=>
        new(Wire.Num(key,2),Wire.Num(key,3),Proto.Number(key,4));
}

internal readonly record struct InstructionKey(ulong Domain,ulong Family,ulong Type,ulong Variant,ulong Id)
{
    internal static InstructionKey From(byte[] key)=>
        new(Wire.Num(key,1),Wire.Num(key,2),Wire.Num(key,3),Wire.Num(key,4),Wire.Num(key,5));
}

internal sealed partial class LevelEdits
{
    internal static byte[] EnsureImportCategory(byte[] root,ulong category) =>
        Proto.Records(root,6).SelectMany(s=>Proto.Records(s,1)).Any(c=>Wire.Num(c,1)==category)?
        root:AppendUncategorized(root,category,[]);

    internal static byte[] ResolveGraphResources(byte[] root,byte[][] docs,Dictionary<ImportedAssetKey,ulong> map)
    {
        var targets=new Dictionary<(ulong Family,ulong Id),HashSet<ImportedAssetKey>>();
        foreach(var doc in docs.Where(d=>AssetLibrary.PayloadKind(d)==13))
        {
            var key=ImportedAssetKey.From(Wire.One(doc,1));
            var dependencies=Proto.Records(doc,2).Select(ImportedAssetKey.From)
                .Where(k=>k.Kind==5 || k is {Kind:1,Subtype:3 or 15}).ToHashSet();
            // Client-graph references can also occur without a catalog edge.
            targets.Add((Key(ImportRow(doc,13)).Family,map[key]),dependencies);
        }
        if(targets.Count==0) return root;
        return Wire.Edit(root,10,s=>Wire.Edit(s,1,record=>{
            if(!targets.TryGetValue(Key(record),out var dependencies)) return record;
            var used=new HashSet<ImportedAssetKey>();
            var result=Wire.Edit(record,1,g=>{
                g=Wire.Edit(g,3,n=>{
                    n=RemapAt(n,[10,100,1],1,15,map,used);
                    return Wire.Edit(n,4,pin=>Wire.Num(pin,4) switch {
                        18=>RemapAt(pin,[3,101,1],1,3,map,used),
                        26=>RemapAt(RemapAt(pin,[3,110,2,4,100,100,1],1,15,map,used),
                            [3,110,5,100,1,101,1],1,15,map,used),
                        _=>pin
                    });
                });
                return Wire.Edit(g,7,v=>{
                    v=RemapAt(v,[1,100,1],1,15,map,used);
                    foreach(int slot in new[]{100,101,102,103,106})
                        v=RemapAt(v,[3,slot,4,102,1,104,2],1,15,map,used);
                    return v;
                });
            });
            if(!dependencies.IsSubsetOf(used)) throw new InvalidDataException($"Unresolved resource in graph {Key(record)}");
            return result;
        }));
    }

    // Traverse only a known protobuf field path. Numeric values in adjacent
    // fields (for example skill timeline event IDs) are separate namespaces.
    private static byte[] RemapAt(byte[] record,int[] path,ulong kind,ulong subtype,
        Dictionary<ImportedAssetKey,ulong> map,HashSet<ImportedAssetKey> used,bool clearMissing=false)
    {
        byte[] Visit(byte[] part,int offset)
        {
            int field=path[offset];
            if(offset+1<path.Length) return Wire.Edit(part,field,child=>Visit(child,offset+1));
            var key=new ImportedAssetKey(kind,subtype,Wire.Num(part,field));
            if(!map.TryGetValue(key,out var fresh))
                return clearMissing && key.Id!=0
                    ?Wire.Raw(part).Where(x=>x.Field!=field).SelectMany(x=>x.Bytes).ToArray():part;
            used.Add(key);
            return SetNumber(part,field,fresh);
        }
        return Visit(record,0);
    }
}
