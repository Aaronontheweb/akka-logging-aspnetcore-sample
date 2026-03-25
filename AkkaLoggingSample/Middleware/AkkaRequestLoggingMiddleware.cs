using System.Diagnostics;
using Akka.Event;
using AkkaLoggingSample.Services;

namespace AkkaLoggingSample.Middleware;

/// <summary>
/// ASP.NET Core middleware that creates a per-request <see cref="ILoggingAdapter"/>
/// enriched with HTTP trace data, then logs request start/completion.
///
/// Architecture:
///   1. Middleware obtains a base ILoggingAdapter from the AkkaLoggingService
///   2. Enriches it with request-scoped context via WithContext() --
///      these become structured properties on every log event
///   3. Stores the enriched adapter in HttpContext.Items so downstream
///      code (controllers, services) can retrieve it
///   4. All log calls go through Akka's EventStream (async, non-blocking)
///   5. The SerilogLogger actor picks them up and writes to Serilog sinks
/// </summary>
public sealed class AkkaRequestLoggingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly AkkaLoggingService _loggingService;

    /// <summary>
    /// Key used to store/retrieve the per-request ILoggingAdapter from HttpContext.Items.
    /// </summary>
    public const string LogAdapterKey = "AkkaLogAdapter";

    public AkkaRequestLoggingMiddleware(RequestDelegate next, AkkaLoggingService loggingService)
    {
        _next = next;
        _loggingService = loggingService;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // Create a base logger and enrich with HTTP request context.
        // Each WithContext() call returns a NEW adapter instance (immutable) --
        // the enrichment properties travel with the log event through the EventStream
        // and are picked up by SerilogLogger as structured context properties.
        var log = _loggingService.GetLogger("HttpRequest")
            .WithContext("TraceIdentifier", context.TraceIdentifier)
            .WithContext("RequestPath", context.Request.Path.Value ?? "/")
            .WithContext("HttpMethod", context.Request.Method)
            .WithContext("UserAgent", context.Request.Headers.UserAgent.ToString());

        // Make the enriched adapter available to controllers and services
        context.Items[LogAdapterKey] = log;

        var sw = Stopwatch.StartNew();

        log.Info("HTTP {HttpMethod} {RequestPath} started", context.Request.Method,
            context.Request.Path.Value ?? "/");

        try
        {
            await _next(context);
            sw.Stop();

            log.Info("HTTP {HttpMethod} {RequestPath} completed {StatusCode} in {ElapsedMs}ms",
                context.Request.Method,
                context.Request.Path.Value ?? "/",
                context.Response.StatusCode,
                sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();

            log.Error(ex, "HTTP {HttpMethod} {RequestPath} failed after {ElapsedMs}ms",
                context.Request.Method,
                context.Request.Path.Value ?? "/",
                sw.ElapsedMilliseconds);

            throw; // re-throw so ASP.NET Core exception handling kicks in
        }
    }
}

/// <summary>
/// Extension methods for retrieving the per-request ILoggingAdapter from HttpContext.
/// </summary>
public static class HttpContextLoggingExtensions
{
    /// <summary>
    /// Retrieves the per-request Akka ILoggingAdapter that was enriched by the middleware.
    /// Returns null if the middleware has not run (e.g., called outside the pipeline).
    /// </summary>
    public static ILoggingAdapter? GetAkkaLogger(this HttpContext context)
    {
        return context.Items.TryGetValue(AkkaRequestLoggingMiddleware.LogAdapterKey, out var adapter)
            ? adapter as ILoggingAdapter
            : null;
    }
}
