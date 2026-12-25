using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;
using WireMock.Server;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

using CKAN;
using CKAN.IO;
using Tests.Data;
using Tests.Core.Configuration;

namespace Tests.Core.Net
{
    /// <summary>
    /// Test the async modules downloader.
    /// </summary>

    [TestFixture]
    public class NetAsyncModulesDownloaderTests
    {
        private TemporaryDirectory?      cacheDir;
        private RegistryManager?         registry_manager;
        private CKAN.Registry?           registry;
        private DisposableKSP?           ksp;
        private NetModuleCache?          cache;
        private TemporaryRepositoryData? repoData;
        private FakeConfiguration?       config;

        [SetUp]
        public void Setup()
        {
            var user = new NullUser();

            var repos = new SortedDictionary<string, Repository>()
            {
                {
                    "testRepo",
                    new Repository("testRepo", TestData.TestKANZip())
                }
            };

            repoData = new TemporaryRepositoryData(user, repos.Values);

            // Give us a registry to play with.
            ksp = new DisposableKSP();
            config = new FakeConfiguration(ksp.KSP, ksp.KSP.Name);
            registry_manager = RegistryManager.Instance(ksp.KSP, repoData.Manager,
                                                        repos.Values);
            registry = registry_manager.registry;
            registry.Installed().Clear();

            // General shortcuts
            cacheDir = new TemporaryDirectory();
            cache = new NetModuleCache(cacheDir);
        }

        [TearDown]
        public void TearDown()
        {
            registry_manager?.Dispose();
            config?.Dispose();
            cache?.Dispose();
            cacheDir?.Dispose();
            ksp?.Dispose();
            repoData?.Dispose();
        }

        [Test,
            // No modules, not valid
            TestCase(new string[] { },
                     new string[] { },
                     null),
            // One module, no settings, preserve order
            TestCase(new string[]
                     {
                         @"{
                            ""spec_version"": 1,
                            ""identifier"": ""ModA"",
                            ""author"": ""ModderA"",
                            ""version"": ""1.0"",
                            ""download"": [ ""https://spacedock.info/"", ""https://github.com/"" ]
                         }",
                     },
                     new string[] { },
                     new string[] { "https://spacedock.info/", "https://github.com/" }),
            // Multiple mods, redistributable license w/ hash, sort by priority w/ implicit archive.org fallback
            TestCase(new string[]
                     {
                         @"{
                            ""spec_version"": 1,
                            ""identifier"": ""ModA"",
                            ""author"": ""Modder"",
                            ""version"": ""1.0"",
                            ""license"": ""GPL-3.0"",
                            ""download"": [ ""https://spacedock.info/"", ""https://github.com/"" ],
                            ""download_hash"": { ""sha1"": ""DEADBEEFDEADBEEF""}
                         }",
                         @"{
                            ""spec_version"": 1,
                            ""identifier"": ""ModB"",
                            ""author"": ""Modder"",
                            ""version"": ""1.0"",
                            ""license"": ""GPL-3.0"",
                            ""download"": [ ""https://spacedock.info/"", ""https://github.com/"" ],
                            ""download_hash"": { ""sha1"": ""DEADBEEFDEADBEEF""}
                         }",
                         @"{
                            ""spec_version"": 1,
                            ""identifier"": ""ModC"",
                            ""author"": ""Modder"",
                            ""version"": ""1.0"",
                            ""license"": ""GPL-3.0"",
                            ""download"": [ ""https://spacedock.info/"", ""https://github.com/"" ],
                            ""download_hash"": { ""sha1"": ""DEADBEEFDEADBEEF""}
                         }",
                     },
                     new string?[] { "github.com", null },
                     new string[]
                     {
                         "https://github.com/",
                         "https://spacedock.info/",
                         "https://archive.org/download/ModA-1.0/DEADBEEF-ModA-1.0.zip",
                         "https://archive.org/download/ModB-1.0/DEADBEEF-ModB-1.0.zip",
                         "https://archive.org/download/ModC-1.0/DEADBEEF-ModC-1.0.zip"
                     }),
        ]
        public void TargetFromModuleGroup_WithModules_ExpectedTarget(string[]  moduleJsons,
                                                                     string?[] preferredHosts,
                                                                     string[]  correctURLs)
        {
            // Arrange
            var group = moduleJsons.Select(CkanModule.FromJson)
                                   .ToHashSet();
            var downloader = new NetAsyncModulesDownloader(new NullUser(), cache!);

            if (correctURLs == null)
            {
                // Act / Assert
                Assert.Throws<InvalidOperationException>(() =>
                    downloader.TargetFromModuleGroup(group, preferredHosts));
            }
            else
            {
                // Act
                var result = downloader.TargetFromModuleGroup(group, preferredHosts);
                var urls   = result.urls.Select(u => u.ToString()).ToArray();

                // Assert
                Assert.AreEqual(correctURLs, urls);
            }
        }

        [Test,
            // Only one bad URL
            TestCase(new string[] { "DoesNotExist.zip" },
                     new string[] { "DoesNotExist.zip" }),
            // First URL is bad, some fail to store
            TestCase(new string[]
                     {
                         "DoesNotExist.zip",
                         "gh221.zip",
                         "ModuleManager-2.5.1.zip",
                         "ZipWithUnicodeChars.zip",
                         "DogeCoinPlugin.zip",
                         "DogeCoinFlag-1.01-corrupt.zip",
                         "CKAN-meta-testkan.zip",
                         "DogeCoinFlag-1.01-no-dir-entries.zip",
                         "DogeTokenFlag-1.01.zip",
                         "DogeCoinFlag-1.01.zip",
                         "DogeCoinFlag-1.01-LZMA.zip",
                         "DogeCoinFlag-1.01-avc.zip",
                         "DogeCoinFlag-extra-files.zip",
                     },
                     new string[]
                     {
                         "DoesNotExist.zip",
                         "DogeCoinFlag-1.01-corrupt.zip",
                         "DogeCoinFlag-1.01-LZMA.zip",
                     }),
            // A URL in the middle is bad, some fail to store
            TestCase(new string[]
                     {
                         "gh221.zip",
                         "ModuleManager-2.5.1.zip",
                         "ZipWithUnicodeChars.zip",
                         "DogeCoinPlugin.zip",
                         "DogeCoinFlag-1.01-corrupt.zip",
                         "CKAN-meta-testkan.zip",
                         "DogeCoinFlag-1.01-no-dir-entries.zip",
                         "DoesNotExist.zip",
                         "DogeTokenFlag-1.01.zip",
                         "DogeCoinFlag-1.01.zip",
                         "DogeCoinFlag-1.01-LZMA.zip",
                         "DogeCoinFlag-1.01-avc.zip",
                         "DogeCoinFlag-extra-files.zip",
                     },
                     new string[]
                     {
                         "DoesNotExist.zip",
                         "DogeCoinFlag-1.01-corrupt.zip",
                         "DogeCoinFlag-1.01-LZMA.zip",
                     }),
            // Last URL is bad, some fail to store
            TestCase(new string[]
                     {
                         "gh221.zip",
                         "ModuleManager-2.5.1.zip",
                         "ZipWithUnicodeChars.zip",
                         "DogeCoinPlugin.zip",
                         "DogeCoinFlag-1.01-corrupt.zip",
                         "CKAN-meta-testkan.zip",
                         "DogeCoinFlag-1.01-no-dir-entries.zip",
                         "DogeTokenFlag-1.01.zip",
                         "DogeCoinFlag-1.01.zip",
                         "DogeCoinFlag-1.01-LZMA.zip",
                         "DogeCoinFlag-1.01-avc.zip",
                         "DogeCoinFlag-extra-files.zip",
                         "DoesNotExist.zip",
                     },
                     new string[]
                     {
                         "DoesNotExist.zip",
                         "DogeCoinFlag-1.01-corrupt.zip",
                         "DogeCoinFlag-1.01-LZMA.zip",
                     }),
            // Every other URL is bad, some fail to store
            TestCase(new string[]
                     {
                         "DoesNotExist1.zip",
                         "gh221.zip",
                         "DoesNotExist2.zip",
                         "ModuleManager-2.5.1.zip",
                         "DoesNotExist.zip",
                         "ZipWithUnicodeChars.zip",
                         "DoesNotExist3.zip",
                         "DogeCoinPlugin.zip",
                         "DoesNotExist4.zip",
                         "DogeCoinFlag-1.01-corrupt.zip",
                         "DoesNotExist5.zip",
                         "CKAN-meta-testkan.zip",
                         "DoesNotExist6.zip",
                         "DogeCoinFlag-1.01-no-dir-entries.zip",
                         "DoesNotExist7.zip",
                         "DogeTokenFlag-1.01.zip",
                         "DoesNotExist8.zip",
                         "DogeCoinFlag-1.01.zip",
                         "DoesNotExist9.zip",
                         "DogeCoinFlag-1.01-LZMA.zip",
                         "DoesNotExist10.zip",
                         "DogeCoinFlag-1.01-avc.zip",
                         "DoesNotExist11.zip",
                         "DogeCoinFlag-extra-files.zip",
                         "DoesNotExist12.zip",
                     },
                     new string[]
                     {
                         "DoesNotExist1.zip",
                         "DoesNotExist2.zip",
                         "DoesNotExist.zip",
                         "DoesNotExist3.zip",
                         "DoesNotExist4.zip",
                         "DogeCoinFlag-1.01-corrupt.zip",
                         "DoesNotExist5.zip",
                         "DoesNotExist6.zip",
                         "DoesNotExist7.zip",
                         "DoesNotExist8.zip",
                         "DoesNotExist9.zip",
                         "DoesNotExist10.zip",
                         "DogeCoinFlag-1.01-LZMA.zip",
                         "DoesNotExist11.zip",
                         "DoesNotExist12.zip",
                     }),
        ]
        public void ModulesAsTheyFinish_InvalidURLsAndFiles_ThrowsModuleDownloadErrorsKraken(
            string[] pathsWithinTestData, string[] failCases)
        {
            // Arrange
            using (var cacheDir = new TemporaryDirectory())
            using (var cache    = new NetModuleCache(cacheDir))
            {
                var downloader = new NetAsyncModulesDownloader(new NullUser(), cache);
                var modules    = pathsWithinTestData.Select(TestData.DataFile)
                                                    .Select(Path.GetFullPath)
                                                    .Select(CKANPathUtils.NormalizePath)
                                                    .Select((p, i) =>
                                                        $@"{{
                                                            ""identifier"": ""Mod{i}"",
                                                            ""version"":    ""1.0"",
                                                            ""download"":   ""{p}""
                                                        }}")
                                                    .Select(CkanModule.FromJson)
                                                    .ToArray();
                var badURLs    = failCases.Select(TestData.DataFile)
                                          .Select(Path.GetFullPath)
                                          .Select(CKANPathUtils.NormalizePath)
                                          .Select(p => new Uri(p))
                                          .ToArray();

                // Act / Assert
                var exc = Assert.Throws<ModuleDownloadErrorsKraken>(() =>
                {
                    var gotModules = downloader.ModulesAsTheyFinish(Array.Empty<CkanModule>(),
                                                                    modules)
                                               .ToArray();
                });
                CollectionAssert.AreEquivalent(badURLs,
                                               exc!.Exceptions.SelectMany(kvp => kvp.Key.download!));
            }
        }

        [TestCase("DogeCoinFlag-1.01.zip",      true),
         // Indexed correctly, but we can't read this format
         TestCase("DogeCoinFlag-1.01-LZMA.zip", false)]
        public void DownloadModules_MatchingSHA256_StoresOnlyIfReadable(string filename, bool readable)
        {
            // Arrange
            var path   = TestData.DataFile(filename);
            var module = ModuleWithSHA256(path, FileSHA256(path));
            var sut    = new NetAsyncModulesDownloader(new NullUser(), cache!);

            // Act / Assert
            if (readable)
            {
                sut.DownloadModules(new CkanModule[] { module });
                FileAssert.AreEqual(path, cache!.GetCachedFilename(module)!);
            }
            else
            {
                Assert.Throws<ModuleDownloadErrorsKraken>(() =>
                    sut.DownloadModules(new CkanModule[] { module }));
            }
            Assert.AreEqual(readable, cache!.IsCached(module));
        }

        [Test]
        public void DownloadModules_MismatchedSHA256_Throws()
        {
            // Arrange
            // This file is a valid ZIP, so only the hash can cause it to be rejected
            var path   = TestData.DataFile("DogeCoinFlag-1.01.zip");
            var module = ModuleWithSHA256(path, new string('0', 64));
            var sut    = new NetAsyncModulesDownloader(new NullUser(), cache!);

            // Act / Assert
            var exc = Assert.Throws<ModuleDownloadErrorsKraken>(() =>
                sut.DownloadModules(new CkanModule[] { module }));
            Assert.IsInstanceOf<InvalidModuleFileKraken>(exc!.Exceptions.Single().Value);
            Assert.IsFalse(cache!.IsCached(module));
        }

        [Test]
        public void DownloadModules_Finished_LeavesNothingInProgress()
        {
            // Arrange
            var path   = TestData.DataFile("DogeCoinFlag-1.01.zip");
            var module = ModuleWithSHA256(path, FileSHA256(path));
            var sut    = new NetAsyncModulesDownloader(new NullUser(), cache!);

            // Act
            sut.DownloadModules(new CkanModule[] { module });

            // Assert
            FileAssert.DoesNotExist(cache!.GetInProgressFileName(module)!);
            FileAssert.Exists(path);
            FileAssert.AreEqual(path, cache!.GetCachedFilename(module)!);
        }

        [Test]
        public void DownloadModules_FirstURLFailsPartway_ResumesFromFallback()
        {
            // Arrange
            var path     = TestData.DataFile("DogeCoinFlag-1.01.zip");
            var contents = File.ReadAllBytes(path);
            var half     = contents.Length / 2;
            using (var fallback = WireMockServer.Start())
            using (var broken   = new RawHttpServer(contents.Length,
                                                    // Close the connection halfway through
                                                    stream => stream.Write(contents, 0, half)))
            {
                fallback.Given(Request.Create()
                                      .WithPath("/mod.zip")
                                      .WithHeader("Range", $"bytes={half}-")
                                      .UsingGet())
                        .RespondWith(Response.Create()
                                             .WithStatusCode(HttpStatusCode.PartialContent)
                                             .WithHeader("Content-Range", $"bytes {half}-{contents.Length - 1}/{contents.Length}")
                                             .WithBody(contents.Skip(half).ToArray()));
                var module = CkanModule.FromJson(
                    $@"{{
                        ""identifier"":    ""HashedMod"",
                        ""version"":       ""1.0"",
                        ""download"":      [ ""{broken.Url}mod.zip"", ""{fallback.Url}/mod.zip"" ],
                        ""download_size"": {contents.Length},
                        ""download_hash"": {{ ""sha256"": ""{FileSHA256(path)}"" }}
                    }}");
                var sut = new NetAsyncModulesDownloader(new NullUser(), cache!);

                // Act
                sut.DownloadModules(new CkanModule[] { module });

                // Assert
                FileAssert.AreEqual(path, cache!.GetCachedFilename(module)!);
                Assert.AreEqual(1, fallback.LogEntries.Count());
            }
        }

        [Test]
        public void DownloadModules_CalledWhileInProgress_BothFinish()
        {
            // Arrange
            var contents = File.ReadAllBytes(TestData.DogeCoinFlagZip());
            using (var started = new ManualResetEvent(false))
            using (var resume  = new ManualResetEvent(false))
            using (var slow    = PausingServer(contents, started, resume))
            using (var fast    = new RawHttpServer(contents.Length,
                                                   stream => stream.Write(contents, 0, contents.Length)))
            {
                var first  = ModuleWithURLs("FirstMod",  contents, slow.Url);
                // Different host so it doesn't have to wait in the queue
                var second = ModuleWithURLs("SecondMod", contents, LocalhostUrl(fast));
                var sut    = new NetAsyncModulesDownloader(new NullUser(), cache!);

                // Act
                var firstTask  = Task.Run(() => sut.DownloadModules(new CkanModule[] { first }));
                Assert.IsTrue(started.WaitOne(timeout), "First download never started");
                var secondTask = Task.Run(() => sut.DownloadModules(new CkanModule[] { second }));
                WaitUntilCached(second);
                resume.Set();

                // Assert
                Assert.IsTrue(Task.WaitAll(new Task[] { firstTask, secondTask }, timeout), "Downloads never finished");
                Assert.IsTrue(cache!.IsCached(first));
            }
        }

        [Test]
        public void DownloadModules_CalledWhileInProgressAndFails_FirstCallerGetsError()
        {
            // Arrange
            var contents = File.ReadAllBytes(TestData.DogeCoinFlagZip());
            var wrong    = WrongContents(contents);
            using (var started = new ManualResetEvent(false))
            using (var resume  = new ManualResetEvent(false))
            using (var sent    = new ManualResetEvent(false))
            using (var slow    = PausingServer(contents, started, resume))
            using (var bad     = new RawHttpServer(wrong.Length,
                                                   stream =>
                                                   {
                                                       stream.Write(wrong, 0, wrong.Length);
                                                       sent.Set();
                                                   }))
            {
                var first  = ModuleWithURLs("FirstMod",  contents, slow.Url);
                var second = ModuleWithURLs("SecondMod", contents, LocalhostUrl(bad));
                var sut    = new NetAsyncModulesDownloader(new NullUser(), cache!);

                // Act
                var firstTask  = Task.Run(() => sut.DownloadModules(new CkanModule[] { first }));
                Assert.IsTrue(started.WaitOne(timeout), "First download never started");
                var secondTask = Task.Run(() => sut.DownloadModules(new CkanModule[] { second }));
                Assert.IsTrue(sent.WaitOne(timeout), "Second download never started");
                resume.Set();

                // Assert
                var exc = Assert.Throws<AggregateException>(() => firstTask.Wait(timeout))
                                !.InnerException as ModuleDownloadErrorsKraken;
                CollectionAssert.AreEqual(new CkanModule[] { second },
                                          exc?.Exceptions.Select(kvp => kvp.Key));
                Assert.IsTrue(secondTask.Wait(timeout), "Second call never finished");
                Assert.IsTrue(cache!.IsCached(first));
                Assert.IsFalse(cache!.IsCached(second));
            }
        }

        [Test]
        public void DownloadModules_SameModuleWhileInProgress_DownloadedOnce()
        {
            // Arrange
            var contents = File.ReadAllBytes(TestData.DogeCoinFlagZip());
            using (var started = new ManualResetEvent(false))
            using (var resume  = new ManualResetEvent(false))
            // This only responds to one request
            using (var slow    = PausingServer(contents, started, resume))
            {
                var module = ModuleWithURLs("FirstMod", contents, slow.Url);
                var sut    = new NetAsyncModulesDownloader(new NullUser(), cache!);

                // Act
                var firstTask  = Task.Run(() => sut.DownloadModules(new CkanModule[] { module }));
                Assert.IsTrue(started.WaitOne(timeout), "First download never started");
                var secondTask = Task.Run(() => sut.DownloadModules(new CkanModule[] { module }));
                Assert.IsFalse(secondTask.Wait(500), "Second call should wait for the first");
                resume.Set();

                // Assert
                Assert.IsTrue(Task.WaitAll(new Task[] { firstTask, secondTask }, timeout), "Downloads never finished");
                Assert.IsTrue(cache!.IsCached(module));
            }
        }

        [Test]
        public void DownloadModules_NoModules_Returns()
        {
            var sut = new NetAsyncModulesDownloader(new NullUser(), cache!);
            Assert.IsTrue(Task.Run(() => sut.DownloadModules(Array.Empty<CkanModule>())).Wait(timeout));
        }

        [TestCase(true),
         TestCase(false)]
        public void DownloadModules_FirstURLHasWrongFile_TriesNextURL(bool nextIsGood)
        {
            // Arrange
            var contents = File.ReadAllBytes(TestData.DogeCoinFlagZip());
            var wrong    = WrongContents(contents);
            var next     = nextIsGood ? contents : wrong;
            using (var bad      = new RawHttpServer(wrong.Length, stream => stream.Write(wrong, 0, wrong.Length)))
            using (var fallback = new RawHttpServer(next.Length,  stream => stream.Write(next,  0, next.Length)))
            {
                var module = ModuleWithURLs("HashedMod", contents, bad.Url, fallback.Url);
                var sut    = new NetAsyncModulesDownloader(new NullUser(), cache!);

                // Act
                var task = Task.Run(() => sut.DownloadModules(new CkanModule[] { module }));

                // Assert
                if (nextIsGood)
                {
                    Assert.IsTrue(task.Wait(timeout), "Download never finished");
                    CollectionAssert.AreEqual(contents, File.ReadAllBytes(cache!.GetCachedFilename(module)!));
                }
                else
                {
                    var exc = Assert.Throws<AggregateException>(() => task.Wait(timeout))
                                    !.InnerException as ModuleDownloadErrorsKraken;
                    Assert.IsInstanceOf<InvalidModuleFileKraken>(exc?.Exceptions.Single().Value);
                    Assert.IsFalse(cache!.IsCached(module));
                }
                FileAssert.DoesNotExist(cache!.GetInProgressFileName(module)!);
            }
        }

        [Test]
        public void DownloadModules_Canceled_StopsAndSkipsQueue([Values(false, true)] bool joined)
        {
            // Arrange
            var contents = File.ReadAllBytes(TestData.DogeCoinFlagZip());
            var queuedStarted = false;
            using (var cancelSrc = new CancellationTokenSource())
            using (var started   = new ManualResetEvent(false))
            using (var stop      = new ManualResetEvent(false))
            using (var slow      = new RawHttpServer(contents.Length,
                                                     stream =>
                                                     {
                                                         // Trickle so there's always some progress
                                                         for (int i = 0; i < contents.Length && !stop.WaitOne(50); ++i)
                                                         {
                                                             stream.Write(contents, i, 1);
                                                             started.Set();
                                                         }
                                                     }))
            // Same host, so this has to wait in the queue
            using (var queued    = new RawHttpServer(contents.Length,
                                                     stream => queuedStarted = true))
            {
                var first  = ModuleWithURLs("FirstMod",  contents, slow.Url);
                var second = ModuleWithURLs("SecondMod", contents, queued.Url);
                var sut    = new NetAsyncModulesDownloader(new NullUser(), cache!, null, cancelSrc.Token);

                // Act
                var firstTask  = Task.Run(() => sut.DownloadModules(joined ? new CkanModule[] { first }
                                                                           : new CkanModule[] { first, second }));
                Assert.IsTrue(started.WaitOne(timeout), "First download never started");
                var secondTask = joined ? Task.Run(() => sut.DownloadModules(new CkanModule[] { second }))
                                        : Task.CompletedTask;
                Thread.Sleep(300);
                cancelSrc.Cancel();

                // Assert
                var exc = Assert.Throws<AggregateException>(() => firstTask.Wait(timeout));
                Assert.IsInstanceOf<CancelledActionKraken>(exc!.InnerException);
                Assert.IsTrue(secondTask.Wait(timeout), "Second call never finished");
                // Give the aborted download time to let go of its file
                Thread.Sleep(500);
                stop.Set();
                Assert.IsFalse(queuedStarted, "Queued download was started");
                Assert.IsFalse(cache!.IsCached(first));
                Assert.IsFalse(cache!.IsCached(second));
                Assert.DoesNotThrow(() => File.Delete(cache!.GetInProgressFileName(first)!.FullName));
            }
        }

        private static readonly TimeSpan timeout = TimeSpan.FromSeconds(20);

        private void WaitUntilCached(CkanModule module)
        {
            Assert.IsTrue(SpinWait.SpinUntil(() => cache!.IsCached(module), timeout),
                          $"{module} never finished");
        }

        /// <summary>
        /// Sends half of the file, then waits for permission to send the rest
        /// </summary>
        private static RawHttpServer PausingServer(byte[]           contents,
                                                   ManualResetEvent started,
                                                   ManualResetEvent resume)
            => new RawHttpServer(contents.Length,
                                 stream =>
                                 {
                                     var half = contents.Length / 2;
                                     stream.Write(contents, 0, half);
                                     started.Set();
                                     resume.WaitOne(timeout);
                                     stream.Write(contents, half, contents.Length - half);
                                 });

        private static Uri LocalhostUrl(RawHttpServer server)
            => new UriBuilder(server.Url) { Host = "localhost" }.Uri;

        // Same size so only the hash is different
        private static byte[] WrongContents(byte[] contents)
            => contents.Select(b => (byte)(b ^ 1)).ToArray();

        private static CkanModule ModuleWithURLs(string identifier, byte[] contents, params Uri[] urls)
        {
            using (var hasher = SHA256.Create())
            {
                var sha256 = BitConverter.ToString(hasher.ComputeHash(contents)).Replace("-", "");
                return CkanModule.FromJson(
                    $@"{{
                        ""identifier"":    ""{identifier}"",
                        ""version"":       ""1.0"",
                        ""download"":      [ {string.Join(", ", urls.Select(u => $"\"{u}{identifier}.zip\""))} ],
                        ""download_size"": {contents.Length},
                        ""download_hash"": {{ ""sha256"": ""{sha256}"" }}
                    }}");
            }
        }

        private static CkanModule ModuleWithSHA256(string path, string sha256)
            => CkanModule.FromJson(
                $@"{{
                    ""identifier"":    ""HashedMod"",
                    ""version"":       ""1.0"",
                    ""download"":      ""{CKANPathUtils.NormalizePath(Path.GetFullPath(path))}"",
                    ""download_hash"": {{ ""sha256"": ""{sha256}"" }}
                }}");

        private static string FileSHA256(string path)
        {
            using (var stream = File.OpenRead(path))
            using (var hasher = SHA256.Create())
            {
                return BitConverter.ToString(hasher.ComputeHash(stream))
                                   .Replace("-", "");
            }
        }
    }
}
