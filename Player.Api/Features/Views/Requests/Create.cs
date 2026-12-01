// Copyright 2025 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Player.Api.Data.Data;
using Player.Api.Data.Data.Models;
using Player.Api.Infrastructure.Authorization;
using Player.Api.Infrastructure.Endpoints;
using Player.Api.Options;
using Player.Api.Services;

namespace Player.Api.Features.Views;

public class Create
{
    [DataContract(Name = "CreateViewCommand")]
    public record Command : IRequest<View>
    {
        public Guid? Id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public ViewStatus Status { get; set; }
        public bool IsTemplate { get; set; }
        public bool CreateAdminTeam { get; set; } = true;

        /// <summary>
        /// Users, such as a service account, to put on the team with the view-creator role. An "Admin" team is
        /// created when the view has none.
        /// </summary>
        public Guid[] AdminUserIds { get; set; }
    }

    public class Endpoint : IEndpoint
    {
        public RouteHandlerBuilder[] RegisterEndpoints(RouteGroupBuilder group)
        {
            return [
                group.MapPost("views", TypedHandler)
                    .WithName("createView")
                    .WithDescription("Creates a new View with the attributes specified.")
                    .WithSummary("Creates a new View.")
            ];
        }

        async Task<CreatedAtRoute<View>> TypedHandler(Command command, IMediator mediator, CancellationToken cancellationToken)
        {
            var created = await mediator.Send(command, cancellationToken);
            return TypedResults.CreatedAtRoute(created, "getView", new { id = created.Id });
        }
    }

    public class Handler(IIdentityResolver identityResolver,
                         IPlayerAuthorizationService authorizationService,
                         PlayerContext db,
                         IUserClaimsService claimsService,
                         RoleOptions roleOptions) : BaseHandler<Command, View>
    {
        public override async Task<bool> Authorize(Command request, CancellationToken cancellationToken) =>
            await authorizationService.Authorize([SystemPermission.CreateViews], [], [], cancellationToken);

        public override async Task<View> HandleRequest(Command request, CancellationToken cancellationToken)
        {
            var viewEntity = request.ToEntity();

            if (request.Id.HasValue && request.Id.Value != Guid.Empty)
                viewEntity.Id = request.Id.Value;

            viewEntity.DateCreated = DateTime.UtcNow;

            var adminUserIds = await ViewAdminUsers.ResolveAsync(db, request.AdminUserIds, cancellationToken);

            var viewAdminRole = await db.TeamRoles
                .Where(p => p.Name == roleOptions.DefaultViewCreatorRole)
                .SingleAsync(cancellationToken);

            var userId = identityResolver.GetId();

            TeamEntity teamEntity = null;
            ViewMembershipEntity viewMembershipEntity = null;

            // Create an Admin team with the caller as a member
            if (request.CreateAdminTeam)
            {
                teamEntity = new TeamEntity() { Name = ViewAdminUsers.AdminTeamName, RoleId = viewAdminRole.Id };
                viewMembershipEntity = new ViewMembershipEntity { View = viewEntity, UserId = userId };
                viewEntity.Teams.Add(teamEntity);
                viewEntity.Memberships.Add(viewMembershipEntity);

            }

            db.Views.Add(viewEntity);
            await db.SaveChangesAsync(cancellationToken);

            if (request.CreateAdminTeam)
            {
                var teamMembershipEntity = new TeamMembershipEntity { Team = teamEntity, UserId = userId, ViewMembership = viewMembershipEntity };
                viewMembershipEntity.PrimaryTeamMembership = teamMembershipEntity;
                db.TeamMemberships.Add(teamMembershipEntity);
                db.ViewMemberships.Update(viewMembershipEntity);
                await db.SaveChangesAsync(cancellationToken);
            }

            await ViewAdminUsers.AddAsync(db, claimsService, viewEntity.Id, viewAdminRole.Id, adminUserIds, cancellationToken);

            var item = await db.Views
                .SingleOrDefaultAsync(o => o.Id == viewEntity.Id, cancellationToken);

            return item.ToView();
        }
    }
}
