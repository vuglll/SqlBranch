using SqlBranch.Core.Images;
using SqlBranch.Core.Tests.Fakes;

namespace SqlBranch.Core.Tests.Images;

public sealed class Format2PoolTests
{
    [Fact]
    public async Task Two_versions_written_by_the_helper_read_back_through_the_catalog()
    {
        var world = new CliWorld();
        Format2Pool.Apply(world);
        world.WithEngine();
        var files = new Format2Pool.ImageFiles();
        var first = Format2Pool.VersionId("shop");
        var second = Format2Pool.VersionId("shop", "20261202T090000000Z");
        files.AddVersion(ArchiveCrafter.Manifest("shop", new ImageFile("data", "one.mdf", "data", 42)), first);
        files.AddVersion(ArchiveCrafter.Manifest("shop", new ImageFile("data", "two.mdf", "data", 84)), second);
        world.Runtime.ExecHandler = (_, command) => files.Apply(command[2]) ?? FakeContainerRuntime.Ok();

        var old = await ImageCatalog.ReadVersionAsync(world.Runtime, world.Services().EngineName, "shop", first, CancellationToken.None);
        var current = await ImageCatalog.ReadVersionAsync(world.Runtime, world.Services().EngineName, "shop", null, CancellationToken.None);

        Assert.NotNull(old);
        Assert.Equal(first, old.Id);
        Assert.Equal(".", old.Directory);
        Assert.Equal("one.mdf", Assert.Single(old.Manifest.Files).FileName);
        Assert.NotNull(current);
        Assert.Equal(second, current.Id);
        Assert.Equal($"versions/{second}", current.Directory);
        Assert.Equal("two.mdf", Assert.Single(current.Manifest.Files).FileName);
    }
}
