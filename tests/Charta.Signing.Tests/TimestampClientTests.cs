using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using Charta;
using Charta.Signing;
using Xunit;

namespace Charta.Signing.Tests;

public class TimestampClientTests
{
    private const int Limit = 1_048_576;
    private static readonly DateTimeOffset TsaTime = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        public HttpRequestMessage? Request { get; private set; }

        public string? RequestContentType { get; private set; }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            RequestContentType = request.Content?.Headers.ContentType?.MediaType;
            return _respond(request);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Send(request, cancellationToken));
    }

    /// <summary>A readable stream that reports no length and cannot seek.</summary>
    private sealed class ForwardOnlyStream : Stream
    {
        private readonly MemoryStream _inner;

        public ForwardOnlyStream(byte[] data) => _inner = new MemoryStream(data);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class RecordingAuthority : ITimestampAuthority
    {
        private readonly MockTimestampAuthority _inner = new(TsaTime);

        public List<byte[]> Requests { get; } = new();

        public byte[] RequestTimestamp(ReadOnlyMemory<byte> request)
        {
            Requests.Add(request.ToArray());
            return _inner.RequestTimestamp(request);
        }
    }

    /// <summary>Answers for a nonce one bit away from the one that was requested.</summary>
    private sealed class WrongNonceAuthority : ITimestampAuthority
    {
        private readonly MockTimestampAuthority _inner = new(TsaTime);

        public byte[] RequestTimestamp(ReadOnlyMemory<byte> request)
        {
            Assert.True(Rfc3161TimestampRequest.TryDecode(request, out var decoded, out _));
            var nonce = decoded!.GetNonce()!.Value.ToArray();
            var bytes = request.ToArray();
            var at = bytes.AsSpan().IndexOf(nonce);
            Assert.True(at >= 0);
            bytes[at + nonce.Length - 1] ^= 0x01;
            return _inner.RequestTimestamp(bytes);
        }
    }

    private static HttpResponseMessage Ok(HttpContent content) => new(HttpStatusCode.OK) { Content = content };

    private static ITimestampAuthority Client(HttpMessageHandler handler, string? user = null, string? password = null)
        => TimestampAuthorities.Http(new Uri("https://tsa.example/"), user, password, new HttpClient(handler));

    private static X509Certificate2 CreateSelfSignedCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Charta Test Signer", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    [Fact]
    public void CredentialsOverPlainHttp_AreRejected()
    {
        var ex = Assert.Throws<ArgumentException>(
            () => TimestampAuthorities.Http(new Uri("http://tsa.example/"), "u", "p"));
        Assert.Equal("url", ex.ParamName);
    }

    [Fact]
    public void CredentialsOverPlainHttp_AreRejected_WithCallerClient()
        => Assert.Throws<ArgumentException>(() => TimestampAuthorities.Http(
            new Uri("http://tsa.example/"), "u", null, new HttpClient(new StubHandler(_ => Ok(new ByteArrayContent(Array.Empty<byte>()))))));

    [Fact]
    public void CredentialsWithRelativeUrl_AreRejected()
        => Assert.Throws<ArgumentException>(
            () => TimestampAuthorities.Http(new Uri("/tsr", UriKind.Relative), "u", "p"));

    [Fact]
    public void ResponseWithDifferentNonce_FailsSigning()
    {
        using var cert = CreateSelfSignedCertificate();
        var signer = PdfSigners.FromCertificate(cert, timestampAuthority: new WrongNonceAuthority());
        using var buffer = new MemoryStream();
        Assert.ThrowsAny<Exception>(() => Document.Create(doc => doc.Page(page => page.Content().Text("Timestamped")))
            .GenerateSignedPdf(buffer, signer, new SignatureInfo { Reason = "Approval" }));
    }

    [Fact]
    public void PlainHttpWithoutCredentials_IsAllowed()
    {
        var stub = new StubHandler(_ => Ok(new ByteArrayContent(new byte[] { 7 })));
        var tsa = TimestampAuthorities.Http(new Uri("http://tsa.example/"), null, null, new HttpClient(stub));
        Assert.Equal(new byte[] { 7 }, tsa.RequestTimestamp(new byte[] { 1 }));
    }

    [Fact]
    public void ResponseOver1MB_WithContentLength_IsRejected()
    {
        var stub = new StubHandler(_ => Ok(new ByteArrayContent(new byte[Limit + 1])));
        var ex = Assert.Throws<HttpRequestException>(() => Client(stub).RequestTimestamp(new byte[] { 1 }));
        Assert.Equal("The timestamp response exceeds 1048576 bytes.", ex.Message);
    }

    [Fact]
    public void ResponseOver1MB_WithoutContentLength_IsRejected()
    {
        var stub = new StubHandler(_ => Ok(new StreamContent(new ForwardOnlyStream(new byte[Limit + 1]))));
        var ex = Assert.Throws<HttpRequestException>(() => Client(stub).RequestTimestamp(new byte[] { 1 }));
        Assert.Equal("The timestamp response exceeds 1048576 bytes.", ex.Message);
    }

    [Fact]
    public void ResponseAtTheLimit_IsReturned()
    {
        var body = new byte[Limit];
        body[0] = 1;
        body[^1] = 2;

        var withLength = Client(new StubHandler(_ => Ok(new ByteArrayContent(body)))).RequestTimestamp(new byte[] { 1 });
        var withoutLength = Client(new StubHandler(_ => Ok(new StreamContent(new ForwardOnlyStream(body))))).RequestTimestamp(new byte[] { 1 });

        Assert.Equal(body, withLength);
        Assert.Equal(body, withoutLength);
    }

    [Fact]
    public void ErrorStatus_Throws()
    {
        var stub = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        Assert.Throws<HttpRequestException>(() => Client(stub).RequestTimestamp(new byte[] { 1 }));
    }

    [Fact]
    public void CallerHttpClient_IsUsed()
    {
        var stub = new StubHandler(_ => Ok(new ByteArrayContent(new byte[] { 9, 9 })));
        var tsa = Client(stub, "user", "secret");

        var result = tsa.RequestTimestamp(new byte[] { 1, 2, 3 });

        Assert.Equal(new byte[] { 9, 9 }, result);
        Assert.NotNull(stub.Request);
        Assert.Equal(HttpMethod.Post, stub.Request!.Method);
        Assert.Equal(new Uri("https://tsa.example/"), stub.Request.RequestUri);
        Assert.Equal("application/timestamp-query", stub.RequestContentType);
        var auth = stub.Request.Headers.Authorization;
        Assert.NotNull(auth);
        Assert.Equal("Basic", auth!.Scheme);
        Assert.Equal("user:secret", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(auth.Parameter!)));
    }

    [Fact]
    public void CallerHttpClient_WithoutCredentials_SendsNoAuthorization()
    {
        var stub = new StubHandler(_ => Ok(new ByteArrayContent(new byte[] { 1 })));
        Client(stub).RequestTimestamp(new byte[] { 1 });
        Assert.Null(stub.Request!.Headers.Authorization);
    }

    [Fact]
    public void NullHttpClient_Throws()
        => Assert.Throws<ArgumentNullException>(
            () => TimestampAuthorities.Http(new Uri("https://tsa.example/"), null, null, null!));

    [Fact]
    public void TimestampRequests_CarryAFreshNonce()
    {
        using var cert = CreateSelfSignedCertificate();
        var tsa = new RecordingAuthority();

        for (var i = 0; i < 2; i++)
        {
            var signer = PdfSigners.FromCertificate(cert, timestampAuthority: tsa);
            using var buffer = new MemoryStream();
            Document.Create(doc => doc.Page(page => page.Content().Text("Timestamped")))
                .GenerateSignedPdf(buffer, signer, new SignatureInfo { Reason = "Approval" });
        }

        Assert.Equal(2, tsa.Requests.Count);
        var nonces = new List<byte[]>();
        foreach (var request in tsa.Requests)
        {
            Assert.True(Rfc3161TimestampRequest.TryDecode(request, out var decoded, out _));
            var nonce = decoded!.GetNonce();
            Assert.NotNull(nonce);
            var bytes = nonce!.Value.ToArray();
            Assert.Equal(8, bytes.Length);
            nonces.Add(bytes);
        }

        Assert.NotEqual(nonces[0], nonces[1]);
    }
}
