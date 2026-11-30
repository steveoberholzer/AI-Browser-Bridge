using System.Net;
using System.Text.Json;
using System.Threading.RateLimiting;
using Bridge.Core.Api;
using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;
using Bridge.Governance;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bridge.Api;

public sealed class BridgeApiOptions
{
    public int Port { get; set; } = 9876;
    /// <summary>If the port is busy, try the next N ports and publish the chosen one via the discovery file.</summary>
    public int PortProbeCount { get; set; } = 10;
    public long MaxRequestBodyBytes { get; set; } = 256 * 1024;
    public int RequestsPerMinutePerAgent { get; set; } = 600;
    public int PublicRequestsPerMinute { get; set; } = 30;
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(90);
    public bool WriteDiscoveryFile { get; set; } = true;
    public string? DiscoveryFilePath { get; set; }
}

/// <summary>Everything the API needs, as interfaces and governance services. No engine objects are exposed.</summary>
public sealed record BridgeApiServices(
    ActionDispatcher Dispatcher,
    AgentRegistry Agents,
    TaskService Tasks,
    GovernanceState Governance,
    LeaseService Leases,
    ApprovalService Approvals,
    IBrowserController Browser,
    IOperatorChannel Operator,
    IRecordingService Recordings,
    IKnowledgeRepository Knowledge,
    IEventBus Events,
    IClock Clock);

/// <summary>
/// In-process loopback HTTP host. Binds 127.0.0.1 only, validates Host and rejects browser-originated requests
/// (Origin / Sec-Fetch-* headers), has no CORS, limits body size, rate-limits and times out requests.
/// </summary>
public sealed class BridgeApiHost : IAsyncDisposable
{
    public const string ApiVersion = "v1";
    public const string Prefix = "/api/v1";
    private readonly BridgeApiServices _services;
    private readonly BridgeApiOptions _options;
    private readonly ILoggerFactory _loggerFactory;
    private WebApplication? _app;

    public BridgeApiHost(BridgeApiServices services, BridgeApiOptions options, ILoggerFactory loggerFactory)
    {
        _services = services;
        _options = options;
        _loggerFactory = loggerFactory;
    }

    public int Port { get; private set; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";
    public bool IsRunning => _app is not null;
    public string? StartError { get; private set; }

    public async Task StartAsync(CancellationToken ct = default)
    {
        Exception? last = null;
        var ports = _options.Port == 0 ? [0] : Enumerable.Range(_options.Port, Math.Max(1, _options.PortProbeCount));
        foreach (var port in ports)
        {
            try
            {
                var app = Build(port);
                await app.StartAsync(ct).ConfigureAwait(false);
                _app = app;
                var addresses = app.Urls;
                Port = port != 0 ? port : new Uri(addresses.First()).Port;
                if (_options.WriteDiscoveryFile) WriteDiscovery();
                StartError = null;
                return;
            }
            catch (IOException ex) { last = ex; }
            catch (Exception ex) when (ex.InnerException is IOException or System.Net.Sockets.SocketException) { last = ex; }
        }
        StartError = last?.Message ?? "Unable to bind";
        throw new InvalidOperationException($"Could not bind the bridge API on 127.0.0.1 ports {_options.Port}-{_options.Port + _options.PortProbeCount - 1}: {StartError}", last);
    }

    private WebApplication Build(int port)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production, ApplicationName = typeof(BridgeApiHost).Assembly.GetName().Name });
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_loggerFactory);
        builder.Services.AddSingleton(_services);
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, port); // loopback only, never 0.0.0.0
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = _options.MaxRequestBodyBytes;
            k.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
            k.Limits.MaxRequestLineSize = 8 * 1024;
            k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            k.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(2);
            k.Limits.MaxConcurrentConnections = 64;
        });
        builder.Services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            o.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
            o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        });
        var app = builder.Build();
        app.Urls.Clear();
        var log = _loggerFactory.CreateLogger("Bridge.Api");
        var limiter = CreateLimiter();
        var publicLimiter = CreatePublicLimiter();

        app.Use(async (ctx, next) =>
        {
            var requestId = Ids.New("req");
            ctx.Items[ApiContext.RequestIdKey] = requestId;
            ctx.Items[ApiContext.CorrelationKey] = ctx.Request.Headers["X-Correlation-Id"].FirstOrDefault() is { Length: > 0 and <= 100 } c ? c : requestId;
            ctx.Response.Headers["X-Request-Id"] = requestId;
            ctx.Response.Headers["Cache-Control"] = "no-store";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";

            // DNS-rebinding defence: only literal loopback hosts with our port.
            var host = ctx.Request.Host;
            if (!host.HasValue || host.Port != Port || !(host.Host is "127.0.0.1" or "localhost"))
            {
                await ApiResults.Error(ctx, 421, ErrorCodes.InvalidHost, "Untrusted Host header.");
                return;
            }
            // Browser pages must never reach the bridge: reject anything carrying browser request metadata.
            if (ctx.Request.Headers.ContainsKey("Origin") || ctx.Request.Headers.ContainsKey("Sec-Fetch-Site") ||
                ctx.Request.Headers.ContainsKey("Sec-Fetch-Mode") || ctx.Request.Headers.ContainsKey("Referer"))
            {
                await ApiResults.Error(ctx, 403, ErrorCodes.InvalidOrigin, "Browser-originated requests are not accepted. Use the bridge CLI or an HTTP client.");
                return;
            }
            if (HttpMethods.IsOptions(ctx.Request.Method))
            {
                await ApiResults.Error(ctx, 405, ErrorCodes.InvalidRequest, "CORS is not supported.");
                return;
            }
            if ((HttpMethods.IsPost(ctx.Request.Method) || HttpMethods.IsPut(ctx.Request.Method)) && ctx.Request.ContentLength is > 0 &&
                ctx.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true)
            {
                await ApiResults.Error(ctx, 415, ErrorCodes.InvalidRequest, "Content-Type must be application/json.");
                return;
            }
            if (ctx.Request.ContentLength > _options.MaxRequestBodyBytes)
            {
                await ApiResults.Error(ctx, 413, ErrorCodes.PayloadTooLarge, $"Request body exceeds {_options.MaxRequestBodyBytes} bytes.");
                return;
            }

            var path = ctx.Request.Path.Value ?? "";
            var isPublic = ApiRoutes.IsPublic(path);
            if (!isPublic)
            {
                var auth = ctx.Request.Headers.Authorization.FirstOrDefault();
                var token = auth is not null && auth.StartsWith("Bearer ", StringComparison.Ordinal) ? auth[7..].Trim() : null;
                var agent = _services.Agents.Authenticate(token);
                if (agent is null)
                {
                    ctx.Response.Headers.WWWAuthenticate = "Bearer";
                    await ApiResults.Error(ctx, 401, ErrorCodes.Unauthorized, "A valid bearer token is required. Pair this agent with 'bridge pair'.");
                    return;
                }
                ctx.Items[ApiContext.AgentKey] = agent;
                using var lease = limiter.AttemptAcquire(agent.Id);
                if (!lease.IsAcquired)
                {
                    ctx.Response.Headers.RetryAfter = "5";
                    await ApiResults.Error(ctx, 429, ErrorCodes.RateLimited, "Too many requests.", retryable: true);
                    return;
                }
            }
            else
            {
                using var lease = publicLimiter.AttemptAcquire(path.Contains("pairing") ? "pairing" : "public");
                if (!lease.IsAcquired)
                {
                    ctx.Response.Headers.RetryAfter = "10";
                    await ApiResults.Error(ctx, 429, ErrorCodes.RateLimited, "Too many requests.", retryable: true);
                    return;
                }
            }

            var isStream = path.EndsWith("/events", StringComparison.Ordinal);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            if (!isStream) timeout.CancelAfter(_options.RequestTimeout);
            ctx.Items[ApiContext.TimeoutKey] = timeout.Token;
            try
            {
                await next(ctx);
            }
            catch (BridgeException ex)
            {
                if (!ctx.Response.HasStarted) await ApiResults.Error(ctx, ex.HttpStatus, ex.Code, ex.Message, ex.Retryable, ex.Details);
            }
            catch (JsonException ex)
            {
                if (!ctx.Response.HasStarted) await ApiResults.Error(ctx, 400, ErrorCodes.MalformedJson, "Malformed JSON: " + ex.Message.Split('.')[0]);
            }
            catch (BadHttpRequestException ex)
            {
                if (!ctx.Response.HasStarted)
                    await ApiResults.Error(ctx, ex.StatusCode == 413 ? 413 : 400, ex.StatusCode == 413 ? ErrorCodes.PayloadTooLarge : ErrorCodes.InvalidRequest, ex.Message);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ctx.RequestAborted.IsCancellationRequested)
            {
                if (!ctx.Response.HasStarted) await ApiResults.Error(ctx, 504, ErrorCodes.Timeout, "Request timed out.", retryable: true);
            }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
            catch (Exception ex)
            {
                log.LogError(ex, "Unhandled API error on {Path}", path);
                if (!ctx.Response.HasStarted) await ApiResults.Error(ctx, 500, ErrorCodes.Internal, "Internal error.");
            }
        });

        ApiRoutes.Map(app, _services);
        app.MapFallback(ctx => ApiResults.Error(ctx, 404, ErrorCodes.NotFound, "No such endpoint."));
        app.Urls.Add($"http://127.0.0.1:{port}");
        return app;
    }

    private PartitionedRateLimiter<string> CreateLimiter() =>
        PartitionedRateLimiter.Create<string, string>(key => RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = _options.RequestsPerMinutePerAgent, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true,
        }));

    private PartitionedRateLimiter<string> CreatePublicLimiter() =>
        PartitionedRateLimiter.Create<string, string>(key => RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = _options.PublicRequestsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true,
        }));

    private void WriteDiscovery()
    {
        var path = _options.DiscoveryFilePath ?? BridgePaths.DiscoveryFile;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var info = new DiscoveryInfo(Port, Environment.ProcessId, typeof(BridgeApiHost).Assembly.GetName().Version?.ToString() ?? "1.0.0", _services.Clock.UtcNow, BaseUrl);
        File.WriteAllText(path, BridgeJson.Serialize(info, indented: true));
        UserOnlyAcl.ApplyToFile(path);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            try { await _app.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { /* shutting down */ }
            await _app.DisposeAsync().ConfigureAwait(false);
            _app = null;
        }
        var path = _options.DiscoveryFilePath ?? BridgePaths.DiscoveryFile;
        try
        {
            if (_options.WriteDiscoveryFile && File.Exists(path) && BridgeJson.Deserialize<DiscoveryInfo>(File.ReadAllText(path))?.ProcessId == Environment.ProcessId)
                File.Delete(path);
        }
        catch (IOException) { }
    }
}

public static class ApiContext
{
    public const string RequestIdKey = "aibb.requestId";
    public const string CorrelationKey = "aibb.correlation";
    public const string AgentKey = "aibb.agent";
    public const string TimeoutKey = "aibb.timeout";

    public static string RequestId(this HttpContext ctx) => (string)ctx.Items[RequestIdKey]!;
    public static string Correlation(this HttpContext ctx) => (string)ctx.Items[CorrelationKey]!;
    public static AgentIdentity Agent(this HttpContext ctx) => (AgentIdentity)ctx.Items[AgentKey]!;
    public static CancellationToken Timeout(this HttpContext ctx) => ctx.Items[TimeoutKey] is CancellationToken t ? t : ctx.RequestAborted;

    public static void RequireScope(this HttpContext ctx, string scope)
    {
        if (!ctx.Agent().Scopes.Contains(scope))
            throw new BridgeException(ErrorCodes.ScopeMissing, $"This agent was not granted the '{scope}' scope.", 403);
    }
}

public static class ApiResults
{
    public static Task Write(HttpContext ctx, int status, Envelope envelope)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        return ctx.Response.WriteAsync(JsonSerializer.Serialize(envelope, BridgeJson.Options));
    }

    public static Task Ok(HttpContext ctx, object? result, int status = 200, string statusText = EnvelopeStatus.Completed, string? actionId = null, string? state = null) =>
        Write(ctx, status, new Envelope { RequestId = RequestIdOrNew(ctx), Status = statusText, Result = result, ActionId = actionId, State = state });

    public static Task Error(HttpContext ctx, int status, string code, string message, bool retryable = false, object? details = null, string? statusText = null, string? actionId = null) =>
        Write(ctx, status, new Envelope
        {
            RequestId = RequestIdOrNew(ctx), ActionId = actionId,
            Status = statusText ?? (status == 403 ? EnvelopeStatus.Denied : EnvelopeStatus.Failed),
            Error = new ApiError { Code = code, Message = message, Retryable = retryable, CorrelationId = ctx.Items[ApiContext.CorrelationKey] as string, Details = details },
        });

    private static string RequestIdOrNew(HttpContext ctx) => ctx.Items[ApiContext.RequestIdKey] as string ?? Ids.New("req");
}
