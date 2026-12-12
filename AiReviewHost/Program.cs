using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using DreamAlpha.AiReview;
using KiteConnectSample;

var reconcileOnly = args.Length == 1 && args[0] == "--reconcile-efforts";
if (args.Contains("--reconcile-efforts", StringComparer.Ordinal) && !reconcileOnly)
    throw new ArgumentException("Use --reconcile-efforts by itself for local catalogue reconciliation.");
var builder = WebApplication.CreateBuilder(reconcileOnly ? Array.Empty<string>() : args);
// Authorization codes and state arrive in the callback URL. Disable default request/query logs.
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:8792");
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 32 * 1024);
var secret = Environment.GetEnvironmentVariable("DREAMALPHA_AI_HOST_SECRET");
if (!reconcileOnly && (string.IsNullOrEmpty(secret) || secret.Length < 32)) throw new InvalidOperationException("DREAMALPHA_AI_HOST_SECRET must contain a private gateway secret of at least 32 characters.");
var root = Environment.GetEnvironmentVariable("DREAMALPHA_AI_ROOT") ?? Directory.GetCurrentDirectory();
var dashboard = Environment.GetEnvironmentVariable("DREAMALPHA_AI_DASHBOARD_ORIGIN") ?? "http://127.0.0.1:8791";
if (!Uri.TryCreate(dashboard, UriKind.Absolute, out var dashboardUri) || dashboardUri.Scheme != "http" || dashboardUri.Host != "127.0.0.1" || !string.IsNullOrEmpty(dashboardUri.UserInfo) || dashboardUri.AbsolutePath != "/" || !string.IsNullOrEmpty(dashboardUri.Query) || !string.IsNullOrEmpty(dashboardUri.Fragment))
    throw new InvalidOperationException("The AI dashboard origin must be an HTTP 127.0.0.1 origin.");
dashboard = dashboardUri.GetLeftPart(UriPartial.Authority);
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(30) }) { Timeout = Timeout.InfiniteTimeSpan });
builder.Services.AddSingleton<ICredentialProtection, WindowsCredentialProtection>();
builder.Services.AddSingleton(sp => new CredentialVault(root, sp.GetRequiredService<ICredentialProtection>()));
builder.Services.AddSingleton<IRequestDiagnosticsSink>(new FileRequestDiagnosticsSink(root));
builder.Services.AddSingleton<IdTokenValidator>();
builder.Services.AddSingleton<OAuthService>();
builder.Services.AddSingleton<IAiProvider, OpenAiProvider>();
builder.Services.AddSingleton<Func<AppDbContext>>(() => new AppDbContext());
builder.Services.AddSingleton<AiReviewService>();
builder.Services.AddHostedService<ParentLifetime>();
var app = builder.Build();
if (reconcileOnly)
{
    var reconciliation = await app.Services.GetRequiredService<AiReviewService>().ReconcileEffortCatalogueAsync(CancellationToken.None);
    Console.WriteLine(JsonSerializer.Serialize(reconciliation, AiJson.Options));
    return;
}

app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    if (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote) || !string.Equals(context.Request.Host.Value, "127.0.0.1:8792", StringComparison.Ordinal))
    { context.Response.StatusCode = 403; return; }
    if (context.Request.Path.StartsWithSegments("/api/ai") && (context.Request.Headers["X-DreamAlpha-Gateway"].Count != 1 || !IdTokenValidator.FixedEquals(context.Request.Headers["X-DreamAlpha-Gateway"].ToString(), secret)))
    { context.Response.StatusCode = 403; await context.Response.WriteAsJsonAsync(new { error = new { code = "gateway_required", message = "Use the local Dream Alpha dashboard gateway." } }); return; }
    try { await next(context); }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
    catch (Exception exception)
    {
        if (context.Response.HasStarted) return;
        var failure = SafeFailure(exception);
        context.Response.StatusCode = failure.Status;
        await context.Response.WriteAsJsonAsync(new { error = new { code = failure.Code, message = failure.Message, diagnostics = failure.Diagnostics } });
    }
});
app.MapGet("/health.json", () => new { service = "DreamAlpha.AiHost", ready = true });
app.MapGet("/api/ai/status", (AiReviewService ai, CancellationToken ct) => ai.StatusAsync(ct));
app.MapGet("/api/ai/models", (string? billingRoute, AiReviewService ai, CancellationToken ct) => ai.ModelsAsync(AiRoutes.Check(billingRoute), ct));
app.MapPost("/api/ai/models/refresh", (RouteBody body, AiReviewService ai, CancellationToken ct) => ai.RefreshModelsAsync(AiRoutes.Check(body.BillingRoute), ct));
app.MapPost("/api/ai/connect", async (RouteBody body, OAuthService oauth, CancellationToken ct) =>
{
    if (AiRoutes.Check(body.BillingRoute) != AiRoutes.Allowance) throw new AiFailure("api_key_required", "Use API credentials to connect the API billing route.");
    return new { authorizationUrl = await oauth.StartAsync(ct) };
});
app.MapPost("/api/ai/api-credentials", (ApiCredentialBody body, AiReviewService ai, CancellationToken ct) => ai.SaveApiCredentialsAsync(body.ApiKey, body.Label, ct));
app.MapPost("/api/ai/allowance-policy", async (PolicyBody body, OAuthService oauth, CancellationToken ct) =>
{ await oauth.ConfirmPolicyAsync(body.Confirmed, ct); return new { confirmed = body.Confirmed }; });
app.MapPost("/api/ai/review-preview", (ReviewRequest body, AiReviewService ai, CancellationToken ct) => ai.PreviewAsync(body, ct));
app.MapPost("/api/ai/reviews", async (ReviewRequest body, AiReviewService ai, HttpContext context) =>
{
    context.Response.ContentType = "text/event-stream; charset=utf-8";
    context.Response.Headers["X-Accel-Buffering"] = "no";
    await ReviewEventStream.RunAsync(async (emit, cancellation) =>
    {
        try { await ai.ReviewAsync(body, emit, cancellation); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception e)
        {
            var failure = SafeFailure(e);
            await emit(new { type = "error", code = failure.Code, message = failure.Message, diagnostics = failure.Diagnostics });
        }
    }, async (frame, cancellation) =>
    {
        await context.Response.WriteAsync(frame, cancellation);
        await context.Response.Body.FlushAsync(cancellation);
    }, context.RequestAborted);
});
app.MapGet("/auth/callback", async (HttpContext context, OAuthService oauth) =>
{
    string? Value(string name) { var values = context.Request.Query[name]; if (values.Count > 1) throw new AiFailure("oauth_callback_invalid", "The sign-in response was invalid."); return values.Count == 1 ? values[0] : null; }
    var success = false; var message = "AI sign-in completed. Return to the stock page and refresh models.";
    try
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted); deadline.CancelAfter(TimeSpan.FromSeconds(60));
        await oauth.CompleteAsync(Value("state"), Value("code"), Value("client_id"), Value("error"), deadline.Token); success = true;
    }
    catch (Exception e) { message = SafeFailure(e).Message; context.Response.StatusCode = 400; }
    var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
    context.Response.Headers.ContentSecurityPolicy = $"default-src 'none'; script-src 'nonce-{nonce}'; style-src 'unsafe-inline'; base-uri 'none'; frame-ancestors 'none'";
    context.Response.ContentType = "text/html; charset=utf-8";
    var script = success ? $"<script nonce=\"{nonce}\">if(window.opener)window.opener.postMessage({{type:'dreamalpha-ai-connected'}},{JsonSerializer.Serialize(dashboard)});</script>" : "";
    await context.Response.WriteAsync($"<!doctype html><html><head><meta charset=\"utf-8\"><title>Dream Alpha AI connection</title></head><body><h1>Dream Alpha AI connection</h1><p>{HtmlEncoder.Default.Encode(message)}</p><p><a href=\"{HtmlEncoder.Default.Encode(dashboard)}\">Return to dashboard</a></p>{script}</body></html>");
});
await app.RunAsync();

static AiFailure SafeFailure(Exception error)
{
    AiFailure failure = error switch
    {
        AiFailure safe => safe,
        JsonException or BadHttpRequestException => new("invalid_request", "The AI request was invalid."),
        OperationCanceledException => new("request_timeout", "The AI request timed out or was cancelled. No automatic retry was submitted.", 504),
        HttpRequestException or IOException => new("provider_connection_failed", "The AI connection was interrupted. No automatic retry or billing fallback was submitted.", 502),
        _ => new("ai_service_error", "The AI service could not complete this request. No automatic retry or billing fallback was submitted.", 500)
    };
    if (failure.Diagnostics is null && error.Data[RequestDiagnosticsTrace.ExceptionDataKey] is RequestDiagnosticsSnapshot diagnostics)
        failure.Diagnostics = diagnostics;
    return failure;
}

public sealed record RouteBody(string BillingRoute);
public sealed record ApiCredentialBody(string ApiKey, string? Label);
public sealed record PolicyBody(bool Confirmed);
public partial class Program { }

public sealed class ParentLifetime(IHostApplicationLifetime lifetime) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("DREAMALPHA_AI_PARENT_PID"), out var pid) || pid <= 0) return;
        var startValue = Environment.GetEnvironmentVariable("DREAMALPHA_AI_PARENT_START_MS");
        var hasExpectedStart = long.TryParse(startValue, out var expectedStart);
        try
        {
            using var parent = Process.GetProcessById(pid);
            var actualStart = new DateTimeOffset(parent.StartTime.ToUniversalTime()).ToUnixTimeMilliseconds();
            if (hasExpectedStart && Math.Abs(actualStart - expectedStart) > 1500) { lifetime.StopApplication(); return; }
            await parent.WaitForExitAsync(stoppingToken);
            lifetime.StopApplication();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { lifetime.StopApplication(); }
    }
}
