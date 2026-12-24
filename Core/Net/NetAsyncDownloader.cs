using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading;

using Autofac;
using log4net;

namespace CKAN
{
    /// <summary>
    /// Download lots of files at once!
    /// </summary>
    public partial class NetAsyncDownloader
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(NetAsyncDownloader));

        public  readonly IUser  User;
        private readonly string userAgent;
        private readonly Func<HashAlgorithm?> getHashAlgo;

        /// <summary>
        /// Raised when data arrives for a download
        /// </summary>
        public event Action<DownloadTarget, long, long>? TargetProgress;
        public event Action<ByteRateCounter>?            OverallProgress;

        private readonly object dlMutex = new object();
        // These are replaced for each batch, so a previous batch can still finish using its own.
        // Protected by dlMutex.
        private List<DownloadPart> downloads       = new List<DownloadPart>();
        private List<DownloadPart> queuedDownloads = new List<DownloadPart>();
        private ManualResetEvent   complete_or_canceled = new ManualResetEvent(false);
        private int completed_downloads;

        private readonly ByteRateCounter rateCounter = new ByteRateCounter();

        // For inter-thread communication
        private volatile bool download_canceled;
        private readonly CancellationToken cancelToken;

        /// <summary>
        /// Invoked when a download completes or fails.
        /// </summary>
        /// <param>The download that is done</param>
        /// <param>Exception thrown if failed</param>
        /// <param>ETag of the URL</param>
        public event Action<DownloadTarget, Exception?, string?, string>? onOneCompleted;

        /// <summary>
        /// Returns a perfectly boring NetAsyncDownloader
        /// </summary>
        public NetAsyncDownloader(IUser user,
                                  Func<HashAlgorithm?> getHashAlgo,
                                  string? userAgent = null,
                                  CancellationToken cancelToken = default)
        {
            User = user;
            this.userAgent = userAgent ?? Net.UserAgentString;
            this.getHashAlgo = getHashAlgo;
            this.cancelToken = cancelToken;
        }

        public static void DownloadWithProgress(IReadOnlyCollection<DownloadTarget> downloadTargets,
                                                string?                             userAgent,
                                                IUser?                              user = null)
        {
            var downloader = new NetAsyncDownloader(user ?? new NullUser(), () => null, userAgent);
            downloader.onOneCompleted += (target, error, etag, hash) =>
            {
                if (error != null)
                {
                    user?.RaiseError("{0}", error.ToString());
                }
            };
            downloader.DownloadAndWait(downloadTargets);
        }

        /// <summary>
        /// Downloads that were requested but haven't completed or failed yet
        /// </summary>
        internal IReadOnlyCollection<DownloadTarget> ActiveTargets
        {
            get
            {
                lock (dlMutex)
                {
                    return downloads.Union(queuedDownloads)
                                    .Where(dl => !dl.completed)
                                    .Select(dl => dl.target)
                                    .ToArray();
                }
            }
        }

        /// <summary>
        /// Start a new batch of downloads, or add to the current one if it's still in progress.
        /// If any downloads fail, only the caller that started the batch gets an exception,
        /// which includes the failures of any downloads added later.
        /// </summary>
        /// <param name="targets">The downloads to begin</param>
        public void DownloadAndWait(IReadOnlyCollection<DownloadTarget> targets)
        {
            bool                               joining;
            ManualResetEvent                   batchDone;
            IReadOnlyCollection<DownloadPart>? batch = null;
            lock (dlMutex)
            {
                joining = downloads.Count + queuedDownloads.Count > completed_downloads
                          // Don't add to a batch that was canceled
                          && !complete_or_canceled.WaitOne(0);
                if (joining)
                {
                    // Some downloads are still in progress, add to the current batch
                    foreach (var target in targets)
                    {
                        DownloadModule(new DownloadPart(target, userAgent, SHA256.Create()));
                    }
                }
                else
                {
                    if (targets.Count < 1)
                    {
                        // Nothing would ever signal completion
                        return;
                    }

                    completed_downloads = 0;
                    // Make sure we are ready to start a fresh batch.
                    // Each batch gets its own signal because others may still be waiting for the old one.
                    complete_or_canceled = new ManualResetEvent(false);

                    // Start the downloads!
                    Download(targets);
                    batch = downloads;
                }
                batchDone = complete_or_canceled;
            }

            if (batch == null)
            {
                // Wait for completion along with original caller
                // so we can handle completion tasks for the added mods.
                // The downloads need the mutex to finish, so we can't be holding it now!
                batchDone.WaitOne();
                return;
            }

            rateCounter.Start();

            log.Debug("Waiting for downloads to finish...");
            batchDone.WaitOne();

            rateCounter.Stop();

            log.Debug("Downloads finished");

            var old_download_canceled = download_canceled;
            // Set up the inter-thread comms for next time. Can not be done at the start
            // of the method as the thread could pause on the opening line long enough for
            // a user to cancel.

            download_canceled = false;

            // If the user cancelled our progress, then signal that.
            if (old_download_canceled || cancelToken.IsCancellationRequested)
            {
                List<DownloadPart> inProgress;
                lock (dlMutex)
                {
                    log.DebugFormat("User clicked cancel, discarding {0} queued downloads: {1}", queuedDownloads.Count, string.Join(", ", queuedDownloads.SelectMany(dl => dl.target.urls)));
                    // Ditch anything we haven't started
                    queuedDownloads.Clear();
                    // Abort all our traditional downloads, if there are any.
                    inProgress = batch.Where(dl => dl.bytesLeft > 0 && dl.error == null).ToList();
                }
                log.DebugFormat("Telling {0} in progress downloads to abort: {1}", inProgress.Count, string.Join(", ", inProgress.SelectMany(dl => dl.target.urls)));
                foreach (var download in inProgress)
                {
                    log.DebugFormat("Telling download of {0} to abort", string.Join(", ", download.target.urls));
                    download.Abort();
                    log.DebugFormat("Done requesting abort of {0}", string.Join(", ", download.target.urls));
                }

                log.Debug("Throwing cancellation kraken");
                // Signal to the caller that the user cancelled the download.
                throw new CancelledActionKraken(Properties.Resources.NetAsyncDownloaderCancelled);
            }

            // Check to see if we've had any errors. If so, then release the kraken!
            var exceptions = batch.SelectMany(dl => dl.error switch
                                                    {
                                                        DownloadErrorsKraken dlKrak => dlKrak.Exceptions,
                                                        Exception => Enumerable.Repeat(
                                                            new KeyValuePair<DownloadTarget, Exception>(dl.target, dl.error), 1),
                                                        null => Enumerable.Empty<KeyValuePair<DownloadTarget, Exception>>(),
                                                    })
                                  .OfType<KeyValuePair<DownloadTarget, Exception>>()
                                  .ToList();

            if (exceptions.FirstOrDefault(pair => pair.Value is WebException
                                                  {
                                                      Status: WebExceptionStatus.SecureChannelFailure,
                                                  })
                is KeyValuePair<DownloadTarget, Exception>
                {
                    Key:   DownloadTarget { urls: { Count: > 0 } urls },
                    Value: WebException wex,
                })
            {
                throw new MissingCertificateKraken(urls.First(), null, wex);
            }

            var throttled = exceptions.Select(kvp => kvp.Value is WebException wex
                                                     && wex.Response is HttpWebResponse hresp
                                                     // Handle HTTP 403 used for throttling
                                                     && hresp.StatusCode == HttpStatusCode.Forbidden
                                                     && kvp.Key.urls.LastOrDefault() is Uri url
                                                     && url.IsAbsoluteUri
                                                     && Net.ThrottledHosts.TryGetValue(url.Host, out Uri? infoUrl)
                                                     && infoUrl is not null
                                                         ? new RequestThrottledKraken(url, infoUrl, wex)
                                                         : null)
                                      .OfType<RequestThrottledKraken>()
                                      .FirstOrDefault();
            if (throttled is not null)
            {
                throw throttled;
            }

            if (exceptions.Count > 0)
            {
                throw new DownloadErrorsKraken(exceptions);
            }

            // Yay! Everything worked!
            log.Debug("Done downloading");
        }

        /// <summary>
        /// Downloads our files.
        /// </summary>
        /// <param name="targets">A collection of DownloadTargets</param>
        private void Download(IReadOnlyCollection<DownloadTarget> targets)
        {
            downloads       = new List<DownloadPart>();
            queuedDownloads = new List<DownloadPart>();
            foreach (var t in targets)
            {
                DownloadModule(new DownloadPart(t, userAgent, getHashAlgo?.Invoke()));
            }
        }

        private void DownloadModule(DownloadPart dl)
        {
            if (shouldQueue(dl.CurrentUri))
            {
                if (!queuedDownloads.Contains(dl))
                {
                    log.DebugFormat("Enqueuing download of {0}", dl.CurrentUri);
                    // Throttled host already downloading, we will get back to this later
                    queuedDownloads.Add(dl);
                }
            }
            else
            {
                log.DebugFormat("Beginning download of {0}", dl.CurrentUri);

                lock (dlMutex)
                {
                    if (!downloads.Contains(dl))
                    {
                        downloads.Add(dl);

                        // Schedule for us to get back progress reports.
                        dl.Progress += FileProgressReport;

                        // And schedule a notification if we're done (or if something goes wrong)
                        dl.Done += FileDownloadComplete;
                    }
                    queuedDownloads.Remove(dl);
                }

                // Encode spaces to avoid confusing URL parsers
                User.RaiseMessage(Properties.Resources.NetAsyncDownloaderDownloading,
                                  dl.CurrentUri.ToString().Replace(" ", "%20"));

                // Start the download!
                dl.Download(cancelToken);
            }
        }

        /// <summary>
        /// Check whether a given download should be deferred to be started later.
        /// Decision is made based on whether we're already downloading something
        /// else from the same host.
        /// </summary>
        /// <param name="url">A URL we want to download</param>
        /// <returns>
        /// true to queue, false to start immediately
        /// </returns>
        private bool shouldQueue(Uri url)
            => !url.IsFile && url.IsAbsoluteUri
               // Ignore inactive downloads
               && downloads.Except(queuedDownloads)
                           .Any(dl => dl.CurrentUri != url
                                      // Look for active downloads from the same host
                                      && (dl.CurrentUri.IsAbsoluteUri && dl.CurrentUri.Host == url.Host)
                                      // Consider done if no bytes left
                                      && dl.bytesLeft > 0
                                      // Consider done if already tried and failed
                                      && dl.error == null);

        private void triggerCompleted()
        {
            // Signal that we're done.
            complete_or_canceled.Set();
        }

        /// <summary>
        /// Generates a download progress report.
        /// </summary>
        /// <param name="download">The download that progressed</param>
        /// <param name="bytesDownloaded">The bytes downloaded</param>
        /// <param name="bytesToDownload">The total amount of bytes we expect to download</param>
        private void FileProgressReport(DownloadPart download, long bytesDownloaded, long bytesToDownload)
        {
            download.size      = bytesToDownload;
            download.bytesLeft = download.size - bytesDownloaded;
            TargetProgress?.Invoke(download.target, download.bytesLeft, download.size);

            lock (dlMutex)
            {
                var queuedSize = queuedDownloads.Sum(dl => dl.target.size);
                rateCounter.Size      = queuedSize + downloads.Sum(dl => dl.size);
                rateCounter.BytesLeft = queuedSize + downloads.Sum(dl => dl.bytesLeft);
            }

            OverallProgress?.Invoke(rateCounter);

            if (cancelToken.IsCancellationRequested)
            {
                download_canceled = true;
                triggerCompleted();
            }
        }

        private void PopFromQueue(string host)
        {
            // Make sure the threads don't trip on one another
            lock (dlMutex)
            {
                var next = queuedDownloads.FirstOrDefault(qDl =>
                    !qDl.CurrentUri.IsAbsoluteUri || qDl.CurrentUri.Host == host);
                if (next != null)
                {
                    log.DebugFormat("Attempting to start queued download {0}", string.Join(", ", next.target.urls));
                    // Start this host's next queued download
                    DownloadModule(next);
                }
            }
        }

        /// <summary>
        /// This method gets called back by `WebClient` when a download is completed.
        /// It in turncalls the onCompleted hook when *all* downloads are finished.
        /// </summary>
        private void FileDownloadComplete(DownloadPart dl,
                                          Exception?   error,
                                          bool         canceled,
                                          string?      etag,
                                          string       hash)
        {
            var doneUri = dl.CurrentUri;
            if (error != null)
            {
                log.InfoFormat("Error downloading {0}: {1}", doneUri, error.Message);

                // Check whether there are any alternate download URLs remaining
                if (!canceled && dl.HaveMoreUris)
                {
                    TryNextUri(dl);
                    // Check the host that just failed for queued downloads
                    PopFromQueue(doneUri.Host);
                    // Short circuit the completion process so the fallback can run
                    return;
                }
                else
                {
                    dl.error = error;
                }
            }
            else
            {
                log.InfoFormat("Finished downloading {0}", string.Join(", ", dl.target.urls));
                dl.bytesLeft = 0;
                // Let calling code find out how big this file is
                dl.target.CalculateSize();
            }

            PopFromQueue(doneUri.Host);

            try
            {
                // Tell calling code that this file is ready
                onOneCompleted?.Invoke(dl.target, dl.error, etag, hash);
            }
            catch (InvalidModuleFileKraken exc)
            when (dl.HaveMoreUris && !cancelToken.IsCancellationRequested)
            {
                // This host gave us the wrong file, but another one might have the right one.
                // The bad file is already deleted, so this will start from scratch.
                log.InfoFormat("Invalid file from {0}: {1}", doneUri, exc.Message);
                TryNextUri(dl);
                return;
            }
            catch (Exception exc)
            {
                // Capture anything that goes wrong with the post-download process as well
                dl.error ??= exc;
            }

            // Make sure the threads don't trip on one another
            lock (dlMutex)
            {
                dl.completed = true;
                // Ignore leftovers from a previous batch that was canceled
                if (downloads.Contains(dl)
                    && ++completed_downloads >= downloads.Count + queuedDownloads.Count)
                {
                    log.DebugFormat("Triggering completion at {0} completed, {1} started, {2} queued", completed_downloads, downloads.Count, queuedDownloads.Count);
                    triggerCompleted();
                }
            }
        }

        /// <summary>
        /// Fall back to a download's next URL.
        /// Either re-queues it or starts it, depending on active downloads.
        /// </summary>
        private void TryNextUri(DownloadPart dl)
        {
            // Without this, two threads could both start a download from the same host
            lock (dlMutex)
            {
                dl.NextUri();
                // Zero would mean that it's done and doesn't occupy its host
                dl.bytesLeft = Math.Max(1, dl.size);
                DownloadModule(dl);
            }
        }
    }
}
