using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace SonarQube.Mcp.Tests.Http;

/// <summary>
/// A response body that hands over its first bytes and then stalls: the connection stays open and
/// nothing more arrives (C22). It honours the token a read is given, which is all a stalled
/// connection has to offer either.
/// </summary>
/// <remarks>
/// A response built on it has complete headers, so <see cref="HttpClient"/>'s own clock has stopped
/// by the time its body is read — which is exactly the part of a request that clock never bounded.
/// </remarks>
internal sealed class StallingBody : Stream
{
    private readonly byte[] _prefix;
    private readonly TaskCompletionSource _stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _reads;

    /// <param name="prefix">What arrives before the stall: the start of an answer, never all of it.</param>
    internal StallingBody(string prefix = """{"queue":[""") => _prefix = Encoding.UTF8.GetBytes(prefix);

    /// <summary>How many reads were asked for, the stalled one included.</summary>
    internal int Reads => Volatile.Read(ref _reads);

    /// <summary>Completes once a read is waiting on the stall.</summary>
    internal Task Stalled => _stalled.Task;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>A response whose headers are complete and whose body is this stream.</summary>
    /// <param name="status">The status the headers carry.</param>
    internal HttpResponseMessage Respond(HttpStatusCode status)
    {
        var content = new StreamContent(this);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        return new HttpResponseMessage(status) { Content = content };
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Increment(ref _reads) == 1)
        {
            var count = Math.Min(buffer.Length, _prefix.Length);
            _prefix.AsSpan(0, count).CopyTo(buffer.Span);
            return count;
        }

        _stalled.TrySetResult();

        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);

        throw new InvalidOperationException("An infinite wait ended without being cancelled.");
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
