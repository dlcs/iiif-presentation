using Models.Database;
using Models.Database.Collections;
using Models.Database.General;
using Models.DLCS;

namespace Models.Tests.Database.Collections;

public class ManifestXTests
{
    [Fact]
    public void IsItemsOnly_True_IfNoCanvasPaintingsOrBatches()
        => CreateManifest().IsItemsOnly().Should().BeTrue();

    [Fact]
    public void IsItemsOnly_True_IfCanvasPaintingsFromItems_IncludingManagedAssets()
    {
        var manifest = CreateManifest(
            ItemsCanvasPainting(),
            ItemsCanvasPainting(new AssetId(1, 2, "managed")));

        manifest.IsItemsOnly().Should().BeTrue();
    }

    [Fact]
    public void IsItemsOnly_True_IfOnlyAssetBatches()
    {
        var manifest = CreateManifest(ItemsCanvasPainting(new AssetId(1, 2, "managed")));
        manifest.Batches = [new Batch { Id = 1, ManifestId = "manifest", DeliverableType = DeliverableType.Asset }];

        manifest.IsItemsOnly().Should().BeTrue();
    }

    [Fact]
    public void IsItemsOnly_False_IfAnyCanvasPaintingFromPaintedResources()
    {
        var manifest = CreateManifest(
            ItemsCanvasPainting(),
            new CanvasPainting { Id = "painted", AssetId = new AssetId(1, 2, "painted") });

        manifest.IsItemsOnly().Should().BeFalse();
    }

    [Fact]
    public void IsItemsOnly_False_IfAdjunctBatch()
    {
        var manifest = CreateManifest(ItemsCanvasPainting());
        manifest.Batches = [new Batch { Id = 1, ManifestId = "manifest", DeliverableType = DeliverableType.Adjunct }];

        manifest.IsItemsOnly().Should().BeFalse();
    }

    private static Manifest CreateManifest(params CanvasPainting[] canvasPaintings)
        => new() { Id = "manifest", CustomerId = 1, CanvasPaintings = canvasPaintings.ToList() };

    private static CanvasPainting ItemsCanvasPainting(AssetId? assetId = null)
        => new()
        {
            Id = Guid.NewGuid().ToString(),
            CanvasOriginalId = new Uri($"https://example.org/canvases/{Guid.NewGuid()}"),
            AssetId = assetId
        };
}
