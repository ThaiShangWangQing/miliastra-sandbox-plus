internal sealed partial class LevelEdits
{
    // WPF serializes the entire definition table and all compound implementations in 1014,
    // even when only an unrelated graph changed. Track each peer's last actual view. A 1017
    // delta may still be in flight when that peer returns an earlier full snapshot.
    internal sealed class DefinitionSync
    {
        private readonly Dictionary<(int Field, string Key), byte[]> visible = new();

        private static string KeyFor(int field, byte[] row) => field switch
        {
            3 => DefinitionKey(row),
            4 => "category",
            6 => Convert.ToHexString(GraphHeader(row)),
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };

        // Seed even before the first 1014. Publishing a change is not acknowledgement,
        // so later deltas must only seed newly introduced keys.
        internal void Observe(IEnumerable<(ushort Command, byte[] Body)> packets)
        {
            foreach (var packet in packets.Where(p => p.Command == 1017))
            foreach (var group in Proto.Records(packet.Body, 1))
            {
                int field = Wire.Num(Wire.One(group, 1), 2) switch { 23 => 3, 26 => 4, 5 or 1 => 6, _ => 0 };
                if (field == 0) continue;
                int payload = field switch { 3 => 21, 4 => 22, _ => 20 };
                foreach (var doc in Proto.Records(group, 3))
                foreach (var wrapper in Proto.Records(doc, payload))
                {
                    var row = Wire.One(wrapper, 1);
                    if (field == 6 && Wire.Num(GraphHeader(row), 3) != 21002) continue;
                    visible.TryAdd((field, KeyFor(field, row)), row);
                }
            }
        }

        internal byte[] Save(byte[] root, byte[] request, bool signalsPending)
        {
            var section = Proto.Records(root, 10).SingleOrDefault() ?? [];
            using var delta = new MemoryStream();
            foreach (var (field, slot) in new[] { (3, 2), (4, 3), (6, 4) })
            {
                if (field == 3 && signalsPending) continue; // SaveSignals handles the atomic apply.
                Dictionary<string, byte[]>? stored = null;
                foreach (var wrapper in Proto.Records(request, field))
                {
                    var row = Wire.One(wrapper, 2);
                    var key = KeyFor(field, row);
                    if (visible.TryGetValue((field, key), out var previous))
                    {
                        if (previous.AsSpan().SequenceEqual(row)) continue;
                        stored ??= Proto.Records(section, slot).ToDictionary(r => KeyFor(field, r));
                        if (!stored.TryGetValue(key, out var current)) continue; // Deleted by MCP.
                        visible[(field, key)] = row;
                        if (current.AsSpan().SequenceEqual(row)) continue;
                        if (!previous.AsSpan().SequenceEqual(current))
                            row = field switch
                            {
                                6 => MergeVisibleGraph(current, previous, row),
                                3 => Wire.Edit(current, 1, inner =>
                                    Wire.MergeFields(inner, Wire.One(previous, 1), Wire.One(row, 1))),
                                _ => Wire.MergeFields(current, previous, row)
                            };
                    }
                    else visible.Add((field, key), row);
                    Proto.Blob(delta, field, Wire.Blob(2, row));
                }
            }
            return delta.Length == 0 ? root : SaveDefinitions(root, delta.ToArray(), signalsPending);
        }
    }
}
