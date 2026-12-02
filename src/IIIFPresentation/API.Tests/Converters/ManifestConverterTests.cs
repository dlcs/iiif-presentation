using API.Converters;
using Core.Infrastructure;
using DLCS;
using IIIF.Auth.V2;
using IIIF.Presentation.V3;
using IIIF.Presentation.V3.Annotation;
using IIIF.Presentation.V3.Content;
using IIIF.Presentation.V3.Strings;
using IIIF.Presentation.V3.Traversal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Models.API.Manifest;
using Models.API.Manifest.Pipelines;
using Models.Database.General;
using Models.DLCS;
using Repository.Paths;
using Services.Manifests.Helpers;
using Services.Manifests.Settings;
using Test.Helpers.Helpers;
using CanvasPainting = Models.Database.CanvasPainting;
using DBManifest = Models.Database.Collections.Manifest;
using TestPathGenerator = API.Tests.Helpers.TestPathGenerator;

namespace API.Tests.Converters;

public class ManifestConverterTests
{
    private readonly IPathGenerator pathGenerator = TestPathGenerator.CreatePathGenerator("base", Uri.UriSchemeHttp);

    private readonly IPathRewriteParser pathRewriteParser =
        new PathRewriteParser(Options.Create(PathRewriteOptions.Default), new NullLogger<PathRewriteParser>());

    private const int SettingsBasedRedirectCustomer = 10;

    private readonly SettingsBasedPathGenerator settingsBasedPathGenerator = new(Options.Create(new DlcsSettings
    {
        ApiUri = new Uri("https://dlcs.api")
    }), new SettingsDrivenPresentationConfigGenerator(Options.Create(new PathSettings()
    {
        PresentationApiUrl = new Uri("https://settings-based:5000"),
        CustomerPresentationApiUrl = new Dictionary<int, Uri>()
        {
            {SettingsBasedRedirectCustomer, new Uri("https://settings-based:7230")}
        },
        PathRules = PathRewriteOptions.Default
    })));

    [Fact]
    public void ApplyIIIFProperties_OverwritesBaseIIIFProperties_LeavingPresentationProperties()
    {
        // Arrange
        var presentationManifest = new PresentationManifest
        {
            Label = new LanguageMap("en", ["original label"]),
            Items = [new Canvas { Id = "https://example.org/canvas/original" }],
            Slug = "my-slug",
            Parent = "https://example.org/1/collections/parent",
            PaintedResources = [new PaintedResource()]
        };

        var source = new Manifest
        {
            Label = new LanguageMap("en", ["merged label"]),
            Items = [new Canvas { Id = "https://example.org/canvas/merged" }],
            Services = [new AuthAccessService2 { Id = "https://example.org/auth/access" }],
            Context = "http://iiif.io/api/presentation/3/context.json"
        };

        // Act
        presentationManifest.ApplyIIIFProperties(source);

        // Assert
        presentationManifest.Label.Should().BeEquivalentTo(source.Label);
        presentationManifest.Items.Should().ContainSingle().Which.Id.Should().Be("https://example.org/canvas/merged");
        presentationManifest.Services.Should().ContainSingle().Which.Id.Should().Be("https://example.org/auth/access");
        presentationManifest.Context.Should().Be(source.Context);
        presentationManifest.Slug.Should().Be("my-slug");
        presentationManifest.Parent.Should().Be("https://example.org/1/collections/parent");
        presentationManifest.PaintedResources.Should().HaveCount(1);
    }

    [Fact]
    public void ApplyIIIFProperties_PresentationManifestSource_DoesNotCopyPresentationProperties()
    {
        // Arrange
        var presentationManifest = new PresentationManifest
        {
            Label = new LanguageMap("en", ["original label"]),
            Items = [new Canvas { Id = "https://example.org/canvas/original" }],
            Slug = "my-slug",
            Parent = "https://example.org/1/collections/parent",
            PaintedResources = [new PaintedResource()]
        };

        var source = new PresentationManifest
        {
            Label = new LanguageMap("en", ["merged label"]),
            Items = [new Canvas { Id = "https://example.org/canvas/merged" }],
            Slug = "other-slug",
            Parent = "https://example.org/1/collections/other-parent",
            PaintedResources = [new PaintedResource(), new PaintedResource()]
        };

        // Act
        presentationManifest.ApplyIIIFProperties(source);

        // Assert
        presentationManifest.Label.Should().BeEquivalentTo(source.Label);
        presentationManifest.Items.Should().ContainSingle().Which.Id.Should().Be("https://example.org/canvas/merged");
        presentationManifest.Slug.Should().Be("my-slug");
        presentationManifest.Parent.Should().Be("https://example.org/1/collections/parent");
        presentationManifest.PaintedResources.Should().HaveCount(1);
    }

    [Fact]
    public void SetGeneratedFields_AddsCustomContext()
    {
        // Arrange
        var iiifManifest = new PresentationManifest();
        var dbManifest = new DBManifest
        {
            CustomerId = 123,
            Created = DateTime.UtcNow,
            Modified = DateTime.UtcNow,
            Id = "id",
            Hierarchy = [new Hierarchy { Slug = "slug" }],
        };

        var expectedContexts = new List<string>
        {
            "http://tbc.org/iiif-repository/1/context.json",
            "http://iiif.io/api/presentation/3/context.json"
        };
        
        // Act
        var result = iiifManifest.SetGeneratedFields(dbManifest, pathGenerator, settingsBasedPathGenerator);

        // Assert
        result.Context.As<List<string>>().Should().BeEquivalentTo(expectedContexts);
    }
    
    [Fact]
    public void SetGeneratedFields_SetsId()
    {
        // Arrange
        var iiifManifest = new PresentationManifest();
        var dbManifest = new DBManifest
        {
            CustomerId = 123,
            Created = DateTime.UtcNow,
            Modified = DateTime.UtcNow,
            Id = "id",
            Hierarchy = [new Hierarchy
            {
                Slug = "slug", 
                FullPath = "slug",
                CustomerId = 123
            }],
        };
        
        // Act
        var result = iiifManifest.SetGeneratedFields(dbManifest, pathGenerator, settingsBasedPathGenerator);

        // Assert
        result.Id.Should().Be("http://base/123/manifests/id");
        result.PublicId.Should().Be("http://base/123/slug",
            "falls back to using the host based path generator for customer 123");
    }
    
    [Fact]
    public void SetGeneratedFields_SetsRedirectedPublicId_WhenUsingSettingsBasedRedirect()
    {
        // Arrange
        var iiifManifest = new PresentationManifest();
        var dbManifest = new DBManifest
        {
            CustomerId = SettingsBasedRedirectCustomer,
            Created = DateTime.UtcNow,
            Modified = DateTime.UtcNow,
            Id = "id",
            Hierarchy = [new Hierarchy
            {
                Slug = "slug", 
                FullPath = "slug",
                CustomerId = SettingsBasedRedirectCustomer
            }],
        };
        
        // Act
        var result = iiifManifest.SetGeneratedFields(dbManifest, pathGenerator, settingsBasedPathGenerator);

        // Assert
        result.Id.Should().Be($"http://base/{SettingsBasedRedirectCustomer}/manifests/id");
        result.PublicId.Should().Be($"https://settings-based:7230/{SettingsBasedRedirectCustomer}/slug",
            "different host due to using the settings based path generator");
    }
    
    [Fact]
    public void SetGeneratedFields_SetsAuditFields()
    {
        // Arrange
        var iiifManifest = new PresentationManifest();
        var dbManifest = new DBManifest
        {
            CustomerId = 123,
            Created = DateTime.UtcNow,
            Modified = DateTime.UtcNow.AddDays(1),
            CreatedBy = "creator",
            ModifiedBy = "modifier",
            Id = "id",
            Hierarchy = [new Hierarchy { Slug = "slug" }],
        };
        
        // Act
        var result = iiifManifest.SetGeneratedFields(dbManifest, pathGenerator, settingsBasedPathGenerator);

        // Assert
        result.Created.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(2));
        result.Modified.Should().BeCloseTo(DateTime.UtcNow.AddDays(1), TimeSpan.FromSeconds(2));
        
        result.CreatedBy.Should().Be("creator");
        result.ModifiedBy.Should().Be("modifier");
    }

    [Fact]
    public void SetGeneratedFields_SetsTags()
    {
        // Arrange
        var iiifManifest = new PresentationManifest();
        var dbManifest = new DBManifest
        {
            CustomerId = 123,
            Id = "id",
            Tags = ["some", "tags"],
            Hierarchy = [new Hierarchy { Slug = "slug" }],
        };

        // Act
        var result = iiifManifest.SetGeneratedFields(dbManifest, pathGenerator, settingsBasedPathGenerator);

        // Assert
        result.Tags.Should().Equal("some", "tags");
    }

    [Fact]
    public void SetGeneratedFields_SetsParentAndSlug_FromSingleHierarchyByDefault()
    {
        // Arrange
        var iiifManifest = new PresentationManifest
        {
            Parent = "parent-will-be-overriden",
            Slug = "slug-will-be-overriden",
        };
        var dbManifest = new DBManifest
        {
            CustomerId = 123,
            Created = DateTime.UtcNow,
            Modified = DateTime.UtcNow.AddDays(1),
            CreatedBy = "creator",
            ModifiedBy = "modifier",
            Id = "id",
            Hierarchy = [new Hierarchy { Slug = "hierarchy-slug", Parent = "hierarchy-parent" }],
        };
        
        // Act
        var result = iiifManifest.SetGeneratedFields(dbManifest, pathGenerator, settingsBasedPathGenerator);

        // Assert
        result.Slug.Should().Be("hierarchy-slug");
        result.Parent.Should().Be("http://base/0/collections/hierarchy-parent", "Always use FlatId");
    }
    
    [Fact]
    public void SetGeneratedFields_SetsParentAndSlug_FromHierarchyUsingFactory()
    {
        // Arrange
        var iiifManifest = new PresentationManifest
        {
            Parent = "parent-will-be-overriden",
            Slug = "slug-will-be-overriden",
        };
        var dbManifest = new DBManifest
        {
            CustomerId = 123,
            Created = DateTime.UtcNow,
            Modified = DateTime.UtcNow.AddDays(1),
            CreatedBy = "creator",
            ModifiedBy = "modifier",
            Id = "id",
            Hierarchy = [
                new Hierarchy { Slug = "hierarchy-slug", Parent = "hierarchy-parent" },
                new Hierarchy { Slug = "other-slug", Parent = "other-parent" },],
        };
        
        // Act
        var result =
            iiifManifest.SetGeneratedFields(dbManifest, pathGenerator, settingsBasedPathGenerator, null, manifest => manifest.Hierarchy.Last());

        // Assert
        result.Slug.Should().Be("other-slug");
        result.Parent.Should().Be("http://base/0/collections/other-parent", "Always use FlatId");
    }
    
    [Fact]
    public void SetGeneratedFields_SetsCanvasPainting_IfPresent()
    {
        // Arrange
        var iiifManifest = new PresentationManifest();
        var dbManifest = new DBManifest
        {
            CustomerId = 123,
            Created = DateTime.UtcNow,
            Modified = DateTime.UtcNow.AddDays(1),
            CreatedBy = "creator",
            ModifiedBy = "modifier",
            Id = "id",
            Hierarchy = [new Hierarchy { Slug = "slug" }],
            CanvasPaintings =
            [
                new CanvasPainting
                {
                    CanvasOriginalId = new Uri("http://example.test/canvas1"),
                    CustomerId = 123,
                    Id = "the-canvas",
                    ChoiceOrder = 10,
                    CanvasOrder = 100,
                    AssetId = new AssetId(1, 2, "assetId")
                }
            ]
        };
        
        // Act
        var result = iiifManifest.SetGeneratedFields(dbManifest, pathGenerator, settingsBasedPathGenerator);

        // Assert
        var paintedResource = result.PaintedResources.Single();
        paintedResource.CanvasPainting.CanvasId.Should().Be("http://base/123/canvases/the-canvas");
        paintedResource.CanvasPainting.ChoiceOrder.Should().Be(10);
        paintedResource.CanvasPainting.CanvasOrder.Should().Be(100);
        paintedResource.CanvasPainting.CanvasOriginalId.Should().Be("http://example.test/canvas1");

        paintedResource.Asset.GetValue("@id").ToString().Should().Be("https://dlcs.test/customers/1/spaces/2/images/assetId");
    }
    
    [Fact]
    public void SetGeneratedFields_SetsCanvasPainting_WithoutAssetId()
    {
        // Arrange
        var iiifManifest = new PresentationManifest();
        var dbManifest = new DBManifest
        {
            CustomerId = 123,
            Created = DateTime.UtcNow,
            Modified = DateTime.UtcNow.AddDays(1),
            CreatedBy = "creator",
            ModifiedBy = "modifier",
            Id = "id",
            Hierarchy = [new Hierarchy { Slug = "slug" }],
            CanvasPaintings =
            [
                new CanvasPainting
                {
                    CanvasOriginalId = new Uri("http://example.test/canvas1"),
                    CustomerId = 123,
                    Id = "the-canvas",
                    ChoiceOrder = 10,
                    CanvasOrder = 100
                }
            ]
        };
        
        // Act
        var result = iiifManifest.SetGeneratedFields(dbManifest, pathGenerator, settingsBasedPathGenerator);

        // Assert
        var paintedResource = result.PaintedResources.Single();
        paintedResource.CanvasPainting.CanvasId.Should().Be("http://base/123/canvases/the-canvas");
        paintedResource.CanvasPainting.ChoiceOrder.Should().Be(10);
        paintedResource.CanvasPainting.CanvasOrder.Should().Be(100);
        paintedResource.CanvasPainting.CanvasOriginalId.Should().Be("http://example.test/canvas1");
        paintedResource.Asset.Should().BeNull();
    }
    
    [Fact]
    public void SetGeneratedFields_SetsSpace()
    {
        // Arrange
        var iiifManifest = new PresentationManifest();
        var dbManifest = new DBManifest
        {
            CustomerId = 123,
            SpaceId = 321,
            Id = "id",
            Hierarchy = [new Hierarchy { Slug = "slug" }],
        };
        
        // Act
        var result = iiifManifest.SetGeneratedFields(dbManifest, pathGenerator, settingsBasedPathGenerator);

        // Assert
        result.Space.Should().Be("https://dlcs.test/customers/123/spaces/321");
    }

    [Fact]
    public void SetGeneratedFields_SetsPipelineFromJobs_WhenPipelineJobsPresent()
    {
        // Arrange
        var iiifManifest = new PresentationManifest();
        var dbManifest = new DBManifest
        {
            CustomerId = 1, Id = "id",
            Hierarchy = [new Hierarchy { Slug = "slug" }],
            PipelineJobs =
            [
                new PipelineJob
                {
                    ManifestId = "id", CustomerId = 1,
                    JobType = PipelineJobType.TextService,
                    Status = PipelineJobStatus.Waiting,
                    Created = DateTime.UtcNow
                }
            ]
        };

        // Act
        var result = iiifManifest.SetGeneratedFields(dbManifest, pathGenerator, settingsBasedPathGenerator);

        // Assert
        result.Pipeline.Should().ContainSingle(p => p.Name == PipelineHelper.TextPipeline.Name && p.Status == "Waiting");
        result.FinishedPipelines.Should().BeNull();
    }

    [Fact]
    public void SetGeneratedFields_ReturnsLatestJobPerType_WhenMultipleJobsOfSameType()
    {
        // Arrange
        var iiifManifest = new PresentationManifest();
        var older = DateTime.UtcNow.AddHours(-1);
        var newer = DateTime.UtcNow;
        var dbManifest = new DBManifest
        {
            CustomerId = 1, Id = "id",
            Hierarchy = [new Hierarchy { Slug = "slug" }],
            PipelineJobs =
            [
                new PipelineJob
                {
                    ManifestId = "id", CustomerId = 1,
                    JobType = PipelineJobType.TextService,
                    Status = PipelineJobStatus.Completed,
                    Created = older
                },
                new PipelineJob
                {
                    ManifestId = "id", CustomerId = 1,
                    JobType = PipelineJobType.TextService,
                    Status = PipelineJobStatus.Waiting,
                    Created = newer
                }
            ]
        };

        // Act
        var result = iiifManifest.SetGeneratedFields(dbManifest, pathGenerator, settingsBasedPathGenerator);

        // Assert
        result.Pipeline.Should().ContainSingle(p => p.Status == "Waiting", "only the most recently created job per type should appear");
        result.FinishedPipelines.Should().ContainSingle(p => p.Status == "Completed", "the superseded, terminal job moves to history");
    }

    [Fact]
    public void SetGeneratedFields_SetsWarningOnFinishedPipeline_WhenJobCompletedNoOperation()
    {
        // Arrange
        var iiifManifest = new PresentationManifest();
        var dbManifest = new DBManifest
        {
            CustomerId = 1, Id = "id",
            Hierarchy = [new Hierarchy { Slug = "slug" }],
            PipelineJobs =
            [
                new PipelineJob
                {
                    ManifestId = "id", CustomerId = 1,
                    JobType = PipelineJobType.TextService,
                    Status = PipelineJobStatus.CompletedNoOperation,
                    Warning = PipelineHelper.TextPipeline.NoTextFoundWarning,
                    Created = DateTime.UtcNow,
                    Finished = DateTime.UtcNow
                }
            ]
        };

        // Act
        var result = iiifManifest.SetGeneratedFields(dbManifest, pathGenerator, settingsBasedPathGenerator);

        // Assert
        result.FinishedPipelines.Should().ContainSingle(p =>
            p.Status == "CompletedNoOperation" && p.Warning == PipelineHelper.TextPipeline.NoTextFoundWarning);
    }

    [Fact]
    public void SetGeneratedFields_DoesNotSetPipeline_WhenNoPipelineJobs()
    {
        // Arrange
        var iiifManifest = new PresentationManifest { Pipeline = null };
        var dbManifest = new DBManifest
        {
            CustomerId = 1, Id = "id",
            Hierarchy = [new Hierarchy { Slug = "slug" }],
            PipelineJobs = null
        };

        // Act
        var result = iiifManifest.SetGeneratedFields(dbManifest, pathGenerator, settingsBasedPathGenerator);

        // Assert
        result.Pipeline.Should().BeNull();
        result.FinishedPipelines.Should().BeNull();
    }

    [Fact]
    public void SetGeneratedFields_DoesNotSetPipeline_WhenOnlyFinishedJobsExist()
    {
        // Arrange - a job that has already terminated is no longer "in-flight"
        var iiifManifest = new PresentationManifest();
        var dbManifest = new DBManifest
        {
            CustomerId = 1, Id = "id",
            Hierarchy = [new Hierarchy { Slug = "slug" }],
            PipelineJobs =
            [
                new PipelineJob
                {
                    ManifestId = "id", CustomerId = 1,
                    JobType = PipelineJobType.TextService,
                    Status = PipelineJobStatus.Completed,
                    Created = DateTime.UtcNow,
                    Finished = DateTime.UtcNow
                }
            ]
        };

        // Act
        var result = iiifManifest.SetGeneratedFields(dbManifest, pathGenerator, settingsBasedPathGenerator);

        // Assert
        result.Pipeline.Should().BeNull();
        result.FinishedPipelines.Should().ContainSingle(p => p.Status == "Completed");
    }

    [Fact]
    public void SetGeneratedFields_LimitsFinishedPipelines_ToConfiguredCount()
    {
        // Arrange
        var iiifManifest = new PresentationManifest();
        var dbManifest = new DBManifest
        {
            CustomerId = 1, Id = "id",
            Hierarchy = [new Hierarchy { Slug = "slug" }],
            PipelineJobs = Enumerable.Range(0, 5).Select(i => new PipelineJob
            {
                ManifestId = "id", CustomerId = 1,
                JobType = PipelineJobType.TextService,
                Status = PipelineJobStatus.Completed,
                Created = DateTime.UtcNow.AddMinutes(-i),
                InvocationId = (i + 1).ToString()
            }).ToList()
        };

        // Act
        var result = iiifManifest.SetGeneratedFields(dbManifest, pathGenerator, settingsBasedPathGenerator,
            finishedPipelinesLimit: 2);

        // Assert
        result.FinishedPipelines.Should().HaveCount(2)
            .And.BeInDescendingOrder(p => p.Created, "most recent history should be returned first");
    }

    [Fact]
    public void GenerateProvisionalCanvases_SetsItems_IfNotSet()
    {
        var canvasPaintings = new List<CanvasPainting>
        {
            new() { AssetId = new AssetId(1, 2, "1-i"), CanvasOrder = 0, Id = "first" },
            new()
            {
                AssetId = new AssetId(1, 2, "1-ii-b"), CanvasOrder = 1, ChoiceOrder = 2, Id = "first",
                Target = "xywh=10,100,200,200"
            },
            new()
            {
                AssetId = new AssetId(1, 2, "1-ii-a"), CanvasOrder = 1, ChoiceOrder = 1, Id = "first",
                Target = "xywh=0,0,200,200"
            },
            new()
            {
                AssetId = new AssetId(1, 2, "1-iii"), CanvasOrder = 2, Id = "first", Target = "xywh=200,400,200,200"
            },
            new() { AssetId = new AssetId(1, 2, "2"), CanvasOrder = 3, Id = "alpha" },
        };

        var expectedItems = new List<Canvas>
        {
            new()
            {
                Id = "http://base/0/canvases/first",
                Items =
                [
                    new AnnotationPage
                    {
                        Id = "http://base/0/canvases/first/annopages/0",
                        Items =
                        [
                            new PaintingAnnotation
                            {
                                Id = "http://base/0/canvases/first/annotations/0",
                                Behavior = [Behavior.Processing],
                                Target = new Canvas { Id = "http://base/0/canvases/first" },
                                Body = null,
                            },
                            new PaintingAnnotation
                            {
                                Id = "http://base/0/canvases/first/annotations/1",
                                Behavior = [Behavior.Processing],
                                Target = new Canvas { Id = "http://base/0/canvases/first#xywh=0,0,200,200" },
                                Body = new PaintingChoice(),
                            },
                            new PaintingAnnotation
                            {
                                Id = "http://base/0/canvases/first/annotations/2",
                                Behavior = [Behavior.Processing],
                                Target = new Canvas { Id = "http://base/0/canvases/first#xywh=200,400,200,200" },
                                Body = null,
                            },
                        ]
                    }
                ]
            },
            new()
            {
                Id = "http://base/0/canvases/alpha",
                Items =
                [
                    new AnnotationPage
                    {
                        Id = "http://base/0/canvases/alpha/annopages/3",
                        Items =
                        [
                            new PaintingAnnotation
                            {
                                Id = "http://base/0/canvases/alpha/annotations/3",
                                Behavior = [Behavior.Processing],
                                Target = new Canvas { Id = "http://base/0/canvases/alpha" },
                                Body = null,
                            }
                        ]
                    }
                ]
            }
        };
        
        // Act
        var result = canvasPaintings.GenerateProvisionalCanvases(pathGenerator, [], pathRewriteParser);
        
        // Assert
        for (int i = 0; i < expectedItems.Count; i++)
        {
            // Comparing individually makes errors earlier to grok
            result[i].Should().BeEquivalentTo(expectedItems[i], opts => opts.RespectingRuntimeTypes(),
                $"Item {i} should be equivalent");
        }
    }

    [Fact]
    public void GenerateProvisionalCanvases_GeneratesItemsFromCanvas_IfSetWithCanvasList()
    {
        // Arrange
        var canvasList = new List<Canvas>
        {
            ManifestTestCreator.Canvas($"http://base/0/canvases/first")
                .WithImage()
                .Build()
        };

        var canvasPaintings = new List<CanvasPainting>()
        {
            new()
            {
                CanvasOriginalId = new Uri("http://base/0/canvases/first"), CanvasOrder = 0, ChoiceOrder = 0,
                Id = "first"
            }
        };
        
        // Act
        var items = canvasPaintings.GenerateProvisionalCanvases(pathGenerator, canvasList, pathRewriteParser);

        // Assert
        var item = items.Single();
        item.Id.Should().Be("http://base/0/canvases/first");
        item.Width.Should().Be(110);
        item.Items[0].Items[0].As<PaintingAnnotation>().Body.As<Image>().Height.Should()
            .Be(100);
    }
    
    [Fact]
    public void GenerateProvisionalCanvases_MixesManifestsAndItems_IfBothSet()
    {
        var canvases = new List<Canvas>
        {
            ManifestTestCreator.Canvas($"http://base/0/canvases/first")
                .WithImage()
                .Build()
        };

        var canvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                CanvasOriginalId = new Uri("http://base/0/canvases/first"), CanvasOrder = 0, ChoiceOrder = 0,
                Id = "first"
            },
            new() { AssetId = new AssetId(1, 1, "someAsset"), CanvasOrder = 1, ChoiceOrder = 0, Id = "second" },
        };
        
        // Act
        var result = canvasPaintings.GenerateProvisionalCanvases(pathGenerator, canvases, pathRewriteParser);
        
        // Assert
        result.Should().HaveCount(2);
        result.First().Should().BeEquivalentTo(canvases.First());
        result.Last().Id.Should().Be("http://base/0/canvases/second");
    }
    
    [Fact]
    public void GenerateProvisionalCanvases_GeneratesProvisionalItem_FromMatchedPaintedResource()
    {
        var canvases = new List<Canvas>
        {
            new()
            {
                Id = "http://base/0/canvases/first",
                Homepage = []
            }
        };

        var canvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                CanvasOriginalId = new Uri("http://base/0/canvases/first"), CanvasOrder = 0, ChoiceOrder = 0,
                Id = "fromProvisional"
            }
        };
        
        // Act
        var result = canvasPaintings.GenerateProvisionalCanvases(pathGenerator, canvases, pathRewriteParser);
        
        // Assert
        result.Should().HaveCount(1);
        result.First().Items.Should().BeNull();
        result.First().Homepage.Should().NotBeNull();
    }
    
    [Fact]
    public void GenerateProvisionalCanvases_PassesBackCompletedItem_FromMatchedPaintedResource()
    {
        var canvases = new List<Canvas>
        {
            new()
            {
                Id = "http://base/0/canvases/first",
                Homepage = [],
                Items =
                [
                    new AnnotationPage
                    {
                        Items =
                        [
                            new PaintingAnnotation
                            {
                                Id = "http://base/0/canvases/first/annotations/0",
                            }
                        ]
                    }
                ]

            }
        };

        var canvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                CanvasOriginalId = new Uri("http://base/0/canvases/first"), CanvasOrder = 0, ChoiceOrder = 0,
                Id = "fromProvisional"
            }
        };
        
        // Act
        var result = canvasPaintings.GenerateProvisionalCanvases(pathGenerator, canvases, pathRewriteParser);
        
        // Assert
        result.Should().HaveCount(1);
        result.First().Items.First().Items.First().As<PaintingAnnotation>().Id.Should()
            .Be("http://base/0/canvases/first/annotations/0");
        result.First().Homepage.Should().NotBeNull();
    }
    
    [Fact]
    public void GenerateProvisionalCanvases_MixesManifestsAndItemsWithChoiceInPaintedResources_IfBothSet()
    {
        var canvases = new List<Canvas>
        {
            ManifestTestCreator.Canvas($"http://base/0/canvases/first")
                .WithImage()
                .Build()
        };

        var canvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                CanvasOriginalId = new Uri("http://base/0/canvases/first"), CanvasOrder = 0, ChoiceOrder = 0,
                Id = "first"
            },
            new() { AssetId = new AssetId(1, 1, "someAsset"), CanvasOrder = 1, ChoiceOrder = 0, Id = "second" },
            new() { AssetId = new AssetId(1, 1, "someAsset"), CanvasOrder = 1, ChoiceOrder = 1, Id = "third" },
        };
        
        // Act
        var result = canvasPaintings.GenerateProvisionalCanvases(pathGenerator, canvases, pathRewriteParser);
        
        // Assert
        result.Should().HaveCount(3);
        result.First().Should().BeEquivalentTo(canvases.First());
        result[1].Id.Should().Be("http://base/0/canvases/second");
        result.Last().Id.Should().Be("http://base/0/canvases/third");
    }
    
    [Fact]
    public void GenerateProvisionalCanvases_MixesManifestsAndItemsWithChoiceInItems_IfBothSet()
    {
        var canvases = new List<Canvas>
        {
            ManifestTestCreator.Canvas($"http://base/0/canvases/first")
                .WithImages(2)
                .Build()
        };

        var canvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                CanvasOriginalId = new Uri("http://base/0/canvases/first"), CanvasOrder = 0, ChoiceOrder = 0,
                Id = "first"
            },
            new()
            {
                CanvasOriginalId = new Uri("http://base/0/canvases/first"), CanvasOrder = 0, ChoiceOrder = 1,
                Id = "first"
            },
            new() { AssetId = new AssetId(1, 1, "someAsset"), CanvasOrder = 1, ChoiceOrder = 0, Id = "third" },
        };
        
        // Act
        var result = canvasPaintings.GenerateProvisionalCanvases(pathGenerator, canvases, pathRewriteParser);
        
        // Assert
        result.Should().HaveCount(2);
        result.First().Should().BeEquivalentTo(canvases.First());
        result.Last().Id.Should().Be("http://base/0/canvases/third");
    }
    
    [Fact]
    public void GenerateProvisionalCanvases_SetsCanvasPaintings_InCanvasThenChoiceOrder()
    {
        // Arrange
        var iiifManifest = new PresentationManifest();
        var customer = 123;

        var canvasPaintings = new List<CanvasPainting>()
        {
            new()
            {
                ChoiceOrder = 1,
                CanvasOrder = 2,
                AssetId = new AssetId(1, 2, "assetId1"),
                CustomerId = customer,
                Id = "assetId1"
            },
            new()
            {
                ChoiceOrder = 2,
                CanvasOrder = 2,
                AssetId = new AssetId(1, 2, "assetId2"),
                CustomerId = customer,
                Id = "assetId1"
            },
            new()
            {
                CanvasOrder = 1,
                AssetId = new AssetId(1, 2, "assetId3"),
                CustomerId = customer,
                Id = "assetId3"
            }
        };
        
        // Act
        var result = canvasPaintings.GenerateProvisionalCanvases(pathGenerator, [], pathRewriteParser);

        // Assert
        result.First().Items.First().Items.First().As<PaintingAnnotation>().Body.Should().BeNull();
        result.Last().Items.First().Items.First().As<PaintingAnnotation>().Body.Should()
            .BeOfType<PaintingChoice>();
    }
    
    [Theory]
    [InlineData("https://foo.com/0/canvases/foo")]
    [InlineData("foo")]
    public void GenerateProvisionalCanvases_RewritesProvisionalItemId_FromMatchedPaintedResource(string canvasId)
    {
        var canvases = new List<Canvas>
        {
            new()
            {
                Id = canvasId,
                Homepage = 
                [
                    new Image
                    {
                        Id = "https://foo.com/0/homepage/foo",
                    }
                ]
            }
        };

        var canvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                CanvasOrder = 0, ChoiceOrder = 0, Id = "foo"
            }
        };
        
        // Act
        var result = canvasPaintings.GenerateProvisionalCanvases(pathGenerator, canvases, pathRewriteParser);
        
        // Assert
        result.Should().HaveCount(1);
        var firstCanvas = result.First();
        firstCanvas.Items.First().Items.First().As<PaintingAnnotation>().Id.Should()
            .Be("http://base/0/canvases/foo/annotations/0");
        firstCanvas.Homepage.First().Id.Should().Be("https://foo.com/0/homepage/foo");
        result.First().Homepage.Should().NotBeNull();
    }
    
    [Theory]
    [InlineData("https://foo.com/123/canvases/foo")] // able to be parsed for id
    [InlineData("https://foo.com/foo")] // not able to be parsed for id
    public void GenerateProvisionalCanvases_SetsCanvasPaintings_WhenMixingItemsAndCanvaPaintingsWithNoMatching(string canvasId)
    {
        // Arrange
        var customer = 123;
        
        List<Canvas> canvases =
        [
            new()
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
                                Body = new PaintingChoice
                                {
                                    Items = (List<IPaintable>)
                                    [
                                        new Image
                                        {
                                            Id = $"{canvasId}/image/1"
                                        },
                                        new Image
                                        {
                                            Id = $"{canvasId}/image/2"
                                        }
                                    ]
                                }
                            }
                        ]
                    }
                ]
            }
        ];

        var canvasPaintings = new List<CanvasPainting>
        {
            new()
            {
                ChoiceOrder = 1,
                CanvasOrder = 1,
                CanvasOriginalId = new Uri(canvasId),
                CustomerId = customer,
                Id = "random1"
            },
            new()
            {
                ChoiceOrder = 2,
                CanvasOrder = 1,
                CanvasOriginalId = new Uri(canvasId),
                CustomerId = customer,
                Id = "random1"
            },
            new()
            {
                CanvasOrder = 2,
                AssetId = new AssetId(1, 2, "assetId3"),
                CustomerId = customer,
                Id = "assetId3"
            }
        };
        
        // Act
        var result = canvasPaintings.GenerateProvisionalCanvases(pathGenerator, canvases, pathRewriteParser);

        // Assert
        var first = result.First();
        var last = result.Last();
        
        first.AllAnnotations().First().As<PaintingAnnotation>().Body.Should().BeOfType<PaintingChoice>();
        first.Id.Should().Be(canvasId);
        last.AllAnnotations().First().As<PaintingAnnotation>().Body.Should().BeNull();
        last.Id.Should().Be("http://base/123/canvases/assetId3");
    }
}
