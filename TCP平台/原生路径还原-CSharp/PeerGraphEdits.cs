using System.Diagnostics;
using Key = (ulong Family, ulong Id);

// Sending 1017 does not prove that a tab has consumed it. Keep the previous
// client projection until a real readback or a matching 1014 establishes it.
internal sealed class PeerGraphEdits
{
    private sealed record Pending(byte[] Before, byte[] Sent, byte[]? Applied = null, long AppliedAt = 0);
    private readonly Dictionary<Key,Pending> changes = new();

    internal void Remove(Key key) => changes.Remove(key);

    internal bool IsApplied(Key key,byte[] graph) =>
        changes.TryGetValue(key,out var change) && change.Applied!=null && graph.AsSpan().SequenceEqual(change.Applied);

    internal void Sent(Key key, byte[] previous, byte[] sent)
    {
        if (changes.TryGetValue(key,out var earlier)) previous=earlier.Applied ?? earlier.Before;
        changes[key]=new(previous,sent);
    }

    internal void Applied(Key key, byte[] inner, byte[] actual)
    {
        if (changes.TryGetValue(key,out var change) && Wire.One(change.Sent,1).AsSpan().SequenceEqual(inner))
            changes[key]=change with {Applied=Wire.Edit(change.Sent,1,_=>actual),AppliedAt=Stopwatch.GetTimestamp()};
    }

    internal byte[]? Baseline(Key key, long receivedAt) =>
        changes.TryGetValue(key,out var change)
            ? (receivedAt>change.AppliedAt ? change.Applied : null) ?? change.Before : null;

    internal bool NeedsMerge(Key key,long receivedAt) =>
        changes.TryGetValue(key,out var change) && (change.Applied==null || receivedAt<=change.AppliedAt);

    internal void Saved(Key key,byte[] incoming,long receivedAt)
    {
        if (!changes.TryGetValue(key,out var change)) return;
        if (change.Applied!=null && receivedAt<=change.AppliedAt) return;
        if (change.Applied!=null || incoming.AsSpan().SequenceEqual(change.Sent)) changes.Remove(key);
        else changes[key]=change with { Before=incoming };
    }
}
