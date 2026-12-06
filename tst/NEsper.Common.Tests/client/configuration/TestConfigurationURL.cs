///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

namespace com.espertech.esper.common.client.configuration
{
    [TestFixture]
    public class TestConfigurationURL : AbstractCommonTest
    {
        private const string URL_ERROR_MESSAGE = "could not configure from URL";

        private Configuration config;
        private string tempDirectory;

        [SetUp]
        public void SetUp()
        {
            config = new Configuration(container);
            tempDirectory = Path.Combine(
                Path.GetTempPath(),
                "nesper config " + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDirectory);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(tempDirectory)) {
                Directory.Delete(tempDirectory, true);
            }
        }

        [Test]
        public void TestFileUriWithEscapedPath()
        {
            var url = new Uri(CopyConfigToTempDirectory());
            Assert.That(url.IsFile, Is.True);
            Assert.That(url.AbsoluteUri, Does.Contain("%20"));

            var result = config.Configure(url);

            Assert.That(result, Is.SameAs(config));
            TestConfigurationParser.AssertFileConfig(config);
        }

        [Test]
        public void TestFileUriClosesFile()
        {
            var path = CopyConfigToTempDirectory();

            config.Configure(new Uri(path));

            Assert.DoesNotThrow(
                () => {
                    using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
                    }
                });
            Assert.DoesNotThrow(() => File.Delete(path));
        }

        [Test]
        public void TestFileUriMissingFile()
        {
            var url = new Uri(Path.Combine(tempDirectory, "missing.cfg.xml"));

            var exception = Assert.Throws<EPException>(() => config.Configure(url));

            Assert.That(exception.Message, Does.Contain(URL_ERROR_MESSAGE));
            Assert.That(exception.InnerException, Is.InstanceOf<FileNotFoundException>());
        }

        [Test]
        public void TestFileUriMissingDirectory()
        {
            var url = new Uri(Path.Combine(tempDirectory, "missing", "missing.cfg.xml"));

            var exception = Assert.Throws<EPException>(() => config.Configure(url));

            Assert.That(exception.Message, Does.Contain(URL_ERROR_MESSAGE));
            Assert.That(exception.InnerException, Is.InstanceOf<DirectoryNotFoundException>());
        }

        [Test]
        public void TestFileUriLockedFile()
        {
            var path = CopyConfigToTempDirectory();
            var url = new Uri(path);

            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
                var exception = Assert.Throws<EPException>(() => config.Configure(url));

                Assert.That(exception.Message, Does.Contain(URL_ERROR_MESSAGE));
                Assert.That(exception.InnerException, Is.InstanceOf<IOException>());
            }
        }

        [Test]
        public void TestHttpUri()
        {
            var file = ResourceManager.ResolveResourceFile(TestConfiguration.ESPER_TEST_CONFIG);
            var body = File.ReadAllBytes(file.FullName);

            using var server = new SingleRequestServer("200 OK", "application/xml", body);
            var result = config.Configure(server.GetUrl("/esper.cfg.xml"));

            Assert.That(result, Is.SameAs(config));
            TestConfigurationParser.AssertFileConfig(config);
            Assert.That(server.GetRequestLine(), Does.StartWith("GET /esper.cfg.xml "));
        }

        [Test]
        public void TestHttpUriNotFound()
        {
            using var server = new SingleRequestServer("404 Not Found", null, Array.Empty<byte>());
            var url = server.GetUrl("/esper.cfg.xml");

            var exception = Assert.Throws<HttpRequestException>(() => config.Configure(url));

            Assert.That(exception.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        }

        [Test]
        public void TestRelativeUri()
        {
            var url = new Uri("esper.cfg.xml", UriKind.Relative);

            Assert.Throws<InvalidOperationException>(() => config.Configure(url));
        }

        private string CopyConfigToTempDirectory()
        {
            var source = ResourceManager.ResolveResourceFile(TestConfiguration.ESPER_TEST_CONFIG);
            var target = Path.Combine(tempDirectory, "esper.test.readconfig.cfg.xml");
            File.Copy(source.FullName, target);
            return target;
        }

        /// <summary>
        /// A loopback HTTP server that answers exactly one request with a fixed response.
        /// </summary>
        private sealed class SingleRequestServer : IDisposable
        {
            private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

            private readonly TcpListener listener;
            private readonly CancellationTokenSource cancellation;
            private readonly Task<string> serverTask;

            public SingleRequestServer(
                string status,
                string contentType,
                byte[] body)
            {
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                cancellation = new CancellationTokenSource(Timeout);
                serverTask = Task.Run(() => ServeAsync(status, contentType, body, cancellation.Token));
            }

            public Uri GetUrl(string path)
            {
                var port = ((IPEndPoint) listener.LocalEndpoint).Port;
                return new Uri($"http://127.0.0.1:{port}{path}");
            }

            public string GetRequestLine()
            {
                Assert.That(serverTask.Wait(Timeout), Is.True, "the server did not finish the request");
                return serverTask.Result;
            }

            public void Dispose()
            {
                cancellation.Cancel();
                listener.Stop();
                try {
                    serverTask.Wait(Timeout);
                }
                catch (AggregateException) {
                    // the server was stopped before it finished; the test reports its own failure
                }

                cancellation.Dispose();
            }

            private async Task<string> ServeAsync(
                string status,
                string contentType,
                byte[] body,
                CancellationToken token)
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                using var stream = client.GetStream();

                var request = new StringBuilder();
                var buffer = new byte[1024];
                while (!request.ToString().Contains("\r\n\r\n")) {
                    var count = await stream.ReadAsync(buffer.AsMemory(), token);
                    if (count == 0) {
                        break;
                    }

                    request.Append(Encoding.ASCII.GetString(buffer, 0, count));
                }

                var header = new StringBuilder();
                header.Append("HTTP/1.1 ").Append(status).Append("\r\n");
                if (contentType != null) {
                    header.Append("Content-Type: ").Append(contentType).Append("\r\n");
                }

                header.Append("Content-Length: ").Append(body.Length).Append("\r\n");
                header.Append("Connection: close\r\n\r\n");

                await stream.WriteAsync(Encoding.ASCII.GetBytes(header.ToString()).AsMemory(), token);
                await stream.WriteAsync(body.AsMemory(), token);
                await stream.FlushAsync(token);

                return request.ToString().Split("\r\n")[0];
            }
        }
    }
} // end of namespace
