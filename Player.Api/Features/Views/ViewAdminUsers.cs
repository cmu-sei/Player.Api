// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Player.Api.Data.Data;
using Player.Api.Data.Data.Models;
using Player.Api.Features.Users;
using Player.Api.Infrastructure.Exceptions;
using Player.Api.Services;

namespace Player.Api.Features.Views;

/// <summary>
/// Puts users, such as a service account that runs Terraform against the view, on the team that
/// holds the configured view-creator role. Shared by Create and Clone so the rule lives once.
/// </summary>
internal static class ViewAdminUsers
{
    public const string AdminTeamName = "Admin";

    /// <summary>
    /// The distinct ids to add, checked to be Player users. Call it before saving the view so an unknown id
    /// fails the request without leaving a view behind.
    /// </summary>
    public static async Task<List<Guid>> ResolveAsync(PlayerContext db, IEnumerable<Guid> userIds, CancellationToken cancellationToken)
    {
        var ids = (userIds ?? []).Distinct().ToList();
        if (ids.Count == 0)
            return ids;

        var known = await db.Users.CountAsync(u => ids.Contains(u.Id), cancellationToken);
        if (known != ids.Count)
            throw new EntityNotFoundException<User>();

        return ids;
    }

    /// <summary>
    /// Adds each user from <see cref="ResolveAsync"/> to the view's team with <paramref name="viewAdminRoleId"/>,
    /// creating an "Admin" team when the view has none. Users who already belong to the view are left alone.
    /// The view must already be saved.
    /// </summary>
    public static async Task AddAsync(
        PlayerContext db,
        IUserClaimsService claimsService,
        Guid viewId,
        Guid viewAdminRoleId,
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
            return;

        var alreadyMembers = await db.ViewMemberships
            .Where(m => m.ViewId == viewId && ids.Contains(m.UserId))
            .Select(m => m.UserId)
            .ToListAsync(cancellationToken);

        var toAdd = ids.Except(alreadyMembers).ToList();
        if (toAdd.Count == 0)
            return;

        var team = await db.Teams
            .Where(t => t.ViewId == viewId && t.RoleId == viewAdminRoleId)
            .OrderBy(t => t.Name)
            .FirstOrDefaultAsync(cancellationToken);

        if (team == null)
        {
            team = new TeamEntity { ViewId = viewId, Name = AdminTeamName, RoleId = viewAdminRoleId };
            db.Teams.Add(team);
        }

        var memberships = toAdd
            .Select(userId => new ViewMembershipEntity { ViewId = viewId, UserId = userId })
            .ToList();
        db.ViewMemberships.AddRange(memberships);
        await db.SaveChangesAsync(cancellationToken);

        foreach (var membership in memberships)
        {
            var teamMembership = new TeamMembershipEntity
            {
                Team = team,
                UserId = membership.UserId,
                ViewMembership = membership
            };
            membership.PrimaryTeamMembership = teamMembership;
            db.TeamMemberships.Add(teamMembership);
        }
        await db.SaveChangesAsync(cancellationToken);

        foreach (var userId in toAdd)
            await claimsService.RefreshClaims(userId);
    }
}
