using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.Web.Http;
using Windows.Web.Http.Filters;
using WinHttpRequest = Windows.Web.Http.HttpRequestMessage;
using WinHttpResponse = Windows.Web.Http.HttpResponseMessage;
using WinHttpProgress = Windows.Web.Http.HttpProgress;

namespace OpenStream.Playback;

/// <summary>
/// Some web players hide their HLS segments inside PNG files: a real image header followed
/// by ordinary MPEG-TS packets. Media Foundation rejects that, so this filter removes the
/// wrapper on the way out while leaving playlists and untouched responses alone. The
/// adaptive source hands every request (master, variant, segment) to this same client.
/// </summary>
internal sealed class SegmentUnwrapFilter : IHttpFilter
{
    private const int PacketSize = 188;
    private const int ProbeSpan = 188 * 3;

    private readonly IHttpFilter _inner;

    public SegmentUnwrapFilter(IHttpFilter inner)
    {
        _inner = inner;
    }

    public IAsyncOperationWithProgress<WinHttpResponse, WinHttpProgress> SendRequestAsync(
        WinHttpRequest request)
    {
        return AsyncInfo.Run<WinHttpResponse, WinHttpProgress>(
            (token, _) => SendAsync(request, token));
    }

    public void Dispose() => _inner.Dispose();

    private async Task<WinHttpResponse> SendAsync(
        WinHttpRequest request,
        CancellationToken cancellation)
    {
        var response = await _inner.SendRequestAsync(request).AsTask(cancellation);
        if (!response.IsSuccessStatusCode || response.Content is null)
        {
            return response;
        }

        var contentType = response.Content.Headers.ContentType;
        var mediaType = contentType?.MediaType ?? "";
        if (!mediaType.Equals("image/png", StringComparison.OrdinalIgnoreCase) &&
            !mediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            return response;
        }

        var buffer = await response.Content.ReadAsBufferAsync().AsTask(cancellation);
        var bytes = buffer.ToArray();

        // Reading the content consumed it, so every path below installs a fresh body.
        var offset = FindTransportStream(bytes);

        var content = new HttpBufferContent(
            (offset >= 0 ? bytes.AsSpan(offset) : bytes.AsSpan()).ToArray().AsBuffer());
        content.Headers.ContentType = offset >= 0
            ? new Windows.Web.Http.Headers.HttpMediaTypeHeaderValue("video/mp2t")
            : contentType;
        response.Content = content;
        return response;
    }

    /// <summary>Returns the first offset where three consecutive 188-byte packets start with
    /// the MPEG-TS sync byte, or -1 when the payload is not a transport stream.</summary>
    private static int FindTransportStream(byte[] bytes)
    {
        if (bytes.Length <= ProbeSpan)
        {
            return -1;
        }

        var limit = Math.Min(bytes.Length - ProbeSpan, 1 << 20);
        for (var index = 0; index < limit; index++)
        {
            if (bytes[index] == 0x47 &&
                bytes[index + PacketSize] == 0x47 &&
                bytes[index + (PacketSize * 2)] == 0x47)
            {
                return index;
            }
        }

        return -1;
    }
}
