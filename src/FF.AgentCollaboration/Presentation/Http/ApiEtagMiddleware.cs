using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace FF.AgentCollaboration.Presentation.Http;

// Weak ETag / 304 revalidation for safe, idempotent JSON GET endpoints.
// Responses remain Cache-Control: private, no-store so the browser HTTP disk cache
// never retains private workbench or chat payloads across sessions.
internal static partial class ApiEtagMiddleware
{
    private const int MaxBufferBytes = 2 * 1024 * 1024;

    [GeneratedRegex(@"^/api/(?:state|engines(?:/capabilities)?|workspace/(?:tree|tasks)|topics/[a-f0-9]{32}/chat(?:/links)?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CacheableRoute();

    internal static async Task InvokeAsync(HttpContext context, Func<Task> next)
    {
        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method) ||
            request.Headers.ContainsKey("Range") ||
            request.Headers.ContainsKey("X-FF-Window-Grant") ||
            !CacheableRoute().IsMatch(request.Path.Value ?? ""))
        {
            await next();
            return;
        }

        var response = context.Response;
        var originalBody = response.Body;
        using var bounded = new BoundedBufferStream(originalBody, MaxBufferBytes, () =>
            response.ContentLength is > MaxBufferBytes);
        response.Body = bounded;
        try
        {
            await next();
            response.Body = originalBody;

            if (bounded.PassedThrough)
            {
                return;
            }

            var bytes = bounded.WrittenSpan;
            if (response.HasStarted || response.StatusCode != StatusCodes.Status200OK ||
                bytes.Length == 0 ||
                response.ContentType is not { } contentType ||
                !contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
            {
                if (bytes.Length > 0)
                    await originalBody.WriteAsync(bounded.Buffer, 0, bytes.Length, context.RequestAborted);
                return;
            }

            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(bytes, hash);
            string etag = $"W/\"{Convert.ToHexString(hash[..8]).ToLowerInvariant()}\"";

            response.Headers.ETag = etag;
            response.Headers.CacheControl = "private, no-store";

            if (MatchesIfNoneMatch(request.Headers.IfNoneMatch.ToString(), etag))
            {
                response.StatusCode = StatusCodes.Status304NotModified;
                response.ContentLength = 0;
                return;
            }

            response.ContentLength = bytes.Length;
            await originalBody.WriteAsync(bounded.Buffer, 0, bytes.Length, context.RequestAborted);
        }
        catch
        {
            response.Body = originalBody;
            throw;
        }
    }

    private sealed class BoundedBufferStream(Stream inner, int limit, Func<bool> knownTooLarge) : Stream
    {
        private readonly MemoryStream buffer = new();
        internal bool PassedThrough { get; private set; }
        internal byte[] Buffer => buffer.GetBuffer();
        internal ReadOnlySpan<byte> WrittenSpan =>
            buffer.TryGetBuffer(out var seg) ? seg.AsSpan() : buffer.ToArray().AsSpan();

        private void SwitchToPassthrough()
        {
            if (PassedThrough) return;
            PassedThrough = true;
            if (buffer.Length > 0)
            {
                inner.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
                buffer.SetLength(0);
            }
        }

        private async Task SwitchToPassthroughAsync(CancellationToken ct)
        {
            if (PassedThrough) return;
            PassedThrough = true;
            if (buffer.Length > 0)
            {
                await inner.WriteAsync(buffer.GetBuffer(), 0, (int)buffer.Length, ct);
                buffer.SetLength(0);
            }
        }

        public override void Write(byte[] data, int offset, int count)
        {
            if (!PassedThrough && (knownTooLarge() || buffer.Length + count > limit))
                SwitchToPassthrough();
            if (PassedThrough) inner.Write(data, offset, count);
            else buffer.Write(data, offset, count);
        }

        public override async Task WriteAsync(byte[] data, int offset, int count, CancellationToken ct)
        {
            if (!PassedThrough && (knownTooLarge() || buffer.Length + count > limit))
                await SwitchToPassthroughAsync(ct);
            if (PassedThrough) await inner.WriteAsync(data, offset, count, ct);
            else buffer.Write(data, offset, count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            if (!PassedThrough && (knownTooLarge() || buffer.Length + data.Length > limit))
                await SwitchToPassthroughAsync(ct);
            if (PassedThrough) await inner.WriteAsync(data, ct);
            else buffer.Write(data.Span);
        }

        public override void Flush()
        {
            if (PassedThrough) inner.Flush();
        }

        public override Task FlushAsync(CancellationToken ct) =>
            PassedThrough ? inner.FlushAsync(ct) : Task.CompletedTask;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => PassedThrough ? inner.Length : buffer.Length;
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override long Seek(long o, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) buffer.Dispose();
            base.Dispose(disposing);
        }
    }

    private static bool MatchesIfNoneMatch(string header, string current)
    {
        if (string.IsNullOrWhiteSpace(header)) return false;
        static string StripWeak(string tag) =>
            tag.StartsWith("W/", StringComparison.OrdinalIgnoreCase) ? tag[2..].Trim() : tag.Trim();
        var target = StripWeak(current);
        foreach (var part in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part == "*" || string.Equals(StripWeak(part), target, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
