using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace AgentRelay.Windows;

/// <summary>Translate the local Codex Unix WebSocket into the line-delimited JSON-RPC used by the control client.</summary>
internal static class CodexControlProxy
{
    private const int MessageLimit = 8 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static async Task<int> RunAsync(string[] arguments)
    {
        if (arguments is not [_, "--socket", var path] || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("Select an absolute Codex control socket with --socket.");

        using var lifetime = new CancellationTokenSource();
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = (_, token) => ConnectAsync(path, token)
        };
        using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
        using var socket = new ClientWebSocket();
        socket.Options.HttpVersion = HttpVersion.Version11;
        using (var handshake = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            await socket.ConnectAsync(new Uri("ws://localhost/"), invoker, handshake.Token);
        Console.InputEncoding = Utf8;
        Console.OutputEncoding = Utf8;
        using var input = new StreamReader(Console.OpenStandardInput(), Utf8, detectEncodingFromByteOrderMarks: false);
        var send = SendAsync(socket, input, lifetime.Token);
        var receive = ReceiveAsync(socket, lifetime.Token);
        try
        {
            var completed = await Task.WhenAny(send, receive);
            await completed;
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var closing = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", closing.Token);
            }
        }
        finally { lifetime.Cancel(); }
        return 0;
    }

    private static async ValueTask<Stream> ConnectAsync(string path, CancellationToken token)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task SendAsync(ClientWebSocket socket, StreamReader input, CancellationToken token)
    {
        while (await input.ReadLineAsync(token) is { } line)
        {
            var message = Utf8.GetBytes(line);
            if (message.Length > MessageLimit) throw new InvalidDataException("Codex control request exceeds the message limit.");
            await socket.SendAsync(message.AsMemory(), WebSocketMessageType.Text, true, token);
        }
    }

    private static async Task ReceiveAsync(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer.AsMemory(), token);
            if (received.MessageType == WebSocketMessageType.Close) return;
            if (received.MessageType != WebSocketMessageType.Text || message.Length + received.Count > MessageLimit)
                throw new InvalidDataException("Codex control response is not a supported JSON message.");
            message.Write(buffer, 0, received.Count);
            if (!received.EndOfMessage) continue;
            using var json = JsonDocument.Parse(message.GetBuffer().AsMemory(0, checked((int)message.Length)));
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(json.RootElement));
            await Console.Out.FlushAsync(token);
            message.SetLength(0);
        }
    }
}
