using System.Text;

// CN 7.3 ordinary slots 728012, 728031, 728034. Report missing or ambiguous
// source data separately from a confirmed rule violation.
internal static class Trial73
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static byte[]? Child(byte[] message, int tag) => Proto.Records(message, tag).SingleOrDefault();
    private static uint U(byte[]? message, int tag) => message == null ? 0 : checked((uint)Wire.Num(message, tag));
    private static string Name(byte[]? body) => body == null ? "" : Utf8.GetString(Child(body, 501) ?? []);
    private static void Row(List<ValidationRow> rows, int code, string status, string detail, uint? id = null, string? name = null)
        => rows.Add(new("playtest", status, code.ToString(), Rules73.Title(code), detail, id?.ToString(), name));

    private static ILookup<uint, byte[]> Structures(ILookup<int, byte[]> sections) =>
        sections[10].SelectMany(s => Proto.Records(s,6)).SelectMany(d => Proto.Records(d,1)).ToLookup(r => U(r,1));

    // Slot 737466 installs the final member type from f502, even if f1 disagrees.
    private static uint MemberType(byte[] member) => U(member,502);

    internal static void Notifications(ILookup<int,byte[]> sections,List<ValidationRow> rows)
    {
        var docs = sections[55].SelectMany(s => Proto.Records(s,1)).ToArray();
        if (docs.Length == 0) { Row(rows,7304,"info","存档中没有玩家通知模板，跳过 7301 和 7304。"); return; }
        var structs = Structures(sections);
        var missing=new List<string>();
        var bad=new List<string>();
        int count=0;
        foreach (var doc in docs)
        {
            uint id=U(doc,1);
            var body=Child(doc,2);
            var label=Name(body);
            if(body==null){Row(rows,7304,"unavailable","通知模板正文缺失。",id,label);continue;}
            // The structure reference is the type descriptor f3, not the category key f1.
            uint sid=U(Child(body,3),2);
            string prefix=string.IsNullOrWhiteSpace(label) ? id.ToString() : $"{label}（{id}）";
            if(sid==0){missing.Add(prefix);continue;}
            if(!structs.Contains(sid)){bad.Add($"{prefix} 引用的结构体 {sid} 不存在");continue;}
            if(structs[sid].Count()!=1){Row(rows,7301,"unavailable",$"结构体 {sid} 重复，无法核对成员。",id,label);continue;}
            var invalid=new List<string>();
            bool unknown=false;
            int ordinal=0;
            foreach(var member in Proto.Records(structs[sid].Single(),3))
            {
                ordinal++;
                var type=MemberType(member);
                if(type==0){unknown=true;continue;}
                // 493351 creates this seven-element set. 493374 tests membership.
                if(type is not (1 or 13 or 25 or 26 or 27 or 30 or 31))continue;
                invalid.Add($"第 {ordinal} 项 {Name(member)}（类型 {type}）");
            }
            if(invalid.Count>0)
                bad.Add($"{prefix} 的结构体 {sid} 包含 "+string.Join("、",invalid));
            else if(unknown)Row(rows,7301,"unavailable",$"结构体 {sid} 中存在未解析的成员类型。",id,label);
            else count++;
        }
        // 728012 accumulates two independent flags and emits each code at most once.
        if(missing.Count!=0)Row(rows,7304,"error","未选择结构体的模板有 "+string.Join("、",missing)+"。");
        if(bad.Count!=0)Row(rows,7301,"error",string.Join("。",bad)+"。");
        if(count==docs.Length)Row(rows,7301,"passed",$"{count} 个通知模板均有结构体，未命中 7.3 禁用类型集合。");
    }

    internal static void Mirrors(ILookup<int,byte[]> sections,List<ValidationRow> rows)
    {
        var docs=sections[54].SelectMany(s=>Proto.Records(s,1)).ToArray();
        if(docs.Length==0){Row(rows,7303,"info","存档中没有镜像存档模板，跳过 7302 和 7303。");return;}
        if(docs.Any(d=>U(d,1)==0) || docs.Select(d=>U(d,1)).Distinct().Count()!=docs.Length)
        { Row(rows,7303,"unavailable","模板编号缺失或重复，无法还原登记数量和启用顺序。");return; }
        // Native 728031 skips the report when count <= limit.
        Row(rows,7303,Rules73.MirrorTemplates>0 && docs.Length>Rules73.MirrorTemplates?"error":"passed",
            $"镜像模板 {docs.Length} 个，7.3 配置上限 {Rules73.MirrorTemplates}，严格超出才触发。");
        var active=new List<(uint Id,byte[] Data)>();
        foreach(var doc in docs)
        {
            var body=Child(doc,2);
            if(body==null){Row(rows,7302,"unavailable","模板正文不完整，无法确定启用状态。",U(doc,1));return;}
            if(U(body,1)!=0)active.Add((U(doc,1),body));
        }
        if(active.Count==0){Row(rows,7302,"info","没有启用的镜像模板。");return;}
        if(active.Count>1){Row(rows,7302,"unavailable","多个镜像模板同时启用，无法确定本体首先选用哪一个。");return;}
        var (id,data)=active.Single();
        var title=Name(data);
        void Unknown(string text) => Row(rows,7302,"unavailable",text,id,title);
        uint sid=U(Child(data,2),2);
        var structs=Structures(sections);
        if(sid==0 || structs[sid].Count()!=1){Unknown($"无法解析启用模板的结构体 {sid}。");return;}
        var master=structs[sid].Single();
        var members=Proto.Records(master,3).ToArray();
        if(U(master,2)!=3 || U(master,502)==2 || members.Length==0 || U(members[0],2)!=0 || U(members[0],503)!=1 || MemberType(members[0])!=3)
        { Unknown("镜像结构缺少可确认的 1 号整数主键，无法按原生分支计算用量。");return; }
        // 185102 -> 274495 starts with the Int32 cost. For the other members
        // the multiplier is the saved structure member f4, not a UI list count.
        ulong amount=TrialChipTemplateValidation.Int32Cost;
        foreach(var member in members.Skip(1))
        {
            if(U(member,2)!=0 || MemberType(member)!=26){Unknown("镜像主键之后存在非结构体列表或不可用的成员。");return;}
            var key=Child(member,1);
            uint nested=key==null?0:U(Child(key,2),2);
            if(nested==0 || structs[nested].Count()!=1 || U(structs[nested].Single(),2)!=2 || U(structs[nested].Single(),502)==2)
            {Unknown($"列表引用的局内存档结构体 {nested} 不可用。");return;}
            var structure=structs[nested].Single();
            if(Proto.Records(structure,3).Any(m=>!TrialChipTemplateValidation.KnownMemberType(Wire.Num(m,502))))
            {Unknown($"结构体 {nested} 含缺失或超出 7.3 已核对范围的成员类型。");return;}
            amount=checked(amount+(ulong)TrialChipTemplateValidation.StructureSize(structure)*U(member,4));
        }
        Row(rows,7302,amount>Rules73.MirrorBudget?"error":"passed",
            $"启用镜像模板按 7.3 结构计量表计算用量 {amount}，7.3 上限 {Rules73.MirrorBudget}。",id,title);
    }
}
