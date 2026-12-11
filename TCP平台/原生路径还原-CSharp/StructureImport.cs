internal sealed partial class LevelEdits
{
    internal static bool IsStructureDefinition(byte[] doc)
    {
        var payload=Proto.Records(doc,14).SingleOrDefault();
        if(payload==null) return false;
        var definition=Wire.One(Wire.One(payload,1),1);
        var metadata=Proto.Records(definition,107).SingleOrDefault();
        return metadata!=null && Wire.Num(metadata,1) is (1003 or 1004 or 1005);
    }

    // 293474 imports one template with its editable and published representations.
    // 302981 imports its node definitions separately. Both use the same key map.
    internal static byte[] ImportStructures(byte[] root,byte[][] documents,
        List<(ulong Kind,ulong Subtype,ulong Id)> published,HashSet<ulong> changedDirectories,
        Dictionary<InstructionKey,ulong> graphKeys,Dictionary<ImportedAssetKey,ulong> resourceIds)
    {
        if(documents.Length==0) return root;
        var section=Wire.One(root,10);
        var templates=documents.Where(d=>AssetLibrary.PayloadKind(d)==22).ToArray();
        var definitions=documents.Where(d=>AssetLibrary.PayloadKind(d)==14).ToArray();
        var templateIds=Allocate(templates,1,15,0x40400000,
            Proto.Records(section,6).SelectMany(r=>Proto.Records(r,1).Concat(Proto.Records(r,2)))
                .Select(t=>Proto.Number(t,1)));
        var definitionIds=Allocate(definitions,23,0,0x60000000,
            Proto.Records(section,2).Select(r=>Proto.Number(Wire.One(Wire.One(Wire.One(r,1),4),1),5)));
        foreach(var (old,fresh) in templateIds) resourceIds.Add(new(1,15,old),fresh);
        var names=Proto.Records(section,6).SelectMany(t=>Proto.Records(t,1))
            .Select(t=>Wire.Text(t,501)).ToHashSet(StringComparer.Ordinal);
        using var output=new MemoryStream();
        output.Write(section);
        foreach(var doc in templates)
        {
            var old=Proto.Number(Wire.One(doc,1),4);
            var fresh=templateIds[old];
            var template=Wire.One(Wire.One(doc,22),1);
            byte[] UpdateVersion(byte[] version)
            {
                if(Proto.Number(version,1)!=old) throw new InvalidDataException("Mismatched struct version ID");
                return SetNumber(version,1,fresh);
            }
            var current=Wire.One(template,1);
            ulong category=Wire.Num(current,2) switch {0=>29UL,2=>33UL,
                _=>throw new InvalidDataException("Unsupported struct directory category")};
            template=Wire.Edit(Wire.Edit(template,1,UpdateVersion),2,UpdateVersion);
            string originalName=Wire.Text(current,501);
            string name=originalName;
            for(int suffix=1;!names.Add(name);suffix++)
                name=originalName+"_"+suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if(name!=originalName)
            {
                // 240237 increments the editable revision on rename. 285512 serializes
                // the separate published snapshot from +0xa0 into field 2.
                uint revision=unchecked((uint)Wire.Num(template,3)+1);
                byte[] encoded=System.Text.Encoding.UTF8.GetBytes(name);
                template=SetNumber(template,3,revision);
                template=Wire.Edit(template,1,v=>SetNumber(SetText(v,501,encoded),503,revision));
            }
            Proto.Blob(output,6,template);
            var leaf=Wire.Blob(5,Wire.Join(Wire.UInt(1,category==29?4100UL:4600UL),Wire.UInt(2,fresh)));
            root=AppendUncategorized(root,category,leaf);
            changedDirectories.Add(category);
            published.Add((1,15,fresh));
        }
        foreach(var doc in definitions)
        {
            var old=Proto.Number(Wire.One(doc,1),4);
            var record=Wire.One(Wire.One(doc,14),1);
            var node=Wire.One(record,1);
            var metadata=Wire.One(node,107);
            int targetField=Wire.Num(metadata,1) switch {1003=>104,1004=>105,1005=>106,
                _=>throw new InvalidDataException("Unsupported node definition")};
            ulong oldTemplate=Proto.Number(Wire.One(metadata,targetField),1);
            if(!templateIds.TryGetValue(oldTemplate,out var freshTemplate))
                throw new InvalidDataException($"Missing template {oldTemplate} for node {old}");
            var header=Wire.One(node,4);
            if(Proto.Number(Wire.One(header,1),5)!=old)
                throw new InvalidDataException("Mismatched struct node definition ID");
            graphKeys.Add(InstructionKey.From(Wire.One(header,1)),definitionIds[old]);
            node=Wire.Edit(node,4,h=>{
                h=Wire.Edit(h,1,k=>SetNumber(k,5,definitionIds[old]));
                return Wire.Edit(h,2,k=>Wire.Num(k,3)==22001 && definitionIds.TryGetValue(Wire.Num(k,5),out var id)
                    ?SetNumber(k,5,id):k);
            });
            node=Wire.Edit(node,107,m=>Wire.Edit(m,targetField,t=>SetNumber(t,1,freshTemplate)));
            foreach(int pin in new[]{100,101,102,103,106})
                node=Wire.Edit(node,pin,p=>Wire.Edit(p,4,type=>Wire.Edit(type,104,reference=>{
                    var id=Proto.Number(reference,2);
                    if(!templateIds.TryGetValue(id,out var mapped))
                        throw new InvalidDataException($"Unresolved struct pin type {id}");
                    return SetNumber(reference,2,mapped);
                })));
            Proto.Blob(output,2,Wire.Edit(record,1,_=>node));
            published.Add((23,0,definitionIds[old]));
        }
        return ReplaceSection(root,10,output.ToArray());
    }

    private static byte[] AppendUncategorized(byte[] root,ulong category,byte[] leaves)
    {
        var directories=Proto.Records(root,6).SingleOrDefault()??[];
        var current=Proto.Records(directories,1).SingleOrDefault(c=>Wire.Num(c,1)==category);
        if(current==null)
        {
            var top=Wire.Join(Wire.Blob(1,"root"u8.ToArray()),Wire.UInt(3,1));
            var uncategorized=Wire.Join(Wire.Blob(1,"未分类页签"u8.ToArray()),Wire.UInt(3,2),leaves);
            var record=Wire.Join(Wire.UInt(1,category),Wire.Blob(2,top),Wire.Blob(3,uncategorized));
            return ReplaceSection(root,6,Wire.Join(directories,Wire.Blob(1,record)));
        }
        return Folder(root,category,2,f=>Wire.Join(f,leaves));
    }

    private static Dictionary<ulong,ulong> Allocate(IEnumerable<byte[]> docs,ulong kind,ulong subtype,
        ulong first,IEnumerable<ulong> used)
    {
        ulong end=first+0x400000;
        ulong last=used.Where(id=>id>=first && id<end).DefaultIfEmpty(first).Max();
        var result=new Dictionary<ulong,ulong>();
        foreach(var doc in docs)
        {
            var key=Wire.One(doc,1);
            if((Wire.Num(key,1),Wire.Num(key,2),Wire.Num(key,3))!=(0UL,kind,subtype) || ++last>=end)
                throw new InvalidDataException("Invalid resource key or exhausted ID range");
            result.Add(Proto.Number(key,4),last);
        }
        return result;
    }
}
