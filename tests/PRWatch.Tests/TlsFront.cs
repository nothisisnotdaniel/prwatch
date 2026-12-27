using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PRWatch.Tests;

/// <summary>A stand-in for the HTTPS front of a page server (<c>tailscale serve</c>): a TLS listener on a free port of
/// <c>127.0.0.1</c> with a certificate of the test's own authority. It passes the bytes on to a local port as they are, or
/// takes nothing when it has none.</summary>
internal sealed class TlsFront : IDisposable
{
    public const string Host = "page.tailnet.ts.net";

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);

    private readonly X509Certificate2 authority;

    private readonly X509Certificate2 certificate;

    private readonly int? target;

    private readonly Task accepting;

    private readonly List<TcpClient> open = [];

    private bool isDown;

    private int ended;

    private int received;

    /// <param name="target">The local port behind it.</param>
    /// <param name="name">The name in the certificate.</param>
    /// <param name="expired">The certificate ended yesterday.</param>
    public TlsFront(int? target, string name = Host, bool expired = false)
    {
        this.target = target;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using RSA authorityKey = RSA.Create(2048);
        CertificateRequest root = new("CN=PRWatch test authority", authorityKey, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        root.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        authority = root.CreateSelfSigned(now.AddDays(-30), now.AddDays(30));
        using RSA key = RSA.Create(2048);
        CertificateRequest leaf = new("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        SubjectAlternativeNameBuilder names = new();
        names.AddDnsName(name);
        leaf.CertificateExtensions.Add(names.Build());
        leaf.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using X509Certificate2 signed = leaf.Create(authority, now.AddDays(-20), now.AddDays(expired ? -1 : 20),
            [1, 2, 3, 4]);
        using X509Certificate2 withKey = signed.CopyWithPrivateKey(key);
        // Loaded again: Windows can't serve TLS with a key that is only in memory.
        certificate = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
        listener.Start();
        accepting = AcceptAsync();
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    /// <summary>Connections that are over.</summary>
    public int Ended => Volatile.Read(ref ended);

    /// <summary>Bytes that came through TLS: 0 when no client accepted the certificate.</summary>
    public int Received => Volatile.Read(ref received);

    /// <summary>Lets a client dial this listener for every host, and trust its authority when
    /// <paramref name="trusted"/>. The check of the certificate stays .NET's own.</summary>
    public Action<SocketsHttpHandler> Client(bool trusted = true)
    {
        return handler =>
        {
            handler.ConnectCallback = async (_, cancellationToken) =>
            {
                TcpClient tcp = new();
                await tcp.ConnectAsync(IPAddress.Loopback, Port, cancellationToken);
                return tcp.GetStream();
            };
            if (trusted)
            {
                X509ChainPolicy policy = new()
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    RevocationMode = X509RevocationMode.NoCheck,
                    DisableCertificateDownloads = true,
                };
                policy.CustomTrustStore.Add(authority);
                handler.SslOptions.CertificateChainPolicy = policy;
            }
        };
    }

    /// <summary>Cuts every connection and ends each new one at once.</summary>
    public void Down()
    {
        lock (open)
        {
            isDown = true;
            open.ForEach(client => client.Dispose());
        }
    }

    public void Up()
    {
        lock (open)
        {
            isDown = false;
        }
    }

    public void Dispose()
    {
        Down();
        listener.Stop();
        accepting.GetAwaiter().GetResult();
        listener.Dispose();
        certificate.Dispose();
        authority.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
            }
            // InvalidOperationException: the listener was stopped between two turns of the loop.
            catch (Exception exception)
                when (exception is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        TcpClient behind = new();
        try
        {
            if (!Hold(client) || !Hold(behind))
            {
                return;
            }

            await using SslStream secure = new(client.GetStream());
            await secure.AuthenticateAsServerAsync(certificate);
            if (target is { } port)
            {
                await behind.ConnectAsync(IPAddress.Loopback, port);
                NetworkStream plain = behind.GetStream();
                await Task.WhenAny(PassAsync(secure, plain), PassAsync(plain, secure, count: false));
            }
            else
            {
                await PassAsync(secure, Stream.Null);
            }
        }
        catch (Exception exception) when (IsEnd(exception))
        {
            // The connection is over, or the client didn't take the certificate.
        }
        finally
        {
            client.Dispose();
            behind.Dispose();
            Interlocked.Increment(ref ended);
        }
    }

    private async Task PassAsync(Stream from, Stream to, bool count = true)
    {
        byte[] buffer = new byte[16 * 1024];
        try
        {
            while (await from.ReadAsync(buffer) is > 0 and int length)
            {
                if (count)
                {
                    Interlocked.Add(ref received, length);
                }

                await to.WriteAsync(buffer.AsMemory(0, length));
                await to.FlushAsync();
            }
        }
        catch (Exception exception) when (IsEnd(exception))
        {
            // Either side is gone.
        }
    }

    private bool Hold(TcpClient client)
    {
        lock (open)
        {
            open.Add(client);
            return !isDown;
        }
    }

    private static bool IsEnd(Exception exception)
    {
        return exception is IOException or SocketException or ObjectDisposedException or AuthenticationException
            or InvalidOperationException;
    }
}
