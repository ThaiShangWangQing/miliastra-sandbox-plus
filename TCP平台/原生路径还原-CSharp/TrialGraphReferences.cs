using System.Globalization;
using System.Text;

internal static class TrialGraphReferences
{
    internal static void Check(IEnumerable<byte[]> sections, List<ValidationRow> rows)
    {
        var graphs = new List<byte[]>();
        var definitions = new HashSet<InstructionKey>();
        bool definitionsComplete = true;
        foreach (var section in sections)
        {
            graphs.AddRange(Proto.Records(section, 1));
            graphs.AddRange(Proto.Records(section, 4));
            foreach (var row in Proto.Records(section, 2))
            {
                try
                {
                    var header = Wire.One(Wire.One(row, 1), 4);
                    definitions.Add(InstructionKey.From(Wire.One(header, 1)));
                }
                catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or OverflowException)
                { definitionsComplete = false; }
            }
        }
        if (!definitionsComplete)
            rows.Add(new("playtest", "unavailable", "2000174", "本关自定义节点定义表不完整",
                "部分定义键无法解码；本次不对查无匹配的定义作缺失判定。"));

        int scanned = 0, edges = 0, custom = 0, issues = 0;
        foreach (var record in graphs)
        {
            string? graphId = null, graphName = null;
            try
            {
                var graph = Wire.One(record, 1);
                var graphKey = InstructionKey.From(Wire.One(graph, 1));
                graphId = graphKey.Id.ToString(CultureInfo.InvariantCulture);
                graphName = Proto.Records(graph, 2).LastOrDefault() is byte[] name ? Encoding.UTF8.GetString(name) : null;
                var nodes = Proto.Records(graph, 3).ToArray();
                var ids = new HashSet<ulong>();
                var ambiguousIds = new HashSet<ulong>();
                foreach (var node in nodes)
                {
                    ulong id = Wire.Num(node, 1);
                    if (!ids.Add(id)) ambiguousIds.Add(id);
                }
                if (ambiguousIds.Count != 0)
                    Report("LOCAL-NODE-ID", "节点编号重复", "图内存在多个使用同一编号的节点，引用该编号时无法唯一确定目标。");
                foreach (var node in nodes)
                {
                    ulong owner = Wire.Num(node, 1);
                    if (Proto.Records(node, 2).LastOrDefault() is byte[] instruction)
                    {
                        var key = InstructionKey.From(instruction);
                        if (key.Domain == 10001 && key.Type == 22001)
                        {
                            custom++;
                            if (definitionsComplete && !definitions.Contains(key))
                                Report("2000174", "自定义节点的定义在本关未找到",
                                    $"节点 {owner} 的定义键为 ({key.Domain}, {key.Family}, {key.Type}, {key.Variant}, {key.Id})。");
                        }
                    }
                    foreach (var pin in Proto.Records(node, 4))
                    {
                        var port = Proto.Records(pin, 1).LastOrDefault();
                        if (port == null || Wire.Num(port, 1) is not (2 or 3)) continue;
                        foreach (var link in Proto.Records(pin, 5))
                        {
                            edges++;
                            ulong target = Wire.Num(link, 1);
                            if (target == owner && !ambiguousIds.Contains(owner))
                                Report("2000170", "节点连接到自身", $"节点 {owner} 的连线指回同一节点。");
                            else if (!ids.Contains(target))
                                Report("2000180", "连线指向图内不存在的节点", $"节点 {owner} 的连线指向节点 {target}。");
                        }
                    }
                }
                scanned++;
                void Report(string code, string title, string message)
                {
                    rows.Add(new("playtest", "warning", code, title,
                        $"本地结构预检，图族 {graphKey.Family}。{message}", graphId, graphName,
                        graphKey.Family.ToString(CultureInfo.InvariantCulture)));
                    issues++;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or OverflowException)
            {
                rows.Add(new("playtest", "unavailable", "LOCAL-GRAPH-REF", "图引用检查未完成",
                    ex.Message, graphId, graphName));
            }
        }
        rows.Add(new("playtest", scanned > 0 && scanned == graphs.Count && definitionsComplete && issues == 0 ? "passed" : "info",
            "LOCAL-GRAPH-REF", "节点图连线及自定义定义",
            $"完整读取 {scanned}/{graphs.Count} 张图，检查 {edges} 条执行或数据连线、{custom} 次自定义定义引用，发现 {issues} 条结构预警。"));
    }
}
