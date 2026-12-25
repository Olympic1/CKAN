using System;
using System.IO;
using System.Linq;

using NUnit.Framework;
using Moq;

using CKAN;
using CKAN.Games;
using CKAN.Versioning;
using Tests.Data;

namespace Tests.Core.Repositories
{
    [TestFixture]
    public class RepositoryDataManagerTests
    {
        [Test]
        public void UpdateRegistryTarGz()
        {
            // Arrange
            var user     = new NullUser();
            var testRepo = new Repository("testRepo", TestData.TestKANTarGz());
            using (var repoData = new TemporaryRepositoryData(user, testRepo))
            {
                var crit = new GameVersionCriteria(GameVersion.Parse("0.25.0"));

                // Act
                var versions = repoData.Manager.GetAvailableModules(Enumerable.Repeat(testRepo, 1),
                                                                    "FerramAerospaceResearch")
                                               .Select(am => am.Latest(ReleaseStatus.stable, crit)?.version.ToString())
                                               .ToArray();

                // Assert
                CollectionAssert.AreEquivalent(new string[] { "v0.14.3.2" },
                                               versions);
            }
        }

        [Test]
        public void UpdateRegistryZip()
        {
            // Arrange
            var user     = new NullUser();
            var testRepo = new Repository("testRepo", TestData.TestKANZip());
            using (var repoData = new TemporaryRepositoryData(user, testRepo))
            {
                var crit = new GameVersionCriteria(GameVersion.Parse("0.25.0"));

                // Act
                var versions = repoData.Manager.GetAvailableModules(Enumerable.Repeat(testRepo, 1),
                                                                    "FerramAerospaceResearch")
                                               .Select(am => am.Latest(ReleaseStatus.stable, crit)?.version.ToString())
                                               .ToArray();

                // Assert
                CollectionAssert.AreEquivalent(new string[] { "v0.14.3.2" },
                                               versions);
            }
        }

        [Test]
        public void BadKanTarGz()
        {
            Assert.DoesNotThrow(delegate
            {
                var user = new NullUser();
                var badRepo = new Repository("badRepo", TestData.BadKANTarGz());
                using (var repoData = new TemporaryRepositoryData(user, badRepo))
                {
                }
            });
        }

        [Test]
        public void BadKanZip()
        {
            Assert.DoesNotThrow(delegate
            {
                var user = new NullUser();
                var badRepo = new Repository("badRepo", TestData.BadKANZip());
                using (var repoData = new TemporaryRepositoryData(user, badRepo))
                {
                }
            });
        }

        [Test]
        public void Prepopulate_PreviouslyLoadedDir_LoadsMetadata()
        {
            // Arrange
            var game  = new Mock<IGame>();
            var user  = new NullUser();
            var repos = new Repository[] { new Repository("TestRepo", TestData.TestKANTarGz()) };
            using (var reposDir = new TemporaryDirectory())
            {
                var prev  = new RepositoryDataManager(reposDir);
                prev.Update(repos, game.Object, true,
                            new NetAsyncDownloader(user, () => null ), user);
                var sut = new RepositoryDataManager(reposDir);

                // Act
                sut.Prepopulate(repos, null);

                // Assert
                CollectionAssert.IsNotEmpty(sut.GetAllAvailableModules(repos));
            }
        }

        [Test]
        public void Update_BeforeChanges_OldDataStillAvailable()
        {
            // Arrange
            var game  = new Mock<IGame>();
            var user  = new NullUser();
            var repos = new Repository[] { new Repository("TestRepo", TestData.TestKANTarGz()) };
            using (var reposDir = new TemporaryDirectory())
            {
                var sut   = new RepositoryDataManager(reposDir);
                sut.Update(repos, game.Object, true,
                           new NetAsyncDownloader(user, () => null), user);
                var path  = Directory.EnumerateFiles(reposDir)
                                     .Single(f => f.EndsWith("TestRepo.json"));
                var text  = File.ReadAllText(path);
                var old   = sut.GetAllAvailableModules(repos).ToArray();
                var calls = 0;
                AvailableModule[]? during = null;
                File.WriteAllText(path, "old");

                // Act
                sut.Update(repos, game.Object, true,
                           new NetAsyncDownloader(user, () => null), user,
                           beforeChanges: () =>
                           {
                               ++calls;
                               during = sut.GetAllAvailableModules(repos).ToArray();
                               Assert.AreEqual("old", File.ReadAllText(path));
                           });

                // Assert
                Assert.AreEqual(1, calls);
                CollectionAssert.AreEqual(old, during!);
                CollectionAssert.AreNotEqual(old, sut.GetAllAvailableModules(repos));
                Assert.AreEqual(text.Length, File.ReadAllText(path).Length);
            }
        }

        [Test]
        public void Update_NothingToUpdate_CallsBeforeChanges()
        {
            // Arrange
            var user  = new NullUser();
            var calls = 0;
            using (var reposDir = new TemporaryDirectory())
            {
                var sut = new RepositoryDataManager(reposDir);

                // Act
                var result = sut.Update(Array.Empty<Repository>(), new Mock<IGame>().Object, false,
                                        new NetAsyncDownloader(user, () => null), user,
                                        beforeChanges: () => ++calls);

                // Assert
                Assert.AreEqual(RepositoryDataManager.UpdateResult.NoChanges, result);
                Assert.AreEqual(1, calls);
            }
        }
    }
}
