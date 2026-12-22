using System.Net.Http;
using System.Net.Http.Headers;

namespace Fadenstack.Http;

/// <summary>
/// Reads an answer from the Fadenstack server whole, within a limit: <see cref="MaxBytes"/>, counted in bytes as they arrive
/// (after any transfer decompression). A declared <c>Content-Length</c> over the limit fails before a byte is read;
/// otherwise the bytes are counted while reading and the body is dropped as soon as the limit is passed. It fails with a
/// <see cref="FadenstackException"/>, as the endpoint path does ("The endpoint's answer was larger than the SDK accepts.").
/// </summary>
internal static class BoundedBody
{
    /// <summary>The longest answer body read whole (not streamed), in bytes. TypeScript: <c>SERVER_MAX_BODY_BYTES</c>.</summary>
    internal const long MaxBytes = 32L * 1024 * 1024;

    internal const string TooLarge = "The server's answer was larger than the SDK accepts.";

    /// <summary>
    /// Sends the request, waits for the headers and then reads the body within <paramref name="maxBytes"/>, so the
    /// response never holds more. The response is disposed when reading fails.
    /// </summary>
    internal static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, long maxBytes,
        CancellationToken cancellationToken)
    {
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        try
        {
            await BufferAsync(response, maxBytes, cancellationToken).ConfigureAwait(false);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    internal static Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, CancellationToken cancellationToken) =>
        SendAsync(http, request, MaxBytes, cancellationToken);

    /// <summary>
    /// Reads the body of a response whose headers are in and puts it back as a buffered content (the same headers), so
    /// <see cref="FadenstackTransport.TextOf(HttpResponseMessage)"/> and the like read it as before.
    /// </summary>
    internal static async Task BufferAsync(HttpResponseMessage response, long maxBytes, CancellationToken cancellationToken)
    {
        var content = response.Content;
        if (content is null)
        {
            return;
        }
        var bytes = await ReadAsync(content, maxBytes, cancellationToken).ConfigureAwait(false);
        var copy = new ByteArrayContent(bytes.GetBuffer(), 0, (int)bytes.Length);
        foreach (var header in content.Headers)
        {
            if (!string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }
        response.Content = copy;
        content.Dispose();
    }

    /// <summary>A response body as bytes, at most <paramref name="maxBytes"/> long.</summary>
    internal static async Task<byte[]> BytesOfAsync(HttpResponseMessage response, long maxBytes, CancellationToken cancellationToken) =>
        response.Content is null ? Array.Empty<byte>() : (await ReadAsync(response.Content, maxBytes, cancellationToken).ConfigureAwait(false)).ToArray();

    private static async Task<MemoryStream> ReadAsync(HttpContent content, long maxBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is { } declared && declared > maxBytes)
        {
            throw new FadenstackException(TooLarge);
        }
        var bytes = new MemoryStream();
        try
        {
            using var stream = await content.ReadAsStreamAsync().ConfigureAwait(false);
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, 0, chunk.Length, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (bytes.Length + read > maxBytes)
                {
                    throw new FadenstackException(TooLarge);
                }
                bytes.Write(chunk, 0, read);
            }
        }
        catch (IOException e)
        {
            throw new HttpRequestException(e.Message, e);
        }
        return bytes;
    }
}
