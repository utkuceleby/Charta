using System.Net.Http.Headers;

namespace Charta.Signing;

/// <summary>
/// A source of RFC 3161 timestamps. Given a DER-encoded <c>TimeStampReq</c>, it returns the TSA's
/// DER-encoded <c>TimeStampResp</c>. The default implementation posts to an HTTP TSA; supply your own
/// to route through an offline TSA, a queue, or a captured response.
/// </summary>
public interface ITimestampAuthority
{
    /// <summary>Sends a timestamp request to the authority and returns its raw response.</summary>
    byte[] RequestTimestamp(ReadOnlyMemory<byte> request);
}

/// <summary>Factory methods for <see cref="ITimestampAuthority"/>.</summary>
public static class TimestampAuthorities
{
    /// <summary>
    /// A timestamp authority reached over HTTP (RFC 3161 §3.4): posts the request as
    /// <c>application/timestamp-query</c> and expects an <c>application/timestamp-reply</c>. Responses
    /// larger than 1 MB are rejected. Credentials are only accepted for <c>https</c> URLs. Requests use a
    /// shared <see cref="HttpClient"/> with its default timeout; use the overload taking an
    /// <see cref="HttpClient"/> to control the timeout or proxy.
    /// </summary>
    /// <exception cref="ArgumentException">A username or password is given and <paramref name="url"/> is not <c>https</c>.</exception>
    public static ITimestampAuthority Http(Uri url, string? username = null, string? password = null)
    {
        ArgumentNullException.ThrowIfNull(url);
        return new HttpTimestampAuthority(url, username, password, HttpTimestampAuthority.SharedClient);
    }

    /// <summary>
    /// Like <see cref="Http(Uri, string?, string?)"/>, but sends requests through <paramref name="httpClient"/>,
    /// so the caller controls the timeout, proxy and handler. The client is not disposed.
    /// </summary>
    /// <exception cref="ArgumentException">A username or password is given and <paramref name="url"/> is not <c>https</c>.</exception>
    public static ITimestampAuthority Http(Uri url, string? username, string? password, HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(httpClient);
        return new HttpTimestampAuthority(url, username, password, httpClient);
    }
}

internal sealed class HttpTimestampAuthority : ITimestampAuthority
{
    internal const int MaxResponseBytes = 1024 * 1024;

    internal static readonly HttpClient SharedClient = new();

    private readonly HttpClient _client;
    private readonly Uri _url;
    private readonly string? _username;
    private readonly string? _password;

    public HttpTimestampAuthority(Uri url, string? username, string? password, HttpClient client)
    {
        if ((username is not null || password is not null) && (!url.IsAbsoluteUri || url.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Credentials can only be sent to an https timestamp URL.", nameof(url));
        }

        _client = client;
        _url = url;
        _username = username;
        _password = password;
    }

    public byte[] RequestTimestamp(ReadOnlyMemory<byte> request)
    {
        using var content = new ByteArrayContent(request.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/timestamp-query");

        using var message = new HttpRequestMessage(HttpMethod.Post, _url) { Content = content };
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/timestamp-reply"));
        if (_username is not null && _password is not null)
        {
            var token = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{_username}:{_password}"));
            message.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
        }

        using var response = _client.Send(message, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
        {
            throw TooLarge();
        }

        using var stream = response.Content.ReadAsStream();
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw TooLarge();
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static HttpRequestException TooLarge()
        => new($"The timestamp response exceeds {MaxResponseBytes} bytes.");
}
