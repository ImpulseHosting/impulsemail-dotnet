using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ImpulseMail;

public sealed class ImpulseMailClient : IDisposable
{
    public const string Version = "0.3.0";
    public const string DefaultBaseUrl = "https://api.impulsemail.io";

    private static readonly Regex ControlRe = new(@"[\x00-\x1f\x7f]", RegexOptions.Compiled);
    private static readonly Regex DomainRe = new(@"^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+(?:[a-z]{2,63}|xn--[a-z0-9-]{2,59})$", RegexOptions.Compiled);
    private static readonly Regex PosIntRe = new(@"^[1-9]\d*$", RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _apiKey;
    public string BaseUrl { get; }

    public EmailsClient Emails { get; }
    public DomainsClient Domains { get; }
    public ShieldClient Shield { get; }
    public AdvisorClient Advisor { get; }
    public TestingClient Testing { get; }
    public TemplatesClient Templates { get; }
    public WebhooksClient Webhooks { get; }
    public EventsClient Events { get; }
    public SuppressionsClient Suppressions { get; }
    public DmarcClient Dmarc { get; }
    public SettingsClient Settings { get; }
    public ReportsClient Reports { get; }
    public CredentialsClient Credentials { get; }
    public InboundClient Inbound { get; }
    public TeamClient Team { get; }

    public ImpulseMailClient(
        string? apiKey = null,
        string? baseUrl = null,
        TimeSpan? timeout = null,
        bool allowInsecureHttp = false,
        HttpClient? httpClient = null)
    {
        _apiKey = (apiKey ?? Environment.GetEnvironmentVariable("IMPULSEMAIL_API_KEY") ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(_apiKey))
            throw new ArgumentException("API key is required (pass apiKey or set IMPULSEMAIL_API_KEY).", nameof(apiKey));

        var rawUrl = (baseUrl ?? Environment.GetEnvironmentVariable("IMPULSEMAIL_BASE_URL") ?? DefaultBaseUrl).Trim();
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            throw new ArgumentException("Invalid baseUrl.", nameof(baseUrl));
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            throw new ArgumentException("baseUrl must use https:// or http://.", nameof(baseUrl));
        if (uri.Scheme == Uri.UriSchemeHttp && !allowInsecureHttp && uri.Host is not ("localhost" or "127.0.0.1" or "::1"))
            throw new ArgumentException("baseUrl must use https:// (set allowInsecureHttp: true to override).", nameof(baseUrl));

        var cleanPath = uri.AbsolutePath.TrimEnd('/');
        if (cleanPath.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            cleanPath = cleanPath[..^3];
        var portPart = !uri.IsDefaultPort ? $":{uri.Port}" : string.Empty;
        BaseUrl = $"{uri.Scheme}://{uri.Host}{portPart}{cleanPath}";

        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = false };
            _http = new HttpClient(handler) { Timeout = timeout ?? TimeSpan.FromSeconds(30) };
            _ownsHttp = true;
        }

        Emails = new EmailsClient(this);
        Domains = new DomainsClient(this);
        Shield = new ShieldClient(this);
        Advisor = new AdvisorClient(this);
        Testing = new TestingClient(this);
        Templates = new TemplatesClient(this);
        Webhooks = new WebhooksClient(this);
        Events = new EventsClient(this);
        Suppressions = new SuppressionsClient(this);
        Dmarc = new DmarcClient(this);
        Settings = new SettingsClient(this);
        Reports = new ReportsClient(this);
        Credentials = new CredentialsClient(this);
        Inbound = new InboundClient(this);
        Team = new TeamClient(this);
    }

    public Task<JsonElement> HealthAsync(CancellationToken ct = default) =>
        RequestAsync(HttpMethod.Get, "/healthz", null, null, ct);

    public async Task<JsonElement> RequestAsync(
        HttpMethod method,
        string path,
        object? body = null,
        IDictionary<string, string>? extraHeaders = null,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(method, BaseUrl + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("User-Agent", $"impulsemail-dotnet/{Version}");

        if (extraHeaders is not null)
        {
            foreach (var kv in extraHeaders)
                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ImpulseMailException("Request timed out.", 0, "timeout", ex.Message, innerException: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new ImpulseMailException($"Network error: {ex.Message}", 0, "network_error", ex.Message, innerException: ex);
        }

        using (resp)
        {
            var status = (int)resp.StatusCode;
            var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (status >= 300 && status < 400)
                throw new ImpulseMailException("HTTP redirects are not allowed.", status, "redirect_not_allowed", rawBody: raw);

            JsonDocument? doc = null;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try { doc = JsonDocument.Parse(raw); } catch (JsonException) { doc = null; }
            }

            if (status < 200 || status >= 300)
            {
                var errCode = $"http_{status}";
                var detail = raw;
                if (doc is not null && doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("error", out var eProp) && eProp.ValueKind == JsonValueKind.String)
                        errCode = eProp.GetString() ?? errCode;
                    if (doc.RootElement.TryGetProperty("detail", out var dProp) && dProp.ValueKind == JsonValueKind.String)
                        detail = dProp.GetString() ?? detail;
                }
                int? retryAfter = null;
                if (resp.Headers.TryGetValues("Retry-After", out var raVals) && int.TryParse(raVals.FirstOrDefault(), out var ra))
                    retryAfter = ra;
                doc?.Dispose();
                throw new ImpulseMailException($"ImpulseMail API error ({status} {errCode}): {detail}", status, errCode, detail, retryAfter, raw);
            }

            if (doc is null)
            {
                if (!string.IsNullOrWhiteSpace(raw))
                    throw new ImpulseMailException("Invalid JSON response from ImpulseMail API.", status, "invalid_json", rawBody: raw);
                using var empty = JsonDocument.Parse("{}");
                return empty.RootElement.Clone();
            }

            using (doc)
            {
                return doc.RootElement.Clone();
            }
        }
    }

    internal static string SafeSegment(string value, string label = "id")
    {
        var clean = (value ?? string.Empty).Trim();
        if (clean.Length == 0 || clean.Length > 254 || clean.Contains("..") || clean.Contains('/') || clean.Contains('\\') || ControlRe.IsMatch(clean))
            throw new ArgumentException($"Invalid {label}.", label);
        return Uri.EscapeDataString(clean);
    }

    internal static string SafeDomain(string domain)
    {
        var clean = (domain ?? string.Empty).Trim().ToLowerInvariant().TrimEnd('.');
        if (!DomainRe.IsMatch(clean))
            throw new ArgumentException("Invalid domain.", nameof(domain));
        return clean;
    }

    internal static string SafeIntId(long id, string label = "id")
    {
        var s = id.ToString();
        if (!PosIntRe.IsMatch(s))
            throw new ArgumentException($"Invalid {label}.", label);
        return s;
    }

    internal static string Query(params (string Key, string? Value)[] pairs)
    {
        var items = new List<string>();
        foreach (var (k, v) in pairs)
        {
            if (!string.IsNullOrEmpty(v))
                items.Add($"{Uri.EscapeDataString(k)}={Uri.EscapeDataString(v)}");
        }
        return items.Count == 0 ? string.Empty : "?" + string.Join("&", items);
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}

public sealed class EmailsClient
{
    private readonly ImpulseMailClient _c;
    internal EmailsClient(ImpulseMailClient c) => _c = c;

    public Task<JsonElement> SendAsync(object payload, string? idempotencyKey = null, CancellationToken ct = default)
    {
        var hdrs = !string.IsNullOrWhiteSpace(idempotencyKey)
            ? new Dictionary<string, string> { ["Idempotency-Key"] = idempotencyKey.Trim() }
            : null;
        return _c.RequestAsync(HttpMethod.Post, "/v1/send", payload, hdrs, ct);
    }

    public Task<JsonElement> BatchAsync(IEnumerable<object> messages, string? idempotencyKey = null, CancellationToken ct = default)
    {
        var hdrs = !string.IsNullOrWhiteSpace(idempotencyKey)
            ? new Dictionary<string, string> { ["Idempotency-Key"] = idempotencyKey.Trim() }
            : null;
        return _c.RequestAsync(HttpMethod.Post, "/v1/send/batch", new { messages }, hdrs, ct);
    }

    public Task<JsonElement> GetAsync(string messageUid, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Get, $"/v1/messages/{ImpulseMailClient.SafeSegment(messageUid, "messageUid")}", ct: ct);

    public Task<JsonElement> ResendAsync(string messageUid, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Post, $"/v1/messages/{ImpulseMailClient.SafeSegment(messageUid, "messageUid")}/resend", ct: ct);

    public Task<JsonElement> ListScheduledAsync(CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Get, "/v1/scheduled", ct: ct);

    public Task<JsonElement> CancelAsync(string messageUid, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Delete, $"/v1/messages/{ImpulseMailClient.SafeSegment(messageUid, "messageUid")}/schedule", ct: ct);
}

public sealed class DomainsClient
{
    private readonly ImpulseMailClient _c;
    internal DomainsClient(ImpulseMailClient c) => _c = c;

    public Task<JsonElement> ListAsync(CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Get, "/v1/domains", ct: ct);
    public Task<JsonElement> GetAsync(string domain, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Get, $"/v1/domains/{ImpulseMailClient.SafeDomain(domain)}", ct: ct);
    public Task<JsonElement> CreateAsync(string domain, string listUnsubMode = "off", CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Post, "/v1/domains", new { domain = ImpulseMailClient.SafeDomain(domain), list_unsub_mode = listUnsubMode }, ct: ct);
    public Task<JsonElement> UpdateAsync(string domain, object patch, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Patch, $"/v1/domains/{ImpulseMailClient.SafeDomain(domain)}", patch, ct: ct);
    public Task<JsonElement> VerifyAsync(string domain, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Post, $"/v1/domains/{ImpulseMailClient.SafeDomain(domain)}/verify", ct: ct);
    public Task<JsonElement> AuditAsync(string domain, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Get, $"/v1/domains/{ImpulseMailClient.SafeDomain(domain)}/audit", ct: ct);
    public Task<JsonElement> GetBimiAsync(string domain, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Get, $"/v1/domains/{ImpulseMailClient.SafeDomain(domain)}/bimi", ct: ct);
    public Task<JsonElement> DeleteBimiAsync(string domain, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Delete, $"/v1/domains/{ImpulseMailClient.SafeDomain(domain)}/bimi", ct: ct);
    public Task<JsonElement> DeleteAsync(string domain, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Delete, $"/v1/domains/{ImpulseMailClient.SafeDomain(domain)}", ct: ct);
}

public sealed class ShieldClient
{
    private readonly ImpulseMailClient _c;
    internal ShieldClient(ImpulseMailClient c) => _c = c;

    public Task<JsonElement> SummaryAsync(string? domain = null, int? days = null, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Get, "/v1/shield/summary" + ImpulseMailClient.Query(("domain", domain), ("days", days?.ToString())), ct: ct);
    public Task<JsonElement> GetMtastsAsync(string domain, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Get, $"/v1/domains/{ImpulseMailClient.SafeDomain(domain)}/mtasts", ct: ct);
    public Task<JsonElement> SaveMtastsAsync(string domain, object policy, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Put, $"/v1/domains/{ImpulseMailClient.SafeDomain(domain)}/mtasts", policy, ct: ct);
    public Task<JsonElement> DeleteMtastsAsync(string domain, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Delete, $"/v1/domains/{ImpulseMailClient.SafeDomain(domain)}/mtasts", ct: ct);
    public Task<JsonElement> TlsRptReportsAsync(string? domain = null, int? days = null, int? limit = null, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Get, "/v1/tlsrpt/reports" + ImpulseMailClient.Query(("domain", domain), ("days", days?.ToString()), ("limit", limit?.ToString())), ct: ct);
}

public sealed class AdvisorClient
{
    private readonly ImpulseMailClient _c;
    internal AdvisorClient(ImpulseMailClient c) => _c = c;

    public Task<JsonElement> AdvisorAsync(string? domain = null, int? days = null, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Get, "/v1/deliverability/advisor" + ImpulseMailClient.Query(("domain", domain), ("days", days?.ToString())), ct: ct);
    public Task<JsonElement> PostmasterAsync(string? domain = null, int? days = null, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Get, "/v1/reputation/postmaster" + ImpulseMailClient.Query(("domain", domain), ("days", days?.ToString())), ct: ct);
    public Task<JsonElement> SndsAsync(int? days = null, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Get, "/v1/reputation/snds" + ImpulseMailClient.Query(("days", days?.ToString())), ct: ct);
}

public sealed class TestingClient
{
    private readonly ImpulseMailClient _c;
    internal TestingClient(ImpulseMailClient c) => _c = c;

    public Task<JsonElement> AuditAsync(string domain, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Post, "/v1/testing/audit", new { domain = ImpulseMailClient.SafeDomain(domain) }, ct: ct);
    public Task<JsonElement> ValidateAsync(string email, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Post, "/v1/validate", new { email }, ct: ct);
    public Task<JsonElement> ValidateBatchAsync(IEnumerable<string> emails, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Post, "/v1/validate/batch", new { emails }, ct: ct);
    public Task<JsonElement> RunPlacementAsync(object payload, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Post, "/v1/tests/placement", payload, ct: ct);
    public Task<JsonElement> ListPlacementsAsync(int? limit = null, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Get, "/v1/tests/placement" + ImpulseMailClient.Query(("limit", limit?.ToString())), ct: ct);
    public Task<JsonElement> GetPlacementAsync(string id, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Get, $"/v1/tests/placement/{ImpulseMailClient.SafeSegment(id, "id")}", ct: ct);
}

public sealed class TemplatesClient
{
    private readonly ImpulseMailClient _c;
    internal TemplatesClient(ImpulseMailClient c) => _c = c;

    public Task<JsonElement> ListAsync(CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Get, "/v1/templates", ct: ct);
    public Task<JsonElement> GetAsync(string slug, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Get, $"/v1/templates/{ImpulseMailClient.SafeSegment(slug, "slug")}", ct: ct);
    public Task<JsonElement> SaveAsync(object payload, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Post, "/v1/templates", payload, ct: ct);
    public Task<JsonElement> DeleteAsync(string slug, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Delete, $"/v1/templates/{ImpulseMailClient.SafeSegment(slug, "slug")}", ct: ct);
    public Task<JsonElement> CompileAsync(object payload, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Post, "/v1/templates/compile", payload, ct: ct);
    public Task<JsonElement> ListLayoutsAsync(CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Get, "/v1/layouts", ct: ct);
    public Task<JsonElement> GetLayoutAsync(string slug, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Get, $"/v1/layouts/{ImpulseMailClient.SafeSegment(slug, "slug")}", ct: ct);
    public Task<JsonElement> SaveLayoutAsync(object payload, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Post, "/v1/layouts", payload, ct: ct);
    public Task<JsonElement> DeleteLayoutAsync(string slug, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Delete, $"/v1/layouts/{ImpulseMailClient.SafeSegment(slug, "slug")}", ct: ct);
    public Task<JsonElement> ListTopicsAsync(CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Get, "/v1/topics", ct: ct);
    public Task<JsonElement> SaveTopicAsync(object payload, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Post, "/v1/topics", payload, ct: ct);
    public Task<JsonElement> DeleteTopicAsync(string slug, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Delete, $"/v1/topics/{ImpulseMailClient.SafeSegment(slug, "slug")}", ct: ct);
    public Task<JsonElement> GetPreferencesAsync(string email, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Get, $"/v1/preferences/{ImpulseMailClient.SafeSegment(email, "email")}", ct: ct);
    public Task<JsonElement> UpdatePreferencesAsync(string email, object payload, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Put, $"/v1/preferences/{ImpulseMailClient.SafeSegment(email, "email")}", payload, ct: ct);
}

public sealed class WebhooksClient
{
    private readonly ImpulseMailClient _c;
    internal WebhooksClient(ImpulseMailClient c) => _c = c;

    public Task<JsonElement> ListAsync(CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Get, "/v1/webhooks", ct: ct);
    public Task<JsonElement> GetAsync(long id, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Get, $"/v1/webhooks/{ImpulseMailClient.SafeIntId(id)}", ct: ct);
    public Task<JsonElement> CreateAsync(string url, IEnumerable<string> events, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Post, "/v1/webhooks", new { url, events }, ct: ct);
    public Task<JsonElement> UpdateAsync(long id, object patch, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Patch, $"/v1/webhooks/{ImpulseMailClient.SafeIntId(id)}", patch, ct: ct);
    public Task<JsonElement> DeleteAsync(long id, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Delete, $"/v1/webhooks/{ImpulseMailClient.SafeIntId(id)}", ct: ct);
    public Task<JsonElement> TestAsync(long id, string eventType = "delivered", CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Post, $"/v1/webhooks/{ImpulseMailClient.SafeIntId(id)}/test", new { event_type = eventType }, ct: ct);
    public Task<JsonElement> ListDeliveriesAsync(long id, int? limit = null, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Get, $"/v1/webhooks/{ImpulseMailClient.SafeIntId(id)}/deliveries" + ImpulseMailClient.Query(("limit", limit?.ToString())), ct: ct);
    public Task<JsonElement> ReplayDeliveryAsync(long deliveryId, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Post, $"/v1/webhooks/deliveries/{ImpulseMailClient.SafeIntId(deliveryId)}/replay", ct: ct);
    public Task<JsonElement> ReplayEventAsync(long id, string eventUid, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Post, $"/v1/webhooks/{ImpulseMailClient.SafeIntId(id)}/replay-event", new { event_uid = eventUid }, ct: ct);
    public bool Verify(string rawBody, string? timestamp, string? signature, string secret, long toleranceSeconds = 300) =>
        WebhookVerifier.Verify(rawBody, timestamp, signature, secret, toleranceSeconds);
}

public sealed class EventsClient
{
    private readonly ImpulseMailClient _c;
    internal EventsClient(ImpulseMailClient c) => _c = c;
    public Task<JsonElement> ListAsync(string? type = null, string? domain = null, int? limit = null, long? cursor = null, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Get, "/v1/events" + ImpulseMailClient.Query(("type", type), ("domain", domain), ("limit", limit?.ToString()), ("cursor", cursor?.ToString())), ct: ct);
}

public sealed class SuppressionsClient
{
    private readonly ImpulseMailClient _c;
    internal SuppressionsClient(ImpulseMailClient c) => _c = c;
    public Task<JsonElement> ListAsync(string? search = null, int? limit = null, long? cursor = null, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Get, "/v1/suppressions" + ImpulseMailClient.Query(("search", search), ("limit", limit?.ToString()), ("cursor", cursor?.ToString())), ct: ct);
    public Task<JsonElement> AddAsync(string email, string reason = "manual", CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Post, "/v1/suppressions", new { email, reason }, ct: ct);
    public Task<JsonElement> RemoveAsync(string email, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Delete, $"/v1/suppressions/{ImpulseMailClient.SafeSegment(email, "email")}", ct: ct);
}

public sealed class DmarcClient
{
    private readonly ImpulseMailClient _c;
    internal DmarcClient(ImpulseMailClient c) => _c = c;
    public Task<JsonElement> ReportsAsync(string? domain = null, int? days = null, int? limit = null, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Get, "/v1/dmarc/reports" + ImpulseMailClient.Query(("domain", domain), ("days", days?.ToString()), ("limit", limit?.ToString())), ct: ct);
}

public sealed class SettingsClient
{
    private readonly ImpulseMailClient _c;
    internal SettingsClient(ImpulseMailClient c) => _c = c;
    public Task<JsonElement> GetTrackingAsync(CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Get, "/v1/settings/tracking", ct: ct);
    public Task<JsonElement> UpdateTrackingAsync(object payload, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Patch, "/v1/settings/tracking", payload, ct: ct);
}

public sealed class ReportsClient
{
    private readonly ImpulseMailClient _c;
    internal ReportsClient(ImpulseMailClient c) => _c = c;
    public Task<JsonElement> SummaryAsync(int? days = null, string? domain = null, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Get, "/v1/reports/summary" + ImpulseMailClient.Query(("days", days?.ToString()), ("domain", domain)), ct: ct);
    public Task<JsonElement> ChartsAsync(int? days = null, string? domain = null, string? tag = null, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Get, "/v1/reports/charts" + ImpulseMailClient.Query(("days", days?.ToString()), ("domain", domain), ("tag", tag)), ct: ct);
}

public sealed class CredentialsClient
{
    private readonly ImpulseMailClient _c;
    internal CredentialsClient(ImpulseMailClient c) => _c = c;
    public Task<JsonElement> ListAsync(CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Get, "/v1/credentials", ct: ct);
    public Task<JsonElement> CreateAsync(object payload, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Post, "/v1/credentials", payload, ct: ct);
    public Task<JsonElement> RevokeAsync(long id, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Delete, $"/v1/credentials/{ImpulseMailClient.SafeIntId(id)}", ct: ct);
}

public sealed class InboundClient
{
    private readonly ImpulseMailClient _c;
    internal InboundClient(ImpulseMailClient c) => _c = c;
    public Task<JsonElement> ListAsync(CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Get, "/v1/inbound", ct: ct);
    public Task<JsonElement> SetAsync(string domain, string webhookUrl, bool enabled = true, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Put, $"/v1/inbound/{ImpulseMailClient.SafeDomain(domain)}", new { webhook_url = webhookUrl, enabled }, ct: ct);
    public Task<JsonElement> DeleteAsync(string domain, CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Delete, $"/v1/inbound/{ImpulseMailClient.SafeDomain(domain)}", ct: ct);
}

public sealed class TeamClient
{
    private readonly ImpulseMailClient _c;
    internal TeamClient(ImpulseMailClient c) => _c = c;
    public Task<JsonElement> ListAsync(CancellationToken ct = default) => _c.RequestAsync(HttpMethod.Get, "/v1/team", ct: ct);
    public Task<JsonElement> InviteAsync(string email, string role, string? displayName = null, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Post, "/v1/team", new { email, role, display_name = displayName }, ct: ct);
    public Task<JsonElement> UpdateRoleAsync(long id, string role, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Patch, $"/v1/team/{ImpulseMailClient.SafeIntId(id)}", new { role }, ct: ct);
    public Task<JsonElement> RemoveAsync(long id, CancellationToken ct = default) =>
        _c.RequestAsync(HttpMethod.Delete, $"/v1/team/{ImpulseMailClient.SafeIntId(id)}", ct: ct);
}
