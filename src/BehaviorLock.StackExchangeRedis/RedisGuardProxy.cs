using System.Reflection;
using StackExchange.Redis;

namespace BehaviorLock;

/// <summary>
/// Stands in front of an object of StackExchange.Redis and checks each command before it is passed on.
/// The object is a multiplexer, a database, a batch, a transaction, a subscriber or a server.
/// <para>
/// The runtime writes the class that implements the interface, with every method of the version of the
/// client that the app uses. So no method can be forgotten here, also not one of a later version.
/// </para>
/// </summary>
// Not sealed: the class that the runtime writes derives from this one.
internal class RedisGuardProxy : DispatchProxy
{
    // An object behind one of these interfaces sends commands, so the guard stands in front of it too.
    private static readonly HashSet<string> Guarded =
        ["IRedis", "IRedisAsync", "IDatabase", "IDatabaseAsync", "IBatch", "ITransaction", "ITransactionAsync", "ISubscriber", "IServer"];

    private object _inner = null!;
    private IAccessGuard _guard = null!;
    private Func<string, string> _keyShape = null!;

    // The guarded multiplexer that this object came from, if any. It is what the property Multiplexer returns.
    private object? _multiplexer;
    private bool _isMultiplexer;

    public static IConnectionMultiplexer Multiplexer(IConnectionMultiplexer inner, IAccessGuard guard, Func<string, string> keyShape)
    {
        if (inner is RedisGuardProxy)
        {
            return inner;
        }

        var multiplexer = Create<IConnectionMultiplexer, RedisGuardProxy>();
        var proxy = (RedisGuardProxy)(object)multiplexer;
        proxy._inner = inner;
        proxy._guard = guard;
        proxy._keyShape = keyShape;
        proxy._isMultiplexer = true;
        return multiplexer;
    }

    public static IDatabase Database(IDatabase inner, IAccessGuard guard, Func<string, string> keyShape) =>
        inner is RedisGuardProxy ? inner : (IDatabase)InFrontOf(inner, typeof(IDatabase), guard, keyShape, multiplexer: null);

    private static RedisGuardProxy InFrontOf(object inner, Type type, IAccessGuard guard, Func<string, string> keyShape, object? multiplexer)
    {
        var proxy = (RedisGuardProxy)Create(type, typeof(RedisGuardProxy));
        proxy._inner = inner;
        proxy._guard = guard;
        proxy._keyShape = keyShape;
        proxy._multiplexer = multiplexer;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var method = targetMethod!;
        args ??= [];

        // The multiplexer sends no command of the app. Its databases, subscribers and servers do.
        if (!_isMultiplexer && _guard.IsActive && RedisCalls.AccessOf(method, args, _keyShape) is { } access)
        {
            // Throws when the access is blocked. Then the command is never passed on.
            _guard.Check(access);
        }

        // Without the flag, an exception of the client would arrive inside a TargetInvocationException.
        var result = method.Invoke(_inner, BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null);
        return result is null or RedisGuardProxy ? result : Guard(result, method.ReturnType);
    }

    private object Guard(object result, Type type)
    {
        if (type == typeof(IConnectionMultiplexer))
        {
            return _isMultiplexer ? this : _multiplexer ?? result;
        }

        var multiplexer = _isMultiplexer ? this : _multiplexer;

        if (IsGuarded(type))
        {
            return InFrontOf(result, type, _guard, _keyShape, multiplexer);
        }

        // GetServers returns a list of servers.
        if (type.IsArray && type.GetElementType() is { } itemType && IsGuarded(itemType))
        {
            var items = (Array)result;
            var guarded = Array.CreateInstance(itemType, items.Length);
            for (var i = 0; i < items.Length; i++)
            {
                guarded.SetValue(items.GetValue(i) is { } item ? InFrontOf(item, itemType, _guard, _keyShape, multiplexer) : null, i);
            }

            return guarded;
        }

        return result;
    }

    private static bool IsGuarded(Type type) =>
        type.IsInterface && type.Assembly == typeof(IDatabase).Assembly && Guarded.Contains(type.Name);
}
