using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

static void Check(bool ok,string name)
{
    if (!ok) throw new Exception("Failed: " + name);
}

using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
var ct=timeout.Token;
int visits=0, connections=0;
var message=Encoding.UTF8.GetBytes("多人协作 · mixed-test");
async Task Echo(SslStream channel,CancellationToken token)
{
    Check(channel.IsAuthenticated && channel.IsEncrypted && channel.IsSigned,"server TLS");
    Interlocked.Increment(ref visits);
    Interlocked.Increment(ref connections);
    try
    {
        var data=new byte[message.Length];
        await channel.ReadExactlyAsync(data,token);
        await channel.WriteAsync(data,token);
    }
    finally { Interlocked.Decrement(ref connections); }
}
await using var room=new RoomTransport(IPAddress.Loopback,0,Echo);
var ticket=room.Invitation;
var port=int.Parse(ticket.Split(':')[2]);
Check(port>0,"dynamic port");
async Task RoundTrip()
{
    await using var peer=await RoomTransport.Connect(ticket,ct);
    Check(peer.IsAuthenticated && peer.IsEncrypted && peer.IsSigned,"client TLS");
    await peer.WriteAsync(message,ct);
    var data=new byte[message.Length];
    await peer.ReadExactlyAsync(data,ct);
    Check(data.SequenceEqual(message),"round trip");
}
async Task Reject(string invalid)
{
    int prior=visits;
    try
    {
        await using var denied=await RoomTransport.Connect(invalid,ct);
        throw new Exception("Unexpected acceptance");
    }
    catch (Exception e) when (e is AuthenticationException or IOException or SocketException or ArgumentException)
    {
        Check(!e.ToString().Contains(ticket) && !e.ToString().Contains(invalid),"secret leak");
        Check(prior==visits,"unauthorized traffic reached handler");
    }
}
await RoundTrip();
Console.WriteLine("PASS: real loopback TLS echo");
await using (var other=new RoomTransport(IPAddress.Loopback,0,Echo))
{
    var parts=ticket.Split(':');
    var wrong=other.Invitation.Split(':');
    await Reject(string.Join(':',parts[..4].Append(wrong[4])));
    parts[3]=wrong[3];
    await Reject(string.Join(':',parts));
    await Reject("MSP1:localhost:999:invalid:invalid");
    await Reject(ticket+"ignored");
}
Console.WriteLine("PASS: wrong credential, wrong certificate, invalid endpoint/format");
await Task.WhenAll(Enumerable.Range(0,10).Select(_=>RoundTrip()));
await Task.Delay(250,ct);
int Handles(){GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();using var p=Process.GetCurrentProcess();return p.HandleCount;}
var before=Handles();
for (int i=0;i<100;i++) await RoundTrip();
await Task.Delay(400,ct);
var after=Handles();
Check(visits==111 && connections==0,"correct completed connection count");
Check(after-before<45,"unbounded handle growth");
Console.WriteLine($"PASS: 10 concurrent + 100 reconnects, active={connections}, handles {before}->{after}");
var pending=Enumerable.Range(0,16).Select(_=>new TcpClient()).ToArray();
try
{
    foreach (var client in pending) await client.ConnectAsync(IPAddress.Loopback,port,ct);
    await Task.Delay(400,ct);
    await Reject(ticket);
    var timer2=Stopwatch.StartNew();
    foreach (var client in pending)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(16));
        try { Check(await client.GetStream().ReadAsync(new byte[1],deadline.Token)==0,"slow peer expired"); }
        catch (IOException) { }
    }
    Check(timer2.Elapsed<TimeSpan.FromSeconds(16),"bounded handshake lifetime");
    await RoundTrip();
    Console.WriteLine("PASS: 16 pending handshakes, refused excess peer, released all and accepted new connection");
}
finally { foreach(var peer in pending)peer.Dispose(); }
using var slow=new TcpClient();
await slow.ConnectAsync(IPAddress.Loopback,port,ct);
using var blocked=await RoomTransport.Connect(ticket,ct);
var timer=Stopwatch.StartNew();
await Task.WhenAll(room.DisposeAsync().AsTask(),room.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(5),ct);
Check(connections==0 && room.Invitation=="","room disposal");
timer.Stop();
await Reject(ticket);
Console.WriteLine($"PASS: close interrupted incomplete handshake and pending read in {timer.ElapsedMilliseconds} ms");
await using(var fresh=new RoomTransport(IPAddress.Loopback,port,Echo))
{
    await Reject(ticket);
    Check(fresh.Invitation!=ticket,"new invitation when reopening port");
}
var start=Handles();
for(int i=0;i<25;i++)
{
    await using var fresh=new RoomTransport(IPAddress.Loopback,0,Echo);
    ticket=fresh.Invitation;
    await RoundTrip();
}
await Task.Delay(400,ct);
var final=Handles();
Check(connections==0 && final-start<45,"room key and socket handle reclamation");
Console.WriteLine($"PASS: previous invitation rejected after rebind, 25 new rooms, handles {start}->{final}");
