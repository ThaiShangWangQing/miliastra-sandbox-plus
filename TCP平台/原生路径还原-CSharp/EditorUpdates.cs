internal static class EditorUpdates
{
    internal static IEnumerable<(ushort Command,byte[] Body)> Import(List<(ushort Command,byte[] Body)> packets,PackageChanges changes)
    {
        var (_,added,widgets,scene,changedDirectories,resources,hasConfig)=changes;
        var importedResources=resources.ToList();
        if(hasConfig)
        {
            importedResources.RemoveAll(r=>r.Kind==1 && r.Subtype==9);
            importedResources.Add((27,0,0x40000001));
            foreach(var (family,id) in added)
                importedResources.Add(family switch {
                    0=>(30UL,0UL,id), _ when GraphFamilies.IsServer(family)=>(5UL,0UL,id),_=>(1UL,3UL,id)
                });
            yield return (1017,PackageDocumentUpdate(packets,importedResources));
        }
        else
        {
            foreach(var resource in importedResources)
                yield return (1017,DocumentUpdate(packets,resource.Kind,resource.Subtype,resource.Id));
            if(importedResources.Any(r=>r.Kind==1 && r.Subtype==9))
                yield return (1017,DocumentUpdate(packets,27,0,0x40000001));
        }
        foreach(var tree in packets.Where(p=>p.Command==1010 && changedDirectories.Contains(Wire.Num(Wire.One(p.Body,1),1))))
            yield return (1010,tree.Body);
        if(scene.Count!=0)
        {
            foreach(var group in Proto.Records(packets.Single(p=>p.Command==1017).Body,1))
            {
                var type=Wire.One(group,1);
                if(Wire.Num(type,2)!=1 || Wire.Num(type,3) is not (1 or 2)) continue;
                int field=Wire.Num(type,3)==1?11:12;
                if(scene[field].Count==0) continue;
                var delta=Wire.Edit(group,3,d=>scene[field].Contains(Proto.Number(Wire.One(d,1),4))?d:null);
                yield return (1017,Wire.Join(Wire.Blob(1,delta),Wire.Blob(2,Wire.UInt(1,1))));
            }
            foreach(var tree in packets.Where(p=>p.Command==1010 && Wire.Num(Wire.One(p.Body,1),1)==3))
                yield return (1010,tree.Body);
        }
        if(widgets.Count!=0)
        {
            var selected=widgets.ToHashSet();
            var group=Proto.Records(packets.Single(p=>p.Command==1017).Body,1).Single(g=>{
                var type=Wire.One(g,1);
                return Wire.Num(type,2)==1 && Wire.Num(type,3)==8;
            });
            var delta=Wire.Edit(group,3,d=>selected.Contains(Proto.Number(Wire.One(d,1),4))?d:null);
            yield return (1017,Wire.Join(Wire.Blob(1,delta),Wire.Blob(2,Wire.UInt(2,1))));
        }
        if(!hasConfig)
            foreach(var (family,id) in added)
                yield return (1017,family==0?DocumentUpdate(packets,30,0,id):GraphUpdate(packets,id,family));
        foreach(var category in added.Select(a=>a.Family==0?69UL:LevelEdits.DirectoryFor(a.Family).Category).Distinct())
            yield return (1010,packets.Single(p=>p.Command==1010 && Wire.Num(Wire.One(p.Body,1),1)==category).Body);
    }

    internal static byte[] DocumentUpdate(List<(ushort Command,byte[] Body)> packets,ulong kind,ulong subtype,ulong id)
    {
        foreach(var group in Proto.Records(packets.Single(p=>p.Command==1017).Body,1))
        {
            var type=Wire.One(group,1);
            if(Wire.Num(type,2)!=kind || Wire.Num(type,3)!=subtype) continue;
            var doc=Proto.Records(group,3).Single(d=>Wire.Num(Wire.One(d,1),4)==id);
            return Wire.Join(Wire.Blob(1,Wire.Edit(group,3,_=>null,doc)),Wire.Blob(2,[]));
        }
        throw new InvalidDataException("Unknown resource group");
    }

    internal static byte[] PackageDocumentUpdate(List<(ushort Command,byte[] Body)> packets,
        List<(ulong Kind,ulong Subtype,ulong Id)> resources)
    {
        var wanted=resources.GroupBy(r=>(r.Kind,r.Subtype)).ToDictionary(g=>g.Key,g=>g.Select(r=>r.Id).ToHashSet());
        bool includedPoints=false;
        using var update=new MemoryStream();
        foreach(var group in Proto.Records(packets.Single(p=>p.Command==1017).Body,1))
        {
            var type=Wire.One(group,1);
            var key=(Wire.Num(type,2),Wire.Num(type,3));
            if(key==(1UL,9UL))
            {
                includedPoints=true;
                Proto.Blob(update,1,group);
            }
            else if(wanted.TryGetValue(key,out var ids))
                Proto.Blob(update,1,Wire.Edit(group,3,d=>ids.Contains(Wire.Num(Wire.One(d,1),4))?d:null));
        }
        if(!includedPoints)
            Proto.Blob(update,1,Wire.Blob(1,Wire.Join(Wire.UInt(2,1),Wire.UInt(3,9))));
        Proto.Blob(update,2,[]);
        return update.ToArray();
    }

    internal static byte[] GraphUpdate(List<(ushort Command,byte[] Body)> packets,ulong id,ulong family)
    {
        var snapshot=packets.Single(p=>p.Command==1017).Body;
        foreach(var group in Proto.Records(snapshot,1))
        {
            var matches=Proto.Records(group,3).Where(doc=>Wire.Num(Wire.One(doc,1),4)==id &&
                Proto.Records(doc,20).Any(payload=>LevelEdits.Key(Wire.One(payload,1)).Family==family)).ToArray();
            if(matches.Length==0) continue;
            var update=Wire.Edit(group,3,_=>null,matches.Single());
            return Wire.Join(Wire.Blob(1,update),Wire.Blob(2,[]));
        }
        throw new InvalidDataException("Edited graph is outside published resource groups");
    }
}
