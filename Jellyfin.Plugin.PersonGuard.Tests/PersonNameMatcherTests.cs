using System.Text;
using Jellyfin.Plugin.PersonGuard.Configuration;
using Jellyfin.Plugin.PersonGuard.Services;
using MediaBrowser.Controller.Entities;
using Xunit;

namespace Jellyfin.Plugin.PersonGuard.Tests;

[Collection(JellyfinFileSystemCollection.Name)]
public class PersonNameMatcherTests
{
    [Theory]
    [InlineData("Person A Jr.", "Person A Jr", false)]
    [InlineData("Person \"Nick\" A", "Person  Nick  A", false)]
    [InlineData("Person A ", "Person A", false)]
    [InlineData("Original Name", "Original Name", false)]
    [InlineData("Overwritten Name", "Original Name", true)]
    [InlineData("別名", "元名前（別名）", true)]
    [InlineData("SampleA", "ＳａｍｐｌｅＡ", true)]
    public void IsSubstantialMismatch_HandlesSanitizationAndRealMismatches(
        string personName,
        string folderName,
        bool expectedMismatch)
    {
        var result = PersonNameMatcher.IsSubstantialMismatch(personName, folderName);
        Assert.Equal(expectedMismatch, result);
    }

    [Fact]
    public void IsSubstantialMismatch_AcceptsJellyfinFolderForLongDecomposedName()
    {
        var personName = string.Concat(Enumerable.Repeat("e\u0301", 100));
        var folderName = BaseItem.GetItemByNameFolderName(personName);

        Assert.NotEqual(personName, folderName);
        Assert.False(PersonNameMatcher.IsSubstantialMismatch(personName, folderName.Normalize(NormalizationForm.FormC)));
    }

    [Theory]
    [InlineData("/config/metadata/People/O/Original Name", "Original Name")]
    [InlineData("/config/metadata/People/O/Original Name/", "Original Name")]
    [InlineData(@"C:\Jellyfin\metadata\People\P\Person A Jr", "Person A Jr")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void ExtractFolderName_ExtractsLastSegment(string? path, string expected)
    {
        Assert.Equal(expected, PersonNameMatcher.ExtractFolderName(path));
    }

    [Fact]
    public void ResolveExpectedName_UsesCustomRuleFirst()
    {
        var rules = new[]
        {
            new PersonMappingRule { SourceName = "SampleA", TargetName = "ＳａｍｐｌｅＡ" }
        };

        var resolved = PersonNameMatcher.ResolveExpectedName("SampleA", "SampleA", rules);
        Assert.Equal("ＳａｍｐｌｅＡ", resolved);
    }

    [Fact]
    public void ResolveExpectedName_FallsBackToFolderName()
    {
        var resolved = PersonNameMatcher.ResolveExpectedName("Overwritten Name", "Original Name", null);
        Assert.Equal("Original Name", resolved);
    }

    [Theory]
    [InlineData("/data/library-a/movie1.mp4", "/data/library-a/", true)]
    [InlineData("/data/library-a/sub/movie1.mp4", "/data/library-a", true)]
    [InlineData("/data/library-a", "/data/library-a", true)]
    [InlineData("/data/library-a_backup/movie1.mp4", "/data/library-a", false)]
    [InlineData("/data/library-a_backup/movie1.mp4", "/data/library-a/", false)]
    [InlineData(@"D:\Media\LibraryA\movie1.mp4", "D:/Media/LibraryA/", true)]
    [InlineData(@"D:\Media\LibraryA2\movie1.mp4", "D:/Media/LibraryA", false)]
    [InlineData("/data/movies/movie1.mp4", "/", true)]
    [InlineData("", "/data/library-a", false)]
    [InlineData("/data/library-a/movie1.mp4", "", false)]
    public void MatchesPathPrefix_RespectsDirectoryBoundaries(string path, string prefix, bool expected)
    {
        Assert.Equal(expected, PersonNameMatcher.MatchesPathPrefix(path, prefix));
    }

    [Fact]
    public void FindRuleTargetName_MatchesCaseInsensitivelyAndSkipsSelfLoop()
    {
        var rules = new[]
        {
            new PersonMappingRule { SourceName = "Same", TargetName = "Same" },
            new PersonMappingRule { SourceName = "samplea", TargetName = "ＳａｍｐｌｅＡ" },
            new PersonMappingRule { SourceName = "Person A Jr", TargetName = "Person A Jr." }
        };

        Assert.Null(PersonNameMatcher.FindRuleTargetName("Same", "Same", rules));
        Assert.Equal("ＳａｍｐｌｅＡ", PersonNameMatcher.FindRuleTargetName("SampleA", "SampleA", rules));
        Assert.Equal("Person A Jr.", PersonNameMatcher.FindRuleTargetName("Person A Jr", "Person A Jr", rules));
    }
}
