using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.PersonGuard.Api;
using Jellyfin.Plugin.PersonGuard.Configuration;
using Jellyfin.Plugin.PersonGuard.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.PersonGuard.Tests;

public class PersonGuardEngineTests
{
    private sealed class FakeConfigProvider : IPersonGuardConfigProvider
    {
        public PluginConfiguration Config { get; set; } = new();
        public int MergeSnapshotCalls { get; private set; }

        public PluginConfiguration GetConfiguration() => Config;

        public IReadOnlyList<PersonMappingRule> GetNameMappingRulesSnapshot() =>
            Config.NameMappingRules.Select(r => new PersonMappingRule { SourceName = r.SourceName, TargetName = r.TargetName }).ToList();

        public IReadOnlyList<PersonMappingRule> GetMergeRemapRulesSnapshot()
        {
            MergeSnapshotCalls++;
            return Config.MergeRemapRules.Select(r => new PersonMappingRule { SourceName = r.SourceName, TargetName = r.TargetName }).ToList();
        }

        public bool HasMergeRemapRules() => Config.MergeRemapRules != null && Config.MergeRemapRules.Count > 0;

        public void AddOrUpdateMergeRemapRule(string sourceName, string targetName)
        {
            var existing = Config.MergeRemapRules.FirstOrDefault(r =>
                string.Equals(r.SourceName, sourceName, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.TargetName = targetName;
            }
            else
            {
                Config.MergeRemapRules.Add(new PersonMappingRule { SourceName = sourceName, TargetName = targetName });
            }
        }
    }

    private sealed class TestablePersonGuardEngine : PersonGuardEngine
    {
        public List<Guid> SavedRepositoryItemIds { get; } = [];

        public TestablePersonGuardEngine(
            ILibraryManager libraryManager,
            IFileSystem fileSystem,
            IPersonGuardConfigProvider configProvider)
            : base(libraryManager, fileSystem, configProvider, NullLogger<PersonGuardEngine>.Instance)
        {
        }

        protected override Task SaveItemToRepositoryAsync(BaseItem item, CancellationToken cancellationToken)
        {
            SavedRepositoryItemIds.Add(item.Id);
            return Task.CompletedTask;
        }
    }

    private static Mock<IFileSystem> CreateFileSystemMock()
    {
        var fs = new Mock<IFileSystem>();
        fs.Setup(f => f.GetValidFilename(It.IsAny<string>()))
            .Returns((string s) => PersonNameMatcher.NormalizeToFolderName(s));
        return fs;
    }

    [Fact]
    public async Task HandlePersonEventByIdAsync_RestoresProtectedPerson_LocksName_SyncsSortName_AndIsIdempotent()
    {
        var personId = Guid.NewGuid();
        var person = new Person
        {
            Id = personId,
            Name = "Overwritten Name",
            SortName = "overwritten name",
            ForcedSortName = "Overwritten Name",
            Path = "/metadata/People/O/Original Name",
            ProviderIds = new Dictionary<string, string> { { "ProviderA", "123" }, { "ProviderB", "456" } }
        };

        var lib = new Mock<ILibraryManager>();
        lib.Setup(l => l.GetItemById(personId)).Returns(person);
        lib.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
        lib.Setup(l => l.UpdateItemAsync(person, null!, ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var configProvider = new FakeConfigProvider();
        configProvider.Config.ProtectedProviders = ["ProviderA"];
        var engine = new TestablePersonGuardEngine(lib.Object, CreateFileSystemMock().Object, configProvider);

        await engine.HandlePersonEventByIdAsync(personId, CancellationToken.None);

        Assert.Equal("Original Name", person.Name);
        Assert.Contains(MetadataField.Name, person.LockedFields);
        Assert.Null(person.ForcedSortName);
        Assert.Equal("Original Name", person.SortName);
        lib.Verify(l => l.UpdateItemAsync(person, null!, ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()), Times.Once);

        // Repeat call during cooldown & after state already matches remains idempotent
        await engine.HandlePersonEventByIdAsync(personId, CancellationToken.None);
        lib.Verify(l => l.UpdateItemAsync(person, null!, ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task HandlePersonEventByIdAsync_SkipsUnprotectedPerson_AndRespectsPathPrefixBoundary()
    {
        var personId = Guid.NewGuid();
        var person = new Person
        {
            Id = personId,
            Name = "Some Backup Actor",
            Path = "/metadata/People/S/Original Name",
            ProviderIds = new Dictionary<string, string> { { "ProviderB", "999" } }
        };

        var backupMovie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Backup Movie",
            Path = "/data/library-a_backup/movie.mp4"
        };

        var lib = new Mock<ILibraryManager>();
        lib.Setup(l => l.GetItemById(personId)).Returns(person);
        lib.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([backupMovie]);

        var configProvider = new FakeConfigProvider();
        configProvider.Config.ProtectedPathPrefixes = ["/data/library-a"];

        var engine = new TestablePersonGuardEngine(lib.Object, CreateFileSystemMock().Object, configProvider);
        await engine.HandlePersonEventByIdAsync(personId, CancellationToken.None);

        Assert.Equal("Some Backup Actor", person.Name);
        lib.Verify(l => l.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RepairPersonAsync_HandlesExplicitPunctuationTarget_NoChange_NotFound_AndConflict()
    {
        var punctId = Guid.NewGuid();
        var punctPerson = new Person
        {
            Id = punctId,
            Name = "Person A Jr",
            Path = "/metadata/People/P/Person A Jr",
            LockedFields = []
        };

        var conflictSourceId = Guid.NewGuid();
        var conflictSource = new Person
        {
            Id = conflictSourceId,
            Name = "Old Name",
            Path = "/metadata/People/T/Target Exists"
        };
        var conflictExisting = new Person
        {
            Id = Guid.NewGuid(),
            Name = "Target Exists",
            Path = "/metadata/People/T/Target Exists"
        };

        var lib = new Mock<ILibraryManager>();
        lib.Setup(l => l.GetItemById(punctId)).Returns(punctPerson);
        lib.Setup(l => l.GetItemById(conflictSourceId)).Returns(conflictSource);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.Name == "Person A Jr."))).Returns([]);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.Name == "Target Exists"))).Returns([conflictExisting]);
        lib.Setup(l => l.UpdateItemAsync(It.IsAny<BaseItem>(), null!, ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var engine = new TestablePersonGuardEngine(lib.Object, CreateFileSystemMock().Object, new FakeConfigProvider());

        // 1. Explicit punctuation restoration should NOT be blocked by IsSubstantialMismatch
        var res1 = await engine.RepairPersonAsync(punctId, "Person A Jr.", CancellationToken.None);
        Assert.True(res1.Repaired);
        Assert.Equal(nameof(RepairStatus.Repaired), res1.Status);
        Assert.Equal("Person A Jr.", punctPerson.Name);
        Assert.Contains(MetadataField.Name, punctPerson.LockedFields);

        // 2. Repeating same explicit repair returns NoChange (not NotFound)
        var res2 = await engine.RepairPersonAsync(punctId, "Person A Jr.", CancellationToken.None);
        Assert.False(res2.Repaired);
        Assert.Equal(nameof(RepairStatus.NoChange), res2.Status);

        // 3. Missing ID returns NotFound
        var res3 = await engine.RepairPersonAsync(Guid.NewGuid(), null, CancellationToken.None);
        Assert.Equal(nameof(RepairStatus.NotFound), res3.Status);

        // 4. Target name owned by another Person returns Conflict without mutating source
        var res4 = await engine.RepairPersonAsync(conflictSourceId, "Target Exists", CancellationToken.None);
        Assert.False(res4.Repaired);
        Assert.Equal(nameof(RepairStatus.Conflict), res4.Status);
        Assert.Equal(conflictExisting.Id, res4.ConflictPersonId);
        Assert.Equal("Old Name", conflictSource.Name);
    }

    [Fact]
    public async Task RepairAllAsync_DefaultsToProtectedOnly_AndIncludeUnprotectedRepairsAll()
    {
        var protectedPerson = new Person
        {
            Id = Guid.NewGuid(),
            Name = "Overwritten Name",
            Path = "/metadata/People/O/Original Name",
            ProviderIds = new Dictionary<string, string> { { "ProviderA", "1" } }
        };
        var normalPerson = new Person
        {
            Id = Guid.NewGuid(),
            Name = "Localized Name",
            Path = "/metadata/People/R/Regular Person",
            ProviderIds = new Dictionary<string, string> { { "ProviderB", "2" } }
        };

        var lib = new Mock<ILibraryManager>();
        lib.Setup(l => l.GetItemById(protectedPerson.Id)).Returns(protectedPerson);
        lib.Setup(l => l.GetItemById(normalPerson.Id)).Returns(normalPerson);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.Person) && string.IsNullOrEmpty(q.Name))))
            .Returns([protectedPerson, normalPerson]);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.PersonIds.Length > 0 || !string.IsNullOrEmpty(q.Name) || !string.IsNullOrEmpty(q.Person))))
            .Returns([]);
        lib.Setup(l => l.UpdateItemAsync(It.IsAny<BaseItem>(), null!, ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var configProvider = new FakeConfigProvider();
        configProvider.Config.ProtectedProviders = ["ProviderA"];
        var engine = new TestablePersonGuardEngine(lib.Object, CreateFileSystemMock().Object, configProvider);

        var protectedOnlyResult = await engine.RepairAllAsync(includeUnprotected: false);
        Assert.Equal(1, protectedOnlyResult.RepairedCount);
        Assert.Equal(1, protectedOnlyResult.SkippedUnprotectedCount);
        Assert.Equal("Original Name", protectedPerson.Name);
        Assert.Equal("Localized Name", normalPerson.Name);

        var allResult = await engine.RepairAllAsync(includeUnprotected: true);
        Assert.Equal(1, allResult.RepairedCount);
        Assert.Equal("Regular Person", normalPerson.Name);
    }

    [Fact]
    public async Task ExecuteMergeAsync_SavesToMergeRemapRules_WithoutAffectingPersonEntityGuard()
    {
        var sourcePerson = new Person
        {
            Id = Guid.NewGuid(),
            Name = "元名前（別名）",
            Path = "/metadata/People/M/元名前（別名）",
            ProviderIds = new Dictionary<string, string> { { "ProviderA", "10" } }
        };
        var targetPerson = new Person
        {
            Id = Guid.NewGuid(),
            Name = "元名前",
            Path = "/metadata/People/M/元名前"
        };
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Film 1" };

        var peopleOnMovie = new List<PersonInfo>
        {
            new()
            {
                Name = "元名前（別名）",
                Type = PersonKind.Actor,
                Role = "Lead",
                ImageUrl = "http://old/image.jpg"
            },
            new()
            {
                Name = "VoiceActor",
                Type = PersonKind.Actor,
                Role = "Role A"
            },
            new()
            {
                Name = "VoiceActor",
                Type = PersonKind.Actor,
                Role = "Role B"
            }
        };

        var lib = new Mock<ILibraryManager>();
        lib.Setup(l => l.GetItemById(movie.Id)).Returns(movie);
        lib.Setup(l => l.GetItemById(sourcePerson.Id)).Returns(sourcePerson);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.Person == "元名前（別名）"))).Returns([movie]);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.Name == "元名前（別名）"))).Returns([sourcePerson]);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.Name == "元名前"))).Returns([targetPerson]);
        lib.Setup(l => l.GetPeople(movie)).Returns(peopleOnMovie);

        IReadOnlyList<PersonInfo>? updatedPeopleCaptured = null;
        lib.Setup(l => l.UpdatePeopleAsync(movie, It.IsAny<IReadOnlyList<PersonInfo>>(), It.IsAny<CancellationToken>()))
            .Callback<BaseItem, IReadOnlyList<PersonInfo>, CancellationToken>((_, p, _) => updatedPeopleCaptured = p)
            .Returns(Task.CompletedTask);
        lib.Setup(l => l.UpdateItemAsync(It.IsAny<BaseItem>(), null!, ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var configProvider = new FakeConfigProvider();
        configProvider.Config.ProtectedProviders = ["ProviderA"];
        var engine = new TestablePersonGuardEngine(lib.Object, CreateFileSystemMock().Object, configProvider);

        var mergeResult = await engine.ExecuteMergeAsync(
            "元名前（別名）",
            "元名前",
            deleteEmptySource: false,
            saveMappingRule: true,
            CancellationToken.None);

        Assert.Equal(1, mergeResult.UpdatedItemCount);
        Assert.True(mergeResult.SavedMappingRule);
        Assert.Contains(movie.Id, engine.SavedRepositoryItemIds);
        Assert.NotNull(updatedPeopleCaptured);
        Assert.Equal(3, updatedPeopleCaptured!.Count); // Untouched multi-role VoiceActor preserved!
        var remapped = updatedPeopleCaptured.First(p => p.Name == "元名前");
        Assert.Null(remapped.ImageUrl); // Stale ImageUrl dropped

        // Rule saved to MergeRemapRules, NOT NameMappingRules
        Assert.Single(configProvider.Config.MergeRemapRules);
        Assert.Empty(configProvider.Config.NameMappingRules);

        // Guarding sourcePerson must NOT rename it to "元名前" (no duplicate Person!)
        await engine.HandlePersonEventByIdAsync(sourcePerson.Id, CancellationToken.None);
        Assert.Equal("元名前（別名）", sourcePerson.Name);
    }

    [Fact]
    public async Task RemapItemPeopleAsync_LeavesUnmatchedMultiRoleMovieUntouched_AndDeduplicatesMatchedTarget()
    {
        var untouchedMovie = new Movie { Id = Guid.NewGuid(), Name = "Untouched" };
        var untouchedPeople = new List<PersonInfo>
        {
            new() { Name = "Actor X", Type = PersonKind.Actor, Role = "Char 1" },
            new() { Name = "Actor X", Type = PersonKind.Actor, Role = "Char 2" }
        };

        var matchedMovie = new Movie { Id = Guid.NewGuid(), Name = "Matched" };
        var matchedPeople = new List<PersonInfo>
        {
            new() { Name = "TargetActor", Type = PersonKind.Actor, Role = "Main" },
            new() { Name = "OldAlias", Type = PersonKind.Actor, Role = "Alias", ImageUrl = "http://stale" },
            new() { Name = "OtherMulti", Type = PersonKind.Actor, Role = "R1" },
            new() { Name = "OtherMulti", Type = PersonKind.Actor, Role = "R2" }
        };

        var lib = new Mock<ILibraryManager>();
        lib.Setup(l => l.GetItemById(untouchedMovie.Id)).Returns(untouchedMovie);
        lib.Setup(l => l.GetPeople(untouchedMovie)).Returns(untouchedPeople);
        lib.Setup(l => l.GetItemById(matchedMovie.Id)).Returns(matchedMovie);
        lib.Setup(l => l.GetPeople(matchedMovie)).Returns(matchedPeople);

        IReadOnlyList<PersonInfo>? capturedMatched = null;
        lib.Setup(l => l.UpdatePeopleAsync(matchedMovie, It.IsAny<IReadOnlyList<PersonInfo>>(), It.IsAny<CancellationToken>()))
            .Callback<BaseItem, IReadOnlyList<PersonInfo>, CancellationToken>((_, p, _) => capturedMatched = p)
            .Returns(Task.CompletedTask);

        var configProvider = new FakeConfigProvider();
        configProvider.Config.MergeRemapRules.Add(new PersonMappingRule { SourceName = "oldalias", TargetName = "TargetActor" });
        configProvider.Config.MergeRemapRules.Add(new PersonMappingRule { SourceName = "Self", TargetName = "Self" });

        var engine = new TestablePersonGuardEngine(lib.Object, CreateFileSystemMock().Object, configProvider);

        var untouchedChanged = await engine.RemapItemPeopleAsync(untouchedMovie, CancellationToken.None);
        Assert.False(untouchedChanged);
        lib.Verify(l => l.UpdatePeopleAsync(untouchedMovie, It.IsAny<IReadOnlyList<PersonInfo>>(), It.IsAny<CancellationToken>()), Times.Never);

        var matchedChanged = await engine.RemapItemPeopleAsync(matchedMovie, CancellationToken.None);
        Assert.True(matchedChanged);
        Assert.NotNull(capturedMatched);
        Assert.Equal(3, capturedMatched!.Count); // TargetActor deduplicated (1), OtherMulti preserved (2)
        Assert.Single(capturedMatched, p => p.Name == "TargetActor");
        Assert.Equal(2, capturedMatched.Count(p => p.Name == "OtherMulti"));
    }

    [Fact]
    public async Task ExecuteMergeAsync_RejectsSelfLoop()
    {
        var lib = new Mock<ILibraryManager>();
        var engine = new TestablePersonGuardEngine(lib.Object, CreateFileSystemMock().Object, new FakeConfigProvider());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            engine.ExecuteMergeAsync("Actor A", "actor a", false, false, CancellationToken.None));
    }

    [Fact]
    public void ScanMismatches_And_ScanUnlinkedActors_ReturnAccurateCounts_WithoutRedundantQueries()
    {
        var mismatchedPerson = new Person
        {
            Id = Guid.NewGuid(),
            Name = "Overwritten Name",
            Path = "/metadata/People/O/Original Name",
            ProviderIds = new Dictionary<string, string> { { "ProviderA", "1" } }
        };
        var movie1 = new Movie { Id = Guid.NewGuid(), Name = "M1", Path = "/data/library-a/m1.mp4" };
        var movie2 = new Movie { Id = Guid.NewGuid(), Name = "M2", Path = "/data/library-a/m2.mp4" };

        var lib = new Mock<ILibraryManager>();
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.Person))))
            .Returns([mismatchedPerson]);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.PersonIds != null && q.PersonIds.Contains(mismatchedPerson.Id))))
            .Returns([movie1]);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.Person == "Original Name")))
            .Returns([movie2]);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.Movie) && string.IsNullOrEmpty(q.Person))))
            .Returns([movie1, movie2]);
        lib.Setup(l => l.GetPeople(movie1)).Returns([new PersonInfo { Name = "Overwritten Name" }]);
        lib.Setup(l => l.GetPeople(movie2)).Returns([
            new PersonInfo { Name = "Original Name" },
            new PersonInfo { Name = "Original Name" } // Duplicate on same movie should count once
        ]);

        var configProvider = new FakeConfigProvider();
        configProvider.Config.ProtectedProviders = ["ProviderA"];
        configProvider.Config.ProtectedPathPrefixes = ["/data/library-a/"];
        var engine = new TestablePersonGuardEngine(lib.Object, CreateFileSystemMock().Object, configProvider);

        var mismatches = engine.ScanMismatches();
        Assert.Single(mismatches);
        Assert.Equal(1, mismatches[0].AffectedItemCount);
        Assert.Equal(1, mismatches[0].UnlinkedFolderItemCount);
        // Queried PersonIds once (reused for AffectedItemCount + IsProtected)
        lib.Verify(l => l.GetItemList(It.Is<InternalItemsQuery>(q =>
            q.PersonIds != null && q.PersonIds.Contains(mismatchedPerson.Id))), Times.Once);

        var unlinked = engine.ScanUnlinkedActors();
        Assert.Single(unlinked);
        Assert.Equal("Original Name", unlinked[0].ActorName);
        Assert.Equal(1, unlinked[0].ItemCount);
        Assert.Equal(["M2"], unlinked[0].SampleItems);
    }

    [Fact]
    public async Task RunScheduledGuardAsync_AvoidsNPlusOneQueriesForOrdinaryPersons()
    {
        var ordinaryPersons = Enumerable.Range(0, 20).Select(i => new Person
        {
            Id = Guid.NewGuid(),
            Name = $"Regular Actor {i}",
            Path = $"/metadata/People/R/Regular Actor {i}",
            ProviderIds = new Dictionary<string, string> { { "ProviderB", i.ToString() } }
        }).ToList();

        var protectedMovie = new Movie { Id = Guid.NewGuid(), Name = "Protected Movie", Path = "/data/library-a/a.mp4" };
        var regularMovie = new Movie { Id = Guid.NewGuid(), Name = "Regular Movie", Path = "/data/movies/b.mp4" };
        var protectedByPath = new Person
        {
            Id = Guid.NewGuid(),
            Name = "Drifted Name",
            Path = "/metadata/People/O/Original Name"
        };

        var allPersons = ordinaryPersons.Append(protectedByPath).Cast<BaseItem>().ToList();

        var lib = new Mock<ILibraryManager>();
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.Person))))
            .Returns(allPersons);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.Movie))))
            .Returns([protectedMovie, regularMovie]);
        lib.Setup(l => l.GetPeople(protectedMovie)).Returns([new PersonInfo { Name = "Drifted Name" }]);
        lib.Setup(l => l.GetItemById(protectedByPath.Id)).Returns(protectedByPath);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => !string.IsNullOrEmpty(q.Name)))).Returns([]);
        lib.Setup(l => l.UpdateItemAsync(protectedByPath, null!, ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var configProvider = new FakeConfigProvider();
        configProvider.Config.ProtectedPathPrefixes = ["/data/library-a/"];
        var engine = new TestablePersonGuardEngine(lib.Object, CreateFileSystemMock().Object, configProvider);

        var updated = await engine.RunScheduledGuardAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(1, updated);
        Assert.Equal("Original Name", protectedByPath.Name);
        // Zero per-person PersonIds queries executed!
        lib.Verify(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.PersonIds.Length > 0)), Times.Never);
    }

    [Fact]
    public async Task RemapItemPeopleAsync_PrefersExistingTargetEntry_WhenOldAliasAppearsFirst()
    {
        var realId = Guid.NewGuid();
        var movie = new Movie { Id = Guid.NewGuid(), Name = "OrderTest" };
        var people = new List<PersonInfo>
        {
            new() { Name = "OldAlias", Type = PersonKind.Actor, Role = "Stale", ImageUrl = "http://old" },
            new() { Id = realId, Name = "TargetActor", Type = PersonKind.Actor, Role = "Main", ImageUrl = "http://real" },
            new() { Id = realId, Name = "TargetActor", Type = PersonKind.Actor, Role = "Second", ImageUrl = "http://real" }
        };

        var lib = new Mock<ILibraryManager>();
        lib.Setup(l => l.GetItemById(movie.Id)).Returns(movie);
        lib.Setup(l => l.GetPeople(movie)).Returns(people);

        IReadOnlyList<PersonInfo>? captured = null;
        lib.Setup(l => l.UpdatePeopleAsync(movie, It.IsAny<IReadOnlyList<PersonInfo>>(), It.IsAny<CancellationToken>()))
            .Callback<BaseItem, IReadOnlyList<PersonInfo>, CancellationToken>((_, p, _) => captured = p)
            .Returns(Task.CompletedTask);

        var configProvider = new FakeConfigProvider();
        configProvider.Config.MergeRemapRules.Add(new PersonMappingRule { SourceName = "OldAlias", TargetName = "TargetActor" });

        var engine = new TestablePersonGuardEngine(lib.Object, CreateFileSystemMock().Object, configProvider);
        var changed = await engine.RemapItemPeopleAsync(movie, CancellationToken.None);

        Assert.True(changed);
        Assert.NotNull(captured);
        Assert.Equal(2, captured!.Count);
        Assert.All(captured, p =>
        {
            Assert.Equal("TargetActor", p.Name);
            Assert.Equal(realId, p.Id);
            Assert.Equal("http://real", p.ImageUrl);
        });
    }

    [Fact]
    public async Task RepairAllAsync_UsesExplicitEditedTargetNames_WhenItemsProvided()
    {
        var personId = Guid.NewGuid();
        var person = new Person
        {
            Id = personId,
            Name = "Wrong Name",
            Path = "/metadata/People/O/Folder Name"
        };

        var lib = new Mock<ILibraryManager>();
        lib.Setup(l => l.GetItemById(personId)).Returns(person);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => !string.IsNullOrEmpty(q.Name)))).Returns([]);
        lib.Setup(l => l.UpdateItemAsync(person, null!, ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var engine = new TestablePersonGuardEngine(lib.Object, CreateFileSystemMock().Object, new FakeConfigProvider());
        var result = await engine.RepairAllAsync(
            includeUnprotected: true,
            items: [new RepairTargetItem { PersonId = personId, TargetName = "User Edited Name" }]);

        Assert.Equal(1, result.RepairedCount);
        Assert.Equal("User Edited Name", person.Name);
    }

    [Fact]
    public async Task RepairPersonAsync_DetectsConflict_EvenWhenSelfReturnedFirstInQuery()
    {
        var selfId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        var selfPerson = new Person { Id = selfId, Name = "OldName", Path = "/metadata/People/S/SharedName" };
        var otherPerson = new Person { Id = otherId, Name = "SharedName", Path = "/metadata/People/S/SharedName" };

        var lib = new Mock<ILibraryManager>();
        lib.Setup(l => l.GetItemById(selfId)).Returns(selfPerson);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.Name == "SharedName")))
            .Returns([selfPerson, otherPerson]);

        var engine = new TestablePersonGuardEngine(lib.Object, CreateFileSystemMock().Object, new FakeConfigProvider());
        var result = await engine.RepairPersonAsync(selfId, "SharedName", CancellationToken.None);

        Assert.False(result.Repaired);
        Assert.Equal(nameof(RepairStatus.Conflict), result.Status);
        Assert.Equal(otherId, result.ConflictPersonId);
        Assert.Equal("OldName", selfPerson.Name);
    }

    [Fact]
    public async Task RunScheduledGuardAsync_ProtectsPersonMatchedByPersonInfoId()
    {
        var personId = Guid.NewGuid();
        var person = new Person
        {
            Id = personId,
            Name = "Completely Different Name",
            Path = "/metadata/People/O/Original Name",
            ProviderIds = new Dictionary<string, string> { { "ProviderB", "123" } }
        };
        var protectedMovie = new Movie { Id = Guid.NewGuid(), Name = "Protected Video", Path = "/data/library-a/video.mp4" };

        var lib = new Mock<ILibraryManager>();
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.Person) && string.IsNullOrEmpty(q.Name))))
            .Returns([person]);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.Movie))))
            .Returns([protectedMovie]);
        lib.Setup(l => l.GetPeople(protectedMovie)).Returns([new PersonInfo { Id = personId, Name = "Stale Alias" }]);
        lib.Setup(l => l.GetItemById(personId)).Returns(person);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => !string.IsNullOrEmpty(q.Name)))).Returns([]);
        lib.Setup(l => l.UpdateItemAsync(person, null!, ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var configProvider = new FakeConfigProvider();
        configProvider.Config.ProtectedPathPrefixes = ["/data/library-a/"];
        var engine = new TestablePersonGuardEngine(lib.Object, CreateFileSystemMock().Object, configProvider);
        var updated = await engine.RunScheduledGuardAsync(new Progress<double>(), CancellationToken.None);

        Assert.Equal(1, updated);
        Assert.Equal("Original Name", person.Name);
    }

    [Fact]
    public void PluginConfiguration_DefaultsProtectedRulesToEmpty()
    {
        var config = new PluginConfiguration();
        Assert.Empty(config.ProtectedProviders);
        Assert.Empty(config.ProtectedPathPrefixes);
        Assert.True(config.DeleteEmptyRemappedSources);
    }

    [Fact]
    public async Task RemapItemPeopleAsync_DeletesEmptySourcePerson_WhenEnabled()
    {
        var movie = new Movie { Id = Guid.NewGuid(), Name = "New Import" };
        var emptySourcePerson = new Person { Id = Guid.NewGuid(), Name = "OldAlias", Path = "/metadata/People/O/OldAlias" };

        var lib = new Mock<ILibraryManager>();
        lib.Setup(l => l.GetItemById(movie.Id)).Returns(movie);
        lib.Setup(l => l.GetItemById(emptySourcePerson.Id)).Returns(emptySourcePerson);
        lib.Setup(l => l.GetPeople(movie)).Returns([new PersonInfo { Name = "OldAlias", Type = PersonKind.Actor }]);
        lib.Setup(l => l.UpdatePeopleAsync(movie, It.IsAny<IReadOnlyList<PersonInfo>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.Name == "OldAlias")))
            .Returns([emptySourcePerson]);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.PersonIds.Contains(emptySourcePerson.Id))))
            .Returns([]);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.Person == "OldAlias")))
            .Returns([]);

        var configProvider = new FakeConfigProvider();
        configProvider.Config.AutoRemapOnImport = true;
        configProvider.Config.DeleteEmptyRemappedSources = true;
        configProvider.Config.MergeRemapRules.Add(new PersonMappingRule { SourceName = "OldAlias", TargetName = "CanonicalName" });

        var engine = new TestablePersonGuardEngine(lib.Object, CreateFileSystemMock().Object, configProvider);
        var changed = await engine.RemapItemPeopleAsync(movie, CancellationToken.None);

        Assert.True(changed);
        lib.Verify(l => l.DeleteItem(emptySourcePerson, It.Is<DeleteOptions>(o => !o.DeleteFileLocation), false), Times.Once);
    }

    [Fact]
    public async Task RemapItemPeopleAsync_KeepsSourcePerson_WhenDisabledOrStillReferenced()
    {
        var movie = new Movie { Id = Guid.NewGuid(), Name = "New Import" };
        var movie2 = new Movie { Id = Guid.NewGuid(), Name = "New Import 2" };
        var otherMovie = new Movie { Id = Guid.NewGuid(), Name = "Other Movie" };
        var sourcePerson = new Person { Id = Guid.NewGuid(), Name = "OldAlias", Path = "/metadata/People/O/OldAlias" };

        var lib = new Mock<ILibraryManager>();
        lib.Setup(l => l.GetItemById(movie.Id)).Returns(movie);
        lib.Setup(l => l.GetItemById(movie2.Id)).Returns(movie2);
        lib.Setup(l => l.GetItemById(sourcePerson.Id)).Returns(sourcePerson);
        lib.Setup(l => l.GetPeople(movie)).Returns([new PersonInfo { Name = "OldAlias", Type = PersonKind.Actor }]);
        lib.Setup(l => l.GetPeople(movie2)).Returns([new PersonInfo { Name = "OldAlias", Type = PersonKind.Actor }]);
        lib.Setup(l => l.UpdatePeopleAsync(It.IsAny<BaseItem>(), It.IsAny<IReadOnlyList<PersonInfo>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.Name == "OldAlias")))
            .Returns([sourcePerson]);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.PersonIds.Contains(sourcePerson.Id))))
            .Returns([]);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.Person == "OldAlias")))
            .Returns([otherMovie]);

        var configProvider = new FakeConfigProvider();
        configProvider.Config.AutoRemapOnImport = true;
        configProvider.Config.DeleteEmptyRemappedSources = false;
        configProvider.Config.MergeRemapRules.Add(new PersonMappingRule { SourceName = "OldAlias", TargetName = "CanonicalName" });

        var engine = new TestablePersonGuardEngine(lib.Object, CreateFileSystemMock().Object, configProvider);
        var changed1 = await engine.RemapItemPeopleAsync(movie, CancellationToken.None);
        Assert.True(changed1);
        lib.Verify(l => l.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>(), It.IsAny<bool>()), Times.Never);

        // Distinct movie2 avoids cooldown; still-referenced sourcePerson must NOT be deleted
        configProvider.Config.DeleteEmptyRemappedSources = true;
        var changed2 = await engine.RemapItemPeopleAsync(movie2, CancellationToken.None);
        Assert.True(changed2);
        lib.Verify(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.Person == "OldAlias")), Times.Once);
        lib.Verify(l => l.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task RemapItemPeopleAsync_SkipsDeletingSource_WhenItIsTargetOfAnotherRule()
    {
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Chain Movie" };
        var personB = new Person { Id = Guid.NewGuid(), Name = "B", Path = "/metadata/People/B/B" };

        var lib = new Mock<ILibraryManager>();
        lib.Setup(l => l.GetItemById(movie.Id)).Returns(movie);
        lib.Setup(l => l.GetItemById(personB.Id)).Returns(personB);
        lib.Setup(l => l.GetPeople(movie)).Returns([new PersonInfo { Name = "B", Type = PersonKind.Actor }]);
        lib.Setup(l => l.UpdatePeopleAsync(movie, It.IsAny<IReadOnlyList<PersonInfo>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.Name == "B"))).Returns([personB]);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.PersonIds.Contains(personB.Id)))).Returns([]);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.Person == "B"))).Returns([]);

        var configProvider = new FakeConfigProvider();
        configProvider.Config.AutoRemapOnImport = true;
        configProvider.Config.DeleteEmptyRemappedSources = true;
        configProvider.Config.MergeRemapRules.Add(new PersonMappingRule { SourceName = "A", TargetName = "B" });
        configProvider.Config.MergeRemapRules.Add(new PersonMappingRule { SourceName = "B", TargetName = "C" });

        var engine = new TestablePersonGuardEngine(lib.Object, CreateFileSystemMock().Object, configProvider);
        var changed = await engine.RemapItemPeopleAsync(movie, CancellationToken.None);

        Assert.True(changed);
        lib.Verify(l => l.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task RunScheduledGuardAsync_DeletesEmptyMergeRuleSourcePersons_OnlyForConfiguredRules()
    {
        var emptyAlias = new Person { Id = Guid.NewGuid(), Name = "EmptyAlias", Path = "/metadata/People/E/EmptyAlias" };
        var busyAlias = new Person { Id = Guid.NewGuid(), Name = "BusyAlias", Path = "/metadata/People/B/BusyAlias" };
        var unrelatedEmpty = new Person { Id = Guid.NewGuid(), Name = "UnrelatedEmpty", Path = "/metadata/People/U/UnrelatedEmpty" };
        var busyMovie = new Movie { Id = Guid.NewGuid(), Name = "Busy Movie" };

        var lib = new Mock<ILibraryManager>();
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.Person) && string.IsNullOrEmpty(q.Name))))
            .Returns([emptyAlias, busyAlias, unrelatedEmpty]);
        lib.Setup(l => l.GetItemById(emptyAlias.Id)).Returns(emptyAlias);
        lib.Setup(l => l.GetItemById(busyAlias.Id)).Returns(busyAlias);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.Name == "EmptyAlias"))).Returns([emptyAlias]);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.Name == "BusyAlias"))).Returns([busyAlias]);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.PersonIds.Contains(emptyAlias.Id)))).Returns([]);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.Person == "EmptyAlias"))).Returns([]);
        lib.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.PersonIds.Contains(busyAlias.Id)))).Returns([busyMovie]);

        var configProvider = new FakeConfigProvider();
        configProvider.Config.AutoRemapOnImport = true;
        configProvider.Config.DeleteEmptyRemappedSources = true;
        configProvider.Config.MergeRemapRules.Add(new PersonMappingRule { SourceName = "EmptyAlias", TargetName = "Target1" });
        configProvider.Config.MergeRemapRules.Add(new PersonMappingRule { SourceName = "BusyAlias", TargetName = "Target2" });

        var engine = new TestablePersonGuardEngine(lib.Object, CreateFileSystemMock().Object, configProvider);
        await engine.RunScheduledGuardAsync(new Progress<double>(), CancellationToken.None);

        lib.Verify(l => l.DeleteItem(emptyAlias, It.Is<DeleteOptions>(o => !o.DeleteFileLocation), false), Times.Once);
        lib.Verify(l => l.DeleteItem(busyAlias, It.IsAny<DeleteOptions>(), It.IsAny<bool>()), Times.Never);
        lib.Verify(l => l.DeleteItem(unrelatedEmpty, It.IsAny<DeleteOptions>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public void ShouldHandleMediaRemapEvents_UsesLightweightCheckWithoutCloningSnapshot()
    {
        var configProvider = new FakeConfigProvider();
        configProvider.Config.AutoRemapOnImport = true;
        configProvider.Config.MergeRemapRules.Add(new PersonMappingRule { SourceName = "A", TargetName = "B" });

        var engine = new TestablePersonGuardEngine(
            new Mock<ILibraryManager>().Object,
            CreateFileSystemMock().Object,
            configProvider);

        Assert.True(engine.ShouldHandleMediaRemapEvents());
        Assert.Equal(0, configProvider.MergeSnapshotCalls);
    }

    [Fact]
    public async Task PersonGuardController_Merge_RejectsNfcAndNfdIdenticalNames()
    {
        var engine = new TestablePersonGuardEngine(
            new Mock<ILibraryManager>().Object,
            CreateFileSystemMock().Object,
            new FakeConfigProvider());
        var controller = new PersonGuardController(engine);

        var response = await controller.Merge(
            new MergeActorRequest
            {
                SourceName = "\u304C",       // NFC が
                TargetName = "\u304B\u3099"  // NFD か + combining dakuten
            },
            CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(response.Result);
    }
}
