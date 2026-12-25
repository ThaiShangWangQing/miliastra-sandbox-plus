using System.Buffers.Binary;
using System.Net.Sockets;
using System.Threading.Channels;

internal sealed class SessionTransport : IAsyncDisposable
{
    private static readonly bool tracing=Environment.GetEnvironmentVariable("BEYOND_EDITOR_TRACE")=="1";
    private static void Trace(string direction,ushort command,int length)
    {
        if(tracing) Console.Error.WriteLine($"{DateTimeOffset.Now:HH:mm:ss.fff} {direction} {command} {length}");
    }
    private readonly NetworkStream stream;
    private readonly SemaphoreSlim writeLock=new(1,1);
    private readonly CancellationTokenSource closing=new();
    private readonly TaskCompletionSource handshake=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<(ushort Command,byte[] Body,long Received)> requests=Channel.CreateBounded<(ushort,byte[],long)>(
        new BoundedChannelOptions(8) {SingleWriter=true,SingleReader=true,AllowSynchronousContinuations=false});
    private readonly Task reading;

    internal SessionTransport(Socket socket)
    {
        stream=new NetworkStream(socket,ownsSocket:true);
        reading=Task.Run(ReadFrames);
    }

    internal IAsyncEnumerable<(ushort Command,byte[] Body,long Received)> Requests()=>requests.Reader.ReadAllAsync();

    private async Task ReadFrames()
    {
        Exception? failure=null;
        var token=closing.Token;
        try
        {
            var length=new byte[4];
            bool first=true;
            while(!token.IsCancellationRequested)
            {
                await stream.ReadExactlyAsync(length,token);
                int size=BinaryPrimitives.ReadInt32BigEndian(length);
                if(size is <10 or >67108864) break;
                var frame=new byte[size];
                await stream.ReadExactlyAsync(frame,token);
                if(BinaryPrimitives.ReadUInt16BigEndian(frame)!=0x656 ||
                    BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(size-2))!=0x666) break;
                ushort command=BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(2));
                Trace("recv",command,size);
                if(first && command!=1001 && command!=LocalValidationChannel.RequestCommand) break;
                first=false;
                if(command==0 && size==10)
                {
                    await handshake.Task.WaitAsync(token);
                    await SendAsync(0,[],10);
                    continue;
                }
                if(command!=0 && BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(4))!=size-10) break;
                // WPF publishes 1016 periodically. The offline host has no consumer
                // for it. A busy import must not let these frames fill the business
                // queue and block the next heartbeat on the same TCP stream.
                if(command==1016) continue;
                var body=frame[8..^2];
                for(int i=0;i<body.Length;i++) body[i]^=0xea;
                await requests.Writer.WriteAsync((command,body,System.Diagnostics.Stopwatch.GetTimestamp()),token);
            }
        }
        catch(EndOfStreamException) { }
        catch(OperationCanceledException) when(token.IsCancellationRequested) { }
        catch(Exception ex) when(ex is IOException or SocketException or ObjectDisposedException) { failure=ex; }
        finally { requests.Writer.TryComplete(failure); }
    }

    internal static byte[] Frame(ushort command,byte[] body,int? control=null)
    {
        var frame=new byte[checked(body.Length+14)];
        BinaryPrimitives.WriteInt32BigEndian(frame,body.Length+10);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4),0x656);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(6),command);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(8),control??body.Length);
        for(int i=0;i<body.Length;i++) frame[12+i]=(byte)(body[i]^0xea);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(frame.Length-2),0x666);
        return frame;
    }

    internal async Task SendAsync(ushort command,byte[] body,int? control=null)
    {
        var frame=Frame(command,body,control);
        await writeLock.WaitAsync(closing.Token);
        try
        {
            await stream.WriteAsync(frame,closing.Token);
            Trace("sent",command,body.Length);
            if(command==1002) handshake.TrySetResult();
        }
        finally { writeLock.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        closing.Cancel();
        stream.Dispose();
        await reading;
        closing.Dispose();
        writeLock.Dispose();
    }
}
