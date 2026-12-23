using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Globalization;
using System.Security.Cryptography;

using ICSharpCode.SharpZipLib.Zip;

using NUnit.Framework;

using CKAN;
using Tests.Data;
using Tests.Core.Configuration;

namespace Tests.Core
{
    [TestFixture]
    [Category("Cache")]
    public class NetModuleCacheTests
    {
        [Test]
        public void StorePurgeIsCached_WithModule_Works()
        {
            // Arrange
            var module = TestData.DogeCoinFlag_101_module();
            using (var dir   = new TemporaryDirectory())
            using (var cache = new NetModuleCache(dir))
            {
                int storeCount = 0;
                int purgeCount = 0;
                cache.ModStored += m => ++storeCount;
                cache.ModPurged += m => ++purgeCount;

                // Act / Assert
                Assert.IsFalse(cache.IsCached(module));

                cache.Store(module, TestData.DogeCoinFlagZip(), null);
                Assert.AreEqual(1, storeCount);
                Assert.IsTrue(cache.IsCached(module));
                CollectionAssert.AreEquivalent(
                    new Dictionary<string, long>()
                    {
                        { "kerbalstuff.com", 53647 },
                    },
                    cache.CachedFileSizeByHost(
                        module.download!.ToDictionary(NetFileCache.CreateURLHash,
                                                      url => url)));

                cache.Purge(module);
                Assert.AreEqual(1, purgeCount);
                Assert.IsFalse(cache.IsCached(module));

                cache.Store(module, TestData.DogeCoinFlagZip(), null);
                Assert.AreEqual(2, storeCount);
                Assert.IsTrue(cache.IsCached(module));

                cache.Purge(new CkanModule[] { module });
                Assert.AreEqual(2, purgeCount);
                Assert.IsFalse(cache.IsCached(module));
            }
        }

        [Test]
        public void Store_Invalid_Throws()
        {
            using (var dir   = new TemporaryDirectory())
            using (var cache = new NetModuleCache(dir))
            {
                // Try to store a nonexistent zip into a NetModuleCache
                // and expect an FileNotFoundKraken
                Assert.Throws<FileNotFoundKraken>(() =>
                    cache?.Store(
                        TestData.DogeCoinFlag_101_LZMA_module,
                        "/DoesNotExist.zip", new Progress<long>(bytes => {})));

                // Try to store the LZMA-format DogeCoin zip into a NetModuleCache
                // and expect an InvalidModuleFileKraken
                Assert.Throws<InvalidModuleFileKraken>(() =>
                    cache?.Store(
                        TestData.DogeCoinFlag_101_LZMA_module,
                        TestData.DogeCoinFlagZipLZMA, new Progress<long>(bytes => {})));

                // Try to store the normal DogeCoin zip into a NetModuleCache
                // using the WRONG metadata (file size and hashes)
                // and expect an InvalidModuleFileKraken
                Assert.Throws<InvalidModuleFileKraken>(() =>
                    cache?.Store(
                        TestData.DogeCoinFlag_101_LZMA_module,
                        TestData.DogeCoinFlagZip(), new Progress<long>(bytes => {})));
            }
        }

        [Test]
        public void Store_HashedBadCRC_SkipsDecompression()
        {
            using (var dir   = new TemporaryDirectory())
            using (var cache = new NetModuleCache(dir))
            using (var tmp   = new TemporaryDirectory())
            {
                // Arrange
                // Damage the compressed data but not the headers, so only the slow check notices
                var path = Path.Combine(tmp, "BadCRC.zip");
                WriteZipWithBadCRC(path);

                // Act / Assert
                // Without a SHA256, all the data must be checked
                Assert.Throws<InvalidModuleFileKraken>(() =>
                    cache.Store(ModuleWithSHA256(null), path, null));
                // With a SHA256, we trust the indexed contents
                var module = ModuleWithSHA256(FileSHA256(path));
                cache.Store(module, path, null);
                Assert.IsTrue(cache.IsCached(module));
            }
        }

        [TestCase("DogeCoinFlag-1.01-LZMA.zip"),
         TestCase("DogeCoinFlag-1.01-corrupt.zip")]
        public void Store_HashedButUnreadable_Throws(string filename)
        {
            using (var dir   = new TemporaryDirectory())
            using (var cache = new NetModuleCache(dir))
            {
                // Arrange
                var path   = TestData.DataFile(filename);
                var module = ModuleWithSHA256(FileSHA256(path));

                // Act / Assert
                Assert.Throws<InvalidModuleFileKraken>(() => cache.Store(module, path, null));
                Assert.IsFalse(cache.IsCached(module));
            }
        }

        [Test]
        public void Store_HashedButEncrypted_Throws()
        {
            using (var dir   = new TemporaryDirectory())
            using (var cache = new NetModuleCache(dir))
            using (var tmp   = new TemporaryDirectory())
            {
                // Arrange
                var path = Path.Combine(tmp, "Encrypted.zip");
                WriteZip(path, "secret");
                var module = ModuleWithSHA256(FileSHA256(path));

                // Act / Assert
                Assert.Throws<InvalidModuleFileKraken>(() => cache.Store(module, path, null));
                Assert.IsFalse(cache.IsCached(module));
            }
        }

        [Test]
        public void Store_FileChangedAtSamePath_Throws()
        {
            using (var dir   = new TemporaryDirectory())
            using (var cache = new NetModuleCache(dir))
            using (var tmp   = new TemporaryDirectory())
            {
                // Arrange
                var path = Path.Combine(tmp, "Download.zip");
                File.Copy(TestData.DogeCoinFlagZip(), path);
                var module = ModuleWithSHA256(FileSHA256(path));
                cache.Store(module, path, null);
                cache.Purge(module);

                // Act
                // Flip one byte of the same file, as a failing disk might
                var bytes = File.ReadAllBytes(path);
                bytes[bytes.Length / 2] ^= 0xff;
                File.WriteAllBytes(path, bytes);

                // Assert
                Assert.Throws<InvalidModuleFileKraken>(() => cache.Store(module, path, null));
                Assert.IsFalse(cache.IsCached(module));
            }
        }

        [Test]
        public void Store_MoveWithProgress_Works()
        {
            using (var dir   = new TemporaryDirectory())
            using (var cache = new NetModuleCache(dir))
            using (var tmp   = new TemporaryDirectory())
            {
                // Arrange
                var module = TestData.DogeCoinFlag_101_module();
                var path   = Path.Combine(tmp, "Import.zip");
                File.Copy(TestData.DogeCoinFlagZip(), path);
                var reports = new List<long>();

                // Act
                cache.Store(module, path, new ProgressImmediate<long>(reports.Add), move: true);

                // Assert
                Assert.IsTrue(cache.IsCached(module));
                FileAssert.DoesNotExist(path);
                Assert.AreEqual(53647, reports.Last());
            }
        }

        private static CkanModule ModuleWithSHA256(string? sha256)
            => CkanModule.FromJson(
                $@"{{
                    ""identifier"": ""HashedMod"",
                    ""version"":    ""1.0"",
                    ""download"":   ""https://github.com/HashedMod.zip""
                    {(sha256 == null ? "" : $@", ""download_hash"": {{ ""sha256"": ""{sha256}"" }}")}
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

        private static void WriteZip(string path, string? password = null)
        {
            using (var stream = new ZipOutputStream(File.Create(path)))
            {
                stream.Password = password;
                var data = Enumerable.Range(0, 10000).Select(i => (byte)(i % 251)).ToArray();
                // Known size and CRC, so they're in the header before the data
                var crc = new ICSharpCode.SharpZipLib.Checksum.Crc32();
                crc.Update(data);
                stream.PutNextEntry(new ZipEntry("GameData/HashedMod/data.bin")
                {
                    CompressionMethod = CompressionMethod.Stored,
                    Size              = data.Length,
                    Crc               = crc.Value,
                });
                stream.Write(data, 0, data.Length);
                stream.CloseEntry();
            }
        }

        private static void WriteZipWithBadCRC(string path)
        {
            WriteZip(path);
            var bytes = File.ReadAllBytes(path);
            bytes[bytes.Length / 2] ^= 0xff;
            File.WriteAllBytes(path, bytes);
        }

        [Test]
        public void ZipValid_ContainsFilenameWithBadChars_NoException()
        {
            // We want to inspect a localized error message below.
            // Switch to English to ensure it's what we expect.
            CultureInfo origUICulture = Thread.CurrentThread.CurrentUICulture;
            Thread.CurrentThread.CurrentUICulture = CultureInfo.InvariantCulture;

            bool valid = false;
            string reason = "";
            Assert.DoesNotThrow(() =>
                valid = NetModuleCache.ZipValid(TestData.ZipWithBadChars, out reason, null));

            // The file is considered valid on Linux;
            // only check the reason if found invalid
            if (!valid)
            {
                Assert.AreEqual(
                    @"Error in step EntryHeader for GameData/FlagPack/Flags/Weyland-Yutani from ""Alien"".png: Exception during test - 'Name is invalid'",
                    reason
                );
            }

            // Switch back to the original locale
            Thread.CurrentThread.CurrentUICulture = origUICulture;
        }

        [Test]
        public void ZipValid_ContainsFilenameWithUnicodeChars_Valid()
        {
            bool valid = false;
            string? reason = null;

            Assert.DoesNotThrow(() =>
                valid = NetModuleCache.ZipValid(TestData.ZipWithUnicodeChars, out reason, null));
            Assert.IsTrue(valid, reason);
        }

        [Test]
        public void EnforceSizeLimit_HighAndLowLimits_DeletesWithSmallLimit()
        {
            // Arrange
            using (var inst     = new DisposableKSP())
            using (var config   = new FakeConfiguration(inst.KSP, inst.KSP.Name))
            using (var manager  = new GameInstanceManager(new NullUser(), config))
            using (var cacheDir = new TemporaryDirectory())
            using (var sut      = new NetModuleCache(manager,cacheDir))
            {
                var registry = CKAN.Registry.Empty(new RepositoryDataManager());

                // Act
                var stored   = sut.Store(TestData.DogeCoinFlag_101_module(),
                                         TestData.DogeCoinFlagZip(), null);

                // Assert
                FileAssert.Exists(stored);

                // Act
                sut.EnforceSizeLimit(100000, registry);

                // Assert
                FileAssert.Exists(stored);

                // Act
                sut.EnforceSizeLimit(40000, registry);

                // Assert
                FileAssert.DoesNotExist(stored);
            }
        }

        [Test]
        public void CheckFreeSpace_WithSmallAndLargeSizes_ThrowsIfLarge()
        {
            // Arrange
            using (var cacheDir = new TemporaryDirectory())
            using (var sut      = new NetModuleCache(cacheDir))
            {

                // Act / Assert
                Assert.DoesNotThrow(() => sut.CheckFreeSpace(1024));
                Assert.Throws<NotEnoughSpaceKraken>(() => sut.CheckFreeSpace(long.MaxValue));
            }
        }
    }
}
