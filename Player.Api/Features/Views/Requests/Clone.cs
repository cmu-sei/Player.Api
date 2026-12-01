// Copyright 2025 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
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
using Player.Api.Features.Applications;
using Player.Api.Features.Teams;
using Player.Api.Infrastructure.Authorization;
using Player.Api.Infrastructure.Endpoints;
using Player.Api.Infrastructure.Exceptions;
using Player.Api.Options;
using Player.Api.Services;

namespace Player.Api.Features.Views;

public class Clone
{
    [DataContract(Name = "CloneViewCommand")]
    public record Command : IRequest<View>
    {
        [JsonIgnore]
        public Guid ViewId { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public bool? IsTemplate { get; set; }

        /// <summary>
        /// Users, such as a service account, to put on the clone's team with the view-creator role. An "Admin"
        /// team is created when the clone has none.
        /// </summary>
        public Guid[] AdminUserIds { get; set; }
    }

    public class Endpoint : IEndpoint
    {
        public RouteHandlerBuilder[] RegisterEndpoints(RouteGroupBuilder group)
        {
            return [
                group.MapPost("views/{id}/clone", TypedHandler)
                    .WithName("cloneView")
                    .WithDescription("Creates a new View from the View specified.")
                    .WithSummary("Clones a View.")
            ];
        }

        async Task<CreatedAtRoute<View>> TypedHandler(Guid id, Command command, IMediator mediator, CancellationToken cancellationToken)
        {
            command.ViewId = id;
            var created = await mediator.Send(command, cancellationToken);
            return TypedResults.CreatedAtRoute(created, "getView", new { id = created.Id });
        }
    }

    public class Handler(IPlayerAuthorizationService authorizationService, PlayerContext db, IUserClaimsService claimsService, RoleOptions roleOptions) : BaseHandler<Command, View>
    {
        public override async Task<bool> Authorize(Command request, CancellationToken cancellationToken) =>
            await authorizationService.Authorize([SystemPermission.CreateViews], [], [], cancellationToken) &&
            // A clone copies every team, application and file, so the caller must be able to observe the source.
            await authorizationService.Authorize<ViewEntity>(
                request.ViewId,
                [SystemPermission.ViewViews, SystemPermission.ManageViews],
                [ViewPermission.ViewView, ViewPermission.ManageView],
                [],
                cancellationToken);

        public override async Task<View> HandleRequest(Command request, CancellationToken cancellationToken)
        {
            var view = await db.Views
                .Include(o => o.Teams)
                    .ThenInclude(o => o.Applications)
                .Include(o => o.Teams)
                    .ThenInclude(o => o.Permissions)
                .Include(o => o.Teams)
                    .ThenInclude(o => o.Scopes)
                .Include(o => o.Applications)
                    .ThenInclude(o => o.Template)
                .Include(o => o.Files)
                .SingleOrDefaultAsync(o => o.Id == request.ViewId, cancellationToken);

            if (view == null)
                throw new EntityNotFoundException<View>();

            // An application saved before urls were checked is not copied into a new view.
            var refused = view.Applications.FirstOrDefault(x => !ApplicationUrls.IsAllowed(x.Url));
            if (refused != null)
                throw new ConflictException($"Application {refused.GetName()} ({refused.Id}): {ApplicationUrls.InvalidMessage}");

            var adminUserIds = await ViewAdminUsers.ResolveAsync(db, request.AdminUserIds, cancellationToken);

            // Looked up before anything is saved, so a missing role fails the request without leaving a clone behind.
            var viewAdminRole = adminUserIds.Count == 0 ? null : await db.TeamRoles
                .Where(p => p.Name == roleOptions.DefaultViewCreatorRole)
                .SingleAsync(cancellationToken);

            var newView = view.Clone();
            newView.Name = $"Clone of {newView.Name}";
            newView.Status = ViewStatus.Active;
            newView.IsTemplate = request.IsTemplate ?? false;
            newView.DateCreated = DateTime.UtcNow;

            newView.Name = string.IsNullOrWhiteSpace(request.Name) ? newView.Name : request.Name;
            newView.Description = string.IsNullOrWhiteSpace(request.Description) ? newView.Description : request.Description;

            //copy view applications
            foreach (var application in view.Applications)
            {
                var newApplication = application.Clone();
                newView.Applications.Add(newApplication);
            }

            var clonedTeams = new Dictionary<Guid, TeamEntity>();

            //copy teams
            foreach (var team in view.Teams)
            {
                var newTeam = team.Clone();
                clonedTeams[team.Id] = newTeam;

                //copy team applications
                foreach (var applicationInstance in team.Applications)
                {
                    var newApplicationInstance = applicationInstance.Clone();

                    var application = view.Applications.FirstOrDefault(o => o.Id == applicationInstance.ApplicationId);
                    var newApplication = newView.Applications.FirstOrDefault(o => application != null && o.GetName() == application.GetName());

                    newApplicationInstance.Application = newApplication;

                    newTeam.Applications.Add(newApplicationInstance);
                }

                //copy team permissions
                foreach (var permission in team.Permissions)
                {
                    var newPermission = new TeamPermissionAssignmentEntity(newTeam.Id, permission.PermissionId);
                    newTeam.Permissions.Add(newPermission);
                }

                newView.Teams.Add(newTeam);
            }

            // Copy files - note that the files themselves are not being copied, just the pointers
            foreach (var file in view.Files)
            {
                var cloned = file.Clone();
                cloned.View = newView;
                newView.Files.Add(cloned);
            }

            db.Add(newView);
            await db.SaveChangesAsync(cancellationToken);

            foreach (var team in view.Teams)
            {
                foreach (var scope in team.Scopes)
                {
                    if (clonedTeams.TryGetValue(scope.TargetTeamId, out var targetTeam))
                    {
                        db.TeamPermissionScopes.Add(
                            new TeamPermissionScopeEntity(clonedTeams[team.Id].Id, targetTeam.Id));
                    }
                }
            }

            // SaveChanges is called twice because we need the new IDs for each time.
            // Should figure out a better way to do it.
            foreach (var file in newView.Files)
            {
                List<Guid> newTeamIds = new List<Guid>();
                foreach (var team in file.TeamIds)
                {
                    var teamName = view.Teams.FirstOrDefault(t => t.Id == team).Name;
                    var newId = file.View.Teams.FirstOrDefault(t => t.Name == teamName).Id;
                    newTeamIds.Add(newId);
                }
                file.TeamIds = newTeamIds;
            }

            // Update any applications pointing to original files
            foreach (var file in view.Files)
            {
                var newFile = newView.Files.Where(x => x.Path == file.Path).FirstOrDefault();

                if (newFile == null)
                    continue;

                foreach (var application in newView.Applications)
                {
                    if (application.Url != null && application.Url.Contains(file.Id.ToString()))
                    {
                        application.Url = application.Url.Replace(file.Id.ToString(), newFile.Id.ToString());
                    }
                }
            }

            if (view.DefaultTeamId.HasValue)
            {
                var defaultTeam = view.Teams.Where(x => x.Id == view.DefaultTeamId).FirstOrDefault();

                if (defaultTeam != null)
                {
                    var newDefaultTeam = newView.Teams.Where(x => x.Name == defaultTeam.Name).FirstOrDefault();

                    if (newDefaultTeam != null)
                    {
                        newView.DefaultTeamId = newDefaultTeam.Id;
                    }
                }
            }

            await db.SaveChangesAsync(cancellationToken);

            if (adminUserIds.Count > 0)
            {
                await ViewAdminUsers.AddAsync(db, claimsService, newView.Id, viewAdminRole.Id, adminUserIds, cancellationToken);
            }

            return newView.ToView();
        }
    }
}
