using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// Each reader is serialized by its own pipe or TCP connection. Keep small
// receipts in memory. Once full, append subsequent replies to a private,
// delete-on-close file so a late retry cannot repeat an old write.
internal sealed class SessionReceiptStore(int maxEntries = 4096, int maxBytes = 4 * 1024 * 1024) : IDisposable
{
    private const int HeaderSize = 44;
    private readonly Dictionary<string,byte[]> memory = new(StringComparer.Ordinal);
    private readonly long[] offsets = new long[4096];
    private FileStream? spill;
    private int retained;

    internal int RetainedBytes => retained;
    internal int RetainedCount => memory.Count;

    internal byte[]? Read(string key)
    {
        if (memory.TryGetValue(key,out var value)) return value;
        if (spill==null) return null;
        var hash=SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var index=BinaryPrimitives.ReadUInt16LittleEndian(hash)%offsets.Length;
        long current=offsets[index];
        Span<byte> header=stackalloc byte[HeaderSize];
        while (current!=0)
        {
            spill.Position=current-1;
            spill.ReadExactly(header);
            if (header[12..].SequenceEqual(hash))
            {
                int length=BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
                var data=GC.AllocateUninitializedArray<byte>(length);
                spill.ReadExactly(data);
                return data;
            }
            current=BinaryPrimitives.ReadInt64LittleEndian(header);
        }
        return null;
    }

    internal void Put(string key,byte[] value)
    {
        int size=checked(2*key.Length+value.Length);
        bool replacing=memory.TryGetValue(key,out var previous);
        int before=previous==null ? 0 : 2*key.Length+previous.Length;
        if ((replacing || memory.Count<maxEntries) && size<=maxBytes-retained+before)
        {
            memory[key]=value;
            retained+=size-before;
            return;
        }
        spill??=new FileStream(Path.Combine(Path.GetTempPath(),Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096,
            FileOptions.DeleteOnClose | FileOptions.RandomAccess);
        Span<byte> header=stackalloc byte[HeaderSize];
        SHA256.HashData(Encoding.UTF8.GetBytes(key),header[12..]);
        var index=BinaryPrimitives.ReadUInt16LittleEndian(header[12..])%offsets.Length;
        BinaryPrimitives.WriteInt64LittleEndian(header,offsets[index]);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..],value.Length);
        long offset=spill.Seek(0,SeekOrigin.End);
        spill.Write(header);
        spill.Write(value);
        spill.Flush();
        offsets[index]=offset+1;
        if (replacing) { memory.Remove(key); retained-=before; }
    }

    public void Dispose()
    {
        spill?.Dispose();
        memory.Clear();
        retained=0;
    }
}

// A mutation adds its receipt before broadcasts can fail. The caller may still
// update uiSync and syncError. Freeze the finalized value before the next write.
internal sealed class McpReceiptStore : IDisposable
{
    private readonly SessionReceiptStore storage=new();
    private (string Key,string Hash,JsonObject Result)? pending;

    internal void Add(string id,(string Hash,JsonObject Result) item)
    {
        Flush();
        pending=(id,item.Hash,item.Result);
    }

    private void Flush()
    {
        if (pending is not {} entry) return;
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new {entry.Hash,entry.Result});
        storage.Put(entry.Key,bytes);
        pending=null;
    }

    internal bool TryGetValue(string id,out (string Hash,JsonObject Result) result)
    {
        // If disk space ran out, keep the last receipt and stop before a new
        // mutation. A retry of that exact ID remains replayable.
        if (pending is {} entry && entry.Key==id)
        {
            result=(entry.Hash,entry.Result);
            return true;
        }
        Flush();
        var bytes=storage.Read(id);
        if (bytes==null) {result=default;return false;}
        var data=JsonNode.Parse(bytes)!;
        result=(data["Hash"]!.GetValue<string>(),data["Result"]!.AsObject());
        return true;
    }

    public void Dispose()
    {
        pending=null;
        storage.Dispose();
    }
}
