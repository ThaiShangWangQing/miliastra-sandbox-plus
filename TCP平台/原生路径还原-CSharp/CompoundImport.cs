internal sealed partial class LevelEdits
{
    private static byte[] DefinitionHeader(byte[] row)=>Wire.One(Wire.One(row,1),4);
    private static byte[] GraphHeader(byte[] row)=>Wire.One(Wire.One(row,1),1);
    private static byte[] ImportRow(byte[] doc,int field)=>Wire.One(Wire.One(doc,field),1);

    internal static bool IsCompoundDocument(byte[] doc)
    {
        int kind=AssetLibrary.PayloadKind(doc);
        if(kind==13) return Wire.Num(GraphHeader(ImportRow(doc,13)),3)==21002;
        if(kind!=14) return false;
        var node=Wire.One(ImportRow(doc,14),1);
        var meta=Proto.Records(node,107).SingleOrDefault();
        var impl=Proto.Records(Wire.One(node,4),4).SingleOrDefault();
        return meta!=null && Wire.Num(meta,1)==1000 && impl!=null && Wire.Num(impl,3)==21002;
    }

    // Game methods 322365 and 302981 import the implementation graph and its callable
    // definition independently. Identical numeric IDs can occur in both namespaces.
    internal static byte[] ImportCompounds(byte[] root,byte[][] docs,
        List<(ulong Kind,ulong Subtype,ulong Id)> published,Dictionary<InstructionKey,ulong> graphKeys)
    {
        if(docs.Length==0) return root;
        var section=Wire.One(root,10);
        var usedGraphs=Proto.Records(section,1).Concat(Proto.Records(section,4))
            .Select(r=>Proto.Number(GraphHeader(r),5)).ToHashSet();
        var usedNodes=Proto.Records(section,2).Select(r=>Proto.Number(Wire.One(DefinitionHeader(r),1),5)).ToHashSet();
        var rows=new List<(int Kind,byte[] Key,byte[] Row,ulong Fresh)>();
        foreach(var doc in docs)
        {
            int kind=AssetLibrary.PayloadKind(doc);
            var row=ImportRow(doc,kind);
            var key=kind==13?GraphHeader(row):Wire.One(DefinitionHeader(row),1);
            var asset=Wire.One(doc,1);
            ulong family=Proto.Number(key,2);
            bool server=family is 20000 or 20003 or 20005;
            var expected=kind==14?(23UL,0UL):server?(5UL,0UL):(1UL,3UL);
            if(Wire.Num(asset,1)!=0 || (Wire.Num(asset,2),Wire.Num(asset,3))!=expected ||
                Proto.Number(asset,4)!=Proto.Number(key,5))
                throw new InvalidDataException("Mismatched compound asset identity");
            if(kind==13 && !server && family is not (20001 or 20002 or 20007 or 20008 or 20009))
                throw new InvalidDataException("Unknown compound graph family");
            var used=kind==13?usedGraphs:usedNodes;
            var fresh=used.Where(i=>i>=0x60000000 && i<0x60400000).DefaultIfEmpty(0x60000000UL).Max()+1;
            if(fresh>=0x60400000) throw new InvalidDataException("Compound ID range exhausted");
            used.Add(fresh);
            graphKeys.Add(InstructionKey.From(key),fresh);
            rows.Add((kind,key,row,fresh));
        }
        using var output=new MemoryStream();
        output.Write(section);
        foreach(var item in rows)
        {
            ulong family=Wire.Num(item.Key,2);
            if(item.Kind==13)
            {
                var row=RemapGraphCalls(item.Row,graphKeys);
                row=Wire.Edit(row,1,g=>Wire.Edit(g,1,k=>SetNumber(k,5,item.Fresh)));
                Proto.Blob(output,4,row);
                published.Add(family is 20000 or 20003 or 20005?(5UL,0UL,item.Fresh):(1UL,3UL,item.Fresh));
                continue;
            }
            var header=DefinitionHeader(item.Row);
            if(!graphKeys.ContainsKey(InstructionKey.From(Wire.One(header,4))))
                throw new InvalidDataException("Missing implementation for compound definition");
            var node=Wire.Edit(Wire.One(item.Row,1),4,h=>{
                foreach(int field in new[]{1,2,4}) h=Wire.Edit(h,field,k=>RemapGraphKey(k,graphKeys));
                return h;
            });
            Proto.Blob(output,2,Wire.Edit(item.Row,1,_=>node));
            published.Add((23,0,item.Fresh));
        }
        return ReplaceSection(root,10,output.ToArray());
    }

    private static byte[] RemapGraphKey(byte[] key,Dictionary<InstructionKey,ulong> keys)=>
        keys.TryGetValue(InstructionKey.From(key),out var id)?SetNumber(key,5,id):key;

    internal static byte[] RemapGraphCalls(byte[] row,Dictionary<InstructionKey,ulong> keys)=>
        keys.Count==0?row:Wire.Edit(row,1,g=>Wire.Edit(g,3,node=>
            Wire.Edit(Wire.Edit(node,2,k=>RemapGraphKey(k,keys)),3,k=>RemapGraphKey(k,keys))));
}
