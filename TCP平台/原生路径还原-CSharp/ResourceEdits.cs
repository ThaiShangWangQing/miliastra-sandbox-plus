internal sealed partial class LevelEdits
{
    internal byte[] LogSettings()
    {
        lock(gate)
        {
            string path=file+".logsettings.pb";
            if (!File.Exists(path)) return Wire.Blob(1,[]);
            try
            {
                var packet=Wire.Blob(1,File.ReadAllBytes(path));
                EditorWire.Check(3003,packet);
                return packet;
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Console.Error.WriteLine($"跳过 {Path.GetFileName(path)}: {ex.Message}");
                return Wire.Blob(1,[]);
            }
        }
    }

    internal void SetLogSettings(byte[] request)
    {
        EditorWire.Check(3003,request);
        var value=Wire.One(request,1);
        _=Wire.Raw(value).Count();
        lock(gate)
        {
            string path=file+".logsettings.pb";
            if(LogSettings().AsSpan().SequenceEqual(request)) return;
            string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                { output.Write(value); output.Flush(true); }
                File.Move(temp,path,true);
            }
            finally { if(File.Exists(temp)) File.Delete(temp); }
        }
    }
    internal static byte[]? AppliedSignals(byte[] request)
    {
        foreach(var change in Proto.Records(request,2))
        foreach(var document in Proto.Records(change,2))
        {
            var key=Wire.One(document,1);
            if(Wire.Num(key,2)!=300 || Wire.Num(key,3)!=1 || Wire.Num(key,4)!=0x40000001) continue;
            var signal=Wire.One(Wire.One(document,24),1);
            // f1=1 marks a draft: WPF has not assigned keys to newly added signals yet.
            if(Wire.Num(signal,1)==0) return signal;
        }
        return null;
    }

    private static string DefinitionKey(byte[] definition) =>
        Convert.ToHexString(Wire.One(Wire.One(Wire.One(definition,1),4),1));

    internal static byte[] SaveSignals(byte[] root,byte[] signal,byte[] request,out bool complete)
    {
        var needed=Proto.Records(signal,2).Select(Convert.ToHexString).ToHashSet();
        foreach(var item in Proto.Records(signal,3))
        foreach(int field in new[]{1,2,7,9})
        foreach(var key in Proto.Records(item,field))
            if(!needed.Contains(Convert.ToHexString(key))) throw new InvalidDataException("Signal has an unregistered node key");

        var received=Proto.Records(request,3).Select(w=>Wire.One(w,2)).ToDictionary(DefinitionKey);
        complete=needed.All(received.ContainsKey);
        if(!complete) return root; // A graph synchronization from before Apply can arrive first.
        var section=Proto.Records(root,10).SingleOrDefault() ?? [];
        var oldSignal=Proto.Records(section,5).SingleOrDefault() ?? [];
        var previous=Proto.Records(oldSignal,2).Select(Convert.ToHexString).ToHashSet();
        var preservedKeys=new HashSet<string>();
        var oldRows=Proto.Records(oldSignal,3).Select(Convert.ToHexString).ToHashSet();
        foreach(var row in Proto.Records(signal,3).Where(r=>oldRows.Contains(Convert.ToHexString(r))))
            foreach(int field in new[]{1,2,7,9})
                foreach(var key in Proto.Records(row,field)) preservedKeys.Add(Convert.ToHexString(key));
        var remaining=new HashSet<string>(needed);
        section=Wire.Edit(section,2,record=>{
            var key=DefinitionKey(record);
            if(remaining.Remove(key)) return preservedKeys.Contains(key) ? record : received[key];
            return previous.Contains(key) && !needed.Contains(key) ? null : record;
        });
        using var output=new MemoryStream();
        output.Write(section);
        foreach(var (key,record) in received)
            if(remaining.Remove(key)) Proto.Blob(output,2,record);
        section=Wire.Edit(output.ToArray(),5,_=>signal,Proto.Records(section,5).Any() ? null : signal);
        return Wire.Edit(root,10,_=>section,Proto.Records(root,10).Any() ? null : section);
    }

    internal static byte[] DeleteFolder(byte[] root,byte[] request)
    {
        ulong category=Proto.Number(request,1), id=Proto.Number(request,2);
        if(id<=2) throw new InvalidDataException("Cannot remove the root or uncategorized folder");
        var moved=new List<byte[]>();
        ulong? destination=null;
        void Collect(byte[] folder)
        {
            moved.AddRange(Proto.Records(folder,5));
            foreach(var child in Proto.Records(folder,4)) Collect(child);
        }
        byte[] Remove(byte[] parent)
        {
            return Wire.Edit(parent,4,child=>{
                if(Wire.Num(child,3)!=id) return Remove(child);
                if(destination!=null) throw new InvalidDataException("Duplicate folder ID");
                var parentId=Wire.Num(parent,3);
                destination=parentId==1 ? 2 : parentId;
                Collect(child);
                return null;
            });
        }
        var dirs=Wire.Edit(Wire.One(root,6),1,cat=>Wire.Num(cat,1)==category
            ? Wire.Edit(Wire.Edit(cat,2,Remove),3,Remove) : cat);
        if(destination==null) return root;
        var updated=Wire.Edit(root,6,_=>dirs);
        return Folder(updated,category,destination.Value,parent=>{
            using var contents=new MemoryStream();
            contents.Write(parent);
            foreach(var leaf in moved) Proto.Blob(contents,5,leaf);
            return contents.ToArray();
        });
    }

    internal static byte[] DeleteResource(byte[] root,ulong family,ulong id,(ulong Category,ulong Page) directory)
    {
        bool graph=family!=0;
        // Refuse deletion of a mounted graph while the prefab still refers to it.
        if(graph && Proto.Records(root,4).SelectMany(s=>Proto.Records(s,1))
            .SelectMany(p=>Proto.Records(p,7)).Where(c=>Wire.Num(c,1)==3)
            .SelectMany(c=>Proto.Records(c,13)).SelectMany(a=>Proto.Records(a,1))
            .SelectMany(a=>Proto.Records(a,1)).Any(r=>Wire.Num(r,2)==id && (Wire.Num(r,501)==0 || Wire.Num(r,501)==family)))
            throw new InvalidDataException("节点图仍挂载在元件上，请先解除挂载");
        byte[] RemoveLeaf(byte[] folder)
        {
            var children=Wire.Edit(folder,4,RemoveLeaf);
            return Wire.Edit(children,5,leaf=>Wire.Num(leaf,1)==directory.Page && Wire.Num(leaf,2)==id ? null : leaf);
        }
        int section=graph?10:50;
        var rootWithResourceRemoved=Wire.Edit(root,section,s=>Wire.Edit(s,1,r=>
            (graph ? Key(r)==(family,id) : Wire.Num(r,1)==id) ? null : r));
        return Wire.Edit(rootWithResourceRemoved,6,s=>Wire.Edit(s,1,cat=>Wire.Num(cat,1)==directory.Category
            ? Wire.Edit(Wire.Edit(cat,2,RemoveLeaf),3,RemoveLeaf) : cat));
    }
}
