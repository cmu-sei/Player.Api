// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Player.Api.Data.Data;
using Player.Api.Hubs;
using Player.Api.Services;
using Xunit.Sdk;

namespace Player.Api.Tests.Support;

/// <summary>
/// Hosts <c>Player.Api</c> in process over <c>TestServer</c>, so that tests drive the real
/// application: the real <c>Startup</c>, the real middleware chain, the real endpoint delegates, the
/// real authorization stack and the real claims transformer.
/// </summary>
/// <remarks>
/// <para>
/// One instance serves the whole run, declared in <c>AssemblyFixtures.cs</c> — starting a host costs
/// about a second, which is affordable once and not once per class. Everything the application
/// registers as a singleton is therefore shared by every test, which is what
/// <see cref="TestConfiguration"/>'s claims-caching entry and the per-test database routing (<c>AddTestDatabase</c>)
/// exist to deal with.
/// </para>
/// <para>
/// <c>Program.CreateWebHostBuilder</c> matches neither convention <c>HostFactoryResolver</c> looks
/// for, so <c>WebApplicationFactory</c> falls back to invoking <c>Program.Main</c> on a background
/// thread with these settings applied. <c>Main</c> then runs to completion, <c>InitializeDatabase</c>
/// included — which is why <c>open-api-only</c> is passed as a host setting as well as as
/// configuration. <c>DeferredHostBuilder</c> turns host settings into <c>--key=value</c> arguments for
/// the entry point, so the value reaches <c>Main</c>'s own gate on that switch and the application
/// skips migrating a database no test would use. It is a production switch, so nothing is substituted
/// to achieve it.
/// </para>
/// <para>
/// Only three things are not the application's own: token validation
/// (<see cref="TestAuthHandler"/>), the context registration (<c>AddTestDatabase</c>), and
/// the collaborators that leave the process. The host's log lines go to the output of the test whose
/// request wrote them.
/// </para>
/// </remarks>
public sealed class PlayerAppFactory(IMessageSink diagnostics) : CrucibleApiFactory<Program>(diagnostics)
{
    /// <summary>
    /// The directory <c>FileService</c> writes uploads to, for tests that assert on what reached disk.
    /// </summary>
    public string FileUploadBasePath => TestConfiguration.FileUploadBasePath;

    /// <summary>
    /// The events the application raised for delivery, for a test that asserts an entity event was
    /// queued.
    /// </summary>
    public WebhookRecorder Webhooks { get; } = new();

    private volatile ServiceDescriptor[] _production;

    /// <summary>
    /// What <c>Startup.ConfigureServices</c> registered, before anything this factory replaces. For the
    /// tests that compare the hosted application's composition with <see cref="ApiTestHost"/>'s.
    /// </summary>
    /// <remarks>
    /// Snapshotted by the first <c>ConfigureTestServices</c> callback, which runs after <c>Startup</c> and
    /// before the base factory's registrations and the replacements below, so this is the production
    /// composition and not the tested one. Reading
    /// it forces the host to be built, since nothing is registered until then.
    /// </remarks>
    public IReadOnlyList<ServiceDescriptor> ProductionRegistrations
    {
        get
        {
            _ = Services;

            return _production;
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Before base, whose callback registers the sessions and replaces the HTTP client factory.
        builder.ConfigureTestServices(services => _production = [.. services]);

        base.ConfigureWebHost(builder);

        // Production, so that UseDeveloperExceptionPage stays off and ExceptionMiddleware answers as
        // it does in a deployment. The status codes and problem bodies tests assert on are its work.
        builder.UseEnvironment("Production");

        // Reaches Program.Main as --open-api-only=true. See the remarks above.
        builder.UseSetting("open-api-only", "true");

        builder.ConfigureAppConfiguration(configuration =>
            configuration.AddInMemoryCollection(TestConfiguration.Values));

        builder.ConfigureTestServices(services =>
        {
            // Startup does not register provider health checks for its otherwise-unused InMemory
            // context. The route tests need the health-check services, but not another database.
            services.AddHealthChecks();

            AddTestAuthentication(services);
            AddPerTestDatabase(services);
            AddStubbedCollaborators(services);
        });
    }

    /// <summary>
    /// Replaces token validation, and only token validation.
    /// </summary>
    /// <remarks>
    /// The three hubs name their scheme (<c>[Authorize(AuthenticationSchemes = "Bearer")]</c>), so
    /// <c>Startup</c>'s "Bearer" scheme gets the test handler as well as the test scheme of its own, and a
    /// real SignalR connection authenticates through it as a request does. The test scheme is the
    /// default, so a request authenticates exactly as before.
    /// </remarks>
    private static void AddTestAuthentication(IServiceCollection services) =>
        services.AddTestAuthentication(options => options.Schemes.Add(JwtBearerDefaults.AuthenticationScheme));

    /// <summary>
    /// Points <see cref="PlayerContext"/> at the database of the test making the request.
    /// <c>Program.Main</c> skips <c>InitializeDatabase</c> (<c>open-api-only</c>), so nothing resolves a
    /// context outside a request.
    /// </summary>
    private static void AddPerTestDatabase(IServiceCollection services) =>
        services.AddTestDatabase<PlayerContext>();

    /// <summary>
    /// The collaborators that leave the process. Each is something a test can assert against.
    /// </summary>
    /// <remarks>
    /// <para>
    /// All four are written out rather than substituted. Each is one instance for the whole run, and a
    /// substitute shared by every test loses calls under load: NSubstitute keeps its assertion state per
    /// thread, and <c>TestServer</c> serves requests on the same pool the tests run on. See
    /// <see cref="HubRecorder{THub}"/>.
    /// </para>
    /// </remarks>
    private void AddStubbedCollaborators(IServiceCollection services)
    {
        services.AddHubRecorder(Hub<ViewHub>());
        services.AddHubRecorder(Hub<TeamHub>());
        services.AddHubRecorder(Hub<UserHub>());

        services.RemoveAll<IBackgroundWebhookService>();
        services.AddSingleton<IBackgroundWebhookService>(Webhooks);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        RemoveUploadedFiles();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (disposing)
        {
            RemoveUploadedFiles();
        }
    }

    private static void RemoveUploadedFiles()
    {
        if (Directory.Exists(TestConfiguration.FileUploadBasePath))
        {
            Directory.Delete(TestConfiguration.FileUploadBasePath, recursive: true);
        }
    }
}
