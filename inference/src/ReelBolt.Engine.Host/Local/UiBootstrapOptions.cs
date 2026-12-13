using Microsoft.Extensions.Logging;
using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Local;

/// <summary>Overrides for the one-shot editor bootstrap: the clock, a shorter code lifetime (never longer than the default) and an extra log provider that sees every engine log entry.</summary>
public sealed record UiBootstrapOptions(IClock? Clock = null, TimeSpan? Ttl = null, ILoggerProvider? LogSink = null);
