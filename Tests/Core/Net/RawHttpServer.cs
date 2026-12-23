using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace Tests.Core.Net
{
    /// <summary>
    /// Answers one request with full control over how the body is sent,
    /// to simulate slow or broken connections that WireMock can't
    /// </summary>
    internal sealed class RawHttpServer : IDisposable
    {
        /// <summary>
        /// Start listening
        /// </summary>
        /// <param name="contentLength">Length of body to promise in the headers</param>
        /// <param name="sendBody">Function to send the body, the connection is closed when it returns</param>
        public RawHttpServer(int contentLength, Action<Stream> sendBody)
        {
            listener.Start();
            Url = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
            Task.Run(() =>
            {
                using (var client = listener.AcceptTcpClient())
                using (var stream = client.GetStream())
                {
                    var reader = new StreamReader(stream);
                    while (!string.IsNullOrEmpty(reader.ReadLine()))
                    {
                        // Skip the request's headers
                    }
                    var headers = System.Text.Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Length: {contentLength}\r\nConnection: close\r\n\r\n");
                    stream.Write(headers, 0, headers.Length);
                    sendBody(stream);
                }
            });
        }

        public readonly Uri Url;

        public void Dispose()
        {
            listener.Stop();
        }

        private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
    }
}
