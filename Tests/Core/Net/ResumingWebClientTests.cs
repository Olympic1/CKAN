using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading;

using NUnit.Framework;
using WireMock.Server;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

using CKAN;
using Tests.Data;

namespace Tests.Core.Net
{
    [TestFixture]
    public class ResumingWebClientTests
    {
        [Test]
        public void DownloadFileAsyncWithResume_RequestedRangeNotSatisfiable_FileUnchanged()
        {
            // Arrange
            using (var tempDir = new TemporaryDirectory())
            using (var server  = WireMockServer.Start())
            {
                server.Given(Request.Create()
                                    .WithPath("/")
                                    .UsingGet())
                      .RespondWith(Response.Create()
                                           .WithStatusCode(HttpStatusCode.RequestedRangeNotSatisfiable)
                                           .WithHeader("Content-Type", "text/plain")
                                           .WithBody("Error page from server"));
                var path = Path.Combine(tempDir, "target.zip");
                File.Copy(TestData.DogeCoinFlagZip(), path);
                bool done = false;
                var sut = new ResumingWebClient();
                sut.DownloadFileCompleted += (_, _) => done = true;

                // Act
                sut.DownloadFileAsyncWithResume(new Uri(server.Url!), path,
                                                new FileInfo(path).Length, null);
                while (!done)
                {
                    Thread.Sleep(100);
                }

                // Assert
                FileAssert.AreEqual(TestData.DogeCoinFlagZip(), path);
            }
        }

        [Test]
        public void DownloadFileAsyncWithResume_ServerIgnoresRange_StartsOver()
        {
            // Arrange
            using (var tempDir = new TemporaryDirectory())
            using (var server  = WireMockServer.Start())
            using (var hasher  = SHA256.Create())
            {
                var expected = File.ReadAllBytes(TestData.DogeCoinFlagZip());
                server.Given(Request.Create()
                                    .WithPath("/")
                                    .UsingGet())
                      .RespondWith(Response.Create()
                                           .WithStatusCode(HttpStatusCode.OK)
                                           .WithBody(expected));
                var path = Path.Combine(tempDir, "target.zip");
                File.WriteAllBytes(path, expected.Take(expected.Length / 2).ToArray());

                // Act
                var args = Download(new ResumingWebClient(), new Uri(server.Url!), path,
                                    expected.Length, hasher);

                // Assert
                Assert.IsNull(args.Error);
                FileAssert.AreEqual(TestData.DogeCoinFlagZip(), path);
                using (var expectedHasher = SHA256.Create())
                {
                    CollectionAssert.AreEqual(expectedHasher.ComputeHash(expected), hasher.Hash);
                }
            }
        }

        private static AsyncCompletedEventArgs Download(ResumingWebClient sut, Uri url, string path,
                                                        long size, HashAlgorithm? hasher)
        {
            using (var done = new ManualResetEvent(false))
            {
                AsyncCompletedEventArgs? result = null;
                sut.DownloadFileCompleted += (_, args) =>
                {
                    result = args;
                    done.Set();
                };
                sut.DownloadFileAsyncWithResume(url, path, size, hasher);
                Assert.IsTrue(done.WaitOne(TimeSpan.FromSeconds(30)), "Download never finished");
                return result!;
            }
        }
    }
}
