using Akka.Actor;
using Akka.Event;

namespace AkkaLoggingSample.Services;

/// <summary>
/// Injectable service that provides <see cref="ILoggingAdapter"/> instances
/// backed by the Akka.NET ActorSystem's EventStream.
///
/// When you call log.Info() / log.Warning() / log.Error(), the message is
/// published to the EventStream (non-blocking fire-and-forget). The
/// SerilogLogger actor subscribes to those events and writes them to Serilog
/// sinks on its own thread -- the calling thread never blocks on I/O.
/// </summary>
public sealed class AkkaLoggingService
{
    private readonly ActorSystem _actorSystem;

    public AkkaLoggingService(ActorSystem actorSystem)
    {
        _actorSystem = actorSystem;
    }

    /// <summary>
    /// Get a logging adapter for the given source type.
    /// The returned <see cref="ILoggingAdapter"/> publishes to the EventStream asynchronously.
    /// </summary>
    public ILoggingAdapter GetLogger<T>()
    {
        return Logging.GetLogger(_actorSystem, typeof(T).FullName ?? typeof(T).Name);
    }

    /// <summary>
    /// Get a logging adapter for the given source name.
    /// </summary>
    public ILoggingAdapter GetLogger(string sourceName)
    {
        return Logging.GetLogger(_actorSystem, sourceName);
    }

    /// <summary>
    /// Get a logging adapter for the given source type instance.
    /// </summary>
    public ILoggingAdapter GetLogger(Type sourceType)
    {
        return Logging.GetLogger(_actorSystem, sourceType.FullName ?? sourceType.Name);
    }
}
