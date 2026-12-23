# ImpulseMail .NET SDK (`ImpulseMail`)

Official zero-dependency C# / .NET 8 SDK for all **73 ImpulseMail v1 HTTP API endpoints** and constant-time HMAC-SHA256 webhook verification.

## Install

```bash
dotnet add package ImpulseMail
```

## Quickstart

```csharp
using ImpulseMail;

using var mail = new ImpulseMailClient(Environment.GetEnvironmentVariable("IMPULSEMAIL_API_KEY"));

var res = await mail.Emails.SendAsync(new
{
    from = "Acme <hello@yourdomain.com>",
    to = new[] { "ada@example.org" },
    subject = "Welcome to Acme",
    html = "<h1>Hello Ada!</h1>",
    text = "Hello Ada!",
    stream = "transactional",
    list_unsubscribe = false,
}, idempotencyKey: "welcome-ada");

Console.WriteLine(res.GetProperty("message_uid").GetString());
```

## License

MIT — Practical Objects, LLC dba Impulse Hosting
