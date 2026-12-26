using System.Net;
using System.Net.Sockets;
using System.Text;
using Fadenstack.Auth;
using Fadenstack.Http;
using Xunit;

namespace Fadenstack.Client.Tests;

/// <summary>
/// A write without a body went out up to four times when the server closed a reused connection before it answered:
/// SocketsHttpHandler sends a DELETE or POST again if it has no content. Every write now carries an empty content.
/// </summary>
public sealed class BodylessWriteTests : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<string> _requests = new();

    public BodylessWriteTests()
    {
        _listener.Start();
        _ = AcceptAsync();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }

    private Uri Url => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");

    private int Count(string method)
    {
        lock (_requests)
        {
            return _requests.Count(r => r.StartsWith(method + " ", StringComparison.Ordinal));
        }
    }

    // Answers the first request of the first connection and keeps it open. Every other request is read, counted
    // and dropped: the socket closes with no answer after the request arrived, as a server or proxy that fails mid-request.
    private async Task AcceptAsync()
    {
        var first = true;
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync();
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
            var answers = first;
            first = false;
            _ = ServeAsync(client, answers);
        }
    }

    private async Task ServeAsync(TcpClient client, bool answerFirst)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var answered = false;
                while (true)
                {
                    var head = new StringBuilder();
                    var one = new byte[1];
                    while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                    {
                        if (await stream.ReadAsync(one, 0, 1, _stop.Token) == 0)
                        {
                            return;
                        }
                        head.Append((char)one[0]);
                    }
                    lock (_requests)
                    {
                        _requests.Add(head.ToString().Split(new[] { "\r\n" }, StringSplitOptions.None)[0]);
                    }
                    if (!answerFirst || answered)
                    {
                        return; // no answer: the socket closes
                    }
                    answered = true;
                    var body = "{\"grants\":[]}";
                    var answer = Encoding.UTF8.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n{body}");
                    await stream.WriteAsync(answer, 0, answer.Length, _stop.Token);
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }
    }

    [Fact]
    public async Task A_delete_without_a_body_is_sent_once_when_the_server_closes_the_reused_connection_unanswered()
    {
        using var client = new FadenstackClient(new FadenstackClientOptions
        {
            ServerUrl = Url, Agent = "docs-assistant", Credentials = new StaticTokenProvider("TOKEN"), AllowInsecureHttp = true,
        });
        await client.Agent!.ListGrantsAsync(); // the first request: answered, the connection stays open for reuse

        var revoke = client.Agent!.RevokeGrantAsync("g-1"); // the second, on that connection: read, never answered
        var done = await Task.WhenAny(revoke, Task.Delay(TimeSpan.FromSeconds(30)));

        Assert.Same(revoke, done); // it fails, it does not hang
        await Assert.ThrowsAnyAsync<Exception>(() => revoke);
        Assert.Equal(1, Count("DELETE"));
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public void A_read_request_has_no_content(string method)
    {
        using var request = FadenstackTransport.JsonRequest(new HttpMethod(method), new Uri("http://127.0.0.1/x"), null);

        Assert.Null(request.Content);
    }

    [Theory]
    [InlineData("DELETE")]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    public async Task A_write_without_a_body_has_an_empty_content_with_no_content_type(string method)
    {
        using var request = FadenstackTransport.JsonRequest(new HttpMethod(method), new Uri("http://127.0.0.1/x"), null);

        Assert.NotNull(request.Content);
        Assert.Null(request.Content!.Headers.ContentType);
        Assert.Equal(0, request.Content.Headers.ContentLength);
        Assert.Empty(await request.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public void A_write_with_a_body_still_sends_it_as_json()
    {
        using var request = FadenstackTransport.JsonRequest(HttpMethod.Post, new Uri("http://127.0.0.1/x"), new { a = 1 });

        Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
    }
}
