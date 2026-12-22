using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Fadenstack.Auth;
using Fadenstack.Http;
using Xunit;

namespace Fadenstack.Client.Tests;

/// <summary>Server answers read whole have a size limit, as endpoint answers do: 32 MiB, in bytes as they arrive.</summary>
public class AnswerSizeTests
{
    private const string TooLarge = "The server's answer was larger than the SDK accepts.";
    private const int MiB = 1024 * 1024;

    [Fact]
    public void The_limit_is_32_MiB()
    {
        Assert.Equal(32L * MiB, BoundedBody.MaxBytes);
    }

    [Fact]
    public async Task A_declared_length_over_the_limit_fails_before_a_byte_is_read()
    {
        var pieces = new Pieces(100, 10);
        using var response = Answer(pieces, declared: 1000);
        var error = await Assert.ThrowsAsync<FadenstackException>(() => BoundedBody.BufferAsync(response, 999, default));
        Assert.Equal(TooLarge, error.Message);
        Assert.Equal(0, pieces.Reads);
    }

    [Fact]
    public async Task An_undeclared_body_over_the_limit_stops_the_reading()
    {
        var pieces = new Pieces(1000, 10);
        using var response = Answer(pieces, declared: null);
        var error = await Assert.ThrowsAsync<FadenstackException>(() => BoundedBody.BufferAsync(response, 95, default));
        Assert.Equal(TooLarge, error.Message);
        Assert.True(pieces.Reads < 15, $"read {pieces.Reads} pieces");
    }

    [Fact]
    public async Task A_body_just_under_the_limit_is_read_and_one_exactly_at_it()
    {
        using var under = Answer(new Pieces(9, 10), declared: null);
        await BoundedBody.BufferAsync(under, 100, default);
        Assert.Equal(90, (await under.Content.ReadAsStringAsync()).Length);

        using var at = Answer(new Pieces(10, 10), declared: 100);
        await BoundedBody.BufferAsync(at, 100, default);
        Assert.Equal(100, (await at.Content.ReadAsStringAsync()).Length);
        Assert.Equal("text/plain", at.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task The_transport_fails_a_whole_answer_over_32_MiB_declared_or_not()
    {
        foreach (var declared in new long?[] { null, 33L * MiB })
        {
            using var transport = Transport(() => Answer(new Pieces(33 * 1024, 1024), declared));
            var error = await Assert.ThrowsAsync<FadenstackException>(() => transport.GetAsync<JsonElement>(transport.Gateway("v1/models")));
            Assert.Equal(TooLarge, error.Message);
        }
    }

    [Fact]
    public async Task The_transport_reads_an_answer_just_under_32_MiB()
    {
        using var transport = Transport(() => Answer(new Pieces(31 * 1024, 1024, (byte)' ', System.Text.Encoding.UTF8.GetBytes("\"ok\"")), declared: null));
        var text = await transport.GetAsync<string>(transport.Gateway("v1/models"));
        Assert.Equal("ok", text);
    }

    [Fact]
    public async Task The_server_check_fails_an_answer_over_32_MiB()
    {
        var handler = new Handler(() => Answer(new Pieces(33 * 1024, 1024), declared: null));
        var error = await Assert.ThrowsAsync<FadenstackException>(() => ServerCheck.CheckAsync(new Uri("https://x.test"), new HttpClient(handler), false));
        Assert.Equal(TooLarge, error.Message);
    }

    private static FadenstackTransport Transport(Func<HttpResponseMessage> answer) =>
        new(new FadenstackClientOptions { ServerUrl = new Uri("https://faden.test"), HttpClient = new HttpClient(new Handler(answer)) });

    private static HttpResponseMessage Answer(Stream body, long? declared)
    {
        var content = new StreamContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        if (declared is { } length)
        {
            content.Headers.ContentLength = length;
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class Handler(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer());
    }

    /// <summary>`count` pieces of `size` bytes, counting the reads; nothing is held.</summary>
    private sealed class Pieces(int count, int size, byte fill = (byte)'a', byte[]? tail = null) : Stream
    {
        private int _sent;
        private int _tail;

        public int Reads { get; private set; }

        public override int Read(byte[] buffer, int offset, int length)
        {
            Reads++;
            if (_sent >= count)
            {
                var rest = Math.Min((tail?.Length ?? 0) - _tail, length);
                if (rest > 0)
                {
                    Array.Copy(tail!, _tail, buffer, offset, rest);
                    _tail += rest;
                }
                return Math.Max(rest, 0);
            }
            var n = Math.Min(size, length);
            for (var i = 0; i < n; i++)
            {
                buffer[offset + i] = fill;
            }
            _sent++;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int length, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer, offset, length));

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
