using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;

internal static class EditorCompatibility
{
    internal static int Check(string dll,string profile,bool requireCoordinateExtent=false)
    {
        var config=JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllBytes(profile))!;
        using var stream=File.OpenRead(dll);
        using var pe=new PEReader(stream);
        var md=pe.GetMetadataReader();
        var types=md.TypeDefinitions.Select(h=>(h,t:md.GetTypeDefinition(h)))
            .Where(x=>x.t.GetDeclaringType().IsNil)
            .ToDictionary(x=>md.GetString(x.t.Namespace)+"."+md.GetString(x.t.Name),x=>x.h);
        List<string> missing=[];
        void CheckType(string key,string[] props,string[] methods,string[] fields,string? nested=null)
        {
            if (!config.TryGetValue(key, out var name)) { missing.Add("profile."+key); return; }
            if(!types.TryGetValue(name,out var h)){missing.Add(name);return;}
            if(nested!=null)
            {
                name+="+"+nested;
                h=md.GetTypeDefinition(h).GetNestedTypes()
                    .FirstOrDefault(t=>md.GetString(md.GetTypeDefinition(t).Name)==nested);
                if(h.IsNil){missing.Add(name);return;}
            }
            HashSet<string> p=[],m=[],f=[];
            while(!h.IsNil)
            {
                var type=md.GetTypeDefinition(h);
                p.UnionWith(type.GetProperties().Select(x=>md.GetString(md.GetPropertyDefinition(x).Name)));
                m.UnionWith(type.GetMethods().Select(x=>md.GetString(md.GetMethodDefinition(x).Name)));
                f.UnionWith(type.GetFields().Select(x=>md.GetString(md.GetFieldDefinition(x).Name)));
                if(type.BaseType.Kind!=HandleKind.TypeDefinition)break;
                h=(TypeDefinitionHandle)type.BaseType;
            }
            missing.AddRange(props.Except(p).Concat(methods.Except(m)).Concat(fields.Except(f)).Select(s=>name+"."+s));
        }
        CheckType("canvas",["vmNodes"],[],[config["graphField"],config["compoundGraphField"],config["selectionField"]]);
        CheckType("node",["id"],[config["runtimeId"]],[]);
        CheckType("selectionType",[],[config["readSelection"],config["changeSelection"],config["notifySelection"]],[]);
        CheckType("textModel",["text","isEditing"],[config["finishText"]],[]);
        CheckType("freeComment",["vmText","xPos","yPos"],[config["ancestor"]],[]);
        CheckType("nodeComment",["vmText"],[config["ancestor"]],[]);
        CheckType("graphToolbar",["vmBtnSaveAs"],[],[]);
        CheckType("toolbarButton",[],[config["buttonAction"],config["setButtonAction"]],[]);
        CheckType("graphListRow",[],[],[config["rowGraphField"]]);
        CheckType("graphCodec",[],[config["serializeGraph"],config["onlineInstance"]],[config["onlineEnvelope"]]);
        string Binding(string key) => config.GetValueOrDefault(key, "profile."+key);
        CheckType("onlineSingleton",[],[],[Binding("onlineSingletonLazy")]);
        CheckType("onlineRegistry",[],[],[Binding("onlineRegistryRoot")]);
        CheckType("onlineRegistry",[],[],[Binding("onlineRegistryChildren"),Binding("onlineRegistryEntries")],
            Binding("onlineRegistryGroup"));
        CheckType("onlineFolderManager",[],[],[Binding("onlineCategories")]);
        CheckType("onlineFolderCategory",[],[],[Binding("onlineFolders"),Binding("onlineFolderRoot"),Binding("onlineFolderUncategorized")]);
        CheckType("onlineScriptModel",["name","path"],[Binding("canvasKeyGetter"),Binding("onlineScriptReload")],[]);
        CheckType("onlineLogModel",["vmLogEnabled","vmGraphLogFilter","vmBtnLogSwitch"],
            [Binding("onlineWatchDisable")],[]);
        CheckType("onlineWatchCategory",[],[Binding("onlineWatchScriptRoot")],[]);
        CheckType("onlineWatchSwitchModel",["isChecked"],[Binding("onlineWatchSwitchUpdate")],[]);
        CheckType("onlineLogFilter",["vmSelectGraphChanged","isClientScriptChecked","vmSelectServerGraphCount",
            "vmSelectClientGraphCount","vmGraphFilterExplorer"],[Binding("onlineWatchSelect"),Binding("onlineWatchClear"),
            Binding("onlineWatchSync"),Binding("onlineWatchCommit")],
            [Binding("onlineServerWatch"),Binding("onlineClientWatch")]);
        CheckType("onlineSignalPanel",[],[Binding("onlineSignalReset"),Binding("onlineSignalApply")],[Binding("onlineSignalTable")]);
        CheckType("onlineSignalModel",[],[Binding("onlineSignalCreate"),Binding("onlineSignalRemove"),Binding("onlineSignalRows")],[]);
        CheckType("onlineSignalRow",[],[Binding("onlineSignalRename"),Binding("onlineSignalName"),Binding("onlineSignalParameters")],[]);
        CheckType("onlineCompoundService",[],[Binding("onlineCompoundCreate"),Binding("onlineCompoundRemove"),Binding("onlineCompoundExtract")],[]);
        CheckType("onlineFolder",[],[],[Binding("onlineFolderId"),Binding("onlineFolderEntries"),"parent","categoryName"]);
        CheckType("onlineFolderEntry",[],[],[Binding("onlineEntryId"),"itemType"]);
        CheckType("windowManager",[],[config["windowInstance"],config["openGraph"],config["openCompound"]],[]);
        CheckType("menuModel",["text"],[config["appendMenu"]],[]);
        CheckType("historyType",[],[config["recordProperty"]],[]);
        CheckType("historyScope",[],[config["beginNamedHistory"]],[]);
        CheckType("viewTransform",["renderTrans"],[config["setZoom"],config["panBy"]],[config["zoomRange"]]);
        CheckType("nativeForm",[],[config["dialogText"],config["dialogTab"],config["dialogAddText"],config["dialogAddTab"]],[]);
        foreach(var binding in new[]{"saveAsDialog","saveAsFamily","saveAsTab","saveAsCategory","translate",
            "onlineContext","onlineLevel","onlineUid","onlineLua",
            "nativeCategoryRoot","nativeTabAt","nativeTabFolder","nativeFolderId",
            "validationFamilies","validationRegistry","validationFamilyKey","validationGroup","validationGroupCursor","validationGraphKey","validationWireKey","validationDecodeKey","validationCompoundKey","validationCompoundGraph"}){
            if(!config.TryGetValue(binding,out string? actual)){missing.Add("profile."+binding); continue;}
            var parts=actual.Split('/');
            if(parts.Length!=2 || !types.TryGetValue(parts[0].Contains('.')?parts[0]:"."+parts[0],out var h) ||
                !md.GetTypeDefinition(h).GetFields().Any(f=>md.GetString(md.GetFieldDefinition(f).Name)==parts[1]))
                missing.Add(config[binding]);
        }
        CheckType("canvas",["vmConnections","vmFreeComments","renderTransComp"],[config["historyGetter"]],[]);
        CheckType("node",["Bounds"],[],[config["nodeModelField"]]);
        // Resolve members on their declaring type or a base class. An overload with
        // a different argument count must not hide a usable bridge endpoint.
        void Bridge(string key, params (string Symbol, int Arity)[] targets)
        {
            if (!config.TryGetValue(key, out var name)) { missing.Add("profile." + key); return; }
            if (!types.TryGetValue(name, out var h)) { missing.Add(name); return; }
            var signatures = new HashSet<(string, int)>();
            while (!h.IsNil)
            {
                var owner = md.GetTypeDefinition(h);
                foreach (var member in owner.GetMethods())
                {
                    var method = md.GetMethodDefinition(member);
                    var signature = md.GetBlobReader(method.Signature);
                    if (signature.ReadSignatureHeader().IsGeneric) signature.ReadCompressedInteger();
                    signatures.Add((md.GetString(method.Name), signature.ReadCompressedInteger()));
                }
                if (owner.BaseType.Kind != HandleKind.TypeDefinition) break;
                h = (TypeDefinitionHandle)owner.BaseType;
            }
            foreach (var (symbol, arity) in targets)
                if (!config.TryGetValue(symbol, out var method)) missing.Add("profile." + symbol);
                else if (!signatures.Contains((method, arity))) missing.Add($"{name}.{method}/{arity}");
        }
        Bridge("graphModel", ("graphRiskPredicate",0), ("graphNodes",0), ("graphLinks",0));
        Bridge("graphCodec", ("loadGraph",2), ("decodeGraph",1));
        Bridge("windowManager", ("tabManager",0));
        Bridge("canvas", ("detachGraph",1), ("clearCanvas",0), ("bindCanvas",2));
        Bridge("graphModel", ("clearGraph",0));
        Bridge("historyType", ("clearGraphHistory",0));
        Bridge("onlineFolderCategory", ("onlineCreateFolder",4), ("onlineRenameFolder",3),
            ("onlineDeleteFolder",1), ("onlineMoveFolder",3), ("onlineMoveEntry",3));
        Bridge("graphCodec", ("onlineCreateGraph",4), ("onlineRenameGraph",2), ("onlineDeleteGraph",2),
            ("onlineCreateScript",3), ("onlineDeleteScript",1));
        Bridge("graphCodec", ("onlineCanEdit",1));
        if (config.TryGetValue("openTabsField",out var tabs) && config.ContainsKey("tabManagerType"))
            CheckType("tabManagerType",[],[],[tabs]);
        else missing.Add("profile.openTabsField");
        Bridge("commentData", ("commentPropertyAt",1), ("commentPropertyCount",0), ("newGraphModel",1));
        Bridge("canvas", ("saveGraph", 0), ("saveCompound", 0));
        Bridge("windowManager", ("openGraph", 4), ("openCompound", 4));
        if (config.TryGetValue("openGraphKey", out var keyLookup)) CheckType("windowManager", [], [keyLookup], []);
        else missing.Add("profile.openGraphKey");
        Bridge("resourceKey", ("graphKeyLookup", 0), ("definitionKeyLookup", 0), ("keyFamily", 0), ("keyKind", 0));
        Bridge("graphModel", ("canvasKeyGetter", 0));
        Bridge("pinView", ("pinViewDefinition", 0));
        Bridge("pinConfig", ("pinDeclaredKey", 0));
        Bridge("compoundModel", ("compoundImplementation", 0), ("canvasKeyGetter", 0));
        Bridge("editorTab", ("tabContent", 0));
        Bridge("compoundTab", ("sourceCompound", 0));
        Bridge("menuEntry", ("menuClick", 0));
        Bridge("graphModel", ("newFreeComment", 5), ("deleteFreeComment", 2), ("riskSharedNodeExempt", 1));
        Bridge("textModel", ("commentRecord", 0));
        Bridge("commentData", ("commentText", 0));
        Bridge("historyType", ("historyIndex", 0), ("historyCount", 0), ("recordProperty", 2));
        CheckType("canvas", [], ["Undo", "Redo"], []);
        CheckType("node", ["vmComment"], [], []);
        CheckType("freeComment", [], ["GetKey"], []);
        if (config.TryGetValue("historyEntries", out var entries)) CheckType("historyType", [], [], [entries]);
        else missing.Add("profile.historyEntries");
        if(config.TryGetValue("coordinateSettings",out var settings)){
            var chain=settings.Split('+');
            types.TryGetValue(chain[0],out var owner);
            foreach(var nested in chain.Skip(1)){
                if(owner.IsNil)break;
                owner=md.GetTypeDefinition(owner).GetNestedTypes()
                    .FirstOrDefault(h=>md.GetString(md.GetTypeDefinition(h).Name)==nested);
            }
            var fieldName=config.GetValueOrDefault("coordinateExtent");
            var fields=owner.IsNil?Enumerable.Empty<FieldDefinitionHandle>():md.GetTypeDefinition(owner).GetFields().AsEnumerable();
            bool matches=fields.Select(md.GetFieldDefinition).Any(f=>
                md.GetString(f.Name)==fieldName && f.Attributes.HasFlag(System.Reflection.FieldAttributes.Static) &&
                (f.Attributes&(System.Reflection.FieldAttributes.InitOnly|System.Reflection.FieldAttributes.Literal))==0 &&
                md.GetBlobBytes(f.Signature).AsSpan().SequenceEqual(new byte[]{0x06,0x0d})); // FIELD, R8
            if(!matches)missing.Add(settings+"."+fieldName);
        }else if(requireCoordinateExtent)missing.Add("coordinateSettings");
        Console.WriteLine(JsonSerializer.Serialize(new {compatible=missing.Count==0,missing}));
        return missing.Count==0?0:2;
    }
}
