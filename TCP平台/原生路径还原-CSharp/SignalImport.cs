internal sealed partial class LevelEdits
{
    internal static bool IsSignalDefinition(byte[] doc)
    {
        if(AssetLibrary.PayloadKind(doc)!=14) return false;
        var node=Wire.One(ImportRow(doc,14),1);
        var meta=Proto.Records(node,107).SingleOrDefault();
        return meta!=null && Wire.Num(meta,1) is (1001 or 1002 or 1006);
    }

    private static int SignalPayload(byte[] metadata)=>Wire.Num(metadata,1) switch {
        1001=>101,1002=>102,1006=>108,_=>throw new InvalidDataException("Unknown signal operation")
    };

    internal static byte[] ImportSignals(byte[] root,byte[][] docs,
        List<(ulong Kind,ulong Subtype,ulong Id)> published,Dictionary<InstructionKey,ulong> graphKeys)
    {
        if(docs.Length==0) return root;
        var section=Wire.One(root,10);
        var signal=Proto.Records(section,5).SingleOrDefault()??[];
        var existingRows=Proto.Records(signal,3).ToLookup(s=>Wire.Text(s,3),StringComparer.Ordinal);
        var existingDefs=Proto.Records(section,2).ToDictionary(
            r=>InstructionKey.From(Wire.One(DefinitionHeader(r),1)),r=>Wire.One(r,1));
        string SignalName(byte[] node)
        {
            var meta=Wire.One(node,107);
            return Wire.Text(Wire.One(meta,SignalPayload(meta)),1);
        }
        var freshDocs=docs.Where(d=>!existingRows.Contains(SignalName(Wire.One(ImportRow(d,14),1)))).ToArray();
        var ids=Allocate(freshDocs,23,0,0x60000000,existingDefs.Values
            .Select(n=>Proto.Number(Wire.One(Wire.One(n,4),1),5)));
        var nodes=new Dictionary<InstructionKey,byte[]>();
        foreach(var doc in docs)
        {
            var row=ImportRow(doc,14);
            var key=Wire.One(DefinitionHeader(row),1);
            ulong old=Proto.Number(Wire.One(doc,1),4);
            if(Wire.Num(key,1)!=10001 || Wire.Num(key,3)!=22001 || Proto.Number(key,5)!=old)
                throw new InvalidDataException("Mismatched signal node key");
            var token=InstructionKey.From(key);
            var node=Wire.One(row,1);
            var name=SignalName(node);
            var existing=existingRows[name].SingleOrDefault();
            ulong id;
            if(existing==null) id=ids[old];
            else
            {
                int slot=(Wire.Num(Wire.One(node,107),1),Wire.Num(key,2)) switch {
                    (1001,20000)=>1,(1002,20000)=>2,(1001,20002)=>7,(1006,20000)=>9,
                    _=>throw new InvalidDataException($"Unknown signal role in {name}")
                };
                var target=Proto.Records(existing,slot).SingleOrDefault()
                    ??throw new InvalidDataException($"Missing existing signal role {slot} in {name}");
                id=Proto.Number(target,5);
            }
            graphKeys.Add(token,id);
            nodes.Add(token,node);
        }
        var groups=new Dictionary<string,List<byte[]>>(StringComparer.Ordinal);
        using var nodeRows=new MemoryStream();
        foreach(var node in nodes.Values)
        {
            var meta=Wire.One(node,107);
            int field=SignalPayload(meta);
            var peers=Wire.One(meta,field);
            var name=Wire.Text(peers,1);
            var remapped=Wire.Edit(node,4,h=>Wire.Edit(Wire.Edit(h,1,k=>RemapGraphKey(k,graphKeys)),
                2,k=>RemapGraphKey(k,graphKeys)));
            remapped=Wire.Edit(remapped,107,m=>Wire.Edit(m,field,links=>{
                foreach(int slot in new[]{2,3,4}) links=Wire.Edit(links,slot,k=>{
                    if(!nodes.ContainsKey(InstructionKey.From(k))) throw new InvalidDataException($"Missing peer in signal {name}");
                    return RemapGraphKey(k,graphKeys);
                });
                return links;
            }));
            if(!groups.TryGetValue(name,out var group)) groups.Add(name,group=[]);
            group.Add(remapped);
            var finalKey=Wire.One(Wire.One(remapped,4),1);
            if(existingRows.Contains(name))
            {
                if(!existingDefs.TryGetValue(InstructionKey.From(finalKey),out var original) ||
                    !ComparableSignalNode(original,name).AsSpan().SequenceEqual(ComparableSignalNode(remapped,name)))
                    throw new InvalidDataException($"Existing signal definition differs: {name} ({Wire.Num(finalKey,5)})");
            }
            else
            {
                Proto.Blob(nodeRows,2,Wire.Blob(1,remapped));
                published.Add((23,0,Proto.Number(finalKey,5)));
            }
        }
        using var additions=new MemoryStream();
        foreach(var (name,group) in groups)
        {
            var registration=BuildSignalRegistration(group,name);
            var existing=existingRows[name].SingleOrDefault();
            if(existing!=null)
            {
                if(!WithoutField(existing,6).AsSpan().SequenceEqual(WithoutField(registration,6)))
                    throw new InvalidDataException($"Existing signal registration differs: {name}");
                continue;
            }
            foreach(int slot in new[]{1,2,7,9})
                foreach(var key in Proto.Records(registration,slot)) Proto.Blob(additions,2,key);
            Proto.Blob(additions,3,registration);
        }
        if(additions.Length==0) return root;
        section=ReplaceSection(section,5,Wire.Join(signal,additions.ToArray()));
        published.Add((300,1,0x40000001));
        return ReplaceSection(root,10,Wire.Join(section,nodeRows.ToArray()));
    }

    private static byte[] ComparableSignalNode(byte[] node,string name)
    {
        // The 7.1 package leaves the implicit signal-name meta pin empty. The 7.2
        // editor can persist the same name explicitly. Compare every other pin,
        // including port IDs, defaults and flags before reusing an existing key.
        node=Wire.Edit(node,4,header=>WithoutField(header,5));
        var text=Wire.Blob(105,Wire.Blob(1,System.Text.Encoding.UTF8.GetBytes(name)));
        var prefix=Wire.Join(Wire.UInt(1,5),Wire.UInt(2,1));
        var emptyType=Wire.Join(Wire.UInt(1,1),Wire.Blob(100,[]));
        var stringType=Wire.Join(Wire.UInt(1,2),Wire.Blob(101,Wire.UInt(2,9)));
        return Wire.Edit(node,106,pin=>{
            if(!Proto.Records(pin,1).Any(v=>v.AsSpan().SequenceEqual("信号名"u8))) return pin;
            return Wire.Edit(pin,4,type=>{
                var literal=Proto.Records(type,2).SingleOrDefault();
                if(literal==null || Wire.Num(type,6)!=1) return type;
                if(literal.AsSpan().SequenceEqual(Wire.Join(prefix,Wire.Blob(4,emptyType),text)) ||
                   literal.AsSpan().SequenceEqual(Wire.Join(prefix,Wire.Blob(4,stringType),text)))
                    return WithoutField(WithoutField(type,2),6);
                return type;
            });
        });
    }

    private static byte[] BuildSignalRegistration(List<byte[]> nodes,string name)
    {
        byte[] Role(ulong operation,ulong family)=>nodes.Single(n=>Wire.Num(Wire.One(n,107),1)==operation &&
            Wire.Num(Wire.One(Wire.One(n,4),1),2)==family);
        var sender=Role(1001,20000);
        var listener=Role(1002,20000);
        var client=Role(1001,20002);
        var script=nodes.Count==4?Role(1006,20000):null;
        if(nodes.Count is not (3 or 4)) throw new InvalidDataException($"Incomplete signal family: {name}");
        static byte[] KeyOf(byte[] n)=>Wire.One(Wire.One(n,4),1);
        var tokens=nodes.Select(n=>InstructionKey.From(KeyOf(n))).ToHashSet();
        foreach(var node in nodes)
        {
            var meta=Wire.One(node,107);
            var peers=Wire.One(meta,SignalPayload(meta));
            var actual=new[]{2,3,4}.SelectMany(f=>Proto.Records(peers,f)).Select(InstructionKey.From).ToHashSet();
            if(!actual.SetEquals(tokens.Where(k=>k!=InstructionKey.From(KeyOf(node)))))
                throw new InvalidDataException($"Inconsistent peer list in signal {name}");
        }
        var registration=Wire.Join(Wire.Blob(1,KeyOf(sender)),Wire.Blob(2,KeyOf(listener)),
            Wire.Blob(3,Wire.One(Wire.One(Wire.One(sender,107),101),1)));
        var sent=Proto.Records(sender,102).ToArray();
        var received=Proto.Records(listener,103).Skip(3).ToArray();
        var forwarded=Proto.Records(client,102).ToArray();
        var scripted=script==null?null:Proto.Records(script,102).Skip(1).ToArray();
        if(sent.Length!=received.Length || sent.Length!=forwarded.Length || scripted!=null && sent.Length!=scripted.Length)
            throw new InvalidDataException($"Mismatched parameter count in signal {name}");
        using var result=new MemoryStream();
        result.Write(registration);
        for(int i=0;i<sent.Length;i++)
        {
            var pin=sent[i];
            var type=Wire.One(pin,4);
            ulong valueType=Proto.Number(type,4);
            if(!SignalTypes.ContainsKey(valueType) || Wire.Num(pin,2)!=1)
                throw new InvalidDataException($"Unsupported signal parameter type in {name}");
            var param=Wire.Join(Wire.Blob(1,Wire.One(pin,1)),Wire.UInt(2,valueType),Wire.UInt(3,1),Wire.UInt(4,Proto.Number(pin,8)));
            var others=scripted==null?new[]{received[i],forwarded[i]}:new[]{received[i],forwarded[i],scripted[i]};
            for(int role=0;role<others.Length;role++)
            {
                var other=others[role];
                // The client sender uses BeyondClientFrogprintParam. Older packages can
                // retain the server's code in this slot, so keep that projection readable.
                var otherType=Wire.Num(Wire.One(other,4),4);
                bool mappedClient=role==1 && otherType==SignalTypes[valueType].Client;
                if(!Wire.One(pin,1).AsSpan().SequenceEqual(Wire.One(other,1)) || otherType!=valueType && !mappedClient)
                    throw new InvalidDataException($"Mismatched parameter in signal {name}");
                param=Wire.Join(param,Wire.UInt(5+role,Proto.Number(other,8)));
            }
            Proto.Blob(result,4,param);
        }
        ulong revision=Wire.Num(Wire.One(sender,4),5);
        if(revision!=0) Proto.UInt(result,6,revision);
        Proto.Blob(result,7,KeyOf(client));
        if(script!=null) Proto.Blob(result,9,KeyOf(script));
        return result.ToArray();
    }
}
