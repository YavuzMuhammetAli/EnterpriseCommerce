using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;

/// <summary>What the fake does at the end of the message content.</summary>
internal enum AfterData
{
    /// <summary>Answers with <see cref="SmtpScript.EndOfDataReply" />.</summary>
    Reply,

    /// <summary>Closes the connection without answering.</summary>
    Drop,

    /// <summary>Never answers.</summary>
    Hang,
}

/// <summary>The scripted replies of one <see cref="FakeSmtpServer" />. The defaults are a server that accepts everything.</summary>
internal sealed class SmtpScript
{
    public string Greeting { get; set; } = "220 fake.test ESMTP ready";

    public bool AdvertiseAuth { get; set; }

    /// <summary>Advertises CHUNKING and BINARYMIME. The fake still only understands DATA: a client that sends BDAT gets a 502.</summary>
    public bool AdvertiseChunking { get; set; }

    /// <summary>Advertises PIPELINING (the fake still answers one command at a time, which a pipelining client must accept).</summary>
    public bool AdvertisePipelining { get; set; }

    public string AuthReply { get; set; } = "235 2.7.0 Authentication successful";

    public string MailReply { get; set; } = "250 2.1.0 Sender OK";

    public string RcptReply { get; set; } = "250 2.1.5 Recipient OK";

    public string DataReply { get; set; } = "354 Go ahead";

    public string EndOfDataReply { get; set; } = "250 2.0.0 Ok: queued as ABC123";

    /// <summary>How long the fake waits before answering MAIL FROM (a slow server before DATA).</summary>
    public TimeSpan DelayBeforeMailReply { get; set; }

    public AfterData AfterData { get; set; }

    /// <summary>Closes the connection, unanswered, when this command arrives (for example <c>RCPT</c>).</summary>
    public string? DropOnCommand { get; set; }

    /// <summary>Wraps the connection in TLS with a self-signed certificate from the start (SslOnConnect), which no client trusts.</summary>
    public bool ImplicitTlsWithSelfSignedCertificate { get; set; }
}

/// <summary>
/// A FAKE SMTP server: a <see cref="TcpListener" /> that speaks just enough SMTP (greeting, EHLO, an optional AUTH PLAIN, MAIL
/// FROM, RCPT TO, DATA, RSET, NOOP and QUIT) and answers from a <see cref="SmtpScript" />. It exists so the adapter's
/// classification can be tested deterministically, including the failures a real server produces rarely (a drop after DATA).
/// It is not a real provider: nothing here proves how a real SMTP service behaves.
/// </summary>
internal sealed class FakeSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;

    private readonly CancellationTokenSource _stopping = new();

    private readonly Task _acceptLoop;

    private readonly X509Certificate2? _certificate;

    private FakeSmtpServer(SmtpScript script)
    {
        Script = script;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        if (script.ImplicitTlsWithSelfSignedCertificate)
        {
            _certificate = CreateSelfSignedCertificate();
        }

        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public SmtpScript Script { get; }

    /// <summary>The command verbs received, in order (<c>EHLO</c>, <c>AUTH</c>, <c>MAIL</c>, <c>RCPT</c>, <c>DATA</c>, <c>QUIT</c>).</summary>
    public ConcurrentQueue<string> Commands { get; } = new();

    /// <summary>The content of every message received to its end, un-dot-stuffed, as the client sent it.</summary>
    public ConcurrentQueue<byte[]> Messages { get; } = new();

    /// <summary>Why a conversation ended abnormally, for diagnosing a test.</summary>
    public ConcurrentQueue<string> Faults { get; } = new();

    public int Connections => Volatile.Read(ref _connections);

    private int _connections;

    public static FakeSmtpServer Start(Action<SmtpScript>? configure = null)
    {
        var script = new SmtpScript();
        configure?.Invoke(script);
        return new FakeSmtpServer(script);
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _listener.Stop();
        try
        {
            await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception)
        {
            // Stopping: nothing to report.
        }

        _certificate?.Dispose();
        _stopping.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stopping.Token);
            }
            catch (Exception)
            {
                return;
            }

            Interlocked.Increment(ref _connections);
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                Stream stream = client.GetStream();
                if (_certificate is not null)
                {
                    var tls = new SslStream(stream);
                    await tls.AuthenticateAsServerAsync(_certificate);
                    stream = tls;
                }

                await ConversationAsync(stream, client);
            }
            catch (Exception exception)
            {
                // A client that gave up, or a TLS handshake that the client refused: the fake just ends the conversation.
                Faults.Enqueue(exception.GetType().Name + ": " + exception.Message);
            }
        }
    }

    private async Task ConversationAsync(Stream stream, TcpClient client)
    {
        var token = _stopping.Token;
        var reader = new LineReader(stream);
        await WriteAsync(stream, Script.Greeting, token);
        if (!Script.Greeting.StartsWith("220", StringComparison.Ordinal))
        {
            return;
        }

        while (!token.IsCancellationRequested)
        {
            var line = await ReadLineAsync(reader, token);
            if (line is null)
            {
                return;
            }

            var verb = line.Split(' ', ':')[0].ToUpperInvariant();
            Commands.Enqueue(verb);

            if (Script.DropOnCommand is { } drop && string.Equals(drop, verb, StringComparison.OrdinalIgnoreCase))
            {
                client.Client.Close();
                return;
            }

            switch (verb)
            {
                case "EHLO" or "HELO":
                    var extensions = new List<string> { "8BITMIME", "SMTPUTF8" };
                    if (Script.AdvertiseChunking)
                    {
                        extensions.AddRange(["CHUNKING", "BINARYMIME"]);
                    }

                    if (Script.AdvertisePipelining)
                    {
                        extensions.Add("PIPELINING");
                    }

                    if (Script.AdvertiseAuth)
                    {
                        extensions.Add("AUTH PLAIN");
                    }

                    var reply = new StringBuilder("250-fake.test greets you\r\n");
                    for (var i = 0; i < extensions.Count; i++)
                    {
                        reply.Append("250").Append(i == extensions.Count - 1 ? ' ' : '-').Append(extensions[i]).Append("\r\n");
                    }

                    await stream.WriteAsync(Encoding.ASCII.GetBytes(reply.ToString()), token);
                    await stream.FlushAsync(token);
                    break;

                case "AUTH":
                    if (line.Trim().Split(' ').Length < 3)
                    {
                        await WriteAsync(stream, "334 ", token);
                        await ReadLineAsync(reader, token);
                    }

                    await WriteAsync(stream, Script.AuthReply, token);
                    break;

                case "MAIL":
                    if (Script.DelayBeforeMailReply > TimeSpan.Zero)
                    {
                        await Task.Delay(Script.DelayBeforeMailReply, token);
                    }

                    await WriteAsync(stream, Script.MailReply, token);
                    break;

                case "RCPT":
                    await WriteAsync(stream, Script.RcptReply, token);
                    break;

                case "DATA":
                    await WriteAsync(stream, Script.DataReply, token);
                    if (!Script.DataReply.StartsWith("354", StringComparison.Ordinal))
                    {
                        break;
                    }

                    Messages.Enqueue(await ReadMessageAsync(reader, token));
                    switch (Script.AfterData)
                    {
                        case AfterData.Drop:
                            client.Client.Close();
                            return;
                        case AfterData.Hang:
                            await Task.Delay(Timeout.Infinite, token);
                            return;
                        default:
                            await WriteAsync(stream, Script.EndOfDataReply, token);
                            break;
                    }

                    break;

                case "RSET" or "NOOP":
                    await WriteAsync(stream, "250 OK", token);
                    break;

                case "QUIT":
                    await WriteAsync(stream, "221 2.0.0 Bye", token);
                    return;

                default:
                    await WriteAsync(stream, "502 5.5.1 Command not implemented", token);
                    break;
            }
        }
    }

    private static async Task WriteAsync(Stream stream, string line, CancellationToken token)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"), token);
        await stream.FlushAsync(token);
    }

    private static async Task<string?> ReadLineAsync(LineReader reader, CancellationToken token)
    {
        var bytes = new List<byte>();
        while (true)
        {
            var next = await reader.ReadByteAsync(token);
            if (next < 0)
            {
                return bytes.Count == 0 ? null : Encoding.UTF8.GetString([.. bytes]);
            }

            if (next == '\n')
            {
                if (bytes.Count > 0 && bytes[^1] == (byte)'\r')
                {
                    bytes.RemoveAt(bytes.Count - 1);
                }

                return Encoding.UTF8.GetString([.. bytes]);
            }

            bytes.Add((byte)next);
        }
    }

    private static async Task<byte[]> ReadMessageAsync(LineReader reader, CancellationToken token)
    {
        using var message = new MemoryStream();
        while (true)
        {
            var line = await ReadLineAsync(reader, token) ?? throw new IOException("The client closed the connection inside DATA.");
            if (line == ".")
            {
                return message.ToArray();
            }

            // Dot-stuffing: a content line that starts with a dot was sent with one more.
            var content = line.StartsWith("..", StringComparison.Ordinal) ? line[1..] : line;
            message.Write(Encoding.UTF8.GetBytes(content + "\r\n"));
        }
    }

    /// <summary>Reads bytes with its own buffer, so a client that pipelines several commands in one write is read correctly while replies go straight to the stream.</summary>
    private sealed class LineReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[4096];

        private int _position;

        private int _length;

        public async ValueTask<int> ReadByteAsync(CancellationToken token)
        {
            if (_position == _length)
            {
                _length = await stream.ReadAsync(_buffer, token);
                _position = 0;
                if (_length == 0)
                {
                    return -1;
                }
            }

            return _buffer[_position++];
        }
    }

    private static X509Certificate2 CreateSelfSignedCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=fake-smtp.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        // Round-trip through PKCS#12 so that the private key is usable by SslStream on every platform.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
    }
}
