internal sealed partial class LevelEdits
{
    internal static bool IsSceneDocument(byte[] doc)=>new[]{11,12,21}.Any(f=>Proto.Records(doc,f).Any());

    // Typed identities are independent. A decoration ID can also occur as a graph or entity ID.
    internal static byte[] ImportScene(byte[] root,byte[][] package,List<(ulong Family,ulong Id)> graphs,
        Dictionary<int,HashSet<ulong>> changed,Dictionary<ulong,ulong> tagIds,Dictionary<ImportedAssetKey,ulong> resourceIds,
        HashSet<ulong> changedDirectories,Dictionary<ImportedAssetKey,ulong>? mapping=null)
    {
        var byField=new Dictionary<int,Dictionary<ulong,byte[]>>();
        var dependencies=new Dictionary<(int,ulong),HashSet<(ulong,ulong,ulong)>>();
        foreach(var doc in package)
        {
            var key=Wire.One(doc,1);
            int field=(Wire.Num(key,2),Wire.Num(key,3),AssetLibrary.PayloadKind(doc)) switch {
                (1,1,11)=>11,(1,2,12)=>12,(1,14,21)=>21,(5,0,13) or (1,3,13)=>13,
                _=>throw new InvalidDataException("Unsupported scene asset category")
            };
            var record=Wire.One(Wire.One(doc,field),1);
            if(field==21 && Proto.Records(record,11).Any()==Proto.Records(record,12).Any())
                throw new InvalidDataException("Ambiguous decoration section");
            ulong id=Proto.Number(key,4);
            if((field==13?Key(record).Id:Proto.Number(record,1))!=id)
                throw new InvalidDataException("GIA record ID differs from its resource key");
            if(!byField.TryGetValue(field,out var rows)) byField[field]=rows=[];
            rows.Add(id,record);
            dependencies[(field,id)]=Proto.Records(doc,2).Select(k=>(Wire.Num(k,2),Wire.Num(k,3),Proto.Number(k,4))).ToHashSet();
        }
        Dictionary<ulong,byte[]> Records(int field)=>byField.GetValueOrDefault(field)??[];
        IEnumerable<byte[]> Stored(int section,int field)=>Proto.Records(root,section).SelectMany(s=>Proto.Records(s,field));
        Dictionary<ulong,ulong> Allocate(int field,IEnumerable<byte[]> existing)
        {
            var occupied=existing.Select(r=>Proto.Number(r,1)).ToArray();
            var map=new Dictionary<ulong,ulong>();
            foreach(var bucket in Records(field).Keys.GroupBy(id=>id&~0x3fffffUL))
            {
                ulong start=bucket.Key,end=start+0x400000;
                ulong last=occupied.Where(i=>i>=start && i<end).DefaultIfEmpty(start).Max();
                foreach(ulong old in bucket)
                {
                    if(++last>=end) throw new InvalidDataException("Resource ID range exhausted");
                    map.Add(old,last);
                }
            }
            changed[field]=map.Values.ToHashSet();
            return map;
        }
        var prefabs=Allocate(11,Stored(4,1));
        var instances=Allocate(12,Stored(5,1).Concat(Stored(20,1)));
        var decorations=Allocate(21,Stored(27,1).Concat(Stored(27,2)));
        if(mapping!=null)
        {
            foreach(var (old,fresh) in prefabs) mapping[new(1,1,old)]=fresh;
            foreach(var (old,fresh) in instances) mapping[new(1,2,old)]=fresh;
            foreach(var (old,fresh) in decorations) mapping[new(1,14,old)]=fresh;
        }
        var embedded=new EmbeddedResourceIds(root);
        var pairs=new Dictionary<ulong,ulong>();
        var pairNames=new Dictionary<ulong,string>();
        var prepared=new Dictionary<ulong,byte[]>();
        var playerNames=Stored(4,1).Where(r=>Wire.Num(r,1)>>22==259)
            .Select(TemplateName).ToHashSet(StringComparer.Ordinal);
        foreach(ulong avatar in prefabs.Keys.Where(id=>id>>22==260))
        {
            var parent=dependencies[(11,avatar)].Single(k=>k.Item1==1 && k.Item2==1 && k.Item3>>22==259).Item3;
            if(!dependencies[(11,parent)].Contains((1,1,avatar))) throw new InvalidDataException("Unpaired player template");
            pairs.Add(parent,avatar);
            var original=TemplateName(Records(11)[parent]);
            string name=original;
            for(int suffix=1;!playerNames.Add(name);suffix++)
                name=original+"_"+suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
            pairNames.Add(parent,name);
            pairNames.Add(avatar,name+"(角色编辑)");
        }
        static ulong Lookup(Dictionary<ulong,ulong> map,ulong id)=>map.TryGetValue(id,out var updated)?updated:
            throw new InvalidDataException("Unresolved scene resource "+id);
        var graphIds=new Dictionary<(ulong,ulong),ulong>();
        var importFolders=new Dictionary<ulong,ulong>();
        ulong ImportFolder(ulong category)
        {
            if(importFolders.TryGetValue(category,out var cached)) return cached;
            root=EnsureImportCategory(root,category);
            changedDirectories.Add(category);
            var cat=Proto.Records(Wire.One(root,6),1).Single(c=>Wire.Num(c,1)==category);
            var top=Wire.One(cat,2);
            var name="导入资产"u8.ToArray();
            var match=Proto.Records(top,4).FirstOrDefault(c=>Wire.One(c,1).AsSpan().SequenceEqual(name));
            ulong MaxId(byte[] f)=>Math.Max(Wire.Num(f,3),Proto.Records(f,4).Select(MaxId).DefaultIfEmpty().Max());
            ulong id;
            if(match!=null) id=Proto.Number(match,3);
            else
            {
                id=checked(Math.Max(MaxId(top),MaxId(Wire.One(cat,3)))+1);
                root=Folder(root,category,1,f=>Wire.Join(f,Wire.Blob(4,Wire.Join(Wire.Blob(1,name),Wire.UInt(3,id)))));
            }
            return importFolders[category]=id;
        }
        foreach(var (old,g) in Records(13))
        {
            var fresh=Wire.Edit(g,1,graph=>{
                var header=Wire.Edit(graph,1,k=>Wire.Raw(k).Where(f=>f.Field!=5).SelectMany(f=>f.Bytes).ToArray());
                return Wire.Edit(header,3,node=>Wire.Edit(node,4,pin=>Wire.Num(pin,4)!=2?pin:
                    Wire.Edit(pin,3,v=>Wire.Edit(v,101,reference=>{
                        ulong target=Wire.Num(reference,1);
                        // 244716 delegates edit-object constants to 244735, which
                        // writes only on a successful lookup. Level-owned entities
                        // can legitimately be absent from the imported package.
                        return instances.TryGetValue(target,out var freshId)?SetNumber(reference,1,freshId):reference;
                    }))));
            });
            var family=Key(g).Family;
            var folder=ImportFolder(DirectoryFor(family).Category);
            root=CreateGraph(root,[Wire.Blob(17,fresh),Wire.UInt(12,folder)],out var id);
            graphIds.Add((family,old),id); graphs.Add((family,id));
            resourceIds.Add(family is 20000 or 20003 or 20005?new(5,0,old):new(1,3,old),id);
        }
        var consumed=new HashSet<(ulong,ulong,ulong)>();
        byte[] Links(byte[] component)=>Wire.Num(component,1) switch {
            17=>Wire.Edit(component,27,tags=>RemapTags(tags,1,id=>{
                if(!tagIds.TryGetValue(id,out var fresh)) return id;
                consumed.Add((1,23,id));
                return fresh;
            })),
            3=>Wire.Edit(component,13,links=>Wire.Edit(links,1,slot=>Wire.Edit(slot,1,reference=>{
                var key=(Wire.Num(reference,501),Proto.Number(reference,2));
                if(!graphIds.TryGetValue(key,out var mapped)) throw new InvalidDataException("Unresolved mounted graph");
                consumed.Add(key.Item1 is 20000 or 20003 or 20005?(5UL,0UL,key.Item2):(1UL,3UL,key.Item2));
                return SetNumber(reference,2,mapped);
            }))),
            _=>component
        };
        byte[] DecorList(byte[] packed)
        {
            using var result=new MemoryStream();
            for(int offset=0;offset<packed.Length;)
            {
                ulong source=Proto.ReadUInt(packed,ref offset);
                consumed.Add((1,14,source));
                result.Write(Wire.UInt(1,Lookup(decorations,source))[1..]);
            }
            return result.ToArray();
        }
        void Append(int section,int slot,int field,Func<ulong,byte[],byte[]> change,int marker=0)
        {
            if(Records(field).Count==0) return;
            using var data=new MemoryStream();
            data.Write(Proto.Records(root,section).SingleOrDefault()??[]);
            foreach(var (id,r) in Records(field))
            {
                if(marker!=0 && !Proto.Records(r,marker).Any()) continue;
                consumed.Clear();
                Proto.Blob(data,slot,change(id,r));
                if(!dependencies[(field,id)].IsSubsetOf(consumed))
                    throw new InvalidDataException($"Unresolved references on f{field} resource {id}: {string.Join(", ",dependencies[(field,id)].Except(consumed))}");
            }
            root=ReplaceSection(root,section,data.ToArray());
        }
        byte[] DecorationComponent(byte[] c)=>Wire.Num(c,1)!=40?c:
            Wire.Edit(c,50,list=>Wire.Edit(list,501,DecorList));
        Append(4,1,11,(id,r)=>{
            var updated=Wire.Edit(SetNumber(r,1,prefabs[id]),6,DecorationComponent);
            if(id>>22 is 259 or 260)
            {
                if(!pairNames.TryGetValue(id,out var name)) throw new InvalidDataException("Missing player/character template pair");
                ulong peer=id>>22==259?pairs[id]:dependencies[(11,id)].Single(k=>k.Item1==1 && k.Item2==1 && k.Item3>>22==259).Item3;
                consumed.Add((1,1,peer));
                updated=PreparePlayerTemplate(updated,name,id>>22==259,resourceIds);
            }
            updated=Wire.Edit(updated,7,Links);
            var used=new HashSet<ImportedAssetKey>();
            updated=Wire.Edit(updated,6,c=>Wire.Num(c,1)==80?RemapAt(c,[79,1,2],1,3,resourceIds,used):c);
            updated=Wire.Edit(updated,8,c=>Wire.Num(c,1) switch {
                33=>RemapAt(c,[44,1,2],1,3,resourceIds,used),
                34=>RemapAt(c,[45,1,2],1,3,resourceIds,used),
                36=>RemapAt(RemapAt(c,[47,3,2],1,3,resourceIds,used),[47,7,1,1,2],1,3,resourceIds,used),
                _=>c
            });
            foreach(var k in used) consumed.Add((k.Kind,k.Subtype,k.Id));
            updated=embedded.Remap(updated,8);
            if(pairNames.ContainsKey(id)) prepared.Add(id,updated);
            return updated;
        });
        Append(5,1,12,(id,r)=>{
            var updated=Wire.Edit(SetNumber(r,1,instances[id]),2,key=>{
                if(Wire.Num(key,2)==1) return key;
                ulong prefab=Proto.Number(key,1);
                consumed.Add((1,1,prefab));
                return SetNumber(key,1,Lookup(prefabs,prefab));
            });
            updated=Wire.Edit(updated,5,DecorationComponent);
            return embedded.Remap(Wire.Edit(updated,6,Links),7);
        });
        byte[] Decoration(ulong id,byte[] record)=>Wire.Edit(SetNumber(record,1,decorations[id]),4,c=>Wire.Num(c,1)!=40?c:
            Wire.Edit(c,50,link=>SetNumber(link,502,Lookup(Proto.Records(record,11).Any()?prefabs:instances,Proto.Number(link,502)))));
        Append(27,1,21,Decoration,11);
        Append(27,2,21,Decoration,12);
        byte[] AddLeaves(byte[] folder,IEnumerable<ulong> ids,ulong page)
        {
            using var result=new MemoryStream(); result.Write(folder);
            foreach(var id in ids) Proto.Blob(result,5,Wire.Join(Wire.UInt(1,page),Wire.UInt(2,id)));
            return result.ToArray();
        }
        if(pairs.Count!=0)
        {
            var sceneRows=Proto.Records(root,5).SingleOrDefault()??[];
            var occupied=Stored(5,1).Concat(Stored(20,1)).Select(r=>Wire.Num(r,1)).ToArray();
            ulong Last(ulong prefix)=>occupied.Where(id=>(id&~0x3fffffUL)==prefix).DefaultIfEmpty(prefix).Max();
            ulong player=Last(0x40c00000),avatar=Last(0x41000000);
            using var previews=new MemoryStream();
            using var leaves=new MemoryStream();
            foreach(var (owner,character) in pairs)
            {
                if(++player>=0x41000000 || ++avatar>=0x41400000) throw new InvalidDataException("Player preview ID range exhausted");
                Proto.Blob(previews,1,CreateTemplatePreview(prepared[owner],player,embedded));
                Proto.Blob(previews,1,CreateTemplatePreview(prepared[character],avatar,embedded));
                changed[12].UnionWith([player,avatar]);
                Proto.Blob(leaves,5,Wire.Join(Wire.UInt(1,1700),Wire.UInt(2,player)));
            }
            root=ReplaceSection(root,5,Wire.Join(sceneRows,previews.ToArray()));
            root=AppendUncategorized(root,9,leaves.ToArray());
            changedDirectories.Add(9);
        }
        using var sceneLeaves=new MemoryStream();
        foreach(var group in Records(11).Where(p=>!pairNames.ContainsKey(p.Key)).GroupBy(pair=>Wire.Num(pair.Value,9)))
        {
            var (category,page)=group.Key switch {
                0=>(6UL,100UL),1=>(17UL,2500UL),2=>(21UL,3300UL),4=>(18UL,2700UL),
                _=>throw new InvalidDataException("Unsupported prefab directory")
            };
            var ids=group.Select(p=>prefabs[p.Key]).ToArray();
            var folder=ImportFolder(category);
            root=Folder(root,category,folder,f=>AddLeaves(f,ids,page));
            if(category!=17) sceneLeaves.Write(AddLeaves([],ids,page));
        }
        sceneLeaves.Write(AddLeaves([],instances.Values,200));
        if(sceneLeaves.Length!=0) root=EnsureImportCategory(root,3);
        var dirs=Wire.Edit(Wire.One(root,6),1,cat=>Wire.Num(cat,1) switch {
            3=>Wire.Edit(cat,3,f=>Wire.Join(f,sceneLeaves.ToArray())),
            _=>cat
        });
        return ReplaceSection(root,6,dirs);
    }
}
