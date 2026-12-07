namespace Songify.Tests;

/// <summary>Answers the n-th request (counted from 0) with what <paramref name="answer"/> returns or throws.</summary>
internal sealed class FakeHttp(Func<int, HttpResponseMessage> answer) : HttpMessageHandler
{
    private int _calls;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(answer(Interlocked.Increment(ref _calls) - 1));
    }
}
