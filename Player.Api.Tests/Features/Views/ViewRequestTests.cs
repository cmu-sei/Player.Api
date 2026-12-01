// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Player.Api.Data.Data.Models;
using Player.Api.Data.Models;
using Player.Api.Features.Views;
using Player.Api.Hubs;
using Player.Api.Infrastructure.Constants;
using Player.Api.Services;
using Player.Api.Tests.Support;
using Player.Api.ViewModels;

namespace Player.Api.Tests.Features.Views;

/// <summary>
/// Covers the <c>Views</c> feature over HTTP: the real routes, the real middleware, the real claims
/// transformer, the real handlers, the real mappers, a real database.
/// </summary>
public class ViewRequestTests(DatabaseFixture fixture, PlayerAppFactory factory)
    : ApiTestBase(fixture, factory)
{
    /// <summary>
    /// The import route, with both of its flags. Neither is optional: <c>[AsParameters]</c> binds them as
    /// non-nullable value types, so a request omitting either is answered with a bare 400 and an empty
    /// body before the handler is reached.
    /// </summary>
    private const string ImportRoute =
        "api/views/actions/import?matchRolesByName=true&matchApplicationTemplatesByName=true";

    // ---- Create ---------------------------------------------------------------------------------

    [Fact]
    public async Task Create_persists_the_view_and_returns_it()
    {
        var response = await RootClient.PostAsJsonAsync(
            "api/views",
            new
            {
                name = "Exercise",
                description = "A description",
                status = "Inactive",
                isTemplate = true,
                createAdminTeam = false
            },
            Ct);

        await AssertStatus(HttpStatusCode.Created, response);
        var created = await ReadAsync<View>(response);

        Assert.NotEqual(Guid.Empty, created.Id);
        Assert.Equal("Exercise", created.Name);
        Assert.Equal(ViewStatus.Inactive, created.Status);
        Assert.True(created.IsTemplate);

        // The only assertion in this file on the route name CreatedAtRoute resolves, which is what makes
        // the Location header point at something a client can follow. The host is the test server's, so
        // only the path is the endpoint's own doing.
        Assert.Equal($"/api/views/{created.Id}", response.Headers.Location?.AbsolutePath);

        await using var db = NewContext();
        Assert.Equal("Exercise", (await db.Views.SingleAsync(x => x.Id == created.Id, Ct)).Name);
    }

    [Fact]
    public async Task Create_honors_a_caller_supplied_id()
    {
        var id = Guid.NewGuid();

        var created = await ReadAsync<View>(await RootClient.PostAsJsonAsync(
            "api/views", new { id, name = "Fixed", createAdminTeam = false }, Ct));

        Assert.Equal(id, created.Id);
    }

    /// <summary>A caller-supplied view id already in use is answered with a 500.</summary>
    [Fact]
    public async Task Create_reports_a_taken_caller_supplied_id_as_a_server_error()
    {
        var view = TestData.View("Original");
        await Seed(view);

        var problem = await AssertProblem(HttpStatusCode.InternalServerError,
            await RootClient.PostAsJsonAsync("api/views",
                new { id = view.Id, name = "Replacement", createAdminTeam = false }, Ct));

        Assert.StartsWith("An error occurred while saving the entity changes.", problem.Detail);
        await using var db = NewContext();
        var stored = await db.Views.SingleAsync(Ct);
        Assert.Equal(view.Id, stored.Id);
        Assert.Equal("Original", stored.Name);
        Assert.Empty(await db.Teams.ToListAsync(Ct));
    }

    /// <summary>
    /// An explicitly empty id means "assign one", not "use Guid.Empty" — no serializer lets the request
    /// model tell an absent id from a defaulted one, so the handler treats them alike.
    /// </summary>
    [Fact]
    public async Task Create_assigns_an_id_when_the_caller_sends_an_empty_one()
    {
        var created = await ReadAsync<View>(await RootClient.PostAsJsonAsync(
            "api/views",
            new { id = Guid.Empty, name = "Empty id", createAdminTeam = false },
            Ct));

        Assert.NotEqual(Guid.Empty, created.Id);
    }

    /// <summary>
    /// Creating a view is what makes its creator an administrator of it: an Admin team, a view
    /// membership, a team membership, and that membership marked primary. None of the four shows in the
    /// response body.
    /// </summary>
    [Fact]
    public async Task Create_enrolls_the_creator_in_a_new_admin_team_by_default()
    {
        var created = await ReadAsync<View>(await RootClient.PostAsJsonAsync(
            "api/views", new { name = "With admins" }, Ct));

        await using var db = NewContext();
        var team = await db.Teams.SingleAsync(x => x.ViewId == created.Id, Ct);
        Assert.Equal("Admin", team.Name);

        var viewMembership = await db.ViewMemberships
            .SingleAsync(x => x.ViewId == created.Id && x.UserId == Root.Id, Ct);
        var teamMembership = await db.TeamMemberships
            .SingleAsync(x => x.TeamId == team.Id && x.UserId == Root.Id, Ct);

        Assert.Equal(viewMembership.Id, teamMembership.ViewMembershipId);
        Assert.Equal(teamMembership.Id, viewMembership.PrimaryTeamMembershipId);
    }

    /// <summary>Service accounts named in <c>adminUserIds</c> land on the creator's Admin team.</summary>
    [Fact]
    public async Task Create_puts_the_admin_users_on_the_admin_team()
    {
        var service = await Actor().SeedAsync();

        var created = await ReadAsync<View>(await RootClient.PostAsJsonAsync(
            "api/views", new { name = "With service", adminUserIds = new[] { service.Id } }, Ct));

        await using var db = NewContext();
        var team = await db.Teams.SingleAsync(x => x.ViewId == created.Id, Ct);
        var membership = await db.ViewMemberships.SingleAsync(x => x.ViewId == created.Id && x.UserId == service.Id, Ct);
        var teamMembership = await db.TeamMemberships.SingleAsync(x => x.TeamId == team.Id && x.UserId == service.Id, Ct);
        Assert.Equal(teamMembership.Id, membership.PrimaryTeamMembershipId);
    }

    /// <summary>With no creator Admin team, Player creates one for the admin users.</summary>
    [Fact]
    public async Task Create_makes_an_admin_team_for_the_admin_users_when_none_was_requested()
    {
        var service = await Actor().SeedAsync();

        var created = await ReadAsync<View>(await RootClient.PostAsJsonAsync(
            "api/views", new { name = "Service only", createAdminTeam = false, adminUserIds = new[] { service.Id } }, Ct));

        await using var db = NewContext();
        var team = await db.Teams.SingleAsync(x => x.ViewId == created.Id, Ct);
        Assert.Equal(TestData.TeamRoles.ViewAdmin, team.RoleId);
        Assert.Single(await db.TeamMemberships.Where(x => x.TeamId == team.Id).ToListAsync(Ct));
    }

    /// <summary>An unknown id is refused before the view is saved, so the request leaves nothing behind.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unknown_or_empty_admin_user_is_not_found_and_leaves_no_view_behind(bool empty)
    {
        var view = TestData.View("Original");
        await Seed(view);
        var ghost = empty ? Guid.Empty : Guid.NewGuid();

        await AssertProblem(HttpStatusCode.NotFound, await RootClient.PostAsJsonAsync(
            "api/views", new { name = "Ghost", adminUserIds = new[] { ghost } }, Ct));
        await AssertProblem(HttpStatusCode.NotFound, await RootClient.PostAsJsonAsync(
            $"api/views/{view.Id}/clone", new { adminUserIds = new[] { ghost } }, Ct));

        await using var db = NewContext();
        Assert.Equal([view.Id], await db.Views.Select(x => x.Id).ToListAsync(Ct));
    }

    /// <summary>The creator is already on the new Admin team, so naming them too adds nothing; a repeated id is added once.</summary>
    [Fact]
    public async Task Create_adds_each_admin_user_once_and_skips_the_creator()
    {
        var service = await Actor().SeedAsync();

        var created = await ReadAsync<View>(await RootClient.PostAsJsonAsync(
            "api/views", new { name = "Dupes", adminUserIds = new[] { Root.Id, service.Id, service.Id } }, Ct));

        await using var db = NewContext();
        Assert.Equal(2, await db.TeamMemberships.CountAsync(x => x.Team.ViewId == created.Id, Ct));
        Assert.Equal(1, await db.TeamMemberships.CountAsync(x => x.Team.ViewId == created.Id && x.UserId == service.Id, Ct));
    }

    /// <summary>A view creator role setting that names no team role fails view creation with a 500.</summary>
    [Fact]
    public async Task Create_fails_when_the_configured_view_creator_role_does_not_exist()
    {
        var role = await Db.TeamRoles.SingleAsync(x => x.Id == TestData.TeamRoles.ViewAdmin, Ct);
        role.Name = $"Renamed {Guid.NewGuid():N}";
        await Db.SaveChangesAsync(Ct);

        var problem = await AssertProblem(
            HttpStatusCode.InternalServerError,
            await RootClient.PostAsJsonAsync("api/views", new { name = "Doomed" }, Ct));

        Assert.Equal("A server error occurred.", problem.Title);
        Assert.Equal("Sequence contains no elements.", problem.Detail);
    }

    [Fact]
    public async Task Create_is_forbidden_without_CreateViews()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewViews).SeedAsync();

        await AssertProblem(HttpStatusCode.Forbidden, await Client(actor).PostAsJsonAsync(
            "api/views", new { name = "Nope", createAdminTeam = false }, Ct));
    }

    // ---- Get ------------------------------------------------------------------------------------

    [Fact]
    public async Task Get_returns_the_view()
    {
        var view = TestData.View("Findable");
        await Seed(view);

        var got = await ReadAsync<View>(await RootClient.GetAsync($"api/views/{view.Id}", Ct));

        Assert.Equal("Findable", got.Name);
    }

    [Fact]
    public async Task Get_reports_a_missing_view_as_not_found()
    {
        await AssertProblem(
            HttpStatusCode.NotFound,
            await RootClient.GetAsync($"api/views/{Guid.NewGuid()}", Ct));
    }

    /// <summary>
    /// A member of the view may read it without <c>ViewViews</c>: the second clause of
    /// <c>Authorize</c> falls back to the view ids in the caller's team claims, which a membership
    /// granting nothing still produces.
    /// </summary>
    [Fact]
    public async Task Get_is_allowed_for_a_member_of_the_view_without_ViewViews()
    {
        var view = TestData.View();
        var role = TestData.TeamRole();
        var team = TestData.Team(view.Id, "Team", role.Id);
        await Seed(view, role, team);

        var actor = await Actor().OnTeam(team).SeedAsync();

        var got = await ReadAsync<View>(await Client(actor).GetAsync($"api/views/{view.Id}", Ct));

        Assert.Equal(view.Id, got.Id);
    }

    [Fact]
    public async Task Get_is_forbidden_for_a_member_of_a_different_view()
    {
        var view = TestData.View();
        var elsewhere = TestData.View("Elsewhere");
        await Seed(view, elsewhere);

        var actor = await Actor().OnNewTeam(elsewhere.Id).SeedAsync();

        await AssertProblem(
            HttpStatusCode.Forbidden,
            await Client(actor).GetAsync($"api/views/{view.Id}", Ct));
    }

    // ---- GetAll ---------------------------------------------------------------------------------

    /// <summary>
    /// Unfiltered by design: the permission is global, so the query returns every view rather than
    /// scoping to the caller's memberships.
    /// </summary>
    [Fact]
    public async Task GetAll_returns_every_view()
    {
        await Seed(TestData.View("One"), TestData.View("Two"));

        var views = await ReadAsync<View[]>(await RootClient.GetAsync("api/views", Ct));

        Assert.Equal(["One", "Two"], views.Select(x => x.Name).Order());
    }

    /// <summary>The near miss is ViewView in one view where listing every view takes ViewViews.</summary>
    [Fact]
    public async Task GetAll_is_forbidden_for_a_caller_holding_only_ViewView()
    {
        var view = TestData.View();
        await Seed(view);
        var actor = await Actor().OnNewTeam(view.Id, viewPermissions: [ViewPermission.ViewView]).SeedAsync();

        await AssertProblem(HttpStatusCode.Forbidden, await Client(actor).GetAsync("api/views", Ct));
    }

    // ---- GetByUser ------------------------------------------------------------------------------

    [Fact]
    public async Task GetByUser_returns_only_the_views_the_user_is_a_member_of()
    {
        var member = TestData.View("Member of");
        var other = TestData.View("Not a member of");
        var user = TestData.User();
        await Seed(member, other, user, TestData.ViewMembership(member.Id, user.Id));

        var views = await ReadAsync<View[]>(await RootClient.GetAsync($"api/users/{user.Id}/views", Ct));

        Assert.Equal("Member of", Assert.Single(views).Name);
    }

    [Fact]
    public async Task GetByUser_reports_a_missing_user_as_not_found()
    {
        await AssertProblem(
            HttpStatusCode.NotFound,
            await RootClient.GetAsync($"api/users/{Guid.NewGuid()}/views", Ct));
    }

    /// <summary>
    /// Callers may always ask about themselves. The identity check short-circuits before the
    /// permission check, so no permission is needed at all.
    /// </summary>
    [Fact]
    public async Task GetByUser_is_allowed_for_the_caller_asking_about_themselves()
    {
        var actor = await Actor().SeedAsync();

        Assert.Empty(await ReadAsync<View[]>(
            await Client(actor).GetAsync($"api/users/{actor.Id}/views", Ct)));
    }

    /// <summary>The near miss is ViewViews where another user's views take ViewUsers.</summary>
    [Fact]
    public async Task GetByUser_is_forbidden_for_a_caller_holding_only_ViewViews()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewViews).SeedAsync();

        await AssertProblem(
            HttpStatusCode.Forbidden,
            await Client(actor).GetAsync($"api/users/{Guid.NewGuid()}/views", Ct));
    }

    /// <summary>
    /// The one route in this feature that names no user: the caller comes from the <c>sub</c> claim, so
    /// the answer is the same as asking about themselves by id.
    /// </summary>
    [Fact]
    public async Task GetMyViews_returns_the_views_the_caller_is_a_member_of()
    {
        var view = TestData.View("Mine");
        var other = TestData.View("Not mine");
        var role = TestData.TeamRole();
        var team = TestData.Team(view.Id, "Team", role.Id);
        await Seed(view, other, role, team);

        var actor = await Actor().OnTeam(team).SeedAsync();

        var views = await ReadAsync<View[]>(await Client(actor).GetAsync("api/me/views", Ct));

        Assert.Equal("Mine", Assert.Single(views).Name);
    }

    // ---- Edit -----------------------------------------------------------------------------------

    [Fact]
    public async Task Edit_updates_the_view()
    {
        var view = TestData.View("Before");
        await Seed(view);

        var edited = await ReadAsync<View>(await RootClient.PutAsJsonAsync(
            $"api/views/{view.Id}",
            new
            {
                name = "After",
                description = "Now described",
                status = "Inactive",
                isTemplate = true
            },
            Ct));

        Assert.Equal("After", edited.Name);
        Assert.Equal(ViewStatus.Inactive, edited.Status);

        await using var db = NewContext();
        Assert.Equal("After", (await db.Views.SingleAsync(x => x.Id == view.Id, Ct)).Name);
    }

    [Fact]
    public async Task Edit_reports_a_missing_view_as_not_found()
    {
        await AssertProblem(HttpStatusCode.NotFound, await RootClient.PutAsJsonAsync(
            $"api/views/{Guid.NewGuid()}", new { name = "Ghost" }, Ct));
    }

    [Fact]
    public async Task Edit_is_forbidden_for_a_view_member_without_ManageView()
    {
        var view = TestData.View();
        await Seed(view);

        var actor = await Actor().OnNewTeam(view.Id, viewPermissions: [ViewPermission.ViewView]).SeedAsync();

        await AssertProblem(HttpStatusCode.Forbidden, await Client(actor).PutAsJsonAsync(
            $"api/views/{view.Id}", new { name = "Nope" }, Ct));
    }

    [Fact]
    public async Task Edit_is_allowed_for_a_view_member_holding_ManageView()
    {
        var view = TestData.View();
        var role = TestData.TeamRole();
        var team = TestData.Team(view.Id, "Team", role.Id);
        await Seed(view, role, team);

        var actor = await Actor().OnTeam(team, viewPermissions: [ViewPermission.ManageView]).SeedAsync();

        var edited = await ReadAsync<View>(await Client(actor).PutAsJsonAsync(
            $"api/views/{view.Id}", new { name = "Allowed" }, Ct));

        Assert.Equal("Allowed", edited.Name);
    }

    [Fact]
    public async Task Edit_sets_a_default_team_of_the_view()
    {
        var view = TestData.View();
        var team = TestData.Team(view.Id);
        await Seed(view, team);

        var edited = await ReadAsync<View>(await RootClient.PutAsJsonAsync(
            $"api/views/{view.Id}", new { name = "Defaulted", defaultTeamId = team.Id }, Ct));

        Assert.Equal(team.Id, edited.DefaultTeamId);
    }

    /// <summary>The edit writes every member, so a body without a default team clears it.</summary>
    [Fact]
    public async Task Edit_clears_the_default_team_when_none_is_given()
    {
        var view = TestData.View();
        var team = TestData.Team(view.Id);
        await Seed(view, team);
        await using (var setup = NewContext())
        {
            (await setup.Views.SingleAsync(x => x.Id == view.Id, Ct)).DefaultTeamId = team.Id;
            await setup.SaveChangesAsync(Ct);
        }

        var edited = await ReadAsync<View>(await RootClient.PutAsJsonAsync(
            $"api/views/{view.Id}", new { name = "Undefaulted" }, Ct));

        Assert.Null(edited.DefaultTeamId);

        await using var db = NewContext();
        Assert.Null((await db.Views.SingleAsync(x => x.Id == view.Id, Ct)).DefaultTeamId);
    }

    /// <summary>
    /// A view's default team is one of its own teams; a team of another view is refused.
    /// </summary>
    [Fact]
    public async Task Edit_refuses_a_default_team_of_another_view()
    {
        var view = TestData.View();
        var otherView = TestData.View("Other");
        var elsewhere = TestData.Team(otherView.Id, "Elsewhere");
        await Seed(view, otherView, elsewhere);

        var problem = await AssertProblem(HttpStatusCode.Conflict, await RootClient.PutAsJsonAsync(
            $"api/views/{view.Id}", new { name = "Nope", defaultTeamId = elsewhere.Id }, Ct));

        Assert.Equal("The default Team must belong to this View.", problem.Title);

        await using var db = NewContext();
        Assert.Null((await db.Views.SingleAsync(x => x.Id == view.Id, Ct)).DefaultTeamId);
    }

    // ---- Delete ---------------------------------------------------------------------------------

    [Fact]
    public async Task Delete_removes_the_view()
    {
        var view = TestData.View();
        await Seed(view);

        await AssertStatus(
            HttpStatusCode.NoContent,
            await RootClient.DeleteAsync($"api/views/{view.Id}", Ct));

        await using var db = NewContext();
        Assert.False(await db.Views.AnyAsync(x => x.Id == view.Id, Ct));
    }

    /// <summary>
    /// A view membership points at a team membership the cascade would also delete, so the handler
    /// clears that pointer first. Without it the delete fails on the foreign key.
    /// </summary>
    [Fact]
    public async Task Delete_removes_a_view_whose_memberships_have_a_primary_team()
    {
        var view = TestData.View();
        var team = TestData.Team(view.Id);
        await Seed(view, team);

        var member = await Actor().OnTeam(team).SeedAsync();

        await AssertStatus(
            HttpStatusCode.NoContent,
            await RootClient.DeleteAsync($"api/views/{view.Id}", Ct));

        await using var db = NewContext();
        Assert.False(await db.Views.AnyAsync(x => x.Id == view.Id, Ct));
        Assert.False(await db.TeamMemberships
            .AnyAsync(x => x.Id == member.Membership.TeamMembershipId, Ct));
    }

    [Fact]
    public async Task Delete_reports_a_missing_view_as_not_found()
    {
        await AssertProblem(
            HttpStatusCode.NotFound,
            await RootClient.DeleteAsync($"api/views/{Guid.NewGuid()}", Ct));
    }

    [Fact]
    public async Task Delete_is_forbidden_for_a_caller_holding_only_ViewView()
    {
        var view = TestData.View();
        await Seed(view);

        var actor = await Actor().OnNewTeam(view.Id, viewPermissions: [ViewPermission.ViewView]).SeedAsync();

        await AssertProblem(
            HttpStatusCode.Forbidden,
            await Client(actor).DeleteAsync($"api/views/{view.Id}", Ct));
    }

    // ---- Clone ----------------------------------------------------------------------------------

    [Fact]
    public async Task Clone_copies_the_view_and_its_teams()
    {
        var view = TestData.View("Original");
        view.Description = "Original description";
        var team = TestData.Team(view.Id, "Alpha");
        await Seed(view, team);

        var response = await RootClient.PostAsJsonAsync($"api/views/{view.Id}/clone", new { }, Ct);

        await AssertStatus(HttpStatusCode.Created, response);
        var clone = await ReadAsync<View>(response);

        Assert.NotEqual(view.Id, clone.Id);
        Assert.Equal("Clone of Original", clone.Name);
        Assert.Equal("Original description", clone.Description);
        Assert.Equal(ViewStatus.Active, clone.Status);

        // Clone answers with a Location pointing at the new view, not at the one it copied.
        Assert.Equal($"/api/views/{clone.Id}", response.Headers.Location?.AbsolutePath);

        await using var db = NewContext();
        Assert.Equal("Alpha", (await db.Teams.SingleAsync(x => x.ViewId == clone.Id, Ct)).Name);
    }

    /// <summary>A clone whose source has no admin-role team gets an Admin team for the admin users.</summary>
    [Fact]
    public async Task Clone_adds_an_admin_team_for_the_admin_users_when_the_source_has_none()
    {
        var service = await Actor().SeedAsync();
        var view = TestData.View("Original");
        await Seed(view, TestData.Team(view.Id, "Alpha"));

        var clone = await ReadAsync<View>(await RootClient.PostAsJsonAsync(
            $"api/views/{view.Id}/clone", new { adminUserIds = new[] { service.Id } }, Ct));

        await using var db = NewContext();
        var teams = await db.Teams.Where(x => x.ViewId == clone.Id).ToListAsync(Ct);
        var admin = Assert.Single(teams, x => x.RoleId == TestData.TeamRoles.ViewAdmin);
        Assert.Equal(2, teams.Count);
        Assert.Single(await db.TeamMemberships.Where(x => x.TeamId == admin.Id && x.UserId == service.Id).ToListAsync(Ct));
        Assert.Equal(0, await db.ViewMemberships.CountAsync(x => x.ViewId == view.Id, Ct));
    }

    /// <summary>A view creator role that doesn't exist fails the clone before it is saved.</summary>
    [Fact]
    public async Task Clone_with_admin_users_fails_without_a_clone_when_the_view_creator_role_does_not_exist()
    {
        var service = await Actor().SeedAsync();
        var view = TestData.View("Original");
        await Seed(view);
        var role = await Db.TeamRoles.SingleAsync(x => x.Id == TestData.TeamRoles.ViewAdmin, Ct);
        role.Name = $"Renamed {Guid.NewGuid():N}";
        await Db.SaveChangesAsync(Ct);

        await AssertProblem(HttpStatusCode.InternalServerError, await RootClient.PostAsJsonAsync(
            $"api/views/{view.Id}/clone", new { adminUserIds = new[] { service.Id } }, Ct));

        await using var db = NewContext();
        Assert.Equal([view.Id], await db.Views.Select(x => x.Id).ToListAsync(Ct));
    }

    /// <summary>A clone that already has an admin-role team reuses it rather than adding another.</summary>
    [Fact]
    public async Task Clone_reuses_the_cloned_admin_team_for_the_admin_users()
    {
        var service = await Actor().SeedAsync();
        var view = TestData.View("Original");
        await Seed(view, TestData.Team(view.Id, "Staff", TestData.TeamRoles.ViewAdmin));

        var clone = await ReadAsync<View>(await RootClient.PostAsJsonAsync(
            $"api/views/{view.Id}/clone", new { adminUserIds = new[] { service.Id } }, Ct));

        await using var db = NewContext();
        var team = await db.Teams.SingleAsync(x => x.ViewId == clone.Id, Ct);
        Assert.Equal("Staff", team.Name);
        Assert.Single(await db.TeamMemberships.Where(x => x.TeamId == team.Id).ToListAsync(Ct));
    }

    [Fact]
    public async Task Clone_uses_the_supplied_name_and_description_when_given()
    {
        var view = TestData.View("Original");
        view.Description = "Original description";
        await Seed(view);

        var clone = await ReadAsync<View>(await RootClient.PostAsJsonAsync(
            $"api/views/{view.Id}/clone",
            new { name = "Renamed", description = "Redescribed", isTemplate = true },
            Ct));

        Assert.Equal("Renamed", clone.Name);
        Assert.Equal("Redescribed", clone.Description);
        Assert.True(clone.IsTemplate);
    }

    /// <summary>
    /// Whitespace is treated as absent, so a client sending an empty form field gets the
    /// "Clone of ..." default rather than a view with a blank name.
    /// </summary>
    [Fact]
    public async Task Clone_ignores_a_whitespace_name()
    {
        var view = TestData.View("Original");
        await Seed(view);

        var clone = await ReadAsync<View>(await RootClient.PostAsJsonAsync(
            $"api/views/{view.Id}/clone", new { name = "   " }, Ct));

        Assert.Equal("Clone of Original", clone.Name);
    }

    /// <summary>
    /// The clone's default team is its own copy, matched by name. Keeping the original's team id would
    /// leave the new view referencing a team in another view.
    /// </summary>
    [Fact]
    public async Task Clone_repoints_the_default_team_at_the_cloned_team()
    {
        var view = TestData.View();
        var team = TestData.Team(view.Id, "Default team");
        await Seed(view, team);

        view.DefaultTeamId = team.Id;
        await Db.SaveChangesAsync(Ct);

        var clone = await ReadAsync<View>(await RootClient.PostAsJsonAsync(
            $"api/views/{view.Id}/clone", new { }, Ct));

        await using var db = NewContext();
        var clonedTeam = await db.Teams.SingleAsync(x => x.ViewId == clone.Id, Ct);

        Assert.Equal(clonedTeam.Id, clone.DefaultTeamId);
        Assert.NotEqual(team.Id, clone.DefaultTeamId);
    }

    /// <summary>
    /// A scope relates two teams in the same view, so cloning remaps both ends — on a second pass, once
    /// the clone's teams exist.
    /// </summary>
    [Fact]
    public async Task Clone_remaps_scoped_team_permissions_onto_the_cloned_teams()
    {
        var view = TestData.View();
        var source = TestData.Team(view.Id, "Source");
        var target = TestData.Team(view.Id, "Target");
        await Seed(view, source, target, TestData.TeamPermissionScope(source.Id, target.Id));

        var clone = await ReadAsync<View>(await RootClient.PostAsJsonAsync(
            $"api/views/{view.Id}/clone", new { }, Ct));

        await using var db = NewContext();
        var clonedSource = await db.Teams.SingleAsync(x => x.ViewId == clone.Id && x.Name == "Source", Ct);
        var clonedTarget = await db.Teams.SingleAsync(x => x.ViewId == clone.Id && x.Name == "Target", Ct);

        var scope = await db.TeamPermissionScopes.SingleAsync(x => x.TeamId == clonedSource.Id, Ct);
        Assert.Equal(clonedTarget.Id, scope.TargetTeamId);
    }

    [Fact]
    public async Task Clone_is_forbidden_without_CreateViews()
    {
        var view = TestData.View();
        await Seed(view);

        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewViews).SeedAsync();

        // Gate: Player.Api/Features/Views/Requests/Clone.cs#Clone.Handler.Authorize:1
        await AssertProblem(HttpStatusCode.Forbidden, await Client(actor).PostAsJsonAsync(
            $"api/views/{view.Id}/clone", new { }, Ct));
    }

    // ---- Notifications --------------------------------------------------------------------------

    /// <summary>A notification key already in use is answered with a 500 and no broadcast.</summary>
    [Fact]
    public async Task SendNotification_reports_a_taken_key_as_a_server_error()
    {
        var view = TestData.View();
        var notification = TestData.Notification(view.Id, text: "Original");
        await Seed(view, notification);

        var problem = await AssertProblem(HttpStatusCode.InternalServerError,
            await RootClient.PostAsJsonAsync($"api/views/{view.Id}/notifications",
                new { key = notification.Key, text = "Replacement" }, Ct));

        Assert.StartsWith("An error occurred while saving the entity changes.", problem.Detail);
        await using var db = NewContext();
        var stored = await db.Notifications.SingleAsync(Ct);
        Assert.Equal(notification.Key, stored.Key);
        Assert.Equal("Original", stored.Text);
        Assert.Equal(view.Id, stored.ToId);
        Assert.Empty(ViewBroadcasts(view.Id));
    }

    [Fact]
    public async Task SendNotification_persists_it_and_broadcasts_to_the_view_group()
    {
        var view = TestData.View("Broadcast target");
        await Seed(view);

        var result = await ReadAsync<string>(await RootClient.PostAsJsonAsync(
            $"api/views/{view.Id}/notifications",
            new { subject = "Heads up", text = "Something happened" },
            Ct));

        Assert.Contains(view.Id.ToString(), result);

        await using var db = NewContext();
        var notification = await db.Notifications.SingleAsync(Ct);
        Assert.Equal("Something happened", notification.Text);
        Assert.Equal(view.Id, notification.ToId);
        Assert.Equal(NotificationType.View, notification.ToType);
        Assert.Equal(Root.Id, notification.FromId);

        // The recorder is shared by the whole run, so the assertion reads this view's group — a name no
        // other test uses — rather than everything that was broadcast.
        var broadcast = Assert.Single(ViewBroadcasts(view.Id));

        Assert.Equal("Reply", broadcast.Method);
        Assert.Equal("Something happened", Assert.IsType<Notification>(broadcast.Argument).Text);
    }

    /// <summary>A view notification with no text is answered with a 500 and nothing is stored.</summary>
    [Fact]
    public async Task SendNotification_rejects_a_notification_with_no_text()
    {
        var view = TestData.View();
        await Seed(view);

        var problem = await AssertProblem(
            HttpStatusCode.InternalServerError,
            await RootClient.PostAsJsonAsync(
                $"api/views/{view.Id}/notifications", new { subject = "No body" }, Ct));

        Assert.Equal($"Message was NOT sent to view {view.Id}", problem.Detail);

        await using var db = NewContext();
        Assert.False(await db.Notifications.AnyAsync(Ct));
    }

    /// <summary>
    /// Asserted by text rather than by comparing the two broadcast times to each other: a comparison holds
    /// on a tie whichever order the rows came back in, and it never says which notification is which, so it
    /// would also hold if the same one were returned twice.
    /// </summary>
    [Fact]
    public async Task GetNotifications_returns_the_view_notifications_newest_first()
    {
        var view = TestData.View();
        await Seed(view);

        await Broadcast(view.Id, "First");
        await Broadcast(view.Id, "Second");

        var notifications = await ReadAsync<Notification[]>(
            await RootClient.GetAsync($"api/views/{view.Id}/notifications", Ct));

        Assert.Equal(["Second", "First"], notifications.Select(x => x.Text));
    }

    /// <summary>
    /// The broadcast time reaches a client carrying its UTC designator, so clients do not render it as
    /// local. Neither provider preserves <see cref="DateTimeKind"/>, so the service re-applies it.
    /// </summary>
    [Fact]
    public async Task GetNotifications_returns_broadcast_times_as_UTC()
    {
        var view = TestData.View();
        await Seed(view);
        await Broadcast(view.Id, "Timed");

        var notification = Assert.Single(await ReadAsync<Notification[]>(
            await RootClient.GetAsync($"api/views/{view.Id}/notifications", Ct)));

        Assert.Equal(DateTimeKind.Utc, notification.BroadcastTime.Kind);
    }

    [Fact]
    public async Task DeleteNotification_removes_it_and_tells_the_view_group()
    {
        var view = TestData.View();
        await Seed(view);
        await Broadcast(view.Id, "Doomed");

        var key = Assert.Single(await ReadAsync<Notification[]>(
            await RootClient.GetAsync($"api/views/{view.Id}/notifications", Ct))).Key;

        var result = await ReadAsync<string>(
            await RootClient.DeleteAsync($"api/views/{view.Id}/notifications/{key}", Ct));

        Assert.Contains(key.ToString(), result);

        await using var db = NewContext();
        Assert.False(await db.Notifications.AnyAsync(Ct));

        // The arranging broadcast reached the same group, so the group name alone would not tell the two
        // apart. The message does: only the delete sends "Delete" with the key.
        Assert.Contains(
            ViewBroadcasts(view.Id),
            x => x.Method == "Delete" && Equals(x.Argument, key));
    }

    /// <summary>
    /// Keys are sequential, so the route's view is what scopes the delete: a manager of one view cannot
    /// remove another view's notification by naming its key.
    /// </summary>
    [Fact]
    public async Task DeleteNotification_does_not_find_a_notification_of_another_view()
    {
        var view = TestData.View();
        var otherView = TestData.View("Other");
        var role = TestData.TeamRole();
        var team = TestData.Team(view.Id, "Team", role.Id);
        await Seed(view, otherView, role, team);
        await Broadcast(otherView.Id, "Not yours");

        var key = Assert.Single(await ReadAsync<Notification[]>(
            await RootClient.GetAsync($"api/views/{otherView.Id}/notifications", Ct))).Key;

        var actor = await Actor().OnTeam(team, viewPermissions: [ViewPermission.ManageView]).SeedAsync();

        await AssertProblem(
            HttpStatusCode.NotFound,
            await Client(actor).DeleteAsync($"api/views/{view.Id}/notifications/{key}", Ct));

        await using var db = NewContext();
        Assert.True(await db.Notifications.AnyAsync(x => x.Key == key, Ct));
    }

    [Fact]
    public async Task DeleteAllNotifications_removes_every_notification_for_the_view()
    {
        var view = TestData.View();
        var otherView = TestData.View("Untouched");
        await Seed(view, otherView);

        await Broadcast(view.Id, "One");
        await Broadcast(view.Id, "Two");
        await Broadcast(otherView.Id, "Other");

        await ReadAsync<string>(await RootClient.DeleteAsync($"api/views/{view.Id}/notifications", Ct));

        await using var db = NewContext();
        Assert.Equal("Other", (await db.Notifications.SingleAsync(Ct)).Text);
    }

    /// <summary>
    /// A team notification carries only its team, not the view, so it belongs to the view its team is in:
    /// the listing shows the notifications of the view's own teams and none of another view's teams.
    /// </summary>
    [Fact]
    public async Task GetNotifications_lists_the_view_teams_notifications_but_not_another_views_teams()
    {
        var view = TestData.View();
        var team = TestData.Team(view.Id);
        var otherView = TestData.View("Other");
        var otherTeam = TestData.Team(otherView.Id);
        await Seed(
            view,
            team,
            otherView,
            otherTeam,
            TestData.Notification(view.Id, text: "To the view"),
            TestData.Notification(team.Id, NotificationType.Team, text: "To its team"),
            TestData.Notification(otherTeam.Id, NotificationType.Team, text: "To another view's team"));

        var notifications = await ReadAsync<Notification[]>(
            await RootClient.GetAsync($"api/views/{view.Id}/notifications", Ct));

        Assert.Equal(["To its team", "To the view"], notifications.Select(x => x.Text).Order());
    }

    [Fact]
    public async Task DeleteAllNotifications_removes_the_view_teams_notifications_and_leaves_another_views_teams()
    {
        var view = TestData.View();
        var team = TestData.Team(view.Id);
        var otherView = TestData.View("Other");
        var otherTeam = TestData.Team(otherView.Id);
        await Seed(
            view,
            team,
            otherView,
            otherTeam,
            TestData.Notification(view.Id, text: "To the view"),
            TestData.Notification(team.Id, NotificationType.Team, text: "To its team"),
            TestData.Notification(otherTeam.Id, NotificationType.Team, text: "To another view's team"));

        await ReadAsync<string>(await RootClient.DeleteAsync($"api/views/{view.Id}/notifications", Ct));

        await using var db = NewContext();
        Assert.Equal("To another view's team", (await db.Notifications.SingleAsync(Ct)).Text);
    }

    [Fact]
    public async Task GetNotifications_is_forbidden_for_a_caller_holding_ViewView_only_in_another_view()
    {
        var view = TestData.View();
        await Seed(view);

        var other = TestData.View("Other View");
        await Seed(other);
        var actor = await Actor().OnNewTeam(other.Id, viewPermissions: [ViewPermission.ViewView]).SeedAsync();

        await AssertProblem(
            HttpStatusCode.Forbidden,
            await Client(actor).GetAsync($"api/views/{view.Id}/notifications", Ct));
    }

    // ---- Export ---------------------------------------------------------------------------------

    [Fact]
    public async Task Export_produces_an_archive_containing_the_view_json()
    {
        var view = TestData.View("Exported");
        await Seed(view);

        var response = await Export(view.Id, ArchiveType.zip);

        Assert.False(HasArchiveErrors(response));
        var bytes = await response.Content.ReadAsByteArrayAsync(Ct);
        Assert.NotEmpty(bytes);

        var name = ArchiveName(response);
        Assert.EndsWith(".zip", name);
        Assert.Contains(ViewConstants.ExportFileName, ArchiveHelper.ExtractFiles(bytes, name).Keys);
    }

    /// <summary>
    /// Pins what the export file writes for a file: never its server path, and an empty list rather than
    /// null for a file row with no team ids.
    /// </summary>
    [Fact]
    public async Task Export_writes_files_without_their_path_and_with_a_team_id_list()
    {
        var view = TestData.View("Exported");
        var file = TestData.File(view, "notes.txt");
        file.TeamIds = null;
        await Seed(view, file);

        var response = await Export(view.Id, ArchiveType.zip);

        var json = ArchiveHelper.ExtractFiles(
            await response.Content.ReadAsByteArrayAsync(Ct), ArchiveName(response))[ViewConstants.ExportFileName];
        using var document = JsonDocument.Parse(json);
        var exported = Assert.Single(document.RootElement.EnumerateArray());

        var exportedFile = Assert.Single(exported.GetProperty("Files").EnumerateArray());
        Assert.False(exportedFile.TryGetProperty("Path", out _));
        Assert.Equal(JsonValueKind.Array, exportedFile.GetProperty("teamIds").ValueKind);
        Assert.Equal(0, exportedFile.GetProperty("teamIds").GetArrayLength());
    }

    /// <summary>
    /// No <c>ids</c> in the query string means "everything", not "nothing" — the handler only narrows
    /// the query when ids were supplied.
    /// </summary>
    [Fact]
    public async Task Export_with_no_ids_exports_every_view()
    {
        await Seed(TestData.View("One"), TestData.View("Two"));

        var response = await RootClient.GetAsync("api/views/actions/export?archiveType=zip", Ct);
        await AssertStatus(HttpStatusCode.OK, response);

        var views = ArchiveHelper.ReadExportedViews(
            await response.Content.ReadAsByteArrayAsync(Ct), ArchiveName(response));

        Assert.Equal(["One", "Two"], views.Select(x => x.Name).Order());
    }

    /// <summary>
    /// The other half of that rule: <c>ids</c> is an array and genuinely optional, but
    /// <c>archiveType</c> is a non-nullable enum, so the bare route the description above describes is
    /// refused by binding with an empty body.
    /// </summary>
    [Fact]
    public async Task Export_without_an_archive_type_is_a_bare_400()
    {
        var actor = await Actor().SeedAsync();

        var response = await Client(actor).GetAsync("api/views/actions/export", Ct);

        await AssertStatus(HttpStatusCode.BadRequest, response);
        Assert.Null(response.Content.Headers.ContentType);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(Ct));
    }

    /// <summary>
    /// View export serializes with the default encoder (<c>Export.cs:135</c>), which escapes every
    /// non-ASCII character to <c>\uXXXX</c>, so <c>views.json</c> is ASCII and its char count equals its
    /// byte count. The outcome here depends on that encoder.
    /// </summary>
    [Fact]
    public async Task Export_as_tgz_survives_a_view_name_that_is_not_ascii()
    {
        var view = TestData.View("Übung");
        await Seed(view);

        var response = await Export(view.Id, ArchiveType.tgz);

        var bytes = await response.Content.ReadAsByteArrayAsync(Ct);
        var name = ArchiveName(response);
        var json = ArchiveHelper.ExtractFiles(bytes, name)[ViewConstants.ExportFileName];

        Assert.All(json, b => Assert.True(b < 0x80));
        Assert.Contains("\\u00DC", Encoding.UTF8.GetString(json));

        // Escaping is a wire detail, not a data loss — it decodes back to the name that was exported.
        Assert.Equal("Übung", Assert.Single(ArchiveHelper.ReadExportedViews(bytes, name)).Name);
    }

    [Fact]
    public async Task Export_round_trips_through_Import()
    {
        var view = TestData.View("Round trip");
        var team = TestData.Team(view.Id, "Alpha");
        await Seed(view, team);

        var exported = await Export(view.Id, ArchiveType.zip);

        // The exported view keeps its id, so it has to be gone before the import will accept it.
        await AssertStatus(
            HttpStatusCode.NoContent,
            await RootClient.DeleteAsync($"api/views/{view.Id}", Ct));

        var result = await Import(exported);

        Assert.Empty(result.Failures);

        await using var db = NewContext();
        var imported = await db.Views.Include(x => x.Teams).SingleAsync(x => x.Id == view.Id, Ct);
        Assert.Equal("Round trip", imported.Name);
        Assert.Equal("Alpha", imported.Teams.Single().Name);
    }

    /// <summary>
    /// The permissions assigned directly to a team are exported and imported again. They used to be
    /// exported but fail the import.
    /// </summary>
    [Fact]
    public async Task Export_round_trips_a_teams_permissions_through_Import()
    {
        var view = TestData.View("Round trip");
        var team = TestData.Team(view.Id, "Alpha");
        await Seed(
            view,
            team,
            new TeamPermissionAssignmentEntity(team.Id, TestData.TeamPermissions.UploadViewIsos) { Id = Guid.NewGuid() });

        var exported = await Export(view.Id, ArchiveType.zip);

        await AssertStatus(
            HttpStatusCode.NoContent,
            await RootClient.DeleteAsync($"api/views/{view.Id}", Ct));

        var result = await Import(exported);

        Assert.Empty(result.Failures);

        await using var db = NewContext();
        var assignment = await db.TeamPermissionAssignments.SingleAsync(x => x.TeamId == team.Id, Ct);
        Assert.Equal(TestData.TeamPermissions.UploadViewIsos, assignment.PermissionId);
    }

    /// <summary>
    /// The rest of what a team and an application carry through the export file: a team's permission
    /// scopes and application instances, and an application's template.
    /// </summary>
    [Fact]
    public async Task Export_round_trips_a_teams_scopes_and_application_instances_through_Import()
    {
        var view = TestData.View("Round trip");
        var scoping = TestData.Team(view.Id, "Scoping");
        var target = TestData.Team(view.Id, "Target");
        var template = TestData.ApplicationTemplate("Template");
        var application = TestData.Application(view.Id, templateId: template.Id);
        var instance = TestData.ApplicationInstance(scoping.Id, application.Id, displayOrder: 2);
        await Seed(
            view,
            scoping,
            target,
            template,
            application,
            instance,
            TestData.TeamPermissionScope(scoping.Id, target.Id));

        var exported = await Export(view.Id, ArchiveType.zip);

        await AssertStatus(
            HttpStatusCode.NoContent,
            await RootClient.DeleteAsync($"api/views/{view.Id}", Ct));

        var result = await Import(exported);

        Assert.Empty(result.Failures);

        await using var db = NewContext();
        var scope = await db.TeamPermissionScopes.SingleAsync(x => x.TeamId == scoping.Id, Ct);
        Assert.Equal(target.Id, scope.TargetTeamId);

        var importedInstance = await db.ApplicationInstances.SingleAsync(x => x.TeamId == scoping.Id, Ct);
        Assert.Equal(application.Id, importedInstance.ApplicationId);
        Assert.Equal(2, importedInstance.DisplayOrder);

        Assert.Equal(template.Id, (await db.Applications.SingleAsync(x => x.Id == application.Id, Ct)).ApplicationTemplateId);
    }

    /// <summary>
    /// The export file names each team's role and each application's template as well as giving their
    /// ids, so an import on another system can match them by name.
    /// </summary>
    [Fact]
    public async Task Export_names_each_teams_role_and_each_applications_template()
    {
        var view = TestData.View("Exported");
        var role = TestData.TeamRole("Exported Role");
        var team = TestData.Team(view.Id, "Alpha", role.Id);
        var template = TestData.ApplicationTemplate("Exported Template");
        var application = TestData.Application(view.Id, templateId: template.Id);
        await Seed(view, role, team, template, application);

        var response = await Export(view.Id, ArchiveType.zip);

        var exported = Assert.Single(ArchiveHelper.ReadExportedViews(
            await response.Content.ReadAsByteArrayAsync(Ct), ArchiveName(response)));
        Assert.Equal("Exported Role", Assert.Single(exported.Teams).RoleName);
        Assert.Equal("Exported Template", Assert.Single(exported.Applications).ApplicationTemplateName);
    }

    /// <summary>
    /// The only test that the exporter's archive key and the importer's lookup agree — `Export.cs:122`
    /// writes <c>{id}-{name}</c> and <c>ViewImporter.cs:168</c> reads it back, with nothing shared
    /// between them. A rename on either side fails this test and no test that builds its archive by hand.
    /// </summary>
    [Fact]
    public async Task Export_round_trips_a_file_through_Import_with_its_bytes()
    {
        var view = TestData.View("Round trip with a file");
        var team = TestData.Team(view.Id, "Alpha");
        await Seed(view, team);

        using var upload = new MultipartFormDataContent
        {
            { new StringContent(view.Id.ToString()), "viewId" },
            { new StringContent(team.Id.ToString()), "teamIds" },
            { new ByteArrayContent(Encoding.UTF8.GetBytes("exported bytes")), "ToUpload", "notes.txt" }
        };

        await AssertStatus(
            HttpStatusCode.Created,
            await RootClient.PostAsync("api/files", upload, Ct));

        var exported = await Export(view.Id, ArchiveType.zip);

        await AssertStatus(
            HttpStatusCode.NoContent,
            await RootClient.DeleteAsync($"api/views/{view.Id}", Ct));

        var result = await Import(exported);

        Assert.Empty(result.Failures);

        await using var db = NewContext();
        var imported = await db.Files.SingleAsync(Ct);
        Assert.Equal("notes.txt", imported.Name);
        Assert.Equal([team.Id], imported.TeamIds);
        Assert.Equal("exported bytes", await File.ReadAllTextAsync(imported.Path, Ct));
    }

    /// <summary>
    /// Reported per view rather than thrown, so an archive of many views does not lose the ones that
    /// would have succeeded.
    /// </summary>
    [Fact]
    public async Task Import_reports_a_view_that_already_exists_as_a_failure()
    {
        var view = TestData.View("Already here");
        await Seed(view);

        var result = await Import(await Export(view.Id, ArchiveType.zip));

        var failure = Assert.Single(result.Failures);
        Assert.Equal(ImportViewFailureType.ViewExists, failure.FailureType);
        Assert.Equal(view.Id, failure.Id);
    }

    [Fact]
    public async Task Import_reports_an_archive_with_no_view_json_as_a_failure()
    {
        var archive = await new ArchiveService().ArchiveData(
            "empty",
            ArchiveType.zip,
            new Dictionary<string, object> { ["readme.txt"] = "nothing here" });

        using var upload = ArchiveHelper.AsUpload(Bytes(archive), archive.Name);
        var result = await ReadAsync<Import.ImportViewsResult>(
            await RootClient.PostAsync(ImportRoute, upload, Ct));

        var failure = Assert.Single(result.Failures);
        Assert.Equal(ViewConstants.ExportFileName, failure.Name);
    }

    /// <summary>The near miss is CreateViews where importing takes ManageViews.</summary>
    [Fact]
    public async Task Import_is_forbidden_for_a_caller_holding_only_CreateViews()
    {
        var archive = await new ArchiveService().ArchiveData(
            "empty",
            ArchiveType.zip,
            new Dictionary<string, object> { ["a.txt"] = "b" });

        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateViews).SeedAsync();

        using var upload = ArchiveHelper.AsUpload(Bytes(archive), archive.Name);

        await AssertProblem(
            HttpStatusCode.Forbidden,
            await Client(actor).PostAsync(ImportRoute, upload, Ct));
    }

    /// <summary>An import missing either match flag is a 400 with no body, ahead of authorization.</summary>
    [Theory]
    [InlineData("api/views/actions/import?matchRolesByName=true")]
    [InlineData("api/views/actions/import?matchApplicationTemplatesByName=true")]
    public async Task Import_without_both_match_flags_is_a_bare_400(string route)
    {
        var archive = await new ArchiveService().ArchiveData(
            "empty",
            ArchiveType.zip,
            new Dictionary<string, object> { ["a.txt"] = "b" });

        var actor = await Actor().SeedAsync();

        using var upload = ArchiveHelper.AsUpload(Bytes(archive), archive.Name);

        // An actor holding nothing, so the 400 is binding's: the handler would have answered 403.
        var response = await Client(actor).PostAsync(route, upload, Ct);

        await AssertStatus(HttpStatusCode.BadRequest, response);
        Assert.Null(response.Content.Headers.ContentType);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(Ct));
    }

    // ---- Who may call ---------------------------------------------------------------------------

    [Fact]
    public async Task Create_is_allowed_for_a_caller_holding_only_CreateViews()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateViews).SeedAsync();

        var created = await ReadAsync<View>(await Client(actor).PostAsJsonAsync(
            "api/views", new { name = "Created By A View Creator" }, Ct));

        Assert.True(await ReadBack(db => db.Views.AnyAsync(x => x.Id == created.Id, Ct)));
    }

    /// <summary>ViewViews opens a view the caller is not a member of.</summary>
    [Fact]
    public async Task Get_is_allowed_for_a_caller_holding_only_ViewViews()
    {
        var view = TestData.View("Findable");
        await Seed(view);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewViews).SeedAsync();

        var got = await ReadAsync<View>(await Client(actor).GetAsync($"api/views/{view.Id}", Ct));

        Assert.Equal("Findable", got.Name);
    }

    [Fact]
    public async Task GetAll_is_allowed_for_a_caller_holding_only_ViewViews()
    {
        var view = TestData.View("Listed");
        await Seed(view);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewViews).SeedAsync();

        var views = await ReadAsync<View[]>(await Client(actor).GetAsync("api/views", Ct));

        Assert.Equal(view.Id, Assert.Single(views).Id);
    }

    [Fact]
    public async Task GetByUser_is_allowed_for_a_caller_holding_only_ViewUsers()
    {
        var member = TestData.View("Member of");
        var user = TestData.User();
        await Seed(member, user, TestData.ViewMembership(member.Id, user.Id));
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewUsers).SeedAsync();

        var views = await ReadAsync<View[]>(await Client(actor).GetAsync($"api/users/{user.Id}/views", Ct));

        Assert.Equal(member.Id, Assert.Single(views).Id);
    }

    [Fact]
    public async Task Delete_is_allowed_for_a_caller_holding_ManageView()
    {
        var view = TestData.View();
        await Seed(view);
        var actor = await Actor().OnNewTeam(view.Id, viewPermissions: [ViewPermission.ManageView]).SeedAsync();

        await AssertStatus(HttpStatusCode.NoContent, await Client(actor).DeleteAsync($"api/views/{view.Id}", Ct));

        Assert.False(await ReadBack(db => db.Views.AnyAsync(x => x.Id == view.Id, Ct)));
    }

    [Fact]
    public async Task SendNotification_is_allowed_for_a_caller_holding_ManageView()
    {
        var view = TestData.View();
        await Seed(view);
        var actor = await Actor().OnNewTeam(view.Id, viewPermissions: [ViewPermission.ManageView]).SeedAsync();

        await AssertStatus(HttpStatusCode.OK, await Client(actor).PostAsJsonAsync(
            $"api/views/{view.Id}/notifications", new { text = "From a view manager" }, Ct));

        Assert.Equal(actor.Id, await ReadBack(db => db.Notifications.Where(x => x.ToId == view.Id).Select(x => x.FromId).SingleAsync(Ct)));
    }

    /// <summary>The near miss is ViewView on the view where broadcasting to it takes ManageView; nothing is stored.</summary>
    [Fact]
    public async Task SendNotification_is_forbidden_for_a_caller_holding_only_ViewView()
    {
        var view = TestData.View();
        await Seed(view);
        var actor = await Actor().OnNewTeam(view.Id, viewPermissions: [ViewPermission.ViewView]).SeedAsync();

        await AssertProblem(HttpStatusCode.Forbidden, await Client(actor).PostAsJsonAsync(
            $"api/views/{view.Id}/notifications", new { text = "Nope" }, Ct));

        Assert.False(await ReadBack(db => db.Notifications.AnyAsync(x => x.ToId == view.Id, Ct)));
    }

    [Fact]
    public async Task GetNotifications_is_allowed_for_a_caller_holding_ViewView()
    {
        var view = TestData.View();
        await Seed(view, TestData.Notification(view.Id, text: "Readable"));
        var actor = await Actor().OnNewTeam(view.Id, viewPermissions: [ViewPermission.ViewView]).SeedAsync();

        var notifications = await ReadAsync<Notification[]>(
            await Client(actor).GetAsync($"api/views/{view.Id}/notifications", Ct));

        Assert.Equal("Readable", Assert.Single(notifications).Text);
    }

    [Fact]
    public async Task DeleteNotification_is_allowed_for_a_caller_holding_ManageView()
    {
        var view = TestData.View();
        var notification = TestData.Notification(view.Id);
        await Seed(view, notification);
        var actor = await Actor().OnNewTeam(view.Id, viewPermissions: [ViewPermission.ManageView]).SeedAsync();

        await AssertStatus(HttpStatusCode.OK, await Client(actor).DeleteAsync(
            $"api/views/{view.Id}/notifications/{notification.Key}", Ct));

        Assert.False(await ReadBack(db => db.Notifications.AnyAsync(x => x.Key == notification.Key, Ct)));
    }

    /// <summary>The near miss is ManageView in another view: the grant is checked on the route's view; the notification stays.</summary>
    [Fact]
    public async Task DeleteNotification_is_forbidden_for_a_caller_holding_ManageView_only_in_another_view()
    {
        var view = TestData.View();
        var other = TestData.View("Other View");
        var notification = TestData.Notification(view.Id);
        await Seed(view, other, notification);
        var actor = await Actor().OnNewTeam(other.Id, viewPermissions: [ViewPermission.ManageView]).SeedAsync();

        await AssertProblem(HttpStatusCode.Forbidden, await Client(actor).DeleteAsync(
            $"api/views/{view.Id}/notifications/{notification.Key}", Ct));

        Assert.True(await ReadBack(db => db.Notifications.AnyAsync(x => x.Key == notification.Key, Ct)));
    }

    [Fact]
    public async Task DeleteAllNotifications_is_allowed_for_a_caller_holding_ManageView()
    {
        var view = TestData.View();
        await Seed(view, TestData.Notification(view.Id));
        var actor = await Actor().OnNewTeam(view.Id, viewPermissions: [ViewPermission.ManageView]).SeedAsync();

        await AssertStatus(HttpStatusCode.OK, await Client(actor).DeleteAsync($"api/views/{view.Id}/notifications", Ct));

        Assert.False(await ReadBack(db => db.Notifications.AnyAsync(x => x.ToId == view.Id, Ct)));
    }

    /// <summary>The near miss is ViewView on the view where clearing its notifications takes ManageView; they stay.</summary>
    [Fact]
    public async Task DeleteAllNotifications_is_forbidden_for_a_caller_holding_only_ViewView()
    {
        var view = TestData.View();
        await Seed(view, TestData.Notification(view.Id));
        var actor = await Actor().OnNewTeam(view.Id, viewPermissions: [ViewPermission.ViewView]).SeedAsync();

        await AssertProblem(HttpStatusCode.Forbidden, await Client(actor).DeleteAsync($"api/views/{view.Id}/notifications", Ct));

        Assert.True(await ReadBack(db => db.Notifications.AnyAsync(x => x.ToId == view.Id, Ct)));
    }

    [Fact]
    public async Task Export_is_allowed_for_a_caller_holding_only_ViewViews()
    {
        var view = TestData.View("Exported");
        await Seed(view);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewViews).SeedAsync();

        var response = await Client(actor).GetAsync($"api/views/actions/export?ids={view.Id}&archiveType=zip", Ct);

        await AssertStatus(HttpStatusCode.OK, response);
        Assert.Equal(
            view.Id,
            Assert.Single(ArchiveHelper.ReadExportedViews(await response.Content.ReadAsByteArrayAsync(Ct), ArchiveName(response))).Id);
    }

    /// <summary>The near miss is ViewView on the very view asked for: exporting takes the system permission.</summary>
    [Fact]
    public async Task Export_is_forbidden_for_a_caller_holding_only_ViewView()
    {
        var view = TestData.View();
        await Seed(view);
        var actor = await Actor().OnNewTeam(view.Id, viewPermissions: [ViewPermission.ViewView]).SeedAsync();

        await AssertProblem(
            HttpStatusCode.Forbidden,
            await Client(actor).GetAsync($"api/views/actions/export?ids={view.Id}&archiveType=zip", Ct));
    }

    [Fact]
    public async Task Import_is_allowed_for_a_caller_holding_only_ManageViews()
    {
        var view = TestData.View("Imported");
        await Seed(view);
        var exported = await Export(view.Id, ArchiveType.zip);
        await AssertStatus(HttpStatusCode.NoContent, await RootClient.DeleteAsync($"api/views/{view.Id}", Ct));
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageViews).SeedAsync();

        using var upload = ArchiveHelper.AsUpload(
            await exported.Content.ReadAsByteArrayAsync(Ct), ArchiveName(exported));

        await AssertStatus(HttpStatusCode.OK, await Client(actor).PostAsync(ImportRoute, upload, Ct));

        Assert.True(await ReadBack(db => db.Views.AnyAsync(x => x.Id == view.Id, Ct)));
    }

    /// <summary>
    /// CreateViews, with ViewView on the source to observe it, admits the clone, and the clone is stored as
    /// a view of its own.
    /// </summary>
    [Fact]
    public async Task Clone_is_allowed_for_a_caller_holding_CreateViews_and_ViewView_on_the_source()
    {
        var view = TestData.View("Source");
        await Seed(view);
        var actor = await Actor()
            .WithSystemPermissions(SystemPermission.CreateViews)
            .OnNewTeam(view.Id, viewPermissions: [ViewPermission.ViewView])
            .SeedAsync();

        var cloned = await ReadAsync<View>(await Client(actor).PostAsJsonAsync($"api/views/{view.Id}/clone", new { }, Ct));

        Assert.NotEqual(view.Id, cloned.Id);
        Assert.True(await ReadBack(db => db.Views.AnyAsync(x => x.Id == cloned.Id, Ct)));
    }

    // ---- One allowed case per permission value ---------------------------------------------------

    [Fact]
    public async Task Edit_is_allowed_for_a_caller_holding_only_ManageViews()
    {
        var view = TestData.View();
        await Seed(view);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageViews).SeedAsync();

        var edited = await ReadAsync<View>(await Client(actor).PutAsJsonAsync(
            $"api/views/{view.Id}", new { name = "Allowed" }, Ct));

        Assert.Equal("Allowed", edited.Name);
        Assert.Equal("Allowed", await ReadBack(db => db.Views.Where(x => x.Id == view.Id).Select(x => x.Name).SingleAsync(Ct)));
    }

    [Fact]
    public async Task SendNotification_is_allowed_for_a_caller_holding_only_ManageViews()
    {
        var view = TestData.View();
        await Seed(view);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageViews).SeedAsync();

        await AssertStatus(HttpStatusCode.OK, await Client(actor).PostAsJsonAsync(
            $"api/views/{view.Id}/notifications", new { text = "From a system view manager" }, Ct));

        Assert.Equal(actor.Id, await ReadBack(db => db.Notifications.Where(x => x.ToId == view.Id).Select(x => x.FromId).SingleAsync(Ct)));
    }

    [Fact]
    public async Task GetNotifications_is_allowed_for_a_caller_holding_only_ViewViews()
    {
        var view = TestData.View();
        await Seed(view, TestData.Notification(view.Id, text: "Readable"));
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewViews).SeedAsync();

        var notifications = await ReadAsync<Notification[]>(
            await Client(actor).GetAsync($"api/views/{view.Id}/notifications", Ct));

        Assert.Equal("Readable", Assert.Single(notifications).Text);
    }

    [Fact]
    public async Task DeleteNotification_is_allowed_for_a_caller_holding_only_ManageViews()
    {
        var view = TestData.View();
        var notification = TestData.Notification(view.Id);
        await Seed(view, notification);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageViews).SeedAsync();

        await AssertStatus(HttpStatusCode.OK, await Client(actor).DeleteAsync(
            $"api/views/{view.Id}/notifications/{notification.Key}", Ct));

        Assert.False(await ReadBack(db => db.Notifications.AnyAsync(x => x.Key == notification.Key, Ct)));
    }

    [Fact]
    public async Task DeleteAllNotifications_is_allowed_for_a_caller_holding_only_ManageViews()
    {
        var view = TestData.View();
        await Seed(view, TestData.Notification(view.Id));
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageViews).SeedAsync();

        await AssertStatus(HttpStatusCode.OK, await Client(actor).DeleteAsync($"api/views/{view.Id}/notifications", Ct));

        Assert.False(await ReadBack(db => db.Notifications.AnyAsync(x => x.ToId == view.Id, Ct)));
    }

    // ---- One near miss per tier -------------------------------------------------------------------

    /// <summary>The system tier: ViewViews where renaming a view takes ManageViews; the name stays.</summary>
    [Fact]
    public async Task Edit_is_forbidden_for_a_caller_holding_only_ViewViews()
    {
        var view = TestData.View("Before");
        await Seed(view);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewViews).SeedAsync();

        await AssertProblem(HttpStatusCode.Forbidden, await Client(actor).PutAsJsonAsync(
            $"api/views/{view.Id}", new { name = "Refused" }, Ct));

        Assert.Equal("Before", await ReadBack(db => db.Views.Where(x => x.Id == view.Id).Select(x => x.Name).SingleAsync(Ct)));
    }

    /// <summary>The system tier: ViewViews where deleting a view takes ManageViews; the view stays.</summary>
    [Fact]
    public async Task Delete_is_forbidden_for_a_caller_holding_only_ViewViews()
    {
        var view = TestData.View();
        await Seed(view);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewViews).SeedAsync();

        await AssertProblem(HttpStatusCode.Forbidden, await Client(actor).DeleteAsync($"api/views/{view.Id}", Ct));

        Assert.True(await ReadBack(db => db.Views.AnyAsync(x => x.Id == view.Id, Ct)));
    }

    /// <summary>The system tier: ViewViews where notifying a view takes ManageViews; nothing is stored.</summary>
    [Fact]
    public async Task SendNotification_is_forbidden_for_a_caller_holding_only_ViewViews()
    {
        var view = TestData.View();
        await Seed(view);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewViews).SeedAsync();

        await AssertProblem(HttpStatusCode.Forbidden, await Client(actor).PostAsJsonAsync(
            $"api/views/{view.Id}/notifications", new { text = "Refused" }, Ct));

        Assert.False(await ReadBack(db => db.Notifications.AnyAsync(x => x.ToId == view.Id, Ct)));
    }

    /// <summary>The system tier: ManageViews where reading a view's notifications takes ViewViews.</summary>
    [Fact]
    public async Task GetNotifications_is_forbidden_for_a_caller_holding_only_ManageViews()
    {
        var view = TestData.View();
        await Seed(view, TestData.Notification(view.Id));
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageViews).SeedAsync();

        await AssertProblem(
            HttpStatusCode.Forbidden,
            await Client(actor).GetAsync($"api/views/{view.Id}/notifications", Ct));
    }

    /// <summary>The system tier: ViewViews where deleting a notification takes ManageViews; it stays.</summary>
    [Fact]
    public async Task DeleteNotification_is_forbidden_for_a_caller_holding_only_ViewViews()
    {
        var view = TestData.View();
        var notification = TestData.Notification(view.Id);
        await Seed(view, notification);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewViews).SeedAsync();

        await AssertProblem(HttpStatusCode.Forbidden, await Client(actor).DeleteAsync(
            $"api/views/{view.Id}/notifications/{notification.Key}", Ct));

        Assert.True(await ReadBack(db => db.Notifications.AnyAsync(x => x.Key == notification.Key, Ct)));
    }

    /// <summary>The system tier: ViewViews where clearing a view's notifications takes ManageViews; they stay.</summary>
    [Fact]
    public async Task DeleteAllNotifications_is_forbidden_for_a_caller_holding_only_ViewViews()
    {
        var view = TestData.View();
        await Seed(view, TestData.Notification(view.Id));
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewViews).SeedAsync();

        await AssertProblem(HttpStatusCode.Forbidden, await Client(actor).DeleteAsync($"api/views/{view.Id}/notifications", Ct));

        Assert.True(await ReadBack(db => db.Notifications.AnyAsync(x => x.ToId == view.Id, Ct)));
    }

    // ---- Helpers --------------------------------------------------------------------------------

    /// <summary>What the notification handlers broadcast to a view's group.</summary>
    private IReadOnlyList<HubBroadcast> ViewBroadcasts(Guid viewId) =>
        Factory.Hub<ViewHub>().ToGroup(viewId);

    /// <summary>Sends a notification to a view as <c>Root</c>, for the tests that read them back.</summary>
    private async Task Broadcast(Guid viewId, string text) =>
        await ReadAsync<string>(await RootClient.PostAsJsonAsync(
            $"api/views/{viewId}/notifications", new { text }, Ct));

    private async Task<HttpResponseMessage> Export(Guid viewId, ArchiveType archiveType)
    {
        var response = await RootClient.GetAsync(
            $"api/views/actions/export?ids={viewId}&archiveType={archiveType}", Ct);

        await AssertStatus(HttpStatusCode.OK, response);

        return response;
    }

    /// <summary>Uploads the archive an export answered with, under the file part the importer binds.</summary>
    private async Task<Import.ImportViewsResult> Import(HttpResponseMessage exported)
    {
        using var upload = ArchiveHelper.AsUpload(
            await exported.Content.ReadAsByteArrayAsync(Ct), ArchiveName(exported));

        return await ReadAsync<Import.ImportViewsResult>(
            await RootClient.PostAsync(ImportRoute, upload, Ct));
    }

    /// <summary>
    /// The archive's file name, which the importer and the extractor read the archive type from.
    /// </summary>
    private static string ArchiveName(HttpResponseMessage response) =>
        response.Content.Headers.ContentDisposition?.FileName?.Trim('"');

    /// <summary>
    /// Whether the response carries the archive-errors marker. Both collections are checked because the
    /// assertion here is a negative one, and a header looked for in the wrong place is absent from it.
    /// </summary>
    private static bool HasArchiveErrors(HttpResponseMessage response) =>
        response.Headers.Contains(HttpConstants.ArchiveErrorsHeader) ||
        response.Content.Headers.Contains(HttpConstants.ArchiveErrorsHeader);

    /// <summary>An archive built in the test, as a response would have carried it.</summary>
    private static byte[] Bytes(ArchiveResult archive)
    {
        using var stream = new MemoryStream();
        archive.Data.CopyTo(stream);

        return stream.ToArray();
    }
}
