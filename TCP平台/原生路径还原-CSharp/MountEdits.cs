internal sealed partial class LevelEdits
{
    internal static byte[] SaveMounts(byte[] root,byte[] request)
    {
        foreach(var change in Proto.Records(request,2))
        foreach(var doc in Proto.Records(change,2))
        {
            var key=Wire.One(doc,1);
            if(Wire.Num(key,2)!=1) continue;
            ulong subtype=Wire.Num(key,3),id=Proto.Number(key,4);
            if(subtype is not (1 or 2)) continue;
            bool prefab=subtype==1;
            var payload=Wire.One(doc,prefab?11:12);
            var runtime=Proto.Records(payload,2).SingleOrDefault();
            var raw=Proto.Records(payload,1).SingleOrDefault();
            if((raw!=null && Proto.Number(raw,1)!=id) || (runtime!=null && Proto.Number(runtime,1)!=id))
                throw new InvalidDataException("Mount document key mismatch");
            IEnumerable<byte[]> Components(byte[] record,int field) =>
                Proto.Records(record,field).Where(c=>Wire.Num(c,1)==3);
            var projected=runtime==null?null:(prefab
                ? Proto.Records(runtime,2).SelectMany(x=>Components(x,3)) : Components(runtime,12))
                .SelectMany(c=>Proto.Records(c,13)).SingleOrDefault();
            var authored=raw==null?null:Components(raw,prefab?7:6).SelectMany(c=>Proto.Records(c,13)).SingleOrDefault();
            if(projected==null && authored==null) continue;
            int matches=0;
            var graphs=Proto.Records(Wire.One(root,10),1).Select(Key).ToLookup(k=>k.Id,k=>k.Family);
            foreach(var section in prefab?new[]{4}:new[]{5,20})
            {
                root=Wire.Edit(root,section,s=>Wire.Edit(s,1,r=>{
                    if(Proto.Number(r,1)!=id) return r;
                    matches++;
                    int field=prefab?7:6;
                    var component=Components(r,field).SingleOrDefault();
                    var current=component==null?[]:Wire.One(component,13);
                    var original=Proto.Records(current,1).SelectMany(x=>Proto.Records(x,1))
                        .ToLookup(x=>(Wire.Num(x,1),Wire.Num(x,2)));
                    byte[] Resolve(byte[] links)=>Wire.Edit(links,1,entry=>Wire.Edit(entry,1,reference=>{
                        var target=(Wire.Num(reference,1),Proto.Number(reference,2));
                        var family=Wire.Num(reference,501);
                        var previous=original[target].FirstOrDefault(x=>family==0 || Wire.Num(x,501)==family);
                        if(previous!=null) return previous;
                        if(family==0) family=graphs[target.Item2].Distinct().Single();
                        if(!graphs[target.Item2].Contains(family)) throw new InvalidDataException("Unknown graph attachment");
                        return SetNumber(reference,501,family);
                    }));
                    var updated=authored!=null && !authored.AsSpan().SequenceEqual(current)?Resolve(authored):
                        projected!=null?Resolve(projected):current;
                    if(updated.AsSpan().SequenceEqual(current)) return r;
                    var newComponent=Wire.Blob(13,updated);
                    if(component==null) return Wire.Join(r,Wire.Blob(field,Wire.Join(Wire.UInt(1,3),newComponent)));
                    return Wire.Edit(r,field,c=>Wire.Num(c,1)==3?Wire.Edit(c,13,_=>updated):c);
                }));
            }
            if(matches!=1) throw new InvalidDataException("Unknown or ambiguous mount target");
        }
        return root;
    }
}
