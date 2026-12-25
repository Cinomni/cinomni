using System.Collections.Concurrent;
using System.Reflection;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>Everything the application tried to do to the world outside, which here has to be nothing.</summary>
internal sealed class OutsideCalls
{
    private readonly ConcurrentQueue<string> _calls = new();

    public IReadOnlyList<string> All => [.. _calls];

    public void Add(string call) => _calls.Enqueue(call);
}

/// <summary>
/// An adapter that must not be used: every method call is written down and refused. Adopting a library may
/// not search, download, notify or fetch a subtitle, and a fake that quietly answered would hide it if it
/// did. Properties answer, because asking an adapter for its name is not using it.
/// </summary>
public class Refusing<T> : DispatchProxy
    where T : class
{
    private OutsideCalls? _calls;

    internal static T With(OutsideCalls calls)
    {
        var proxy = Create<T, Refusing<T>>();
        ((Refusing<T>)(object)proxy)._calls = calls;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is { IsSpecialName: true })
        {
            return targetMethod.ReturnType == typeof(bool)
                ? true
                : targetMethod.ReturnType == typeof(string) ? typeof(T).Name : null;
        }

        var call = $"{typeof(T).Name}.{targetMethod?.Name}";
        _calls!.Add(call);
        throw new InvalidOperationException($"{call} was called, and nothing here may call it.");
    }
}
