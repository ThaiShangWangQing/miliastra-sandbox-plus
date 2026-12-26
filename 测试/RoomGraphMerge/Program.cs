// dotnet run --project 测试/RoomGraphMerge -c Release -- [optional level.gil ...]
// No WPF instance, network connection, or file write is needed.
using System.Buffers.Binary;
using System.Text;
using static Wire;

static byte[] Label(int tag,string text)=>Blob(tag,Encoding.UTF8.GetBytes(text));
static byte[] Graph(params byte[][] rows)=>Blob(1,Join(Blob(1,Join(UInt(1,10000),UInt(2,20000),UInt(3,21001),UInt(5,42))),Join(rows)));
static byte[] Node(ulong id,params byte[][] rows)=>Blob(3,Join(UInt(1,id),Join(rows)));
static byte[] Port(ulong kind,ulong index=0)=>Join(UInt(1,kind),UInt(2,index));
static byte[] Edge(ulong target,ulong kind=1,ulong slot=0)=>Blob(5,Join(UInt(1,target),Blob(2,Port(kind,slot)),Blob(3,Port(kind,slot+1))));
static byte[] Pin(ulong kind,params byte[][] contents)=>Blob(4,Join(Blob(1,Port(kind)),Blob(2,Port(kind,1)),Join(contents)));
static byte[] Literal(string s)=>Blob(3,Join(UInt(1,5),UInt(2,1),Blob(105,Label(1,s))));
static byte[] Variable(string name,ulong value)=>Blob(6,Join(Label(2,name),UInt(3,3),Blob(4,UInt(1,value)),UInt(7,3),UInt(8,3)));
static byte[] Binding(ulong id)=>Blob(4,Join(Blob(1,Port(3)),UInt(2,id),Blob(3,Port(3))));
static byte[] Pos(float x,float y,int f=5)
{
    byte[] b=[(byte)(f*8+5),0,0,0,0,(byte)(f*8+13),0,0,0,0];
    BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(1),x);
    BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(6),y);
    return b;
}
static byte[] Comment(string name,float x)=>Blob(5,Join(Label(1,name),Pos(x,10,2)));
static IEnumerable<byte[]> Nodes(byte[] graph)=>Proto.Records(One(graph,1),3);
static byte[] Find(byte[] graph,ulong id)=>Nodes(graph).Single(n=>Proto.Number(n,1)==id);
static byte[] SelectPin(byte[] graph,ulong node,ulong kind)=>Proto.Records(Find(graph,node),4).Single(p=>Num(One(p,1),1)==kind);
static ulong[] Targets(byte[] graph,ulong node,ulong kind)=>Proto.Records(SelectPin(graph,node,kind),5).Select(l=>Proto.Number(l,1)).Order().ToArray();
static bool Has(byte[] msg,byte[] sub)=>msg.AsSpan().IndexOf(sub)>=0;
int count=0;
void Assert(bool ok,string message)
{
    if(!ok)throw new Exception(message);
    count++;
}
void Reject(Action action)
{
    try{action();}
    catch(GraphConflictException){count++;return;}
    throw new Exception("Expected rejection");
}
var issues=new List<(string Path,string Label,string Old,string Current,string Incoming)>();
var ids=new Dictionary<ulong,ulong>();
byte[] Merge(byte[] a,byte[] b,byte[] c,Func<string,bool>? pick=null)
{
    issues.Clear();ids.Clear();
    return RoomGraphMerge.Merge(a,b,c,(p,l,old,left,right)=>{
        issues.Add((p,l,old,left,right));
        if(pick==null)throw new Exception("Unexpected conflict "+p);
        return pick(l);
    },ids.Add);
}
var empty=Graph();
var pair=Graph(Node(1),Node(2));
var unique=Label(200,"unknown");
var baseGraph=Graph(Node(1,Pos(1,2),Pin(3,Literal("old")),unique),Node(2),Node(3));
var latest=Graph(Node(1,Pos(1,4),Pin(3,Literal("left")),unique),Node(2),Node(3));
var other=Graph(Node(1,Pos(6,2),Pin(3,Literal("right")),unique),Node(2),Node(3));
var mixed=Merge(baseGraph,latest,other,l=>l=="节点位置");
Assert(issues.Count==2 && issues.Select(i=>i.Path).Distinct().Count()==2,"independent conflict rows");
Assert(issues.Any(i=>i.Current.Contains("left")&&i.Incoming.Contains("right")),"literal display");
Assert(Has(Find(mixed,1),Pos(6,2))&&Has(Find(mixed,1),Literal("left"))&&Has(Find(mixed,1),unique),"mixed per-field choices");
var rows=issues.ToArray();
mixed=Merge(baseGraph,latest,other,l=>l!="节点位置");
Assert(issues.SequenceEqual(rows),"stable rows under different choices");
Assert(Has(Find(mixed,1),Pos(1,4))&&Has(Find(mixed,1),Literal("right")),"position kept as pair");
var flow=Graph(Node(1,Pin(2)),Node(2),Node(3));
var flowA=Graph(Node(1,Pin(2,Edge(2))),Node(2),Node(3));
var flowB=Graph(Node(1,Pin(2,Edge(3))),Node(2),Node(3));
Assert(Targets(Merge(flow,flowA,flowB),1,2).SequenceEqual(new ulong[]{2,3}),"fanout execution edges");
var data=Graph(Node(1,Pin(3,Literal("base"))),Node(2),Node(3));
var dataA=Graph(Node(1,Pin(3,Literal("base"),Edge(2,4))),Node(2),Node(3));
var dataB=Graph(Node(1,Pin(3,Literal("base"),Edge(3,4))),Node(2),Node(3));
var dataC=Graph(Node(1,Pin(3,Literal("update"))),Node(2),Node(3));
var valueAndEdge=Merge(data,dataA,dataC);
Assert(Targets(valueAndEdge,1,3).Single()==2&&Has(Find(valueAndEdge,1),Literal("update")),"pin data and link");
Assert(Targets(Merge(data,dataA,dataB,_=>true),1,3).Single()==3 && issues.Single().Label=="数据来源","exclusive input source");
var oldDef=Blob(2,UInt(5,19));
var newDef=Blob(2,UInt(5,30));
var def=Merge(Graph(Node(1,oldDef)),Graph(Node(1,newDef)),Graph(Node(1,oldDef,Pin(3,Literal("wrong")))),_=>false);
Assert(Has(def,newDef)&&!Has(def,Literal("wrong"))&&issues.Count==1,"do not transplant pins to another definition");
var remove=Graph(Node(1,Pin(2)),Node(3));
var keep=Graph(Node(1,Pin(2,Edge(2))),Node(2,Pos(5,6)),Node(3));
var restored=Merge(flow,remove,keep,_=>true);
Assert(Nodes(restored).Count()==3&&Targets(restored,1,2).Single()==2&&issues.Count==1,"editing a removed node");
var dropped=Merge(flow,remove,flowA,_=>false);
Assert(Nodes(dropped).Count()==2&&Targets(dropped,1,2).Length==0&&issues.Count==1,"adding an edge to a removed node");
restored=Merge(flowA,keep,remove,_=>false);
Assert(Has(Find(restored,2),Pos(5,6))&&Targets(restored,1,2).Single()==2,"restore prior inbound link on keep");
var joined=Merge(Graph(Node(1,Pin(2))),
    Graph(Node(1,Pin(2,Edge(2))),Node(2,Pos(11,12))),
    Graph(Node(1,Pin(2,Edge(2))),Node(2,Pos(21,22),Pin(3,Edge(3,4))),Node(3),Binding(2)));
Assert(ids.Count==1&&ids[2]==4,"next free identifier");
Assert(Has(Find(joined,2),Pos(11,12))&&Has(Find(joined,4),Pos(21,22)),"both identities survive");
Assert(Targets(joined,1,2).SequenceEqual(new ulong[]{2,4}),"remap incoming pin edge");
Assert(Targets(joined,4,3).Single()==3,"retain unrelated output endpoint");
Assert(Num(One(One(joined,1),4),2)==4,"compound binding remap");
var chainA=Graph(Node(8,Pin(2,Edge(9))),Node(9,Pos(1,2)));
var chainB=Graph(Node(8,Pin(2,Edge(9))),Node(9,Pos(3,4)));
var chain=Merge(empty,chainA,chainB);
Assert(ids[8]==10&&ids[9]==11&&Targets(chain,8,2).Single()==9&&Targets(chain,10,2).Single()==11,"remap adjacent new nodes");
Assert(Merge(empty,chainA,chainA).SequenceEqual(chainA)&&ids.Count==0,"idempotent add");
var wrapped=Merge(empty,Graph(Node(uint.MaxValue,Pos(0,1))),Graph(Node(uint.MaxValue,Pos(0,2))));
Assert(ids[uint.MaxValue]==1&&Nodes(wrapped).Count()==2,"allocation overflow");
var legacy=Graph(Node(0,UInt(9,0)),Node(3,Pin(3,Edge(0,4))));
var renamed=RoomGraphMerge.Remap(legacy,new Dictionary<ulong,ulong>{{0,42}});
Assert(Find(renamed,42).SequenceEqual(Join(UInt(1,42),UInt(9,0)))&&Targets(renamed,3,3).Single()==42,"zero is present and only IDs change");
Reject(()=>RoomGraphMerge.Remap(legacy,new Dictionary<ulong,ulong>{{0,3}}));
Reject(()=>Merge(empty,empty,Graph(Blob(3,[]))));
Reject(()=>Merge(empty,empty,Graph(Node(1),Node(1))));
Reject(()=>Merge(empty,pair,Graph(Node(1,Pin(2,Edge(2))))));
Reject(()=>Merge(empty,pair,Graph(Node(1,Pin(3,Edge(2,4),Edge(3,4))),Node(2),Node(3))));
Reject(()=>Merge(empty,pair,Graph(Node(1,Pin(2,Edge(2,3))),Node(2))));
Reject(()=>Merge(empty,pair,Graph(Node(1,Pin(2),Pin(2)))));
Reject(()=>Merge(empty,pair,Graph(Node(1),Binding(3))));
RoomGraphMerge.Validate(legacy);
Reject(()=>RoomGraphMerge.Validate(Graph(Node(1),Node(1))));
Reject(()=>RoomGraphMerge.Validate(Graph(Node(0),Node(1,Pin(2,Blob(5,Blob(2,Port(1))))))));
var sentMap=new Dictionary<ulong,ulong>{{3,4}};
var later=Graph(Node(1,Pin(2,Edge(3),Edge(4))),Node(3,Pos(14,15)),Node(4,Pos(16,17),Pin(3,Edge(3,4))),Binding(4));
var localMap=RoomGraphMerge.ExpandRemap(later,sentMap,Graph(Node(3),Node(4),Node(5)));
Assert(sentMap.Count==1&&localMap.Count==2&&localMap[3]==4&&localMap[4]==6,"reserve post-send IDs without mutating the sent map");
var applied=RoomGraphMerge.Remap(later,localMap);
Assert(Has(Find(applied,4),Pos(14,15))&&Has(Find(applied,6),Pos(16,17)),"the guest addition survives at 6");
Assert(Targets(applied,1,2).SequenceEqual(new ulong[]{4,6})&&Targets(applied,6,3).Single()==4&&
       Num(One(One(applied,1),4),2)==6,"forward and backward links follow the simultaneous map");
var then=new Dictionary<ulong,ulong>{{4,8},{6,10},{99,100}};
var composed=RoomGraphMerge.Compose(localMap,then);
Assert(composed.Count==3&&composed[3]==8&&composed[4]==10&&composed[99]==100,"compose two distinct batches");
Assert(RoomGraphMerge.Remap(later,composed).SequenceEqual(RoomGraphMerge.Remap(applied,then)),"two passes match one composed substitution");
Assert(RoomGraphMerge.Compose(sentMap,new Dictionary<ulong,ulong>{{4,5}}).Single().Equals(new KeyValuePair<ulong,ulong>(3,5)),"chain 3->4->5");
Assert(RoomGraphMerge.Compose(sentMap,new Dictionary<ulong,ulong>{{4,3}}).Count==0,"round trip has no rename");
Reject(()=>RoomGraphMerge.Compose(sentMap,new Dictionary<ulong,ulong>{{8,4}}));
Reject(()=>RoomGraphMerge.ExpandRemap(later,new Dictionary<ulong,ulong>{{3,4},{5,4}}));
// A host-side save and an uncommitted WPF draft can displace the
// very same incoming node twice during one request.
var disk=Graph(Node(1),Node(2),Node(3,Pos(3,1)));
var remote=Graph(Node(1),Node(2),Node(3,Pos(3,2)));
var draft=Graph(Node(1),Node(2),Node(3,Pos(3,1)),Node(4,Pos(4,1)));
var plan=new RoomResolution.Plan(new RoomResolution("visitor"));
var diskMerge=plan.Graph("g/20000/42",pair,disk,remote);
Assert(plan.Remapped.Single() is {from:"3",to:"4"},"first displacement");
var liveMerge=plan.Graph("g/20000/42",disk,draft,diskMerge);
plan.Check();
Assert(plan.Remapped.Single() is {from:"3",to:"5",peer:"visitor"},"send only the final rename");
Assert(Has(Find(liveMerge,5),Pos(3,2))&&Has(Find(liveMerge,4),Pos(4,1)),"draft ID retained");
var guestPlan=new RoomResolution.Plan(new RoomResolution("owner")){Guest=true};
var guestMerge=guestPlan.Graph("g/20000/42",pair,remote,disk);
guestPlan.Check();
Assert(guestPlan.Remapped.Single() is {from:"3",to:"4",peer:"本机"},"guest keeps authoritative ID");
Assert(Has(Find(guestMerge,3),Pos(3,1))&&Has(Find(guestMerge,4),Pos(3,2)),"guest moves its own new node");
var variables=Graph(Variable("alpha",1),Variable("beta",1));
var vars=Merge(variables,Graph(Variable("alpha",2),Variable("beta",1)),Graph(Variable("alpha",1),Variable("beta",3)));
Assert(Has(vars,Variable("alpha",2))&&Has(vars,Variable("beta",3)),"different variable values");
var varRename=Merge(variables,Graph(Variable("alpha",5),Variable("beta",1)),Graph(Variable("renamed",1),Variable("beta",1)));
Assert(Has(varRename,Variable("renamed",5))&&Proto.Records(One(varRename,1),6).Count()==2,"rename plus value");
var varChoice=Merge(variables,Graph(Variable("a",1),Variable("beta",1)),Graph(Variable("b",1),Variable("beta",1)),_=>true);
Assert(issues.Count==1&&Has(varChoice,Variable("b",1)),"renaming same variable");
var note=Merge(Graph(Comment("ok",0)),Graph(Comment("ok",20)),Graph(Comment("modified",0)));
Assert(Has(note,Comment("modified",20)),"comment move and edit");
var sameMove=Merge(Graph(Comment("abc",0)),Graph(Comment("abc",40)),Graph(Comment("abc",20)),_=>false);
Assert(issues.Count==1&&Has(sameMove,Comment("abc",40)),"different comment moves");
Console.WriteLine($"PASS {count} synthetic assertions");
foreach(var arg in args)
{
    var root=File.ReadAllBytes(arg)[20..^4];
    int total=0,links=0;
    foreach(var section in Proto.Records(root,10))
    foreach(var record in Proto.Records(section,1).Concat(Proto.Records(section,4)))
    {
        Assert(Merge(record,record,record).SequenceEqual(record),"exact graph preservation");
        var numbers=Nodes(record).Select(n=>Proto.Number(n,1)).Order().ToArray();
        if(numbers.Length>0)
        {
            ulong fresh=1;
            var occupied=numbers.ToHashSet();
            while(occupied.Contains(fresh))fresh++;
            var remapped=RoomGraphMerge.Remap(record,new Dictionary<ulong,ulong>{{numbers[0],fresh}});
            var restoredGraph=RoomGraphMerge.Remap(remapped,new Dictionary<ulong,ulong>{{fresh,numbers[0]}});
            Assert(restoredGraph.SequenceEqual(record),"actual graph remap roundtrip");
        }
        total++;
        links+=Nodes(record).SelectMany(n=>Proto.Records(n,4)).Sum(p=>Proto.Records(p,5).Count());
    }
    Console.WriteLine($"PASS {Path.GetFileName(arg)}: {total} graph records, {links} connections");
}
