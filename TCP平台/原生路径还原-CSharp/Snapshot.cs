using System.Buffers.Binary;
using System.Text;

// Small wire reader. Resource records are copied verbatim so unknown fields survive.
internal static class Proto
{
    internal static ulong ReadUInt(byte[] bytes, ref int offset)
    {
        ulong result = 0;
        for (int shift = 0; shift <= 63 && offset < bytes.Length; shift += 7)
        {
            byte value = bytes[offset++];
            if (shift == 63 && value > 1) throw new InvalidDataException("Varint overflow");
            result |= (ulong)(value & 127) << shift;
            if (value < 128) return result;
        }
        throw new InvalidDataException("Invalid varint");
    }

    internal static IEnumerable<(int Field, ulong Number, byte[]? Body)> Fields(byte[] bytes)
    {
        int offset = 0;
        while (offset < bytes.Length)
        {
            ulong tag = ReadUInt(bytes, ref offset);
            if (tag > uint.MaxValue) throw new InvalidDataException("Field number overflow");
            int field = (int)(tag >> 3);
            if (field == 0) throw new InvalidDataException("Field zero");
            int wire = (int)(tag & 7);
            if (wire == 0)
            {
                yield return (field, ReadUInt(bytes, ref offset), null);
                continue;
            }
            int length = wire switch { 2 => checked((int)ReadUInt(bytes, ref offset)), 1 => 8, 5 => 4,
                _ => throw new InvalidDataException("Unsupported wire type") };
            if (length > bytes.Length - offset) throw new InvalidDataException("Incomplete field");
            if (wire == 2) yield return (field, 0, bytes.AsSpan(offset, length).ToArray());
            offset += length;
        }
    }

    internal static IEnumerable<byte[]> Records(byte[] bytes, int field) =>
        Fields(bytes).Where(f => f.Field == field && f.Body != null).Select(f => f.Body!);
    internal static ulong Number(byte[] bytes, int field) =>
        Fields(bytes).Single(f => f.Field == field && f.Body == null).Number;

    private static void Varint(Stream stream, ulong value)
    {
        while (value >= 128)
        {
            stream.WriteByte((byte)(128 | (value & 127)));
            value >>= 7;
        }
        stream.WriteByte((byte)value);
    }
    internal static void UInt(Stream stream, int field, ulong value)
    {
        Varint(stream, (ulong)field << 3);
        Varint(stream, value);
    }
    internal static void Blob(Stream stream, int field, byte[] bytes)
    {
        Varint(stream, ((ulong)field << 3) | 2);
        Varint(stream, (ulong)bytes.Length);
        stream.Write(bytes);
    }
    internal static void Text(Stream stream, int field, string text) =>
        Blob(stream, field, Encoding.UTF8.GetBytes(text));
}

internal static class Snapshot
{
    internal static bool PublishesConfigPrefab(ulong type) =>
        type is 1 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 22 or 32;
    private static readonly byte[] BaseCatalog=LoadCatalog();
    private static byte[] LoadCatalog()
    {
        // 目录数据（BaseCatalog.pb）属游戏导出产物，仓库默认不随源码发布；缺失时保持空目录，
        // 让内容校验降级而不是在静态初始化阶段崩溃。
        using var input=typeof(Snapshot).Assembly.GetManifestResourceStream("BaseCatalog.pb");
        if (input==null)return [];
        using var buffer=new MemoryStream();
        input.CopyTo(buffer);
        return buffer.ToArray();
    }
    private sealed class Group(uint kind, uint subtype)
    {
        private readonly MemoryStream keys = new(), documents = new();
        private byte[] TypeKey()
        {
            using var s = new MemoryStream();
            Proto.UInt(s, 2, kind);
            if (subtype != 0) Proto.UInt(s, 3, subtype);
            return s.ToArray();
        }
        internal void Add(ulong id, int field, byte[] record)
        {
            using var payload = new MemoryStream(); Proto.Blob(payload, 1, record);
            AddDocument(id, field, payload.ToArray());
        }
        internal void AddDocument(ulong id, int field, byte[] payload)
        {
            using var key = new MemoryStream(); key.Write(TypeKey()); Proto.UInt(key, 4, id);
            using var doc = new MemoryStream(); Proto.Blob(doc, 1, key.ToArray());
            Proto.Blob(doc, field, payload);
            Proto.Blob(keys, 2, key.ToArray()); Proto.Blob(documents, 3, doc.ToArray());
        }
        internal void Emit(Stream outer)
        {
            using var group = new MemoryStream(); Proto.Blob(group, 1, TypeKey());
            keys.WriteTo(group); documents.WriteTo(group); Proto.Blob(outer, 1, group.ToArray());
        }
    }

    internal static byte[] ReadRoot(byte[] gil)
    {
        if (gil.Length < 24 || BinaryPrimitives.ReadUInt32BigEndian(gil.AsSpan(16)) != gil.Length-24)
            throw new InvalidDataException("Invalid GIL length");
        return gil[20..^4];
    }

    internal static List<(ushort Command, byte[] Body)> Load(string input,byte[] gil)
    {
        var file = new FileInfo(input);
        var fields = Proto.Fields(ReadRoot(gil)).ToArray();
        var sections = fields.Where(f => f.Field is 4 or 5 or 6 or 9 or 10 or 11 or 15 or 16 or 18 or 20 or 30 or 50 && f.Body != null)
            .ToDictionary(f => f.Field, f => f.Body!);
        var result = new List<(ushort,byte[])>();
        var directory = file.Directory!;
        var levelId = fields.FirstOrDefault(f => f.Field == 1 && f.Body is null).Number;
        if (levelId == 0)
        {
            if (!uint.TryParse(Path.GetFileNameWithoutExtension(file.Name), out var legacyId))
                throw new InvalidDataException("This save omits its level ID and requires the original numeric filename.");
            levelId = legacyId;
        }
        var uid = fields.FirstOrDefault(f => f.Field == 39 && f.Body is null).Number;
        var saveRoot = directory;
        while (saveRoot != null && saveRoot.Name != "Beyond_Local_Save_Level")
            saveRoot = saveRoot.Parent;
        var account = saveRoot?.Parent ?? directory;
        if (saveRoot != null && uint.TryParse(account.Name, out uint owner)) uid = owner;
        var level = directory;
        using var ctx = new MemoryStream();
        Proto.UInt(ctx,1,1); Proto.UInt(ctx,2,levelId);
        Proto.Text(ctx,3,Path.Combine((account.Parent ?? account).FullName,"Beyond_Local_Export").Replace('\\','/'));
        Proto.UInt(ctx,4,uid); Proto.Text(ctx,5,"cn_gf01");
        Proto.Text(ctx,10,Path.Combine(level.FullName,"external_lua_file").Replace('\\','/'));
        Proto.Text(ctx,11,Path.Combine(account.FullName,"Beyond_Debug_Log").Replace('\\','/'));
        Context73.Append(ctx, levelId, uid != 0 && saveRoot?.Parent != null
            ? Path.Combine(account.FullName, "Beyond_Performance_Report") : null);
        using var envelope = new MemoryStream(); Proto.Blob(envelope,1,ctx.ToArray());
        envelope.Write(BaseCatalog);
        result.Add((1022,envelope.ToArray()));
        var trees=Proto.Records(sections.GetValueOrDefault(6,[]),1).ToList();
        if(!trees.Any(t=>Wire.Num(t,1)==2))
        {
            var entities=Wire.Join(Wire.Blob(1,"实体"u8.ToArray()),Wire.UInt(3,3));
            var top=Wire.Join(Wire.Blob(1,"root"u8.ToArray()),Wire.UInt(3,1),Wire.Blob(4,entities));
            var other=Wire.Join(Wire.Blob(1,"未分类页签"u8.ToArray()),Wire.UInt(3,2));
            trees.Add(Wire.Join(Wire.UInt(1,2),Wire.Blob(2,top),Wire.Blob(3,other)));
        }
        foreach (var tree in trees)
        {
            using var msg = new MemoryStream(); Proto.Blob(msg,1,tree); Proto.UInt(msg,2,5);
            result.Add((1010,msg.ToArray()));
        }
        var groups = new Dictionary<(uint,uint),Group>();
        Group Get(uint kind,uint sub=0)
        {
            if (!groups.TryGetValue((kind,sub),out var group))
                groups[(kind,sub)] = group = new Group(kind,sub);
            return group;
        }
        var prefabs=Proto.Records(sections.GetValueOrDefault(4, []),1).ToDictionary(p=>Proto.Number(p,1));
        foreach(var (id,document) in MountedObject.Official)
            if(!prefabs.ContainsKey(id)) Get(1,1).AddDocument(id,11,document);
        foreach (var prefab in prefabs.Values)
            Get(1, 1).AddDocument(Proto.Number(prefab, 1), 11, MountedObject.Document(prefab));
        byte[] graphSection = sections.GetValueOrDefault(10,[]);
        IEnumerable<byte[]> Rows(int section,int field=1)=>Proto.Records(sections.GetValueOrDefault(section,[]),field);
        foreach(int section in new[]{5,20})
        foreach(var instance in Rows(section))
            Get(1,2).AddDocument(Proto.Number(instance,1),12,MountedObject.Instance(instance,section==20,prefabs));
        foreach(var widget in Rows(9,502)) Get(1,8).Add(Proto.Number(widget,501),17,widget);
        foreach(var camera in Rows(18)) Get(25).Add(Proto.Number(camera,1),19,camera);
        foreach(var tag in Rows(30)) Get(1,23).Add(Proto.Number(tag,1),27,tag);
        if(sections.TryGetValue(11,out var settings))
        {
            Get(27).Add(0x40000001,23,settings);
            foreach(var point in Rows(11,5).SelectMany(s=>Proto.Records(s,1)))
                if(Wire.Num(point,1)!=0) Get(1,9).Add(Wire.Num(point,1),15,point);
        }
        foreach(var category in Rows(10,3)) Get(26).Add(0x40000001,22,category);
        foreach(var templates in Rows(10,6))
        {
            var copies=Proto.Records(templates,2).ToLookup(t=>Proto.Number(t,1));
            foreach(var template in Proto.Records(templates,1))
            {
                ulong id=Proto.Number(template,1);
                var payload=Wire.Blob(1,template);
                foreach(var copy in copies[id]) payload=Wire.Join(payload,Wire.Blob(2,copy));
                if(Wire.Num(template,502)!=0) payload=Wire.Join(payload,Wire.UInt(3,Wire.Num(template,502)));
                Get(1,15).AddDocument(id,25,payload);
            }
        }
        var assetTypes=Rows(15).ToDictionary(r=>Proto.Number(r,1),r=>Wire.Num(r,2));
        foreach(var asset in Rows(15))
            if(PublishesConfigPrefab(Wire.Num(asset,2)))
                Get(1,3).Add(Proto.Number(asset,1),14,asset);
        foreach(var asset in Rows(16))
            if(assetTypes.GetValueOrDefault(Wire.Num(asset,2)) is 1 or 6 or 9 or 10 or 32)
                Get(1,4).Add(Proto.Number(asset,1),16,asset);
        foreach (var definition in Proto.Records(graphSection,2))
        {
            var id=Wire.One(Wire.One(Wire.One(definition,1),4),1);
            Get(23).Add(Proto.Number(id,5),21,definition);
        }
        foreach (var graph in Proto.Records(graphSection,1).Concat(Proto.Records(graphSection,4)))
        {
            byte[] key = Proto.Records(Proto.Records(graph,1).Single(),1).Single();
            Group? group = Proto.Number(key,2) switch {
                20000 or 20003 or 20005 => Get(5),
                20001 or 20002 or 20006 or 20007 or 20008 or 20009 => Get(1,3), _ => null };
            group?.Add(Proto.Number(key,5),20,graph);
        }
        foreach (var script in Proto.Records(sections.GetValueOrDefault(50,[]),1))
            Get(30).Add(Proto.Number(script,1),30,script);
        // 7.3 uses the same a6uQSQlrCbf1iThqOC8 record in GIL 55.1 and in
        // 1017's document 31.1. Preserve the entire record including unknown fields.
        foreach (var table in fields.Where(f => f.Field == 55 && f.Body != null))
        foreach (var item in Proto.Records(table.Body!, 1))
            Get(1,36).Add(Proto.Number(item,1),31,item);
        foreach (var signal in Proto.Records(graphSection,5).DefaultIfEmpty(Array.Empty<byte>())) Get(300,1).Add(0x40000001,24,signal);
        if (groups.Count > 0)
        {
            using var snapshot = new MemoryStream();
            foreach (var group in groups.Values) group.Emit(snapshot);
            using var flags = new MemoryStream(); Proto.UInt(flags,3,1);
            Proto.Blob(snapshot,2,flags.ToArray()); result.Add((1017,snapshot.ToArray()));
        }
        // Also runs before replacing a GIL in CommitLocked and backup restore.
        foreach (var (command, body) in result) EditorWire.Check(command, body);
        return result;
    }
}
