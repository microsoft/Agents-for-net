// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Authentication;
using Microsoft.Agents.Authentication.Model;
using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Core.Models;
using Microsoft.Extensions.Logging;
using Moq;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Microsoft.Agents.Builder.Tests.App
{
    public class AuthenticatedAttachmentDownloaderTests
    {
        private const string BotId = "11111111-1111-1111-1111-111111111111";
        private const string FileTenant = "22222222-2222-2222-2222-222222222222";
        private const string ActivityTenant = "33333333-3333-3333-3333-333333333333";
        private const string DownloadUrl = "https://files.contoso.com/doc.txt?x=%2f%2B&tempauth=signed";
        private const string InstanceId = "44444444-4444-4444-4444-444444444444";
        private static readonly string FileToken = CreateFileToken("bot");
        private static readonly string InstanceToken = CreateFileToken("instance");

        [Theory]
        [InlineData(Channels.Webchat, false)]
        [InlineData(Channels.Webchat, true)]
        [InlineData(Channels.Directline, false)]
        [InlineData(Channels.Directline, true)]
        public async Task DownloadUrl_NonTeamsChannel_NeverResolvesSharePointCredentials(string channel, bool agenticInstance)
        {
            var scenario = CreateScenario(DownloadUrl, FileTenant);
            scenario.Context.Activity.ChannelId = channel;
            SetToken(scenario.Provider);
            if (agenticInstance)
            {
                scenario.Context.Activity.Recipient = new ChannelAccount { Role = RoleTypes.AgenticIdentity, AgenticAppId = InstanceId };
                scenario.Provider.As<IAgenticTokenProvider>().Setup(provider => provider.GetAgenticInstanceTokenAsync(
                        FileTenant, InstanceId, It.IsAny<IList<string>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(InstanceToken);
            }

            var files = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Empty(files);
            Assert.Empty(scenario.Handler.Urls);
            scenario.Connections.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData(Channels.Msteams)]
        [InlineData(Channels.M365Copilot)]
        public async Task DownloadUrl_TeamsChannels_AllowsAuthenticatedDownload(string channel)
        {
            var scenario = CreateScenario("https://files.contoso.com/doc.txt", FileTenant);
            scenario.Context.Activity.ChannelId = new ChannelId(channel, fullNotation: true);
            SetToken(scenario.Provider);

            var files = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Single(files);
            Assert.Equal("Bearer " + FileToken, Assert.Single(scenario.Handler.Authorizations));
        }

        [Theory]
        [InlineData("groupChat", false)]
        [InlineData("channel", false)]
        [InlineData("groupChat", true)]
        [InlineData("channel", true)]
        [InlineData("meeting", false)]
        [InlineData("", false)]
        public async Task DownloadUrl_NonPersonalScope_RejectsBeforeResolvingCredentials(string scope, bool agenticInstance)
        {
            var scenario = CreateScenario(DownloadUrl, FileTenant);
            scenario.Context.Activity.Conversation = new ConversationAccount { ConversationType = scope };
            SetToken(scenario.Provider);
            if (agenticInstance)
            {
                scenario.Context.Activity.Recipient = new ChannelAccount { Role = RoleTypes.AgenticIdentity, AgenticAppId = InstanceId };
                scenario.Provider.As<IAgenticTokenProvider>().Setup(provider => provider.GetAgenticInstanceTokenAsync(
                        FileTenant, InstanceId, It.IsAny<IList<string>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(InstanceToken);
            }

            var files = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Empty(files);
            Assert.Empty(scenario.Handler.Urls);
            scenario.Connections.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData("""{"aud":"https://graph.microsoft.com"}""", false, false)]
        [InlineData("""{"aud":"https://graph.microsoft.com"}""", true, false)]
        [InlineData("""{"aud":"https://graph.microsoft.com"}""", false, true)]
        [InlineData("""{"aud":"https://graph.microsoft.com"}""", true, true)]
        [InlineData(null, false, false)]
        [InlineData(null, true, false)]
        [InlineData("{}", false, false)]
        [InlineData("[]", false, false)]
        [InlineData("""{"aud":123}""", false, false)]
        [InlineData("""{"aud":"https://contoso.sharepoint.com.attacker.example"}""", false, false)]
        public async Task DownloadUrl_InvalidSharePointToken_IsNeverSent(string claims, bool signed, bool agenticInstance)
        {
            var scenario = CreateScenario(signed ? DownloadUrl : "https://files.contoso.com/doc.txt", FileTenant);
            string token = claims == null ? "opaque-token" : CreateToken(claims);
            if (agenticInstance)
            {
                scenario.Context.Activity.Recipient = new ChannelAccount { Role = RoleTypes.AgenticIdentity, AgenticAppId = InstanceId };
                scenario.Provider.As<IAgenticTokenProvider>().Setup(provider => provider.GetAgenticInstanceTokenAsync(
                        FileTenant, InstanceId, It.IsAny<IList<string>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(token);
            }
            else
            {
                scenario.Provider.Setup(provider => provider.GetAccessTokenAsync(
                        FileTenant, It.IsAny<string>(), It.IsAny<IList<string>>(),
                        true, false, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(token);
            }

            var files = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Equal(signed ? 1 : 0, files.Count);
            Assert.Equal(signed ? 1 : 0, scenario.Handler.Urls.Count);
            Assert.All(scenario.Handler.Authorizations, Assert.Null);
        }

        [Theory]
        [InlineData("00000003-0000-0ff1-ce00-000000000000")]
        [InlineData("00000003-0000-0ff1-ce00-000000000000/contoso.sharepoint.com@tenant")]
        [InlineData("api://00000003-0000-0ff1-ce00-000000000000")]
        [InlineData("https://contoso.sharepoint.com")]
        [InlineData("https://contoso.sharepoint.us")]
        [InlineData("https://contoso.sharepoint-mil.us")]
        [InlineData("https://contoso.sharepoint.cn")]
        [InlineData("https://CONTOSO.SHAREPOINT.COM./")]
        public async Task DownloadUrl_SharePointAudience_AllowsAuthenticatedDownload(string audience)
        {
            var scenario = CreateScenario("https://files.contoso.com/doc.txt", FileTenant);
            string token = CreateToken(JsonSerializer.Serialize(new { aud = audience }));
            scenario.Provider.Setup(provider => provider.GetAccessTokenAsync(
                    FileTenant, It.IsAny<string>(), It.IsAny<IList<string>>(),
                    true, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(token);

            var files = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Single(files);
            Assert.Equal("Bearer " + token, Assert.Single(scenario.Handler.Authorizations));
        }

        [Theory]
        [InlineData(FileTenant, FileTenant, RoleTypes.AgenticIdentity)]
        [InlineData(null, ActivityTenant, RoleTypes.AgenticIdentity)]
        [InlineData("", ActivityTenant, RoleTypes.AgenticIdentity)]
        [InlineData(FileTenant, FileTenant, null)]
        public async Task DownloadUrl_AgenticInstance_UsesItsOwnIdentityAndFileTenant(
            string fileTenant, string expectedTenant, string role)
        {
            var scenario = CreateScenario(DownloadUrl, fileTenant);
            scenario.Context.Activity.Recipient = new ChannelAccount
            {
                Role = role, AgenticAppId = InstanceId, TenantId = ActivityTenant
            };
            scenario.Context.Activity.ChannelData = new { tenant = new { id = BotId } };
            SetToken(scenario.Provider);
            scenario.Provider.As<IAgenticTokenProvider>().Setup(provider => provider.GetAgenticInstanceTokenAsync(
                    expectedTenant, InstanceId,
                    It.Is<IList<string>>(scopes => scopes.Count == 1 && scopes[0] == "https://files.contoso.com/.default"),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(InstanceToken);

            var files = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Single(files);
            Assert.Equal(new[] { DownloadUrl }, scenario.Handler.Urls);
            Assert.Equal(new[] { "Bearer " + InstanceToken }, scenario.Handler.Authorizations);
            scenario.Provider.Verify(provider => provider.GetAccessTokenAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IList<string>>(),
                It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task DownloadUrl_AgenticProvider_DoesNotRequireTraditionalBotTokenCapability()
        {
            var scenario = CreateScenario(DownloadUrl, FileTenant);
            scenario.Context.Activity.Recipient = new ChannelAccount { Role = RoleTypes.AgenticIdentity, AgenticAppId = InstanceId };
            var provider = new Mock<IAccessTokenProvider>(MockBehavior.Strict);
            provider.SetupGet(value => value.ConnectionSettings).Returns(scenario.Provider.Object.ConnectionSettings);
            provider.As<IAgenticTokenProvider>().Setup(value => value.GetAgenticInstanceTokenAsync(
                    FileTenant, InstanceId, It.IsAny<IList<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(InstanceToken);
            IAccessTokenProvider selected = provider.Object;
            scenario.Connections.Setup(value => value.TryGetConnection("files", out selected)).Returns(true);

            var files = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Single(files);
            Assert.Equal(new[] { "Bearer " + InstanceToken }, scenario.Handler.Authorizations);
        }

        [Theory]
        [InlineData(RoleTypes.AgenticIdentity, false)]
        [InlineData(null, false)]
        [InlineData(RoleTypes.AgenticUser, true)]
        [InlineData(null, true)]
        public async Task DownloadUrl_AgenticFiles_UseConfiguredAlternateBlueprint(string role, bool userTurn)
        {
            var scenario = CreateScenario(DownloadUrl, FileTenant, clientId: "55555555-5555-5555-5555-555555555555");
            scenario.Context.Activity.ServiceUrl = "https://smba.trafficmanager.net/amer/";
            scenario.Context.Activity.Recipient = new ChannelAccount
            {
                Role = role, AgenticAppId = InstanceId, AgenticUserId = userTurn ? "agentic-user" : null,
                TenantId = ActivityTenant
            };
            scenario.Context.Activity.Attachments[0].ContentUrl = "https://files.contoso.com/view/doc.txt";
            scenario.Provider.As<IAgenticTokenProvider>().Setup(value => value.GetAgenticInstanceTokenAsync(
                    FileTenant, InstanceId, It.IsAny<IList<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(InstanceToken);
            scenario.Provider.As<IAgenticTokenProvider>().Setup(value => value.GetAgenticUserTokenAsync(
                    ActivityTenant, InstanceId, "agentic-user", It.IsAny<IList<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync("instance-file-token");
            var primary = new Mock<IAccessTokenProvider>(MockBehavior.Strict);
            primary.SetupGet(value => value.ConnectionSettings).Returns(
                new ImmutableConnectionSettings(new Authentication.Msal.Model.ConnectionSettings
                {
                    ClientId = BotId, AlternateBlueprintConnectionName = "blueprint"
                }));
            var connections = new ConfigurationConnections(
                new Dictionary<string, IAccessTokenProvider>
                {
                    ["bot"] = primary.Object, ["blueprint"] = scenario.Provider.Object
                },
                [new ConnectionMapItem { ServiceUrl = "*", Connection = "bot" }]);
            var downloader = AttachmentDownloaderTests.CreateM365Downloader(scenario.Handler, connections, true);

            var files = await downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Single(files);
            Assert.Equal(new[] { "Bearer " + (userTurn ? "instance-file-token" : InstanceToken) }, scenario.Handler.Authorizations);
            Assert.StartsWith(userTurn ? "https://graph.microsoft.com/v1.0/shares/" : "https://files.contoso.com/doc.txt",
                Assert.Single(scenario.Handler.Urls));
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        public async Task DownloadUrl_AgenticTokenFailure_NeverFallsBackToBotToken(bool signed, bool emptyToken)
        {
            var scenario = CreateScenario(signed ? DownloadUrl : "https://files.contoso.com/doc.txt", FileTenant);
            scenario.Context.Activity.Recipient = new ChannelAccount { Role = RoleTypes.AgenticIdentity, AgenticAppId = InstanceId };
            SetToken(scenario.Provider);
            var acquisition = scenario.Provider.As<IAgenticTokenProvider>().Setup(provider => provider.GetAgenticInstanceTokenAsync(
                It.IsAny<string>(), InstanceId, It.IsAny<IList<string>>(), It.IsAny<CancellationToken>()));
            if (emptyToken)
            {
                acquisition.ReturnsAsync(" ");
            }
            else
            {
                acquisition.ThrowsAsync(new InvalidOperationException("instance credential unavailable"));
            }

            var files = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Equal(signed ? 1 : 0, files.Count);
            Assert.Equal(signed ? 1 : 0, scenario.Handler.Urls.Count);
            Assert.All(scenario.Handler.Authorizations, Assert.Null);
            scenario.Provider.Verify(provider => provider.GetAccessTokenAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IList<string>>(),
                It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Theory]
        [InlineData(RoleTypes.AgenticIdentity, null, false)]
        [InlineData(RoleTypes.AgenticIdentity, null, true)]
        [InlineData(RoleTypes.AgenticIdentity, " ", false)]
        [InlineData(null, null, false)]
        public async Task DownloadUrl_IncompleteAgenticInstance_NeverResolvesBotCredentials(string role, string instanceId, bool signed)
        {
            var scenario = CreateScenario(signed ? DownloadUrl : "https://files.contoso.com/doc.txt", FileTenant);
            scenario.Context.Activity.Recipient = new ChannelAccount { Role = role, AgenticAppId = instanceId };
            scenario.Context.Activity.Recipient.Properties["agenticAppBlueprintId"] = JsonSerializer.SerializeToElement(BotId);
            SetToken(scenario.Provider);

            var files = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Equal(signed ? 1 : 0, files.Count);
            Assert.Equal(signed ? 1 : 0, scenario.Handler.Urls.Count);
            Assert.All(scenario.Handler.Authorizations, Assert.Null);
            scenario.Connections.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task DownloadUrl_AgenticTokenCancellation_PropagatesWithoutFallback()
        {
            var scenario = CreateScenario(DownloadUrl, FileTenant);
            scenario.Context.Activity.Recipient = new ChannelAccount { Role = RoleTypes.AgenticIdentity, AgenticAppId = InstanceId };
            SetToken(scenario.Provider);
            scenario.Provider.As<IAgenticTokenProvider>().Setup(provider => provider.GetAgenticInstanceTokenAsync(
                    It.IsAny<string>(), InstanceId, It.IsAny<IList<string>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new OperationCanceledException());

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None));

            Assert.Empty(scenario.Handler.Urls);
        }

        [Theory]
        [InlineData(FileTenant, FileTenant)]
        [InlineData(null, ActivityTenant)]
        [InlineData("", ActivityTenant)]
        public async Task DownloadUrl_UsesBotIdentityFileTenantAndHostScope(string tenantId, string expectedTenant)
        {
            var scenario = CreateScenario(DownloadUrl, tenantId);
            scenario.Provider.Setup(provider => provider.GetAccessTokenAsync(
                    expectedTenant, "https://files.contoso.com", It.Is<IList<string>>(scopes =>
                        scopes.Count == 1 && scopes[0] == "https://files.contoso.com/.default"),
                    true, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(FileToken);

            var result = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            var file = Assert.Single(result);
            Assert.Equal("file-bytes", file.Content.ToString());
            Assert.Equal("doc.txt", file.Filename);
            Assert.Equal(new[] { DownloadUrl }, scenario.Handler.Urls);
            Assert.Equal(new[] { "Bearer " + FileToken }, scenario.Handler.Authorizations);
            scenario.Connections.Verify(connections => connections.TryGetConnection("files", out It.Ref<IAccessTokenProvider>.IsAny), Times.Once);
        }

        [Fact]
        public async Task DownloadUrl_DifferentTenantsAndHosts_DoNotReuseOneTurnToken()
        {
            var scenario = CreateScenario(DownloadUrl, FileTenant);
            scenario.Context.Activity.Attachments.Add(new Attachment
            {
                ContentType = "application/octet-stream",
                Content = new { downloadUrl = "https://other.contoso.com/doc.txt", tenantId = ActivityTenant }
            });
            scenario.Context.Activity.Attachments.Add(new Attachment
            {
                ContentType = "application/octet-stream",
                Content = new { downloadUrl = "https://files.contoso.com/second.txt", tenantId = ActivityTenant }
            });
            scenario.Provider.Setup(provider => provider.GetAccessTokenAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IList<string>>(),
                    true, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync((string tenant, string resource, IList<string> _, bool _, bool _, CancellationToken _) =>
                    CreateFileToken(tenant + ":" + resource));

            var result = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Equal(3, result.Count);
            Assert.Equal(new[]
            {
                "Bearer " + CreateFileToken(FileTenant + ":https://files.contoso.com"),
                "Bearer " + CreateFileToken(ActivityTenant + ":https://other.contoso.com"),
                "Bearer " + CreateFileToken(ActivityTenant + ":https://files.contoso.com")
            }, scenario.Handler.Authorizations);
        }

        [Theory]
        [InlineData("?tempauth=signed", 1)]
        [InlineData("?TEMPAuth=signed", 1)]
        [InlineData("?x=1&tempauth=signed", 1)]
        [InlineData("?tempauth", 1)]
        [InlineData("", 0)]
        [InlineData("?nottempauth=signed", 0)]
        [InlineData("?x=tempauth", 0)]
        [InlineData("#tempauth=signed", 0)]
        public async Task DownloadUrl_TokenFailure_FallsBackOnlyWithTemporaryAuthorization(string query, int expectedFiles)
        {
            var scenario = CreateScenario("https://files.contoso.com/doc.txt" + query, FileTenant);
            scenario.Provider.Setup(provider => provider.GetAccessTokenAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IList<string>>(),
                    true, false, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("private credential details"));

            var result = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Equal(expectedFiles, result.Count);
            Assert.Equal(expectedFiles, scenario.Handler.Urls.Count);
            Assert.All(scenario.Handler.Authorizations, Assert.Null);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("  ")]
        public async Task DownloadUrl_EmptyToken_FallsBackWithoutBearer(string token)
        {
            var scenario = CreateScenario(DownloadUrl, FileTenant);
            scenario.Provider.Setup(provider => provider.GetAccessTokenAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IList<string>>(),
                    true, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(token);

            var result = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Single(result);
            Assert.Null(Assert.Single(scenario.Handler.Authorizations));
        }

        [Fact]
        public async Task DownloadUrl_NoTemporaryAuthorization_UsesFileToken()
        {
            var scenario = CreateScenario("https://files.contoso.com/doc.txt", FileTenant);
            SetToken(scenario.Provider);

            var result = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Single(result);
            Assert.Equal(new[] { "Bearer " + FileToken }, scenario.Handler.Authorizations);
        }

        [Fact]
        public async Task DownloadUrl_NonDefaultPort_DerivesScopeFromHostWithoutChangingUrl()
        {
            const string url = "https://files.contoso.com:8443/doc.txt";
            var scenario = CreateScenario(url, FileTenant);
            scenario.Provider.Setup(provider => provider.GetAccessTokenAsync(
                    FileTenant, "https://files.contoso.com", It.Is<IList<string>>(scopes =>
                        scopes.Count == 1 && scopes[0] == "https://files.contoso.com/.default"),
                    true, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(FileToken);

            var result = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Single(result);
            Assert.Equal(new[] { url }, scenario.Handler.Urls);
            Assert.Equal(new[] { "Bearer " + FileToken }, scenario.Handler.Authorizations);
        }

        [Theory]
        [InlineData(123)]
        [InlineData(true)]
        public async Task DownloadUrl_MalformedFileTenant_DoesNotUseActivityTenant(object tenantId)
        {
            var scenario = CreateScenario("https://files.contoso.com/doc.txt", FileTenant);
            scenario.Context.Activity.Attachments[0].Content = new
            {
                downloadUrl = "https://files.contoso.com/doc.txt", tenantId
            };
            SetToken(scenario.Provider);

            var result = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Empty(result);
            Assert.Empty(scenario.Handler.Urls);
        }

        [Fact]
        public async Task DownloadUrl_MissingBothTenants_DoesNotUseConnectionTenant()
        {
            var scenario = CreateScenario("https://files.contoso.com/doc.txt", null);
            scenario.Context.Activity.ChannelData = null;
            SetToken(scenario.Provider);

            var result = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Empty(result);
            Assert.Empty(scenario.Handler.Urls);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task DownloadUrl_WrongIdentityOrMissingNamedConnection_DoesNotSwitchIdentity(bool connectionExists)
        {
            var scenario = CreateScenario("https://files.contoso.com/doc.txt", FileTenant,
                clientId: "44444444-4444-4444-4444-444444444444", connectionExists: connectionExists);
            scenario.Provider.Setup(provider => provider.GetAccessTokenAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IList<string>>(),
                    true, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync("wrong-identity-token");

            var result = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Empty(result);
            Assert.Empty(scenario.Handler.Urls);
            scenario.Connections.Verify(connections => connections.GetTokenProvider(
                It.IsAny<System.Security.Claims.ClaimsIdentity>(), It.IsAny<IActivity>()), Times.Never);
            scenario.Provider.Verify(provider => provider.GetAccessTokenAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IList<string>>(),
                It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Theory]
        [InlineData("http://files.contoso.com/doc.txt")]
        [InlineData("https://user:password@files.contoso.com/doc.txt")]
        [InlineData("https://evil.example/doc.txt")]
        [InlineData("https://127.0.0.1/doc.txt")]
        public async Task DownloadUrl_InvalidOrDisallowedUrl_IsRejectedBeforeResolvingCredentials(string url)
        {
            var scenario = CreateScenario(url, FileTenant);

            var result = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Empty(result);
            Assert.Empty(scenario.Handler.Urls);
            scenario.Connections.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task DownloadUrl_TokenCancellation_PropagatesWithoutFallback()
        {
            var scenario = CreateScenario(DownloadUrl, FileTenant);
            using var cancellation = new CancellationTokenSource();
            scenario.Provider.Setup(provider => provider.GetAccessTokenAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IList<string>>(),
                    true, false, cancellation.Token))
                .Returns(() =>
                {
                    cancellation.Cancel();
                    return Task.FromCanceled<string>(cancellation.Token);
                });

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                scenario.Downloader.DownloadFilesAsync(scenario.Context, null, cancellation.Token));

            Assert.Empty(scenario.Handler.Urls);
        }

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized)]
        [InlineData(HttpStatusCode.Forbidden)]
        public async Task DownloadUrl_HttpFailure_DoesNotRetryAnonymously(HttpStatusCode status)
        {
            var scenario = CreateScenario(DownloadUrl, FileTenant,
                response: _ => new HttpResponseMessage(status));
            SetToken(scenario.Provider);

            var result = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Empty(result);
            Assert.Equal(new[] { "Bearer " + FileToken }, scenario.Handler.Authorizations);
        }

        [Theory]
        [InlineData("/second.txt", true)]
        [InlineData("https://cdn.contoso.com/second.txt", false)]
        public async Task DownloadUrl_Redirect_BindsTokenToOriginalOrigin(string target, bool retainAuthorization)
        {
            var scenario = CreateScenario(DownloadUrl, FileTenant, response: count => count == 1
                ? new HttpResponseMessage(HttpStatusCode.Redirect)
                {
                    Headers = { Location = new Uri(target, UriKind.RelativeOrAbsolute) }
                }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("file-bytes") });
            SetToken(scenario.Provider);

            var result = await scenario.Downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Single(result);
            Assert.Equal(new[] { "Bearer " + FileToken, retainAuthorization ? "Bearer " + FileToken : null },
                scenario.Handler.Authorizations);
        }

        [Fact]
        public async Task DownloadUrl_TokenFailure_DiagnosticsExcludeExceptionAndSignedUrl()
        {
            var scenario = CreateScenario(DownloadUrl, FileTenant);
            scenario.Provider.Setup(provider => provider.GetAccessTokenAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IList<string>>(),
                    true, false, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("private credential details"));
            var logger = new Mock<ILogger<M365AttachmentDownloader>>();
            var messages = new List<string>();
            logger.Setup(value => value.Log(
                    It.IsAny<LogLevel>(), It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
                    It.IsAny<Exception>(), It.IsAny<Func<It.IsAnyType, Exception, string>>()))
                .Callback(new InvocationAction(invocation =>
                {
                    messages.Add(invocation.Arguments[2].ToString());
                    Assert.Null(invocation.Arguments[3]);
                }));
            var downloader = new M365AttachmentDownloader(scenario.Connections.Object,
                Mock.Of<IHttpClientFactory>(), new M365AttachmentDownloaderOptions { TokenProviderName = "files" },
                null, new PublicResolver(), new HttpClient(scenario.Handler), logger.Object);

            var result = await downloader.DownloadFilesAsync(scenario.Context, null, CancellationToken.None);

            Assert.Single(result);
            Assert.NotEmpty(messages);
            Assert.All(messages, message =>
            {
                Assert.DoesNotContain("private credential details", message);
                Assert.DoesNotContain("signed", message);
                Assert.DoesNotContain("contoso", message);
            });
        }

        private static void SetToken(Mock<ITenantAccessTokenProvider> provider)
        {
            provider.Setup(value => value.GetAccessTokenAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IList<string>>(),
                    true, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(FileToken);
        }

        private static string CreateFileToken(string marker)
            => CreateToken(JsonSerializer.Serialize(new { aud = "00000003-0000-0ff1-ce00-000000000000", marker }));

        private static string CreateToken(string claims)
            => "e30." + Convert.ToBase64String(Encoding.UTF8.GetBytes(claims))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".signature";

        private static (M365AttachmentDownloader Downloader, TurnContext Context,
            Mock<ITenantAccessTokenProvider> Provider, Mock<IConnections> Connections, FileHandler Handler)
            CreateScenario(string url, string tenantId, string clientId = BotId, bool connectionExists = true,
                Func<int, HttpResponseMessage> response = null)
        {
            var provider = new Mock<ITenantAccessTokenProvider>(MockBehavior.Strict);
            provider.As<IAgenticTokenProvider>();
            provider.SetupGet(value => value.ConnectionSettings).Returns(
                new ImmutableConnectionSettings(new Authentication.Msal.Model.ConnectionSettings { ClientId = clientId }));
            IAccessTokenProvider selected = provider.Object;
            var connections = new Mock<IConnections>(MockBehavior.Strict);
            connections.Setup(value => value.TryGetConnection("files", out selected)).Returns(connectionExists);
            var handler = new FileHandler(response);
            var downloader = AttachmentDownloaderTests.CreateM365Downloader(handler, connections.Object, true,
                options: new M365AttachmentDownloaderOptions { TokenProviderName = "files" });
            var context = new TurnContext(new SimpleAdapter(), new Activity
            {
                Type = ActivityTypes.Message,
                ChannelId = Channels.Msteams,
                ChannelData = new { tenant = new { id = ActivityTenant } },
                Attachments =
                [
                    new Attachment
                    {
                        Name = "doc.txt",
                        ContentType = "application/vnd.microsoft.teams.file.download.info",
                        Content = new { downloadUrl = url, tenantId }
                    }
                ]
            })
            {
                Identity = AgentClaims.CreateIdentity(BotId)
            };
            return (downloader, context, provider, connections, handler);
        }

        private sealed class PublicResolver : IHostAddressResolver
        {
            public Task<IPAddress[]> GetHostAddressesAsync(string hostNameOrAddress, CancellationToken cancellationToken)
                => Task.FromResult(new[] { IPAddress.Parse("203.0.113.10") });
        }

        private sealed class FileHandler(Func<int, HttpResponseMessage> response) : HttpMessageHandler
        {
            public List<string> Urls { get; } = [];
            public List<string> Authorizations { get; } = [];

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Urls.Add(request.RequestUri.OriginalString);
                Authorizations.Add(request.Headers.Authorization?.ToString());
                return Task.FromResult(response?.Invoke(Urls.Count)
                    ?? new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("file-bytes")
                    });
            }
        }
    }
}
