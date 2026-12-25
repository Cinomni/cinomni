namespace Cinomni.Operations.Messaging;

/// <summary>
/// How a command is retried when it fails: how many times it may run, and the longest it waits between two
/// runs. The wait doubles from two seconds up to <paramref name="MaxBackoff"/>.
/// </summary>
public sealed record CommandRetryPolicy(int MaxAttempts, TimeSpan MaxBackoff)
{
    /// <summary>What a command gets unless it asks for more: a few quick tries, for work that either works or is wrong.</summary>
    public static readonly CommandRetryPolicy Default = new(5, TimeSpan.FromMinutes(5));

    /// <summary>
    /// For work that waits on something outside the process — an engine, a disk, a mount — and so is worth
    /// trying for hours, not seconds, before a person is asked to look.
    /// </summary>
    public static readonly CommandRetryPolicy Patient = new(12, TimeSpan.FromMinutes(30));

    /// <summary>The wait after the <paramref name="attempts"/>th run failed.</summary>
    public TimeSpan Backoff(int attempts) =>
        TimeSpan.FromSeconds(Math.Min(MaxBackoff.TotalSeconds, Math.Pow(2, Math.Clamp(attempts, 0, 30))));
}

/// <summary>A mapping between a stable message name and its CLR type, registered at startup.</summary>
/// <param name="Retry">How a command of this type is retried; null for an event and for the default.</param>
public sealed record MessageTypeRegistration(string Name, Type Type, CommandRetryPolicy? Retry = null);

/// <summary>
/// Resolves between the stable name persisted for a message (event or command) and its CLR
/// type. Using an explicit registered name — not the .NET type name — keeps messages
/// rename-safe: a persisted message whose discriminator were the class name, resolved by
/// reflection, would stop deserializing as soon as the type was renamed or moved.
/// </summary>
public interface IMessageTypeRegistry
{
    string GetName(Type type);

    Type Resolve(string name);

    /// <summary>How the command registered under <paramref name="name"/> is retried. An unknown name gets the default.</summary>
    CommandRetryPolicy RetryPolicyOf(string name);
}

public sealed class MessageTypeRegistry : IMessageTypeRegistry
{
    private readonly Dictionary<string, Type> _byName;
    private readonly Dictionary<Type, string> _byType;
    private readonly Dictionary<string, CommandRetryPolicy> _retry = new(StringComparer.Ordinal);

    public MessageTypeRegistry(IEnumerable<MessageTypeRegistration> registrations)
    {
        _byName = new Dictionary<string, Type>(StringComparer.Ordinal);
        _byType = new Dictionary<Type, string>();

        foreach (var (name, type, retry) in registrations)
        {
            if (retry is not null)
            {
                _retry[name] = retry;
            }

            if (!_byName.TryAdd(name, type))
            {
                throw new InvalidOperationException($"Duplicate message name '{name}'.");
            }

            _byType[type] = name;
        }
    }

    public string GetName(Type type) =>
        _byType.TryGetValue(type, out var name)
            ? name
            : throw new InvalidOperationException(
                $"Message type '{type.FullName}' is not registered. Register it at startup (AddIntegrationEvent/AddCommand).");

    public Type Resolve(string name) =>
        _byName.TryGetValue(name, out var type)
            ? type
            : throw new InvalidOperationException($"Unknown message name '{name}'.");

    public CommandRetryPolicy RetryPolicyOf(string name) =>
        _retry.TryGetValue(name, out var policy) ? policy : CommandRetryPolicy.Default;
}
