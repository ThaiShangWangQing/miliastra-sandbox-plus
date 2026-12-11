internal sealed class PrefabPreview
{
    private readonly Dictionary<ulong,byte[]> previews=new();
    internal (byte[] Update,ulong Id,bool Created) Request(byte[] snapshot,ulong prefabId)
    {
        var groups=Proto.Records(snapshot,1).Where(g=>Wire.Num(Wire.One(g,1),2)==1)
            .ToDictionary(g=>Wire.Num(Wire.One(g,1),3));
        var instanceGroup=groups.GetValueOrDefault(2UL) ?? Wire.Blob(1,Wire.Join(Wire.UInt(2,1),Wire.UInt(3,2)));
        var instances=Proto.Records(instanceGroup,3).ToArray();
        var source=groups.TryGetValue(1,out var objects)?Proto.Records(objects,3)
            .SingleOrDefault(d=>Wire.Num(Wire.One(d,1),4)==prefabId):null;
        bool created=false;
        if(!previews.TryGetValue(prefabId,out var document))
        {
            // A staged prefab instance already identifies the editor working copy.
            document=instances.FirstOrDefault(d=>{
                var payload=Wire.One(d,12);
                return Wire.Num(Wire.One(payload,3),4)!=0 &&
                    Wire.Num(Wire.One(Wire.One(payload,1),2),1)==prefabId;
            });
            if(source==null) document??=instances.SingleOrDefault(d=>Wire.Num(Wire.One(d,1),4)==prefabId);
            if(document==null)
            {
                if(source==null) throw new InvalidDataException("Unknown prefab");
                var prefab=Wire.One(Wire.One(source,11),1);
                var ids=instances.Concat(previews.Values).Select(d=>Wire.Num(Wire.One(d,1),4));
                ulong next=ids.Where(i=>i>=0x40400001 && i<0x40800000).DefaultIfEmpty(0x40400000UL).Max()+1;
                if(next>=0x40800000) throw new InvalidDataException("No free preview ID");
                var raw=Wire.Join(Wire.UInt(1,next),Wire.Blob(2,Wire.UInt(1,prefabId)));
                foreach(var naming in Proto.Records(prefab,6).Where(c=>Wire.Num(c,1)==1))
                    raw=Wire.Join(raw,Wire.Blob(5,naming));
                raw=Wire.Join(raw,Wire.UInt(8,Wire.Num(prefab,2)));
                var payload=MountedObject.Instance(raw,false,new Dictionary<ulong,byte[]>());
                payload=Wire.Edit(payload,3,meta=>Wire.Join(meta,Wire.UInt(4,1)));
                document=Wire.Join(Wire.Blob(1,Wire.Join(Wire.One(instanceGroup,1),Wire.UInt(4,next))),Wire.Blob(12,payload));
                previews.Add(prefabId,document);
                created=true;
            }
        }
        using var update=new MemoryStream();
        update.Write(Wire.Edit(instanceGroup,3,_=>null));
        foreach(var preview in previews.Values) Proto.Blob(update,2,Wire.One(preview,1));
        Proto.Blob(update,3,document);
        return (Wire.Join(Wire.Blob(1,update.ToArray()),Wire.Blob(2,[])),Wire.Num(Wire.One(document,1),4),created);
    }
}
