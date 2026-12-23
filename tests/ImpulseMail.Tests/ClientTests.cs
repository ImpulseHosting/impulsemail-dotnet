using System.Net;
using System.Text;
using ImpulseMail;
using Xunit;

namespace ImpulseMail.Tests;

internal sealed class StubHandler : HttpMessageHandler
{
    public HttpRequestMessage? LastRequest { get; private set; }
    public string? LastBody { get; private set; }
    public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } =
        _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
        };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        LastRequest = request;
        LastBody = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
        return Responder(request);
    }
}

public class ClientTests
{
    [Fact]
    public async Task SendsEmailWithHeadersAndChecksUserAgent()
    {
        var handler = new StubHandler
        {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.Accepted)
            {
                Content = new StringContent("""{"message_uid":"m_cs_1","accepted":1,"suppressed":[]}""", Encoding.UTF8, "application/json")
            }
        };
        using var http = new HttpClient(handler);
        using var client = new ImpulseMailClient("imk_dotnet", "https://api.impulsemail.io", httpClient: http);

        var res = await client.Emails.SendAsync(new
        {
            from = "Acme <hello@example.com>",
            to = new[] { "ada@example.org" },
            subject = "Hello .NET",
            text = "Hi"
        }, idempotencyKey: "cs-idem-1");

        Assert.Equal("m_cs_1", res.GetProperty("message_uid").GetString());
        Assert.Equal("Bearer", handler.LastRequest!.Headers.Authorization!.Scheme);
        Assert.Equal("imk_dotnet", handler.LastRequest.Headers.Authorization.Parameter);
        Assert.Contains("impulsemail-dotnet/0.3.0", handler.LastRequest.Headers.UserAgent.ToString());
        Assert.Equal("cs-idem-1", handler.LastRequest.Headers.GetValues("Idempotency-Key").Single());
    }

    [Fact]
    public void VerifiesHmacWebhookSignatures()
    {
        var body = """{"event_uid":"ev_1"}""";
        var secret = "whsec_cs";
        const long now = 1765000000;
        var sig = WebhookVerifier.Sign(body, now, secret);

        Assert.True(WebhookVerifier.Verify(body, now.ToString(), sig, secret, 300, now + 5));
        Assert.False(WebhookVerifier.Verify(body, now.ToString(), sig, secret, 300, now + 301));
        Assert.False(WebhookVerifier.Verify(body + " ", now.ToString(), sig, secret, 300, now));
    }

    [Fact]
    public async Task RejectsPathTraversal()
    {
        using var http = new HttpClient(new StubHandler());
        using var client = new ImpulseMailClient("imk_dotnet", httpClient: http);

        await Assert.ThrowsAsync<ArgumentException>(() => client.Domains.GetAsync("../etc/passwd"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.Webhooks.GetAsync(0));
    }
}
