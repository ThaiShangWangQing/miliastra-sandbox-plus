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
        void CheckType(string key,string[] props,string[] methods,string[] fields)
        {
            var name=config[key];
            if(!types.TryGetValue(name,out var h)){missing.Add(name);return;}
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
        CheckType("graphCodec",[],[config["serializeGraph"]],[]);
        CheckType("windowManager",[],[config["windowInstance"],config["openGraph"],config["openCompound"]],[]);
        CheckType("menuModel",["text"],[config["appendMenu"]],[]);
        CheckType("historyType",[],[config["recordProperty"]],[]);
        CheckType("historyScope",[],[config["beginNamedHistory"]],[]);
        CheckType("viewTransform",["renderTrans"],[config["setZoom"],config["panBy"]],[config["zoomRange"]]);
        CheckType("nativeForm",[],[config["dialogText"],config["dialogTab"],config["dialogAddText"],config["dialogAddTab"]],[]);
        foreach(var binding in new[]{"saveAsDialog","saveAsFamily","saveAsTab","saveAsCategory","translate",
            "nativeCategoryRoot","nativeTabAt","nativeTabFolder","nativeFolderId"}){
            var parts=config[binding].Split('/');
            if(parts.Length!=2 || !types.TryGetValue(parts[0].Contains('.')?parts[0]:"."+parts[0],out var h) ||
                !md.GetTypeDefinition(h).GetFields().Any(f=>md.GetString(md.GetFieldDefinition(f).Name)==parts[1]))
                missing.Add(config[binding]);
        }
        CheckType("canvas",["vmConnections","vmFreeComments","renderTransComp"],[config["historyGetter"]],[]);
        CheckType("node",["Bounds"],[],[config["nodeModelField"]]);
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
