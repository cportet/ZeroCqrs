using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ZeroCqrs;

/// <summary>
/// Registers the ZeroCqrs buses and scans assemblies for handlers.
/// </summary>
/// <remarks>
/// Buses and handlers are registered as scoped. Each message type must have exactly one handler,
/// including across several calls scanning different assemblies; a handler you registered yourself
/// before the call is kept. Scanning the same assembly again is safe.
/// Without marker type, the entry assembly of the application is scanned.
/// </remarks>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IZeroQueryBus"/> and every <see cref="IZeroQueryHandler{TQuery, TResponse}"/>
    /// found in the assemblies of <paramref name="handlerAssemblyMarkerTypes"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="handlerAssemblyMarkerTypes">Any type of each assembly to scan. Empty: the entry assembly.</param>
    /// <returns><paramref name="services"/>, for chaining.</returns>
    /// <exception cref="InvalidOperationException">Two handlers were found for the same query type.</exception>
    public static IServiceCollection AddZeroCqrsQueries(
        this IServiceCollection services,
        params Type[] handlerAssemblyMarkerTypes)
    {
        services.TryAddScoped<CqrsZeroQueryBus>();
        services.TryAddScoped<IZeroQueryBus>(sp => sp.GetRequiredService<CqrsZeroQueryBus>());

        RegisterHandlers(
            services,
            handlerAssemblyMarkerTypes,
            i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IZeroQueryHandler<,>));
        return services;
    }

    /// <summary>
    /// Registers <see cref="IZeroCommandBus"/> and every <see cref="IZeroCommandHandler{TCommand}"/> and
    /// <see cref="IZeroCommandHandler{TCommand, TResponse}"/> found in the assemblies of
    /// <paramref name="handlerAssemblyMarkerTypes"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="handlerAssemblyMarkerTypes">Any type of each assembly to scan. Empty: the entry assembly.</param>
    /// <returns><paramref name="services"/>, for chaining.</returns>
    /// <exception cref="InvalidOperationException">Two handlers were found for the same command type.</exception>
    public static IServiceCollection AddZeroCqrsCommands(
        this IServiceCollection services,
        params Type[] handlerAssemblyMarkerTypes)
    {
        services.TryAddScoped<CqrsZeroCommandBus>();
        services.TryAddScoped<IZeroCommandBus>(sp => sp.GetRequiredService<CqrsZeroCommandBus>());

        RegisterHandlers(
            services,
            handlerAssemblyMarkerTypes,
            i => i.IsGenericType && (
                i.GetGenericTypeDefinition() == typeof(IZeroCommandHandler<>) ||
                i.GetGenericTypeDefinition() == typeof(IZeroCommandHandler<,>)));
        return services;
    }

    /// <summary>
    /// Registers both buses and all query and command handlers: same as calling
    /// <see cref="AddZeroCqrsQueries"/> and <see cref="AddZeroCqrsCommands"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="handlerAssemblyMarkerTypes">Any type of each assembly to scan. Empty: the entry assembly.</param>
    /// <returns><paramref name="services"/>, for chaining.</returns>
    /// <exception cref="InvalidOperationException">Two handlers were found for the same message type.</exception>
    public static IServiceCollection AddZeroCqrs(
        this IServiceCollection services,
        params Type[] handlerAssemblyMarkerTypes)
        => services
            .AddZeroCqrsQueries(handlerAssemblyMarkerTypes)
            .AddZeroCqrsCommands(handlerAssemblyMarkerTypes);

    private static void RegisterHandlers(
        IServiceCollection services,
        Type[] markerTypes,
        Func<Type, bool> isHandlerInterfacePredicate)
    {
        var assemblies = markerTypes?.Length > 0
            ? markerTypes.Select(t => t.Assembly).Distinct()
            : [Assembly.GetEntryAssembly() ?? throw new InvalidOperationException(
                "No entry assembly to scan for handlers. " +
                "Pass a type of the assembly that contains them, e.g. AddZeroCqrs(typeof(Program)).")];

        RegisterHandlerTypes(services, assemblies.SelectMany(GetLoadableTypes), isHandlerInterfacePredicate);
    }

    // Handlers found by the scans of each service collection, across calls: lets a later scan
    // detect a conflicting handler without mistaking the user's own registrations for scanned ones.
    private static readonly ConditionalWeakTable<IServiceCollection, Dictionary<Type, Type>> ScannedHandlers = new();

    // Registers each closed handler interface found on the candidate types.
    // - open generic types are skipped (they cannot be registered as closed services);
    // - two scanned types handling the same message is an error, within one call or across calls
    //   (instead of "last one wins" or "first one wins");
    // - scanning the same handler again is a no-op;
    // - an interface the user registered before the scan is kept.
    internal static void RegisterHandlerTypes(
        IServiceCollection services,
        IEnumerable<Type> candidateTypes,
        Func<Type, bool> isHandlerInterfacePredicate)
    {
        var scanned = ScannedHandlers.GetValue(services, static _ => new Dictionary<Type, Type>());

        var registrations = candidateTypes
            .Where(t => t is { IsAbstract: false, IsInterface: false, IsGenericTypeDefinition: false })
            .SelectMany(t => t.GetInterfaces()
                .Where(isHandlerInterfacePredicate)
                .Select(i => (Service: i, Implementation: t)))
            .GroupBy(r => r.Service);

        foreach (var group in registrations)
        {
            var implementations = group.Select(r => r.Implementation).Distinct().ToList();
            if (scanned.TryGetValue(group.Key, out var previous) && !implementations.Contains(previous))
            {
                implementations.Insert(0, previous);
            }

            if (implementations.Count > 1)
            {
                throw new InvalidOperationException(
                    $"Several handlers found for '{group.Key}': " +
                    $"{string.Join(", ", implementations.Select(t => t.FullName))}. " +
                    "A message must have exactly one handler.");
            }

            scanned[group.Key] = implementations[0];
            services.TryAddScoped(group.Key, implementations[0]);
        }
    }

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            // Some types could not be loaded (missing optional dependency): keep the others.
            return ex.Types.Where(t => t is not null)!;
        }
    }
}
