using System.Net;
using System.Net.Sockets;
using System.Text;
using SqlOS.Email.Configuration;

namespace SqlOS.Tests.Infrastructure;

/// <summary>A mail server on this machine that records what it is sent and answers as the test says.</summary>
internal sealed class FakeSmtpServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();

    public FakeSmtpServer()
    {
        _listener.Start();
        _ = AcceptAsync();
    }

    /// <summary>The answer once the whole email has arrived.</summary>
    public string DataReply { get; init; } = "250 Ok 0100-message-id";

    /// <summary>Accepts the connection and then says nothing.</summary>
    public bool Silent { get; init; }

    /// <summary>Closes the connection as soon as the email is accepted.</summary>
    public bool HangsUpAfterData { get; init; }

    public List<string> Commands { get; } = [];
    public string Data { get; private set; } = string.Empty;

    public void Configure(SqlOSSmtpOptions smtp)
    {
        smtp.Host = "127.0.0.1";
        smtp.Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        smtp.RequireTls = false;
    }

    private async Task AcceptAsync()
    {
        try
        {
            using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            if (Silent)
            {
                await Task.Delay(Timeout.Infinite, _stop.Token);
            }

            using var reader = new StreamReader(client.GetStream(), Encoding.UTF8);
            await using var writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 fake");
            while (await reader.ReadLineAsync(_stop.Token) is { } line)
            {
                Commands.Add(line);
                var verb = line.Split(' ')[0].ToUpperInvariant();
                if (verb == "DATA")
                {
                    await writer.WriteLineAsync("354 Go ahead");
                    var data = new StringBuilder();
                    while (await reader.ReadLineAsync(_stop.Token) is { } text && text != ".")
                    {
                        data.AppendLine(text);
                    }

                    Data = data.ToString();
                    await writer.WriteLineAsync(DataReply);
                    if (HangsUpAfterData)
                    {
                        return;
                    }

                    continue;
                }

                await writer.WriteLineAsync(verb switch
                {
                    "EHLO" => "250-fake\r\n250 AUTH PLAIN",
                    "AUTH" => "235 Signed in",
                    "QUIT" => "221 Bye",
                    _ => "250 Ok"
                });
                if (verb == "QUIT")
                {
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            // The test has finished with the server.
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Dispose();
        _stop.Dispose();
    }
}
