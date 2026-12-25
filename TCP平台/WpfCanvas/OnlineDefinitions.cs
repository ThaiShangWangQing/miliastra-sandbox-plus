using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using static EditorCommands;

// CN 7.3.0.49816948. Keep edits in the native manager on its Dispatcher.
// A successful Apply call only submits the WPF edit. It is not a GIL receipt.
internal static class OnlineDefinitions
{
    private static string SignalPanel => EditorProfile.Get("onlineSignalPanel");
    private static readonly string[] Types =
    [
        "", "entity", "guid", "int", "bool", "float", "string", "guidList", "intList",
        "boolList", "floatList", "stringList", "vector3", "entityList", "", "vector3List",
        "", "", "", "", "config", "prefab", "configList", "prefabList"
    ];
    private sealed record Parameter(string Name, uint Type);

    internal static bool Handles(string action) => action is
        "signal.create" or "signal.edit" or "signal.rename" or "signal.delete" or
        "compound.create" or "compound.edit" or "compound.delete" or "compound.extract";

    private static object Field(object model, string field) =>
        model.GetType().GetField(field, Instance)?.GetValue(model)
        ?? throw new InvalidOperationException($"原生信号管理器尚未加载 {field}");

    private static object[] Values(object model, string getter)
    {
        object list = Call(model, getter) ?? throw new InvalidOperationException("原生列表尚未就绪");
        var at = list.GetType().GetProperty("Item", Instance)
            ?? throw new MissingMemberException(list.GetType().Name, "Item");
        return Enumerable.Range(0, (int)Property(list, "Count")).Select(i => at.GetValue(list, [i])!).ToArray();
    }
    private static object[] Rows(object table) => Values(table, EditorProfile.Get("onlineSignalRows"));
    private static object[] Pins(object row) => Values(row, EditorProfile.Get("onlineSignalParameters"));
    private static string Name(object row) => (string)Property(Call(row, EditorProfile.Get("onlineSignalName"))!, "Value");
    private static Parameter Read(object pin) => new((string)Property(Property(pin, "paramName"), "Value"),
        (uint)Property(Property(pin, "serverParamType"), "Value"));
    private static string Label(JsonElement args, string key)
    {
        string? name = Text(args, key);
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
            throw new ArgumentException("名称不能为空或包含控制字符");
        return name;
    }

    private static Parameter[] Parse(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 10)
            throw new ArgumentException("信号参数应为长度不超过 10 的数组");
        var names = new HashSet<string>(StringComparer.Ordinal);
        return array.EnumerateArray().Select(pin =>
        {
            var name = Label(pin, "name");
            if (!names.Add(name)) throw new ArgumentException("信号参数重名：" + name);
            string value = pin.GetProperty("type").ToString();
            int code = Array.IndexOf(Types, value);
            if (code < 0 && !int.TryParse(value, out code) || code <= 0 || code >= Types.Length || Types[code] == "")
                throw new ArgumentException("不支持的信号参数类型：" + value);
            return new Parameter(name, (uint)code);
        }).ToArray();
    }

    private static object? VisiblePanel() => Application.Current.Windows.Cast<Window>()
        .Where(w => w.IsVisible && w.IsEnabled).SelectMany(GraphPicture.Children<FrameworkElement>)
        .Where(e => e.IsVisible).Select(e => e.DataContext).Where(vm => vm?.GetType().FullName == SignalPanel)
        .Distinct(ReferenceEqualityComparer.Instance).SingleOrDefault();

    private static void Check(string session)
    {
        if (OnlineSession.Read()?.Token != session) throw new InvalidOperationException("当前关卡会话已改变，请重新查询");
        if (ComponentDispatcher.IsThreadModal || Mouse.Captured != null ||
            Keyboard.FocusedElement is TextBoxBase or System.Windows.Controls.PasswordBox)
            throw new InvalidOperationException("请先完成正在进行的输入、拖动或弹窗操作");
    }

    private static async Task<object> Open(string session, CancellationToken token)
    {
        if (VisiblePanel() is {} found) return found;
        await EditorCommands.Invoke("ui.open", JsonSerializer.SerializeToElement(new {resource="signals"}), token);
        for (int i = 0; i < 60; i++)
        {
            await Task.Delay(100, token);
            Check(session);
            if (VisiblePanel() is {} panel && panel.GetType().GetField(EditorProfile.Get("onlineSignalTable"), Instance)?.GetValue(panel) != null)
                return panel;
        }
        throw new InvalidOperationException("当前模式无法打开服务器信号管理器，或面板未就绪");
    }

    private static void SetParameters(object row, Parameter[] original, Parameter[] target)
    {
        // Preserve the identity of unchanged pins. Rename through the WPF validators;
        // reject an ambiguous swap before mutating the table.
        var pins = Pins(row);
        for (int i = pins.Length - 1; i >= target.Length; --i)
            if (Call(pins[i], EditorProfile.Get("onlineSignalRemoveParameter")) is not true)
                throw new InvalidOperationException("原生模型拒绝移除信号参数");
        for (int i = 0; i < target.Length; i++)
        {
            object pin;
            if (i >= original.Length)
            {
                if (Call(row, EditorProfile.Get("onlineSignalAddParameter"), target[i].Type, 1) is not true)
                    throw new InvalidOperationException("原生模型拒绝添加信号参数");
                pin = Pins(row)[i];
            }
            else
            {
                pin = pins[i];
                if (original[i].Type != target[i].Type) Call(pin, EditorProfile.Get("onlineSignalSetType"), target[i].Type);
            }
            if (Read(pin).Name != target[i].Name) Call(pin, EditorProfile.Get("onlineSignalParameterName"), target[i].Name);
            if (Read(pin) != target[i]) throw new InvalidOperationException("原生模型未接受信号参数");
        }
    }

    private static bool Matches(object table, string before, string after, Parameter[] parameters, bool delete)
    {
        var rows = Rows(table);
        if (delete) return rows.All(r => Name(r) != before);
        if (before != after && rows.Any(r => Name(r) == before)) return false;
        var item = rows.SingleOrDefault(r => Name(r) == after);
        return item != null && Pins(item).Select(Read).SequenceEqual(parameters);
    }

    // Native 7.3 compound node commands. The manager creates a 22001 / 21002
    // pair. Do not replace 21004 tab drafts, or treat a caller ID as an allocation.
    private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private static Delegate Api(string binding)
    {
        var parts = EditorProfile.Get(binding).Split('/');
        var type = Assembly.Load("BeyondEditor").GetType(parts[0],true)!;
        return (Delegate)(type.GetField(parts[1],Static)?.GetValue(null)
            ?? throw new MissingMemberException(type.Name,parts[1]));
    }

    private static IEnumerable<object> Documents(uint domain, uint family, uint kind)
    {
        var root = OnlineQueries.Field(OnlineQueries.Loaded("onlineRegistry"), "onlineRegistryRoot");
        foreach (var part in new[]{domain,family,kind})
        {
            if (((IDictionary)OnlineQueries.Field(root,"onlineRegistryChildren"))[part] is not {} branch) yield break;
            root = branch;
        }
        foreach (object value in ((IDictionary)OnlineQueries.Field(root,"onlineRegistryEntries")).Values)
            yield return value;
    }

    private static object Key(object model) => Call(model, EditorProfile.Get("canvasKeyGetter"))!;
    private static bool HasDraftReferences(object signal)
    {
        // The native signal reference list looks at registered documents. A
        // pending 21004 tab can also hold sender/listener/client/script nodes.
        var keys = new[] { "onlineSignalSender", "onlineSignalListener", "onlineSignalClient", "onlineSignalScript" }
            .Select(binding => Property(Call(signal, EditorProfile.Get(binding))!, "Value"))
            .Where(key => (uint)Property(key, "id") != 0).ToArray();
        var refs = Api("onlineDefinitionRefs");
        return LiveRefresh.OpenCanvases().Distinct(ReferenceEqualityComparer.Instance)
            .Any(canvas => EditorProfile.Graph(canvas) is {} graph &&
                keys.Any(key => Convert.ToInt32(refs.DynamicInvoke(graph, key)) > 0));
    }
    private static uint Number(object model) => (uint)Property(Key(model),"id");
    private static object? Implementation(object definition) => Call(definition, EditorProfile.Get("compoundImplementation"));
    // ol8uXijTXqYvN4nEdgWP.W9bj1vtA72q obtains the 1014.f3 definition
    // from this codec. Only serialize the registered definition; do not open
    // its tab, serialize the user's draft, or send a second synchronization.
    private static string VerifySerialized(object definition, uint id, uint implementationId, string name, string desc)
    {
        var codec = definition.GetType().Assembly.GetType(EditorProfile.Get("graphCodec"), true)!;
        var record = codec.GetMethod(EditorProfile.Get("onlineSerializeDefinition"), Static)!.Invoke(null, [definition])
            ?? throw new InvalidOperationException("已请求同步，但原生定义序列化没有结果");
        var bytes = new byte[(int)Call(record, "CalculateSize")!];
        var write = record.GetType().GetMethod("WriteTo")!;
        write.Invoke(record, [Activator.CreateInstance(write.GetParameters()[0].ParameterType, [bytes])]);
        static ReadOnlyMemory<byte> Blob(ReadOnlyMemory<byte> data,int tag) =>
            GraphValidationManifest.Fields(data).SingleOrDefault(f => f.Tag==tag && f.Type==2).Data;
        static ulong Num(ReadOnlyMemory<byte> data,int tag) =>
            GraphValidationManifest.Fields(data).SingleOrDefault(f => f.Tag==tag && f.Type==0).Number;
        static bool Match(ReadOnlyMemory<byte> key, uint domain, uint kind, uint expectedId) =>
            Num(key,1)==domain && Num(key,2)==20000 && Num(key,3)==kind && Num(key,5)==expectedId;
        var header = Blob(bytes,4);
        if (!Match(Blob(header,1),10001,22001,id) || !Match(Blob(header,4),10000,21002,implementationId)
            || System.Text.Encoding.UTF8.GetString(Blob(bytes,200).Span)!=name
            || System.Text.Encoding.UTF8.GetString(Blob(bytes,201).Span)!=desc
            || !GraphValidationManifest.Fields(bytes).Any(f=>f.Tag==107 && f.Type==2 && Num(f.Data,1)==1000))
            throw new InvalidOperationException("已请求同步，但复合节点名称、说明或定义键与原生序列化不一致。请先核对管理器，勿重复提交");
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static string Value(object model, string prop) =>
        (string?)Property(model,prop).GetType().GetProperty("Value",Instance)!.GetValue(Property(model,prop)) ?? "";
    private static void SetValue(object model, string prop, string text)
    {
        var wrapper=Property(model,prop);
        wrapper.GetType().GetProperty("Value",Instance)!.SetValue(wrapper,text);
    }

    private static void GuardDefinition(uint id, object definition, bool delete)
    {
        var key=Key(definition);
        var counter=Api("onlineDefinitionRefs");
        foreach (var canvas in LiveRefresh.OpenCanvases().Distinct(ReferenceEqualityComparer.Instance))
        {
            if (EditorProfile.Graph(canvas) is not {} graph) continue;
            var identity=LiveGraph.Identity(canvas);
            if (identity.Compound && identity.Family=="20000" && identity.Id==id.ToString())
                throw CollaborationNotice.Conflict("复合定义有打开的页签，请先核对并关闭该图");
            if (delete && Convert.ToInt32(counter.DynamicInvoke(graph,key))>0)
                throw new InvalidOperationException("打开的节点图仍引用此复合节点");
        }
        if (!delete) return;
        foreach (uint family in OnlineQueries.Families()?.Keys.Cast<uint>() ?? [])
            foreach (var kind in new uint[]{21001,21002,21004})
                foreach (var graph in Documents(10000, family, kind))
                    if (Convert.ToInt32(counter.DynamicInvoke(graph,key))>0)
                        throw new InvalidOperationException("已有节点图引用此复合节点，不能删除");
    }

    private static object Extract(JsonElement args, MethodInfo method)
    {
        if (Text(args,"family")!="20000") throw new ArgumentException("只支持在服务器图中提取复合节点");
        var target=LiveGraph.Current(args);
        var canvas=target.Canvas;
        if (target.Document.Compound || target.Document.Working.Kind!="21001")
            throw new ArgumentException("请先打开普通服务器节点图");
        var graph=EditorProfile.Graph(canvas)!;
        if (Text(args,"expectedCanvasSha256") is string expected &&
            !Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(GraphExport.Serialize(graph,null)))
                .Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw CollaborationNotice.Conflict("画布已变化，请重读目标图");
        var ids=args.GetProperty("nodeIds").EnumerateArray().Select(n=>Id(n.GetString())).ToHashSet();
        var prior=Collection(canvas,"vmNodes").Select(n=>(uint)Property(n,"id")).ToHashSet();
        if (ids.Count==0 || ids.Count!=args.GetProperty("nodeIds").GetArrayLength() || !ids.IsSubsetOf(prior))
            throw new ArgumentException("要提取的节点必须存在且不能重复");
        // Same native extraction used by the WPF selection command. It moves
        // internal nodes, remaps boundary links and constructs the interface.
        var history=History(canvas);
        var before=Index(history);
        object?[] values=[graph,ids,null,history];
        try
        {
            using (var edit = (IDisposable)graph.GetType().Assembly.GetType(EditorProfile.Get("historyScope"),true)!
                .GetMethod(EditorProfile.Get("beginNamedHistory"))!.Invoke(null,[history,"MCP 提取复合节点"])!)
                if (method.Invoke(null, values) is not true || values[2]==null)
                    throw new InvalidOperationException("原生复合节点提取未完成");
            if (Collection(canvas,"vmNodes").Count()!=prior.Count-ids.Count+1)
                throw new InvalidOperationException("提取后的节点数异常，请核对画布");
            return values[2]!;
        }
        catch
        {
            if (Index(history)==before+1) Call(canvas,"Undo");
            throw;
        }
    }

    private static async Task<object> Compound(string action, JsonElement args, string session, CancellationToken token)
    {
        bool create=action is "compound.create" or "compound.extract", remove=action=="compound.delete";
        uint id=create ? 0 : Id(Text(args,"id"));
        var definitions=Documents(10001,20000,22001).ToArray();
        var prior=create ? null : definitions.SingleOrDefault(d=>Number(d)==id)
            ?? throw new ArgumentException("服务器复合节点定义不存在");
        if (args.TryGetProperty("pins",out _)) throw new ArgumentException("在线暂不接受整表替换复合引脚");
        string name=create || args.TryGetProperty("name",out _) ? Label(args,"name") : Value(prior!,"name");
        string desc=Text(args,"description") ?? (create ? "" : Value(prior!,"desc"));
        if (!remove && (name.Length>30 || desc.Any(c=>char.IsControl(c) && c is not ('\n' or '\r' or '\t'))))
            throw new ArgumentException("复合节点名称最多 30 字符，描述不可包含无效控制字符");
        if (!remove && definitions.Any(d=>!ReferenceEquals(d,prior) && Value(d,"name")==name))
            throw new ArgumentException("复合节点名称重复");
        if (prior!=null)
        {
            if (Implementation(prior)==null) throw new InvalidOperationException("复合定义没有实现图");
            var expected = Text(args,"expectedName");
            if (remove && expected==null) throw new ArgumentException("删除前请传入 expectedName");
            if (expected!=null && Value(prior,"name")!=expected)
                throw CollaborationNotice.Conflict("复合节点名称已变化");
            GuardDefinition(id,prior,remove);
            if (!remove && Value(prior,"name")==name && Value(prior,"desc")==desc)
                return new {id=id.ToString(),name,description=desc,changed=false,applyRequested=false,saved=false};
        }
        var asm=Assembly.Load("BeyondEditor");
        var service=asm.GetType(EditorProfile.Get("onlineCompoundService"),true)!;
        var factory=service.GetMethod(EditorProfile.Get("onlineCompoundCreate"),Static)!;
        var type=factory.GetParameters()[0].ParameterType;
        var family=Enum.ToObject(type,20000);
        var category=Api("onlineCompoundCategory").DynamicInvoke(Enum.ToObject(type,44101))
            ?? throw new InvalidOperationException("服务器复合节点目录尚未就绪");
        var sync=Api("onlineDefinitionSync");
        var codec=asm.GetType(EditorProfile.Get("graphCodec"),true)!
            .GetMethod(EditorProfile.Get("onlineInstance"),Static)!.Invoke(null,null)!;
        var register=Api("onlineCompoundRegister");
        var refresh=Api("onlineCompoundRefresh");
        var checkName=Api("onlineCompoundCheckName");
        var group=Api("validationFamilyKey").DynamicInvoke(family);
        Check(session);
        token.ThrowIfCancellationRequested();
        uint implementationId;
        if (remove)
        {
            implementationId=Number(Implementation(prior!)!);
            if (service.GetMethod(EditorProfile.Get("onlineCompoundRemove"),Static)!.Invoke(null,[Key(prior!)]) is not true)
                throw new InvalidOperationException("原生管理器拒绝删除复合节点");
        }
        else
        {
            var definition=prior ?? (action=="compound.extract"
                ? Extract(args,service.GetMethod(EditorProfile.Get("onlineCompoundExtract"),Static)!)
                : factory.Invoke(null,[family,true]))
                ?? throw new InvalidOperationException("原生管理器未能分配复合定义");
            id=Number(definition);
            implementationId=Number(Implementation(definition)
                ?? throw new InvalidOperationException("未找到新复合节点的实现图，请先核对原生管理器"));
            if (Value(definition,"name")!=name)
            {
                SetValue(definition,"name",name);
                checkName.DynamicInvoke(group,definition,false,false,null);
            }
            if (Value(definition,"desc")!=desc) SetValue(definition,"desc",desc);
            if (create) register.DynamicInvoke(category,Key(definition));
        }
        refresh.DynamicInvoke(category);
        sync.DynamicInvoke(codec);
        for (int i=0; i<30; i++)
        {
            await Task.Delay(100,token);
            if (OnlineSession.Read()?.Token!=session) throw new InvalidOperationException("已提交复合节点操作，关卡切换后无法核验");
            var found=Documents(10001,20000,22001).SingleOrDefault(d=>Number(d)==id);
            if (remove ? found==null && !Documents(10000,20000,21002).Any(g=>Number(g)==implementationId) :
                found!=null && Value(found,"name")==name && Value(found,"desc")==desc &&
                Implementation(found) is {} graph && Number(graph)==implementationId)
                return new {family="20000", id=id.ToString(), implementationId=implementationId.ToString(),
                    definitionSha256=remove ? null : VerifySerialized(found!,id,implementationId,name,desc),
                    name,description=desc,changed=true,deleted=remove,applyRequested=true,verifiedInWpf=true,saved=false};
        }
        throw new InvalidOperationException("已请求原生同步，复合定义或实现图尚未核实，请先核对管理器，勿重复提交");
    }

    internal static async Task<object> Invoke(string action, JsonElement args, CancellationToken token)
    {
        if (!Handles(action)) throw new ArgumentException("未知的定义编辑操作");
        var session = OnlineSession.Read()?.Token ?? throw new InvalidOperationException("请先连接在线 WPF");
        if (action.StartsWith("compound.",StringComparison.Ordinal)) return await Compound(action,args,session,token);
        var name = Label(args, "name");
        bool create = action == "signal.create", delete = action == "signal.delete";
        var next = action == "signal.rename" || (action == "signal.edit" && args.TryGetProperty("newName", out _))
            ? Label(args, "newName") : name;
        Parameter[]? requested = action == "signal.edit" || create && args.TryGetProperty("parameters", out _)
            ? Parse(args.GetProperty("parameters")) : null;
        Check(session);
        var panel = await Open(session, token);
        Check(session);
        var table = Field(panel, EditorProfile.Get("onlineSignalTable"));
        if (Property(panel, "isUIEnabled") is not true) throw new InvalidOperationException("当前信号管理器不可编辑");
        if (Property(panel, "isModified") is true || Property(Property(table, "isModified"), "Value") is true)
            throw new InvalidOperationException("信号管理器有未提交的改动，请先应用或撤销，避免覆盖人工编辑");
        var rows = Rows(table);
        var existing = rows.SingleOrDefault(r => Name(r) == name);
        if (!create && existing == null) throw new ArgumentException("当前关卡没有此信号");
        if ((create || next != name) && rows.Any(r => Name(r) == next))
            throw new ArgumentException("信号名称已存在");
        Parameter[] original = existing == null ? [] : Pins(existing).Select(Read).ToArray();
        Parameter[] target = requested ?? original;
        if (!create && !delete && name == next && target.SequenceEqual(original))
            return new {name, changed=false, applyRequested=false, saved=false};
        if (existing != null)
        {
            if (name != next && Convert.ToInt32(Call(existing, EditorProfile.Get("onlineSignalValidateName"), next)) != 1)
                throw new ArgumentException("原生模型拒绝此信号名");
            if (Call(existing, EditorProfile.Get("onlineSignalReferences")) is ICollection {Count: > 0} || HasDraftReferences(existing))
                throw new InvalidOperationException("已有节点图引用此信号，请在原生信号管理器中核对引用影响");
            for (int i = 0; i < Math.Min(original.Length, target.Length); i++)
                if (original[i].Name != target[i].Name && original.Skip(i+1).Take(target.Length-i-1)
                    .Any(p => p.Name == target[i].Name))
                    throw new ArgumentException("参数名互换需先将其中一个改为未占用名称");
        }

        // No awaits while editing the native model. Both Apply and Reset are
        // the manager's own button handlers. Never reset a pre-existing draft.
        var history = Field(table, EditorProfile.Get("onlineSignalUndo"));
        var begin = history.GetType().Assembly.GetType(EditorProfile.Get("historyScope"),true)!
            .GetMethod(EditorProfile.Get("beginNamedHistory"))!;
        token.ThrowIfCancellationRequested();
        try
        {
            using (var edit = (IDisposable)begin.Invoke(null, [history, "MCP 编辑信号"])!)
            {
                if (delete)
                {
                    Call(panel, EditorProfile.Get("onlineSignalSelect"), existing);
                    if (Call(table, EditorProfile.Get("onlineSignalRemove"), existing) is not true)
                        throw new InvalidOperationException("信号管理器拒绝删除");
                    Call(panel, EditorProfile.Get("onlineSignalSelect"), Rows(table).FirstOrDefault());
                }
                else
                {
                    if (create && Call(table, EditorProfile.Get("onlineSignalCreate")) is not true)
                        throw new InvalidOperationException("无法创建信号，请核对原生数量限制");
                    var row = existing ?? Rows(table).Single(r => !rows.Contains(r, ReferenceEqualityComparer.Instance));
                    Call(panel, EditorProfile.Get("onlineSignalSelect"), row);
                    if (Name(row) != next) Call(row, EditorProfile.Get("onlineSignalRename"), next);
                    SetParameters(row, original, target);
                }
            }
            if (!Matches(table, name, next, target, delete) || Property(Property(table, "isModified"), "Value") is not true)
                throw new InvalidOperationException("原生信号表未接受本次修改");
        }
        catch
        {
            if (OnlineSession.Read()?.Token == session && ReferenceEquals(Field(panel, EditorProfile.Get("onlineSignalTable")), table))
                Call(panel, EditorProfile.Get("onlineSignalReset"));
            throw;
        }
        Call(panel, EditorProfile.Get("onlineSignalApply"));
        for (int i = 0; i < 35; i++)
        {
            await Task.Delay(100, token);
            if (OnlineSession.Read()?.Token != session)
                throw new InvalidOperationException("信号已请求应用，但会话已切换，请检查原关卡再重试");
            if (Property(panel, "isModified") is false && Matches(Field(panel,EditorProfile.Get("onlineSignalTable")), name, next, target, delete))
                return new {name=next, changed=true, deleted=delete, applyRequested=true,
                    verifiedInWpf=true, saved=false, parameters=delete ? [] : target.Select(p=>new {name=p.Name,type=p.Type}).ToArray()};
        }
        throw new InvalidOperationException("已请求原生应用，暂未在 WPF 中核验到结果。请先核对信号管理器，勿重复提交");
    }
}
