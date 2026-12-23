using System;
using System.IO;
using System.Net;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using log4net;

using CKAN.Extensions;

// This WebClient child class does some complicated stuff, let's keep using it for now
#pragma warning disable SYSLIB0014

namespace CKAN
{
    public class ResumingWebClient : WebClient
    {
        public ResumingWebClient()
        {
            Encoding = System.Text.Encoding.UTF8;
        }

        /// <summary>
        /// A version of DownloadFileAsync that appends to its destination
        /// file if it already exists and skips downloading the bytes
        /// we already have.
        /// </summary>
        /// <param name="url">What to download</param>
        /// <param name="path">Where to save it</param>
        /// <param name="size">Size of the download</param>
        /// <param name="hasher">Hash algorithm to use, or null</param>
        /// <param name="cancelToken">Cancellation token to cancel the operation</param>
        public void DownloadFileAsyncWithResume(Uri url, string path, long size,
                                                HashAlgorithm? hasher,
                                                CancellationToken? cancelToken = default)
        {
            this.hasher = hasher;
            contentLength = 0;
            // A previous URL may have failed partway through with the same hasher.
            // We're about to hash the whole file, so discard whatever that left behind.
            hasher?.Initialize();
            Task.Run(() =>
            {
                var fi = new FileInfo(path);
                if (fi.Exists)
                {
                    using (var stream = fi.OpenRead())
                    {
                        hasher?.PartialHash(stream,
                                            new ProgressImmediate<int>(percent =>
                                                DownloadProgress?.Invoke(percent,
                                                                         percent * size / 100, size)),
                                            cancelToken);

                    }
                    log.DebugFormat("File exists at {0}, {1} bytes", path, fi.Length);
                    bytesToSkip = fi.Length;
                }
                else
                {
                    // Reset in case we try multiple with same webclient
                    bytesToSkip = 0;
                }
                startOver = false;
                OpenReadAsync(url, path);
            });
        }

        public void DownloadFileAsyncWithResume(Uri url, Stream stream, HashAlgorithm? hasher)
        {
            this.hasher = hasher;
            contentLength = 0;
            Task.Run(() =>
            {
                bytesToSkip = 0;
                OpenReadAsync(url, stream);
            });
        }

        /// <summary>
        /// Same as DownloadProgressChanged, but usable by us.
        /// Called with percent, bytes received, total bytes to receive.
        ///
        /// DownloadProgressChangedEventArg has an internal constructor
        /// and readonly properties, and everyplace that does make one
        /// is private instead of protected, so we have to reinvent this wheel.
        /// (Meanwhile AsyncCompletedEventArgs has none of these problems.)
        /// </summary>
        public event Action<int, long, long>? DownloadProgress;

        /// <summary>
        /// CancelAsync isn't virtual, so we make another function
        /// </summary>
        public void CancelAsyncOverridden()
        {
            if (cancelTokenSrc != null)
            {
                log.Debug("Cancellation requested, going through token");
                cancelTokenSrc?.Cancel();
            }
            else
            {
                log.Debug("Cancellation requested, using non-token means");
                CancelAsync();
            }
        }

        protected override WebRequest GetWebRequest(Uri address)
        {
            var request = base.GetWebRequest(address);
            // WebRequest.Timeout doesn't work for async requests on .NET Framework, so use our own timer
            responseTimedOut = false;
            responseTimer?.Dispose();
            responseTimer = new Timer(_ =>
                                      {
                                          log.InfoFormat("No response from {0}, giving up", address);
                                          responseTimedOut = true;
                                          request.Abort();
                                      },
                                      null, ResponseTimeoutMs, Timeout.Infinite);
            if (request is HttpWebRequest webRequest && bytesToSkip > 0)
            {
                log.DebugFormat("Skipping {0} bytes of {1}", bytesToSkip, address);
                webRequest.AddRange(bytesToSkip);
                webRequest.ReadWriteTimeout = timeoutMs;
            }
            return request;
        }

        protected override WebResponse GetWebResponse(WebRequest request, IAsyncResult result)
        {
            try
            {
                responseTimer?.Dispose();
                var response = base.GetWebResponse(request, result);
                contentLength = response.ContentLength;
                if (bytesToSkip > 0
                    && response is not HttpWebResponse { StatusCode: HttpStatusCode.PartialContent })
                {
                    log.InfoFormat("Can't resume {0}, starting over", request.RequestUri);
                    bytesToSkip = 0;
                    startOver   = true;
                }
                return response;
            }
            catch (Exception exc)
            when (responseTimedOut)
            {
                // Otherwise the user would be told that the request was canceled
                throw new WebException(new TimeoutException().Message, exc,
                                       WebExceptionStatus.Timeout, null);
            }
            catch (WebException wexc)
            when (wexc is
                  {
                      Status:   WebExceptionStatus.ProtocolError,
                      Response: HttpWebResponse
                                {
                                    StatusCode: HttpStatusCode.RequestedRangeNotSatisfiable,
                                }
                                response,
                  })
            {
                log.DebugFormat("GetWebResponse failed with range error, closing stream for {0}", request.RequestUri);
                #if NETFRAMEWORK
                // Don't save the error page into a file (confuses WebClient on dotnet)
                response.Close();
                #endif
                return response;
            }
        }

        protected override void OnOpenReadCompleted(OpenReadCompletedEventArgs e)
        {
            base.OnOpenReadCompleted(e);
            if (!e.Cancelled && e.Error == null)
            {
                var destination = e.UserState as string;
                using (var netStream = e.Result)
                {
                    if (!netStream.CanRead || contentLength == 0)
                    {
                        log.DebugFormat("OnOpenReadCompleted got closed stream or zero contentLength, skipping download to {0}",
                                        destination ?? "stream");
                        // Synthesize a progress update for 100% completion
                        if (!string.IsNullOrEmpty(destination)
                            && File.Exists(destination))
                        {
                            hasher?.TransformFinalBlock(new byte[16], 0, 0);
                            var fi = new FileInfo(destination);
                            DownloadProgress?.Invoke(100, fi.Length, fi.Length);
                        }
                    }
                    else
                    {
                        try
                        {
                            log.DebugFormat("OnOpenReadCompleted got open stream, appending to {0}",
                                            destination ?? "stream");
                            // file:// URLs don't support timeouts
                            if (netStream.CanTimeout)
                            {
                                log.DebugFormat("Default stream read timeout is {0}", netStream.ReadTimeout);
                                netStream.ReadTimeout = timeoutMs;
                            }
                            cancelTokenSrc = new CancellationTokenSource();
                            switch (e.UserState)
                            {
                                case string path:
                                    ToFile(netStream, path, cancelTokenSrc.Token);
                                    break;
                                case Stream stream:
                                    ToStream(netStream, stream, cancelTokenSrc.Token);
                                    break;
                            }
                            // Make sure caller knows we've finished
                            DownloadProgress?.Invoke(100, contentLength, contentLength);
                            cancelTokenSrc = null;
                        }
                        catch (OperationCanceledException exc)
                        {
                            log.Debug("Cancellation token threw, sending cancel completion");
                            OnDownloadFileCompleted(new AsyncCompletedEventArgs(exc, true, e.UserState));
                            return;
                        }
                        catch (Exception exc)
                        {
                            OnDownloadFileCompleted(new AsyncCompletedEventArgs(exc, false, e.UserState));
                            return;
                        }
                    }
                }
            }
            OnDownloadFileCompleted(new AsyncCompletedEventArgs(e.Error, e.Cancelled, e.UserState));
        }

        private void ToFile(Stream netStream, string path, CancellationToken token)
        {
            if (startOver)
            {
                // The server is sending the whole file, so don't append it to what we already have
                hasher?.Initialize();
            }
            using (var outStream = new FileStream(path,
                                                  startOver ? FileMode.Create : FileMode.Append,
                                                  FileAccess.Write))
            {
                ToStream(netStream, outStream, token);
            }
        }

        private void ToStream(Stream netStream, Stream outStream, CancellationToken token)
        {
            long totalBytes = 0;
            netStream.CopyTo(outStream, new ProgressImmediate<long>(bytesDownloaded =>
                {
                    totalBytes = bytesDownloaded;
                    DownloadProgress?.Invoke((int)(100 * bytesDownloaded / contentLength),
                                             bytesDownloaded, contentLength);
                }),
                TimeSpan.FromSeconds(5),
                hasher,
                token);
            // If the connection is lost, .NET Framework acts like it's the normal end of the file.
            // contentLength is negative if the server didn't tell us the size.
            if (contentLength > 0 && totalBytes < contentLength)
            {
                throw new WebException(string.Format(Properties.Resources.ResumingWebClientIncomplete,
                                                     totalBytes, contentLength),
                                       WebExceptionStatus.ConnectionClosed);
            }
        }

        /// <summary>
        /// Ideally the bytes to skip would be passed in the userToken param of OpenReadAsync,
        /// but GetWebRequest can't access it, so we store it here.
        /// </summary>
        private long bytesToSkip   = 0;
        private long contentLength = 0;
        /// <summary>
        /// True if we asked to resume but the server is sending the whole file
        /// </summary>
        private bool startOver     = false;
        private Timer?        responseTimer;
        private volatile bool responseTimedOut;
        private CancellationTokenSource? cancelTokenSrc;
        private HashAlgorithm?           hasher;

        /// <summary>
        /// How long to wait for the server to start responding
        /// </summary>
        internal int ResponseTimeoutMs { get; set; } = timeoutMs;

        private const int timeoutMs = 30 * 1000;
        private static readonly ILog log = LogManager.GetLogger(typeof(ResumingWebClient));
    }
}
