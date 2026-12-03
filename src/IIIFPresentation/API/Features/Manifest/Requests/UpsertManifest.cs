using API.Features.Common.Helpers;
using API.Helpers;
using API.Infrastructure.Requests;
using MediatR;
using Microsoft.Extensions.Primitives;
using Models.API.Manifest;
using Models.API.Manifest.Pipelines;

namespace API.Features.Manifest.Requests;

/// <summary>
/// Upsert Manifest in DB and upload provided JSON to S3
/// </summary>
public class UpsertManifest(
    int customerId,
    string manifestId,
    StringValues etag,
    PresentationManifest presentationManifest,
    string rawRequestBody,
    bool createSpace) : IRequest<PresentationResult>
{
    public int CustomerId { get; } = customerId;
    public string ManifestId { get; } = manifestId;
    public string? Etag { get; } = etag.ToString();
    public PresentationManifest PresentationManifest { get; } = presentationManifest;
    public string RawRequestBody { get; } = rawRequestBody;
    public bool CreateSpace { get; } = createSpace;
}

public class UpsertManifestHandler(IManifestWrite manifestService, IRequestIdResolver requestIdResolver)
    : IRequestHandler<UpsertManifest, PresentationResult>
{
    public async Task<PresentationResult> Handle(UpsertManifest request, CancellationToken cancellationToken)
    {
        var (error, resolvedId) = requestIdResolver.ResolveAndValidate(request.CustomerId,
            request.PresentationManifest.Id, request.ManifestId);
        if (error != null) return error;

        if (request.PresentationManifest.HasUnknownPipeline()) return UpsertErrorHelper.UnknownPipeline();

        var upsertRequest = new UpsertManifestRequest(
            request.ManifestId,
            request.Etag,
            request.CustomerId,
            request.PresentationManifest,
            request.RawRequestBody,
            request.CreateSpace,
            resolvedId.ToLocation());

        return await manifestService.Upsert(upsertRequest, cancellationToken);
    }
}
