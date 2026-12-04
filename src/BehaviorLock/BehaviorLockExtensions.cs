using System.Data.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace BehaviorLock;

/// <summary>
/// Adds the guard to the services, the request pipeline, a <c>DbContext</c>, an ADO.NET connection and
/// single endpoints.
/// </summary>
public static class BehaviorLockExtensions
{
    /// <summary>
    /// Registers the guard and binds its options to a configuration section, for example
    /// <c>builder.Configuration.GetSection("BehaviorLock")</c>. Outbound calls of every <c>HttpClient</c>
    /// are covered; see <see cref="BehaviorLockOptions.CheckAllHttpClients"/>.
    /// <para>
    /// The guard follows a change of <see cref="BehaviorLockOptions.Mode"/> and of
    /// <see cref="BehaviorLockOptions.EnforceLimits"/> in this configuration while the app runs.
    /// Every other option is read once, when the app starts.
    /// </para>
    /// </summary>
    /// <param name="services">The services of the app.</param>
    /// <param name="configuration">The section with the options.</param>
    /// <param name="configure">Changes the options after they were read from the configuration.</param>
    public static IServiceCollection AddBehaviorLock(
        this IServiceCollection services, IConfiguration configuration, Action<BehaviorLockOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        // This also tells the options when the configuration has changed.
        services.Configure<BehaviorLockOptions>(configuration);
        return services.AddBehaviorLock(configure);
    }

    /// <summary>
    /// Registers the guard. Outbound calls of every <c>HttpClient</c> are covered; see
    /// <see cref="BehaviorLockOptions.CheckAllHttpClients"/>.
    /// <para>
    /// The options that this overload sets are fixed while the app runs. Use the overload with a
    /// configuration to change the mode or <see cref="BehaviorLockOptions.EnforceLimits"/> of a running app.
    /// </para>
    /// </summary>
    public static IServiceCollection AddBehaviorLock(
        this IServiceCollection services, Action<BehaviorLockOptions>? configure = null)
    {
        var options = services.AddOptions<BehaviorLockOptions>();
        if (configure is not null)
        {
            options.Configure(configure);
        }

        // A wrong limit of the pending file stops the start of the app, and not the first request.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<BehaviorLockOptions>, BehaviorLockOptionsValidator>());
        options.ValidateOnStart();

        services.TryAddSingleton(provider =>
        {
            var start = provider.GetRequiredService<IOptions<BehaviorLockOptions>>().Value;
            return new LiveSettings(start.Mode, start.EnforceLimits);
        });
        services.TryAddSingleton<IGuardContextAccessor, GuardContextAccessor>();
        services.TryAddSingleton<IProfileStore, JsonFileProfileStore>();
        services.TryAddSingleton<ApprovedAccesses>();
        services.TryAddSingleton(provider =>
        {
            var profile = provider.GetRequiredService<IProfileStore>().Load();
            provider.GetRequiredService<ApprovedAccesses>().AddTo(profile);
            return profile;
        });
        services.TryAddSingleton<ISqlNormalizer, SqlNormalizer>();
        services.TryAddSingleton<IAccessGuard, AccessGuard>();
        services.TryAddSingleton(provider => new GuardScopes(
            provider.GetRequiredService<IGuardContextAccessor>(),
            provider.GetRequiredService<EndpointProfile>(),
            provider.GetRequiredService<LiveSettings>()));
        services.TryAddSingleton<DatabaseCheck>();
        services.TryAddSingleton<SqlCommandGuard>();
        services.TryAddSingleton<GuardDbCommandInterceptor>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IViolationSink, LoggingViolationSink>());

        // The counter needs the meter factory. A web app has it already, and a second call changes nothing.
        services.AddMetrics();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IViolationSink, ViolationMetrics>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter, GuardHttpHandlerFilter>());
        services.AddHostedService<ProfileLifecycle>();
        services.AddHostedService<GuardHttpDiagnostics>();

        // One instance collects the pending accesses as a sink and writes them as a hosted service.
        // The store can be one that all instances of the app share.
        services.TryAddSingleton<IPendingStore, JsonFilePendingStore>();
        services.TryAddSingleton<PendingAccesses>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IViolationSink, PendingAccesses>(
            provider => provider.GetRequiredService<PendingAccesses>()));
        services.AddHostedService(provider => provider.GetRequiredService<PendingAccesses>());

        return services;
    }

    /// <summary>Adds the guard middleware. Call it after <c>UseRouting</c> and before the endpoints run.</summary>
    public static IApplicationBuilder UseBehaviorLock(this IApplicationBuilder app) =>
        app.UseMiddleware<GuardMiddleware>();

    /// <summary>Makes the guard check every command of this <c>DbContext</c>.</summary>
    public static DbContextOptionsBuilder UseBehaviorLock(
        this DbContextOptionsBuilder builder, IServiceProvider services) =>
        builder.AddInterceptors(services.GetRequiredService<GuardDbCommandInterceptor>());

    /// <summary>
    /// Returns a connection that gives every command to the guard before the command runs. Use it for
    /// Dapper and for plain ADO.NET, in the place of the connection of the driver:
    /// <code>
    /// builder.Services.AddScoped&lt;DbConnection&gt;(services =&gt;
    ///     new NpgsqlConnection(connectionString).WithBehaviorLock(services));
    /// </code>
    /// A command gives the same entries in the profile as a command of EF Core: one <c>sql:</c> entry, or one
    /// <c>sql-batch:</c> entry per statement when the command has several statements, and one <c>rows:</c>
    /// entry. A stored procedure gives <c>sql: procedure name</c>.
    /// <para>
    /// The result owns the connection: dispose the result, and not the connection that you gave.
    /// Code that needs the connection type of the driver itself, for example a bulk copy, cannot use the
    /// result. What such code does on the connection of the driver is not checked.
    /// </para>
    /// </summary>
    /// <param name="connection">The connection of the driver, open or closed.</param>
    /// <param name="services">The services of the app, with the guard of <c>AddBehaviorLock</c>.</param>
    /// <param name="dialect">
    /// How the database reads strings and comments. Null means that the name of the driver says it. Give it
    /// for a driver that the guard does not know: without it, the SQL normalizer keeps every command whose
    /// text databases read in different ways as it is.
    /// </param>
    public static DbConnection WithBehaviorLock(
        this DbConnection connection, IServiceProvider services, SqlDialect? dialect = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(services);

        return GuardedDbConnection.Wrap(
            connection,
            services.GetRequiredService<SqlCommandGuard>(),
            services.GetRequiredService<DatabaseCheck>(),
            dialect);
    }

    /// <summary>
    /// Returns a data source whose connections give every command to the guard; see
    /// <see cref="WithBehaviorLock(DbConnection, IServiceProvider, SqlDialect?)"/>.
    /// <code>
    /// builder.Services.AddSingleton&lt;DbDataSource&gt;(services =&gt;
    ///     NpgsqlDataSource.Create(connectionString).WithBehaviorLock(services));
    /// </code>
    /// The result owns the data source: dispose the result, and not the data source that you gave.
    /// </summary>
    /// <param name="dataSource">The data source of the driver.</param>
    /// <param name="services">The services of the app, with the guard of <c>AddBehaviorLock</c>.</param>
    /// <param name="dialect">How the database reads strings and comments. Null means that the name of the driver says it.</param>
    public static DbDataSource WithBehaviorLock(
        this DbDataSource dataSource, IServiceProvider services, SqlDialect? dialect = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(services);

        return dataSource is GuardedDbDataSource
            ? dataSource
            : new GuardedDbDataSource(
                dataSource,
                services.GetRequiredService<SqlCommandGuard>(),
                services.GetRequiredService<DatabaseCheck>(),
                dialect);
    }

    /// <summary>
    /// Sets the guard mode of this endpoint, or of every endpoint in this route group.
    /// Only Off, Audit and Enforce are legal. The global mode Off or Learn still applies to every endpoint.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The mode is Learn.</exception>
    public static TBuilder WithBehaviorLock<TBuilder>(this TBuilder builder, GuardMode mode)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new BehaviorLockAttribute(mode));
}
