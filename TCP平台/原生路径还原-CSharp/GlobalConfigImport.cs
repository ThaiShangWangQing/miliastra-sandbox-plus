internal sealed partial class LevelEdits
{
    private static byte[] ImportConfig(byte[] root,byte[] doc)
    {
        var key=Wire.One(doc,1);
        if((Wire.Num(key,1),Wire.Num(key,2),Wire.Num(key,3),Wire.Num(key,4))!=(0UL,27UL,0UL,0x40000001UL))
            throw new InvalidDataException("Invalid LevelConfig singleton");
        var settings=ImportRow(doc,34);
        // The full-config branch in 345592 passes all ten typed subobjects to
        // 403040. GIA f34.f1 and GIL section 11 use the same CNLFDEHLDJP schema.
        var parts=Wire.Raw(settings).ToArray();
        if(parts.Length!=10 || parts.Any(p=>p.Field<1 || p.Field>10 || (p.Bytes[0]&7)!=2) ||
            parts.Select(p=>p.Field).Distinct().Count()!=10)
            throw new InvalidDataException("Incomplete LevelConfig requires the native default-config branch");
        static HashSet<ulong> Factions(byte[] config)=>Proto.Records(config,2).SelectMany(r=>Proto.Records(r,1))
            .Select(r=>Wire.Num(r,2)).ToHashSet();
        var previous=Proto.Records(root,11).SingleOrDefault()??[];
        var removed=Factions(previous);
        removed.ExceptWith(Factions(settings));
        if(removed.Count!=0)
            throw new InvalidDataException($"LevelConfig requires faction-removal transactions for {string.Join(", ",removed.Order())}");
        // The source points embedded in the config belong to the aggregate
        // configuration, independently of the standalone DummyPoint records.
        var ids=new HashSet<ulong>();
        foreach(var point in Proto.Records(Wire.One(settings,5),1))
            if(!ids.Add(Proto.Number(point,1))) throw new InvalidDataException("Duplicate LevelConfig point ID");
        return ReplaceSection(root,11,settings);
    }

    internal static byte[] RemapConfigScript(byte[] root,Dictionary<ulong,ulong> scriptIds)
    {
        if(scriptIds.Count==0) return root;
        // 345597 resolves runtime +0x7c with resource kind 30. Converter 403579
        // reads this from FDCHMEBNIGN +0x5c (195001, protobuf tag 224).
        return Wire.Edit(root,11,config=>Wire.Edit(config,1,options=>
            scriptIds.TryGetValue(Wire.Num(options,28),out var id)?SetNumber(options,28,id):options));
    }
}
