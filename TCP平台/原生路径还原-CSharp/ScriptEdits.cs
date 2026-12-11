using System.Text;

internal sealed partial class LevelEdits
{
    private static byte[] ReplaceSection(byte[] root,int number,byte[] value) =>
        Wire.Edit(root,number,_=>value,Proto.Records(root,number).Any()?null:value);

    private static byte[] SetText(byte[] record,int field,byte[] text) =>
        Wire.Edit(record,field,_=>null,text.Length==0?null:text);

    private static byte[] SetNumber(byte[] record,int field,ulong value) =>
        Wire.MergeFields(record,Wire.Raw(record).Where(f=>f.Field==field).SelectMany(f=>f.Bytes).ToArray(),Wire.UInt(field,value));

    internal byte[] ImportScript(byte[] root,byte[] script,List<string> created,out ulong id)
    {
        var existing=Proto.Records(root,50).SelectMany(s=>Proto.Records(s,1)).Select(s=>Wire.Text(s,2)).ToHashSet(StringComparer.Ordinal);
        string originalName=Wire.Text(script,2),name=originalName;
        for(int suffix=1;existing.Contains(name);suffix++) name=originalName+"_"+suffix;
        script=SetText(script,2,Encoding.UTF8.GetBytes(name));
        var link=Proto.Records(script,3).SingleOrDefault();
        var source=Proto.Records(script,5).SingleOrDefault();
        if(link is {Length:>0} && source!=null)
        {
            string folder=Path.Combine(Path.GetDirectoryName(file)!,"external_lua_file");
            string relative="default_import_file/"+new UTF8Encoding(false,true).GetString(link);
            string candidate=relative;
            for(int suffix=1;;suffix++)
            {
                var destination=SafeLuaPath(folder,candidate)??throw new InvalidDataException("Invalid GIA Lua path");
                if(!File.Exists(destination))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    using var output=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                    created.Add(destination);
                    output.Write(source);
                    output.Flush(true);
                    break;
                }
                if(File.ReadAllBytes(destination).AsSpan().SequenceEqual(source)) break;
                candidate=relative[..^4]+"_"+suffix+".lua";
            }
            script=SetText(script,3,Encoding.UTF8.GetBytes(candidate));
        }
        var args=new[]{Wire.Blob(15,Wire.One(script,2)),Wire.UInt(12,2),Wire.UInt(12,0)};
        var updated=EditScript(root,"create",args,out id);
        ulong allocated=id;
        var imported=SetNumber(script,1,allocated);
        return Wire.Edit(updated,50,s=>Wire.Edit(s,1,r=>Proto.Number(r,1)==allocated?imported:r));
    }

    internal static byte[] EditScript(byte[] root,string method,byte[][] args,out ulong id)
    {
        var section=Proto.Records(root,50).SingleOrDefault() ?? [];
        if(method=="create")
        {
            if(args.Length is <3 or >4) throw new InvalidDataException("Invalid script creation arguments");
            var name=Wire.One(args[0],15);
            if(name.Length==0) throw new InvalidDataException("Empty script name");
            var serial=Math.Max(Wire.Num(section,2),Proto.Records(section,1).Select(r=>Proto.Number(r,1))
                .Where(i=>i>0x40000000 && i<0x40400000).Select(i=>i-0x40000000).DefaultIfEmpty(0UL).Max())+1;
            if(serial>=0x400000) throw new InvalidDataException("Script ID space exhausted");
            id=0x40000000+serial;
            var entry=Wire.Join(Wire.UInt(1,id),Wire.Blob(2,name));
            if(args.Length==4) entry=SetText(entry,3,Wire.One(args[3],15));
            var leaf=Wire.Join(Wire.UInt(1,7900),Wire.UInt(2,id));
            var dirs=Proto.Records(root,6).SingleOrDefault()??[];
            if(!Proto.Records(dirs,1).Any(c=>Wire.Num(c,1)==69))
            {
                var top=Wire.Join(Wire.Blob(1,"root"u8.ToArray()),Wire.UInt(3,1));
                var uncategorized=Wire.Join(Wire.Blob(1,"未分类页签"u8.ToArray()),Wire.UInt(3,2));
                var category=Wire.Join(Wire.UInt(1,69),Wire.Blob(2,top),Wire.Blob(3,uncategorized));
                root=ReplaceSection(root,6,Wire.Join(dirs,Wire.Blob(1,category)));
            }
            root=Folder(root,69,Proto.Number(args[1],12),f=>Wire.Join(f,Wire.Blob(5,leaf)));
            return ReplaceSection(root,50,Wire.Join(SetNumber(section,2,serial),Wire.Blob(1,entry)));
        }
        if(args.Length!=2) throw new InvalidDataException("Invalid script edit arguments");
        ulong target=Proto.Number(args[0],12);
        id=target;
        var text=Wire.One(args[1],15);
        if(method=="modifyname" && text.Length==0) throw new InvalidDataException("Empty script name");
        var script=Proto.Records(section,1).Single(r=>Proto.Number(r,1)==target);
        int field=method=="modifyname"?2:3;
        if((Proto.Records(script,field).SingleOrDefault()??[]).AsSpan().SequenceEqual(text)) return root;
        return ReplaceSection(root,50,Wire.Edit(section,1,r=>Proto.Number(r,1)==target?SetText(r,field,text):r));
    }

    internal byte[] SaveScripts(byte[] root,byte[] request,int wrapper,bool readLinkedFile)
    {
        var edits=Proto.Records(request,wrapper).Select(w=>Wire.One(w,1)).ToDictionary(r=>Proto.Number(r,1));
        if(edits.Count==0) return root;
        var section=Proto.Records(root,50).SingleOrDefault();
        if(section==null) return root;
        var changed=Wire.Edit(section,1,old=>{
            if(!edits.TryGetValue(Proto.Number(old,1),out var incoming)) return old;
            var editable=new HashSet<int>{2,3,7,8};
            if(Proto.Records(incoming,5).Any()) editable.Add(5);
            byte[] Projection(byte[] r)=>Wire.Raw(r).Where(f=>editable.Contains(f.Field)).SelectMany(f=>f.Bytes).ToArray();
            var merged=Wire.MergeFields(old,Projection(old),Projection(incoming));
            var relative=Proto.Records(merged,3).SingleOrDefault();
            if(readLinkedFile && relative is {Length:>0})
            {
                var folder=Path.Combine(Path.GetDirectoryName(file)!,"external_lua_file");
                var name=new UTF8Encoding(false,true).GetString(relative);
                var path=SafeLuaPath(folder,name);
                if(path!=null && File.Exists(path))
                {
                    var content=ReadLuaSource(path);
                    if(!(Proto.Records(merged,5).SingleOrDefault()??[]).AsSpan().SequenceEqual(content))
                        merged=Wire.Edit(merged,5,_=>null,content);
                }
            }
            return merged;
        });
        return ReplaceSection(root,50,changed);
    }

    // The native external-script loader calls File.ReadAllText. A file encoding mark is
    // consumed here, before the decoded text is stored in f5 or passed to the compiler.
    internal static byte[] ReadLuaSource(string path) =>
        Encoding.UTF8.GetBytes(File.ReadAllText(path, new UTF8Encoding(false, true)));

    internal static string? SafeLuaPath(string folder,string name)
    {
        if(Path.IsPathRooted(name) || name.Contains(':') || !Path.GetExtension(name).Equals(".lua",StringComparison.OrdinalIgnoreCase)) return null;
        var path=Path.GetFullPath(Path.Combine(folder,name));
        if(!path.StartsWith(folder+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)) return null;
        for(FileSystemInfo? item=new FileInfo(path);item!=null;item=new DirectoryInfo(item.FullName).Parent)
        {
            if(item.Exists && item.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            if(item.FullName.Equals(folder,StringComparison.OrdinalIgnoreCase)) break;
        }
        return path;
    }

    internal static byte[] SaveDefinitions(byte[] root,byte[] request,bool signalsPending)
    {
        var original=Proto.Records(root,10).SingleOrDefault()??[];
        byte[] section=original;
        foreach(var (field,slot) in new[]{(3,2),(4,3),(6,4)})
        {
            if(field==3 && signalsPending) continue;
            string KeyFor(byte[] r)=>slot switch {
                2=>DefinitionKey(r),3=>"category",_=>Convert.ToHexString(Wire.One(Wire.One(r,1),1)) };
            var updates=Proto.Records(request,field).Select(w=>Wire.One(w,2)).ToDictionary(KeyFor);
            if(updates.Count==0) continue;
            section=Wire.Edit(section,slot,old=>updates.Remove(KeyFor(old),out var edited)?edited:old);
            using var additions=new MemoryStream(); additions.Write(section);
            foreach(var added in updates.Values) Proto.Blob(additions,slot,added);
            section=additions.ToArray();
        }
        return original.AsSpan().SequenceEqual(section)?root:ReplaceSection(root,10,section);
    }
}
