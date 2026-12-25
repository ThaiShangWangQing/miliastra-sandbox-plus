// dotnet run --project 测试/GraphMerge -c Release
// All inputs are synthetic in-memory GIL graph records.
using System.Buffers.Binary;
using System.Text;
using static Wire;

static byte[] Label(int field, string value) => Blob(field, Encoding.UTF8.GetBytes(value));
static byte[] Graph(string name, params byte[][] fields) =>
    Blob(1, Join(Blob(1, Join(UInt(2, 20000), UInt(5, 42))), Label(2, name), Join(fields)));
static byte[] Node(ulong id, params byte[][] fields) => Blob(3, Join(UInt(1, id), Join(fields)));
static byte[] Position(float x, float y, int firstField = 5)
{
    byte[] data = [(byte)(firstField * 8 + 5), 0, 0, 0, 0, (byte)(firstField * 8 + 13), 0, 0, 0, 0];
    BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(1), x);
    BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(6), y);
    return data;
}
static byte[] Note(string text, float x, float y) => Blob(5, Join(Label(1, text), Position(x, y, 2)));
static byte[] Pin(ulong index, ulong value, ulong kind = 3, ulong? target = null) =>
    Blob(4, Join(Blob(1, Join(UInt(1, kind), index == 0 ? [] : UInt(2, index))),
        Blob(2, Join(UInt(1, kind), UInt(2, index + 1))), Blob(3, UInt(1, value)),
        target == null ? [] : Blob(5, Join(UInt(1, target.Value), Blob(2, UInt(1, 4))))));
static byte[] Find(byte[] record, ulong id) =>
    Proto.Records(One(record, 1), 3).Single(n => Num(n, 1) == id);
static byte[] Pick(byte[] record, params int[] fields) =>
    Join(Raw(record).Where(p => fields.Contains(p.Field)).Select(p => p.Bytes).ToArray());
static void Equal(byte[] actual, byte[] expected, string label)
{
    if (!actual.AsSpan().SequenceEqual(expected)) throw new Exception("Mismatch: " + label);
}
int checks = 0;
void MergeBoth(byte[] before, byte[] left, byte[] right, Action<byte[]> check)
{
    foreach (var (current, proposed) in new[] { (left, right), (right, left) })
    {
        var merged = GraphMerge.Merge(before, current, proposed);
        check(merged);
        Equal(GraphMerge.Merge(before, merged, proposed), merged, "repeated save");
        checks++;
    }
}
void Conflict(byte[] before, byte[] left, byte[] right, params string[] detail)
{
    foreach (var (current, proposed) in new[] { (left, right), (right, left) })
    {
        try { _ = GraphMerge.Merge(before, current, proposed); }
        catch (GraphConflictException ex)
        {
            if (!ex.Message.Contains("20000/42") || !detail.All(ex.Message.Contains)) throw;
            checks++;
            continue;
        }
        throw new Exception("Expected conflict: " + string.Join(", ", detail));
    }
}

var empty = Graph("图");
var n1 = Node(1, Position(10, 20));
var n2 = Node(2, Position(30, 40));
var moved = Node(1, Position(50, 60));
var original = Graph("图", n1, n2);
var dragging = Graph("图", moved, n2);
var changed = Graph("新名", n1, Node(2, Pin(0, 4)), Note("注释", 5, 3));
MergeBoth(original, dragging, changed, r =>
{
    Equal(Find(r, 1), One(moved, 3), "moved node");
    Equal(Find(r, 2), Find(changed, 2), "edited node");
    Equal(Pick(One(r, 1), 2, 5), Pick(One(changed, 1), 2, 5), "name and comment");
});
MergeBoth(original, Graph("图", n1), Graph("图", moved, n2, Node(3)), r =>
{
    Equal(Find(r, 1), One(moved, 3), "edit and delete");
    Equal(Find(r, 3), UInt(1, 3), "add and delete");
    if (Proto.Records(One(r, 1), 3).Count() != 2) throw new Exception("Deleted node revived");
});
MergeBoth(empty, Graph("图", n1), Graph("图", n2), r =>
{
    Equal(Find(r, 1), One(n1, 3), "first addition");
    Equal(Find(r, 2), One(n2, 3), "second addition");
});
MergeBoth(empty, original, original, r => Equal(r, original, "same additions"));
MergeBoth(original, empty, empty, r => Equal(r, empty, "same deletions"));

static byte[] Single(params byte[][] fields) => Graph("图", Node(1, fields));
var pins = Single(Pin(0, 1), Pin(1, 2));
MergeBoth(pins, Single(Pin(0, 9), Pin(1, 2), Position(5, 9)),
    Single(Pin(1, 8), Pin(0, 1), Pin(0, 7, kind: 4), Label(7, "附注")), r =>
    {
        var node = Find(r, 1);
        Equal(Pick(node, 5, 6), Position(5, 9), "position");
        Equal(Pick(node, 7), Label(7, "附注"), "node comment");
        foreach (var expected in new[] { Pin(0, 9), Pin(1, 8), Pin(0, 7, kind: 4) })
            if (!Proto.Records(node, 4).Any(p => p.SequenceEqual(One(expected, 4)))) throw new Exception("Missing pin");
    });
MergeBoth(pins, Single(Pin(1, 2)), Single(Pin(0, 1), Pin(1, 8)),
    r => Equal(Pick(Find(r, 1), 4), Pin(1, 8), "remove and edit distinct slots"));
var firstDefinition = Blob(2, UInt(5, 7));
var otherDefinition = Blob(2, UInt(5, 9));
MergeBoth(Single(firstDefinition), Single(otherDefinition, Pin(0, 8)), Single(firstDefinition, Position(6, 9)),
    r => Equal(Pick(Find(r, 1), 2, 4), Join(otherDefinition, Pin(0, 8)), "definition and independent drag"));
Conflict(Single(firstDefinition), Single(otherDefinition), Single(firstDefinition, Pin(0, 8)), "节点 1", "定义", "引脚");

// Preserve unknown fields even when they are repeated or use a fixed wire type.
byte[] unknown = Join(UInt(110, 9), [121, 1, 2, 3, 4, 5, 6, 7, 8], UInt(110, 6));
static byte[] Wrap(byte[] extra, byte[] node) => Join(extra, Graph("图", extra, node));
MergeBoth(Wrap(unknown, Node(1, unknown)),
    Wrap(unknown, Node(1, unknown, Position(1, 2))),
    Wrap(unknown, Node(1, unknown, Pin(0, 9))), r =>
    {
        foreach (var msg in new[] { r, One(r, 1), Find(r, 1) })
            Equal(Pick(msg, 110, 15), unknown, "unknown fields");
    });
MergeBoth(original, Join(original, UInt(15, 88)), dragging, r =>
{
    Equal(Pick(r, 15), UInt(15, 88), "outer metadata");
    Equal(Find(r, 1), One(moved, 3), "inner change");
});

Conflict(original, Graph("图", n2), dragging, "节点 1", "删除");
Conflict(empty, Graph("图", n1), Graph("图", moved), "新增", "节点 1");
Conflict(original, Graph("甲", n1, n2), Graph("乙", n1, n2), "图名称");
Conflict(original, Graph("图", Node(1, Position(15, 20)), n2),
    Graph("图", Node(1, Position(10, 25)), n2), "节点 1", "位置");
Conflict(pins, Single(Pin(0, 4), Pin(1, 2)), Single(Pin(0, 8), Pin(1, 2)), "节点 1", "引脚 3/0");
Conflict(pins, Single(Pin(0, 4), Pin(1, 2)), Single(Pin(1, 2)), "引脚 3/0", "删除");
var first = Note("甲", 0, -5);
var second = Note("乙", 50, -5);
var third = Note("丙", 0, 15);
var rewrite = Note("新甲", 0, -5);
var updatedSecond = Note("新乙", 50, -5);
var notes = Graph("图", first, second);
void CheckNotes(byte[] graph, params byte[][] expected)
{
    var actual = Proto.Records(One(graph, 1), 5).ToArray();
    if (actual.Length != expected.Length || expected.Any(e => !actual.Any(v => v.SequenceEqual(One(e, 5)))))
        throw new Exception("Lost or duplicated free comment");
}
MergeBoth(notes, Graph("图", first, updatedSecond), Graph("图", second, rewrite),
    r => CheckNotes(r, rewrite, updatedSecond));
MergeBoth(Graph("图", first), notes, Graph("图", third, first), r => CheckNotes(r, first, second, third));
MergeBoth(notes, Graph("图", first, third), Graph("图", rewrite, second), r => CheckNotes(r, rewrite, third));
Conflict(empty, Graph("图", first), Graph("图", rewrite), "注释");
Conflict(notes, Graph("图", rewrite, second), Graph("图", second), "注释", "删除");
Conflict(notes, Graph("图", first, first), Graph("图", first, third), "注释", "重复");
Conflict(Graph("图", first), Graph("图", Note("甲", 20, -5)), Graph("图", Note("甲", 30, -5)), "注释", "移动");
Conflict(Graph("图", first), Graph("图", Note("甲", 20, -5)), empty, "注释", "删除");
Conflict(notes, Graph("图", first, third), Graph("图", second, third), "注释", "移动");
Conflict(empty, Graph("图", n1, n1), empty, "节点 1", "重复");
Conflict(empty, Single(Pin(0, 4), Pin(0, 8)), empty, "引脚 3/0", "重复");
Conflict(original, Graph("图", n1), Graph("图", Node(1, Pin(0, 7, target: 2)), n2),
    "节点 1", "引脚 3/0", "不存在的节点 2");
Conflict(original, Graph("图", Node(1, Pin(0, 7, target: 3)), n2), original, "不存在的节点 3");
Conflict(original, Blob(1, Blob(1, Join(UInt(2, 20000), UInt(5, 9)))), dragging, "标识");

// The editor can omit whole nodes, omit one slot, and normalize the visible
// pin's value (f3) and node version (f9) all in the same displayed graph.
static byte[] NativePin(ulong value) => Blob(4, Join(One(Pin(0, value), 4), UInt(91, 123)));
var hidden = Pin(7, 88);
var stored = Join(Graph("图", Node(1, NativePin(99), hidden, UInt(9, 4)), Node(88)), UInt(99, 15));
var visible = Single(Pin(0, 1), UInt(9, 3));
var edited = Single(Pin(0, 5), UInt(9, 3), Position(20, 30));
var applied = LevelEdits.MergeVisibleGraph(stored, visible, edited);
Equal(LevelEdits.MergeVisibleGraph(stored, visible, visible), stored, "initial echo");
Equal(Find(applied, 1), Join(UInt(1, 1), NativePin(5), hidden, UInt(9, 4), Position(20, 30)),
    "apply visible value, keep hidden slot, value metadata and stored version");
Equal(Find(applied, 88), UInt(1, 88), "keep hidden node");
Equal(Pick(applied, 99), UInt(99, 15), "keep outer metadata");
var reset = LevelEdits.MergeVisibleGraph(stored, visible, Single(UInt(9, 3)));
Equal(Pick(Find(reset, 1), 4), hidden, "reset only visible slot");
var projectedNewPin = LevelEdits.MergeVisibleGraph(stored, visible, Single(Pin(0, 1), Pin(1, 2), UInt(9, 3)));
Equal(Pick(Find(projectedNewPin, 1), 4), Join(NativePin(99), hidden, Pin(1, 2)), "add visible slot");
// Identical bytes from genuinely independent edits must still conflict.
Conflict(visible, stored, edited, "引脚 3/0");

// A save already in the TCP queue can still describe the pre-MCP canvas.
var pending = new PeerGraphEdits();
pending.Sent(LevelEdits.Key(original), original, changed);
var root = Blob(10, Blob(1, changed));
var request = Blob(1, Blob(2, dragging));
var saved = LevelEdits.SaveGraphs(root, request, pending: pending);
Equal(One(One(saved, 10), 1), GraphMerge.Merge(original, changed, dragging), "delayed WPF save");
Console.WriteLine($"PASS: {checks / 2} graph merge scenarios in both orders, WPF projection and delayed save");
