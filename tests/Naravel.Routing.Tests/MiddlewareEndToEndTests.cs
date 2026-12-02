using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Naravel.Routing.Tests;

public class MiddlewareEndToEndTests
{
    private static string Handler(Recorder log)
    {
        log.Add("h");
        return "ok";
    }

    [Fact]
    public async Task Group_and_route_middleware_run_in_order_with_arguments()
    {
        await using var app = await TestApp.StartAsync(r =>
            r.Middleware("a:x", "b").Group(g => g.Get("/m", (Recorder log) => Handler(log)).Middleware("c")));

        (await app.GetStringAsync("/m")).Should().Be("ok");

        app.Log.Events.Should().Equal(">A:x", ">B", ">C", "h", "<C", "<B", "<A:x");
    }

    [Fact]
    public async Task Configured_middleware_groups_expand()
    {
        await using var app = await TestApp.StartAsync(
            r => r.Get("/m", (Recorder log) => Handler(log)).Middleware("web"),
            options: o => o.Middleware.Group("web", "a", "b"));

        await app.GetStringAsync("/m");

        app.Log.Events.Should().Equal(">A", ">B", "h", "<B", "<A");
    }

    [Fact]
    public async Task A_middleware_can_short_circuit_without_invoking_next()
    {
        await using var app = await TestApp.StartAsync(r =>
            r.Get("/m", (Recorder log) => Handler(log)).Middleware("deny"));

        (await app.Client.GetAsync("/m")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        app.Log.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task Throttle_limits_requests_and_returns_rate_limit_headers()
    {
        await using var app = await TestApp.StartAsync(
            routes: r => r.Get("/limited", () => "ok").Middleware("throttle:2,1"));

        var first = await app.Client.GetAsync("/limited");
        var second = await app.Client.GetAsync("/limited");
        var rejected = await app.Client.GetAsync("/limited");

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        first.Headers.GetValues("X-RateLimit-Limit").Should().Equal("2");
        first.Headers.GetValues("X-RateLimit-Remaining").Should().Equal("1");
        second.Headers.GetValues("X-RateLimit-Remaining").Should().Equal("0");
        rejected.StatusCode.Should().Be((HttpStatusCode)429);
        rejected.Headers.GetValues("X-RateLimit-Limit").Should().Equal("2");
        rejected.Headers.GetValues("X-RateLimit-Remaining").Should().Equal("0");
        rejected.Headers.Should().ContainKey("Retry-After");
    }

    [Fact]
    public async Task Throttle_resolves_named_policies()
    {
        await using var app = await TestApp.StartAsync(
            routes: r => r.Get("/login", () => "ok").Middleware("throttle:login"),
            options: o => o.ConfigureThrottlePolicy("login", 1, TimeSpan.FromMinutes(1)));

        (await app.Client.GetAsync("/login")).StatusCode.Should().Be(HttpStatusCode.OK);
        var rejected = await app.Client.GetAsync("/login");

        rejected.StatusCode.Should().Be((HttpStatusCode)429);
        rejected.Headers.GetValues("X-RateLimit-Limit").Should().Equal("1");
    }

    [Fact]
    public async Task Throttle_counts_per_application_instance_and_starts_empty_after_a_restart()
    {
        // Documents the limit in docs/en/routing.md ("Throttle behind more than one server"): the counters live in each
        // process. Two hosts stand for two servers behind a load balancer; a third, fresh host stands for a restart.
        void Routes(IRouteRegistrar r) => r.Get("/limited", () => "ok").Middleware("throttle:1,1");
        await using var serverA = await TestApp.StartAsync(routes: Routes);
        await using var serverB = await TestApp.StartAsync(routes: Routes);

        (await serverA.Client.GetAsync("/limited")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await serverA.Client.GetAsync("/limited")).StatusCode.Should().Be((HttpStatusCode)429);

        // The same caller is admitted by the other instance: with N instances a caller can send N times the limit.
        (await serverB.Client.GetAsync("/limited")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await serverB.Client.GetAsync("/limited")).StatusCode.Should().Be((HttpStatusCode)429);

        await using var restarted = await TestApp.StartAsync(routes: Routes);
        (await restarted.Client.GetAsync("/limited")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Signed_urls_accept_valid_reject_tampered_and_expired_requests()
    {
        await using var app = await TestApp.StartAsync(routes: r =>
            r.Get("/download", () => "file").Name("download").Middleware("signed"));

        var validUrl = app.Urls.SignedRoute("download", new { file = "report.csv" });
        (await app.Client.GetAsync(validUrl)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await app.Client.GetAsync(validUrl + "&file=changed.csv")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var expiredUrl = app.Urls.TemporarySignedRoute("download", DateTimeOffset.UtcNow.AddMinutes(-1));
        (await app.Client.GetAsync(expiredUrl)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var signer = app.App.Services.GetRequiredService<SignedUrlService>();
        var signedWithQueryAndFragment = signer.Sign("/download?file=report.csv#summary", null);
        signedWithQueryAndFragment.Should().EndWith("#summary");
        signedWithQueryAndFragment.IndexOf("signature=", StringComparison.Ordinal).Should().BeLessThan(signedWithQueryAndFragment.IndexOf('#'));
        (await app.Client.GetAsync(signedWithQueryAndFragment)).StatusCode.Should().Be(HttpStatusCode.OK);

        var signedWithFragmentOnly = signer.Sign("/download#summary", DateTimeOffset.UtcNow.AddMinutes(5));
        signedWithFragmentOnly.Should().EndWith("#summary");
        signedWithFragmentOnly.IndexOf("signature=", StringComparison.Ordinal).Should().BeLessThan(signedWithFragmentOnly.IndexOf('#'));
        (await app.Client.GetAsync(signedWithFragmentOnly)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Maintenance_mode_returns_retry_after_and_accepts_secret_bypass()
    {
        await using var app = await TestApp.StartAsync(
            routes: r => r.Get("/status", () => "ok").Middleware("maintenance"));
        var maintenance = app.App.Services.GetRequiredService<MaintenanceModeService>();
        maintenance.Enable("secret", TimeSpan.FromSeconds(25));

        var unavailable = await app.Client.GetAsync("/status");
        unavailable.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        unavailable.Headers.GetValues("Retry-After").Should().Equal("25");

        using var bypass = new HttpRequestMessage(HttpMethod.Get, "/status");
        bypass.Headers.Add("X-Naravel-Maintenance-Bypass", "secret");
        (await app.Client.SendAsync(bypass)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Cache_headers_applies_validated_cache_control_directives()
    {
        await using var app = await TestApp.StartAsync(routes: r =>
            r.Get("/cached", () => "ok").Middleware("cache.headers:public,max-age=60"));

        var response = await app.Client.GetAsync("/cached");

        response.Headers.CacheControl!.Public.Should().BeTrue();
        response.Headers.CacheControl.MaxAge.Should().Be(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task Input_middleware_trims_query_and_normalizes_empty_form_values()
    {
        await using var app = await TestApp.StartAsync(routes: r =>
        {
            r.Get("/trim", (HttpContext context) =>
                $"{context.Request.Query["name"]}|{(context.Request.Query["empty"][0] is null ? "null" : "value")}")
                .Middleware("trim", "convert.empty");
            r.Post("/form", async (HttpContext context) =>
            {
                var form = await context.Request.ReadFormAsync();
                return $"{form["name"]}|{(form["empty"][0] is null ? "null" : "value")}";
            }).Middleware("trim", "convert.empty");
        });

        (await app.GetStringAsync("/trim?name=%20Ada%20&empty=")).Should().Be("Ada|null");
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["name"] = "  Ada  ",
            ["empty"] = string.Empty
        });
        var response = await app.Client.PostAsync("/form", content);
        (await response.Content.ReadAsStringAsync()).Should().Be("Ada|null");
    }

    [Fact]
    public async Task Guest_middleware_blocks_authenticated_users_only()
    {
        await using var app = await TestApp.StartAsync(
            routes: r => r.Get("/guest", () => "guest").Middleware("test.authenticated", "guest"),
            options: o => o.Middleware.Alias("test.authenticated", async (context, next, _) =>
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-1")], "test"));
                await next(context);
            }));

        (await app.Client.GetAsync("/guest")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task WithoutMiddleware_on_a_route_removes_group_middleware()
    {
        await using var app = await TestApp.StartAsync(r =>
            r.Middleware("a", "b").Group(g => g.Get("/m", (Recorder log) => Handler(log)).WithoutMiddleware("a")));

        await app.GetStringAsync("/m");

        app.Log.Events.Should().Equal(">B", "h", "<B");
    }

    [Fact]
    public async Task WithoutMiddleware_by_type_removes_an_alias()
    {
        await using var app = await TestApp.StartAsync(r =>
            r.Get("/m", (Recorder log) => Handler(log)).Middleware("a").WithoutMiddleware(typeof(TraceA)));

        await app.GetStringAsync("/m");

        app.Log.Events.Should().Equal("h");
    }

    [Fact]
    public async Task WithoutMiddleware_on_a_group_applies_to_all_its_routes()
    {
        await using var app = await TestApp.StartAsync(r =>
            r.Middleware("a", "b").Group(outer =>
                outer.WithoutMiddleware("b").Group(inner => inner.Get("/m", (Recorder log) => Handler(log)))));

        await app.GetStringAsync("/m");

        app.Log.Events.Should().Equal(">A", "h", "<A");
    }

    [Fact]
    public async Task Inline_route_middleware_runs()
    {
        await using var app = await TestApp.StartAsync(r =>
            r.Get("/m", () => "ok").Middleware(async (context, next, args) =>
            {
                context.Response.Headers["X-Inline"] = "yes";
                await next(context);
            }));

        var response = await app.Client.GetAsync("/m");

        response.Headers.GetValues("X-Inline").Should().Equal("yes");
    }

    [Fact]
    public async Task Alias_can_point_to_an_inline_middleware_that_receives_arguments()
    {
        await using var app = await TestApp.StartAsync(
            r => r.Get("/m", () => "ok").Middleware("echo:1,2"),
            options: o => o.Middleware.Alias("echo", async (context, next, args) =>
            {
                context.Response.Headers["X-Args"] = string.Join("|", args);
                await next(context);
            }));

        var response = await app.Client.GetAsync("/m");

        response.Headers.GetValues("X-Args").Should().Equal("1|2");
    }

    [Fact]
    public async Task Framework_IMiddleware_classes_can_be_used_through_the_adapter()
    {
        await using var app = await TestApp.StartAsync(r => r.Get("/m", () => "ok").Middleware("stamp"));

        var response = await app.Client.GetAsync("/m");

        response.Headers.GetValues("X-Stamp").Should().Equal("1");
    }

    [Fact]
    public async Task Terminable_middleware_runs_after_the_response()
    {
        await using var app = await TestApp.StartAsync(r =>
            r.Get("/m", (Recorder log) => Handler(log)).Middleware("t"));

        await app.GetStringAsync("/m");
        await Task.WhenAny(app.Log.Terminated.Task, Task.Delay(TimeSpan.FromSeconds(5)));

        app.Log.Terminated.Task.IsCompleted.Should().BeTrue();
        app.Log.Events.Should().Equal(">T", "h", "<T", "terminated");
    }

    [Fact]
    public async Task Priority_reorders_listed_middleware()
    {
        await using var app = await TestApp.StartAsync(
            r => r.Get("/m", (Recorder log) => Handler(log)).Middleware("a", "b"),
            options: o => o.Middleware.Priority(typeof(TraceB), typeof(TraceA)));

        await app.GetStringAsync("/m");

        app.Log.Events.Should().Equal(">B", ">A", "h", "<A", "<B");
    }

    [Fact]
    public async Task An_unknown_alias_fails_at_startup_not_on_the_first_request()
    {
        Func<Task> act = () => TestApp.StartAsync(r => r.Get("/x", () => "x").Middleware("nope"));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*nope*");
    }

    [Fact]
    public async Task Native_endpoints_can_use_Naravel_middleware()
    {
        await using var app = await TestApp.StartAsync(
            native: a => a.MapGet("/native", (Recorder log) => Handler(log)).WithNaravelMiddleware("a"));

        await app.GetStringAsync("/native");

        app.Log.Events.Should().Equal(">A", "h", "<A");
    }

    [Fact]
    public async Task Native_endpoint_can_exclude_middleware_of_its_native_group()
    {
        await using var app = await TestApp.StartAsync(native: a =>
        {
            var group = a.MapGroup("/g").WithNaravelMiddleware("a", "b");
            group.MapGet("/x", (Recorder log) => Handler(log)).WithoutNaravelMiddleware("a");
        });

        await app.GetStringAsync("/g/x");

        app.Log.Events.Should().Equal(">B", "h", "<B");
    }

    [Fact]
    public async Task Controller_attributes_apply_class_and_action_middleware()
    {
        await using var app = await TestApp.StartAsync(controllers: true);

        await app.GetStringAsync("/ctl/index");

        app.Log.Events.Should().Contain(new[] { ">A", ">B" }).And.NotContain(">C");
    }

    [Fact]
    public async Task Controller_Except_excludes_the_named_action()
    {
        await using var app = await TestApp.StartAsync(controllers: true);

        await app.GetStringAsync("/ctl/show");

        app.Log.Events.Should().Contain(">A").And.NotContain(">B").And.NotContain(">C");
    }

    [Fact]
    public async Task Controller_WithoutMiddleware_attribute_removes_class_middleware()
    {
        await using var app = await TestApp.StartAsync(controllers: true);

        (await app.GetStringAsync("/ctl/skip")).Should().Be("skip");

        app.Log.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task Fallback_created_disposable_middleware_are_disposed_once_and_after_terminable_completes()
    {
        var terminableDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asyncDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await TestApp.StartAsync(
            routes: r =>
            {
                r.Get("/sync-disp", (Recorder log) => Handler(log)).Middleware("sync.disp");
                r.Get("/async-disp", (Recorder log) => Handler(log)).Middleware("async.disp");
                r.Get("/term-disp", (Recorder log) => Handler(log)).Middleware("term.disp");
            },
            options: o => o.Middleware
                .Alias<SyncDisposableMiddleware>("sync.disp")
                .Alias<AsyncDisposableMiddleware>("async.disp")
                .Alias<TerminableDisposableMiddleware>("term.disp"),
            services: s =>
            {
                s.AddSingleton(new DisposalSignals(terminableDone, asyncDisposed));
            });

        (await app.GetStringAsync("/sync-disp")).Should().Be("ok");
        (await app.GetStringAsync("/async-disp")).Should().Be("ok");
        (await app.GetStringAsync("/term-disp")).Should().Be("ok");
        await terminableDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await asyncDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        app.Log.Events.Should().Equal(
            ">sync", "h", "<sync", "dispose:sync",
            ">async", "h", "<async", "disposeAsync:async",
            ">term", "h", "<term", "terminate:term", "disposeAsync:term");
    }

    [Fact]
    public async Task Di_registered_disposable_middleware_is_not_disposed_per_request()
    {
        var singleton = new DiOwnedDisposableMiddleware();
        var app = await TestApp.StartAsync(
            routes: r => r.Get("/di-disp", () => "ok").Middleware("di.disp"),
            options: o => o.Middleware.Alias<DiOwnedDisposableMiddleware>("di.disp"),
            services: s => s.AddSingleton<DiOwnedDisposableMiddleware>(_ => singleton));

        (await app.GetStringAsync("/di-disp")).Should().Be("ok");
        (await app.GetStringAsync("/di-disp")).Should().Be("ok");
        singleton.DisposeCalls.Should().Be(0, "DI owns container-registered middleware instances");

        await app.DisposeAsync();
        singleton.DisposeCalls.Should().Be(1);
    }

    private sealed record DisposalSignals(TaskCompletionSource Terminated, TaskCompletionSource Disposed);

    private sealed class SyncDisposableMiddleware(Recorder log) : IRouteMiddleware, IDisposable
    {
        public async Task InvokeAsync(HttpContext context, RequestDelegate next, MiddlewareArguments arguments)
        {
            log.Add(">sync");
            await next(context);
            log.Add("<sync");
        }

        public void Dispose() => log.Add("dispose:sync");
    }

    private sealed class AsyncDisposableMiddleware(Recorder log) : IRouteMiddleware, IAsyncDisposable, IDisposable
    {
        public async Task InvokeAsync(HttpContext context, RequestDelegate next, MiddlewareArguments arguments)
        {
            log.Add(">async");
            await next(context);
            log.Add("<async");
        }

        public ValueTask DisposeAsync()
        {
            log.Add("disposeAsync:async");
            return ValueTask.CompletedTask;
        }

        public void Dispose() => log.Add("dispose:async-unexpected");
    }

    private sealed class TerminableDisposableMiddleware(Recorder log, DisposalSignals signals)
        : IRouteMiddleware, ITerminableMiddleware, IAsyncDisposable
    {
        public async Task InvokeAsync(HttpContext context, RequestDelegate next, MiddlewareArguments arguments)
        {
            log.Add(">term");
            await next(context);
            log.Add("<term");
        }

        public Task TerminateAsync(HttpContext context, MiddlewareArguments arguments)
        {
            log.Add("terminate:term");
            signals.Terminated.TrySetResult();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            log.Add("disposeAsync:term");
            signals.Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DiOwnedDisposableMiddleware : IRouteMiddleware, IDisposable
    {
        public int DisposeCalls { get; private set; }

        public Task InvokeAsync(HttpContext context, RequestDelegate next, MiddlewareArguments arguments) => next(context);

        public void Dispose() => DisposeCalls++;
    }
}
