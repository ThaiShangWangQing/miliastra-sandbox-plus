using System.Buffers.Binary;

// 7.3: request 1025.f5 -> session limits in 1025.f7/f8 -> unchanged 1026 archives.
// A report belongs to the account. The current level supplies both client thresholds.
internal readonly record struct LoadLimits(int? Grade, string Source)
{
    // Slots 263685 and 750762. The two columns are independent floats in the table.
    private (float Compute, float Memory)? Pair => Grade switch
    {
        0 => (4000f, 4000f),
        1 => (2000f, 2000f),
        2 => (1000f, 1000f),
        _ => null
    };

    internal static LoadLimits Read(byte[] gil)
    {
        try
        {
            var root = Snapshot.ReadRoot(gil);
            // Merge repeated occurrences of the same singular protobuf submessage.
            // In a present options message, an omitted f15 represents enum zero (High).
            int present = 0;
            ulong? grade = null;
            var configs = Proto.Records(root, 11).ToArray();
            // New process, no f11 to load. Slot 750753 initializes both limits to 1000.
            if (configs.Length == 0) return new(2, "new-session");
            foreach (var config in configs)
            foreach (var part in Proto.Fields(config))
            {
                if (part.Field is >= 1 and <= 5 && part.Body != null) present |= 1 << part.Field;
                if (part.Field != 1 || part.Body is not { } options) continue;
                foreach (var (tag, raw) in Wire.Raw(options))
                {
                    if (tag != 15) continue;
                    int pos = 0;
                    if (Proto.ReadUInt(raw, ref pos) != 120)
                        return new(null, "invalid-wire-type");
                    grade = Proto.ReadUInt(raw, ref pos);
                }
            }
            // Slot 239149 only copies the saved grade for a complete f1..5 config.
            // The default factory invokes slot 457446, which resets the grade to Low.
            if (present != 0x3e) return new(2, "native-reset");
            if (!grade.HasValue) return new(0, "protobuf-default");
            return grade <= 2 ? new((int)grade.Value, "gil.f11.f1.f15") : new(null, "unsupported-grade");
        }
        catch (Exception e) when (e is InvalidDataException or OverflowException)
        {
            return new(null, "invalid-config");
        }
    }

    internal byte[] Control()
    {
        if (Pair is not { } limits) return [];
        var data = new byte[10];
        data[0] = (7 << 3) | 5;
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(1), limits.Compute);
        data[5] = (8 << 3) | 5;
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(6), limits.Memory);
        return data;
    }

    internal object Describe() => new
    {
        scope = "current-level", source = Source, grade = Grade,
        clientCompute = Pair?.Compute, clientMemory = Pair?.Memory,
        // 750855 classifies new samples at 60%, 100% and 150%. Never relabel old samples.
        clientComputeWarning = Pair?.Compute * 0.6f, clientMemoryWarning = Pair?.Memory * 0.6f,
        clientComputeOver = Pair?.Compute * 1.5f, clientMemoryOver = Pair?.Memory * 1.5f
    };
}
