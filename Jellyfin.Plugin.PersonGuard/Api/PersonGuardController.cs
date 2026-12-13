using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Net.Mime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PersonGuard.Services;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Jellyfin.Plugin.PersonGuard.Api;

/// <summary>
/// Request body for repairing a single Person.
/// </summary>
public class RepairPersonRequest
{
    /// <summary>Gets or sets the Person ID.</summary>
    [Required]
    public Guid PersonId { get; set; }

    /// <summary>Gets or sets an optional target name override.</summary>
    public string? TargetName { get; set; }
}

/// <summary>
/// Request body for batch repairing Persons.
/// </summary>
public class RepairAllRequest
{
    /// <summary>Gets or sets a value indicating whether unprotected Persons may also be repaired.</summary>
    public bool IncludeUnprotected { get; set; }

    /// <summary>Gets or sets explicit Person IDs to repair instead of scanning all mismatches.</summary>
    public List<Guid>? PersonIds { get; set; }

    /// <summary>Gets or sets explicit Person repair items carrying optional target name overrides.</summary>
    public List<RepairPersonRequest>? Items { get; set; }
}

/// <summary>
/// Request body for merging/remapping an actor across media items.
/// </summary>
public class MergeActorRequest
{
    /// <summary>Gets or sets the source actor name.</summary>
    [Required]
    public string SourceName { get; set; } = string.Empty;

    /// <summary>Gets or sets the target actor name.</summary>
    [Required]
    public string TargetName { get; set; } = string.Empty;

    /// <summary>Gets or sets the legacy cleanup flag. Accepted for compatibility; source people are never deleted.</summary>
    public bool DeleteEmptySource { get; set; }

    /// <summary>Gets or sets a value indicating whether to save a persistent merge remap rule.</summary>
    public bool SaveMappingRule { get; set; }
}

/// <summary>
/// API controller for PersonGuard diagnostics, repairs, and actor merging.
/// </summary>
[ApiController]
[Route("PersonGuard")]
[Authorize(Policy = Policies.RequiresElevation)]
[Produces(MediaTypeNames.Application.Json)]
public class PersonGuardController : ControllerBase
{
    private readonly PersonGuardEngine _engine;

    /// <summary>
    /// Initializes a new instance of the <see cref="PersonGuardController"/> class.
    /// </summary>
    public PersonGuardController(PersonGuardEngine engine)
    {
        _engine = engine;
    }

    /// <summary>
    /// Scans all Persons for substantial name/folder mismatches.
    /// </summary>
    [HttpGet("Scan")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<List<PersonMismatchDto>> Scan(CancellationToken cancellationToken)
    {
        return Ok(_engine.ScanMismatches(cancellationToken));
    }

    /// <summary>
    /// Scans media items for actor names missing a corresponding Person entity.
    /// </summary>
    [HttpGet("ScanUnlinked")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<List<UnlinkedActorDto>> ScanUnlinked(CancellationToken cancellationToken)
    {
        return Ok(_engine.ScanUnlinkedActors(cancellationToken));
    }

    /// <summary>
    /// Repairs a single mismatched Person.
    /// </summary>
    [HttpPost("Repair")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<RepairPersonResultDto>> Repair(
        [FromBody] RepairPersonRequest request,
        CancellationToken cancellationToken)
    {
        var result = await _engine.RepairPersonAsync(request.PersonId, request.TargetName, cancellationToken)
            .ConfigureAwait(false);

        return result.Status switch
        {
            nameof(RepairStatus.NotFound) => NotFound(result),
            nameof(RepairStatus.Conflict) => Conflict(result),
            _ => Ok(result)
        };
    }

    /// <summary>
    /// Repairs mismatched Persons (protected-only by default, explicit Items, or explicit PersonIds).
    /// </summary>
    [HttpPost("RepairAll")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<RepairAllResultDto>> RepairAll(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RepairAllRequest? request,
        CancellationToken cancellationToken)
    {
        var items = request?.Items?
            .Select(i => new RepairTargetItem { PersonId = i.PersonId, TargetName = i.TargetName })
            .ToList();

        var result = await _engine.RepairAllAsync(
            request?.IncludeUnprotected ?? false,
            request?.PersonIds,
            items,
            cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    /// <summary>
    /// Previews affected media items for an actor merge/replace operation.
    /// </summary>
    [HttpGet("MergePreview")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<MergePreviewDto> MergePreview(
        [FromQuery, Required] string sourceName,
        [FromQuery, Required] string targetName)
    {
        if (!TryValidateDistinctNames(sourceName, targetName, out var error))
        {
            return BadRequest(new { message = error });
        }

        return Ok(_engine.PreviewMerge(sourceName, targetName));
    }

    /// <summary>
    /// Executes an actor merge/replace operation across media items.
    /// </summary>
    [HttpPost("Merge")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<MergeResultDto>> Merge(
        [FromBody] MergeActorRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryValidateDistinctNames(request.SourceName, request.TargetName, out var error))
        {
            return BadRequest(new { message = error });
        }

        var result = await _engine.ExecuteMergeAsync(
            request.SourceName,
            request.TargetName,
            request.DeleteEmptySource,
            request.SaveMappingRule,
            cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    private static bool TryValidateDistinctNames(string? sourceName, string? targetName, out string error)
    {
        if (string.IsNullOrWhiteSpace(sourceName) || string.IsNullOrWhiteSpace(targetName))
        {
            error = "Source and target names cannot be empty.";
            return false;
        }

        var normSource = sourceName.Trim().Normalize(NormalizationForm.FormC);
        var normTarget = targetName.Trim().Normalize(NormalizationForm.FormC);

        if (string.Equals(normSource, normTarget, StringComparison.OrdinalIgnoreCase))
        {
            error = "Source and target names cannot be identical.";
            return false;
        }

        error = string.Empty;
        return true;
    }
}
