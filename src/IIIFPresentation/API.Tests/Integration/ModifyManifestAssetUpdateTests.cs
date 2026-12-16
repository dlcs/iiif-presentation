using System.Net;
using Amazon.S3;
using API.Tests.Integration.Infrastructure;
using Core.Response;
using DLCS.API;
using DLCS.Exceptions;
using DLCS.Models;
using FakeItEasy;
using IIIF.Auth.V2;
using IIIF.Presentation;
using IIIF.Presentation.V3;
using IIIF.Presentation.V3.Annotation;
using IIIF.Presentation.V3.Content;
using IIIF.Presentation.V3.Strings;
using IIIF.Serialisation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Models.API.General;
using Models.API.Manifest;
using Models.Database.General;
using Models.DLCS;
using Newtonsoft.Json.Linq;
using Repository;
using Services.Manifests.Helpers;
using Test.Helpers;
using Test.Helpers.Helpers;
using Test.Helpers.Integration;
using Batch = DLCS.Models.Batch;
using CanvasPainting = Models.Database.CanvasPainting;

namespace API.Tests.Integration;

[Trait("Category", "Integration")]
[Collection(CollectionDefinitions.StorageCollection.CollectionName)]
public class ModifyManifestAssetUpdateTests : IClassFixture<PresentationAppFactory<Program>>
{
    private readonly HttpClient httpClient;
    private readonly PresentationContext dbContext;
    private const int Customer = 1;
    private const int NewlyCreatedSpace = 999;
    private readonly IAmazonS3 amazonS3;
    private static readonly IDlcsApiClient DLCSApiClient = A.Fake<IDlcsApiClient>();
    private static readonly IDlcsOrchestratorClient DLCSOrchestratorClient = A.Fake<IDlcsOrchestratorClient>();
    
    public ModifyManifestAssetUpdateTests(StorageFixture storageFixture, PresentationAppFactory<Program> factory)
    {
        dbContext = storageFixture.DbFixture.DbContext;
        amazonS3 = storageFixture.LocalStackFixture.AWSS3ClientFactory();
        
        // Always return Space 999 when call to create space
        A.CallTo(() => DLCSApiClient.CreateSpace(Customer, A<string>._, A<CancellationToken>._))
            .Returns(new Space { Id = NewlyCreatedSpace, Name = "test" });
        
        // Echo back "batch" value set in first Asset
        A.CallTo(() => DLCSApiClient.IngestDeliverables(Customer, A<List<JObject>>._, A<bool>._, A<CancellationToken>._))
            .ReturnsLazily(x => Task.FromResult(
                new List<Batch> { new ()
                {
                    ResourceId =  x.Arguments.Get<List<JObject>>("deliverables")!.First().GetValue("batch")!.ToString(), 
                    Submitted = DateTime.Now
                }}));
        
        A.CallTo(() => DLCSApiClient.GetCustomerImages(Customer, 
                A<ICollection<string>>._, A<CancellationToken>._))
            .ReturnsLazily(_ =>
                Task.FromResult<IList<JObject>>(new List<JObject>()));

        httpClient = factory.ConfigureBasicIntegrationTestHttpClient(storageFixture.DbFixture,
            appFactory => appFactory.WithLocalStack(storageFixture.LocalStackFixture),
            services => 
                services
                    .AddSingleton(DLCSApiClient)
                    .AddSingleton(DLCSOrchestratorClient));
        
        storageFixture.DbFixture.CleanUp();
    }
    
    [Fact]
    public async Task UpdateManifest_BadRequest_IfNoType()
    {
        // Arrange
        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/someId", """{"id":"hello"}""");
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
    
    [Fact]
    public async Task UpdateManifest_BadRequest_IfInvalidType()
    {
        // Arrange
        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/someId", """{"id":"hello","type":"Collection"}""");
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
    
    [Fact]
    public async Task UpdateManifest_AddSingleAsset_WhenNoneExist()
    {
        // Arrange
        var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();
        
        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, batchId: TestIdentifiers.BatchId(), ingested: true, 
            spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();
        
        A.CallTo(() => DLCSApiClient.GetCustomerImages(Customer,
                A<string>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            [
                JObject.Parse($"{{\"@id\": \"https://dlcs.test/customers/1/spaces/999/images/{assetId}\"}}")
            ]);


        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 {
                                    "canvasPainting":{
                                        "label": {
                                             "en": [
                                                 "canvas testing"
                                             ]
                                         }
                                    },
                                     "asset": {
                                         "id": "{{assetId}}",
                                         "batch": "{{batchId}}",
                                         "mediaType": "image/jpg"
                                     }
                                 }
                             ] 
                         }
                         """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();
        
        responseManifest.Ingesting.Should().BeEquivalentTo(new IngestingAssets
        {
            Total = 1,
            Errors = 0,
            Finished = 0
        });

        var dbManifest = dbContext.Manifests
            .Include(m => m.CanvasPaintings)
            .Include(m => m.Batches)
            .First(x => x.Id == id);
        
        dbManifest.CanvasPaintings.Should().HaveCount(1);
        dbManifest.CanvasPaintings!.First().Label!.First().Value[0].Should().Be("canvas testing");
        // space added using the DLCS space
        dbManifest.CanvasPaintings!.First().AssetId.ToString().Should()
            .Be($"{Customer}/{NewlyCreatedSpace}/{assetId}");
        dbManifest.Batches.Should().HaveCount(2);
        dbManifest.Batches!.Last().Status.Should().Be(BatchStatus.Ingesting);
        dbManifest.Batches!.Last().Id.Should().Be(batchId);
        
        var savedS3 =
            await amazonS3.GetObjectAsync(LocalStackFixture.StorageBucketName,
                $"staging/{Customer}/manifests/{dbManifest.Id}");
        var s3Manifest = savedS3.ResponseStream.FromJsonStream<Manifest>();
        s3Manifest.Id.Should().EndWith(dbManifest.Id);
        s3Manifest.Items.Should().HaveCount(1);
    }
    
    [Fact]
    public async Task UpdateManifest_CorrectlyUpdatesAssetRequests_RemovesSingleAsset()
    {
        // Arrange
        var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = "first",
                CanvasOrder = 1,
            },
            new()
            {
                Id = "second",
                CanvasOrder = 10,
            }
        };

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true);
        await dbContext.SaveChangesAsync();

        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 {
                                    "canvasPainting":{
                                        "label": {
                                             "en": [
                                                 "canvas testing"
                                             ]
                                         }
                                    },
                                     "asset": {
                                         "id": "{{assetId}}",
                                         "batch": "{{batchId}}",
                                         "mediaType": "image/jpg"
                                     }
                                 }
                             ] 
                         }
                         """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

        responseManifest!.Id.Should().NotBeNull();
        responseManifest.Modified.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(2));
        responseManifest.CreatedBy.Should().Be("Admin");
        responseManifest.Slug.Should().Be(slug);
        responseManifest.Parent.Should().Be($"http://localhost/1/collections/{RootCollection.Id}");

        var dbManifest = dbContext.Manifests
            .Include(m => m.CanvasPaintings)
            .Include(m => m.Batches)
            .First(x => x.Id == id);
        
        dbManifest.CanvasPaintings.Should().HaveCount(1);
        dbManifest.CanvasPaintings!.First().Label!.First().Value[0].Should().Be("canvas testing");
        // space added using the DLCS space
        dbManifest.CanvasPaintings!.First().AssetId.ToString().Should()
            .Be($"{Customer}/{NewlyCreatedSpace}/{assetId}");
        dbManifest.Batches.Should().HaveCount(2);
        dbManifest.Batches!.Last().Status.Should().Be(BatchStatus.Ingesting);
        dbManifest.Batches!.Last().Id.Should().Be(batchId);
        
        var savedS3 =
            await amazonS3.GetObjectAsync(LocalStackFixture.StorageBucketName,
                $"staging/{Customer}/manifests/{dbManifest.Id}");
        var s3Manifest = savedS3.ResponseStream.FromJsonStream<Manifest>();
        s3Manifest.Id.Should().EndWith(dbManifest.Id);
        s3Manifest.Items.Should().HaveCount(1);
    }
    
    [Fact]
     public async Task UpdateManifest_CorrectlyUpdatesAssetRequests_WhenMultipleAssets()
     {
         // Arrange
         var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();

         var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, batchId: TestIdentifiers.BatchId(),
             ingested: true);
         await dbContext.SaveChangesAsync();
         var batchId = TestIdentifiers.BatchId();
         
         var payload = $$"""
                          {
                              "type": "Manifest",
                              "slug": "{{slug}}",
                              "parent": "http://localhost/{{Customer}}/collections/root",
                              "paintedResources": [
                                  {
                                      "asset": {
                                          "id": "{{assetId}}-0",
                                          "batch": "{{batchId}}",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                      "asset": {
                                          "id": "{{assetId}}-1",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                      "asset": {
                                          "id": "{{assetId}}-2",
                                          "mediaType": "image/jpg"
                                      }
                                  }
                              ] 
                          }
                          """;
         
         var requestMessage =
             HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}", payload, dbContext.GetETag(testManifest));
         
         // Act
         var response = await httpClient.AsCustomer().SendAsync(requestMessage);

         // Assert
         response.StatusCode.Should().Be(HttpStatusCode.Accepted);
         var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

         responseManifest!.Id.Should().NotBeNull();
         
         var dbManifest = dbContext.Manifests
             .Include(m => m.CanvasPaintings)
             .Include(m => m.Batches)
             .First(x => x.Id == id);

         dbManifest.CanvasPaintings!.Should().HaveCount(3);
         var currentCanvasOrder = 0;
         dbManifest.Batches.Should().HaveCount(2);
         dbManifest.Batches!.OrderBy(x => x.Submitted).Last().Status.Should().Be(BatchStatus.Ingesting);
         dbManifest.Batches!.OrderBy(x => x.Submitted).Last().Id.Should().Be(batchId);
         
         foreach (var canvasPainting in dbManifest.CanvasPaintings!)
         {
             canvasPainting.CanvasOrder.Should().Be(currentCanvasOrder);
             canvasPainting.AssetId.ToString().Should()
                 .Be($"{Customer}/{NewlyCreatedSpace}/{assetId}-{currentCanvasOrder}");
             canvasPainting.Ingesting.Should().BeTrue();
             currentCanvasOrder++;
         }
     }
     
     [Fact]
     public async Task UpdateManifest_CorrectlyOrdersCanvasPaintings_WhenCanvasPaintingSetsOrder()
     {
         // Arrange
         var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();
        
         var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, batchId: TestIdentifiers.BatchId(), ingested: true);
         await dbContext.SaveChangesAsync();
         
         var batchId = TestIdentifiers.BatchId();
         var payload = $$"""
                          {
                              "type": "Manifest",
                              "slug": "{{slug}}",
                              "parent": "http://localhost/{{Customer}}/collections/root",
                              "paintedResources": [
                                  {
                                     "canvasPainting":{
                                         "label": {
                                              "en": [
                                                  "canvas testing"
                                              ]
                                          },
                                          "canvasLabel": {
                                              "en": [
                                                  "canvas testing"
                                              ]
                                          },
                                        "canvasOrder": 2
                                     },
                                      "asset": {
                                          "id": "{{assetId}}-0",
                                          "batch": "{{batchId}}",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 1
                                     },
                                      "asset": {
                                          "id": "{{assetId}}-1",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 0
                                     },
                                      "asset": {
                                          "id": "{{assetId}}-2",
                                          "mediaType": "image/jpg"
                                      }
                                  }
                              ] 
                          }
                          """;
         
         var requestMessage =
             HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}", payload, dbContext.GetETag(testManifest));
         
         // Act
         var response = await httpClient.AsCustomer().SendAsync(requestMessage);

         // Assert
         response.StatusCode.Should().Be(HttpStatusCode.Accepted);
         var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

         responseManifest!.Id.Should().NotBeNull();

         var orderedCanvasPaintings = await dbContext.CanvasPaintings
             .Where(cp => cp.ManifestId == id)
             .OrderBy(cp => cp.CanvasOrder)
             .ToListAsync();
         
         orderedCanvasPaintings.Should().HaveCount(3);

         orderedCanvasPaintings[0].CanvasOrder.Should().Be(0);
         orderedCanvasPaintings[0].AssetId.ToString().Should().Be($"{Customer}/{NewlyCreatedSpace}/{assetId}-2");
         
         orderedCanvasPaintings[1].CanvasOrder.Should().Be(1);
         orderedCanvasPaintings[1].AssetId.ToString().Should().Be($"{Customer}/{NewlyCreatedSpace}/{assetId}-1");
         
         orderedCanvasPaintings[2].CanvasOrder.Should().Be(2);
         orderedCanvasPaintings[2].CanvasLabel.Should().NotBeNull();
         orderedCanvasPaintings[2].Label.Should().NotBeNull();
         orderedCanvasPaintings[2].AssetId.ToString().Should().Be($"{Customer}/{NewlyCreatedSpace}/{assetId}-0");
     }
     
     [Fact]
     public async Task UpdateManifest_CorrectlySetsChoiceOrder_WhenCanvasPaintingSetsChoice()
     {
         // Arrange
         var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();
        
         var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, batchId: TestIdentifiers.BatchId(), ingested: true);
         await dbContext.SaveChangesAsync();
         var batchId = TestIdentifiers.BatchId();
         
         var payload = $$"""
                          {
                              "type": "Manifest",
                              "slug": "{{slug}}",
                              "parent": "http://localhost/{{Customer}}/collections/root",
                              "paintedResources": [
                                  {
                                     "canvasPainting":{
                                        "canvasOrder": 1,
                                        "choiceOrder": 1
                                     },
                                      "asset": {
                                          "id": "{{assetId}}-0",
                                          "batch": "{{batchId}}",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 1,
                                          "choiceOrder": 2
                                     },
                                      "asset": {
                                          "id": "{{assetId}}-1",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 0
                                     },
                                      "asset": {
                                          "id": "{{assetId}}-2",
                                          "mediaType": "image/jpg"
                                      }
                                  }
                              ] 
                          }
                          """;
         
         var requestMessage =
             HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}", payload, dbContext.GetETag(testManifest));
         
         // Act
         var response = await httpClient.AsCustomer().SendAsync(requestMessage);

         // Assert
         response.StatusCode.Should().Be(HttpStatusCode.Accepted);
         var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

         responseManifest!.Id.Should().NotBeNull();

         var orderedCanvasPaintings = await dbContext.CanvasPaintings
             .Where(cp => cp.ManifestId == id)
             .OrderBy(cp => cp.CanvasOrder)
             .ThenBy(cp => cp.ChoiceOrder)
             .ToListAsync();
         
         orderedCanvasPaintings.Should().HaveCount(3);
         
         orderedCanvasPaintings[0].CanvasOrder.Should().Be(0);
         orderedCanvasPaintings[0].AssetId.ToString().Should().Be($"{Customer}/{NewlyCreatedSpace}/{assetId}-2");
         
         orderedCanvasPaintings[1].CanvasOrder.Should().Be(1);
         orderedCanvasPaintings[1].AssetId.ToString().Should().Be($"{Customer}/{NewlyCreatedSpace}/{assetId}-0");
         orderedCanvasPaintings[1].ChoiceOrder.Should().Be(1);
         orderedCanvasPaintings[2].CanvasOrder.Should().Be(1);
         orderedCanvasPaintings[2].AssetId.ToString().Should().Be($"{Customer}/{NewlyCreatedSpace}/{assetId}-1");
         orderedCanvasPaintings[2].ChoiceOrder.Should().Be(2);

         orderedCanvasPaintings[1].Id.Should().Be(orderedCanvasPaintings[2].Id,
             "CanvasPaintings that share canvasOrder have same canvasId");
     }
     
    [Fact]
    public async Task UpdateManifest_ReturnsError_WhenErrorFromDlcs()
    {
        // Arrange
        var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();
        
        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, batchId: TestIdentifiers.BatchId(), ingested: true);
        await dbContext.SaveChangesAsync();
        
        A.CallTo(() => DLCSApiClient.IngestDeliverables(Customer,
            A<List<JObject>>.That.Matches(o => o.First().GetValue("id").ToString() == assetId),
            A<bool>._, A<CancellationToken>._)).Throws(new DlcsException("DLCS exception", HttpStatusCode.BadRequest));
        
        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                {
                                     "asset": {
                                         "id": "{{assetId}}",
                                         "mediaType": "image/jpg",
                                     }
                                 }
                             ] 
                         }
                         """;
        
        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}", payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);
        
        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var errorResponse = await response.ReadAsPresentationResponseAsync<Error>();
        errorResponse!.Detail.Should().Be("DLCS exception");
    }
    
    [Fact]
    public async Task UpdateManifest_CorrectlyUpdatesAssetRequests_WithSpaceFromAsset()
    {
        // Arrange
        var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();
        
        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, batchId: TestIdentifiers.BatchId(), ingested: true);
        await dbContext.SaveChangesAsync();
        
        var space = 18;
        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 {
                                     "asset": {
                                         "id": "{{assetId}}",
                                         "batch": "{{batchId}}",
                                         "mediaType": "image/jpg",
                                         "space": {{space}},
                                     }
                                 }
                             ] 
                         }
                         """;
        
        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}", payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var canvasPainting = await dbContext.CanvasPaintings.SingleAsync(cp => cp.ManifestId == id);
        canvasPainting.AssetId.Space.Should().Be(space, "Space comes from the Asset");
    }
    
    [Fact]
    public async Task UpdateManifest_CreatesNewCanvasId_WhenUpdatingAsset_CanvasIdNotSpecified()
    {
        // Arrange
        var (slug, id, assetId, canvasId) = TestIdentifiers.SlugResourceAssetCanvas();

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = canvasId,
                CanvasOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, assetId)
            }
        };

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();
        
        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 {
                                     "asset": {
                                         "id": "{{assetId}}",
                                         "mediaType": "image/jpg"
                                     }
                                 },
                                 {
                                     "asset": {
                                         "id": "{{assetId}}_2",
                                         "batch": "{{batchId}}",
                                         "mediaType": "image/jpg"
                                     }
                                 }
                             ] 
                         }
                         """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

        responseManifest!.Id.Should().NotBeNull();
        
        var canvasPainting = await dbContext.CanvasPaintings.FirstAsync(cp => cp.ManifestId == id);
        canvasPainting.Id.Should().NotBe(canvasId, "New canvasId minted as no id provided");

        responseManifest.PaintedResources.First().CanvasPainting.CanvasId.Should()
            .Be($"http://localhost/1/canvases/{canvasPainting.Id}");
    }

    [Fact]
    public async Task UpdateManifest_KeepsCanvasId_WhenSameAssetInSamePosition_CanvasIdNotSpecified()
    {
        // Arrange - re-sending an unchanged payload (e.g. GET then PUT, or reprocess) mustn't change canvas ids
        var (slug, id, assetId, canvasId) = TestIdentifiers.SlugResourceAssetCanvas();

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = canvasId,
                CanvasOrder = 0,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, assetId)
            }
        };

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();

        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 {
                                     "asset": {
                                         "id": "{{assetId}}",
                                         "mediaType": "image/jpg"
                                     }
                                 },
                                 {
                                     "asset": {
                                         "id": "{{assetId}}_2",
                                         "batch": "{{batchId}}",
                                         "mediaType": "image/jpg"
                                     }
                                 }
                             ]
                         }
                         """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));

        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var canvasPaintings = await dbContext.CanvasPaintings.AsNoTracking().Where(cp => cp.ManifestId == id)
            .OrderBy(cp => cp.CanvasOrder).ToListAsync();
        canvasPaintings.Should().HaveCount(2);
        canvasPaintings[0].Id.Should().Be(canvasId, "same asset in same position keeps its canvasId");
        canvasPaintings[1].Id.Should().NotBe(canvasId, "new asset in a new position gets a new canvasId");
    }

    [Fact]
    public async Task UpdateManifest_NewChoiceJoinsExistingCanvas_WhenCanvasIdNotSpecified()
    {
        // Arrange - existing canvas with 2 choices, payload adds a third choice, none specify canvasId
        var (slug, id, assetId, canvasId) = TestIdentifiers.SlugResourceAssetCanvas();

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = canvasId, CanvasOrder = 0, ChoiceOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}-1")
            },
            new()
            {
                Id = canvasId, CanvasOrder = 0, ChoiceOrder = 2,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}-2")
            }
        };

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();

        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 {
                                     "canvasPainting": { "canvasOrder": 0, "choiceOrder": 1 },
                                     "asset": { "id": "{{assetId}}-1" }
                                 },
                                 {
                                     "canvasPainting": { "canvasOrder": 0, "choiceOrder": 2 },
                                     "asset": { "id": "{{assetId}}-2" }
                                 },
                                 {
                                     "canvasPainting": { "canvasOrder": 0, "choiceOrder": 3 },
                                     "asset": { "id": "{{assetId}}-3", "batch": "{{batchId}}" }
                                 }
                             ]
                         }
                         """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));

        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var canvasPaintings = await dbContext.CanvasPaintings.AsNoTracking().Where(cp => cp.ManifestId == id)
            .ToListAsync();
        canvasPaintings.Should().HaveCount(3).And.OnlyContain(cp => cp.Id == canvasId,
            "existing choices keep their canvasId and the new choice joins that canvas");
    }

    [Fact]
    public async Task UpdateManifest_CreatesNewCanvasId_WhenAssetMoved_CanvasIdNotSpecified()
    {
        // Arrange - a new asset is inserted before the existing one, so its implicit canvasOrder changes
        var (slug, id, assetId, canvasId) = TestIdentifiers.SlugResourceAssetCanvas();

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = canvasId, CanvasOrder = 0,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, assetId)
            }
        };

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();

        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 { "asset": { "id": "{{assetId}}_new", "batch": "{{batchId}}" } },
                                 { "asset": { "id": "{{assetId}}" } }
                             ]
                         }
                         """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));

        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var canvasPaintings = await dbContext.CanvasPaintings.AsNoTracking().Where(cp => cp.ManifestId == id)
            .ToListAsync();
        canvasPaintings.Should().HaveCount(2).And.NotContain(cp => cp.Id == canvasId,
            "moved asset is not matched without a canvasId");
    }
    
    [Fact]
    public async Task UpdateManifest_MaintainsCanvasId_WhenUpdatingAsset_CanvasIdSpecified()
    {
        // Arrange
        var (slug, id, assetId, canvasId) = TestIdentifiers.SlugResourceAssetCanvas();

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = canvasId,
                CanvasOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, assetId)
            }
        };

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();
        
        var initialCanvasPaintingId = initialCanvasPaintings[0].CanvasPaintingId;
        
        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 {
                                     "canvasPainting":{
                                          "canvasId": "{{canvasId}}"
                                     },
                                     "asset": {
                                         "id": "{{assetId}}",
                                         "mediaType": "image/jpg"
                                     }
                                 },
                                 {
                                     "canvasPainting":{
                                          "canvasId": "addToAvoidAllTrackedError"
                                     },
                                     "asset": {
                                         "id": "{{assetId}}_2",
                                         "batch": "{{batchId}}",
                                         "mediaType": "image/jpg"
                                     }
                                 }
                             ] 
                         }
                         """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

        responseManifest!.Id.Should().NotBeNull();

        var canvasPainting =
            await dbContext.CanvasPaintings.FirstAsync(cp => cp.ManifestId == id && cp.CanvasOrder == 0);
        canvasPainting.Id.Should().Be(canvasId, "CanvasId reused");
        canvasPainting.CanvasPaintingId.Should().Be(initialCanvasPaintingId, "DB row updated");
        
        responseManifest.PaintedResources.First().CanvasPainting.CanvasId.Should()
            .Be($"http://localhost/1/canvases/{canvasId}");
    }
    
    [Fact]
    public async Task UpdateManifest_CreatesNewCanvasId_WhenAddingAndUpdatingAssetWithoutCanvasPaintingBlock()
    {
        // Arrange
        var (slug, id, assetId, canvasId) = TestIdentifiers.SlugResourceAssetCanvas();

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = canvasId,
                CanvasOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, assetId)
            }
        };

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true);
        await dbContext.SaveChangesAsync();
        
        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 {
                                     "asset": {
                                         "id": "{{assetId}}",
                                         "batch": "{{batchId}}",
                                         "mediaType": "image/jpg"
                                     }
                                 },
                                 {
                                     "asset": {
                                         "id": "{{assetId}}_newone",
                                         "batch": "{{batchId}}",
                                         "mediaType": "image/jpg"
                                     }
                                 }
                             ] 
                         }
                         """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var canvasPaintings = await dbContext.CanvasPaintings.Where(cp => cp.ManifestId == id).ToListAsync();
        canvasPaintings.Should().HaveCount(2);
        canvasPaintings.Should().NotContain(cp => cp.Id == canvasId);
    }
    
    [Fact]
    public async Task UpdateManifest_UpdatesAssetRequests_WithSpaceFromManifest()
    {
        // Arrange
        var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();
        var manifestSpace = 500;

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, spaceId: manifestSpace,
            batchId: TestIdentifiers.BatchId(), ingested: true);
        await dbContext.SaveChangesAsync();

        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 {
                                     "asset": {
                                         "id": "{{assetId}}",
                                         "batch": "{{batchId}}",
                                         "mediaType": "image/jpg"
                                     }
                                 }
                             ] 
                         }
                         """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}", payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        
        var canvasPainting = await dbContext.CanvasPaintings.SingleAsync(cp => cp.ManifestId == id);
        canvasPainting.AssetId.Space.Should().Be(manifestSpace, "Asset added using manifest space");
        
        A.CallTo(() => DLCSApiClient.CreateSpace(Customer, id, A<CancellationToken>.Ignored))
            .MustNotHaveHappened();
    }
    
    [Fact]
    public async Task UpdateManifest_CreatesNewCanvasId_WhenUpdatingChoiceOrder_NoCanvasIdSpecified()
    {
        // Arrange
        var (slug, id, assetId, canvasId) = TestIdentifiers.SlugResourceAssetCanvas();

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = canvasId,
                CanvasOrder = 1,
                ChoiceOrder = 2,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_1")
            },
            new()
            {
                Id = canvasId,
                CanvasOrder = 1,
                ChoiceOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_2")
            }
        };

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();

        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                          {
                              "type": "Manifest",
                              "slug": "{{slug}}",
                              "parent": "http://localhost/{{Customer}}/collections/root",
                              "paintedResources": [
                                  {
                                     "canvasPainting":{
                                        "canvasOrder": 1,
                                        "choiceOrder": 1
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_1",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 1,
                                          "choiceOrder": 2
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_2",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 2
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_3",
                                          "mediaType": "image/jpg",
                                          "batch": "{{batchId}}"
                                      }
                                  }
                              ] 
                          }
                          """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

        responseManifest!.PaintedResources.Should().HaveCount(3);

        var orderedCanvasPaintings = await dbContext.CanvasPaintings
            .Where(cp => cp.ManifestId == id)
            .OrderBy(cp => cp.CanvasOrder)
            .ThenBy(cp => cp.ChoiceOrder)
            .ToListAsync();
        
        orderedCanvasPaintings[0].Id.Should().Be(orderedCanvasPaintings[1].Id, "Choices share canvasId");
        orderedCanvasPaintings[0].Id.Should().NotBe(canvasId);
        orderedCanvasPaintings[1].Id.Should().NotBe(canvasId);
    }
    
    [Fact]
    public async Task UpdateManifest_KeepsCanvasId_WhenUpdatingChoiceOrder_CanvasIdSpecified()
    {
        // Arrange
        var (slug, id, assetId, canvasId) = TestIdentifiers.SlugResourceAssetCanvas();

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = canvasId,
                CanvasOrder = 1,
                ChoiceOrder = 2,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_1")
            },
            new()
            {
                Id = canvasId,
                CanvasOrder = 1,
                ChoiceOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_2")
            }
        };

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();

        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                          {
                              "type": "Manifest",
                              "slug": "{{slug}}",
                              "parent": "http://localhost/{{Customer}}/collections/root",
                              "paintedResources": [
                                  {
                                     "canvasPainting":{
                                        "canvasId": "{{canvasId}}",
                                        "canvasOrder": 1,
                                        "choiceOrder": 1
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_1",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                        "canvasId": "{{canvasId}}",
                                        "canvasOrder": 1,
                                        "choiceOrder": 2
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_2",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                        "canvasId": "anotherCanvasId",
                                        "canvasOrder": 2
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_3",
                                          "batch": "{{batchId}}",
                                          "mediaType": "image/jpg"
                                      }
                                  }
                              ] 
                          }
                          """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

        responseManifest!.PaintedResources.Should().HaveCount(3);

        var orderedCanvasPaintings = await dbContext.CanvasPaintings
            .Where(cp => cp.ManifestId == id)
            .OrderBy(cp => cp.CanvasOrder)
            .ThenBy(cp => cp.ChoiceOrder)
            .ToListAsync();
        
        orderedCanvasPaintings[0].Id.Should().Be(orderedCanvasPaintings[1].Id, "Choices share canvasId");
        orderedCanvasPaintings[0].Id.Should().Be(canvasId);
        orderedCanvasPaintings[1].Id.Should().Be(canvasId);
    }
    
    [Fact]
    public async Task UpdateManifest_CreatesNewCanvasId_WhenAddingChoiceToCanvas_NoCanvasIdSpecified()
    {
        // Arrange
        var (slug, id, assetId, canvasId) = TestIdentifiers.SlugResourceAssetCanvas();

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = canvasId,
                CanvasOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_1")
            }
        };

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();

        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                          {
                              "type": "Manifest",
                              "slug": "{{slug}}",
                              "parent": "http://localhost/{{Customer}}/collections/root",
                              "paintedResources": [
                                  {
                                     "canvasPainting":{
                                        "canvasOrder": 1,
                                        "choiceOrder": 1
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_1",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 1,
                                          "choiceOrder": 2
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_2",
                                          "batch": "{{batchId}}",
                                          "mediaType": "image/jpg"
                                      }
                                  }
                              ] 
                          }
                          """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

        responseManifest!.PaintedResources.Should().HaveCount(2);

        var orderedCanvasPaintings = await dbContext.CanvasPaintings
            .Where(cp => cp.ManifestId == id)
            .OrderBy(cp => cp.CanvasOrder)
            .ThenBy(cp => cp.ChoiceOrder)
            .ToListAsync();
        
        orderedCanvasPaintings[0].Id.Should().Be(orderedCanvasPaintings[1].Id, "Choices share canvasId");
        orderedCanvasPaintings[0].Id.Should().NotBe(canvasId);
        orderedCanvasPaintings[1].Id.Should().NotBe(canvasId);
    }
    
    [Fact]
    public async Task UpdateManifest_KeepsCanvasId_WhenAddingChoiceToCanvas_CanvasIdSpecified()
    {
        // Arrange
        var (slug, id, assetId, canvasId) = TestIdentifiers.SlugResourceAssetCanvas();

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = canvasId,
                CanvasOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_1")
            }
        };

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();

        var canvasPaintingId = initialCanvasPaintings.Select(c => c.CanvasPaintingId).Single();

        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                          {
                              "type": "Manifest",
                              "slug": "{{slug}}",
                              "parent": "http://localhost/{{Customer}}/collections/root",
                              "paintedResources": [
                                  {
                                     "canvasPainting":{
                                        "canvasId": "{{canvasId}}",
                                        "canvasOrder": 1,
                                        "choiceOrder": 1
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_1",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasId": "{{canvasId}}",
                                          "canvasOrder": 1,
                                          "choiceOrder": 2
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_2",
                                          "batch": "{{batchId}}",
                                          "mediaType": "image/jpg"
                                      }
                                  }
                              ] 
                          }
                          """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

        responseManifest!.PaintedResources.Should().HaveCount(2);

        var orderedCanvasPaintings = await dbContext.CanvasPaintings
            .Where(cp => cp.ManifestId == id)
            .OrderBy(cp => cp.CanvasOrder)
            .ThenBy(cp => cp.ChoiceOrder)
            .ToListAsync();
        
        orderedCanvasPaintings[0].Id.Should().Be(orderedCanvasPaintings[1].Id, "Choices share canvasId");
        orderedCanvasPaintings[0].Id.Should().Be(canvasId);
        orderedCanvasPaintings[1].Id.Should().Be(canvasId);

        orderedCanvasPaintings.Select(cp => cp.CanvasPaintingId).Should().Contain(canvasPaintingId, "DB row updated");
    }
    
    [Fact]
    public async Task UpdateManifest_CreatesNewCanvasId_WhenUpdatingCanvasToChoice()
    {
        // Arrange
        var (slug, id, assetId, canvasId) = TestIdentifiers.SlugResourceAssetCanvas();

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = canvasId,
                CanvasOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_1")
            },
            new()
            {
                Id = canvasId,
                CanvasOrder = 2,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_2")
            }
        };

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();

        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                          {
                              "type": "Manifest",
                              "slug": "{{slug}}",
                              "parent": "http://localhost/{{Customer}}/collections/root",
                              "paintedResources": [
                                  {
                                     "canvasPainting":{
                                        "canvasOrder": 1,
                                        "choiceOrder": 1
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_1",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 1,
                                          "choiceOrder": 2
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_2",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 2
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_3",
                                          "batch": "{{batchId}}",
                                          "mediaType": "image/jpg"
                                      }
                                  }
                              ] 
                          }
                          """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

        responseManifest!.PaintedResources.Should().HaveCount(3);
        
        var orderedCanvasPaintings = await dbContext.CanvasPaintings
            .Where(cp => cp.ManifestId == id)
            .OrderBy(cp => cp.CanvasOrder)
            .ThenBy(cp => cp.ChoiceOrder)
            .ToListAsync();

        orderedCanvasPaintings[0].Id.Should().Be(orderedCanvasPaintings[1].Id, "Choices share canvasId");
        orderedCanvasPaintings[0].Id.Should().NotBe(canvasId);
        orderedCanvasPaintings[0].CanvasOrder.Should().Be(1);
        orderedCanvasPaintings[0].ChoiceOrder.Should().Be(1);
        orderedCanvasPaintings[1].Id.Should().NotBe(canvasId);
        orderedCanvasPaintings[1].CanvasOrder.Should().Be(1);
        orderedCanvasPaintings[1].ChoiceOrder.Should().Be(2);
    }
    
    [Fact]
    public async Task UpdateManifest_SplittingChoiceOrder_ReturnsAccepted()
    {
        /*
         Test used to be a negative, now it presents how the split is implemented by removing and creating new non-choice
         canvases. To achieve that, the payload should omit canvasId for both canvases
        */
        
        // Arrange
        var (slug, id, assetId, canvasId) = TestIdentifiers.SlugResourceAssetCanvas();

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = canvasId,
                CanvasOrder = 1,
                ChoiceOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_1")
            },
            new()
            {
                Id = canvasId,
                CanvasOrder = 1,
                ChoiceOrder = 2,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_2")
            }
        };

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();
        
        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                          {
                              "type": "Manifest",
                              "slug": "{{slug}}",
                              "parent": "http://localhost/{{Customer}}/collections/root",
                              "paintedResources": [
                                  {
                                     "canvasPainting":{
                                        "canvasOrder": 1
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_1",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 2
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_2",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 3
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_3",
                                          "batch": "{{batchId}}",
                                          "mediaType": "image/jpg"
                                      }
                                  }
                              ] 
                          }
                          """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();
        responseManifest.PaintedResources.Should().HaveCount(3);

        var canvasOne = responseManifest.PaintedResources[0].CanvasPainting;
        var canvasTwo = responseManifest.PaintedResources[1].CanvasPainting;

        canvasOne.CanvasId.Should().NotBeEquivalentTo(canvasTwo.CanvasId);
        canvasOne.CanvasOrder.Should().Be(1);
        canvasTwo.CanvasOrder.Should().Be(2);
        
        var orderedCanvasPaintings = await dbContext.CanvasPaintings
            .Where(cp => cp.ManifestId == id)
            .OrderBy(cp => cp.CanvasOrder)
            .ToListAsync();
        orderedCanvasPaintings[0].Id.Should().NotBe(orderedCanvasPaintings[1].Id);
    }
    
    [Fact]
    public async Task UpdateManifest_UpdatesManifest_WhenManifestWithoutBatchIsUpdatedWithAssets()
    {
        // Arrange
        var (slug, id, assetId, canvasId) = TestIdentifiers.SlugResourceAssetCanvas();

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug,
            canvasPaintings: [new CanvasPainting { Id = canvasId, CanvasOrder = 1, }]);
        await dbContext.SaveChangesAsync();

        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 {
                                     "asset": {
                                         "id": "{{assetId}}",
                                         "mediaType": "image/jpg",
                                         "batch": "{{batchId}}"
                                     }
                                 }
                             ] 
                         }
                         """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }
    
    [Fact]
    public async Task UpdateManifest_UpdatesManifest_WhenExistingManifestNoItemsOrAssets()
    {
        // Arrange
        var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();
        
        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug);
        await dbContext.SaveChangesAsync();
        var batchId = TestIdentifiers.BatchId();

        var manifestWithoutSpace = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 {
                                     "asset": {
                                         "id": "{{assetId}}",
                                         "batch": "{{batchId}}",
                                         "mediaType": "image/jpg"
                                     }
                                 }
                             ] 
                         }
                         """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                manifestWithoutSpace, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }
    
    [Fact]
    public async Task UpdateManifest_FindsAssetInDlcs_WhenMixOfNewAndOldAssets()
    {
        // Arrange
        var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = "first",
                StaticWidth = 1200,
                StaticHeight = 1800,
                CanvasOrder = 1,
                ChoiceOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_1")
            }
        };

        A.CallTo(() => DLCSApiClient.GetCustomerImages(Customer,
                A<ICollection<string>>.That.Matches(o =>
                    o.First().Split('/', StringSplitOptions.None).Last().StartsWith("fromDlcs_")),
                A<CancellationToken>._))
            .ReturnsLazily((int customerId, ICollection<string> assetIds, CancellationToken can) =>
                Task.FromResult((IList<JObject>)assetIds
                    .Where(a => a.Split('/', StringSplitOptions.None).Last().StartsWith("fromDlcs_"))
                    .Select(x => JObject.Parse($$"""
                                                 {
                                                   "id": "{{x.Split('/').Last()}}",
                                                   "space": {{NewlyCreatedSpace}}
                                                 }
                                                 """)).ToList()));

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();
        
        var batchId = TestIdentifiers.BatchId();

        var manifestWithoutSpace = $$"""
                          {
                              "type": "Manifest",
                              "slug": "{{slug}}",
                              "parent": "http://localhost/{{Customer}}/collections/root",
                              "paintedResources": [
                                  {
                                     "canvasPainting":{
                                        "canvasOrder": 1
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_1",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 2
                                     },
                                      "asset": {
                                          "id": "fromDlcs_{{assetId}}_2",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 3
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_3",
                                          "batch": "{{batchId}}",
                                          "mediaType": "image/jpg"
                                      }
                                  }
                              ] 
                          }
                          """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                manifestWithoutSpace, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

        responseManifest!.PaintedResources.Should().HaveCount(3);
        
        var dbManifest = dbContext.Manifests
            .Include(m => m.CanvasPaintings)
            .Include(m => m.Batches)
            .First(x => x.Id == responseManifest.Id!.Split('/', StringSplitOptions.TrimEntries).Last());

        dbManifest.CanvasPaintings.First(cp => cp.CanvasOrder == 1).Should().NotBeNull("asset added to manifest");
        dbManifest.CanvasPaintings.First(cp => cp.CanvasOrder == 2).Should().NotBeNull("asset added to manifest");
        dbManifest.CanvasPaintings.First(cp => cp.CanvasOrder == 3).Should().NotBeNull("asset added to manifest");
        
        A.CallTo(() => DLCSApiClient.UpdateAssetManifest(Customer,
            A<List<string>>.That.Matches(a => a.Single() == $"{Customer}/{NewlyCreatedSpace}/fromDlcs_{assetId}_2"), 
            A<OperationType>.That.Matches(a => a == OperationType.Add),
            A<List<string>>._, A<CancellationToken>._)).MustHaveHappened();
        
        dbManifest.Batches.Should().HaveCount(2, "batch created for asset 3");
    }

    [Fact]
    public async Task UpdateManifest_RemoveItemFromExistingCanvas_MultipleImageComposition()
    {
        // Initial state - 3 CanvasPaintings all on same canvas, non choice. Remove one.
        var (slug, id, assetId, canvasId) = TestIdentifiers.SlugResourceAssetCanvas();
        var batchId = TestIdentifiers.BatchId();
        
        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = canvasId,
                CanvasOrder = 0,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}-1"),
                Target = "xywh=0,0,200,200",
            },
            new()
            {
                Id = canvasId,
                CanvasOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}-2"),
                Target = "xywh=200,200,200,200",
            },
            new()
            {
                Id = canvasId,
                CanvasOrder = 2,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}-3"),
            }
        };
        
        List<CanvasPainting> expected =
        [
            new()
            {
                Id = canvasId,
                CanvasOrder = 0,
                Label = new LanguageMap("en", "Top Left"),
                Target = "xywh=0,0,200,200",
                CustomerId = Customer,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}-1"),
                Ingesting = false,
            },
            new()
            {
                Id = canvasId,
                CanvasOrder = 1,
                CustomerId = Customer,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}-3"),
                Ingesting = false,
            },
            new()
            {
                Id = "addedToAvoidAllTracked",
                CanvasOrder = 2,
                CustomerId = Customer,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}-4"),
                Ingesting = true,
            }
        ];

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();
        
        var manifest = $$"""
                           {
                               "type": "Manifest",
                               "slug": "{{slug}}",
                               "parent": "http://localhost/{{Customer}}/collections/root",
                               "paintedResources": [
                                   {
                                       "canvasPainting": {
                                           "canvasId": "{{canvasId}}",
                                           "target": "xywh=0,0,200,200",
                                           "label": {"en": ["Top Left"]}
                                       },
                                       "asset": {
                                           "id": "{{assetId}}-1"
                                       }
                                   },
                                   {
                                       "canvasPainting": {
                                           "canvasId": "{{canvasId}}",
                                       },
                                       "asset": {
                                           "id": "{{assetId}}-3"
                                       }
                                   },
                                   {
                                       "canvasPainting": {
                                           "canvasId": "addedToAvoidAllTracked",
                                       },
                                       "asset": {
                                           "id": "{{assetId}}-4",
                                           "batch": "{{batchId}}",
                                       }
                                   }
                               ]
                           }
                           """;
        
        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                manifest, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

        var canvasPaintings = dbContext.CanvasPaintings
            .Where(x => x.ManifestId == responseManifest.Id!.Split('/', StringSplitOptions.TrimEntries).Last())
            .ToList();

        canvasPaintings.Should().BeEquivalentTo(expected,
            cfg => cfg.Excluding(cp => cp.CanvasPaintingId)
                .Excluding(cp => cp.ManifestId)
                .Excluding(cp => cp.Modified)
                .Excluding(cp => cp.Created));
    }
    
    [Fact]
    public async Task UpdateManifest_AddItemToExistingCanvas_MultipleImageComposition()
    {
        // Initial state - 2 CanvasPaintings all on same canvas, non choice. Add one.
        var (slug, id, assetId, canvasId) = TestIdentifiers.SlugResourceAssetCanvas();
        var batchId = TestIdentifiers.BatchId();
        
        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = canvasId,
                CanvasOrder = 0,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}-1"),
                Target = "xywh=0,0,200,200",
            },
            new()
            {
                Id = canvasId,
                CanvasOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}-3"),
            }
        };
        
        List<CanvasPainting> expected =
        [
            new()
            {
                Id = canvasId,
                CanvasOrder = 0,
                Label = new LanguageMap("en", "Top Left"),
                Target = "xywh=0,0,200,200",
                CustomerId = Customer,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}-1"),
                Ingesting = false,
            },
            new()
            {
                Id = canvasId,
                CanvasOrder = 1,
                Label = new LanguageMap("en", "Bottom Right"),
                Target = "xywh=800,800,100,50",
                CustomerId = Customer,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}-2"),
                Ingesting = true,
            },
            new()
            {
                Id = canvasId,
                CanvasOrder = 2,
                CustomerId = Customer,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}-3"),
                Ingesting = false,
            }
        ];

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();
        
        var manifest = $$"""
                           {
                               "type": "Manifest",
                               "slug": "{{slug}}",
                               "parent": "http://localhost/{{Customer}}/collections/root",
                               "paintedResources": [
                                   {
                                       "canvasPainting": {
                                           "canvasId": "{{canvasId}}",
                                           "target": "xywh=0,0,200,200",
                                           "label": {"en": ["Top Left"]}
                                       },
                                       "asset": {
                                           "id": "{{assetId}}-1"
                                       }
                                   },
                                   {
                                       "canvasPainting": {
                                           "canvasId": "{{canvasId}}",
                                           "target": "xywh=800,800,100,50",
                                           "label": {"en": ["Bottom Right"]}
                                       },
                                       "asset": {
                                           "id": "{{assetId}}-2",
                                           "batch": "{{batchId}}",
                                       }
                                   },
                                   {
                                       "canvasPainting": {
                                           "canvasId": "{{canvasId}}",
                                       },
                                       "asset": {
                                           "id": "{{assetId}}-3"
                                       }
                                   }
                               ]
                           }
                           """;
        
        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                manifest, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

        var canvasPaintings = dbContext.CanvasPaintings
            .Where(x => x.ManifestId == responseManifest.Id!.Split('/', StringSplitOptions.TrimEntries).Last())
            .ToList();

        canvasPaintings.Should().BeEquivalentTo(expected,
            cfg => cfg.Excluding(cp => cp.CanvasPaintingId)
                .Excluding(cp => cp.ManifestId)
                .Excluding(cp => cp.Modified)
                .Excluding(cp => cp.Created));
    }
    
    [Fact]
    public async Task UpdateManifest_AddChoiceToExistingCanvas_MultipleImageComposition()
    {
        // Initial state - 1 CanvasPaintings on canvas, add a second CanvasPainting which is a choice
        var (slug, id, assetId, canvasId) = TestIdentifiers.SlugResourceAssetCanvas();
        var batchId = TestIdentifiers.BatchId();
        
        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = canvasId,
                CanvasOrder = 0,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}-1"),
            },
        };
        
        List<CanvasPainting> expected =
        [
            new()
            {
                Id = canvasId,
                CanvasOrder = 0,
                CustomerId = Customer,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}-1"),
                Ingesting = false,
            },
            new()
            {
                Id = canvasId,
                CanvasOrder = 1,
                ChoiceOrder = 1,
                CustomerId = Customer,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}-2"),
                Ingesting = true,
            },
            new()
            {
                Id = canvasId,
                CanvasOrder = 1,
                ChoiceOrder = 2,
                CustomerId = Customer,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}-3"),
                Ingesting = true,
            }
        ];

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();
        
        var manifest = $$"""
                           {
                               "type": "Manifest",
                               "slug": "{{slug}}",
                               "parent": "http://localhost/{{Customer}}/collections/root",
                               "paintedResources": [
                                   {
                                       "canvasPainting": {
                                           "canvasId": "{{canvasId}}",
                                           "canvasOrder": 0
                                       },
                                       "asset": {
                                           "id": "{{assetId}}-1"
                                       }
                                   },
                                   {
                                       "canvasPainting": {
                                           "canvasId": "{{canvasId}}",
                                           "canvasOrder": 1,
                                           "choiceOrder": 1
                                       },
                                       "asset": {
                                           "id": "{{assetId}}-2",
                                           "batch": "{{batchId}}",
                                       }
                                   },
                                   {
                                       "canvasPainting": {
                                           "canvasId": "{{canvasId}}",
                                           "canvasOrder": 1,
                                           "choiceOrder": 2
                                       },
                                       "asset": {
                                           "id": "{{assetId}}-3"
                                       }
                                   }
                               ]
                           }
                           """;
        
        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                manifest, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

        var canvasPaintings = dbContext.CanvasPaintings
            .Where(x => x.ManifestId == responseManifest.Id!.Split('/', StringSplitOptions.TrimEntries).Last())
            .ToList();

        canvasPaintings.Should().BeEquivalentTo(expected,
            cfg => cfg.Excluding(cp => cp.CanvasPaintingId)
                .Excluding(cp => cp.ManifestId)
                .Excluding(cp => cp.Modified)
                .Excluding(cp => cp.Created));
    }
    
    [Fact]
    public async Task UpdateManifest_SameAssetIdDifferentSpaces_WhenMixOfNewAndOldAssets()
    {
        // Arrange
        var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = "first",
                StaticWidth = 1200,
                StaticHeight = 1800,
                CanvasOrder = 1,
                ChoiceOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_1")
            },
            new()
            {
                Id = "second",
                StaticWidth = 1200,
                StaticHeight = 1800,
                CanvasOrder = 2,
                ChoiceOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_2")
            }
        };

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();

        var firstCanvasPaintingId = dbContext.CanvasPaintings.First(cp => cp.ManifestId == id && cp.CanvasOrder == 1)
            .CanvasPaintingId;
        var secondCanvasPaintingId = dbContext.CanvasPaintings.First(cp => cp.ManifestId == id && cp.CanvasOrder == 2)
            .CanvasPaintingId;
        
        var batchId = TestIdentifiers.BatchId();
        var manifestWithoutSpace = $$"""
                          {
                              "type": "Manifest",
                              "slug": "{{slug}}",
                              "parent": "http://localhost/{{Customer}}/collections/root",
                              "paintedResources": [
                                  {
                                     "canvasPainting":{
                                        "canvasOrder": 1
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_1",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 2
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_2",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 3
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_3",
                                          "mediaType": "image/jpg",
                                          "batch": "{{batchId}}",
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 4
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_3",
                                          "space": 3,
                                          "mediaType": "image/jpg"
                                      }
                                  }
                              ] 
                          }
                          """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                manifestWithoutSpace, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

        responseManifest!.PaintedResources.Should().HaveCount(4);
        
        var dbManifest = dbContext.Manifests
            .Include(m => m.CanvasPaintings)
            .Include(m => m.Batches)
            .First(x => x.Id == responseManifest.Id!.Split('/', StringSplitOptions.TrimEntries).Last());
        
        var newAssetManifestSpace = dbManifest.CanvasPaintings.First(cp => cp.CanvasOrder == 3);
        var newAssetAssetSpace = dbManifest.CanvasPaintings.First(cp => cp.CanvasOrder == 4);
        
        newAssetManifestSpace.AssetId.Should().Be(AssetId.FromString($"{Customer}/{NewlyCreatedSpace}/{assetId}_3"));
        newAssetAssetSpace.AssetId.Should().Be(AssetId.FromString($"{Customer}/3/{assetId}_3"));
        
        A.CallTo(() => DLCSApiClient.IngestDeliverables(Customer,
            A<List<JObject>>.That.Matches(o => o.First().GetValue("id").ToString() == "returnNothing"),
            A<bool>._, A<CancellationToken>._)).MustNotHaveHappened();
        
        dbManifest.Batches.Should().HaveCount(2);
        dbManifest.Batches.Single(b => b.Id == batchId).Should().NotBeNull("Assets not found, so batch created");
    }
    
    [Fact]
    public async Task UpdateManifest_RemovesAssetFromManifest_WhenTrackedAssetRemoved()
    {
        // Arrange
        var slug = nameof(UpdateManifest_RemovesAssetFromManifest_WhenTrackedAssetRemoved);
        var id = $"{nameof(UpdateManifest_RemovesAssetFromManifest_WhenTrackedAssetRemoved)}_id";
        var assetId = "testAssetByPresentation-only-calls-new";

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = "first",
                StaticWidth = 1200,
                StaticHeight = 1800,
                CanvasOrder = 1,
                ChoiceOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_1")
            }
        };

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true);
        await dbContext.SaveChangesAsync();

        var firstCanvasPaintingId = dbContext.CanvasPaintings.First(cp => cp.ManifestId == id && cp.CanvasOrder == 1)
            .CanvasPaintingId;

        var batchId = TestIdentifiers.BatchId();

        var manifestWithoutSpace = $$"""
                          {
                              "type": "Manifest",
                              "slug": "{{slug}}",
                              "parent": "http://localhost/{{Customer}}/collections/root",
                              "paintedResources": [
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 1
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_2",
                                          "batch": "{{batchId}}",
                                          "mediaType": "image/jpg",
                                      }
                                  }
                              ] 
                          }
                          """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                manifestWithoutSpace, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

        responseManifest!.PaintedResources.Should().HaveCount(1);
        
        var dbManifest = dbContext.Manifests
            .Include(m => m.CanvasPaintings)
            .Include(m => m.Batches)
            .First(x => x.Id == responseManifest.Id!.Split('/', StringSplitOptions.TrimEntries).Last());

        dbManifest.CanvasPaintings.First(cp => cp.CanvasOrder == 1).CanvasPaintingId.Should().NotBe(firstCanvasPaintingId);
        
        dbManifest.Batches.Should().HaveCount(2, "batch created for asset 2");
        
        A.CallTo(() => DLCSApiClient.UpdateAssetManifest(Customer,
            A<List<string>>.That.Matches(a => a.Single() == $"{Customer}/{NewlyCreatedSpace}/{assetId}_1"),
            A<OperationType>.That.Matches(a => a == OperationType.Remove),
            A<List<string>>._, A<CancellationToken>._)).MustHaveHappened();
    }
    
    [Fact]
    public async Task UpdateManifest_DoesNotRequireFurtherProcessing_WhenAllAssetsTracked()
    {
        // Arrange
        var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = "first",
                CanvasOrder = 1,
                ChoiceOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_1")
            },
            new()
            {
                Id = "second",
                CanvasOrder = 2,
                ChoiceOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_2")
            }
        };

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();

        A.CallTo(() =>
                DLCSOrchestratorClient.RetrieveAssetsForManifest(A<int>.Ignored, A<string>.Ignored,
                    A<CancellationToken>.Ignored))
            .ReturnsLazily(() => ManifestTestCreator.New()
                .WithCanvas(new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_1"), c => c.WithImage())
                .WithCanvas(new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_2"), c => c.WithImage())
                .Build());

        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 {
                                     "canvasPainting":{
                                        "canvasOrder": 1
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_1",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 2
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_2",
                                          "mediaType": "image/jpg"
                                      }
                                  }
                             ] 
                         }
                         """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

        responseManifest!.Id.Should().NotBeNull();
        responseManifest.Modified.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(2));
        responseManifest.CreatedBy.Should().Be("Admin");
        responseManifest.Slug.Should().Be(slug);
        responseManifest.Parent.Should().Be($"http://localhost/1/collections/{RootCollection.Id}");
        var firstItem = responseManifest.Items[0].Items[0].Items[0].As<PaintingAnnotation>().Body.As<Image>();
        
        firstItem.Height.Should()
            .Be(100, "Generated immediately");
        firstItem.Id.Should()
            .Be($"https://dlcs.test/iiif-img/{Customer}/{NewlyCreatedSpace}/{assetId}_1/full/100,100/0/default.jpg", "Generated immediately");
        
        var dbManifest = dbContext.Manifests
            .Include(m => m.CanvasPaintings)
            .Include(m => m.Batches)
            .First(x => x.Id == id);
        dbManifest.CanvasPaintings.Should().HaveCount(2);
        var firstCanvasPainting = dbManifest.CanvasPaintings.First();
        firstCanvasPainting.StaticHeight.Should().Be(100, "maintained value");
        firstCanvasPainting.StaticWidth.Should().Be(100, "maintained value");
        firstCanvasPainting.Thumbnail.Should()
            .Be($"https://dlcs.test/iiif-img/{Customer}/{NewlyCreatedSpace}/{assetId}_1/canvas/c/_CanvasThumbnail",
                "maintained value");
        
        dbManifest.Batches.Should().HaveCount(1, "Only the initial batch is created");
        
        var savedS3 =
            await amazonS3.GetObjectAsync(LocalStackFixture.StorageBucketName,
                $"{Customer}/manifests/{dbManifest.Id}");
        var s3Manifest = savedS3.ResponseStream.FromJsonStream<Manifest>();
        s3Manifest.Id.Should().EndWith(dbManifest.Id);
        s3Manifest.Items.Should().NotBeNull("Manifest generated upfront");
    }

    [Fact]
    public async Task UpdateManifest_ReturnsAccessServicesAndContext_WhenAllAssetsTracked_AndAssetHasAuth()
    {
        // Arrange
        var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();
        const string accessServiceId = "https://dlcs.test/auth/v2/access/1/clickthrough";
        const string authContext = "http://iiif.io/api/auth/2/context.json";
        var trackedAssetId = new AssetId(Customer, NewlyCreatedSpace, assetId);

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = "first",
                CanvasOrder = 1,
                ChoiceOrder = 1,
                AssetId = trackedAssetId
            }
        };

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();

        A.CallTo(() =>
                DLCSOrchestratorClient.RetrieveAssetsForManifest(A<int>.Ignored, A<string>.Ignored,
                    A<CancellationToken>.Ignored))
            .ReturnsLazily(() =>
            {
                var namedQueryManifest = ManifestTestCreator.New()
                    .WithCanvas(trackedAssetId, c => c.WithImage())
                    .Build();

                var image = namedQueryManifest.Items![0].GetFirstPaintingAnnotation()!.Body as Image;
                image!.Service =
                [
                    new AuthProbeService2
                    {
                        Id = "https://dlcs.test/auth/v2/probe/1/asset",
                        Service = [new AuthAccessService2 { Id = accessServiceId }]
                    }
                ];
                namedQueryManifest.Services =
                [
                    new AuthAccessService2 { Id = accessServiceId, Profile = AuthAccessService2.ActiveProfile }
                ];
                namedQueryManifest.Context = new List<string> { authContext, Context.Presentation3Context };
                return namedQueryManifest;
            });

        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 {
                                     "canvasPainting":{
                                        "canvasOrder": 1
                                     },
                                      "asset": {
                                          "id": "{{assetId}}",
                                          "mediaType": "image/jpg"
                                      }
                                  }
                             ]
                         }
                         """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));

        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseJson = JObject.Parse(await response.Content.ReadAsStringAsync());

        responseJson["services"].Should().NotBeNull("access services are returned in the PUT response");
        responseJson["services"]!.Select(s => s["id"]!.Value<string>()).Should().ContainSingle()
            .Which.Should().Be(accessServiceId);

        responseJson["@context"]!.Values<string>().Should().Contain(authContext,
            "context added by merge is returned in the PUT response");
    }

    [Fact]
    public async Task UpdateManifest_DoesNotRequireFurtherProcessing_WhenAllAssetsTrackedFromOtherManifests()
    {
        // Arrange
        var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();

        var initialCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = "first",
                CanvasOrder = 1,
                ChoiceOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_1")
            }
        };

        var secondCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = "second",
                CanvasOrder = 2,
                ChoiceOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_2")
            }
        };

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, canvasPaintings: initialCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.Manifests.AddTestManifest(id: $"{id}_2", slug: $"{slug}_2", canvasPaintings: secondCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.Manifests.AddTestManifest(id: $"{id}_3", slug: $"{slug}_3", canvasPaintings: secondCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();

        A.CallTo(() =>
                DLCSOrchestratorClient.RetrieveAssetsForManifest(A<int>.Ignored, A<string>.Ignored,
                    A<CancellationToken>.Ignored))
            .ReturnsLazily(() => ManifestTestCreator.New()
                .WithCanvas(new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_1"), c => c.WithImage())
                .WithCanvas(new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_2"), c => c.WithImage())
                .Build());

        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 {
                                     "canvasPainting":{
                                        "canvasOrder": 1
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_1",
                                          "mediaType": "image/jpg"
                                      }
                                  },
                                  {
                                     "canvasPainting":{
                                          "canvasOrder": 2
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_2",
                                          "mediaType": "image/jpg"
                                      }
                                  }
                             ] 
                         }
                         """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

        responseManifest!.Id.Should().NotBeNull();
        responseManifest.Modified.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(2));
        responseManifest.CreatedBy.Should().Be("Admin");
        responseManifest.Slug.Should().Be(slug);
        responseManifest.Parent.Should().Be($"http://localhost/1/collections/{RootCollection.Id}");
        responseManifest.Items[0].Items[0].Items[0].As<PaintingAnnotation>().Body.As<Image>().Height.Should()
            .Be(100, "Generated immediately");
        
        var dbManifest = dbContext.Manifests
            .Include(m => m.CanvasPaintings)
            .Include(m => m.Batches)
            .First(x => x.Id == id);
        dbManifest.CanvasPaintings.Should().HaveCount(2);
        dbManifest.Batches.Should().HaveCount(1, "Only the initial batch is created");
        
        var savedS3 =
            await amazonS3.GetObjectAsync(LocalStackFixture.StorageBucketName,
                $"{Customer}/manifests/{dbManifest.Id}");
        var s3Manifest = savedS3.ResponseStream.FromJsonStream<Manifest>();
        s3Manifest.Id.Should().EndWith(dbManifest.Id);
        s3Manifest.Items.Should().NotBeNull("Manifest generated upfront");
        
        // check asset in another manifest causes the manifest PATCH to happen
        A.CallTo(() => DLCSApiClient.UpdateAssetManifest(Customer,
            A<List<string>>.That.Matches(a => a.First() == $"{Customer}/{NewlyCreatedSpace}/{assetId}_2"),
            A<OperationType>.That.Matches(a => a == OperationType.Add),
            A<List<string>>._, A<CancellationToken>._)).MustHaveHappened();
    }
    
    [Fact]
    public async Task UpdateManifest_DoesNotRequireFurtherProcessingWhenManifestCreated_WhenAllAssetsTrackedFromAnotherManifest()
    {
        // Arrange
        var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();
        
        var otherCanvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                Id = "first",
                CanvasOrder = 2,
                ChoiceOrder = 1,
                AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_1")
            }
        };
        
        await dbContext.Manifests.AddTestManifest(id: $"{id}_first", slug: $"{slug}_first", canvasPaintings: otherCanvasPaintings,
            batchId: TestIdentifiers.BatchId(), ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();

        A.CallTo(() =>
                DLCSOrchestratorClient.RetrieveAssetsForManifest(A<int>.Ignored, A<string>.Ignored,
                    A<CancellationToken>.Ignored))
            .ReturnsLazily(() => ManifestTestCreator.New()
                .WithCanvas(new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_1"), c => c.WithImage())
                .Build());

        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 {
                                     "canvasPainting":{
                                        "canvasOrder": 1
                                     },
                                      "asset": {
                                          "id": "{{assetId}}_1",
                                          "mediaType": "image/jpg",
                                          "space": {{NewlyCreatedSpace}}
                                      }
                                  }
                             ] 
                         }
                         """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload);
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();

        responseManifest!.Id.Should().NotBeNull();
        responseManifest.Modified.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(2));
        responseManifest.CreatedBy.Should().Be("Admin");
        responseManifest.Slug.Should().Be(slug);
        responseManifest.Parent.Should().Be($"http://localhost/1/collections/{RootCollection.Id}");
        responseManifest.Items[0].Items[0].Items[0].As<PaintingAnnotation>().Body.As<Image>().Height.Should()
            .Be(100, "Generated immediately");
        
        var dbManifest = dbContext.Manifests
            .Include(m => m.CanvasPaintings)
            .Include(m => m.Batches)
            .First(x => x.Id == id);
        dbManifest.CanvasPaintings.Should().HaveCount(1);
        
        var savedS3 =
            await amazonS3.GetObjectAsync(LocalStackFixture.StorageBucketName,
                $"{Customer}/manifests/{dbManifest.Id}");
        var s3Manifest = savedS3.ResponseStream.FromJsonStream<Manifest>();
        s3Manifest.Id.Should().EndWith(dbManifest.Id);
        s3Manifest.Items.Should().NotBeNull("Manifest generated upfront");
        
        // check asset in another manifest causes the manifest PATCH to happen
        A.CallTo(() => DLCSApiClient.UpdateAssetManifest(Customer,
            A<List<string>>.That.Matches(a => a.First() == $"{Customer}/{NewlyCreatedSpace}/{assetId}_1"),
            A<OperationType>.That.Matches(a => a == OperationType.Add),
            A<List<string>>._, A<CancellationToken>._)).MustHaveHappened();
    }
    
    [Fact]
    public async Task UpdateManifest_IgnoresManifestsProperty_WhenNoAssetsExist()
    {
        // Arrange
        var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();
        
        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug, batchId: TestIdentifiers.BatchId(), ingested: true);
        await dbContext.SaveChangesAsync();

        A.CallTo(() => DLCSApiClient.GetCustomerImages(Customer,
                A<IList<string>>.That.Matches(l => l.Contains($"{Customer}/{NewlyCreatedSpace}/{assetId}")),
                A<CancellationToken>._)).ReturnsLazily(() => new List<JObject>())
            .Once().Then
            .ReturnsLazily(() =>
            [
                JObject.Parse($"{{\"@id\": \"https://dlcs.test/customers/1/spaces/999/images/{assetId}\"}}")
            ]);

        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 {
                                    "canvasPainting":{
                                        "label": {
                                             "en": [
                                                 "canvas testing"
                                             ]
                                         }
                                    },
                                     "asset": {
                                         "id": "{{assetId}}",
                                         "batch": "{{batchId}}",
                                         "mediaType": "image/jpg",
                                         "manifests": ["ignored"]
                                     }
                                 }
                             ] 
                         }
                         """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);

        A.CallTo(() => DLCSApiClient.IngestDeliverables(Customer,
                A<List<JObject>>.That.Matches(o =>
                    o.First().GetValue("manifests").ToList().First().ToString() == "ignored"), A<bool>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }
    
    [Fact]
    public async Task UpdateManifest_ReplacesAssetCanvasPainting_WhenItemsOnlyWithProtagonistAsset()
    {
        // Arrange
        var (slug, resourceId, assetId) = TestIdentifiers.SlugResourceAsset();
        
        A.CallTo(() => DLCSApiClient.GetCustomerImages(Customer,
                A<IList<string>>.That.Matches(l => l.Contains($"{Customer}/{NewlyCreatedSpace}/{assetId}_2")),
                A<CancellationToken>._))
            .ReturnsLazily(() =>
            [
                JObject.Parse($"{{\"id\": \"{assetId}_2\", \"space\": {NewlyCreatedSpace} }}")
            ]);
        
        var dbManifest =
            (await dbContext.Manifests.AddTestManifest(batchId: TestIdentifiers.BatchId(), ingested: true, canvasPaintings:
            [
                new CanvasPainting
                {
                    Id = "first",
                    CanvasOrder = 1,
                    ChoiceOrder = 1,
                    AssetId = new AssetId(Customer, NewlyCreatedSpace, assetId),
                    CanvasOriginalId = new Uri("https://localhost:6010/test")
                }
            ])).Entity;
        await dbContext.SaveChangesAsync();
        var parent = RootCollection.Id;

        var presentationManifest = dbManifest.ToPresentationManifest(parent: parent, slug: slug);
        presentationManifest.Items = 
        [
            new Canvas
            {
                Id = "https://localhost:6010/test_2",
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
                                    Id = $"https://localhost:6010/iiif-img/{Customer}/{NewlyCreatedSpace}/{assetId}_2",
                                }
                            }
                        ]
                    }
                ]
            }
        ];
        
        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{dbManifest.Id}",
                presentationManifest.AsJson(), dbContext.GetETag(dbManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();
        
        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        
        responseManifest.PaintedResources.Should().HaveCount(1);
        responseManifest.PaintedResources[0].CanvasPainting.CanvasOriginalId.Should().Be("https://localhost:6010/test_2");
        responseManifest.PaintedResources[0].Asset.Should().NotBeNull("asset found in the DLCS");
        
        // Adds the new asset
        A.CallTo(() => DLCSApiClient.UpdateAssetManifest(Customer,
            A<List<string>>.That.Matches(a => a.First() == $"{Customer}/{NewlyCreatedSpace}/{assetId}_2"),
            A<OperationType>.That.Matches(a => a == OperationType.Add),
            A<List<string>>._, A<CancellationToken>._)).MustHaveHappened();
        
        // removes the old asset
        A.CallTo(() => DLCSApiClient.UpdateAssetManifest(Customer,
            A<List<string>>.That.Matches(a => a.First() == $"{Customer}/{NewlyCreatedSpace}/{assetId}"),
            A<OperationType>.That.Matches(a => a == OperationType.Remove),
            A<List<string>>._, A<CancellationToken>._)).MustHaveHappened();
    }
    
    [Fact]
    public async Task UpdateManifest_ReplacesAssetCanvasPainting_WhenMixedManifestWithProtagonistAssetFromItems()
    {
        // Arrange
        var (slug, resourceId, assetId) = TestIdentifiers.SlugResourceAsset();
        
        A.CallTo(() => DLCSApiClient.GetCustomerImages(Customer,
                A<IList<string>>.That.Matches(l => l.Contains($"{Customer}/{NewlyCreatedSpace}/{assetId}_2")),
                A<CancellationToken>._))
            .ReturnsLazily(() =>
            [
                JObject.Parse($"{{\"id\": \"{assetId}_2\", \"space\": {NewlyCreatedSpace} }}")
            ]);
        
        var dbManifest =
            (await dbContext.Manifests.AddTestManifest(batchId: TestIdentifiers.BatchId(), ingested: true, canvasPaintings:
            [
                new CanvasPainting
                {
                    Id = "first",
                    CanvasOrder = 1,
                    ChoiceOrder = 1,
                    AssetId = new AssetId(Customer, NewlyCreatedSpace, assetId),
                    CanvasOriginalId = new Uri("https://localhost:6010/test")
                },
                new CanvasPainting
                {
                    Id = "second",
                    CanvasOrder = 2,
                    ChoiceOrder = 1,
                    AssetId = new AssetId(Customer, NewlyCreatedSpace, $"{assetId}_3")
                }
            ])).Entity;
        await dbContext.SaveChangesAsync();
        var parent = RootCollection.Id;

        var presentationManifest = dbManifest.ToPresentationManifest(parent: parent, slug: slug);
        presentationManifest.Items = 
        [
            new Canvas
            {
                Id = "https://localhost:6010/test_2",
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
                                    Id = $"https://localhost:6010/iiif-img/{Customer}/{NewlyCreatedSpace}/{assetId}_2",
                                }
                            }
                        ]
                    }
                ]
            }
        ];
        
        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{dbManifest.Id}",
                presentationManifest.AsJson(), dbContext.GetETag(dbManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();
        
        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        
        responseManifest.PaintedResources.Should().HaveCount(1);
        responseManifest.PaintedResources[0].CanvasPainting.CanvasOriginalId.Should().Be("https://localhost:6010/test_2");
        responseManifest.PaintedResources[0].Asset.Should().NotBeNull("asset found in the DLCS");
        
        // Adds the new asset
        A.CallTo(() => DLCSApiClient.UpdateAssetManifest(Customer,
            A<List<string>>.That.Matches(a => a.First() == $"{Customer}/{NewlyCreatedSpace}/{assetId}_2"),
            A<OperationType>.That.Matches(a => a == OperationType.Add),
            A<List<string>>._, A<CancellationToken>._)).MustHaveHappened();
        
        // removes the old assets
        A.CallTo(() => DLCSApiClient.UpdateAssetManifest(Customer,
            A<List<string>>.That.Matches(a => a.First() == $"{Customer}/{NewlyCreatedSpace}/{assetId}" &&
                                              a.Last() == $"{Customer}/{NewlyCreatedSpace}/{assetId}_3"),
            A<OperationType>.That.Matches(a => a == OperationType.Remove),
            A<List<string>>._, A<CancellationToken>._)).MustHaveHappened();
    }
    
    [Fact]
    public async Task UpdateManifest_RemovesAssetRecord_WhenManifestClearedDown()
    {
        // Arrange
        var (slug, resourceId, assetId) = TestIdentifiers.SlugResourceAsset();
        
        A.CallTo(() => DLCSApiClient.GetCustomerImages(Customer,
                A<IList<string>>.That.Matches(l => l.Contains($"{Customer}/{NewlyCreatedSpace}/{assetId}_2")),
                A<CancellationToken>._))
            .ReturnsLazily(() =>
            [
                JObject.Parse($"{{\"id\": \"{assetId}_2\", \"space\": {NewlyCreatedSpace} }}")
            ]);
        
        var dbManifest =
            (await dbContext.Manifests.AddTestManifest(batchId: TestIdentifiers.BatchId(), ingested: true, canvasPaintings:
            [
                new CanvasPainting
                {
                    Id = "first",
                    CanvasOrder = 1,
                    ChoiceOrder = 1,
                    AssetId = new AssetId(Customer, NewlyCreatedSpace, assetId),
                    CanvasOriginalId = new Uri("https://localhost:6010/test")
                }
            ])).Entity;
        await dbContext.SaveChangesAsync();
        var parent = RootCollection.Id;

        var presentationManifest = dbManifest.ToPresentationManifest(parent: parent, slug: slug);

        presentationManifest.PaintedResources = null;
        
        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{dbManifest.Id}",
                dbManifest.ToPresentationManifest(parent: parent, slug: slug).AsJson(), dbContext.GetETag(dbManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();
        
        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        responseManifest.PaintedResources.Should().BeNull();
        
        // removes the old asset
        A.CallTo(() => DLCSApiClient.UpdateAssetManifest(Customer,
            A<List<string>>.That.Matches(a => a.First() == $"{Customer}/{NewlyCreatedSpace}/{assetId}"),
            A<OperationType>.That.Matches(a => a == OperationType.Remove),
            A<List<string>>._, A<CancellationToken>._)).MustHaveHappened();
    }
    
    [Fact]
    public async Task UpdateManifest_CheckEtagUpdated_WhenManifestReplacedAndAssetsFoundThroughItems()
    {
        // Arrange
        var (slug, resourceId, assetId) = TestIdentifiers.SlugResourceAsset();
        
        A.CallTo(() => DLCSApiClient.GetCustomerImages(Customer,
                A<IList<string>>.That.Matches(l => l.Contains($"{Customer}/{NewlyCreatedSpace}/{assetId}")),
                A<CancellationToken>._))
            .ReturnsLazily(() =>
            [
                JObject.Parse($"{{\"id\": \"{assetId}\", \"space\": {NewlyCreatedSpace} }}")
            ]);
        
        var dbManifest =
            (await dbContext.Manifests.AddTestManifest(batchId: TestIdentifiers.BatchId(), ingested: true, canvasPaintings:
            [
                new CanvasPainting
                {
                    Id = "first",
                    CanvasOrder = 1,
                    ChoiceOrder = 1,
                    AssetId = new AssetId(Customer, NewlyCreatedSpace, assetId),
                    CanvasOriginalId = new Uri("https://localhost:6010/test")
                }
            ]));
        await dbContext.SaveChangesAsync();
        var parent = RootCollection.Id;

        var presentationManifest = dbManifest.Entity.ToPresentationManifest(parent: parent, slug: slug);

        presentationManifest.Items =
        [
            new Canvas
            {
                Id = $"https://localhost:6010/iiif-img/{Customer}/{NewlyCreatedSpace}/{assetId}",
                Items =
                [
                    new AnnotationPage
                    {
                        Id = $"https://localhost:6010/iiif-img/{Customer}/{NewlyCreatedSpace}/{assetId}",
                        Items =
                        [
                            new PaintingAnnotation
                            {
                                Id = $"https://localhost:6010/iiif-img/{Customer}/{NewlyCreatedSpace}/{assetId}",
                                Body = new Image
                                {
                                    Id = $"https://localhost:6010/iiif-img/{Customer}/{NewlyCreatedSpace}/{assetId}/full/1024,683/0/default.jpg",
                                    Width = 1024,
                                    Height = 683
                                }
                            }
                        ]
                    }
                ]
            }
        ];

        presentationManifest.PaintedResources = null;
        
        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{dbManifest.Entity.Id}",
                presentationManifest.AsJson(), dbContext.GetETag(dbManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);
        
        var responseManifest = await response.ReadAsPresentationResponseAsync<PresentationManifest>();
        
        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        responseManifest.PaintedResources.Should().HaveCount(1);

        await dbManifest.ReloadAsync();
        dbManifest.Entity.Etag.Should().NotBeEmpty();
        dbManifest.Entity.LastProcessed.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(2));
    }
    
    [Fact]
    public async Task UpdateManifest_CorrectlyUpdatesAssetRequests_WhenSpaceRemovedButAssetIdStaysTheSame()
    {
        // Arrange
        var (slug, id, assetId, canvasId) = TestIdentifiers.SlugResourceAssetCanvas();
        var initialSpace = 25;

        var testManifest =
            await dbContext.Manifests.AddTestManifest(id: id, slug: slug, batchId: TestIdentifiers.BatchId(),
                ingested: true);
        await dbContext.CanvasPaintings.AddTestCanvasPainting(testManifest.Entity, assetId: new AssetId(Customer, initialSpace, assetId));
        await dbContext.SaveChangesAsync();

        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 {
                                    "canvasPainting":{
                                        "canvasId": "{{canvasId}}"
                                    },
                                     "asset": {
                                         "id": "{{assetId}}",
                                         "batch": "{{batchId}}",
                                         "mediaType": "image/jpg"
                                     }
                                 }
                             ] 
                         }
                         """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var dbManifest = dbContext.Manifests
            .Include(m => m.CanvasPaintings)
            .Include(m => m.Batches)
            .First(x => x.Id == id);

        dbManifest.SpaceId.Should().Be(NewlyCreatedSpace, "space updated from null by the DLCS");
        dbManifest.CanvasPaintings.Should().HaveCount(1);
        var canvasPainting = dbManifest.CanvasPaintings.First();
        
        canvasPainting.Id.Should().Be(canvasId);
        // space added using the DLCS space
        canvasPainting.AssetId!.ToString().Should()
            .Be($"{Customer}/{NewlyCreatedSpace}/{assetId}", "asset id updated to point at new space");
    }
    
    [Fact]
    public async Task UpdateManifest_CorrectlyUpdatesAssetRequests_WhenSpaceChangesButAssetIdStaysTheSame()
    {
        // Arrange
        var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();
        var initialSpace = 25;
        var finalSpace = 10;
        
        var testManifest =
            await dbContext.Manifests.AddTestManifest(id: id, slug: slug, batchId: TestIdentifiers.BatchId(),
                ingested: true);
        await dbContext.CanvasPaintings.AddTestCanvasPainting(testManifest.Entity, assetId: new AssetId(Customer, initialSpace, assetId));
        await dbContext.SaveChangesAsync();

        var batchId = TestIdentifiers.BatchId();
        var payload = $$"""
                         {
                             "type": "Manifest",
                             "slug": "{{slug}}",
                             "parent": "http://localhost/{{Customer}}/collections/root",
                             "paintedResources": [
                                 {
                                    "canvasPainting":{
                                        "canvasId": "first"
                                    },
                                     "asset": {
                                         "id": "{{assetId}}",
                                         "batch": "{{batchId}}",
                                         "space": {{finalSpace}},
                                         "mediaType": "image/jpg"
                                     }
                                 }
                             ] 
                         }
                         """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));
        
        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var dbManifest = dbContext.Manifests
            .Include(m => m.CanvasPaintings)
            .Include(m => m.Batches)
            .First(x => x.Id == id);
        
        dbManifest.CanvasPaintings.Should().HaveCount(1);
        var canvasPainting = dbManifest.CanvasPaintings.First();
        
        canvasPainting.Id.Should().Be("first");
        // space added using the new space
        canvasPainting.AssetId!.ToString().Should()
            .Be($"{Customer}/{finalSpace}/{assetId}", "asset id updated to point at new space");
    }

    [Fact]
    public async Task UpdateManifest_BadRequest_WhenMultipleAssetsWithSameAssetIdHaveDifferentAdjuncts()
    {
        // Arrange
        var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();
        var batchId = TestIdentifiers.BatchId();

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug,
            batchId: batchId, ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();

        var payload = $$"""
                        {
                            "type": "Manifest",
                            "slug": "{{slug}}",
                            "parent": "http://localhost/{{Customer}}/collections/root",
                            "paintedResources": [
                                {
                                    "asset": {
                                        "id": "{{assetId}}",
                                        "space": {{NewlyCreatedSpace}},
                                        "batch": "{{batchId}}",
                                        "mediaType": "image/jpg",
                                        "adjuncts": [
                                            {
                                                "id": "adjunct-1",
                                                "profile": "https://example.org/profile/a"
                                            }
                                        ]
                                    }
                                },
                                {
                                    "asset": {
                                        "id": "{{assetId}}",
                                        "space": {{NewlyCreatedSpace}},
                                        "batch": "{{batchId}}",
                                        "mediaType": "image/jpg",
                                        "adjuncts": [
                                            {
                                                "id": "adjunct-1",
                                                "profile": "https://example.org/profile/b"
                                            }
                                        ]
                                    }
                                }
                            ]
                        }
                        """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));

        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var errorResponse = await response.ReadAsPresentationResponseAsync<Error>();
        var assetKey = $"{Customer}/{NewlyCreatedSpace}/{assetId}";
        errorResponse!.Detail.Should()
            .StartWith($"Asset {assetKey} is specified multiple times with different adjuncts - diff: ")
            .And.Contain("profile")
            .And.Contain("https://example.org/profile/a")
            .And.Contain("https://example.org/profile/b");
        errorResponse.ErrorTypeUri.Should().Be("http://localhost/errors/ModifyCollectionType/AssetsAdjunctsDoNotMatch");
    }

    [Fact]
    public async Task UpdateManifest_BadRequest_WhenMultipleAssetsWithSameAssetIdOneHasNullAdjunctsOtherHasEmptyAdjuncts()
    {
        // Arrange
        var (slug, id, assetId) = TestIdentifiers.SlugResourceAsset();
        var batchId = TestIdentifiers.BatchId();

        var testManifest = await dbContext.Manifests.AddTestManifest(id: id, slug: slug,
            batchId: batchId, ingested: true, spaceId: NewlyCreatedSpace);
        await dbContext.SaveChangesAsync();

        var payload = $$"""
                        {
                            "type": "Manifest",
                            "slug": "{{slug}}",
                            "parent": "http://localhost/{{Customer}}/collections/root",
                            "paintedResources": [
                                {
                                    "asset": {
                                        "id": "{{assetId}}",
                                        "space": {{NewlyCreatedSpace}},
                                        "batch": "{{batchId}}",
                                        "mediaType": "image/jpg"
                                    }
                                },
                                {
                                    "asset": {
                                        "id": "{{assetId}}",
                                        "space": {{NewlyCreatedSpace}},
                                        "batch": "{{batchId}}",
                                        "mediaType": "image/jpg",
                                        "adjuncts": []
                                    }
                                }
                            ]
                        }
                        """;

        var requestMessage =
            HttpRequestMessageBuilder.GetPrivateRequest(HttpMethod.Put, $"{Customer}/manifests/{id}",
                payload, dbContext.GetETag(testManifest));

        // Act
        var response = await httpClient.AsCustomer().SendAsync(requestMessage);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var errorResponse = await response.ReadAsPresentationResponseAsync<Error>();
        var assetKey = $"{Customer}/{NewlyCreatedSpace}/{assetId}";
        errorResponse!.Detail.Should()
            .StartWith($"Asset {assetKey} is specified multiple times with different adjuncts - diff: ");
        errorResponse.ErrorTypeUri.Should().Be("http://localhost/errors/ModifyCollectionType/AssetsAdjunctsDoNotMatch");
    }
}
