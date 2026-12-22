// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Player.Api.Controllers;
using Player.Api.Data.Data.Models;
using Player.Api.Infrastructure.Authorization;
using Player.Api.Infrastructure.Exceptions;
using Player.Api.Services;
using Player.Api.Tests.Support;

namespace Player.Api.Tests.Controllers;

/// <summary>
/// Covers <c>XApiController</c> over HTTP: its one route, its parameter binding, and the
/// short-circuit it starts with.
/// </summary>
/// <remarks>
/// xAPI is off for the whole run — <c>appsettings.json</c> ships <c>XApiOptions:Enabled</c> false and
/// an empty <c>Username</c>, and one host serves every test, so no test can turn it on without turning
/// it on for all of them. What that leaves reachable here is the <c>IsConfigured</c> guard, which is
/// the branch a deployment with xAPI switched off takes. Emission itself is covered directly by
/// <c>XApiServiceTests</c> and <c>XApiQueueServiceTests</c>.
/// </remarks>
public class XApiControllerTests(DatabaseFixture fixture, PlayerAppFactory factory)
    : ApiTestBase(fixture, factory)
{
    /// <summary>
    /// The view id is never looked up: the guard returns before the service reads anything, so a route
    /// naming a view that does not exist is still a 200. An application url is what a UI built before the
    /// parameter was dropped still sends, and it has to go on being accepted.
    /// </summary>
    [Fact]
    public async Task Application_switched_is_accepted_and_records_nothing()
    {
        var response = await RootClient.PostAsync(
            $"api/xapi/experienced/view/{Guid.NewGuid()}/application" +
            "?applicationName=Console&applicationUrl=https://example.test/console",
            null,
            Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        await AssertNothingQueued();
    }

    /// <summary>
    /// The name is an optional string, so a client that omits it is accepted and the service would be
    /// handed a null.
    /// </summary>
    [Fact]
    public async Task Application_switched_accepts_a_request_with_no_name()
    {
        await AssertStatus(
            HttpStatusCode.OK,
            await RootClient.PostAsync(
                $"api/xapi/experienced/view/{Guid.NewGuid()}/application", null, Ct));
    }

    [Fact]
    public async Task A_view_id_that_is_not_a_guid_is_a_bad_request()
    {
        await AssertProblem(
            HttpStatusCode.BadRequest,
            await RootClient.PostAsync("api/xapi/experienced/view/last-tuesday/application", null, Ct));
    }

    /// <summary>
    /// Entering, leaving and switching teams are recorded by the server where they happen. A route for any
    /// of them would let a client report a visit, a duration or a team that never was.
    /// </summary>
    [Theory]
    [InlineData("viewed/view/{0}")]
    [InlineData("terminated/view/{0}?durationSeconds=90")]
    [InlineData("switched/view/{0}/team/{0}")]
    public async Task Activity_the_server_records_itself_has_no_route(string route)
    {
        await AssertStatus(
            HttpStatusCode.NotFound,
            await RootClient.PostAsync("api/xapi/" + string.Format(route, Guid.NewGuid()), null, Ct));
    }

    /// <summary>The controller carries its own [Authorize], so a request with no identity is a 401; the anonymous client is the case under test.</summary>
    [Fact]
    public async Task An_unauthenticated_request_is_unauthorized()
    {
        await AssertStatus(
            HttpStatusCode.Unauthorized,
            await Client().PostAsync($"api/xapi/experienced/view/{Guid.NewGuid()}/application", null, Ct));
    }

    /// <summary>
    /// Emitting a statement queues a row, so an empty queue is how a test says nothing was emitted.
    /// </summary>
    private async Task AssertNothingQueued()
    {
        await using var db = NewContext();

        Assert.Empty(await db.XApiQueuedStatements.ToListAsync(Ct));
    }
}

/// <summary>
/// The other side of the guard: who may report activity once xAPI *is* configured, and what is emitted.
/// </summary>
/// <remarks>
/// Not over HTTP, deliberately. <c>XApiOptions:Enabled</c> is configuration and one host serves the whole
/// run, so turning it on for one test turns it on for every test. The action is called directly instead,
/// with a substituted <see cref="IXApiService"/> and the real authorization service.
/// </remarks>
public class XApiControllerEmissionTests(DatabaseFixture fixture) : ServiceTestBase(fixture)
{
    private readonly Guid _viewId = Guid.NewGuid();
    private readonly IXApiService _xApi = Substitute.For<IXApiService>();

    /// <summary>Being on a team in the view is enough, even one that grants nothing.</summary>
    [Fact]
    public async Task Application_switched_emits_the_name_for_a_member_of_the_view()
    {
        var caller = new ClaimsPrincipalBuilder().WithTeam(_viewId, Guid.NewGuid()).Build();

        Assert.IsType<OkResult>(await Controller(caller).ApplicationSwitched(_viewId, "Console", Ct));

        await _xApi.Received(1).EmitApplicationSwitchedAsync(_viewId, "Console", Ct);
    }

    /// <summary>An administrator can open a view they are on no team in.</summary>
    [Fact]
    public async Task Application_switched_emits_for_a_caller_holding_exactly_ViewViews()
    {
        var caller = new ClaimsPrincipalBuilder().WithSystemPermissions(SystemPermission.ViewViews).Build();

        Assert.IsType<OkResult>(await Controller(caller).ApplicationSwitched(_viewId, "Console", Ct));

        await _xApi.Received(1).EmitApplicationSwitchedAsync(_viewId, "Console", Ct);
    }

    /// <summary>
    /// A near miss: every other system permission, and every view and team permission in another view.
    /// </summary>
    [Fact]
    public async Task Application_switched_is_forbidden_and_emits_nothing_for_a_view_the_caller_cannot_see()
    {
        var caller = new ClaimsPrincipalBuilder()
            .WithSystemPermissions([.. Enum.GetValues<SystemPermission>().Except([SystemPermission.ViewViews])])
            .WithTeam(
                Guid.NewGuid(),
                Guid.NewGuid(),
                viewPermissions: Enum.GetValues<ViewPermission>(),
                teamPermissions: Enum.GetValues<TeamPermission>())
            .Build();

        await Assert.ThrowsAsync<ForbiddenException>(
            () => Controller(caller).ApplicationSwitched(_viewId, "Console", Ct));

        await _xApi.DidNotReceive().EmitApplicationSwitchedAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// The complement of <see cref="XApiControllerTests"/>'s HTTP tests: those assert that nothing was
    /// queued, which is what a caller can see, and this asserts that the service was never asked, which
    /// is what the guard is for.
    /// </summary>
    [Fact]
    public async Task Nothing_is_emitted_when_the_service_is_not_configured()
    {
        var controller = Controller(Root, configured: false);

        Assert.IsType<OkResult>(await controller.ApplicationSwitched(_viewId, "Console", Ct));

        // The one call the substitute saw was the guard itself, so the action did not get past it.
        Assert.Equal(
            nameof(IXApiService.IsConfigured),
            Assert.Single(_xApi.ReceivedCalls()).GetMethodInfo().Name);
    }

    private XApiController Controller(ClaimsPrincipal caller, bool configured = true)
    {
        _xApi.IsConfigured().Returns(configured);
        return new XApiController(_xApi, HostFor(caller).Resolve<IPlayerAuthorizationService>());
    }
}
