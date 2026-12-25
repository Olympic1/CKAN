using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Newtonsoft.Json;
using NUnit.Framework;

using CKAN;
using Tests.Data;

namespace Tests.Core.Repositories
{
    [TestFixture]
    public class RepositoryDataTests
    {
        [Test]
        public void FromJson_AfterSaveTo_SameData()
        {
            using (var dir = new TemporaryDirectory())
            {
                // Arrange
                var path = Path.Combine(dir, "saved.json");
                var orig = RepositoryData.FromJson(TestData.TestRepository(), null)!;

                // Act
                orig.SaveTo(path);
                var loaded = RepositoryData.FromJson(path, null)!;

                // Assert
                CollectionAssert.IsNotEmpty(loaded.AvailableModules!);
                Assert.AreEqual(Sorted(orig), Sorted(loaded));
            }
        }

        [TestCase(@"""license"": ""not-a-license""",
                  TestName = "FromJson_BadLicense_OnlySkipsBadVersion"),
         TestCase(@"""license"": ""MIT"", ""abstract"": { ""a"": [ ""}"" ] }",
                  TestName = "FromJson_ObjectInsteadOfString_OnlySkipsBadVersion"),
         TestCase(@"""license"": ""MIT"", ""ksp_version"": ""1.0"", ""ksp_version_min"": ""1.0""",
                  TestName = "FromJson_ConflictingGameVersions_OnlySkipsBadVersion"),
         TestCase(@"""license"": ""MIT"", ""install"": 7",
                  TestName = "FromJson_NumberInsteadOfArray_OnlySkipsBadVersion"),
        ]
        public void FromJson_BadVersion_OnlySkipsBadVersion(string badProperties)
        {
            // Arrange / Act
            var data = Load(Repo(Mod("ModA", Version("ModA", "1.0"),
                                             Version("ModA", "2.0", badProperties),
                                             Version("ModA", "3.0")),
                                 Mod("ModB", Version("ModB", "1.0"))))!;

            // Assert
            CollectionAssert.AreEquivalent(new string[] { "ModA", "ModB" },
                                           data.AvailableModules!.Keys);
            CollectionAssert.AreEqual(new string[] { "3.0", "1.0" },
                                      Versions(data, "ModA"));
            CollectionAssert.AreEqual(new string[] { "1.0" },
                                      Versions(data, "ModB"));
        }

        [Test]
        public void FromJson_NullVersion_Skipped()
        {
            // Arrange / Act
            var data = Load(Repo(Mod("ModA", Version("ModA", "1.0"),
                                             @"""2.0"": null")))!;

            // Assert
            CollectionAssert.AreEqual(new string[] { "1.0" },
                                      Versions(data, "ModA"));
        }

        [Test]
        public void FromJson_AllVersionsBad_OtherModsStillLoaded()
        {
            // Arrange / Act
            var data = Load(Repo(Mod("ModA", Version("ModA", "1.0", @"""license"": ""not-a-license""")),
                                 Mod("ModB", Version("ModB", "1.0"))))!;

            // Assert
            CollectionAssert.AreEqual(new string[] { "1.0" },
                                      Versions(data, "ModB"));
            CollectionAssert.IsEmpty(Versions(data, "ModA"));
        }

        [Test]
        public void FromJson_KeyDiffersFromVersion_KeyPreserved()
        {
            // Arrange / Act
            // These compare as equal, so older data can have one as the key and the other in the module
            var data = Load(Repo(Mod("ModA", Version("ModA", "1.01").Replace(@"""1.01"": {",
                                                                             @"""1.0001"": {"))))!;

            // Assert
            StringAssert.Contains(@"""1.0001"":{", JsonConvert.SerializeObject(data));
            CollectionAssert.AreEqual(new string[] { "1.01" }, Versions(data, "ModA"));
        }

        [Test]
        public void FromJson_EqualVersions_FirstWins()
        {
            // Arrange / Act
            var data = Load(Repo(Mod("ModA", Version("ModA", "1.01"),
                                             Version("ModA", "1.0001"))))!;

            // Assert
            CollectionAssert.AreEqual(new string[] { "1.01" }, Versions(data, "ModA"));
        }

        [TestCase("Braces } ] { [ , :"),
         TestCase(@"Quotes "" and \ backslashes \"" \\"),
         TestCase("Ends in a backslash \\"),
         TestCase("Line\r\nbreaks\tand tabs"),
         TestCase("Ünïcödé 火箭 🚀"),
         TestCase(@"""available_modules"": { ""module_version"": {")]
        public void FromJson_SpecialCharacters_Preserved(string special)
        {
            // Arrange / Act
            var data = Load(Repo(Mod("ModA", Version("ModA", "1.0",
                                                     $@"""license"": ""MIT"", ""abstract"": {JsonConvert.ToString(special)}"),
                                             Version("ModA", "2.0"))))!;

            // Assert
            CollectionAssert.AreEqual(new string[] { "2.0", "1.0" }, Versions(data, "ModA"));
            Assert.AreEqual(special,
                            data.AvailableModules!["ModA"].AllAvailable().Last().@abstract);
        }

        [Test]
        public void FromJson_OtherProperties_Loaded()
        {
            // Arrange / Act
            var data = Load(@"{ ""download_counts"":     { ""ModA"": 5, ""Mod\u0042"": 7 },
                                ""unknown_property"":    [ 1, { ""a"": ""]"" }, null ],
                                ""known_game_versions"": [ ""1.0.5"", ""1.12.5"" ],
                                ""repositories"":        [ { ""name"": ""other"", ""uri"": ""https://example.com/"" } ],
                                ""available_modules"":   { } }")!;

            // Assert
            CollectionAssert.IsEmpty(data.AvailableModules!);
            CollectionAssert.AreEqual(new int[] { 5, 7 }, data.DownloadCounts!.Values);
            CollectionAssert.AreEqual(new string[] { "ModA", "ModB" }, data.DownloadCounts!.Keys);
            CollectionAssert.AreEqual(new string[] { "1.0.5", "1.12.5" },
                                      data.KnownGameVersions!.Select(v => v.ToString()));
            CollectionAssert.AreEqual(new string[] { "other" },
                                      data.Repositories!.Select(r => r.name));
        }

        [TestCase("{}"),
         TestCase(@"{ ""available_modules"": null, ""download_counts"": null }")]
        public void FromJson_MissingProperties_Null(string json)
        {
            // Arrange / Act
            var data = Load(json)!;

            // Assert
            Assert.IsNull(data.AvailableModules);
            Assert.IsNull(data.DownloadCounts);
            Assert.IsNull(data.KnownGameVersions);
            Assert.IsNull(data.Repositories);
        }

        [TestCase(""),
         TestCase("\r\n"),
         TestCase("null")]
        public void FromJson_NoObject_ReturnsNull(string json)
        {
            Assert.IsNull(Load(json));
        }

        [Test]
        public void FromJson_FileMissing_ReturnsNull()
        {
            using (var dir = new TemporaryDirectory())
            {
                Assert.IsNull(RepositoryData.FromJson(Path.Combine(dir, "missing.json"), null));
            }
        }

        [Test]
        public void FromJson_Truncated_Throws()
        {
            // Arrange
            var json = Repo(Mod("ModA", Version("ModA", "1.0")));

            // Act / Assert
            for (int length = 1; length < json.Length; ++length)
            {
                Assert.That(() => Load(json.Substring(0, length)),
                            Throws.InstanceOf<JsonException>(),
                            $"Truncated to {length} of {json.Length}");
            }
        }

        [Test]
        public void FromJson_WithProgress_ReachesOneHundred()
        {
            // Arrange
            var percents = new List<int>();

            // Act
            RepositoryData.FromJson(TestData.TestRepository(),
                                    new ProgressImmediate<int>(p =>
                                    {
                                        lock (percents)
                                        {
                                            percents.Add(p);
                                        }
                                    }));

            // Assert
            Assert.AreEqual(100, percents.Max());
            Assert.GreaterOrEqual(percents.Min(), 0);
        }

        private static RepositoryData? Load(string json)
        {
            using (var dir = new TemporaryDirectory())
            {
                var path = Path.Combine(dir, "repo.json");
                File.WriteAllText(path, json, System.Text.Encoding.UTF8);
                return RepositoryData.FromJson(path, null);
            }
        }

        // Parallel loading means the modules can be in any order
        private static string Sorted(RepositoryData data)
            => JsonConvert.SerializeObject(new SortedDictionary<string, AvailableModule>(data.AvailableModules!))
               + JsonConvert.SerializeObject(data.DownloadCounts);

        private static string[] Versions(RepositoryData data, string identifier)
            => data.AvailableModules!.TryGetValue(identifier, out AvailableModule? am) && am != null
                ? am.AllAvailable().Select(m => m.version.ToString()).ToArray()
                : Array.Empty<string>();

        private static string Repo(params string[] mods)
            => $@"{{ ""available_modules"": {{ {string.Join(", ", mods)} }} }}";

        private static string Mod(string identifier, params string[] versions)
            => $@"""{identifier}"": {{ ""module_version"": {{ {string.Join(", ", versions)} }} }}";

        private static string Version(string identifier,
                                      string version,
                                      string extraProperties = @"""license"": ""MIT""")
            => $@"""{version}"": {{ ""spec_version"": 1, ""identifier"": ""{identifier}"", ""name"": ""{identifier}"", ""abstract"": ""A mod"", ""author"": ""me"", ""version"": ""{version}"", ""download"": ""https://example.com/{identifier}.zip"", {extraProperties} }}";
    }
}
