using API.Features.Common.Helpers;
using API.Features.Manifest.Validators;
using API.Features.Storage.Helpers;
using API.Helpers;
using API.Infrastructure.Helpers;
using API.Infrastructure.Requests;
using API.Settings;
using Core;
using Core.Helpers;
using Core.Settings;
using IIIF.Serialisation;
using MediatR;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Models.API.General;
using Models.API.Manifest;
using Models.API.Manifest.Pipelines;
using Models.Database.Collections;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Repository;
using Repository.Helpers;
using Repository.Paths;
using Services.Manifests.AWS;
using Services.Manifests.Settings;
using DbManifest = Models.Database.Collections.Manifest;

namespace API.Features.Manifest.Requests;

/// <summary>
/// Rebuilds a Manifest from its stored original payload, optionally replacing that payload's "pipeline" property
/// </summary>
public class ReprocessManifest(
    int customerId,
    string manifestId,
    StringValues etag,
    string rawRequestBody) : IRequest<PresentationResult>
{
    public int CustomerId { get; } = customerId;
    public string ManifestId { get; } = manifestId;
    public string? Etag { get; } = etag.ToString();

    /// <summary>
    /// Request body - empty, or a JSON object whose "pipeline" property (if present) replaces the stored one. Any
    /// other property is ignored
    /// </summary>
    public string RawRequestBody { get; } = rawRequestBody;
}

public class ReprocessManifestHandler(
    PresentationContext dbContext,
    IManifestStorageManager manifestStorageManager,
    IManifestWrite manifestService,
    IOptionsMonitor<BehaviourSettings> behaviourOptions,
    IOptions<ServicesSettings> servicesOptions,
    IOptions<ApiSettings> apiOptions,
    ILogger<ReprocessManifestHandler> logger) : IRequestHandler<ReprocessManifest, PresentationResult>
{
    public async Task<PresentationResult> Handle(ReprocessManifest request, CancellationToken cancellationToken)
    {
        var (bodyError, pipelineOverride) = ParsePipelineOverride(request.RawRequestBody);
        if (bodyError != null) return bodyError;

        var dbManifest = await dbContext.RetrieveManifestAsync(request.ManifestId, withCanvasPaintings: true,
            withBatches: true, withPipelineJobs: true, cancellationToken: cancellationToken);
        if (dbManifest == null) return UpsertErrorHelper.ManifestNotFound();

        // The manifest has no ETag until background work completes, so it can't be reprocessed until then
        if (dbManifest.HasFurtherWork()) return UpsertErrorHelper.ManifestCurrentlyIngesting();

        if (!EtagComparer.IsMatch(dbManifest.Etag, request.Etag)) return UpsertErrorHelper.EtagNonMatching();

        var (payloadError, presentationManifest) = await GetPayload(dbManifest, cancellationToken);
        if (payloadError != null) return payloadError;

        // Without a "pipeline" override the payload is reprocessed with its stored pipeline
        if (pipelineOverride.HasPipeline) presentationManifest!.Pipeline = pipelineOverride.Pipeline;

        // Location comes from the manifest's current position, as a parent may have been renamed or moved since the
        // payload was stored
        presentationManifest!.PublicId = null;
        presentationManifest.Parent = null;
        presentationManifest.Slug = null;

        var validator = new PresentationManifestValidator(servicesOptions, apiOptions, isFlatRequest: false);
        var validationError = await UpsertErrorHelper.ValidateAsync(validator, presentationManifest, cancellationToken);
        if (validationError != null) return validationError;

        var fullPath = await ManifestRetrieval.RetrieveFullPathForManifest(dbManifest, dbContext, cancellationToken);
        var (parentPath, slug) = PathParser.SplitParentPathAndSlug(fullPath);

        var upsertRequest = new UpsertManifestRequest(
            request.ManifestId,
            request.Etag,
            request.CustomerId,
            presentationManifest,
            presentationManifest.AsJson(),
            createSpace: false,
            new ResolvedLocation(parentPath, slug));

        return await manifestService.Upsert(upsertRequest, cancellationToken);
    }

    /// <summary>
    /// Reads the "pipeline" property of the request body
    /// </summary>
    private (PresentationResult? error, PipelineOverride pipelineOverride) ParsePipelineOverride(
        string rawRequestBody)
    {
        if (string.IsNullOrWhiteSpace(rawRequestBody)) return (null, PipelineOverride.None);

        try
        {
            if (JToken.Parse(rawRequestBody) is not JObject body)
            {
                return (UpsertErrorHelper.CannotDeserialize("request body"), PipelineOverride.None);
            }

            var hasPipeline = body.TryGetPipeline(out var pipeline);
            return (null, new PipelineOverride(hasPipeline, pipeline));
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "Could not parse reprocess request body");
            return (UpsertErrorHelper.CannotDeserialize("request body"), PipelineOverride.None);
        }
    }

    /// <summary>
    /// Gets the payload to reprocess - the stored original payload or, for an items-only manifest that has never run
    /// a pipeline, the saved manifest with the DB-held "tags" and "behavior" restored
    /// </summary>
    private async Task<(PresentationResult? error, PresentationManifest? payload)> GetPayload(DbManifest dbManifest,
        CancellationToken cancellationToken)
    {
        var original = await manifestStorageManager.ReadOriginalPayload(dbManifest, cancellationToken);
        if (original != null) return (null, original);

        // With no original, the saved manifest is only the payload if nothing was merged into it - no assets or
        // adjuncts from the DLCS, and no pipeline outputs
        if (!dbManifest.IsItemsOnly() || !dbManifest.PipelineJobs.IsNullOrEmpty())
        {
            if (!behaviourOptions.CurrentValue.ShouldHaveStoredOriginal(dbManifest.Created))
            {
                return (UpsertErrorHelper.NoStoredPayload(
                    "The manifest was created before original payloads were stored, so cannot be reprocessed. Re-send the full payload with a PUT instead"),
                    null);
            }

            logger.LogWarning("Manifest {ManifestId} has DLCS-managed content but no stored original payload",
                dbManifest.Id);
            return (UpsertErrorHelper.NoStoredPayload(
                "No original payload is stored for the manifest, so it cannot be reprocessed. Re-send the full payload with a PUT instead"),
                null);
        }

        var savedManifest = await manifestStorageManager.ReadSavedManifest(dbManifest, cancellationToken);
        if (savedManifest == null)
        {
            logger.LogError("Unable to read manifest {ManifestId} from storage for reprocessing", dbManifest.Id);
            return (PresentationResult.Failure("Unable to read manifest from storage",
                ModifyCollectionType.Unknown, WriteResult.Error), null);
        }

        RestoreDatabaseFields(savedManifest, dbManifest);
        return (null, savedManifest);
    }

    /// <summary>
    /// Adds the "tags" and "behavior" held in the DB to the saved manifest - the saved manifest has no "tags" and its
    /// "behavior" excludes presentation behaviors, so without these reprocessing would clear them
    /// </summary>
    private static void RestoreDatabaseFields(PresentationManifest savedManifest, DbManifest dbManifest)
    {
        savedManifest.Tags = dbManifest.Tags?.ToList().NullIfEmpty();
        savedManifest.Behavior = (savedManifest.Behavior ?? []).Union(dbManifest.Behavior).ToList().NullIfEmpty();
    }

    /// <summary>
    /// The "pipeline" of a reprocess request body
    /// </summary>
    /// <param name="HasPipeline">
    /// Whether the body has a "pipeline" property - if not, the stored pipeline is kept
    /// </param>
    /// <param name="Pipeline">The pipelines to replace the stored ones with - null removes the stored pipeline</param>
    private record PipelineOverride(bool HasPipeline, List<PipelineItem>? Pipeline)
    {
        public static readonly PipelineOverride None = new(false, null);
    }
}
