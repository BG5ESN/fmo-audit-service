using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Data.Sqlite;

namespace EmqxMonitor;

internal static class AuditNotificationEndpoints
{
    internal const string CsrfHeaderName = "X-FAS-CSRF";

    internal static void MapAuditNotificationEndpoints(this WebApplication app)
    {
        var routes = app.MapGroup("/api/audit-notifications").RequireAuthorization();
        routes.AddEndpointFilter(ValidateRequestAsync);
        routes.MapGet("", GetSettings);
        routes.MapPut("/mail", SaveMailAsync);
        routes.MapPost("/mail/import", ImportMailAsync);
        routes.MapPut("/webhook", SaveWebhookAsync);
        routes.MapPost("/{channel}/test", SendTestAsync);
    }

    private static IResult GetSettings(HttpContext context, IAntiforgery antiforgery,
        AuditNotificationSettings settings, AuditNotifications notifications)
    {
        var token = antiforgery.GetAndStoreTokens(context).RequestToken;
        return Results.Ok(new
        {
            CsrfToken = token,
            Mail = settings.MailStatus with
            {
                RecentDelivery = notifications.GetResult("mail", test: false),
                RecentTest = notifications.GetResult("mail", test: true),
            },
            Webhook = settings.WebhookStatus with
            {
                RecentDelivery = notifications.GetResult("webhook", test: false),
                RecentTest = notifications.GetResult("webhook", test: true),
            },
        });
    }

    private static async Task<IResult> SaveMailAsync(HttpContext context, AuditNotificationSettings settings,
        AuditNotifications notifications)
    {
        var saved = await ReadBodyAsync<SaveAuditMailSettings>(context);
        lock (settings.Gate)
        {
            settings.SaveMail(saved);
            notifications.ClearMailTestResult();
        }
        return Results.NoContent();
    }

    private static async Task<IResult> ImportMailAsync(HttpContext context, AuditNotificationSettings settings,
        AuditNotifications notifications)
    {
        // Import is a separate action so a normal mail save never copies legacy fields.
        if ((await ReadBodyAsync<JsonElement>(context)).ValueKind != JsonValueKind.Object)
            return Problem(400, "请求须包含 JSON 对象。");
        lock (settings.Gate)
        {
            settings.ImportMail();
            notifications.ClearMailTestResult();
        }
        return Results.NoContent();
    }

    private static async Task<IResult> SaveWebhookAsync(HttpContext context, AuditNotificationSettings settings)
    {
        var request = await ReadBodyAsync<SaveAuditWebhookSettings>(context);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try { await settings.SaveWebhookAsync(request, timeout.Token); }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Problem(400, "Webhook 地址解析超时，请检查地址后重试。");
        }
        return Results.NoContent();
    }

    private static async Task<IResult> SendTestAsync(string channel, HttpContext context, AuditNotifications notifications)
    {
        if (channel is not ("mail" or "webhook")) return Results.NotFound();
        var request = await ReadBodyAsync<TestRequest>(context);
        return Results.Ok(await notifications.TestAsync(channel, request.Recipient, context.RequestAborted));
    }

    private static async ValueTask<object?> ValidateRequestAsync(EndpointFilterInvocationContext invocation,
        EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            if (!context.Request.HasJsonContentType()) return Problem(415, "请求须使用 JSON。");
            if (!IsSameOrigin(context.Request)) return Problem(403, "请求来源与当前页面不一致。");
            var tokens = context.Request.Headers[CsrfHeaderName];
            if (tokens.Count != 1 || string.IsNullOrWhiteSpace(tokens[0]))
                return Problem(403, "安全令牌无效，请刷新后重试。");
            try
            {
                await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
            }
            catch (AntiforgeryValidationException)
            {
                return Problem(403, "安全令牌无效，请刷新后重试。");
            }
        }

        try { return await next(invocation); }
        catch (BadHttpRequestException ex) { return Problem(ex.StatusCode, "请求无效。"); }
        catch (JsonException) { return Problem(400, "请求须包含有效的 JSON 对象。"); }
        catch (AuditPrivateDestinationConfirmationException)
        {
            return Results.Problem(statusCode: 400, detail: "检测到内网地址，请明确确认该接收器由您管理。",
                extensions: new Dictionary<string, object?> { ["code"] = "private_destination_confirmation_required" });
        }
        catch (AuditNotificationConflictException ex) { return Problem(409, ex.Message); }
        catch (FormatException ex) { return Problem(400, ex.Message); }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or SqliteException)
        {
            return Problem(503, "无法读取或保存通知配置。请检查 FAS 数据目录权限和通知密钥，或重新输入丢失的凭据。");
        }
    }

    private static bool IsSameOrigin(HttpRequest request)
    {
        // Browser Fetch Metadata is evaluated against the public origin before proxy rewriting.
        if (request.Headers.TryGetValue("Sec-Fetch-Site", out var fetchSite))
            return fetchSite.Count == 1 && string.Equals(fetchSite[0], "same-origin", StringComparison.Ordinal);
        if (!request.Headers.TryGetValue("Origin", out var values)) return true;
        return values.Count == 1 &&
            Uri.TryCreate(values[0], UriKind.Absolute, out var origin) &&
            Uri.TryCreate($"{request.Scheme}://{request.Host.ToUriComponent()}", UriKind.Absolute, out var target) &&
            origin.AbsolutePath == "/" && string.IsNullOrEmpty(origin.UserInfo) &&
            string.IsNullOrEmpty(origin.Query) && string.IsNullOrEmpty(origin.Fragment) &&
            string.Equals(origin.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(origin.IdnHost, target.IdnHost, StringComparison.OrdinalIgnoreCase) && origin.Port == target.Port;
    }

    private static async Task<T> ReadBodyAsync<T>(HttpContext context)
    {
        try { return await context.Request.ReadFromJsonAsync<T>(context.RequestAborted) ?? throw new JsonException(); }
        catch (InvalidOperationException) { throw new JsonException(); }
    }

    private static IResult Problem(int status, string detail) => Results.Problem(statusCode: status, detail: detail);

    private sealed record TestRequest(string? Recipient);
}
