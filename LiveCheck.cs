using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace NetMonitor;

internal static class LiveCheck
{
    const int Size = 1_000_000;

    public static int Run(bool includeQuic)
    {
        using var log = new StreamWriter(new FileStream(Path.Combine(Path.GetTempPath(),
            $"NetMonitor-live-{Environment.ProcessId}.txt"), FileMode.CreateNew,FileAccess.Write)) { AutoFlush = true };
        try
        {
            using var traffic = new Traffic();
            traffic.Start();
            string[] protocols = includeQuic ? ["TCP","UDP","QUIC"] : ["TCP","UDP"];
            foreach (var protocol in protocols)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var token = timeout.Token;
                var before = Current();
                Task.Run(() => protocol switch {
                    "TCP" => Tcp(token), "UDP" => Udp(token), _ => Quic(token)
                },token).GetAwaiter().GetResult();
                long down = 0, up = 0;
                for (int i=0;i<20;i++)
                {
                    Thread.Sleep(250);
                    if (traffic.Error != null) throw new IOException(traffic.Error);
                    var after = Current();
                    down = after.Down - before.Down;
                    up = after.Up - before.Up;
                    if (down >= Size && up >= Size) break;
                }
                log.WriteLine($"{protocol} payload={Size} down={down} up={up}");
                if (down < Size || up < Size) return 2;
            }
            return 0;

            (long Down,long Up) Current()
            {
                var row = traffic.Sample().SingleOrDefault(x=>string.Equals(x.Path,Environment.ProcessPath,StringComparison.OrdinalIgnoreCase));
                return (row?.Down ?? 0,row?.Up ?? 0);
            }
        }
        catch (Exception ex) { log.WriteLine(ex); return 1; }
    }

    static async Task Tcp(CancellationToken token)
    {
        using var server = new TcpListener(IPAddress.Loopback,0);
        server.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)server.LocalEndpoint,token);
        using var peer = await server.AcceptTcpClientAsync(token);
        await Transfer(client.GetStream(),peer.GetStream(),token);
    }

    static async Task Udp(CancellationToken token)
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
        using var sender = new UdpClient();
        var endpoint = (IPEndPoint)receiver.Client.LocalEndPoint!;
        var block = RandomNumberGenerator.GetBytes(1000);
        for (int i=0;i<Size/block.Length;i++)
        {
            await sender.SendAsync(block,endpoint,token);
            var packet = await receiver.ReceiveAsync(token);
            if (!block.AsSpan().SequenceEqual(packet.Buffer)) throw new IOException("Ошибка приёма UDP.");
        }
    }

    static async Task Transfer(Stream sender, Stream receiver, CancellationToken token)
    {
        var bytes = RandomNumberGenerator.GetBytes(Size);
        var received = new byte[Size];
        await Task.WhenAll(sender.WriteAsync(bytes,token).AsTask(),receiver.ReadExactlyAsync(received,token).AsTask());
        if (!bytes.AsSpan().SequenceEqual(received)) throw new IOException("Данные приёмника отличаются от исходных.");
    }

    static async Task Quic(CancellationToken token)
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported) throw new PlatformNotSupportedException("QUIC");
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        using var temporary = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddMinutes(5));
        // Windows Schannel needs a named key for server credentials.
        using var cert = X509CertificateLoader.LoadPkcs12(temporary.Export(X509ContentType.Pfx),null);
        var protocol = new SslApplicationProtocol("netmonitor-test");
        await using var listener = await QuicListener.ListenAsync(new QuicListenerOptions {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback,0),
            ApplicationProtocols = [protocol],
            ConnectionOptionsCallback = (_,_,_) => ValueTask.FromResult(new QuicServerConnectionOptions {
                DefaultCloseErrorCode = 0, DefaultStreamErrorCode = 0, MaxInboundUnidirectionalStreams = 1,
                ServerAuthenticationOptions = new() { ServerCertificate = cert, ApplicationProtocols = [protocol] }
            })
        },token);
        var accepting = listener.AcceptConnectionAsync(token);
        await using var client = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions {
            RemoteEndPoint = listener.LocalEndPoint, DefaultCloseErrorCode = 0, DefaultStreamErrorCode = 0,
            ClientAuthenticationOptions = new() {
                TargetHost = "localhost", ApplicationProtocols = [protocol],
                RemoteCertificateValidationCallback = (_,presented,_,_) => cert.Equals(presented)
            }
        },token);
        await using var server = await accepting;
        await using var sender = await client.OpenOutboundStreamAsync(QuicStreamType.Unidirectional,token);
        await sender.WriteAsync(new byte[]{1},token);
        await using var receiver = await server.AcceptInboundStreamAsync(token);
        await receiver.ReadExactlyAsync(new byte[1],token);
        await Transfer(sender,receiver,token);
        sender.CompleteWrites();
        await sender.WritesClosed.WaitAsync(token);
    }
}
