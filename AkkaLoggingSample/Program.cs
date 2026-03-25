using System.Diagnostics;
using Akka.Actor;
using Akka.Event;
using Akka.Hosting;
using Akka.Logger.Serilog;
using AkkaLoggingSample.Middleware;
using AkkaLoggingSample.Services;
using Serilog;
using LogLevel = Akka.Event.LogLevel;

// ---------------------------------------------------------------------------
// 1. Configure Serilog as the global logger
//    This is the SINK side -- Serilog owns the actual I/O to console/file/etc.
//    Akka's SerilogLogger actor will call into this when processing log events.
// ---------------------------------------------------------------------------
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(new ConfigurationBuilder()
        .AddJsonFile("appsettings.json")
        .Build())
    .CreateLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    // Replace the default ASP.NET Core logging with Serilog
    builder.Host.UseSerilog();

    // ---------------------------------------------------------------------------
    // 2. Register the AkkaLoggingService as a singleton
    //    This wraps ActorSystem.GetLogger() for DI consumption.
    // ---------------------------------------------------------------------------
    builder.Services.AddSingleton<AkkaLoggingService>(sp =>
    {
        var actorSystem = sp.GetRequiredService<ActorSystem>();
        return new AkkaLoggingService(actorSystem);
    });

    // ---------------------------------------------------------------------------
    // 3. Stand up an ActorSystem purely for async logging
    //    - ConfigureLoggers: tell Akka to use SerilogLogger actor + SerilogLogMessageFormatter
    //    - The SerilogLogger actor subscribes to the EventStream and writes to Serilog
    //    - No clustering, no remoting -- just the logging pipeline
    // ---------------------------------------------------------------------------
    builder.Services.AddAkka("LoggingSystem", (configBuilder, sp) =>
    {
        configBuilder.ConfigureLoggers(logConfig =>
        {
            logConfig.LogLevel = LogLevel.DebugLevel;

            // Remove the default logger and add SerilogLogger
            logConfig.ClearLoggers();
            logConfig.AddSerilogLogging();
        });
    });

    var app = builder.Build();

    // ---------------------------------------------------------------------------
    // 4. Register the request logging middleware
    //    This enriches each request with trace context and logs start/completion.
    // ---------------------------------------------------------------------------
    app.UseMiddleware<AkkaRequestLoggingMiddleware>();

    // ---------------------------------------------------------------------------
    // 5. Sample endpoints demonstrating Akka-based async logging
    // ---------------------------------------------------------------------------

    // Basic endpoint: logs through the Akka pipeline
    app.MapGet("/", (HttpContext ctx, AkkaLoggingService loggingService) =>
    {
        // Option A: get the pre-enriched logger from middleware (has trace context)
        var log = ctx.GetAkkaLogger();
        log?.Info("Root endpoint hit -- this log went through Akka's EventStream asynchronously");

        return Results.Ok(new
        {
            message = "Akka.NET Async Logging Sample",
            traceId = ctx.TraceIdentifier,
            explanation = "Check your console -- log messages flow through Akka's EventStream to the SerilogLogger actor"
        });
    });

    // Endpoint that demonstrates structured logging with additional context
    app.MapGet("/orders/{orderId:int}", (int orderId, HttpContext ctx) =>
    {
        // Get the middleware-enriched logger, then add more context
        var log = ctx.GetAkkaLogger()?
            .WithContext("OrderId", orderId)
            .WithContext("CustomerId", "CUST-12345");

        log?.Info("Processing order {OrderId} for customer {CustomerId}", orderId, "CUST-12345");
        log?.Info("Order validation complete for {OrderId}", orderId);
        log?.Info("Order {OrderId} dispatched to fulfillment", orderId);

        return Results.Ok(new { orderId, status = "processed" });
    });

    // Endpoint that demonstrates warning and error logging
    app.MapGet("/demo/log-levels", (HttpContext ctx) =>
    {
        var log = ctx.GetAkkaLogger();

        log?.Debug("This is a DEBUG message -- high volume, low cost via EventStream");
        log?.Info("This is an INFO message -- normal operational logging");
        log?.Warning("This is a WARNING -- something unusual but not broken");

        try
        {
            throw new InvalidOperationException("Simulated failure for demo purposes");
        }
        catch (Exception ex)
        {
            log?.Error(ex, "This is an ERROR with an exception attached");
        }

        return Results.Ok(new
        {
            message = "Logged at all four levels: Debug, Info, Warning, Error",
            note = "All calls returned instantly to this thread -- actual sink writes happen on the SerilogLogger actor's thread"
        });
    });

    // ---------------------------------------------------------------------------
    // 6. Benchmark endpoint: compare sync Serilog vs async Akka logging
    //    Measures wall-clock time the CALLING THREAD spends on log calls.
    //
    //    Key insight: ILoggingAdapter.Info() publishes a message to the EventStream
    //    and returns immediately. The SerilogLogger actor processes the queue on its
    //    own dispatcher thread. Serilog's Log.Information() does the full sink write
    //    synchronously on the calling thread.
    // ---------------------------------------------------------------------------
    app.MapGet("/benchmark", (HttpContext ctx, AkkaLoggingService loggingService) =>
    {
        const int messageCount = 10_000;
        var log = loggingService.GetLogger("Benchmark");

        // Warm up both paths
        Log.Information("Serilog warmup");
        log.Info("Akka warmup");

        // --- Synchronous Serilog (direct) ---
        var swSync = Stopwatch.StartNew();
        for (var i = 0; i < messageCount; i++)
        {
            Log.Information("Sync Serilog message {Index} with TraceId {TraceId}", i, ctx.TraceIdentifier);
        }
        swSync.Stop();

        // --- Async Akka ILoggingAdapter ---
        var swAsync = Stopwatch.StartNew();
        for (var i = 0; i < messageCount; i++)
        {
            log.Info("Async Akka message {Index} with TraceId {TraceId}", i, ctx.TraceIdentifier);
        }
        swAsync.Stop();

        var speedup = swSync.ElapsedMilliseconds > 0
            ? (double)swSync.ElapsedMilliseconds / Math.Max(swAsync.ElapsedMilliseconds, 1)
            : 0;

        return Results.Ok(new
        {
            messageCount,
            syncSerilogMs = swSync.ElapsedMilliseconds,
            asyncAkkaMs = swAsync.ElapsedMilliseconds,
            callingThreadSpeedup = $"{speedup:F1}x",
            explanation = new
            {
                sync = "Serilog.Log.Information() formats the message and writes to all sinks on the calling thread",
                async_ = "ILoggingAdapter.Info() publishes a lightweight event to the EventStream and returns immediately",
                tradeoff = "Akka logging frees the calling thread but adds latency before the log actually hits the sink"
            }
        });
    });

    // Endpoint that demonstrates DI-injected logging in a "service" class pattern
    app.MapGet("/demo/service-logging", (HttpContext ctx, AkkaLoggingService loggingService) =>
    {
        // Simulate a service that gets its own logger via DI
        var log = loggingService.GetLogger<Program>()
            .WithContext("Operation", "ServiceDemo")
            .WithContext("TraceIdentifier", ctx.TraceIdentifier);

        log.Info("Service layer processing started");
        log.Info("Calling downstream dependency");
        log.Info("Service layer processing completed");

        return Results.Ok(new
        {
            message = "Service-layer logging demo -- logger obtained via AkkaLoggingService DI",
            note = "The logger source context is 'Program' (the type parameter)"
        });
    });

    Log.Information("Starting AkkaLoggingSample -- all logging flows through Akka's EventStream");
    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly");
}
finally
{
    await Log.CloseAndFlushAsync();
}
