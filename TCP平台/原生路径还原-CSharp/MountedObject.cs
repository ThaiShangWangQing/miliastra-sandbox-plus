using System.Reflection;

internal static class MountedObject
{
    private static readonly Dictionary<ulong, (uint Kind, uint Model, string Icon)> Catalog = LoadCatalog();
    internal static readonly IReadOnlyDictionary<ulong,byte[]> Official=LoadOfficial();

    private static Dictionary<ulong,byte[]> LoadOfficial()
    {
        // 官方对象库来自游戏导出；仓库未附带时返回空表，导入相关功能给出“找不到对象”而不是启动崩溃。
        using var input=typeof(MountedObject).Assembly.GetManifestResourceStream("OfficialObjects.pb");
        if(input==null)return [];
        using var data=new MemoryStream(); input.CopyTo(data);
        var result=new Dictionary<ulong,byte[]>();
        foreach(var entry in Proto.Records(data.ToArray(),1))
        {
            var runtime=Wire.One(entry,1);
            ulong id=Proto.Number(runtime,1);
            var metadata=Wire.Edit(entry,1,_=>null);
            metadata=Wire.Join(Wire.UInt(1,id),metadata,Wire.UInt(4,1),Wire.UInt(5,Proto.Number(Wire.One(runtime,2),1)));
            var identity=Wire.Join(Wire.UInt(1,id),Wire.UInt(2,id),Wire.UInt(10,1));
            result.Add(id,Wire.Join(Wire.Blob(1,identity),Wire.Blob(2,runtime),Wire.Blob(3,metadata)));
        }
        return result;
    }

    private static Dictionary<ulong, (uint, uint, string)> LoadCatalog()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("EntityCatalog.tsv");
        var result = new Dictionary<ulong, (uint, uint, string)>();
        if (stream == null) return result;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            var columns = line.Split('\t');
            result.Add(ulong.Parse(columns[0]), (uint.Parse(columns[1]), uint.Parse(columns[2]), columns[3]));
        }
        return result;
    }

    private static ulong Value(byte[] message, int field) =>
        Proto.Fields(message).FirstOrDefault(x => x.Field == field && x.Body is null).Number;

    private static void Optional(Stream stream, int field, ulong value)
    {
        if (value != 0) Proto.UInt(stream, field, value);
    }

    private static byte[] Component(byte[] record, int collection, ulong type, int payload) =>
        Proto.Records(record, collection).Where(c => Value(c, 1) == type)
            .SelectMany(c => Proto.Records(c, payload)).FirstOrDefault() ?? [];

    // The save carries the graph family in ref.f501. The runtime attachment
    // document projects the reference to its kind and resource identifier.
    private static byte[] GraphAttachments(byte[] source)
    {
        using var list = new MemoryStream();
        foreach (var attachment in Proto.Records(source, 1))
        {
            using var entry = new MemoryStream();
            foreach (var reference in Proto.Records(attachment, 1))
            {
                using var target = new MemoryStream();
                Optional(target, 1, Value(reference, 1));
                Optional(target, 2, Value(reference, 2));
                Proto.Blob(entry, 1, target.ToArray());
            }
            Proto.Blob(list, 1, entry.ToArray());
        }
        using var component = new MemoryStream();
        Proto.UInt(component, 1, 3);
        Proto.Blob(component, 13, list.ToArray());
        return component.ToArray();
    }

    internal static byte[] Document(byte[] record)
    {
        ulong id = Proto.Number(record, 1);
        Catalog.TryGetValue(Value(record, 2), out var template);
        byte[] naming = Component(record, 6, 1, 11);
        ulong team = Value(Component(record, 7, 6, 16), 1);
        ulong group = Value(record, 9);
        using var metadata = new MemoryStream();
        Proto.UInt(metadata, 1, id);
        foreach (var name in Proto.Records(naming, 1)) Proto.Blob(metadata, 2, name);
        if (!string.IsNullOrEmpty(template.Icon)) Proto.Text(metadata, 3, template.Icon);
        Optional(metadata, 5, template.Kind);
        Optional(metadata, 6, Value(naming, 2));
        Optional(metadata, 7, team);
        Optional(metadata, 8, group);

        using var properties = new MemoryStream();
        Optional(properties, 1, template.Kind);
        foreach(var property in Proto.Records(record,8))
            if(Value(property,1) is 3 or 14 or 20 or 22 or 32 or 33 or 34 or 40 or 42)
                Proto.Blob(properties,2,property);
        foreach (var component in Proto.Records(record, 7))
            if (Value(component, 1) == 3)
            {
                foreach (var links in Proto.Records(component, 13))
                    Proto.Blob(properties, 3, GraphAttachments(links));
            }
            else if(Value(component,1) is 2 or 4 or 5 or 6 or 15 or 17 or 19 or 20 or 21 or 22 or 23)
                Proto.Blob(properties,3,component);
        Optional(properties, 4, group);
        if (template.Kind is 1402 or 1405)
        {
            ulong modelId = Value(Component(record, 6, 22, 31), 1);
            if (modelId == 0) modelId = template.Model;
            if (modelId != 0)
            {
                using var model = new MemoryStream();
                Proto.UInt(model, 1, modelId);
                using var typeProperties = new MemoryStream();
                Proto.Blob(typeProperties, 1, model.ToArray());
                Proto.Blob(properties, template.Kind == 1402 ? 22 : 25, typeProperties.ToArray());
            }
        }
        using var runtime = new MemoryStream();
        Proto.UInt(runtime, 1, id);
        Proto.Blob(runtime, 2, properties.ToArray());

        using var document = new MemoryStream();
        Proto.Blob(document, 1, record);
        Proto.Blob(document, 2, runtime.ToArray());
        Proto.Blob(document, 3, metadata.ToArray());
        return document.ToArray();
    }

    internal static byte[] Instance(byte[] record,bool staged,IReadOnlyDictionary<ulong,byte[]> prefabs)
    {
        ulong id=Proto.Number(record,1), baseId=Value(record,8);
        var prefab=Wire.One(record,2);
        var reference=Wire.UInt(2,Proto.Number(prefab,1));
        if(Value(prefab,2)==0) reference=Wire.Join(Wire.UInt(1,1),reference);
        var identity=Wire.UInt(1,id);
        var raw=Wire.Join(identity,Wire.Blob(2,prefab));
        var runtime=Wire.Join(identity,Wire.Blob(2,reference));
        using var meta=new MemoryStream();
        meta.Write(identity);
        foreach(var component in Proto.Records(record,5).Where(c=>Value(c,1)==1))
        {
            raw=Wire.Join(raw,Wire.Blob(5,component));
            foreach(var name in Proto.Records(Wire.One(component,11),1)) Proto.Blob(meta,2,name);
        }
        if(baseId!=0) raw=Wire.Join(raw,Wire.UInt(8,baseId));
        var inherited=prefabs.TryGetValue(Proto.Number(prefab,1),out var resource)
            ? Component(resource,7,3,13) : [];
        foreach(var component in Proto.Records(record,6).Where(c=>Value(c,1)==3))
        foreach(var links in Proto.Records(component,13))
        {
            if(links.AsSpan().SequenceEqual(inherited) || !Proto.Records(links,1).Any(e=>Proto.Records(e,1).Any())) continue;
            runtime=Wire.Join(runtime,Wire.Blob(12,GraphAttachments(links)));
            foreach(var entry in Proto.Records(links,1))
                if(Proto.Records(entry,1).Any()) Proto.Blob(meta,3,Wire.Blob(1,[]));
        }
        if(staged) Proto.UInt(meta,4,2);
        if(Catalog.TryGetValue(baseId,out var template))
        {
            Optional(meta,8,template.Kind);
            if(!string.IsNullOrEmpty(template.Icon)) Proto.Text(meta,9,template.Icon);
        }
        Optional(meta,10,Value(Component(record,5,1,11),2));
        Optional(meta,11,Value(Component(record,6,6,16),1));
        if(staged) Proto.UInt(meta,12,1);
        return Wire.Join(Wire.Blob(1,raw),Wire.Blob(2,runtime),Wire.Blob(3,meta.ToArray()));
    }
}
