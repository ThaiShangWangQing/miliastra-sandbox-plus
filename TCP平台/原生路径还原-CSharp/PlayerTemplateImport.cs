using System.Text;

internal sealed partial class LevelEdits
{
    private static byte[] WithoutField(byte[] record,int field)=>
        Wire.Raw(record).Where(v=>v.Field!=field).SelectMany(v=>v.Bytes).ToArray();

    private static string TemplateName(byte[] row)=>Wire.Text(
        Wire.One(Proto.Records(row,6).Single(c=>Wire.Num(c,1)==1),11),1);

    private static byte[] PreparePlayerTemplate(byte[] record,string name,bool player,Dictionary<ImportedAssetKey,ulong> map)
    {
        var used=new HashSet<ImportedAssetKey>();
        return Wire.Edit(record,6,c=>Wire.Num(c,1) switch {
            1=>Wire.Edit(c,11,n=>SetText(n,1,Encoding.UTF8.GetBytes(name))),
            // 326320 clears the seat list and the assignment list before making
            // the two preview objects. f5 is a configuration key, not the avatar
            // prefab (201795 uses kind 1/subtype 3).
            3 when player=>Wire.Edit(c,12,obj=>RemapAt(WithoutField(obj,4),[5],1,3,map,used,true)),
            5 when player=>Wire.Edit(c,14,obj=>WithoutField(obj,10)),
            _=>c
        });
    }

    private static byte[] CreateTemplatePreview(byte[] prefab,ulong instance,EmbeddedResourceIds local)
    {
        using var row=new MemoryStream();
        Proto.UInt(row,1,instance);
        Proto.Blob(row,2,Wire.UInt(1,Proto.Number(prefab,1)));
        foreach(var attribute in Proto.Records(prefab,6)) Proto.Blob(row,5,attribute);
        if(!Proto.Records(prefab,6).Any(c=>Wire.Num(c,1)==19))
            Proto.Blob(row,5,Wire.Join(Wire.UInt(1,19),Wire.Blob(28,[])));
        foreach(var component in Proto.Records(prefab,7)) Proto.Blob(row,6,component);
        foreach(var property in Proto.Records(prefab,8)) Proto.Blob(row,7,property);
        Proto.UInt(row,8,Proto.Number(prefab,2));
        return local.Remap(row.ToArray(),7);
    }

    // Embedded resources are serialized twice within a component (the runtime and
    // editor representations). A prefab and its instantiated copy get separate IDs.
    private sealed class EmbeddedResourceIds
    {
        private readonly Dictionary<ulong,ulong> last=new() { [0x44000000]=0x44000000,[0x44400000]=0x44400000 };

        internal EmbeddedResourceIds(byte[] root)
        {
            foreach(var (section,slot,property) in new[]{(4,1,8),(5,1,7),(20,1,7),(27,1,6),(27,2,6)})
            foreach(var row in Proto.Records(root,section).SelectMany(s=>Proto.Records(s,slot)))
            foreach(var component in Proto.Records(row,property))
            {
                var spec=Spec(component);
                if(spec.Field==0) continue;
                foreach(var body in Proto.Records(component,spec.Field))
                foreach(var (collection,link) in new[]{(1,4),(501,spec.EditorLink)})
                foreach(var entry in Proto.Records(body,collection).SelectMany(e=>Proto.Records(e,link)))
                {
                    ulong id=Wire.Num(entry,2);
                    if((id&~0x3fffffUL)==spec.Prefix) last[spec.Prefix]=Math.Max(id,last[spec.Prefix]);
                }
            }
        }

        private static (int Field,int EditorLink,ulong Prefix) Spec(byte[] component)=>Wire.Num(component,1) switch {
            27=>(38,604,0x44000000),28=>(39,603,0x44400000),_=>(0,0,0)
        };

        internal byte[] Remap(byte[] row,int property)
        {
            var map=new Dictionary<ulong,ulong>();
            return Wire.Edit(row,property,c=>{
                var spec=Spec(c);
                if(spec.Field==0) return c;
                byte[] Reference(byte[] entry)
                {
                    ulong id=Wire.Num(entry,2);
                    if((id&~0x3fffffUL)!=spec.Prefix) return entry;
                    if(!map.TryGetValue(id,out var fresh))
                    {
                        fresh=++last[spec.Prefix];
                        if(fresh>=spec.Prefix+0x400000) throw new InvalidDataException("Embedded resource ID range exhausted");
                        map.Add(id,fresh);
                    }
                    return SetNumber(entry,2,fresh);
                }
                return Wire.Edit(c,spec.Field,b=>Wire.Edit(
                    Wire.Edit(b,1,e=>Wire.Edit(e,4,Reference)),501,e=>Wire.Edit(e,spec.EditorLink,Reference)));
            });
        }
    }
}
