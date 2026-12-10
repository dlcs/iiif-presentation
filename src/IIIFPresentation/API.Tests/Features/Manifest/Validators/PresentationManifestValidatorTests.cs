using API.Features.Manifest.Validators;
using API.Settings;
using AWS.Settings;
using Core.IIIF;
using DLCS;
using Services.Manifests.Settings;
using FluentValidation.TestHelper;
using IIIF.Presentation.V3;
using Microsoft.Extensions.Options;
using Models.API.Manifest;
using Models.API.Manifest.Pipelines;
using Models.DLCS;
using Newtonsoft.Json.Linq;

namespace API.Tests.Features.Manifest.Validators;

public class PresentationManifestValidatorTests
{
    private readonly PresentationManifestValidator sut = new(Options.Create(new ServicesSettings()),
        Options.Create(new ApiSettings
        {
            AWS = new AWSSettings(),
            DLCS = new DlcsSettings { ApiUri = new Uri("https://localhost") }
        }));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Slug_Required(string? slug)
    {
        var manifest = new PresentationManifest { Slug = slug };
        
        var result = sut.TestValidate(manifest);
        result.ShouldHaveValidationErrorFor(m => m.Slug);
    }
    
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Parent_Required(string? parent)
    {
        var manifest = new PresentationManifest { Parent = parent };
        
        var result = sut.TestValidate(manifest);
        result.ShouldHaveValidationErrorFor(m => m.Parent);
    }
    
    [Fact]
    public void CanvasPaintingAndItems_Manifest_NoErrorWhenMixedContent()
    {
        var manifest = new PresentationManifest
        {
            Items =
            [
                new()
                {
                    Id = "someId",
                }
            ],
            PaintedResources =
            [
                new()
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId"
                    }
                }
            ],
        };
        
        var result = sut.TestValidate(manifest);
        result.ShouldNotHaveValidationErrorFor(m => m.Items);
    }
    
    [Fact]
    public void PaintedResource_Manifest_ErrorWhenDuplicateChoiceWithCanvasOrder()
    {
        var manifest = new PresentationManifest
        {
            PaintedResources =
            [
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-1",
                        CanvasOrder = 1,
                        ChoiceOrder = 1
                    }
                },
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-2",
                        CanvasOrder = 1,
                        ChoiceOrder = 1
                    }
                }
            ],
        };
        
        var result = sut.TestValidate(manifest);
        result.ShouldHaveValidationErrorFor(m => m.PaintedResources)
            .WithErrorMessage("'choiceOrder' cannot be a duplicate within a 'canvasOrder'");
    }
    
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void PaintedResource_Manifest_ErrorWhenChoiceOrderNotValid(int choiceOrder)
    {
        var manifest = new PresentationManifest
        {
            PaintedResources =
            [
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-1",
                        ChoiceOrder = choiceOrder
                    }
                }
            ],
        };
        
        var result = sut.TestValidate(manifest);
        result.ShouldHaveValidationErrorFor(m => m.PaintedResources)
            .WithErrorMessage("Canvases cannot have a 'choiceOrder' of 0 or less");
    }
    
    [Fact]
    public void PaintedResource_Manifest_NoErrorWhenNoDuplicateChoiceWithCanvasOrder()
    {
        var manifest = new PresentationManifest
        {
            PaintedResources =
            [
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-1",
                        CanvasOrder = 1
                    }
                },
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-2",
                        CanvasOrder = 2
                    }
                }
            ],
        };
        
        var result = sut.TestValidate(manifest);
        result.ShouldNotHaveValidationErrorFor(m => m.PaintedResources);
    }
    
    [Fact]
    public void PaintedResource_Manifest_ErrorWhenNoChoiceWithCanvasOrder()
    {
        var manifest = new PresentationManifest
        {
            PaintedResources =
            [
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-1",
                        CanvasOrder = 1
                    }
                },
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-2",
                        CanvasOrder = 1
                    }
                },
            ],
        };
        
        var result = sut.TestValidate(manifest);
        result.ShouldHaveValidationErrorFor(m => m.PaintedResources)
            .WithErrorMessage("Canvases that share 'canvasOrder' must have same 'canvasId'");
    }
    
    [Fact]
    public void CanvasPaintingAndItems_Manifest_NoErrorWhenNoChoiceWithIndividualCanvasOrder()
    {
        var manifest = new PresentationManifest
        {
            PaintedResources =
            [
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting()
                    {
                        CanvasId = "someCanvasId-1",
                        CanvasOrder = 1
                    }
                },
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting()
                    {
                        CanvasId = "someCanvasId-2",
                        CanvasOrder = 2
                    }
                }
            ],
        };
        
        var result = sut.TestValidate(manifest);
        result.ShouldNotHaveValidationErrorFor(m => m.PaintedResources);
    }

    [Fact]
    public void CanvasPainting_WithStaticSize_NoErrorWhenBothValues()
    {
        var manifest = new PresentationManifest
        {
            PaintedResources =
            [
                new PaintedResource
                {
                    CanvasPainting = new()
                    {
                        CanvasId = "someCanvasId-2137",
                        StaticWidth = 100,
                        StaticHeight = 100
                    }
                }
            ]
        };

        var result = sut.TestValidate(manifest);
        result.ShouldNotHaveValidationErrorFor(m => m.PaintedResources);
    }

    [Fact]
    public void CanvasPainting_WithStaticSize_ErrorWhenOneMissing()
    {
        var manifest = new PresentationManifest
        {
            PaintedResources =
            [
                new PaintedResource
                {
                    CanvasPainting = new()
                    {
                        CanvasId = "someCanvasId-2137",
                        StaticWidth = 100
                    }
                }
            ]
        };

        var result = sut.TestValidate(manifest);
        result.ShouldHaveValidationErrorFor(m => m.PaintedResources);
    }
    
    [Fact]
    public void CanvasPaintingAndItems_Manifest_NoErrorWhenNoChoiceNoCanvasMultiple()
    {
        var manifest = new PresentationManifest
        {
            PaintedResources =
            [
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-1"
                    }
                },

                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-2",
                    }
                }
            ],
        };
        
        var result = sut.TestValidate(manifest);
        result.ShouldNotHaveValidationErrorFor(m => m.PaintedResources);
    }
    
    [Fact]
    public void CanvasPaintingAndItems_Manifest_ErrorWhenNotEveryItemHasCanvasOrder()
    {
        var manifest = new PresentationManifest
        {
            PaintedResources =
            [
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-1",
                        CanvasOrder = 1
                    }
                },

                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-2",
                    }
                }
            ],
        };
        
        var result = sut.TestValidate(manifest);
        result.ShouldHaveValidationErrorFor(m => m.PaintedResources)
            .WithErrorMessage("'canvasOrder' is required on all resources when used in at least one");
    }
    
    [Fact]
    public void CanvasPaintingAndItems_Manifest_ErrorWhenNotEveryItemHasCanvasOrder_DueToMissingCanvasPainting()
    {
        var manifest = new PresentationManifest
        {
            PaintedResources =
            [
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-1",
                        CanvasOrder = 1
                    }
                },
                new PaintedResource()
            ],
        };
        
        var result = sut.TestValidate(manifest);
        result.ShouldHaveValidationErrorFor(m => m.PaintedResources)
            .WithErrorMessage("'canvasOrder' is required on all resources when used in at least one");
    }
    
    [Fact]
    public void PaintedResource_Manifest_NoErrorWhenChoiceOfOne()
    {
        var manifest = new PresentationManifest
        {
            PaintedResources =
            [
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-1",
                        CanvasOrder = 1
                    }
                },
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-2",
                        CanvasOrder = 2
                    }
                }
            ],
        };
        
        var result = sut.TestValidate(manifest);
        result.ShouldNotHaveValidationErrorFor(m => m.PaintedResources);
    }
    
    [Fact]
    public void PaintedResource_Manifest_NoError_ForNullChoiceOrderInFilledOutChoiceConstruct()
    {
        var manifest = new PresentationManifest
        {
            PaintedResources =
            [
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-1",
                        CanvasOrder = 1,
                        ChoiceOrder = 0
                    }
                },
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-2",
                        CanvasOrder = 1,
                        ChoiceOrder = 1
                    }
                }
            ],
        };
        
        var result = sut.TestValidate(manifest);
        result.Errors.Should().NotContain(e =>
            e.ErrorMessage ==
            "'choiceOrder' must be null when there is a single painted resource with that 'canvasOrder'");
    }
    
    [Fact]
    public void PaintedResource_Manifest_ErrorWhenPositiveChoiceWithSingleCanvasOrder()
    {
        var manifest = new PresentationManifest
        {
            PaintedResources =
            [
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-1",
                        CanvasOrder = 1,
                        ChoiceOrder = 1
                    }
                }
            ],
        };
        
        var result = sut.TestValidate(manifest);
        result.ShouldHaveValidationErrorFor(m => m.PaintedResources)
            .WithErrorMessage("'choiceOrder' must be null when there is a single painted resource with that 'canvasOrder'");
    }
    
    [Fact]
    public void PaintedResource_Manifest_ErrorWhenPositiveChoiceWithSingleCanvasOrder_NoCanvasOrderSet()
    {
        var manifest = new PresentationManifest
        {
            PaintedResources =
            [
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-1",
                        ChoiceOrder = 1
                    }
                }
            ],
        };
        
        var result = sut.TestValidate(manifest);
        result.ShouldHaveValidationErrorFor(m => m.PaintedResources)
            .WithErrorMessage("'choiceOrder' must be null when there is a single painted resource with that 'canvasOrder'");
    }
    
    [Fact]
    public void PaintedResource_Manifest_ErrorWhenNullChoiceOrder_InChoice()
    {
        var manifest = new PresentationManifest
        {
            PaintedResources =
            [
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-1",
                        CanvasOrder = 1
                    }
                },
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasId = "someCanvasId-1",
                        CanvasOrder = 1
                    }
                }
            ],
        };
        
        var result = sut.TestValidate(manifest);
        result.ShouldHaveValidationErrorFor(m => m.PaintedResources)
            .WithErrorMessage("Painted resources cannot have a null 'choiceOrder' within a detected choice construct");
    }
    
    [Fact]
    public void PaintedResource_Manifest_ErrorWhenNullChoiceOrder_InChoice_NoCanvasId()
    {
        // https://github.com/dlcs/iiif-presentation/issues/649 - resources sharing a 'canvasOrder' with no
        // 'canvasId' set on either should still be rejected when 'choiceOrder' is missing
        var manifest = new PresentationManifest
        {
            PaintedResources =
            [
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasOrder = 0
                    }
                },
                new PaintedResource
                {
                    CanvasPainting = new CanvasPainting
                    {
                        CanvasOrder = 0
                    }
                }
            ],
        };

        var result = sut.TestValidate(manifest);
        result.ShouldHaveValidationErrorFor(m => m.PaintedResources)
            .WithErrorMessage("Painted resources cannot have a null 'choiceOrder' within a detected choice construct");
    }

    [Fact]
    public void PaintedResource_Manifest_Error_WhenDuplicateCanvasId()
    {
        var manifest = new PresentationManifest
        {
            Items =
            [
                new Canvas
                {
                    Id = "someCanvasId-1"
                },
                new Canvas
                {
                    Id = "someCanvasId-1"
                }
            ]
        };

        var result = sut.TestValidate(manifest);
        result.ShouldHaveValidationErrorFor(m => m.Items)
            .WithErrorMessage("The id in 'items' contains duplicates, which is not allowed");
    }

    [Fact]
    public void PaintedResource_Manifest_NoError_WhenValidAdjunct()
    {
        var manifest = new PresentationManifest
        {
            Slug = "test",
            Parent = "https://example.com/root",
            PaintedResources =
            [
                new PaintedResource
                {
                    Asset = new JObject
                    {
                        ["id"] = "1/1/asset",
                        [AssetProperties.Adjuncts] = new JArray
                        {
                            new JObject
                            {
                                [AdjunctProperties.Id] = "my-adjunct",
                                ["property"] = "https://example.com"
                            }
                        }
                    }
                }
            ]
        };

        var result = sut.TestValidate(manifest);
        result.ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void PaintedResource_Manifest_Error_WhenInvalidAdjunct()
    {
        var manifest = new PresentationManifest
        {
            Slug = "test",
            Parent = "https://example.com/root",
            PaintedResources =
            [
                new PaintedResource
                {
                    Asset = new JObject
                    {
                        ["id"] = "1/1/asset",
                        [AssetProperties.Adjuncts] = new JArray
                        {
                            new JObject
                            {
                                ["property"] = "https://example.com"
                            }
                        }
                    }
                }
            ]
        };

        var result = sut.TestValidate(manifest);
        result.Errors.Should().Contain(e => e.ErrorMessage == "Adjunct 'id' must not be empty");
    }

    [Fact]
    public void ManifestAdjuncts_NoError_WhenValidAdjunct()
    {
        var manifest = new PresentationManifest
        {
            Slug = "test",
            Parent = "https://example.com/root",
            Adjuncts =
            [
                new JObject
                {
                    [AdjunctProperties.Id] = "manifest-adjunct",
                    ["mediaType"] = "text/xml"
                }
            ]
        };

        var result = sut.TestValidate(manifest);
        result.ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void ManifestAdjuncts_NoError_WhenAdjunctsNull()
    {
        var manifest = new PresentationManifest
        {
            Slug = "test",
            Parent = "https://example.com/root",
            Adjuncts = null
        };

        var result = sut.TestValidate(manifest);
        result.ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void ManifestAdjuncts_NoError_WhenAdjunctsEmpty()
    {
        var manifest = new PresentationManifest
        {
            Slug = "test",
            Parent = "https://example.com/root",
            Adjuncts = []
        };

        var result = sut.TestValidate(manifest);
        result.ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void ManifestAdjuncts_Error_WhenAdjunctHasNoId()
    {
        var manifest = new PresentationManifest
        {
            Slug = "test",
            Parent = "https://example.com/root",
            Adjuncts =
            [
                new JObject
                {
                    ["mediaType"] = "text/xml"
                }
            ]
        };

        var result = sut.TestValidate(manifest);
        result.Errors.Should().Contain(e => e.ErrorMessage == "Adjunct 'id' must not be empty");
    }

    [Theory]
    [InlineData("foo/bar")]
    [InlineData("foo\\bar")]
    public void ManifestAdjuncts_Error_WhenAdjunctIdHasProhibitedCharacters(string adjunctId)
    {
        var manifest = new PresentationManifest
        {
            Slug = "test",
            Parent = "https://example.com/root",
            Adjuncts =
            [
                new JObject
                {
                    [AdjunctProperties.Id] = adjunctId
                }
            ]
        };

        var result = sut.TestValidate(manifest);
        result.Errors.Should().Contain(e => e.ErrorMessage.StartsWith("Adjunct 'id' contains a prohibited character"));
    }

    [Fact]
    public void ManifestAdjuncts_Error_WhenAdjunctHasAssetProperty()
    {
        var manifest = new PresentationManifest
        {
            Slug = "test",
            Parent = "https://example.com/root",
            Adjuncts =
            [
                new JObject
                {
                    [AdjunctProperties.Id] = "mets.xml",
                    [AssetProperties.Asset] = "1/0/Manifest_some-id"
                }
            ]
        };

        var result = sut.TestValidate(manifest);
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("'asset'"));
    }

    private static PresentationManifest ManifestWithTextPipeline(List<string>? output = null,
        string? pdfCoverPage = null, string name = "text") => new()
    {
        Slug = "test",
        Parent = "https://example.com/root",
        Pipeline =
        [
            new PipelineItem
            {
                Name = name,
                Config = new TextPipelineConfig
                {
                    Action = "Index",
                    Output = output,
                    PdfCoverPage = pdfCoverPage
                }
            }
        ]
    };

    // Deserialises via the same path as incoming requests, so "config" binds exactly as it would for real
    private static async Task<PresentationManifest> ManifestWithTextPipelineConfigJson(string configJson) =>
        (await $$"""
                 {
                     "type": "Manifest",
                     "slug": "test",
                     "parent": "https://example.com/root",
                     "pipeline": [ { "name": "text", "config": {{configJson}} } ]
                 }
                 """.ToPresentation<PresentationManifest>())!;

    [Theory]
    [InlineData("flurb", "Index")] // unknown pipeline name
    [InlineData("text", "Process")] // known pipeline name, but unknown action
    public void Pipeline_Error_WhenPipelineUnknown(string name, string action)
    {
        var manifest = new PresentationManifest
        {
            Slug = "test",
            Parent = "https://example.com/root",
            Pipeline = [new PipelineItem { Name = name, Config = new PipelineConfig { Action = action } }]
        };

        var result = sut.TestValidate(manifest);
        result.Errors.Should().ContainSingle(e => e.ErrorMessage.StartsWith("'pipeline' contains an unknown pipeline"));
    }

    [Fact]
    public void TextPipeline_NoError_WhenOutputAndPdfCoverPageNotProvided()
    {
        var result = sut.TestValidate(ManifestWithTextPipeline());
        result.Errors.Should().NotContain(e => e.PropertyName.StartsWith("Pipeline"));
    }

    [Theory]
    [InlineData("All")]
    [InlineData("search")]
    [InlineData("Search", "Pdf", "Figures")]
    [InlineData("All", "Figures")]
    public void TextPipeline_NoError_WhenOutputValuesKnown(params string[] output)
    {
        var result = sut.TestValidate(ManifestWithTextPipeline(output.ToList()));
        result.Errors.Should().NotContain(e => e.PropertyName.StartsWith("Pipeline"));
    }

    [Theory]
    [InlineData("Thumbnails")]
    [InlineData("Search", "None")]
    [InlineData("All", "Unknown")]
    [InlineData("Autocomplete")]
    [InlineData("Search", "autocomplete")]
    public void TextPipeline_Error_WhenOutputContainsUnknownValue(params string[] output)
    {
        var result = sut.TestValidate(ManifestWithTextPipeline(output.ToList()));
        result.Errors.Should().ContainSingle(e => e.ErrorMessage.StartsWith("'output' contains an unknown value"));
    }

    [Fact]
    public void TextPipeline_Error_WhenOutputEmpty()
    {
        var result = sut.TestValidate(ManifestWithTextPipeline([]));
        result.Errors.Should().ContainSingle(e => e.ErrorMessage.StartsWith("'output' must contain at least one value"));
    }

    [Theory]
    [InlineData("TextAugmented")]
    [InlineData("textaugmented")]
    [InlineData("TextAugmented", "TEXTAUGMENTED")]
    public void TextPipeline_Error_WhenOutputIsOnlyTextAugmented(params string[] output)
    {
        var result = sut.TestValidate(ManifestWithTextPipeline(output.ToList()));
        result.Errors.Should().ContainSingle(e => e.ErrorMessage == "'output' cannot contain only 'TextAugmented'");
    }

    [Theory]
    [InlineData("Search", "TextAugmented")]
    [InlineData("All", "TextAugmented")]
    public void TextPipeline_NoError_WhenTextAugmentedCombinedWithOtherValues(params string[] output)
    {
        var result = sut.TestValidate(ManifestWithTextPipeline(output.ToList()));
        result.Errors.Should().NotContain(e => e.PropertyName.StartsWith("Pipeline"));
    }

    [Fact]
    public void TextPipeline_Error_WhenOnlyTextAugmentedAndPdfCoverPage()
    {
        // pdfCoverPage adds Pdf when building the job, but 'output' itself is still only TextAugmented
        var result = sut.TestValidate(ManifestWithTextPipeline(["TextAugmented"], "https://cover.page/sample.pdf"));
        result.Errors.Should().ContainSingle(e => e.ErrorMessage == "'output' cannot contain only 'TextAugmented'");
    }

    [Theory]
    [InlineData("http://cover.page/sample.pdf")]
    [InlineData("https://cover.page/sample.pdf")]
    public void TextPipeline_NoError_WhenPdfCoverPageIsHttpUri(string pdfCoverPage)
    {
        var result = sut.TestValidate(ManifestWithTextPipeline(pdfCoverPage: pdfCoverPage));
        result.Errors.Should().NotContain(e => e.PropertyName.StartsWith("Pipeline"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-uri")]
    [InlineData("/relative/cover.pdf")]
    [InlineData("s3://bucket/cover.pdf")]
    [InlineData("file:///cover.pdf")]
    public void TextPipeline_Error_WhenPdfCoverPageIsNotHttpUri(string pdfCoverPage)
    {
        var result = sut.TestValidate(ManifestWithTextPipeline(pdfCoverPage: pdfCoverPage));
        result.Errors.Should().ContainSingle(e => e.ErrorMessage == "'pdfCoverPage' must be an absolute http(s) URI");
    }

    [Fact]
    public void TextPipeline_ConfigNotValidated_ForNonTextPipeline()
    {
        var result = sut.TestValidate(ManifestWithTextPipeline(["Thumbnails"], "not-a-uri", name: "other"));
        result.Errors.Should().ContainSingle(e => e.PropertyName.StartsWith("Pipeline"))
            .Which.ErrorMessage.Should().StartWith("'pipeline' contains an unknown pipeline",
                "the pipeline is unknown, but its config isn't validated as a text pipeline's");
    }

    [Theory]
    [InlineData("""{ "action": "Index" }""")]
    [InlineData("""{ "action": "Index", "output": ["All"] }""")]
    [InlineData("""{ "action": "Index", "output": ["Search"] }""")]
    [InlineData("""{ "action": "Index", "output": ["Search"], "pdfCoverPage": "http://cover.page/sample.pdf" }""")]
    [InlineData("""{ "Action": "Index", "Output": ["Search"], "PDFCoverPage": "http://cover.page/sample.pdf" }""")]
    public async Task TextPipeline_NoError_ForValidConfigJson(string configJson)
    {
        var result = sut.TestValidate(await ManifestWithTextPipelineConfigJson(configJson));
        result.Errors.Should().NotContain(e => e.PropertyName.StartsWith("Pipeline"));
    }

    [Theory]
    [InlineData("""{ "action": "Index", "outptu": ["Search"] }""")]
    [InlineData("""{ "action": "Index", "output": ["Search"], "coverPage": "http://cover.page/sample.pdf" }""")]
    public async Task TextPipeline_NoError_WhenConfigHasUnknownProperty(string configJson)
    {
        var result = sut.TestValidate(await ManifestWithTextPipelineConfigJson(configJson));
        result.Errors.Should().NotContain(e => e.PropertyName.StartsWith("Pipeline"));
    }

    [Theory]
    [InlineData("""{ "action": "Index", "output": "Search" }""")]
    [InlineData("""{ "action": "Index", "output": [["Search"]] }""")]
    [InlineData("""{ "action": "Index", "pdfCoverPage": ["http://cover.page/sample.pdf"] }""")]
    [InlineData("""{ "action": "Index", "pdfCoverPage": { "id": "http://cover.page/sample.pdf" } }""")]
    public async Task TextPipeline_Error_WhenSettingHasWrongType(string configJson)
    {
        var result = sut.TestValidate(await ManifestWithTextPipelineConfigJson(configJson));
        result.Errors.Should().ContainSingle(e =>
            e.ErrorMessage == "'output' must be a list of strings and 'pdfCoverPage' must be a string");
    }

    [Fact]
    public async Task TextPipeline_ConfigNotValidated_ForNonTextPipelineJson()
    {
        var manifest = (await """
                               {
                                   "type": "Manifest",
                                   "slug": "test",
                                   "parent": "https://example.com/root",
                                   "pipeline": [ { "name": "ocr", "config": { "action": "Index", "anything": 1 } } ]
                               }
                               """.ToPresentation<PresentationManifest>())!;

        var result = sut.TestValidate(manifest);
        result.Errors.Should().ContainSingle(e => e.PropertyName.StartsWith("Pipeline"))
            .Which.ErrorMessage.Should().StartWith("'pipeline' contains an unknown pipeline",
                "the pipeline is unknown, but its config isn't validated as a text pipeline's");
    }
}
