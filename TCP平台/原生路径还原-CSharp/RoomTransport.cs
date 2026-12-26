using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

// A separate, explicitly started TLS endpoint. The game's local TCP endpoint
// and the editor-control pipes are never exposed to room participants.
internal sealed class RoomTransport : IAsyncDisposable
{
    private const int MaxClients = 16;
    private const int SecretBytes = 32;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(12);
    private static readonly SslApplicationProtocol Protocol = new("miliastra-room/2");
    private readonly Func<SslStream,CancellationToken,Task> handler;
    private readonly TcpListener listener;
    private readonly X509Certificate2 identity;
    private readonly SslStreamCertificateContext context;
    private readonly CancellationTokenSource lifetime = new();
    private readonly byte[] secret = RandomNumberGenerator.GetBytes(SecretBytes);
    private readonly object gate = new();
    private readonly Dictionary<Socket,Task> clients = [];
    private readonly Task accepting;
    private Task? stopping;

    // This string is a bearer credential. Never include it in an error message or log.
    internal string Invitation { get; private set; }

    private static bool IsAllowedAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var first = address.GetAddressBytes()[0];
        return first is > 0 and < 224;
    }

    private static X509Certificate2 CreateIdentity(IPAddress address)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Miliastra local room",key,HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(address);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature,true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection {new Oid("1.3.6.1.5.5.7.3.1")},false));
        var now = DateTimeOffset.UtcNow;
        using var cert = request.CreateSelfSigned(now.AddMinutes(-10),now.AddDays(2));
        // Schannel needs a key it can reopen. A normal, non-persisted PFX import
        // owns that key for the certificate's lifetime. No trust-store changes.
        byte[] pfx = cert.Export(X509ContentType.Pfx);
        try { return X509CertificateLoader.LoadPkcs12(pfx,(string?)null); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    internal RoomTransport(IPAddress address, int port, Func<SslStream,CancellationToken,Task> handler)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!IsAllowedAddress(address)) throw new ArgumentException("请选择具体的本机 IPv4 地址。");
        if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        this.handler = handler ?? throw new ArgumentNullException(nameof(handler));
        listener = new TcpListener(address,port);
        identity = CreateIdentity(address);
        try
        {
            context = SslStreamCertificateContext.Create(identity,null,offline:true);
            listener.ExclusiveAddressUse = true;
            listener.Start(MaxClients);
            int bound = ((IPEndPoint)listener.LocalEndpoint).Port;
            var pin = Base64Url.EncodeToString(identity.GetCertHash(HashAlgorithmName.SHA256));
            Invitation = $"MSP2:{address}:{bound.ToString(CultureInfo.InvariantCulture)}:{pin}:{Base64Url.EncodeToString(secret)}";
            accepting = AcceptAsync(lifetime.Token);
        }
        catch
        {
            listener.Stop();
            identity.Dispose();
            lifetime.Dispose();
            CryptographicOperations.ZeroMemory(secret);
            throw;
        }
    }

    private async Task AcceptAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try { client = await listener.AcceptSocketAsync(ct).ConfigureAwait(false); }
            catch (Exception e) when (ct.IsCancellationRequested &&
                e is OperationCanceledException or ObjectDisposedException or SocketException) { return; }
            catch (SocketException)
            {
                // Do not spin if the machine temporarily runs out of sockets.
                try { await Task.Delay(250,ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                continue;
            }
            lock (gate)
            {
                if (ct.IsCancellationRequested || clients.Count >= MaxClients)
                {
                    client.Dispose();
                    continue;
                }
                // The lock also covers removal in ServeAsync, even when a peer
                // closes synchronously before the TLS negotiation has started.
                clients.Add(client,Task.Run(()=>ServeAsync(client,ct)));
            }
        }
    }

    private async Task ServeAsync(Socket client,CancellationToken ct)
    {
        try
        {
            client.NoDelay=true;
            using var channel=new SslStream(new NetworkStream(client,ownsSocket:true),leaveInnerStreamOpen:false);
            using (var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                deadline.CancelAfter(HandshakeTimeout);
                await channel.AuthenticateAsServerAsync(new SslServerAuthenticationOptions {
                    ServerCertificateContext=context, ApplicationProtocols=[Protocol],
                    EnabledSslProtocols=SslProtocols.Tls12 | SslProtocols.Tls13,
                    AllowRenegotiation=false,AllowTlsResume=false
                },deadline.Token).ConfigureAwait(false);
                if (channel.NegotiatedApplicationProtocol!=Protocol) return;
                var presented=new byte[SecretBytes];
                bool accepted;
                try
                {
                    await channel.ReadExactlyAsync(presented,deadline.Token).ConfigureAwait(false);
                    accepted=CryptographicOperations.FixedTimeEquals(secret,presented);
                }
                finally { CryptographicOperations.ZeroMemory(presented); }
                await channel.WriteAsync(new byte[]{accepted?(byte)1:(byte)0},deadline.Token).ConfigureAwait(false);
                if (!accepted) return;
            }
            ct.ThrowIfCancellationRequested();
            await handler(channel,ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or
                                        AuthenticationException or OperationCanceledException) { }
        catch (Exception ex)
        {
            // Isolate a failed participant. Exception messages may include chat or file data.
            Console.Error.WriteLine($"协作连接已结束（{ex.GetType().Name}）。");
        }
        finally
        {
            client.Dispose();
            lock (gate) clients.Remove(client);
        }
    }

    private static bool Decode(string part,Span<byte> target)
    {
        if (part.Length!=43 || !Base64Url.IsValid(part)) return false;
        return Base64Url.TryDecodeFromChars(part,target,out int written) &&
            written==SecretBytes && Base64Url.EncodeToString(target)==part;
    }

    internal static async Task<SslStream> Connect(string invitation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(invitation) || invitation.Length>192)
            throw new ArgumentException("协作邀请格式不正确。");
        var parts=invitation.Trim().Split(':');
        var pin=new byte[SecretBytes];
        var password=new byte[SecretBytes];
        try
        {
            if (parts.Length!=5 || parts[0]!="MSP2" ||
                !IPAddress.TryParse(parts[1],out var address) || !IsAllowedAddress(address) || address.ToString()!=parts[1] ||
                !ushort.TryParse(parts[2],NumberStyles.None,CultureInfo.InvariantCulture,out var port) || port==0 ||
                !Decode(parts[3],pin) || !Decode(parts[4],password))
                throw new ArgumentException("协作邀请格式不正确。");
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(HandshakeTimeout);
            var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
            SslStream? channel=null;
            try
            {
                socket.NoDelay=true;
                await socket.ConnectAsync(new IPEndPoint(address,port),deadline.Token).ConfigureAwait(false);
                channel=new SslStream(new NetworkStream(socket,ownsSocket:true),false,
                    (_,certificate,_,_)=>certificate!=null &&
                        CryptographicOperations.FixedTimeEquals(pin,certificate.GetCertHash(HashAlgorithmName.SHA256)));
                await channel.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
                    TargetHost=parts[1], ApplicationProtocols=[Protocol],
                    EnabledSslProtocols=SslProtocols.Tls12 | SslProtocols.Tls13,
                    AllowRenegotiation=false,AllowTlsResume=false,
                    CertificateRevocationCheckMode=X509RevocationMode.NoCheck
                },deadline.Token).ConfigureAwait(false);
                if (channel.NegotiatedApplicationProtocol!=Protocol)
                    throw new AuthenticationException("协作协议版本不兼容。");
                await channel.WriteAsync(password,deadline.Token).ConfigureAwait(false);
                var reply=new byte[1];
                await channel.ReadExactlyAsync(reply,deadline.Token).ConfigureAwait(false);
                if (reply[0]!=1) throw new AuthenticationException("协作邀请无效或已过期。");
                return channel;
            }
            catch (Exception ex)
            {
                socket.Dispose();
                channel?.Dispose();
                if (ex is OperationCanceledException && !ct.IsCancellationRequested)
                    throw new TimeoutException("连接协作房间超时。");
                throw;
            }
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    public ValueTask DisposeAsync()
    {
        lock (gate) return new ValueTask(stopping ??= Task.Run(StopAsync));
    }

    private async Task StopAsync()
    {
        var cancelled=lifetime.CancelAsync();
        listener.Stop();
        await accepting.ConfigureAwait(false);
        KeyValuePair<Socket,Task>[] snapshot;
        lock (gate) snapshot=clients.ToArray();
        foreach (var client in snapshot) client.Key.Dispose();
        try
        {
            await Task.WhenAll(snapshot.Select(p=>p.Value).Append(cancelled)).ConfigureAwait(false);
        }
        finally
        {
            Invitation=string.Empty;
            CryptographicOperations.ZeroMemory(secret);
            identity.Dispose();
            lifetime.Dispose();
        }
    }
}
