using System.Reflection;

namespace Jellyfin.Plugin.HomeScreenSections.Tests;

/// <summary>
/// A stand-in for a Jellyfin interface that refuses every call the test didn't set up, so a query the code wasn't
/// expected to make fails the test instead of answering with nothing.
/// </summary>
public class Fake<T> : DispatchProxy
    where T : class
{
    private readonly Dictionary<string, Func<MethodInfo, object?[], object?>> _calls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Delegate?> _events = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>The interface itself, to hand to the code under test.</summary>
    public T Proxy => (T)(object)this;

    public static Fake<T> Create() => (Fake<T>)(object)Create<T, Fake<T>>();

    /// <summary>Answers a method (every overload of it) or a property, "get_Name".</summary>
    public Fake<T> On(string method, Func<object?[], object?> answer) => On(method, (_, args) => answer(args));

    /// <summary>As above, with the method called, for generic ones.</summary>
    public Fake<T> On(string method, Func<MethodInfo, object?[], object?> answer)
    {
        if (!typeof(T).GetInterfaces().Append(typeof(T)).SelectMany(i => i.GetMethods()).Any(m => m.Name == method))
        {
            throw new ArgumentException($"{typeof(T).Name} has no {method}", nameof(method));
        }

        _calls[method] = answer;
        return this;
    }

    /// <summary>Raises an event to whoever is subscribed.</summary>
    public void Raise(string name, object? sender, object args)
    {
        Delegate? handlers;
        lock (_gate)
        {
            handlers = _events.GetValueOrDefault(name);
        }

        handlers?.DynamicInvoke(sender, args);
    }

    /// <summary>How many handlers an event has.</summary>
    public int Subscribers(string name)
    {
        lock (_gate)
        {
            return _events.GetValueOrDefault(name)?.GetInvocationList().Length ?? 0;
        }
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        string name = targetMethod!.Name;
        if (name.StartsWith("add_", StringComparison.Ordinal) || name.StartsWith("remove_", StringComparison.Ordinal))
        {
            string key = name[(name.IndexOf('_', StringComparison.Ordinal) + 1)..];
            lock (_gate)
            {
                Delegate? current = _events.GetValueOrDefault(key);
                _events[key] = name[0] == 'a' ? Delegate.Combine(current, (Delegate)args![0]!) : Delegate.Remove(current, (Delegate)args![0]!);
            }

            return null;
        }

        return _calls.TryGetValue(name, out Func<MethodInfo, object?[], object?>? answer)
            ? answer(targetMethod, args ?? [])
            : throw new InvalidOperationException($"unexpected call: {typeof(T).Name}.{name}");
    }
}
