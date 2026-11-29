using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace BehaviorLock;

/// <summary>Adds the guard to the objects of StackExchange.Redis.</summary>
public static class BehaviorLockRedisExtensions
{
    /// <summary>
    /// Returns a multiplexer that checks each Redis command before it is sent. Register the result in place
    /// of the multiplexer, so that every user of it is checked:
    /// <code>
    /// builder.Services.AddSingleton&lt;IConnectionMultiplexer&gt;(services =>
    ///     ConnectionMultiplexer.Connect("localhost").WithBehaviorLock(services));
    /// </code>
    /// <para>
    /// The check covers the databases, batches, transactions, subscribers and servers that come from the
    /// result. An entry of the profile has the name of the method and the shape of each key, for example
    /// <c>redis: StringGet user:?</c>.
    /// </para>
    /// <para>
    /// A blocked command throws <see cref="GuardViolationException"/> at the call, also for a method that
    /// returns a task. A command outside a request and outside a guard scope is not checked.
    /// </para>
    /// </summary>
    /// <param name="multiplexer">The multiplexer of StackExchange.Redis.</param>
    /// <param name="services">The services of the app, with the guard of <c>AddBehaviorLock</c>.</param>
    /// <param name="configure">Changes the options, for example the shape of a key.</param>
    public static IConnectionMultiplexer WithBehaviorLock(
        this IConnectionMultiplexer multiplexer, IServiceProvider services, Action<RedisGuardOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new RedisGuardOptions();
        configure?.Invoke(options);
        return multiplexer.WithBehaviorLock(services.GetRequiredService<IAccessGuard>(), options);
    }

    /// <summary>Returns a multiplexer that checks each Redis command with this guard before it is sent.</summary>
    /// <param name="multiplexer">The multiplexer of StackExchange.Redis.</param>
    /// <param name="guard">The guard of the app.</param>
    /// <param name="options">The options. Null means the defaults.</param>
    public static IConnectionMultiplexer WithBehaviorLock(
        this IConnectionMultiplexer multiplexer, IAccessGuard guard, RedisGuardOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(multiplexer);
        ArgumentNullException.ThrowIfNull(guard);

        return RedisGuardProxy.Multiplexer(multiplexer, guard, KeyShapeOf(options));
    }

    /// <summary>
    /// Returns a database that checks each Redis command with this guard before it is sent. Use it when the
    /// app cannot replace the multiplexer. The property <c>Multiplexer</c> of the result is not guarded.
    /// </summary>
    /// <param name="database">A database of StackExchange.Redis.</param>
    /// <param name="guard">The guard of the app.</param>
    /// <param name="options">The options. Null means the defaults.</param>
    public static IDatabase WithBehaviorLock(this IDatabase database, IAccessGuard guard, RedisGuardOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(guard);

        return RedisGuardProxy.Database(database, guard, KeyShapeOf(options));
    }

    private static Func<string, string> KeyShapeOf(RedisGuardOptions? options) =>
        options?.KeyShape ?? RedisKeyShape.Default;
}
