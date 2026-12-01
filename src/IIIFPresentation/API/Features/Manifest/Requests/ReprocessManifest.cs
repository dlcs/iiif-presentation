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
    private const string PipelineProperty = "pipeline";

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

        var (payloadError, payload) = await GetPayload(dbManifest, cancellationToken);
        if (payloadError != null) return payloadError;

        // Without a "pipeline" override the payload is reprocessed exactly as stored
        var rawRequestBody = pipelineOverride == null ? payload! : ReplacePipeline(payload!, pipelineOverride);

        var deserialized = await rawRequestBody.TryDeserializePresentation<PresentationManifest>(logger);
        if (deserialized.Error) return UpsertErrorHelper.CannotDeserialize(nameof(Manifest));
        var presentationManifest = deserialized.ConvertedIIIF!;

        // An explicitly requested pipeline must be one we can run, rather than being silently dropped
        if (pipelineOverride != null && presentationManifest.Pipeline?.Any(p => !p.IsKnownPipeline()) == true)
        {
            return UpsertErrorHelper.UnknownPipeline();
        }

        // The payload may have been sent to a hierarchical URL and so not contain "parent" or "slug"
        var validator = new PresentationManifestValidator(servicesOptions, apiOptions, isFlatRequest: false);
        var validationError = await UpsertErrorHelper.ValidateAsync(validator, presentationManifest, cancellationToken);
        if (validationError != null) return validationError;

        // Location comes from the manifest's current position rather than the payload
        var fullPath = await ManifestRetrieval.RetrieveFullPathForManifest(dbManifest, dbContext, cancellationToken);
        var (parentPath, slug) = PathParser.SplitParentPathAndSlug(fullPath);

        var upsertRequest = new UpsertManifestRequest(
            request.ManifestId,
            request.Etag,
            request.CustomerId,
            presentationManifest.RemoveInvalidPipelines(),
            rawRequestBody,
            createSpace: false,
            new ResolvedLocation(parentPath, slug));

        return await manifestService.Upsert(upsertRequest, cancellationToken);
    }

    /// <summary>
    /// Reads the "pipeline" property from the request body. The returned token is null if the body has no
    /// "pipeline" property, or a JSON null token if the stored pipeline is to be removed
    /// </summary>
    private (PresentationResult? error, JToken? pipeline) ParsePipelineOverride(string rawRequestBody)
    {
        if (string.IsNullOrWhiteSpace(rawRequestBody)) return (null, null);

        try
        {
            var body = ParseJson<JToken>(rawRequestBody);
            if (body is not JObject bodyObject) return (UpsertErrorHelper.CannotDeserialize("request body"), null);

            return (null, bodyObject.TryGetValue(PipelineProperty, out var pipeline) ? pipeline : null);
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "Could not parse reprocess request body");
            return (UpsertErrorHelper.CannotDeserialize("request body"), null);
        }
    }

    /// <summary>
    /// Gets the payload to reprocess - the stored original payload, or for an items-only manifest with no stored
    /// original, the stored manifest JSON with the DB-held "tags" and "behavior" restored
    /// </summary>
    private async Task<(PresentationResult? error, string? payload)> GetPayload(DbManifest dbManifest,
        CancellationToken cancellationToken)
    {
        if (!behaviourOptions.CurrentValue.ShouldHaveStoredOriginal(dbManifest.Created))
        {
            return (UpsertErrorHelper.NoStoredPayload(
                "The manifest was created before original payloads were stored, so cannot be reprocessed. Re-send the full payload with a PUT instead"),
                null);
        }

        var original = await manifestStorageManager.ReadOriginalPayload(dbManifest, cancellationToken);
        if (original != null) return (null, original);

        // An original is only stored when the saved manifest differs from it, which isn't the case for an
        // items-only manifest
        if (!dbManifest.IsItemsOnly())
        {
            logger.LogWarning("Manifest {ManifestId} has DLCS-managed content but no stored original payload",
                dbManifest.Id);
            return (UpsertErrorHelper.NoStoredPayload(
                "No original payload is stored for the manifest, so it cannot be reprocessed. Re-send the full payload with a PUT instead"),
                null);
        }

        var manifestJson = await manifestStorageManager.ReadManifestJson(dbManifest, cancellationToken);
        if (manifestJson == null)
        {
            logger.LogError("Unable to read manifest {ManifestId} from storage for reprocessing", dbManifest.Id);
            return (PresentationResult.Failure("Unable to read manifest from storage",
                ModifyCollectionType.Unknown, WriteResult.Error), null);
        }

        var payload = ParseJson<JObject>(manifestJson);
        RestoreDatabaseFields(payload, dbManifest);
        return (null, payload.ToString(Formatting.None));
    }

    /// <summary>
    /// Adds, replaces or (for a JSON null) removes the "pipeline" property of the payload
    /// </summary>
    private static string ReplacePipeline(string payload, JToken pipeline)
    {
        var payloadObject = ParseJson<JObject>(payload);
        if (pipeline.Type == JTokenType.Null)
        {
            payloadObject.Remove(PipelineProperty);
        }
        else
        {
            payloadObject[PipelineProperty] = pipeline;
        }

        return payloadObject.ToString(Formatting.None);
    }

    // Date-like strings are left as strings so they're written back exactly as provided
    private static T ParseJson<T>(string json) where T : JToken =>
        JsonConvert.DeserializeObject<T>(json, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None })
        ?? throw new JsonReaderException("JSON was empty");

    /// <summary>
    /// Adds the "tags" and "behavior" held in the DB to the stored manifest JSON - the stored manifest has no "tags"
    /// and its "behavior" excludes presentation behaviors, so without these reprocessing would clear them
    /// </summary>
    private static void RestoreDatabaseFields(JObject payload, DbManifest dbManifest)
    {
        if (!dbManifest.Tags.IsNullOrEmpty()) payload["tags"] = new JArray(dbManifest.Tags);

        var storedBehavior = payload["behavior"]?.ToObject<List<string>>() ?? [];
        var behavior = storedBehavior.Union(dbManifest.Behavior).ToList();
        if (behavior.Count > 0) payload["behavior"] = new JArray(behavior);
    }
}
