internal sealed record PackageChanges(byte[] Revision,List<(ulong Family,ulong Id)> Added,List<ulong> Widgets,
    Dictionary<int,HashSet<ulong>> Scene,HashSet<ulong> ChangedDirectories,
    List<(ulong Kind,ulong Subtype,ulong Id)> ImportedResources,bool HasConfig);

internal sealed partial class LevelEdits
{
    internal PackageChanges ImportPackage(byte[] revision,byte[][] package,Dictionary<ImportedAssetKey,ulong>? mapping=null)
    {
        var split=package.ToLookup(d=>LevelEdits.IsLevelAsset(AssetLibrary.PayloadKind(d)));
        var compoundDocs=split[false].Where(LevelEdits.IsCompoundDocument).ToArray();
        var signalDocs=split[false].Where(LevelEdits.IsSignalDefinition).ToArray();
        var remaining=split[false].Except(compoundDocs).Except(signalDocs).ToArray();
        var structureDocs=remaining.Where(d=>AssetLibrary.PayloadKind(d) is 14 or 22).ToArray();
        var configDocs=split[false].Where(d=>AssetLibrary.PayloadKind(d)==15).ToArray();
        var documents=remaining.Where(d=>AssetLibrary.PayloadKind(d) is not (14 or 15 or 22)).ToArray();
        var changedDirectories=new HashSet<ulong>();
        var levelAssets=split[true].ToArray();
        bool hasConfig=levelAssets.Any(d=>AssetLibrary.PayloadKind(d)==34);
        var scriptIds=new Dictionary<ulong,ulong>();
        var importedResources=new List<(ulong Kind,ulong Subtype,ulong Id)>();
        var tagIds=new Dictionary<ulong,ulong>();
        var added=new List<(ulong Family,ulong Id)>();
        var widgets=new List<ulong>();
        var scene=new Dictionary<int,HashSet<ulong>>();
        var createdFiles=new List<string>();
        try { revision=Commit(revision,root=>{
            var resourceIds=new Dictionary<ImportedAssetKey,ulong>();
            LevelEdits.AllocateConfigPrefabs(root,configDocs,resourceIds);
            root=LevelEdits.ImportLevelAssets(root,levelAssets,importedResources,tagIds,resourceIds);
            var graphKeys=new Dictionary<InstructionKey,ulong>();
            root=LevelEdits.ImportStructures(root,structureDocs,importedResources,changedDirectories,graphKeys,resourceIds);
            root=LevelEdits.ImportSignals(root,signalDocs,importedResources,graphKeys);
            root=LevelEdits.ImportCompounds(root,compoundDocs,importedResources,graphKeys);
            if(graphKeys.Count>0)
                documents=documents.Select(d=>AssetLibrary.PayloadKind(d)==13 ?
                    Wire.Edit(d,13,p=>Wire.Edit(p,1,r=>LevelEdits.RemapGraphCalls(r,graphKeys))) : d).ToArray();
            var sceneDocs=documents.Where(d=>AssetLibrary.PayloadKind(d) is 11 or 12 or 13 or 21).ToArray();
            bool importScene=sceneDocs.Any(LevelEdits.IsSceneDocument);
            if(importScene)
                root=LevelEdits.ImportScene(root,sceneDocs,added,scene,tagIds,resourceIds,changedDirectories,mapping);
            root=LevelEdits.ImportWidgets(root,documents,widgets,resourceIds);
            foreach(var doc in documents.Where(d=>AssetLibrary.PayloadKind(d) switch {
                11 or 12 or 21 or 19=>false,13=>!importScene,_=>true }))
            {
                var key=Wire.One(doc,1);
                ulong family=0,id;
                if(Wire.Num(key,2)==30 && Proto.Records(doc,35).Any())
                {
                    root=ImportScript(root,Wire.One(Wire.One(doc,35),1),createdFiles,out id);
                    scriptIds.Add(Proto.Number(key,4),id);
                }
                else if(Proto.Records(doc,13).Any())
                {
                    var graph=Wire.One(Wire.One(doc,13),1);
                    family=LevelEdits.Key(graph).Family;
                    root=LevelEdits.EnsureImportCategory(root,LevelEdits.DirectoryFor(family).Category);
                    var fresh=Wire.Edit(graph,1,g=>Wire.Edit(g,1,k=>Wire.Raw(k).Where(f=>f.Field!=5).SelectMany(f=>f.Bytes).ToArray()));
                    root=LevelEdits.CreateGraph(root,[Wire.Blob(17,fresh),Wire.UInt(12,2)],out id);
                    resourceIds.Add(ImportedAssetKey.From(key),id);
                }
                else throw new InvalidDataException("Unsupported GIA document");
                added.Add((family,id));
            }
            root=LevelEdits.ImportConfigPrefabs(root,configDocs,importedResources,changedDirectories,resourceIds);
            root=LevelEdits.ResolveGraphResources(root,documents,resourceIds);
            if(mapping!=null)
            {
                foreach(var pair in resourceIds) mapping[pair.Key]=pair.Value;
                foreach(var (old,fresh) in scriptIds) mapping[new(30,0,old)]=fresh;
                foreach(var (key,fresh) in graphKeys)
                {
                    var asset=key.Domain==10001?new ImportedAssetKey(23,0,key.Id):
                        key.Family is 20000 or 20003 or 20005?new(5,0,key.Id):new(1,3,key.Id);
                    mapping[asset]=fresh;
                }
                foreach(var d in levelAssets.Where(d=>AssetLibrary.PayloadKind(d) is 33 or 34))
                {
                    var k=ImportedAssetKey.From(Wire.One(d,1));mapping[k]=k.Id;
                }
            }
            return hasConfig?LevelEdits.RemapConfigScript(root,scriptIds):root;
        }); }
        catch
        {
            foreach(var created in createdFiles) File.Delete(created);
            throw;
        }
        return new(revision,added,widgets,scene,changedDirectories,importedResources,hasConfig);
    }
}
