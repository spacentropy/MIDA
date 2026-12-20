using System.Net;
using System.Text;
using Mida.Store;

namespace Mida.Tests;

public sealed class GcsStoreTests : IDisposable
{
    private static readonly HttpClient Http = new();

    private readonly string temp = Directory.CreateTempSubdirectory("mida-tests-").FullName;

    [ClassDataSource<GcsEmulator>(Shared = SharedType.PerTestSession)]
    public required GcsEmulator Emulator { get; init; }

    private static CancellationToken Token => TestContext.Current!.Execution.CancellationToken;

    public void Dispose() => Directory.Delete(temp, recursive: true);

    private GcsStore Store(string prefix) =>
        new(Http, Emulator.Endpoint!, Emulator.Bucket, prefix, Emulator.Token);

    [Test]
    public async Task CreateOnlyKeepsTheFirstWriter()
    {
        var store = Store(Emulator.Prefix());

        await Assert.That(await store.TryCreateAsync("v1/ac/k", "first"u8.ToArray(), Token)).IsTrue();
        await Assert.That(await store.TryCreateAsync("v1/ac/k", "second"u8.ToArray(), Token)).IsFalse();

        await Assert.That(Encoding.UTF8.GetString((await store.GetAsync("v1/ac/k", Token))!)).IsEqualTo("first");
    }

    [Test]
    public async Task MissingKeyIsAMiss()
    {
        var store = Store(Emulator.Prefix());
        var destination = Path.Combine(temp, "a");

        await Assert.That(await store.GetAsync("v1/ac/missing", Token)).IsNull();
        await Assert.That(await store.TryGetFileAsync("v1/ac/missing", destination, Token)).IsFalse();
        await Assert.That(File.Exists(destination)).IsFalse();
    }

    [Test]
    public async Task RestoresAFileOnlyUnderItsPrefix()
    {
        var store = Store(Emulator.Prefix());
        await store.TryCreateAsync("v1/cas/ab/abc", "blob"u8.ToArray(), Token);
        var destination = Path.Combine(temp, "a");

        await Assert.That(await store.TryGetFileAsync("v1/cas/ab/abc", destination, Token)).IsTrue();
        await Assert.That(File.ReadAllText(destination)).IsEqualTo("blob");
        await Assert.That(await Store(Emulator.Prefix()).GetAsync("v1/cas/ab/abc", Token)).IsNull();
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Uri)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.OriginalString));
            return Task.FromResult(respond(request));
        }
    }

    private sealed class StalledBody() : MemoryStream(new byte[1])
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    [Test]
    public async Task TimeoutIncludesTheResponseBody()
    {
        using var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledBody()) });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(100) };
        var store = new GcsStore(client, new Uri("https://example.invalid/"), "bucket", string.Empty, _ => Task.FromResult<string?>(null));

        await Assert.ThrowsAsync<OperationCanceledException>(() => store.GetAsync("key", Token).WaitAsync(TimeSpan.FromSeconds(5), Token));
    }

    [Test]
    public async Task EscapesBucketNameInAllRequestUrls()
    {
        using var handler = new RecordingHandler(req => req.Method == HttpMethod.Get
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(handler);
        var store = new GcsStore(client, new Uri("https://storage.googleapis.com/"), "my-bucket?foo=bar#x/y", "p/", _ => Task.FromResult<string?>(null));

        await store.TryCreateAsync("k", new byte[4097], Token);
        await store.GetAsync("k", Token);

        var escaped = Uri.EscapeDataString("my-bucket?foo=bar#x/y");
        await Assert.That(handler.Requests.Count).IsEqualTo(3);
        await Assert.That(handler.Requests[0].Uri).IsEqualTo($"https://storage.googleapis.com/storage/v1/b/{escaped}/o/p%2Fk?fields=name");
        await Assert.That(handler.Requests[1].Uri).IsEqualTo($"https://storage.googleapis.com/upload/storage/v1/b/{escaped}/o?uploadType=media&ifGenerationMatch=0&name=p%2Fk");
        await Assert.That(handler.Requests[2].Uri).IsEqualTo($"https://storage.googleapis.com/storage/v1/b/{escaped}/o/p%2Fk?alt=media");
    }

    [Test]
    public async Task SkipsPreFlightGetAtOrBelowThresholdAndUsesItAbove()
    {
        var postStatus = HttpStatusCode.OK;
        var getStatus = HttpStatusCode.NotFound;
        using var handler = new RecordingHandler(req => new HttpResponseMessage(req.Method == HttpMethod.Get ? getStatus : postStatus));
        using var client = new HttpClient(handler);
        var store = new GcsStore(client, new Uri("https://storage.googleapis.com/"), "bucket", string.Empty, _ => Task.FromResult<string?>(null));

        await Assert.That(await store.TryCreateAsync("small", new byte[4096], Token)).IsTrue();
        await Assert.That(handler.Requests.Select(r => r.Method)).IsEquivalentTo([HttpMethod.Post]);

        handler.Requests.Clear();
        postStatus = HttpStatusCode.PreconditionFailed;
        await Assert.That(await store.TryCreateAsync("small", new byte[4096], Token)).IsFalse();
        await Assert.That(handler.Requests.Select(r => r.Method)).IsEquivalentTo([HttpMethod.Post]);

        handler.Requests.Clear();
        getStatus = HttpStatusCode.OK;
        await Assert.That(await store.TryCreateAsync("large", new byte[4097], Token)).IsFalse();
        await Assert.That(handler.Requests.Select(r => r.Method)).IsEquivalentTo([HttpMethod.Get]);

        handler.Requests.Clear();
        getStatus = HttpStatusCode.NotFound;
        postStatus = HttpStatusCode.OK;
        await Assert.That(await store.TryCreateAsync("large", new byte[4097], Token)).IsTrue();
        await Assert.That(handler.Requests.Select(r => r.Method)).IsEquivalentTo([HttpMethod.Get, HttpMethod.Post]);
    }
}
