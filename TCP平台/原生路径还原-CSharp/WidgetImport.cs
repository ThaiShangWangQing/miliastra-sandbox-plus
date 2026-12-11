internal sealed partial class LevelEdits
{
    // Section 9 stores the ordered top-level widget IDs separately from the widget records.
    internal static byte[] ImportWidgets(byte[] root,byte[][] documents,List<ulong> imported,Dictionary<ImportedAssetKey,ulong> resourceIds)
    {
        var rows=new List<byte[]>();
        foreach(var doc in documents.Where(d=>Proto.Records(d,19).Any()))
        {
            var key=Wire.One(doc,1);
            var widget=Wire.One(Wire.One(doc,19),1);
            if(Wire.Num(key,2)!=1 || Wire.Num(key,3)!=8 || Proto.Number(key,4)!=Proto.Number(widget,501))
                throw new InvalidDataException("Invalid widget identity");
            rows.Add(widget);
        }
        if(rows.Count==0) return root;
        var section=Proto.Records(root,9).SingleOrDefault()??[];
        ulong last=Proto.Records(section,502).Select(w=>Proto.Number(w,501))
            .Where(i=>i>=0x40000001 && i<0x40400000).DefaultIfEmpty(0x40000000UL).Max();
        if(last+(ulong)rows.Count>=0x40400000) throw new InvalidDataException("Widget ID range exhausted");
        var ids=rows.ToDictionary(w=>Proto.Number(w,501),w=>++last);
        foreach(var (old,fresh) in ids) resourceIds.Add(new(1,8,old),fresh);
        ulong Remap(ulong id)=>ids.TryGetValue(id,out ulong fresh)?fresh:
            throw new InvalidDataException("Widget reference leaves the imported package");
        byte[] Reference(byte[] record,int field)=>Wire.Num(record,field)==0?record:
            SetNumber(record,field,Remap(Proto.Number(record,field)));
        byte[] Encode(ulong id)=>Wire.UInt(1,id)[1..];
        byte[] Packed(byte[] value)
        {
            using var result=new MemoryStream();
            for(int offset=0;offset<value.Length;)
                result.Write(Encode(Remap(Proto.ReadUInt(value,ref offset))));
            return result.ToArray();
        }
        using var data=new MemoryStream();
        using var roots=new MemoryStream();
        foreach(var part in Proto.Records(section,501)) roots.Write(part);
        foreach(var row in rows)
        {
            ulong id=ids[Proto.Number(row,501)];
            var widget=Reference(Reference(row,501),504);
            widget=Wire.Edit(widget,503,Packed);
            widget=Wire.Edit(widget,502,c=>Wire.Edit(c,11,p=>Reference(p,501)));
            widget=Wire.Edit(widget,505,c=>Wire.Edit(c,503,property=>{
                property=Wire.Edit(property,504,key=>Wire.Num(key,2)==1 && Wire.Num(key,3)==8
                    ? Reference(key,4) : key);
                return Wire.Edit(property,73,container=>Reference(container,501));
            }));
            if(Wire.Num(row,504)==0) roots.Write(Encode(id));
            Proto.Blob(data,502,widget);
            imported.Add(id);
        }
        section=Wire.Edit(section,501,_=>null,roots.ToArray());
        return ReplaceSection(root,9,Wire.Join(section,data.ToArray()));
    }
}
