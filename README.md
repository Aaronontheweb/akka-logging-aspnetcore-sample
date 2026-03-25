# Akka.NET Async Logging for ASP.NET Core

A proof of concept showing how to replace synchronous Serilog logging with Akka.NET's async EventStream-based logging in an ASP.NET Core application.

## The Problem

Serilog's default sinks write synchronously on the calling thread. In high-throughput applications, this means your request-handling threads block on log I/O (console writes, file writes, network writes to log aggregators). Under load, this creates:

- Multi-second pauses in application processing
- Thread pool starvation as threads pile up waiting on log sinks
- Gaps in your log output (ironically, the logging system causes the very symptoms you'd use logs to diagnose)

## The Solution

Akka.NET's `ILoggingAdapter` publishes log events to an in-memory `EventStream` and returns immediately. A dedicated `SerilogLogger` actor subscribes to those events and writes them to your Serilog sinks on its own thread. Your application threads never block on log I/O.

```
Application Thread                    SerilogLogger Actor
       |                                      |
  log.Info("...")                              |
       |----> EventStream.Publish() --------->|
       |      (returns immediately)            |---> Serilog.Log.Information(...)
       |                                       |---> Console/File/Network I/O
  (continues working)                          |
```

## Benchmark Results

The `/benchmark` endpoint fires 10,000 structured log messages through both paths and measures calling-thread time:

| Method | 10,000 Messages | Calling Thread Time |
|--------|----------------|-------------------|
| Sync Serilog (`Log.Information()`) | Blocks on each write | ~250-530ms |
| Async Akka (`ILoggingAdapter.Info()`) | Fire-and-forget to EventStream | ~1-13ms |

That's **20-375x faster on the calling thread**. Your request-handling code gets its thread back almost instantly instead of waiting for console/file/network I/O.

The tradeoff: log messages hit the sink with slightly more latency since they queue through the EventStream first. For most applications this is the right tradeoff -- you'd rather have fast request processing with slightly delayed log output than slow requests with immediate logs.

## Architecture

This sample uses three key packages:

- **Akka.Hosting** - Wires the ActorSystem into ASP.NET Core's DI container
- **Akka.Logger.Serilog** - Bridges Akka's logging to Serilog sinks (you keep your existing Serilog configuration)
- **Serilog.AspNetCore** - Serilog integration with ASP.NET Core

No actors are used for business logic. The only actor is the built-in `SerilogLogger` that Akka creates automatically. This is a minimal footprint way to get Akka.NET into production and prove its value.

### Key Files

| File | Purpose |
|------|---------|
| `Program.cs` | Wires up Serilog, Akka.NET ActorSystem with `SerilogLogger`, middleware, and sample endpoints |
| `Middleware/AkkaRequestLoggingMiddleware.cs` | Creates per-request `ILoggingAdapter` enriched with HTTP trace data (TraceIdentifier, path, method, user agent) |
| `Services/AkkaLoggingService.cs` | Injectable singleton that wraps `ActorSystem.GetLogger()` for DI |
| `appsettings.json` | Serilog sink configuration (console with structured output template) |

### Per-Request Enrichment

The middleware creates a request-scoped `ILoggingAdapter` enriched with HTTP context using `WithContext()`:

```csharp
var log = _loggingService.GetLogger("HttpRequest")
    .WithContext("TraceIdentifier", context.TraceIdentifier)
    .WithContext("RequestPath", context.Request.Path.Value ?? "/")
    .WithContext("HttpMethod", context.Request.Method)
    .WithContext("UserAgent", context.Request.Headers.UserAgent.ToString());
```

Each `WithContext()` call returns a new immutable adapter. The enrichment properties travel with the log event through the EventStream and appear as structured properties in the Serilog output.

Downstream code retrieves the enriched logger from `HttpContext`:

```csharp
var log = ctx.GetAkkaLogger();
log?.Info("Processing order {OrderId}", orderId);
```

## Running the Sample

```bash
cd AkkaLoggingSample
dotnet run
```

Then hit the endpoints:

```bash
# Basic async logging
curl http://localhost:5044/

# Structured logging with order context
curl http://localhost:5044/orders/42

# All log levels
curl http://localhost:5044/demo/log-levels

# DI-injected service logging
curl http://localhost:5044/demo/service-logging

# Benchmark: sync vs async (10,000 messages)
curl http://localhost:5044/benchmark
```

## Migrating an Existing Serilog Application

1. Add the NuGet packages: `Akka`, `Akka.Hosting`, `Akka.Logger.Serilog`
2. Keep your existing `appsettings.json` Serilog configuration -- the sinks stay the same
3. Configure the ActorSystem with `AddSerilogLogging()` (see `Program.cs`)
4. Replace `Log.Information(...)` calls with `ILoggingAdapter.Info(...)` calls
5. Use the middleware pattern for per-request enrichment, or get loggers via `AkkaLoggingService`

Your Serilog sinks, enrichers, and output templates all continue to work. The only change is that log events are now published asynchronously through Akka's EventStream instead of written synchronously on the calling thread.

## Requirements

- .NET 10 SDK
- No external dependencies beyond NuGet packages

## License

MIT
