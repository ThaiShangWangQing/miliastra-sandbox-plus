using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

internal sealed class AssetLibrary(string directory)
{
    private List<(string File,byte[] Revision)> items=[];

    private static byte[] Body(string path)
    {
        return Unwrap(File.ReadAllBytes(path));
    }

    private static byte[] Unwrap(byte[] data)
    {
        if(data.Length<24 || BinaryPrimitives.ReadInt32BigEndian(data)!=data.Length-4 ||
            BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16))!=data.Length-24 ||
            BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(8))!=806 ||
            BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(data.Length-4))!=1657)
            throw new InvalidDataException("Invalid GIA container");
        return data[20..^4];
    }

    internal byte[] Refresh()
    {
        var discovered=new List<(string File,byte[] Revision)>();
        using var result=new MemoryStream();
        if(Directory.Exists(directory))
        foreach(var path in Directory.EnumerateFiles(directory,"*.gia").Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var package=Body(path);
                var revision=SHA256.HashData(package);
                var docs=Proto.Records(package,1).ToArray();
                var seen=new HashSet<ulong>();
                using var fileEntries=new MemoryStream();
                var entries=new List<(string File,byte[] Revision)>();
                foreach(var doc in docs)
                {
                    if(!seen.Add(Wire.Num(doc,5))) continue;
                    var entry=Wire.Join(Wire.Blob(1,doc),Wire.UInt(2,(ulong)docs.Length),
                        Wire.Blob(3,Encoding.UTF8.GetBytes(Path.GetFileNameWithoutExtension(path))));
                    Proto.Blob(fileEntries,1,entry);
                    entries.Add((path,revision));
                }
                if(result.Length+fileEntries.Length>67108854) throw new InvalidDataException("GIA catalog exceeds frame limit");
                EditorWire.Check(1020,fileEntries.GetBuffer().AsSpan(0,(int)fileEntries.Length));
                fileEntries.WriteTo(result);
                discovered.AddRange(entries);
            }
            catch(Exception ex) when(ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or OverflowException)
            { Console.Error.WriteLine($"{Path.GetFileName(path)}: {ex.Message}"); }
        }
        items=discovered;
        return result.ToArray();
    }

    internal byte[][] SelectPackage(byte[][] args)
    {
        if(args.Length!=4) throw new InvalidDataException("Invalid import arguments");
        var index=Proto.Number(args[0],12);
        if(index>=(ulong)items.Count) throw new InvalidDataException("Unknown catalog selection");
        var entry=items[(int)index];
        var package=Body(entry.File);
        if(!SHA256.HashData(package).AsSpan().SequenceEqual(entry.Revision)) throw new IOException("GIA changed since listing");
        return DecodePackage(package);
    }

    internal static byte[][] ReadPackage(string path,byte[] expected)
    {
        var data=File.ReadAllBytes(path);
        if(!SHA256.HashData(data).AsSpan().SequenceEqual(expected)) throw new IOException("GIA content changed");
        return DecodePackage(Unwrap(data));
    }

    private static byte[][] DecodePackage(byte[] package)
    {
        var documents=Proto.Records(package,1).ToArray();
        var all=documents.Concat(Proto.Records(package,2)).ToArray();
        var entries=all.Select(doc=>(Key:ResourceKey(Wire.One(doc,1)), Kind:PayloadKind(doc),
            Dependencies:Proto.Records(doc,2).Select(ResourceKey).ToArray())).ToArray();
        for(int i=0;i<all.Length;i++)
        {
            if(entries[i].Kind!=13) continue;
            var row=Wire.One(Wire.One(all[i],13),1);
            var (family,id)=LevelEdits.Key(row);
            var (_,kind,sub,assetId)=entries[i].Key;
            var expected=GraphFamilies.IsServer(family)?(5U,0U):(1U,3U);
            // f5 is the asset category, not the folder page. Older packages can omit it.
            ulong category=Wire.Num(all[i],5);
            if(!GraphFamilies.IsKnown(family) || id!=assetId || (kind,sub)!=expected ||
                category!=0 && category!=GraphFamilies.GiaCategory(family))
                throw new InvalidDataException($"GIA 节点图 {family}/{id} 的资源键或分类不匹配");
            LevelEdits.CheckDefinitions(family,row);
        }
        var kinds=new Dictionary<(uint,uint,uint,uint),int>();
        foreach(var item in entries)
            if(!kinds.TryAdd(item.Key,item.Kind))
                throw new InvalidDataException($"Duplicate GIA resource {item.Key}");
        foreach(var item in entries)
        foreach(var dependency in item.Dependencies)
            if(!kinds.ContainsKey(dependency))
                throw new InvalidDataException($"GIA resource {item.Key} references missing resource {dependency}");

        var unsupported=all.Where((doc,i)=>!LevelEdits.IsLevelAsset(entries[i].Kind) &&
            entries[i].Kind is not (11 or 12 or 13 or 19 or 21 or 22 or 35) &&
            !(entries[i].Kind==14 && (LevelEdits.IsStructureDefinition(doc) || LevelEdits.IsCompoundDocument(doc) || LevelEdits.IsSignalDefinition(doc))) &&
            !(entries[i].Kind==15 && LevelEdits.IsSupportedConfigPrefab(doc)))
            .GroupBy(PayloadKind).OrderBy(group=>group.Key).ToArray();
        if(unsupported.Length>0)
        {
            var missing=unsupported.Select(group=>{
                if(group.Key is not (14 or 15)) return $"f{group.Key} ({group.Count()} documents)";
                var subtypes=group.GroupBy(doc=>{
                    var row=Wire.One(Wire.One(doc,group.Key),1);
                    if(group.Key==15) return Wire.Num(row,2);
                    var metadata=Proto.Records(Wire.One(row,1),107).SingleOrDefault();
                    return metadata==null?0:Wire.Num(metadata,1);
                }).OrderBy(sub=>sub.Key).Select(sub=>$"{sub.Key} x {sub.Count()}");
                return $"f{group.Key} ({string.Join(", ",subtypes)})";
            });
            throw new InvalidDataException($"Unsupported GIA documents: {string.Join("; ",missing)}");
        }
        var compoundKeys=all.Where(LevelEdits.IsCompoundDocument).Select(d=>ResourceKey(Wire.One(d,1))).ToHashSet();
        var signalKeys=all.Where(LevelEdits.IsSignalDefinition).Select(d=>ResourceKey(Wire.One(d,1))).ToHashSet();
        foreach(var item in entries)
        foreach(var dependency in item.Dependencies)
        {
            int target=kinds[dependency];
            if(!(item.Kind==14 && target==22 || item.Kind==22 && target==14 || item.Kind==15 && target is (13 or 15) ||
                item.Kind==14 && target==13 && compoundKeys.Contains(item.Key) && compoundKeys.Contains(dependency) ||
                item.Kind==14 && signalKeys.Contains(item.Key) && signalKeys.Contains(dependency) ||
                item.Kind==13 && target is (13 or 14 or 22) ||
                item.Kind==19 && target==19 || item.Kind==18 && target==26 ||
                item.Kind is (11 or 12) && target is (15 or 26) ||
                item.Kind is (11 or 12 or 21) && target is (11 or 12 or 13 or 21)))
                throw new InvalidDataException($"Unsupported GIA reference from {item.Key} (f{item.Kind}) to {dependency} (f{target})");
        }
        if(!entries.Any(r=>r.Kind==34)) return all;

        // 383135/383160 visit each primary and its declared dependencies. 383142
        // sorts the resulting list and 383163 consumes it from the end. Sorting
        // just the settings and points changes the order of equal-priority items.
        var positions=entries.Select((r,i)=>(r.Key,Index:i)).ToDictionary(r=>r.Key,r=>r.Index);
        var pending=new Stack<int>(Enumerable.Range(0,documents.Length).Reverse());
        var visited=new bool[all.Length];
        var ordered=new List<(int Index,int Priority)>();
        while(pending.TryPop(out int indexInPackage))
        {
            if(visited[indexInPackage]) continue;
            visited[indexInPackage]=true;
            ordered.Add((indexInPackage,ImportPriority(Wire.Num(all[indexInPackage],5))));
            var links=entries[indexInPackage].Dependencies;
            for(int j=links.Length-1;j>=0;j--) pending.Push(positions[links[j]]);
        }
        ordered.Sort((left,right)=>left.Priority.CompareTo(right.Priority));
        ordered.Reverse();
        return ordered.Select(r=>all[r.Index]).ToArray();
    }

    // 247186, 7.2 priority table at RVA 0x02247ca0.
    private static int ImportPriority(ulong category)=>category switch {
        1 or 2 or 19=>2,3 or 4=>1,12 or 14 or 44=>100,
        18=>3,28=>4,29 or 37=>101,_=>0
    };

    private static (uint,uint,uint,uint) ResourceKey(byte[] bytes)
    {
        Span<uint> parts=stackalloc uint[4];
        parts.Clear();
        for(int offset=0;offset<bytes.Length;)
        {
            ulong tag=Proto.ReadUInt(bytes,ref offset);
            if(tag is not (8 or 16 or 24 or 32))
                throw new InvalidDataException("Unexpected GIA resource key field");
            ulong value=Proto.ReadUInt(bytes,ref offset);
            if(value>uint.MaxValue) throw new InvalidDataException("Invalid GIA resource key value");
            parts[(int)(tag>>3)-1]=(uint)value;
        }
        return (parts[0],parts[1],parts[2],parts[3]);
    }

    internal static int PayloadKind(byte[] document) =>
        Proto.Fields(document).Single(f=>f.Field>=11 && f.Body!=null).Field;

    internal static byte[] ScriptPackage(byte[] script,ulong owner,ulong level,long timestamp,string fileName)
    {
        var key=Wire.Join(Wire.UInt(2,30),Wire.UInt(4,Proto.Number(script,1)));
        var asset=Wire.Join(Wire.Blob(1,key),Wire.Blob(3,Wire.One(script,2)),Wire.UInt(5,69),
            Wire.Blob(35,Wire.Blob(1,script)));
        var stamp=$"{owner}-{timestamp}-{level}-\\{fileName}";
        var body=Wire.Join(Wire.Blob(1,asset),Wire.Blob(3,Encoding.UTF8.GetBytes(stamp)),Wire.Blob(5,"7.3.0"u8.ToArray()));
        var data=new byte[body.Length+24];
        foreach(var (offset,value) in new[]{(0,data.Length-4),(4,1),(8,806),(12,3),(16,body.Length),(data.Length-4,1657)})
            BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(offset),value);
        body.CopyTo(data,20);
        return data;
    }

    internal static void Export(string path,byte[] script,ulong owner,ulong level)
    {
        if(!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".gia",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected an absolute .gia destination");
        var data=ScriptPackage(script,owner,level,DateTimeOffset.UtcNow.ToUnixTimeSeconds(),Path.GetFileName(path));
        var tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var writer=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            { writer.Write(data); writer.Flush(true); }
            if(File.Exists(path)) File.Replace(tmp,path,path+"."+Guid.NewGuid().ToString("N")+".bak");
            else File.Move(tmp,path);
        }
        finally { if(File.Exists(tmp)) File.Delete(tmp); }
    }
}
