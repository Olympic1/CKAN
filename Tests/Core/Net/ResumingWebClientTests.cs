using System;
using System.ComponentModel;
using System.Diagnostics;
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

        [Test]
        public void DownloadFileAsyncWithResume_NoResponse_TimesOut()
        {
            // Arrange
            using (var tempDir = new TemporaryDirectory())
            using (var server  = WireMockServer.Start())
            {
                server.Given(Request.Create()
                                    .WithPath("/")
                                    .UsingGet())
                      .RespondWith(Response.Create()
                                           .WithStatusCode(HttpStatusCode.OK)
                                           .WithBody("Too late")
                                           .WithDelay(TimeSpan.FromSeconds(10)));
                var path = Path.Combine(tempDir, "target.zip");
                var sut  = new ResumingWebClient() { ResponseTimeoutMs = 500 };

                // Act
                var timer = Stopwatch.StartNew();
                var args  = Download(sut, new Uri(server.Url!), path, 0, null);

                // Assert
                Assert.Less(timer.Elapsed, TimeSpan.FromSeconds(8));
                Assert.IsFalse(args.Cancelled);
                Assert.AreEqual(WebExceptionStatus.Timeout, (args.Error as WebException)?.Status);
                FileAssert.DoesNotExist(path);
            }
        }

        [Test]
        public void DownloadFileAsyncWithResume_SlowBody_DoesNotTimeOut()
        {
            // Arrange
            // The time limit is for starting to respond, not for the whole download
            using (var tempDir = new TemporaryDirectory())
            using (var server  = new RawHttpServer(12, stream =>
                                                         {
                                                             stream.Write(new byte[] { 1, 2, 3, 4, 5, 6 }, 0, 6);
                                                             Thread.Sleep(2000);
                                                             stream.Write(new byte[] { 7, 8, 9, 10, 11, 12 }, 0, 6);
                                                         }))
            {
                var path = Path.Combine(tempDir, "target.zip");
                var sut  = new ResumingWebClient() { ResponseTimeoutMs = 1000 };

                // Act
                var args = Download(sut, server.Url, path, 12, null);

                // Assert
                Assert.IsNull(args.Error);
                CollectionAssert.AreEqual(Enumerable.Range(1, 12), File.ReadAllBytes(path));
            }
        }

        [Test]
        public void DownloadFileAsyncWithResume_ConnectionLost_FailsAndKeepsPartialFile()
        {
            // Arrange
            using (var tempDir = new TemporaryDirectory())
            using (var server  = new RawHttpServer(12, stream =>
                                                           stream.Write(new byte[] { 1, 2, 3, 4, 5, 6 }, 0, 6)))
            {
                var path = Path.Combine(tempDir, "target.zip");

                // Act
                var args = Download(new ResumingWebClient(), server.Url, path, 12, null);

                // Assert
                Assert.IsNotNull(args.Error);
                Assert.IsFalse(args.Cancelled);
                CollectionAssert.AreEqual(Enumerable.Range(1, 6), File.ReadAllBytes(path));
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
