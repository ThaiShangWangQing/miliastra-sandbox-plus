using System.Globalization;
using System.Text;

internal sealed partial class LevelEdits
{
    internal static bool IsSupportedConfigPrefab(byte[] document)
    {
        var payload=Proto.Records(document,15).SingleOrDefault();
        if(payload==null) return false;
        var row=Wire.One(payload,1);
        var type=Wire.Num(row,2);
        if(type!=26) return type is 1 or 4 or 6 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 17 or 18 or 22 or 28 or 32;
        // 117496 remaps entries in the environment's asset filter. An empty
        // filter requires no cross-resource lookup, even in a mixed package.
        return Proto.Records(row,4).SelectMany(c=>Proto.Records(c,75)).SelectMany(c=>Proto.Records(c,1))
            .All(environment=>Proto.Records(environment,2).All(filter=>filter.Length==0));
    }

    internal static void AllocateConfigPrefabs(byte[] root,byte[][] docs,Dictionary<ImportedAssetKey,ulong> map)
    {
        if(docs.Length==0) return;
        var existing=Proto.Records(root,15).SelectMany(s=>Proto.Records(s,1)).Select(r=>Proto.Number(r,1)).ToArray();
        foreach(var group in docs.GroupBy(d=>Proto.Number(Wire.One(d,1),4)&~0x3fffffUL))
            foreach(var (old,fresh) in Allocate(group,1,3,group.Key,existing))
                map.Add(new(1,3,old),fresh);
    }

    internal static byte[] ImportConfigPrefabs(byte[] root,byte[][] docs,
        List<(ulong Kind,ulong Subtype,ulong Id)> published,HashSet<ulong> changedDirectories,
        Dictionary<ImportedAssetKey,ulong> map)
    {
        if(docs.Length==0) return root;
        byte[] section=Proto.Records(root,15).SingleOrDefault()??[];
        var rows=Proto.Records(section,1).ToArray();
        var names=new HashSet<string>(StringComparer.Ordinal);
        foreach(var row in rows)
            foreach(var attr in Proto.Records(row,4).Where(c=>Wire.Num(c,1)==1))
                foreach(var text in Proto.Records(attr,11).SelectMany(n=>Proto.Records(n,1)))
                    names.Add(Encoding.UTF8.GetString(text));
        using var output=new MemoryStream();
        output.Write(section);
        foreach(var group in docs.GroupBy(d=>Proto.Number(Wire.One(Wire.One(d,15),1),2)))
        {
            var (start,category,page,component,field)=group.Key switch {
                1=>(0x40400000UL,11UL,1900UL,6UL,21),
                4=>(0x41000000UL,10UL,1800UL,8UL,16),
                6=>(0x41800000UL,12UL,2800UL,21UL,30),
                9 or 10=>(0x42000000UL,19UL,3100UL,39UL,49),
                11=>(0x42800000UL,23UL,3700UL,41UL,54),
                12=>(0x42c00000UL,22UL,3800UL,42UL,55),
                13=>(0x44c00000UL,27UL,3900UL,46UL,56),
                14=>(0x43000000UL,25UL,3500UL,44UL,52),
                15=>(0x43400000UL,26UL,3600UL,45UL,53),
                17=>(0x43c00000UL,28UL,4000UL,48UL,58),
                18=>(0x45400000UL,37UL,5000UL,55UL,67),
                22=>(0x45000000UL,34UL,4700UL,51UL,61),
                26=>(0x46c00000UL,56UL,5400UL,70UL,75),
                28=>(0x47000000UL,61UL,6900UL,73UL,78),
                32=>(0x47800000UL,113UL,7002UL,90UL,82),
                _=>throw new InvalidDataException("Unsupported config prefab")
            };
            using var leaves=new MemoryStream();
            foreach(var doc in group)
            {
                var old=Proto.Number(Wire.One(doc,1),4);
                byte[] row=Wire.One(Wire.One(doc,15),1);
                if(Proto.Number(row,1)!=old || old<=start || old>=start+0x400000)
                    throw new InvalidDataException("Config prefab ID does not match its category");
                var details=Proto.Records(row,4).ToArray();
                ulong[] allowed=group.Key switch {
                    6 or 28=>[1,component,35,36],4=>[1,8,9,10,11,25,26,27,101,102],_=>[1,component]
                };
                if(details.Any(c=>!allowed.Contains(Wire.Num(c,1))) ||
                    !details.Any(c=>Wire.Num(c,1)==component && Proto.Records(c,field).Any()))
                    throw new InvalidDataException("Unexpected config prefab components");
                var baseName=Wire.One(details.Single(c=>Wire.Num(c,1)==1),11);
                string name=Wire.Text(baseName,1);
                string unique=name;
                for(int suffix=1;!names.Add(unique);suffix++)
                    unique=name+"_"+suffix.ToString(CultureInfo.InvariantCulture);
                // 187238 updates only the name-component override (+0x38).
                // 403445 serializes that override to the name component's first string.
                if(unique!=name)
                    row=Wire.Edit(row,4,c=>Wire.Num(c,1)==1
                        ?Wire.Edit(c,11,n=>SetText(n,1,Encoding.UTF8.GetBytes(unique))):c);
                var used=new HashSet<ImportedAssetKey>();
                row=Wire.Edit(row,4,c=>{
                    switch(Wire.Num(c,1))
                    {
                        case 8:
                            c=RemapAt(c,[16,1,1],25,0,map,used,true);
                            return RemapAt(c,[16,1,2],1,8,map,used,true);
                        case 11:
                            return Wire.Edit(c,19,a=>Wire.Edit(a,1,role=>RemapRoleStatuses(role,map,used)));
                        case 25:
                            foreach(int slot in new[]{2,4,6,8,10,12})
                                c=RemapAt(c,[34,1,slot,2],1,3,map,used,true);
                            return c;
                        case 6:
                            c=RemapAt(c,[21,1,1,2,2],5,0,map,used,true);
                            c=RemapAt(c,[21,1,3,1,2,12,2],1,3,map,used);
                            return RemapAt(c,[21,1,4,1,2],1,3,map,used);
                        case 21: return RemapAt(c,[30,1,5,1],1,3,map,used);
                        case 73: return RemapAt(c,[78,1,4,1],1,3,map,used);
                        case 35:
                            foreach(int track in new[]{4,5,6}) c=RemapAt(c,[45,1,track,1],1,3,map,used);
                            return c;
                        case 55: return RemapAt(c,[67,1,501,501,2],1,3,map,used);
                        case 39:
                            // 685937 clears a missing server-graph binding. Equipment
                            // types/tags use the config-prefab namespace in 685939.
                            c=RemapAt(c,[49,1,1,6,2],5,0,map,used,true);
                            c=RemapAt(c,[49,1,11,3,2],1,3,map,used);
                            return RemapAt(c,[49,1,11,4,2],1,3,map,used);
                        default: return c;
                    }
                });
                if(!Proto.Records(doc,2).Select(ImportedAssetKey.From).All(used.Contains))
                    throw new InvalidDataException($"Unresolved config prefab reference on {old}");
                ulong fresh=map[new(1,3,old)];
                Proto.Blob(output,1,SetNumber(row,1,fresh));
                Proto.Blob(leaves,5,Wire.Join(Wire.UInt(1,page),Wire.UInt(2,fresh)));
                if(Snapshot.PublishesConfigPrefab(group.Key)) published.Add((1,3,fresh));
            }
            root=AppendUncategorized(root,category,leaves.ToArray());
            changedDirectories.Add(category);
        }
        return ReplaceSection(root,15,output.ToArray());
    }

    private static byte[] RemapRoleStatuses(byte[] record,Dictionary<ImportedAssetKey,ulong> map,HashSet<ImportedAssetKey> used)
    {
        using var output=new MemoryStream();
        foreach(var (field,bytes) in Wire.Raw(record))
        {
            if(field!=1) { output.Write(bytes); continue; }
            int pos=0;
            var wire=Proto.ReadUInt(bytes,ref pos)&7;
            if(wire==2) _=Proto.ReadUInt(bytes,ref pos);
            else if(wire!=0) throw new InvalidDataException("Invalid role status list");
            using var packed=new MemoryStream();
            while(pos<bytes.Length)
            {
                var key=new ImportedAssetKey(1,3,Proto.ReadUInt(bytes,ref pos));
                if(!map.TryGetValue(key,out var id)) continue; // 623967 removes unresolvable members.
                used.Add(key);
                if(wire==2) packed.Write(Wire.UInt(1,id)[1..]); else Proto.UInt(output,1,id);
            }
            if(packed.Length>0) Proto.Blob(output,1,packed.ToArray());
        }
        return output.ToArray();
    }
}
