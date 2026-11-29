using System.Reflection;
using StackExchange.Redis;

namespace BehaviorLock.StackExchangeRedis.Tests;

/// <summary>
/// Stands for an object of StackExchange.Redis without a server. It notes the name of each method that was
/// called and returns an empty value. An object that it returns, for example a database, is a fake too
/// and writes to the same list.
/// </summary>
public class FakeRedis : DispatchProxy
{
    /// <summary>The names of the methods that reached the client, without properties and events.</summary>
    public List<string> Calls { get; private set; } = [];

    /// <summary>When set, every method throws this.</summary>
    public Exception? Failure { get; set; }

    public static T Create<T>(List<string>? calls = null)
        where T : class
    {
        var fake = Create(typeof(T), typeof(FakeRedis));
        ((FakeRedis)fake).Calls = calls ?? [];
        return (T)fake;
    }

    public static FakeRedis Of(object fake) => (FakeRedis)fake;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var method = targetMethod!;
        if (!method.IsSpecialName)
        {
            Calls.Add(method.Name);
        }

        if (Failure is not null)
        {
            throw Failure;
        }

        return ValueOf(method.ReturnType);
    }

    /// <summary>An empty value of this type, as an argument or a result.</summary>
    public object? ValueOf(Type type)
    {
        if (type == typeof(void))
        {
            return null;
        }

        if (type == typeof(Task))
        {
            return Task.CompletedTask;
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var result = type.GetGenericArguments()[0];
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(result).Invoke(null, [ValueOf(result)]);
        }

        if (type.IsInterface && type.Assembly == typeof(IDatabase).Assembly)
        {
            var fake = Create(type, typeof(FakeRedis));
            ((FakeRedis)fake).Calls = Calls;
            return fake;
        }

        if (type.IsArray)
        {
            // One item, so that a list of servers has a server.
            var items = Array.CreateInstance(type.GetElementType()!, 1);
            items.SetValue(ValueOf(type.GetElementType()!), 0);
            return items;
        }

        if (type == typeof(string))
        {
            return "x";
        }

        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}

/// <summary>A guard that notes each access. It blocks the accesses that <see cref="Block"/> selects.</summary>
public sealed class RecordingGuard : IAccessGuard
{
    public List<string> Accesses { get; } = [];

    public Func<ResourceAccess, bool> Block { get; set; } = _ => false;

    public bool IsActive { get; set; } = true;

    public void Check(ResourceAccess access)
    {
        Accesses.Add(access.ToString());

        if (Block(access))
        {
            throw new GuardViolationException(new GuardViolation("test", access, Blocked: true));
        }
    }
}
