// Copyright 2022 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Player.Api.Data.Data.Models;
using Player.Api.Infrastructure.Authorization;
using Player.Api.Infrastructure.Exceptions;
using Player.Api.Services;
using Swashbuckle.AspNetCore.Annotations;

namespace Player.Api.Controllers;

/// <summary>
/// Reports the one activity only the UI can see. Entering and leaving a view and switching teams are
/// recorded where they happen (<c>ViewHub</c> and <c>SetPrimary</c>), so a client can neither duplicate
/// nor invent them.
/// </summary>
[Authorize]
[Route("api/xapi")]
[ApiController]
public class XApiController : ControllerBase
{
    private readonly IXApiService _xApiService;
    private readonly IPlayerAuthorizationService _authorizationService;

    public XApiController(IXApiService xApiService, IPlayerAuthorizationService authorizationService)
    {
        _xApiService = xApiService;
        _authorizationService = authorizationService;
    }

    /// <summary>
    /// Logs xAPI accessed statement for switching to an application
    /// </summary>
    /// <param name="viewId">The id of the View</param>
    /// <param name="applicationName">The name of the application</param>
    /// <param name="ct"></param>
    /// <returns></returns>
    [HttpPost("experienced/view/{viewId}/application")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [SwaggerOperation(OperationId = "applicationSwitched")]
    public async Task<IActionResult> ApplicationSwitched(
        Guid viewId,
        [FromQuery] string applicationName,
        CancellationToken ct)
    {
        if (!_xApiService.IsConfigured())
            return Ok();

        if (!await CanSeeView(viewId, ct))
            throw new ForbiddenException();

        await _xApiService.EmitApplicationSwitchedAsync(viewId, applicationName, ct);
        return Ok();
    }

    /// <summary>The rule for reading a view, so a caller can only report activity in one they can open.</summary>
    private async Task<bool> CanSeeView(Guid viewId, CancellationToken ct) =>
        _authorizationService.GetAuthorizedViewIds().Contains(viewId) ||
        await _authorizationService.Authorize([SystemPermission.ViewViews], ct);
}
