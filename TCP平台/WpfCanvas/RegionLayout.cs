using System.Collections;
using System.Windows;

internal static partial class GraphLayout
{
    private const double MinimumGap=4;
    private const int MaxLayoutPasses=256;
    private const int MaxPortSweeps=64;

    private static double Gutter(Rect a,Rect b,double spread=1)
    {
        double size=Math.Sqrt(Math.Min(a.Width,b.Width)*Math.Min(a.Height,b.Height));
        return Math.Max(MinimumGap,spread*size/7);
    }

    private static void IncludePinReferences(Dictionary<uint,Node> nodes)
    {
        string method=EditorProfile.Get("pinReferences"),peer=EditorProfile.Get("pinPeerNodeId"),direction=EditorProfile.Get("pinDirection");
        foreach(var n in nodes.Values){
            foreach(var pin in (IEnumerable)n.Model){
                var refs=pin.GetType().GetMethod(method,Any)!.Invoke(pin,null)!;
                int count=(int)P(refs,"Count");
                if(count==0)continue;
                var port=P(P(pin,"index"),"Value");
                int kind=Convert.ToInt32(port.GetType().GetField(direction,Any)!.GetValue(port));
                if(kind is <1 or >4)continue;
                bool output=kind is 2 or 4;int weight=kind<=2?4:1;
                var item=refs.GetType().GetProperty("Item",Any)!;
                for(int i=0;i<count;i++){
                    var reference=item.GetValue(refs,[i])!;
                    uint id=(uint)reference.GetType().GetField(peer,Any)!.GetValue(reference)!;
                    if(!nodes.TryGetValue(id,out var other) || n==other ||
                        n.Links.Any(l=>l.Other==other && l.Forward==output && l.Weight==weight))continue;
                    // A model-only reference has no measured port. Keep its dependency
                    // without guessing a visible pin from another graph or asset.
                    var from=output?n:other;var to=output?other:n;
                    double a=from.Box.Height/2,b=to.Box.Height/2;
                    from.Links.Add((to,a-b,true,weight));to.Links.Add((from,b-a,false,weight));
                    from.PortHeights.Add(a);to.PortHeights.Add(b);
                    from.PortXs.Add((from.Box.Width,0));to.PortXs.Add((0,from.Box.Width));
                }
            }
        }
    }

    private sealed record Wire(Node From,Node To,double OutY,double InY,double OutX,double InX,int Weight,bool Ordered,bool PrivateInput)
    {
        public double Lead=>From.Box.Width-OutX+InX;
        public bool Visible=true;
        public double OriginalTurn;
    }
    private sealed class Region
    {
        public readonly List<Node> Order;
        public readonly HashSet<Node> Members;
        public readonly List<Wire> Wires=[];
        public readonly Dictionary<Node,HashSet<Node>> Siblings=[];
        public readonly Node Anchor;
        public Region(List<Node> members,Dictionary<Node,int>? fullRank){
            Members=members.ToHashSet();
            Order=fullRank==null?Blocks(members,false).SelectMany(OrderCycle).ToList():members.OrderBy(n=>fullRank[n]).ToList();
            var rank=Order.Select((n,i)=>(n,i)).ToDictionary(p=>p.n,p=>p.i);
            Anchor=Spatial(Order).FirstOrDefault(n=>n.Links.Any(l=>l.Forward && l.Weight>1) && n.Links.All(l=>l.Forward))??Spatial(Order).First();
            foreach(var n in Order){
                Siblings.TryAdd(n,[]);
                var branches=n.Links.Where(l=>l.Forward && l.Weight>1 && rank.ContainsKey(l.Other) && rank[n]<rank[l.Other])
                    .Select(l=>l.Other).Distinct().ToList();
                foreach(var a in branches){
                    if(!Siblings.TryGetValue(a,out var set))Siblings[a]=set=[];
                    foreach(var b in branches)if(a!=b)set.Add(b);
                }
                for(int i=0;i<n.Links.Count;i++){
                    var l=n.Links[i];
                    if(!l.Forward && rank.ContainsKey(l.Other))continue;
                    var from=l.Forward?n:l.Other;var to=l.Forward?l.Other:n;
                    double port=i<n.PortHeights.Count?n.PortHeights[i]:n.Box.Height/2;
                    var ordering=fullRank??rank;bool ordered=ordering[from]<ordering[to];
                    double sx=from.Box.Width,tx=0;
                    if(i<n.PortXs.Count){
                        var ends=n.PortXs[i];(sx,tx)=l.Forward?ends:(ends.Peer,ends.Own);
                    }
                    var wire=new Wire(from,to,l.Forward?port:port-l.Offset,l.Forward?port-l.Offset:port,sx,tx,l.Weight,ordered,
                        from.Links.All(e=>e.Weight==1) && from.Links.Where(e=>e.Forward).Select(e=>e.Other).Distinct().Take(2).Count()==1);
                    wire.Visible=i<n.VisibleLinks;
                    wire.OriginalTurn=CurveFor(wire).Turn;
                    Wires.Add(wire);
                }
            }
        }
        public Rect Bounds()=>Order.Select(BoxAt).Aggregate(Rect.Union);
        public Point[] Capture()=>Order.Select(n=>new Point(n.X,n.Y)).ToArray();
        public void Restore(Point[] positions){
            for(int i=0;i<Order.Count;i++){Order[i].X=positions[i].X;Order[i].Y=positions[i].Y;}
        }
    }

    // A region pays for its best neighbouring alignment. Sorted alternatives
    // let a trial account for both its own parent and all affected children.
    private sealed class Packing
    {
        private readonly Rect[] boxes;
        private readonly Rect[][] cards;
        private readonly List<Region> regions;
        private readonly SortedSet<(double Cost,int Parent)>[] alternatives;
        public Packing(List<Region> regions){
            this.regions=regions;cards=regions.Select(r=>r.Order.Select(BoxAt).ToArray()).ToArray();
            boxes=regions.Select(r=>r.Bounds()).ToArray();
            alternatives=boxes.Select(_=>new SortedSet<(double,int)>()).ToArray();
            for(int i=1;i<boxes.Length;i++)for(int j=0;j<i;j++)
                alternatives[i].Add((Distance(boxes[j],cards[j],boxes[i]),j));
        }

        private static Vector Side(Rect a,Rect b,int side){
            double g=Gutter(a,b);
            return side switch{
                0=>new Point(a.Left,a.Bottom+g)-b.TopLeft,
                1=>new Point(a.Right+g,a.Top)-b.TopLeft,
                2=>new Point(a.Left,a.Top-b.Height-g)-b.TopLeft,
                _=>new Point(a.Left-b.Width-g,a.Top)-b.TopLeft
            };
        }
        private static IEnumerable<Vector> Slots(Rect a,Rect[] occupied,Rect b){
            for(int side=0;side<4;side++)yield return Side(a,b,side);
            if(occupied.Length<2 || a.Height<=b.Height)yield break;
            double gutter=Gutter(a,b);
            for(int band=0;band<=4;band++){
                double y=a.Top+(a.Height-b.Height)*band/4,right=a.Left;
                foreach(var p in occupied)if(p.Top<y+b.Height+gutter && p.Bottom+gutter>y)right=Math.Max(right,p.Right);
                if(right+gutter+b.Width/2<a.Right)yield return new Point(right+gutter,y)-b.TopLeft;
            }
        }
        private static double Expansion(Rect a,Rect b){
            var both=Rect.Union(a,b);
            return both.Width-Math.Max(a.Width,b.Width)+both.Height-Math.Max(a.Height,b.Height);
        }
        private static double Distance(Rect a,Rect[] occupied,Rect b){
            return Slots(a,occupied,b).Min(v=>v.Length)+0.4*Expansion(a,b);
        }
        public IEnumerable<Vector> Targets(int i,Rect bounds){
            foreach(var parent in alternatives[i].Take(2)){
                var a=boxes[parent.Parent];
                var slots=Slots(a,cards[parent.Parent],bounds).ToArray();
                yield return slots.MinBy(v=>v.LengthSquared);
                yield return slots.MinBy(v=>Expansion(a,Rect.Offset(bounds,v)) + 0.1*v.Length);
            }
        }
        public Func<Rect,double> IncidentCost(int i){
            var remaining=new double[boxes.Length];
            for(int j=i+1;j<boxes.Length;j++){
                remaining[j]=double.PositiveInfinity;
                foreach(var value in alternatives[j])if(value.Parent!=i){remaining[j]=value.Cost;break;}
            }
            return bounds=>{
                double cost=i==0?0:double.PositiveInfinity;
                for(int j=0;j<i;j++)cost=Math.Min(cost,Distance(boxes[j],cards[j],bounds));
                if(i+1<boxes.Length){
                    var layout=regions[i].Order.Select(BoxAt).ToArray();
                    for(int j=i+1;j<boxes.Length;j++)cost+=Math.Min(remaining[j],Distance(bounds,layout,boxes[j]));
                }
                return cost;
            };
        }
        public void Update(int i,Rect bounds){
            var layout=regions[i].Order.Select(BoxAt).ToArray();
            if(bounds==boxes[i] && layout.SequenceEqual(cards[i]))return;
            for(int j=i+1;j<boxes.Length;j++){
                alternatives[j].Remove((Distance(boxes[i],cards[i],boxes[j]),i));
                alternatives[j].Add((Distance(bounds,layout,boxes[j]),i));
            }
            alternatives[i].Clear();
            for(int j=0;j<i;j++)alternatives[i].Add((Distance(boxes[j],cards[j],bounds),j));
            boxes[i]=bounds;cards[i]=layout;
        }
    }

    private static bool TooClose(Rect a,Rect b)=>
        a.Left<b.Right+MinimumGap && b.Left<a.Right+MinimumGap &&
        a.Top<b.Bottom+MinimumGap && b.Top<a.Bottom+MinimumGap;

    private readonly record struct Grade(int Collisions,int Execution,int Data,double Cost,int NewSharpTurns=0)
    {
        public bool Better(Grade other){
            if(Collisions!=other.Collisions)return Collisions<other.Collisions;
            if(Execution!=other.Execution)return Execution<other.Execution;
            if(Data!=other.Data)return Data<other.Data;
            if(NewSharpTurns!=other.NewSharpTurns)return NewSharpTurns<other.NewSharpTurns;
            return Cost<other.Cost;
        }
    }

    // The default 7.2 wire has symmetric horizontal Bézier handles. Its tangent
    // reaches the largest departure from horizontal at t=1/2, including turnback.
    private readonly record struct WireCurve(double X,double Y,double Dx,double Dy,double Handle)
    {
        public double Turn=>Dy==0 && Dx>=0?0:Math.Atan2(Math.Abs(Dy),Dx-Handle);
        public Point At(double t){
            double ease=t*t*(3-2*t);
            return new(X+Dx*ease+3*t*(1-t)*(1-2*t)*Handle,Y+Dy*ease);
        }
    }
    private static WireCurve CurveFor(Wire e){
        double x=e.From.X+e.OutX,y=e.From.Y+e.OutY,dx=e.To.X+e.InX-x,dy=e.To.Y+e.InY-y;
        double distance=Math.Sqrt(dx*dx+dy*dy);
        return new(x,y,dx,dy,Math.Max(dx/2,Math.Sqrt(distance*Math.Clamp(distance/2,1,80))));
    }
    private static double EdgeCost(Wire e,WireCurve curve)
    {
        double dx=e.To.X-e.From.X-e.From.Box.Width,gap=Math.Max(MinimumGap,Math.Abs(dx));
        double rise=Math.Abs(e.From.Y+e.OutY-e.To.Y-e.InY),opt=Gutter(e.From.Box,e.To.Box);
        double stretch=1+(e.PrivateInput?0.8/e.Weight:0);
        double spacing=stretch*gap+opt*opt/gap+0.25*rise*rise/(gap+e.Lead+0.35*rise);
        double turn=e.Visible?curve.Turn:0;
        // A long straight span should not buy an abrupt hook on a short input.
        return e.Weight*(opt*Math.Log(1+spacing/opt)+stretch*rise+4*opt*turn*turn);
    }

    // Solve the derivative of the spacing cost on [MinimumGap, upper].
    // The cost is convex in positive gap at a fixed port height difference.
    private static double BestGap(Wire e)
    {
        double rise=Math.Abs(e.From.Y+e.OutY-e.To.Y-e.InY),opt=Gutter(e.From.Box,e.To.Box);
        double stretch=1+(e.PrivateInput?0.8/e.Weight:0);
        if(rise==0)return Math.Max(MinimumGap,opt/Math.Sqrt(stretch));
        double lo=MinimumGap,hi=Math.Max(lo,Math.Sqrt(opt*opt+rise*rise/4));
        for(int i=0;i<24;i++){
            double g=(lo+hi)/2,a=opt/g,b=rise/(g+e.Lead+0.35*rise);
            if(stretch<a*a+b*b/4)lo=g;else hi=g;
        }
        return (lo+hi)/2;
    }

    private static double Obstruction(Wire e,WireCurve curve,Node p)
    {
        if(!e.Visible || e.Weight>1 || p==e.From || p==e.To)return 0;
        double left=p.X+1,right=p.X+p.Box.Width-1,top=p.Y+1,bottom=p.Y+p.Box.Height-1;
        double x=curve.X,y=curve.Y,endX=x+curve.Dx,endY=y+curve.Dy;
        if(left>=right || top>=bottom || top>=Math.Max(y,endY) || bottom<=Math.Min(y,endY) ||
            left>=Math.Max(endX,x+curve.Handle) || right<=Math.Min(x,endX-curve.Handle))return 0;
        static bool Clip(double a,double delta,double min,double max,ref double lo,ref double hi){
            if(delta==0)return a>min && a<max;
            double t0=(min-a)/delta,t1=(max-a)/delta;
            lo=Math.Max(lo,Math.Min(t0,t1));hi=Math.Min(hi,Math.Max(t0,t1));return lo<hi;
        }
        double inside=0;
        for(int i=1;i<=8;i++){
            var q=curve.At(i/8d);double dx=q.X-x,dy=q.Y-y,lo=0,hi=1;
            if(Clip(x,dx,left,right,ref lo,ref hi) && Clip(y,dy,top,bottom,ref lo,ref hi))
                inside+=(hi-lo)*Math.Sqrt(dx*dx+dy*dy);
            x=q.X;y=q.Y;
        }
        double scale=Gutter(e.From.Box,e.To.Box);
        return e.Weight*2*scale*inside/(scale+inside);
    }

    private static Grade Quality(Region r,List<Rect> obstacles,Node? only=null)
    {
        int collisions=0,execution=0,data=0,newSharpTurns=0;double cost=0;
        for(int i=0;i<r.Order.Count;i++){
            var n=r.Order[i];if(only!=null && n!=only)continue;var b=BoxAt(n);
            foreach(var o in obstacles)if(TooClose(b,o))collisions++;
            for(int j=0;j<(only==null?i:r.Order.Count);j++){
                var p=r.Order[j];
                if(p==n)continue;
                if(TooClose(b,BoxAt(p)))collisions++;
                if(r.Siblings[n].Contains(p) && Math.Abs(n.Y-p.Y)<MinimumGap)execution++;
            }
        }
        foreach(var e in r.Wires){
            var a=e.From;var b=e.To;
            var curve=CurveFor(e);
            if(only!=null && only!=a && only!=b){cost+=Obstruction(e,curve,only);continue;}
            double dx=b.X-a.X-a.Box.Width;
            if(e.Ordered && dx<MinimumGap){if(e.Weight>1)execution++;else data++;}
            if(e.Visible && ((e.OriginalTurn<=Math.PI/18 && curve.Turn>Math.PI/9) ||
                (e.OriginalTurn<=Math.PI/2 && curve.Turn>Math.PI/2)))newSharpTurns+=e.Weight;
            cost+=EdgeCost(e,curve);
            foreach(var p in r.Order)cost+=Obstruction(e,curve,p);
        }
        return new(collisions,execution,data,cost,newSharpTurns);
    }

    private static void CanvasCandidate(Region r,double spread)
    {
        var rank=r.Order.Select((n,i)=>(n,i)).ToDictionary(p=>p.n,p=>p.i);
        foreach(var n in r.Order){
            var inputs=n.Links.Where(l=>!l.Forward && rank.TryGetValue(l.Other,out int i) && i<rank[n]).ToArray();
            foreach(var l in inputs){
                var p=l.Other;double baseGap=Gutter(p.Box,n.Box,spread),dy=p.Y-l.Offset-n.Y;
                n.X=Math.Max(n.X,p.X+p.Box.Width+Math.Sqrt(baseGap*baseGap+dy*dy*0.25));
            }
            var flow=inputs.Where(l=>l.Weight>1).Select(l=>l.Other.Y-l.Offset).Order().ToArray();
            if(flow.Length>0)n.Y=(flow[(flow.Length-1)/2]+flow[flow.Length/2])/2;
        }
        foreach(var n in r.Order.AsEnumerable().Reverse()){
            if(n.Links.Any(l=>l.Weight>1))continue;
            var targets=n.Links.Where(l=>l.Forward && rank.TryGetValue(l.Other,out int i) && i>rank[n]).ToList();
            if(targets.Count==0)continue;
            n.X=targets.Min(l=>l.Other.X-Gutter(n.Box,l.Other.Box,spread))-n.Box.Width;
            var ys=targets.Select(l=>l.Other.Y-l.Offset).Order().ToArray();n.Y=ys[ys.Length/2];
        }
    }

    private static void ClearRows(Region r)
    {
        var placed=new HashSet<Node>();
        foreach(var n in r.Order){
            var obstacles=placed.Select(BoxAt).ToList();
            foreach(var sibling in r.Siblings[n].Where(placed.Contains))
                obstacles.Add(new Rect(n.X,sibling.Y,n.Box.Width,sibling.Box.Height));
            n.Y+=VerticalShift([n],obstacles,0);
            placed.Add(n);
        }
    }

    // Resolve collisions in the original rows before considering layouts that
    // split them vertically. Project along actual dependency order so downstream
    // cards make room together and the saved port heights stay intact.
    private static void OpenRows(Region r){
        var placed=new List<Node>();
        foreach(var n in r.Order){
            foreach(var e in r.Wires.Where(e=>e.To==n && e.Ordered))
                n.X=Math.Max(n.X,e.From.X+e.From.Box.Width+MinimumGap+1.0/128);
            foreach(var p in placed){
                if(!TooClose(BoxAt(n),BoxAt(p)))continue;
                n.X=p.X+p.Box.Width+MinimumGap+1.0/128;
                // A push can encounter an earlier card on the same row.
                foreach(var other in placed.OrderBy(o=>o.X))
                    if(TooClose(BoxAt(n),BoxAt(other)))n.X=other.X+other.Box.Width+MinimumGap+1.0/128;
                break;
            }
            placed.Add(n);
        }
    }

    private static void PortRows(Region r,double compression)
    {
        var rows=r.Order.ToDictionary(n=>n,n=>new List<Node>{n});
        var initial=r.Order.ToDictionary(n=>n,n=>n.Y);
        foreach(var e in r.Wires.Where(e=>e.Ordered && rows.ContainsKey(e.From) && rows.ContainsKey(e.To))
            .OrderBy(e=>Math.Abs(initial[e.From]+e.OutY-initial[e.To]-e.InY)/e.Weight)){
            var a=rows[e.From];var b=rows[e.To];
            if(a==b)continue;
            double shift=e.From.Y+e.OutY-e.To.Y-e.InY;
            if(Math.Abs(shift)>Math.Min(e.From.Box.Height,e.To.Box.Height))continue;
            if(a.Any(p=>b.Any(q=>TooClose(BoxAt(p),new Rect(q.X,q.Y+shift,q.Box.Width,q.Box.Height)) ||
                (r.Siblings[p].Contains(q) && Math.Abs(p.Y-q.Y-shift)<MinimumGap))))continue;
            foreach(var q in b){q.Y+=shift;rows[q]=a;}
            a.AddRange(b);
        }
        var fixedBoxes=new List<Rect>();double origin=initial[r.Anchor];
        foreach(var row in rows.Values.Distinct().OrderBy(row=>row.Min(n=>initial[n])).ThenBy(row=>row.Min(n=>n.Layer))){
            var shifts=row.Select(n=>origin+(initial[n]-origin)*compression-n.Y).Order().ToArray();
            double dy=VerticalShift(row,fixedBoxes,shifts[shifts.Length/2]);
            foreach(var n in row){n.Y+=dy;fixedBoxes.Add(BoxAt(n));}
        }
    }

    private static void RefinePorts(Region r,List<Rect> obstacles)
    {
        var incident=r.Order.ToDictionary(n=>n,n=>r.Wires.Where(e=>e.From==n || e.To==n).ToArray());
        // Recheck only the terms affected by this card, including a previously
        // unrelated wire that would newly pass through it.
        for(int sweep=0;sweep<MaxPortSweeps;sweep++){
            bool improved=false;
            foreach(var n in sweep%2==0?r.Order.AsEnumerable().Reverse():r.Order.AsEnumerable()){
                if(n==r.Anchor || incident[n].Length==0)continue;
                var start=new Point(n.X,n.Y);var best=start;var bestGrade=Quality(r,obstacles,n);
                var xs=new HashSet<double>();var ys=new HashSet<double>();double sum=0,weight=0;
                foreach(var e in incident[n]){
                    bool incoming=e.To==n;
                    double y=incoming?e.From.Y+e.OutY-e.InY:e.To.Y+e.InY-e.OutY;
                    ys.Add(y);sum+=e.Weight*y;weight+=e.Weight;
                    double gap=BestGap(e);
                    xs.Add(incoming?e.From.X+e.From.Box.Width+gap:e.To.X-n.Box.Width-gap);
                }
                ys.Add(sum/weight);
                void Trial(double x,double y){
                    n.X=x;n.Y=y;
                    var grade=Quality(r,obstacles,n);
                    if(grade.Collisions==0 && grade.Better(bestGrade)){bestGrade=grade;best=new Point(x,y);}
                }
                foreach(var y in ys)Trial(start.X,y);
                double chosenY=best.Y;n.X=start.X;n.Y=chosenY;
                foreach(var e in incident[n]){
                    double gap=BestGap(e);
                    xs.Add(e.To==n?e.From.X+e.From.Box.Width+gap:e.To.X-n.Box.Width-gap);
                }
                foreach(var x in xs){Trial(x,chosenY);if(chosenY!=start.Y)Trial(x,start.Y);}
                n.X=best.X;n.Y=best.Y;improved|=best!=start;
            }
            if(!improved)break;
        }
    }

    // A card between producers and consumers can slide across the full legal
    // interval. Search both axes together: the ideal port height at the current
    // X can be obstructed even when the same height is free farther along the row.
    private static void SlideBetweenPorts(Region r,List<Rect> obstacles){
        const double padding=MinimumGap+1.0/128;
        foreach(var n in r.Order.Where(n=>n!=r.Anchor)){
            var inputs=r.Wires.Where(e=>e.Ordered && e.To==n).ToArray();
            var outputs=r.Wires.Where(e=>e.Ordered && e.From==n).ToArray();
            if(inputs.Length==0 || outputs.Length==0)continue;
            double left=inputs.Max(e=>e.From.X+e.From.Box.Width)+padding;
            double right=outputs.Min(e=>e.To.X)-n.Box.Width-padding;
            if(left>right)continue;
            var origin=new Point(n.X,n.Y);var best=origin;var score=Quality(r,obstacles,n);
            var xs=new HashSet<double>{Math.Clamp(n.X,left,right),left,right};
            for(int k=1;k<4;k++)xs.Add(left+(right-left)*k/4);
            var heights=inputs.Select(e=>e.From.Y+e.OutY-e.InY).Concat(outputs.Select(e=>e.To.Y+e.InY-e.OutY)).Distinct().ToArray();
            var ys=new HashSet<double>(heights){origin.Y,heights.Average()};
            foreach(var y in heights){
                double a=inputs.Average(e=>Math.Abs(e.From.Y+e.OutY-e.InY-y));
                double b=outputs.Average(e=>Math.Abs(e.To.Y+e.InY-e.OutY-y));
                if(a+b>0)xs.Add(left+(right-left)*a/(a+b));
            }
            var fixedBoxes=obstacles.Concat(r.Order.Where(p=>p!=n).Select(BoxAt)).ToArray();
            foreach(var x in xs){
                var blocked=fixedBoxes.Where(b=>x<b.Right+padding && x+n.Box.Width>b.Left-padding)
                    .Select(b=>(Lo:b.Top-padding-n.Box.Height,Hi:b.Bottom+padding)).OrderBy(b=>b.Lo);
                double low=double.NegativeInfinity;
                void SearchBand(double lo,double hi){
                    if(lo>hi)return;
                    foreach(double y in ys.Select(v=>Math.Clamp(v,lo,hi)).Distinct()){
                        n.X=x;n.Y=y;
                        var grade=Quality(r,obstacles,n);
                        if(grade.Collisions==0 && grade.Better(score)){score=grade;best=new Point(x,y);}
                    }
                }
                foreach(var interval in blocked){
                    if(interval.Hi<=low)continue;
                    SearchBand(low,interval.Lo);
                    low=Math.Max(low,interval.Hi);
                }
                SearchBand(low,double.PositiveInfinity);
            }
            n.X=best.X;n.Y=best.Y;
        }
    }

    private static void Plan(HashSet<Node> nodes,List<Rect> fixedBoxes)
    {
        if(nodes.Count==0)return;
        foreach(var n in nodes){
            n.X=n.Box.X;n.Y=n.Box.Y;
            foreach(var l in n.Links.Where(l=>!nodes.Contains(l.Other))){l.Other.X=l.Other.Box.X;l.Other.Y=l.Other.Box.Y;}
        }
        Dictionary<Node,int>? fullRank=null;
        if(nodes.Any(n=>n.Links.Any(l=>!nodes.Contains(l.Other)))){
            var connected=nodes.ToHashSet();var queue=connected.ToList();
            for(int i=0;i<queue.Count;i++)foreach(var l in queue[i].Links)if(connected.Add(l.Other))queue.Add(l.Other);
            fullRank=Blocks(connected,false).SelectMany(OrderCycle).Select((n,i)=>(n,i)).ToDictionary(p=>p.n,p=>p.i);
        }
        var seen=new HashSet<Node>();var regions=new List<Region>();
        foreach(var seed in Spatial(nodes)){
            if(!seen.Add(seed))continue;
            List<Node> component=[seed];
            for(int i=0;i<component.Count;i++)foreach(var l in component[i].Links)
                if(nodes.Contains(l.Other) && seen.Add(l.Other))component.Add(l.Other);
            regions.Add(new Region(component,fullRank));
        }
        regions=regions.OrderByDescending(r=>r.Order.Count)
            .ThenByDescending(r=>r.Order.Sum(n=>n.Box.Width*n.Box.Height)).ToList();
        var packing=new Packing(regions);
        // First optimize the shape of each region. Then evaluate rigid translations
        // again with the final sizes of its neighbours. Every move is scored in place.
        for(int pass=0;pass<MaxLayoutPasses;pass++){
            bool improved=false;
            foreach(bool translateOnly in new[]{false,true})for(int i=0;i<regions.Count;i++){
                var r=regions[i];
                var obstacles=new List<Rect>(fixedBoxes);
                foreach(var other in regions.Where(o=>o!=r))obstacles.AddRange(other.Order.Select(BoxAt));
                improved|=Optimize(r,obstacles,packing,i,translateOnly,pass==0);
                packing.Update(i,r.Bounds());
            }
            if(!improved)break;
        }
        foreach(var r in regions){
            var obstacles=new List<Rect>(fixedBoxes);
            foreach(var other in regions.Where(o=>o!=r))obstacles.AddRange(other.Order.Select(BoxAt));
            var result=Quality(r,obstacles);
            if(result.Collisions!=0 || result.Execution!=0 || result.Data!=0)
                throw new InvalidOperationException("当前整理范围内找不到同时满足连线先后、分支分行和最小净空的位置。可扩大框选范围。");
        }
    }

    private static bool Optimize(Region r,List<Rect> obstacles,Packing packing,int regionIndex,bool translateOnly,bool firstPass)
    {
        var original=r.Capture();var best=original;var baseline=Quality(r,obstacles);
        var between=packing.IncidentCost(regionIndex);
        var startingGrade=baseline with {Cost=baseline.Cost+between(r.Bounds())};
        var bestGrade=startingGrade;
        Point anchor=new(r.Anchor.X,r.Anchor.Y);
        void TryShape(bool changed){
            var shape=r.Capture();
            Vector home=anchor-new Point(r.Anchor.X,r.Anchor.Y);
            var shifts=new List<Vector>{home};
            shifts.AddRange(packing.Targets(regionIndex,r.Bounds()));
            foreach(var wanted in shifts){
                r.Restore(shape);
                if(FeasibleShift(r,obstacles,wanted) is not {} delta)continue;
                bool representable=true;
                foreach(var n in r.Order){
                    double x=n.X+delta.X,y=n.Y+delta.Y;
                    float storedX=(float)(n.Original.X+(x-n.Box.X)),storedY=(float)(n.Original.Y+(y-n.Box.Y));
                    if(!float.IsFinite(storedX) || !float.IsFinite(storedY)){representable=false;break;}
                    n.X=x==n.Box.X?x:storedX+(n.Box.X-n.Original.X);
                    n.Y=y==n.Box.Y?y:storedY+(n.Box.Y-n.Original.Y);
                }
                if(!representable)continue;
                var local=Quality(r,obstacles);
                if(local.Collisions!=0 || (changed && !local.Better(baseline)))continue;
                var total=local with {Cost=local.Cost+between(r.Bounds())};
                if(total.Better(bestGrade)){bestGrade=total;best=r.Capture();}
            }
            r.Restore(shape);
        }
        TryShape(false);
        if(!translateOnly && r.Order.Count>1){
            r.Restore(original);OpenRows(r);TryShape(true);
            foreach(double spread in new[]{0.75,1.0,1.5}){
                if(firstPass){
                    foreach(var n in r.Order){n.X=0;n.Y=0;}
                    LayoutComponent(r.Order,spread);ClearRows(r);TryShape(true);
                }
                r.Restore(original);
                CanvasCandidate(r,spread);ClearRows(r);TryShape(true);
            }
            // Preserve existing fan/merge rows as a competing layout. Project
            // within a row only when doing so improves its actual port geometry.
            foreach(double compression in new[]{0.82,1.0}){
                r.Restore(original);
                PortRows(r,compression);TryShape(true);
            }
            if(firstPass){r.Restore(best);SlideBetweenPorts(r,obstacles);TryShape(true);}
            r.Restore(best);RefinePorts(r,obstacles);TryShape(true);
            if(bestGrade.Collisions!=0 || bestGrade.Execution!=0 || bestGrade.Data!=0){
                // Narrow selection between fixed ports: reserve exactly the legal
                // minimum in X, then separate sibling tracks in Y.
                foreach(var n in r.Order){
                    n.X=0;n.Y=n.Box.Y;
                    foreach(var e in r.Wires.Where(e=>e.To==n && e.Ordered && r.Members.Contains(e.From)))
                        n.X=Math.Max(n.X,e.From.X+e.From.Box.Width+MinimumGap+1.0/128);
                }
                ClearRows(r);TryShape(true);
            }
        }
        r.Restore(best);
        if(bestGrade.Better(startingGrade)){
            EditorEvents.Log("layout",translateOnly?"RegionPlacement":"RegionLayout",
                $"{r.Order.Count} nodes: {startingGrade} -> {bestGrade}");
            return true;
        }
        return false;
    }

    private static Vector? FeasibleShift(Region r,List<Rect> obstacles,Vector wanted)
    {
        double left=double.NegativeInfinity,right=double.PositiveInfinity;
        foreach(var e in r.Wires.Where(e=>e.Ordered)){
            if(!r.Members.Contains(e.From))left=Math.Max(left,e.From.X+e.From.Box.Width+MinimumGap-e.To.X);
            if(!r.Members.Contains(e.To))right=Math.Min(right,e.To.X-MinimumGap-e.From.X-e.From.Box.Width);
        }
        if(left>right)return null;
        double x0=Math.Clamp(wanted.X,left,right),y0=wanted.Y;
        Rect At(Node n,double x,double y)=>new(n.X+x,n.Y+y,n.Box.Width,n.Box.Height);
        var xs=new HashSet<double>{x0};
        if(double.IsFinite(left))xs.Add(left);
        if(double.IsFinite(right))xs.Add(right);
        bool blocked=false;
        foreach(var n in r.Order)foreach(var o in obstacles){
            if(!TooClose(At(n,x0,y0),o))continue;
            blocked=true;xs.Add(Math.Clamp(o.Left-n.Box.Width-MinimumGap-1.0/128-n.X,left,right));
            xs.Add(Math.Clamp(o.Right+MinimumGap+1.0/128-n.X,left,right));
        }
        if(!blocked)return new Vector(x0,y0);
        Vector? best=null;double distance=double.PositiveInfinity;
        foreach(double x in xs.OrderBy(p=>Math.Abs(p-x0))){
            if((x-x0)*(x-x0)>=distance)break;
            var spans=from n in r.Order from o in obstacles
                where n.X+x<o.Right+MinimumGap && n.X+n.Box.Width+x>o.Left-MinimumGap
                let lo=o.Top-n.Y-n.Box.Height-MinimumGap-1.0/128 orderby lo select (lo,hi:o.Bottom+MinimumGap+1.0/128-n.Y);
            double next=double.NegativeInfinity;
            void Consider(double low,double high){
                if(low>high)return;
                var shift=new Vector(x,Math.Clamp(y0,low,high));var cost=(shift-new Vector(x0,y0)).LengthSquared;
                if(cost<distance){distance=cost;best=shift;}
            }
            foreach(var span in spans){
                if(span.hi<=next)continue;Consider(next,span.lo);next=Math.Max(next,span.hi);
            }
            Consider(next,double.PositiveInfinity);
        }
        return best;
    }
}
