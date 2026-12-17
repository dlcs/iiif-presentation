using System.Net;
using Amazon.S3;
using API.Tests.Integration.Infrastructure;
using Core.Helpers;
using Core.Response;
using DLCS.API;
using FakeItEasy;
using IIIF.Presentation.V3;
using IIIF.Presentation.V3.Annotation;
using IIIF.Presentation.V3.Content;
using IIIF.Presentation.V3.Strings;
using IIIF.Serialisation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Models.API.General;
using Models.API.Manifest;
using Models.API.Manifest.Pipelines;
using Models.Database.General;
using Models.DLCS;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Repository;
using Services.TextServices;
using Test.Helpers;
using Test.Helpers.Helpers;
using Test.Helpers.Integration;
using DbCanvasPainting = Models.Database.CanvasPainting;
using DbManifest = Models.Database.Collections.Manifest;

namespace API.Tests.Integration;

[Trait("Category", "Integration")]
[Collection(CollectionDefinitions.StorageCollection.CollectionName)]
public class ReprocessManifestTests : IClassFixture<PresentationAppFactory<Program>>
{
    private readonly HttpClient httpClient;
    private readonly PresentationContext dbContext;
    private readonly IAmazonS3 amazonS3;
    private static readonly IDlcsApiClient DLCSApiClient = A.Fake<IDlcsApiClient>();
    private static readonly IDlcsOrchestratorClient DLCSOrchestratorClient = A.Fake<IDlcsOrchestratorClient>();
    private static readonly ITextBuilderClient TextServicesClient = A.Fake<ITextBuilderClient>();
    private const int Customer = 1;

    // Manifests created before this date are treated as created before original payloads were stored
    private static readonly DateTime StoresPayloadsSince = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public ReprocessManifestTests(StorageFixture storageFixture, PresentationAppFactory<Program> factory)
    {
        dbContext = storageFixture.DbFixture.DbContext;
        amazonS3 = storageFixture.LocalStackFixture.AWSS3ClientFactory();
        A.CallTo(() => TextServicesClient.UpsertJob(A<DbManifest>._, A<PipelineJob>._, A<CancellationToken>._))
            .Returns(true);

        httpClient = factory.ConfigureBasicIntegrationTestHttpClient(storageFixture.DbFixture,
            appFactory => appFactory
                .WithLocalStack(storageFixture.LocalStackFixture)
                .WithConfigValue("StoresPayloadsSince", StoresPayloadsSince.ToString("O")),
            services => services.AddSingleton(DLCSApiClient).AddSingleton(DLCSOrchestratorClient)
                .AddSingleton(TextServicesClient));

        storageFixture.DbFixture.CleanUp();
    }

    [Fact]
    public async Task Reprocess_Unauthorized_IfNoAuthTokenProvided()
    {
        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Post, $"{Customer}/manifests/any/reprocess");

        var response = await httpClient.SendAsync(requestMessage);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Reprocess_NotFound_IfManifestDoesNotExist()
    {
        var requestMessage = HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Post,
            $"{Customer}/manifests/{TestIdentifiers.Id()}/reprocess", Guid.NewGuid());

        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Reprocess_PreconditionFailed_IfEtagNotProvided()
    {
        var dbManifest = (await dbContext.Manifests.AddTestManifest()).Entity;
        await dbContext.SaveChangesAsync();

        var requestMessage = HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Post,
            $"{Customer}/manifests/{dbManifest.Id}/reprocess");

        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        response.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        var error = await response.ReadAsPresentationResponseAsync<Error>();
        error!.ErrorTypeUri.Should().Be("http://localhost/errors/ModifyCollectionType/ETagNotMatched");
    }

    [Fact]
    public async Task Reprocess_PreconditionFailed_IfEtagIncorrect()
    {
        var dbManifest = (await dbContext.Manifests.AddTestManifest()).Entity;
        await dbContext.SaveChangesAsync();

        var requestMessage = HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Post,
            $"{Customer}/manifests/{dbManifest.Id}/reprocess", Guid.NewGuid());

        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        response.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
    }

    [Fact]
    public async Task Reprocess_Conflict_IfManifestCreatedBeforeOriginalPayloadsStored_AndNotItemsOnly()
    {
        var id = TestIdentifiers.Id();
        var dbManifest = (await dbContext.Manifests.AddTestManifest(id: id,
            createdDate: StoresPayloadsSince.AddYears(-1), canvasPaintings:
            [
                new DbCanvasPainting
                {
                    Id = $"cp_{id}",
                    CanvasOrder = 0,
                    AssetId = TestIdentifiers.AssetId(id),
                    CustomerId = Customer,
                }
            ])).Entity;
        await dbContext.SaveChangesAsync();

        var response = await Reprocess(dbManifest.Id, dbContext.GetETag(dbManifest));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var error = await response.ReadAsPresentationResponseAsync<Error>();
        error!.ErrorTypeUri.Should().Be("http://localhost/errors/ModifyCollectionType/NoStoredPayload");
        error.Detail.Should().Contain("created before original payloads were stored");
    }

    [Fact]
    public async Task Reprocess_ItemsOnly_CreatedBeforeOriginalPayloadsStored_RebuildsFromStoredManifest()
    {
        var id = TestIdentifiers.Id();
        var dbManifest = (await dbContext.Manifests.AddTestManifest(id: id,
            createdDate: StoresPayloadsSince.AddYears(-1))).Entity;
        await dbContext.SaveChangesAsync();
        await PutManifestJson(id, new Manifest { Label = new LanguageMap("en", "stored") }.AsJson());

        var response = await Reprocess(id, dbContext.GetETag(dbManifest));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();
        responseManifest!.Label.Should().BeEquivalentTo(new LanguageMap("en", "stored"));
    }

    [Fact]
    public async Task Reprocess_ItemsOnly_NoStoredOriginal_WithPreviousPipelineJob_RebuildsFromStoredManifest()
    {
        // Arrange - pipeline jobs are kept after the pipeline is removed from the manifest
        var id = TestIdentifiers.Id();
        var dbManifest = (await dbContext.Manifests.AddTestManifest(id: id)
            .WithTestPipelineJob(PipelineJobStatus.Completed, finished: DateTime.UtcNow)).Entity;
        await dbContext.SaveChangesAsync();
        await PutManifestJson(id, new Manifest { Label = new LanguageMap("en", "stored") }.AsJson());

        var response = await Reprocess(id, dbContext.GetETag(dbManifest));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();
        responseManifest!.Label.Should().BeEquivalentTo(new LanguageMap("en", "stored"));
    }

    [Fact]
    public async Task Reprocess_Conflict_IfNoStoredOriginal_AndManifestHasPaintedResources()
    {
        var id = TestIdentifiers.Id();
        var dbManifest = (await dbContext.Manifests.AddTestManifest(id: id, canvasPaintings:
        [
            new DbCanvasPainting
            {
                Id = $"cp_{id}",
                CanvasOrder = 0,
                AssetId = TestIdentifiers.AssetId(id),
                CustomerId = Customer,
            }
        ])).Entity;
        await dbContext.SaveChangesAsync();
        await PutManifestJson(id, new Manifest { Label = new LanguageMap("en", "stored") }.AsJson());

        var response = await Reprocess(id, dbContext.GetETag(dbManifest));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var error = await response.ReadAsPresentationResponseAsync<Error>();
        error!.ErrorTypeUri.Should().Be("http://localhost/errors/ModifyCollectionType/NoStoredPayload");
        error.Detail.Should().Contain("No original payload is stored");
    }

    [Fact]
    public async Task Reprocess_ItemsOnly_NoStoredOriginal_WithPreviousAdjunctBatch_RebuildsFromStoredManifest()
    {
        // Arrange - adjunct batches are kept after the adjuncts are removed from the manifest
        var id = TestIdentifiers.Id();
        var dbManifest = (await dbContext.Manifests.AddTestManifest(id: id)).Entity;
        await dbContext.Batches.AddTestBatch(TestIdentifiers.BatchId(), dbManifest, DeliverableType.Adjunct,
            BatchStatus.Completed);
        await dbContext.SaveChangesAsync();
        await PutManifestJson(id, new Manifest { Label = new LanguageMap("en", "stored") }.AsJson());

        var response = await Reprocess(id, dbContext.GetETag(dbManifest));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();
        responseManifest!.Label.Should().BeEquivalentTo(new LanguageMap("en", "stored"));
    }

    [Fact]
    public async Task Reprocess_KeepsCanvasIds_WhenStoredOriginalPaintedResourcesHaveNoCanvasId()
    {
        // Arrange - canvasId was minted when the original (with no canvasId) was first processed
        var id = TestIdentifiers.Id();
        var assetId = TestIdentifiers.AssetId(id);
        var canvasId = $"cp_{id}";
        var dbManifest = (await dbContext.Manifests.AddTestManifest(id: id, canvasPaintings:
        [
            new DbCanvasPainting
            {
                Id = canvasId,
                CanvasOrder = 0,
                AssetId = assetId,
                CustomerId = Customer,
            }
        ])).Entity;
        await dbContext.SaveChangesAsync();

        var original = JObject.Parse(dbManifest.ToPresentationManifest().AsJson());
        original["paintedResources"] = JArray.Parse(
            $$"""[ { "asset": { "id": "{{assetId.Asset}}", "space": {{assetId.Space}} } } ]""");
        await PutManifestJson(id, new Manifest { Label = new LanguageMap("en", "stored") }.AsJson());
        await PutManifestJson($"{id}/original", original.ToString());
        A.CallTo(() => DLCSOrchestratorClient.RetrieveAssetsForManifest(Customer, id, A<CancellationToken>._))
            .ReturnsLazily(() => ManifestTestCreator.New().WithCanvas(assetId, c => c.WithImage()).Build());

        // Act
        var response = await Reprocess(id, dbContext.GetETag(dbManifest));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var canvasPainting = await dbContext.CanvasPaintings.AsNoTracking().SingleAsync(cp => cp.ManifestId == id);
        canvasPainting.Id.Should().Be(canvasId, "reprocessing an unchanged payload keeps the canvasId");
    }

    [Fact]
    public async Task Reprocess_UsesStoredOriginal_InPreferenceToStoredManifest()
    {
        var id = TestIdentifiers.Id();
        var dbManifest = (await dbContext.Manifests.AddTestManifest(id: id)).Entity;
        await dbContext.SaveChangesAsync();

        var original = dbManifest.ToPresentationManifest(label: new LanguageMap("en", "original"));
        await PutManifestJson(id, new Manifest { Label = new LanguageMap("en", "stored") }.AsJson());
        await PutManifestJson($"{id}/original", original.AsJson());

        var response = await Reprocess(id, dbContext.GetETag(dbManifest));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();
        responseManifest!.Label.Should().BeEquivalentTo(new LanguageMap("en", "original"));
        responseManifest.Slug.Should().Be(dbManifest.Hierarchy!.Single().Slug);
    }

    [Fact]
    public async Task Reprocess_UsesCurrentLocation_IfStoredOriginalHasOutdatedPublicId()
    {
        // Arrange - the original was sent when the manifest was under a parent that has since been renamed
        var id = TestIdentifiers.Id();
        var dbManifest = (await dbContext.Manifests.AddTestManifest(id: id)).Entity;
        await dbContext.SaveChangesAsync();
        var slug = dbManifest.Hierarchy!.Single().Slug;

        var original = dbManifest.ToPresentationManifest(label: new LanguageMap("en", "original"));
        original.PublicId = $"http://localhost/{Customer}/renamed-parent/{slug}";
        await PutManifestJson(id, new Manifest { Label = new LanguageMap("en", "stored") }.AsJson());
        await PutManifestJson($"{id}/original", original.AsJson());

        // Act
        var response = await Reprocess(id, dbContext.GetETag(dbManifest));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();
        responseManifest!.Slug.Should().Be(slug);
        responseManifest.PublicId.Should().Be($"http://localhost/{Customer}/{slug}");
    }

    [Fact]
    public async Task Reprocess_KeepsPropertiesNotInModel()
    {
        // Arrange - stored original has a pipeline, so it's stored again (in staging) on reprocess
        var id = TestIdentifiers.Id();
        var dbManifest = (await dbContext.Manifests.AddTestManifest(id: id)).Entity;
        await dbContext.SaveChangesAsync();

        var original = JObject.Parse(dbManifest.ToPresentationManifest(label: new LanguageMap("en", "original"))
            .AsJson());
        original["navDate"] = "2020-01-01T00:00:00.000+01:00";
        original["extension"] = JObject.Parse("""{ "value": 1, "when": "2021-05-05T10:00:00Z" }""");
        original["pipeline"] = JArray.Parse("""[ { "name": "text", "config": { "action": "Index" } } ]""");
        await PutManifestJson(id, new Manifest { Label = new LanguageMap("en", "stored") }.AsJson());
        await PutManifestJson($"{id}/original", original.ToString());

        // Act
        var response = await Reprocess(id, dbContext.GetETag(dbManifest));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        // Dates are read as strings, so the assertions see them exactly as stored
        var stagedOriginal = JsonConvert.DeserializeObject<JObject>(
            await ReadS3($"staging/{Customer}/manifests/{id}/original"),
            new JsonSerializerSettings { DateParseHandling = DateParseHandling.None })!;
        stagedOriginal["navDate"]!.Value<string>().Should().Be("2020-01-01T00:00:00.000+01:00");
        stagedOriginal["extension"]!["value"]!.Value<int>().Should().Be(1);
        stagedOriginal["extension"]!["when"]!.Value<string>().Should().Be("2021-05-05T10:00:00Z");
    }

    [Fact]
    public async Task Reprocess_ItemsOnly_WithNoBody_RebuildsFromStoredManifest_KeepingTagsAndBehavior()
    {
        // Arrange - items-only manifests have no stored original, the saved manifest is used instead
        var created = await CreateManifest(new PresentationManifest
        {
            Parent = $"http://localhost/{Customer}/collections/{RootCollection.Id}",
            Slug = TestIdentifiers.Slug(),
            Label = new LanguageMap("en", "items only"),
            Tags = ["some", "tags"],
            Behavior = ["paged"],
            Items = [new Canvas { Id = "https://example.org/canvas/1" }]
        });
        var id = created.Id!.GetLastPathElement();
        var etag = await GetETag(id);

        // Act
        var response = await Reprocess(id, etag);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();
        responseManifest!.Label.Should().BeEquivalentTo(new LanguageMap("en", "items only"));
        responseManifest.Tags.Should().Equal("some", "tags");
        responseManifest.Behavior.Should().Contain("paged");
        responseManifest.Items.Should().ContainSingle(c => c.Id == "https://example.org/canvas/1");

        var dbManifest = await dbContext.Manifests.AsNoTracking().SingleAsync(m => m.Id == id);
        dbManifest.Tags.Should().Equal("some", "tags");
        dbManifest.Behavior.Should().Contain("paged");
        dbManifest.Etag.Should().NotBe(etag!.Value, "reprocessing updates the manifest");
    }

    [Fact]
    public async Task Reprocess_ItemsOnly_WithManagedAsset_RebuildsFromStoredManifest()
    {
        // Arrange - an "items" only payload referencing a Protagonist image is recognised as a managed asset, but
        // the payload is saved as-is so there's no stored original
        const int space = 5;
        var assetId = TestIdentifiers.Id();
        var canvasId = $"https://example.org/canvases/{assetId}";
        A.CallTo(() => DLCSApiClient.GetCustomerImages(Customer,
                A<IList<string>>.That.Matches(l => l.Contains($"{Customer}/{space}/{assetId}")),
                A<CancellationToken>._))
            .ReturnsLazily(() => [JObject.Parse($$"""{"id": "{{assetId}}", "space": {{space}} }""")]);

        var created = await CreateManifest(new PresentationManifest
        {
            Parent = $"http://localhost/{Customer}/collections/{RootCollection.Id}",
            Slug = TestIdentifiers.Slug(),
            Items =
            [
                new Canvas
                {
                    Id = canvasId,
                    Items =
                    [
                        new AnnotationPage
                        {
                            Items =
                            [
                                new PaintingAnnotation
                                {
                                    Body = new Image
                                    {
                                        Id = $"https://localhost:6010/iiif-img/{Customer}/{space}/{assetId}/full/max/0/default.jpg",
                                    }
                                }
                            ]
                        }
                    ]
                }
            ]
        }, HttpStatusCode.OK, HttpStatusCode.Created);
        var id = created.Id!.GetLastPathElement();

        var expectedAssetId = new AssetId(Customer, space, assetId);
        var dbManifest = await dbContext.Manifests.Include(m => m.CanvasPaintings).AsNoTracking()
            .SingleAsync(m => m.Id == id);
        dbManifest.CanvasPaintings.Should().ContainSingle(cp =>
            cp.AssetId == expectedAssetId && cp.CanvasOriginalId == new Uri(canvasId),
            "precondition: items-only canvas painting with a managed asset");
        (await S3KeyExists($"{Customer}/manifests/{id}/original")).Should()
            .BeFalse("precondition: no original stored for an items-only payload");

        // Act
        var response = await Reprocess(id, await GetETag(id));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();
        responseManifest!.Items.Should().ContainSingle(c => c.Id == canvasId);

        var reprocessed = await dbContext.Manifests.Include(m => m.CanvasPaintings).AsNoTracking()
            .SingleAsync(m => m.Id == id);
        reprocessed.CanvasPaintings.Should().ContainSingle(cp =>
            cp.AssetId == expectedAssetId && cp.CanvasOriginalId == new Uri(canvasId));
    }

    [Fact]
    public async Task Reprocess_ItemsOnly_WithPipeline_RunsPipeline_AndStoresPayloadWithPipeline()
    {
        // Arrange
        var created = await CreateManifest(new PresentationManifest
        {
            Parent = $"http://localhost/{Customer}/collections/{RootCollection.Id}",
            Slug = TestIdentifiers.Slug(),
            Tags = ["tagged"],
            Items = [new Canvas { Id = "https://example.org/canvas/1" }]
        });
        var id = created.Id!.GetLastPathElement();

        // Act
        var response = await Reprocess(id, await GetETag(id),
            """{ "pipeline": [ { "name": "text", "config": { "action": "Index" } } ] }""");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var stagedOriginal = JObject.Parse(await ReadS3($"staging/{Customer}/manifests/{id}/original"));
        stagedOriginal["pipeline"]![0]!["name"]!.Value<string>().Should().Be("text");
        stagedOriginal["pipeline"]![0]!["created"].Should().BeNull("a requested pipeline has no job yet");
        stagedOriginal["tags"]!.ToObject<List<string>>().Should().Equal("tagged");

        var dbManifest = await dbContext.Manifests.Include(m => m.PipelineJobs).AsNoTracking()
            .SingleAsync(m => m.Id == id);
        dbManifest.PipelineJobs.Should().ContainSingle();
        A.CallTo(() => TextServicesClient.UpsertJob(A<DbManifest>.That.Matches(m => m.Id == id),
            A<PipelineJob>._, A<CancellationToken>._)).MustHaveHappened();
    }

    [Fact]
    public async Task Reprocess_Conflict_IfManifestHasFurtherWork()
    {
        // Arrange - a pipeline leaves the manifest with further work until text-services completes
        var created = await CreateManifest(new PresentationManifest
        {
            Parent = $"http://localhost/{Customer}/collections/{RootCollection.Id}",
            Slug = TestIdentifiers.Slug(),
            Pipeline = [new PipelineItem { Name = "text", Config = new TextPipelineConfig { Action = "Index" } }]
        }, HttpStatusCode.Accepted);
        var id = created.Id!.GetLastPathElement();

        // Act
        var response = await Reprocess(id, await GetETag(id));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var error = await response.ReadAsPresentationResponseAsync<Error>();
        error!.ErrorTypeUri.Should().Be("http://localhost/errors/ModifyCollectionType/ManifestCurrentlyIngesting");
    }

    [Fact]
    public async Task Reprocess_WithNullPipeline_RemovesStoredPipeline_AndIgnoresOtherProperties()
    {
        // Arrange - stored original has a pipeline
        var id = TestIdentifiers.Id();
        var dbManifest = (await dbContext.Manifests.AddTestManifest(id: id)).Entity;
        await dbContext.SaveChangesAsync();

        var original = dbManifest.ToPresentationManifest(label: new LanguageMap("en", "original"));
        original.Pipeline = [new PipelineItem { Name = "text", Config = new TextPipelineConfig { Action = "Index" } }];
        await PutManifestJson(id, new Manifest { Label = new LanguageMap("en", "stored") }.AsJson());
        await PutManifestJson($"{id}/original", original.AsJson());

        // Act
        var response = await Reprocess(id, dbContext.GetETag(dbManifest),
            """{ "pipeline": null, "label": { "en": [ "ignored" ] } }""");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();
        responseManifest!.Label.Should().BeEquivalentTo(new LanguageMap("en", "original"));
        A.CallTo(() => TextServicesClient.UpsertJob(A<DbManifest>.That.Matches(m => m.Id == id),
            A<PipelineJob>._, A<CancellationToken>._)).MustNotHaveHappened();

        var savedPipelineJobs = await dbContext.PipelineJobs.AsNoTracking().CountAsync(j => j.ManifestId == id);
        savedPipelineJobs.Should().Be(0);
    }

    [Theory]
    [InlineData("flurb", "Index")] // unknown pipeline name
    [InlineData("text", "Process")] // known pipeline name, but unknown action
    public async Task Reprocess_BadRequest_IfPipelineUnknown(string name, string action)
    {
        var id = await CreateItemsOnlyManifest(suffix: $"{name}{action}");

        var response = await Reprocess(id, await GetETag(id),
            $$"""{ "pipeline": [ { "name": "{{name}}", "config": { "action": "{{action}}" } } ] }""");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await response.ReadAsPresentationResponseAsync<Error>();
        error!.ErrorTypeUri.Should().Be("http://localhost/errors/ModifyCollectionType/ValidationFailed");
    }

    [Fact]
    public async Task Reprocess_BadRequest_IfPipelineUnknown_BeforeManifestIsLookedUp()
    {
        var response = await Reprocess("does-not-exist", Guid.NewGuid(),
            """{ "pipeline": [ { "name": "flurb", "config": { "action": "Index" } } ] }""");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await response.ReadAsPresentationResponseAsync<Error>();
        error!.ErrorTypeUri.Should().Be("http://localhost/errors/ModifyCollectionType/ValidationFailed");
    }

    [Fact]
    public async Task Reprocess_BadRequest_IfPipelineConfigInvalid()
    {
        var id = await CreateItemsOnlyManifest();

        var response = await Reprocess(id, await GetETag(id),
            """{ "pipeline": [ { "name": "text", "config": { "action": "Index", "output": [ "Unknown" ] } } ] }""");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await response.ReadAsPresentationResponseAsync<Error>();
        error!.ErrorTypeUri.Should().Be("http://localhost/errors/ModifyCollectionType/ValidationFailed");
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("not json")]
    public async Task Reprocess_BadRequest_IfBodyNotJsonObject(string body)
    {
        var id = await CreateItemsOnlyManifest(suffix: body.Length.ToString());

        var response = await Reprocess(id, await GetETag(id), body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await response.ReadAsPresentationResponseAsync<Error>();
        error!.ErrorTypeUri.Should().Be("http://localhost/errors/ModifyCollectionType/CannotDeserialize");
    }

    private Task<HttpResponseMessage> Reprocess(string id, Guid? etag, string? body = null)
    {
        var path = $"{Customer}/manifests/{id}/reprocess";
        var requestMessage = body == null
            ? HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Post, path, etag)
            : HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Post, path, body, etag);
        return httpClient.AsCustomer().SendAsync(requestMessage);
    }

    private async Task<PresentationManifest> CreateManifest(PresentationManifest manifest,
        params HttpStatusCode[] expected)
    {
        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Post, $"{Customer}/manifests", manifest.AsJson());
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);
        response.StatusCode.Should().BeOneOf(expected.Length > 0 ? expected : [HttpStatusCode.Created]);
        return (await response.ReadAsPresentationResponseAsync<PresentationManifest>())!;
    }

    private async Task<string> CreateItemsOnlyManifest(string suffix = "",
        [System.Runtime.CompilerServices.CallerMemberName] string testMethod = "")
    {
        var created = await CreateManifest(new PresentationManifest
        {
            Parent = $"http://localhost/{Customer}/collections/{RootCollection.Id}",
            Slug = TestIdentifiers.IdWithSuffix(testMethod, suffix),
            Items = [new Canvas { Id = "https://example.org/canvas/1" }]
        });
        return created.Id!.GetLastPathElement();
    }

    private async Task<Guid?> GetETag(string id)
        => (await dbContext.Manifests.AsNoTracking().SingleAsync(m => m.Id == id)).Etag;

    private Task PutManifestJson(string keySuffix, string json)
        => amazonS3.PutObjectAsync(new()
        {
            BucketName = LocalStackFixture.StorageBucketName,
            Key = $"{Customer}/manifests/{keySuffix}",
            ContentBody = json
        });

    private async Task<bool> S3KeyExists(string key)
    {
        var listing = await amazonS3.ListObjectsV2Async(new()
        {
            BucketName = LocalStackFixture.StorageBucketName,
            Prefix = key
        });
        return listing.S3Objects?.Any(o => o.Key == key) == true;
    }

    private async Task<string> ReadS3(string key)
    {
        var s3Object = await amazonS3.GetObjectAsync(LocalStackFixture.StorageBucketName, key);
        return await new StreamReader(s3Object.ResponseStream).ReadToEndAsync();
    }
}
