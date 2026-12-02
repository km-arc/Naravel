using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Naravel.Routing;

/// <summary>
/// One concrete step of a route's middleware pipeline, produced by <see cref="MiddlewarePipelineFactory"/> after aliases, groups,
/// exclusions, de-duplication and priority were applied.
/// </summary>
public sealed class ResolvedMiddleware
{
    private readonly RouteMiddlewareDelegate? _delegate;
    private readonly Lazy<ObjectFactory>? _factory;

    private ResolvedMiddleware(object identity, string displayName, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type? middlewareType, RouteMiddlewareDelegate? inline, MiddlewareArguments arguments)
    {
        Identity = identity;
        DisplayName = displayName;
        Type = middlewareType;
        _delegate = inline;
        Arguments = arguments;
        if (middlewareType is not null)
        {
            _factory = new Lazy<ObjectFactory>(() => ActivatorUtilities.CreateFactory(middlewareType, global::System.Type.EmptyTypes));
        }
    }

    internal object Identity { get; }

    /// <summary>Readable name for diagnostics (alias or type name).</summary>
    public string DisplayName { get; }

    /// <summary>The middleware type, or <c>null</c> for delegate-based middleware.</summary>
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] public Type? Type { get; }

    /// <summary>The arguments the middleware receives.</summary>
    public MiddlewareArguments Arguments { get; }

    internal static ResolvedMiddleware ForType([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type type, IEnumerable<string> arguments, string displayName) =>
        new(type, displayName, type, null, new MiddlewareArguments(arguments));

    internal static ResolvedMiddleware ForDelegate(RouteMiddlewareDelegate inline, IEnumerable<string> arguments, object identity, string displayName) =>
        new(identity, displayName, null, inline, new MiddlewareArguments(arguments));

    internal RequestDelegate Bind(RequestDelegate next)
    {
        if (_delegate is not null)
        {
            var inline = _delegate;
            var inlineArguments = Arguments;
            return context => inline(context, next, inlineArguments);
        }

        var middlewareType = Type!;
        var factory = _factory!;
        var arguments = Arguments;
        return context =>
        {
            var services = context.RequestServices;
            var instance = services.GetService(middlewareType);
            var ownsInstance = false;
            if (instance is null)
            {
                instance = factory.Value(services, null);
                ownsInstance = instance is IDisposable or IAsyncDisposable;
            }

            if (instance is ITerminableMiddleware terminable)
            {
                context.Response.OnCompleted(
                    static state =>
                    {
                        var (t, c, a, dispose) = ((ITerminableMiddleware, HttpContext, MiddlewareArguments, bool))state;
                        return TerminateAndDisposeAsync(t, c, a, dispose);
                    },
                    (terminable, context, arguments, ownsInstance));
            }
            else if (ownsInstance)
            {
                return InvokeAndDisposeAsync(instance, context, next, arguments, middlewareType);
            }

            return InvokeInstance(instance, context, next, arguments, middlewareType);
        };
    }

    private static Task InvokeInstance(
        object instance,
        HttpContext context,
        RequestDelegate next,
        MiddlewareArguments arguments,
        Type middlewareType) =>
        instance switch
        {
            IRouteMiddleware routeMiddleware => routeMiddleware.InvokeAsync(context, next, arguments),
            Microsoft.AspNetCore.Http.IMiddleware middleware => middleware.InvokeAsync(context, next),
            _ => throw new InvalidOperationException(
                $"'{middlewareType.FullName}' does not implement IRouteMiddleware or Microsoft.AspNetCore.Http.IMiddleware."),
        };

    private static async Task InvokeAndDisposeAsync(
        object instance,
        HttpContext context,
        RequestDelegate next,
        MiddlewareArguments arguments,
        Type middlewareType)
    {
        try
        {
            await InvokeInstance(instance, context, next, arguments, middlewareType).ConfigureAwait(false);
        }
        finally
        {
            await DisposeInstanceAsync(instance).ConfigureAwait(false);
        }
    }

    private static Task TerminateAndDisposeAsync(
        ITerminableMiddleware terminable,
        HttpContext context,
        MiddlewareArguments arguments,
        bool dispose)
    {
        if (!dispose)
        {
            return terminable.TerminateAsync(context, arguments);
        }

        return TerminateThenDisposeAsync(terminable, context, arguments);
    }

    private static async Task TerminateThenDisposeAsync(
        ITerminableMiddleware terminable,
        HttpContext context,
        MiddlewareArguments arguments)
    {
        try
        {
            await terminable.TerminateAsync(context, arguments).ConfigureAwait(false);
        }
        finally
        {
            await DisposeInstanceAsync(terminable).ConfigureAwait(false);
        }
    }

    private static ValueTask DisposeInstanceAsync(object instance) => instance switch
    {
        IAsyncDisposable asyncDisposable => asyncDisposable.DisposeAsync(),
        IDisposable disposable => DisposeSynchronously(disposable),
        _ => ValueTask.CompletedTask,
    };

    private static ValueTask DisposeSynchronously(IDisposable disposable)
    {
        disposable.Dispose();
        return ValueTask.CompletedTask;
    }
}
