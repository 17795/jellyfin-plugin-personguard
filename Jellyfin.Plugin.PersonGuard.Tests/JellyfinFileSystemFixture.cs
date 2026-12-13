using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.IO;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.PersonGuard.Tests;

[CollectionDefinition(Name)]
public sealed class JellyfinFileSystemCollection : ICollectionFixture<JellyfinFileSystemFixture>
{
    public const string Name = "Jellyfin filesystem";
}

public sealed class JellyfinFileSystemFixture : IDisposable
{
    private readonly IFileSystem _previousFileSystem = BaseItem.FileSystem;

    public JellyfinFileSystemFixture()
    {
        var fileSystem = new Mock<IFileSystem>();
        fileSystem.Setup(fs => fs.GetValidFilename(It.IsAny<string>())).Returns((string name) => name);
        fileSystem.Setup(fs => fs.GetValidFilename("Person \"Nick\" A")).Returns("Person  Nick  A");
        BaseItem.FileSystem = fileSystem.Object;
    }

    public void Dispose() => BaseItem.FileSystem = _previousFileSystem;
}
