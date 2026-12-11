using System.Globalization;
using System.Text;

internal sealed partial class LevelEdits
{
    internal static bool IsLevelAsset(int field) => field is 16 or 17 or 18 or 26 or 33 or 34;

    // GIA document fields and GIL section numbers belong to different schemas.
    internal static byte[] ImportLevelAssets(byte[] root, byte[][] documents,
        List<(ulong Kind, ulong Subtype, ulong Id)> published,Dictionary<ulong,ulong> tagIds,
        Dictionary<ImportedAssetKey,ulong> resourceIds)
    {
        int configIndex=Array.FindIndex(documents,d=>AssetLibrary.PayloadKind(d)==34);
        if(configIndex<0) return ImportLevelRows(root,documents,published,tagIds,null,resourceIds);
        var points=documents.Where(d=>AssetLibrary.PayloadKind(d)==18);
        var existing=Proto.Records(root,11).SelectMany(s=>Proto.Records(s,5)).SelectMany(p=>Proto.Records(p,1));
        var pointIds=Allocate(points,1,9,0x40000000,existing.Select(p=>Proto.Number(p,1)));
        root=ImportLevelRows(root,documents[..configIndex],published,tagIds,pointIds,resourceIds);
        root=ImportConfig(root,documents[configIndex]);
        return ImportLevelRows(root,documents[(configIndex+1)..],published,tagIds,pointIds,resourceIds);
    }

    private static byte[] ImportLevelRows(byte[] root,byte[][] documents,
        List<(ulong Kind,ulong Subtype,ulong Id)> published,Dictionary<ulong,ulong> tagIds,
        Dictionary<ulong,ulong>? pointIds,Dictionary<ImportedAssetKey,ulong> resourceIds)
    {
        // The point handler (649935) resolves tag IDs through the import dictionary.
        foreach(var group in documents.GroupBy(AssetLibrary.PayloadKind).OrderBy(g=>g.Key==18))
        {
            int field=group.Key;
            var (section,kind,subtype)=field switch {
                16 => (7,1UL,5UL),
                17 => (18,25UL,0UL),
                18 => (11,1UL,9UL),
                26 => (30,1UL,23UL),
                33 => (23,0UL,32UL),
                _ => throw new InvalidDataException($"Unknown level asset f{field}")
            };
            byte[] current=Proto.Records(root,section).SingleOrDefault()??[];
            byte[] container=field==18?Proto.Records(current,5).SingleOrDefault()??[]:current;
            var rows=Proto.Records(container,1).ToArray();
            ulong last=rows.Select(r=>Wire.Num(r,1)).Where(id=>id>=0x40000001 && id<0x40400000)
                .DefaultIfEmpty(0x40000000UL).Max();
            var names=new HashSet<string>(StringComparer.Ordinal);
            if(field is 17 or 18 or 26)
                foreach(var row in rows) names.Add(AssetName(row,field));
            using var updated=new MemoryStream();
            updated.Write(container);
            foreach(var doc in group)
            {
                var key=Wire.One(doc,1);
                ulong id=Proto.Number(key,4);
                if(Wire.Num(key,1)!=0 || (Wire.Num(key,2),Wire.Num(key,3))!=(kind,subtype))
                    throw new InvalidDataException($"Mismatched resource key for f{field}");
                var record=Wire.One(Wire.One(doc,field),1);
                if(field==33)
                {
                    if(id!=0x40000001 || group.Count()!=1)
                        throw new InvalidDataException("Invalid MusicAsset singleton");
                    // 403566 resets the target and copies all eight music scalars, including defaults.
                    foreach(var (_,bytes) in Wire.Raw(record))
                        if(bytes[0] is not (8 or 21 or 29 or 32 or 45 or 48 or 61 or 64))
                            throw new InvalidDataException("Unexpected MusicAsset scalar");
                    updated.SetLength(0);
                    updated.Write(record);
                    continue;
                }
                if(field==18 && pointIds!=null)
                {
                    last=pointIds[id];
                    if(rows.Any(r=>Wire.Num(r,1)==last))
                        throw new InvalidDataException($"Imported point collides with aggregate level point {last}");
                }
                else last++;
                if(Proto.Number(record,1)!=id || last>=0x40400000)
                    throw new InvalidDataException($"Invalid identity or exhausted ID range for f{field}");
                record=SetNumber(record,1,last);
                resourceIds.Add(new(kind,subtype,id),last);
                if(field==26) tagIds.Add(id,last);
                if(field==18) record=RemapTags(record,4,id=>tagIds.GetValueOrDefault(id,id));
                if(field is 17 or 18 or 26)
                {
                    string name=AssetName(record,field);
                    string unique=name;
                    for(int suffix=1;!names.Add(unique);suffix++)
                        unique=(field==18?"新建预设点":name+"_")+suffix.ToString(CultureInfo.InvariantCulture);
                    if(unique!=name)
                    {
                        var bytes=Encoding.UTF8.GetBytes(unique);
                        record=field==18?SetText(record,501,bytes):field==26?SetText(record,2,bytes):
                            Wire.Edit(record,2,settings=>SetText(settings,1,bytes));
                    }
                    published.Add((kind,subtype,last));
                }
                Proto.Blob(updated,1,record);
            }
            var data=updated.ToArray();
            if(field==18) data=ReplaceSection(current,5,data);
            root=ReplaceSection(root,section,data);
        }
        return root;
    }

    private static string AssetName(byte[] record,int field) => field switch {
        18=>Encoding.UTF8.GetString(Proto.Records(record,501).SingleOrDefault()??[]),
        26=>Wire.Text(record,2),
        _=>Wire.Text(Wire.One(record,2),1)
    };

    private static byte[] RemapTags(byte[] record,int tagField,Func<ulong,ulong> remap)
    {
        using var output=new MemoryStream();
        foreach(var (field,bytes) in Wire.Raw(record))
        {
            if(field!=tagField) { output.Write(bytes); continue; }
            int offset=0;
            ulong tag=Proto.ReadUInt(bytes,ref offset);
            if((tag&7)==0)
            {
                ulong id=Proto.ReadUInt(bytes,ref offset);
                Proto.UInt(output,tagField,remap(id));
            }
            else if((tag&7)==2)
            {
                _=Proto.ReadUInt(bytes,ref offset);
                using var packed=new MemoryStream();
                while(offset<bytes.Length)
                {
                    ulong id=Proto.ReadUInt(bytes,ref offset);
                    packed.Write(Wire.UInt(1,remap(id))[1..]);
                }
                Proto.Blob(output,tagField,packed.ToArray());
            }
            else throw new InvalidDataException("Invalid tag reference");
        }
        return output.ToArray();
    }
}
