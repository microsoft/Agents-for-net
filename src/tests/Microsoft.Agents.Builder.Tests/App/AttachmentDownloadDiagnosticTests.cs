// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Authentication;
using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Connector;
using Microsoft.Agents.Core.Models;
using Microsoft.Extensions.Logging;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Microsoft.Agents.Builder.Tests.App
{
    public class AttachmentDownloadDiagnosticTests
    {
        private const string BotId = "11111111-1111-1111-1111-111111111111";
        private const string TenantId = "22222222-2222-2222-2222-222222222222";

        [Fact]
        public async Task TokenAcquisitionFailure_LogsSharePointTokenDiagnosticWithoutPrivateDetails()
        {
            var scenario = CreateScenario();
            scenario.Provider.Setup(provider => provider.GetAccessTokenAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IList<string>>(),
                    true, false, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("private credential details https://private.example/?tempauth=secret"));

            var result = await DownloadAsync(scenario);

            Assert.Empty(result);
            Assert.Equal(0, scenario.Handler.Requests);
            AssertDiagnostic(scenario.Logger, "FileSharePointTokenException", "couldn't get a SharePoint token");
        }

        [Theory]
        [InlineData("bot", 401, "FileAccessException", "SharePoint refused the request for the app (status 401)")]
        [InlineData("bot", 403, "FileAccessException", "SharePoint refused the request for the app (status 403)")]
        [InlineData("graph", 401, "FileAccessException", "the token presented for the agentic user was rejected")]
        [InlineData("graph", 403, "FileAccessException", "access was denied for the agentic user")]
        [InlineData("inline", 401, "InlineImageAccessException", "the Bot API token presented for the app was rejected (status 401)")]
        [InlineData("inline", 403, "InlineImageAccessException", "access was denied for the app (status 403)")]
        [InlineData("inline", 415, "InlineImageTransformationException", "Ask the user to send the image as a file attachment instead")]
        [InlineData("bot", 404, "FileDownloadException", "the file wasn't found (status 404). It may have been deleted or moved.")]
        [InlineData("bot", 429, "FileDownloadException", "the request was throttled (status 429). Retry later.")]
        [InlineData("bot", 503, "FileDownloadException", "the request failed (status 503).")]
        [InlineData("bot", 500, "FileDownloadException", "the request failed (status 500).")]
        [InlineData("graph", 500, "HttpRequestException", "failed to download file through Graph as 'AgenticUser': 500")]
        [InlineData("inline", 500, "HttpRequestException", "failed to download inline image for the app: 500")]
        public async Task HttpFailure_LogsRouteSpecificTeamsDiagnostic(
            string route, int status, string errorName, string guidance)
        {
            var scenario = CreateScenario(route, status);

            var result = await DownloadAsync(scenario);

            Assert.Empty(result);
            Assert.Equal(1, scenario.Handler.Requests);
            AssertDiagnostic(scenario.Logger, errorName, guidance);
        }

        [Theory]
        [InlineData(429, 22)]
        [InlineData(503, 22)]
        public async Task Throttling_LogsRetryAfterWithoutRetrying(int status, int retrySeconds)
        {
            var scenario = CreateScenario(status: status);
            scenario.Handler.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(retrySeconds));

            var result = await DownloadAsync(scenario);

            Assert.Empty(result);
            Assert.Equal(1, scenario.Handler.Requests);
            AssertDiagnostic(scenario.Logger, "FileDownloadException",
                $"the request was throttled (status {status}). Retry after 22 seconds.");
        }

        [Fact]
        public async Task Throttling_LogsRetryAfterDate()
        {
            var scenario = CreateScenario(status: 503);
            scenario.Handler.RetryAfter = new RetryConditionHeaderValue(new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero));

            var result = await DownloadAsync(scenario);

            Assert.Empty(result);
            Assert.Equal(1, scenario.Handler.Requests);
            AssertDiagnostic(scenario.Logger, "FileDownloadException", "Retry after Wed, 01 Jan 2031 00:00:00 GMT.");
        }

        [Theory]
        [InlineData(true, """{"exp":946684800}""", "FileUrlExpiredException")]
        [InlineData(false, """{"exp":946684800}""", "FileUrlExpiredException")]
        [InlineData(true, """{"exp":"4102444800"}""", "FileAccessException")]
        [InlineData(false, """{"exp":"4102444800"}""", "FileAccessException")]
        [InlineData(true, "not-json", "FileAccessException")]
        [InlineData(false, "not-json", "FileUrlExpiredException")]
        public async Task DownloadUrlRefusal_UsesExpiryEvidenceOnlyAfterTheRequest(
            bool tokenSent, string grantClaims, string errorName)
        {
            var scenario = CreateScenario(status: 403);
            string grant = Convert.ToBase64String(Encoding.UTF8.GetBytes(grantClaims))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            scenario.Context.Activity.Attachments[0].Content = new
            {
                downloadUrl = "https://files.contoso.com/doc.txt?tempauth=e30." + grant + ".signature",
                tenantId = TenantId
            };
            if (!tokenSent)
            {
                scenario.Provider.Setup(provider => provider.GetAccessTokenAsync(
                        It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IList<string>>(),
                        true, false, It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new InvalidOperationException("private credential details"));
            }

            var result = await DownloadAsync(scenario);

            Assert.Empty(result);
            Assert.Equal(1, scenario.Handler.Requests);
            AssertDiagnostic(scenario.Logger, errorName, errorName == "FileUrlExpiredException"
                ? "the file has to be sent again" : "SharePoint refused the request for the app");
        }

        [Theory]
        [InlineData("""{"exp":"\ud800"}""")]
        [InlineData("""{"exp":1e1000}""")]
        [InlineData("""{"exp":"-1"}""")]
        [InlineData("""{"exp":"1e10"}""")]
        [InlineData("""{"exp":null}""")]
        public async Task MalformedExpiry_LogsUnknownExpiryWithoutThrowing(string claims)
        {
            var scenario = CreateScenario(status: 401);
            scenario.Context.Activity.Attachments[0].Content = new
            {
                downloadUrl = "https://files.contoso.com/doc.txt?tempauth="
                    + Uri.EscapeDataString(Convert.ToBase64String(Encoding.UTF8.GetBytes(claims))),
                tenantId = TenantId
            };

            var result = await DownloadAsync(scenario);

            Assert.Empty(result);
            Assert.Equal(1, scenario.Handler.Requests);
            AssertDiagnostic(scenario.Logger, "FileAccessException", "expiry couldn't be read");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Expiry_RecognizesFormEncodedGrantAndCaseInsensitiveKey(bool escapedSpaces)
        {
            var scenario = CreateScenario(status: 403);
            string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"exp\":946684800,\"pad\":\"\uFFFF\"}"));
            scenario.Context.Activity.Attachments[0].Content = new
            {
                downloadUrl = "https://files.contoso.com/doc.txt?t%65MpAuTh=prefix."
                    + Uri.EscapeDataString(escapedSpaces ? payload.Replace('+', ' ') : payload) + ".suffix",
                tenantId = TenantId
            };

            var result = await DownloadAsync(scenario);

            Assert.Empty(result);
            Assert.Equal(1, scenario.Handler.Requests);
            AssertDiagnostic(scenario.Logger, "FileUrlExpiredException", "the file has to be sent again");
        }

        [Fact]
        public async Task OversizedGrant_LogsUnknownExpiryWithoutThrowing()
        {
            var scenario = CreateScenario(status: 403);
            scenario.Context.Activity.Attachments[0].Content = new
            {
                downloadUrl = "https://files.contoso.com/doc.txt?tempauth=" + new string('a', 20 * 1024),
                tenantId = TenantId
            };

            var result = await DownloadAsync(scenario);

            Assert.Empty(result);
            Assert.Equal(1, scenario.Handler.Requests);
            AssertDiagnostic(scenario.Logger, "FileAccessException", "expiry couldn't be read");
        }

        [Fact]
        public async Task MissingGraphPermissions_LogsAgenticCredentialGuidanceBeforeSendingRequest()
        {
            var scenario = CreateScenario("graph");
            scenario.Provider.As<IAgenticTokenProvider>().Setup(provider => provider.GetAgenticUserTokenAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<IList<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync("e30." + Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"roles":["User.Read"]}""")) + ".signature");

            var result = await DownloadAsync(scenario);

            Assert.Empty(result);
            Assert.Equal(0, scenario.Handler.Requests);
            AssertDiagnostic(scenario.Logger, "FileCredentialException",
                "the agentic user has no usable Graph permissions");
        }

        [Theory]
        [InlineData("unknown", "unknown")]
        [InlineData("meeting", "meeting")]
        [InlineData("https://private.example/?tempauth=secret", "unknown")]
        public async Task UnsupportedGraphScope_LogsScopeDiagnosticBeforeSendingRequest(string scope, string loggedScope)
        {
            var scenario = CreateScenario("graph");
            scenario.Context.Activity.Conversation.ConversationType = scope;

            var result = await DownloadAsync(scenario);

            Assert.Empty(result);
            Assert.Equal(0, scenario.Handler.Requests);
            AssertDiagnostic(scenario.Logger, "FileScopeNotSupportedException",
                $"downloading files from '{loggedScope}' conversations is not supported via SDK at this time");
        }

        private static void AssertDiagnostic(RecordingLogger logger, string errorName, string guidance)
        {
            var entry = logger.Entries.Last();
            Assert.Equal(errorName, entry.Event.Name);
            Assert.NotEqual(0, entry.Event.Id);
            Assert.Contains(guidance, entry.Message);
            Assert.All(logger.Entries, log =>
            {
                Assert.Null(log.Exception);
                Assert.DoesNotContain("private", log.Message);
                Assert.DoesNotContain("tempauth", log.Message);
                Assert.DoesNotContain("InnerException", log.Message);
            });
        }

        private static Task<IList<InputFile>> DownloadAsync(Scenario scenario)
            => scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

        private static Scenario CreateScenario(string route = "bot", int status = 200)
        {
            var provider = new Mock<ITenantAccessTokenProvider>();
            provider.SetupGet(value => value.ConnectionSettings).Returns(
                new ImmutableConnectionSettings(new Authentication.Msal.Model.ConnectionSettings { ClientId = BotId }));
            provider.Setup(value => value.GetAccessTokenAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IList<string>>(),
                    true, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync("e30." + Convert.ToBase64String(Encoding.UTF8.GetBytes(
                    """{"aud":"00000003-0000-0ff1-ce00-000000000000"}""")) + ".signature");
            provider.As<IAgenticTokenProvider>().Setup(value => value.GetAgenticUserTokenAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<IList<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync("graph-token");
            IAccessTokenProvider selected = provider.Object;
            var connections = new Mock<IConnections>();
            connections.Setup(value => value.TryGetConnection("files", out selected)).Returns(true);
            var logger = new RecordingLogger();
            var handler = new FileHandler { Status = status };
            var downloader = AttachmentDownloaderTests.CreateM365Downloader(handler, connections.Object, true,
                options: new M365AttachmentDownloaderOptions { TokenProviderName = "files" }, logger: logger);
            var context = new TurnContext(new SimpleAdapter(), new Activity
            {
                Type = ActivityTypes.Message,
                ChannelId = Channels.Msteams,
                ServiceUrl = "https://files.contoso.com/amer/",
                Conversation = new ConversationAccount { ConversationType = "personal" },
                Recipient = new ChannelAccount
                {
                    Role = route == "graph" ? RoleTypes.AgenticUser : RoleTypes.Agent,
                    TenantId = TenantId,
                    AgenticAppId = route == "graph" ? BotId : null,
                    AgenticUserId = route == "graph" ? "agentic-user" : null
                },
                Attachments =
                [
                    new Attachment
                    {
                        Name = "doc.txt",
                        ContentType = route == "inline" ? "image/png" : "application/vnd.microsoft.teams.file.download.info",
                        ContentUrl = route == "inline"
                            ? "https://files.contoso.com/amer/v3/attachments/pic-1/views/original"
                            : "https://files.contoso.com/view/doc.txt",
                        Content = route == "bot"
                            ? new { downloadUrl = "https://files.contoso.com/doc.txt", tenantId = TenantId }
                            : new object()
                    }
                ]
            }, AgentClaims.CreateIdentity(BotId));
            var connector = new Mock<IConnectorClient>();
            connector.As<IRestTransport>().Setup(value => value.GetHttpClientAsync()).Returns(() =>
            {
                var client = new HttpClient();
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "image-token");
                return Task.FromResult(client);
            });
            context.Services.Set(connector.Object);
            return new Scenario(downloader, context, provider, logger, handler);
        }

        private sealed class Scenario(
            M365AttachmentDownloader downloader, TurnContext context, Mock<ITenantAccessTokenProvider> provider,
            RecordingLogger logger, FileHandler handler)
        {
            public M365AttachmentDownloader Downloader { get; } = downloader;
            public TurnContext Context { get; } = context;
            public Mock<ITenantAccessTokenProvider> Provider { get; } = provider;
            public RecordingLogger Logger { get; } = logger;
            public FileHandler Handler { get; } = handler;
        }

        private sealed class RecordingLogger : ILogger<M365AttachmentDownloader>
        {
            public List<(EventId Event, string Message, Exception Exception)> Entries { get; } = [];
            public IDisposable BeginScope<TState>(TState state) => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
                => Entries.Add((eventId, formatter(state, exception), exception));
        }

        private sealed class FileHandler : HttpMessageHandler
        {
            public int Status { get; set; }
            public int Requests { get; private set; }
            public RetryConditionHeaderValue RetryAfter { get; set; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests++;
                var response = new HttpResponseMessage((HttpStatusCode)Status)
                {
                    Content = new StringContent("private service body https://private.example/?tempauth=secret")
                };
                response.Headers.RetryAfter = RetryAfter;
                return Task.FromResult(response);
            }
        }
    }
}
