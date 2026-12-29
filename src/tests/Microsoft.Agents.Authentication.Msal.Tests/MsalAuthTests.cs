// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Azure.Core;
using Microsoft.Agents.Authentication.Msal.Model;
using Microsoft.Agents.Core.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Client;
using Moq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Microsoft.Agents.Authentication.Msal.Tests
{
    public class MsalAuthTests
    {
        private static readonly Mock<IServiceProvider> _service = new Mock<IServiceProvider>();

        private static readonly Dictionary<string, string> _configSettings = new()
        {
            { "Connections:ServiceConnection:Settings:AuthType", "ClientSecret" },
            { "Connections:ServiceConnection:Settings:ClientId", "test-id" },
            { "Connections:ServiceConnection:Settings:ClientSecret", "test-secret" },
            { "Connections:ServiceConnection:Settings:TenantId", "test-tenant" },
        };
        private const string SettingsSection = "Connections:ServiceConnection:Settings";

        IConfiguration _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(_configSettings)
            .Build();

        private const string ResourceUrl = "https://example.com";
        private readonly List<string>  _scopes = ["scope1"];

        [Fact]
        public async Task TenantAccessToken_SecretRequirementDoesNotChangeChannelAuthentication()
        {
            var service = CreateTenantTokenServices(new TestHttpClientFactory());
            var msal = new MsalAuth(service.Object, _configuration.GetSection(SettingsSection));
            ITenantAccessTokenProvider provider = msal;

            await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetAccessTokenAsync(
                "11111111-1111-1111-1111-111111111111", ResourceUrl, _scopes, requireNonSecretCredential: true));

            Assert.Equal("token", await msal.GetAccessTokenAsync(ResourceUrl, _scopes));
        }

        [Theory]
        [InlineData(AuthTypes.UserManagedIdentity, "22222222-2222-2222-2222-222222222222")]
        [InlineData(AuthTypes.SystemManagedIdentity, "22222222-2222-2222-2222-222222222222")]
        [InlineData(AuthTypes.UserManagedIdentity, null)]
        [InlineData(AuthTypes.SystemManagedIdentity, null)]
        public async Task TenantAccessToken_ManagedIdentityRejectsDifferentOrUnknownTenant(AuthTypes authType, string homeTenant)
        {
            var msal = new MsalAuth(_service.Object, new ConnectionSettings
            {
                AuthType = authType,
                ClientId = "test-id",
                TenantId = homeTenant
            });
            ITenantAccessTokenProvider provider = msal;

            await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetAccessTokenAsync(
                "11111111-1111-1111-1111-111111111111", ResourceUrl, _scopes, requireNonSecretCredential: true));
        }

        [Fact]
        public async Task TenantAccessToken_CancellationPreventsAcquisition()
        {
            var msal = new MsalAuth(_service.Object, _configuration.GetSection(SettingsSection));
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            ITenantAccessTokenProvider provider = msal;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetAccessTokenAsync(
                "11111111-1111-1111-1111-111111111111", ResourceUrl, _scopes, cancellationToken: cancellation.Token));
        }

        [Theory]
        [InlineData("https://file-authority.example.com/common")]
        [InlineData("https://file-authority.example.com/33333333-3333-3333-3333-333333333333")]
        [InlineData(null)]
        public async Task TenantAccessToken_CertificateUsesRequestedTenantAndIsolatesTokenCache(string authority)
        {
            var requests = new List<(string Url, string ClientId, string Scope)>();
            var factory = new TestHttpClientFactory(async request =>
            {
                var form = await ParseFormBodyAsync(request);
                requests.Add((request.RequestUri.AbsoluteUri, form["client_id"], form["scope"]));
                Assert.True(form.ContainsKey("client_assertion"));
                Assert.False(form.ContainsKey("client_secret"));
            }, echoRequestedScopes: true);
            using var certificate = CreateSelfSignedCertificate("tenant-access-token");
            var services = CreateTenantTokenServices(factory);
            services.Setup(value => value.GetService(typeof(ICertificateProvider)))
                .Returns(Mock.Of<ICertificateProvider>(provider => provider.GetCertificate() == certificate));
            var clientId = Guid.NewGuid().ToString();
            var msal = new MsalAuth(services.Object, new ConnectionSettings
            {
                AuthType = AuthTypes.Certificate,
                ClientId = clientId,
                TenantId = "33333333-3333-3333-3333-333333333333",
                Authority = authority
            });
            ITenantAccessTokenProvider provider = msal;
            const string tenantOne = "11111111-1111-1111-1111-111111111111";
            const string tenantTwo = "22222222-2222-2222-2222-222222222222";
            const string resource = "https://files.contoso.com";
            IList<string> scopes = ["https://files.contoso.com/.default"];

            await provider.GetAccessTokenAsync(tenantOne, resource, scopes, requireNonSecretCredential: true);
            await provider.GetAccessTokenAsync(tenantOne, resource, scopes, requireNonSecretCredential: true);
            await provider.GetAccessTokenAsync(tenantTwo, resource, scopes, requireNonSecretCredential: true);
            await provider.GetAccessTokenAsync(tenantOne, "https://other.contoso.com",
                ["https://other.contoso.com/.default"], requireNonSecretCredential: true);
            await provider.GetAccessTokenAsync(tenantOne, resource,
                ["https://files.contoso.com/other"], requireNonSecretCredential: true);

            Assert.Equal(4, requests.Count);
            Assert.All(requests, request => Assert.Equal(clientId, request.ClientId));
            var authorityHost = authority == null ? "login.microsoftonline.com" : "file-authority.example.com";
            Assert.Equal($"https://{authorityHost}/{tenantOne}/oauth2/v2.0/token", requests[0].Url);
            Assert.Equal($"https://{authorityHost}/{tenantTwo}/oauth2/v2.0/token", requests[1].Url);
            Assert.Equal("https://other.contoso.com/.default", requests[2].Scope);
            Assert.Equal("https://files.contoso.com/other", requests[3].Scope);
        }

        private static Mock<IServiceProvider> CreateTenantTokenServices(IHttpClientFactory factory)
        {
            var services = new Mock<IServiceProvider>();
            services.Setup(value => value.GetService(typeof(IOptions<MsalAuthConfigurationOptions>)))
                .Returns(Options.Create(new MsalAuthConfigurationOptions()));
            services.Setup(value => value.GetService(typeof(ILogger<MsalAuth>)))
                .Returns(Mock.Of<ILogger<MsalAuth>>());
            services.Setup(value => value.GetService(typeof(IHttpClientFactory))).Returns(factory);
            return services;
        }

        [Theory]
        [InlineData("appidacr")]
        [InlineData("azpacr")]
        public async Task TenantAccessToken_NonSecretRequirementRefreshesCachedSecretToken(string claim)
        {
            string secretToken = "e30." + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
                $"{{\"{claim}\":\"1\"}}")) + ".signature";
            string certificateToken = "e30." + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
                $"{{\"{claim}\":\"2\"}}")) + ".signature";
            var requests = new List<string>();
            var factory = new TestHttpClientFactory(async request =>
            {
                var form = await ParseFormBodyAsync(request);
                requests.Add(form.ContainsKey("client_secret") ? "client_secret" : "client_assertion");
            }, echoRequestedScopes: true, accessTokenFactory: () => requests.Count == 1 ? secretToken : certificateToken);
            using var certificate = CreateSelfSignedCertificate("cached-secret-token");
            var services = CreateTenantTokenServices(factory);
            services.Setup(value => value.GetService(typeof(ICertificateProvider)))
                .Returns(Mock.Of<ICertificateProvider>(provider => provider.GetCertificate() == certificate));
            string clientId = Guid.NewGuid().ToString();
            const string tenant = "11111111-1111-1111-1111-111111111111";
            const string resource = "https://contoso.sharepoint.com";
            IList<string> scopes = ["https://contoso.sharepoint.com/.default"];
            var secretProvider = new MsalAuth(services.Object, new ConnectionSettings
            {
                AuthType = AuthTypes.ClientSecret, ClientId = clientId, TenantId = tenant, ClientSecret = "test-secret"
            });
            var certificateProvider = new MsalAuth(services.Object, new ConnectionSettings
            {
                AuthType = AuthTypes.Certificate, ClientId = clientId, TenantId = tenant
            });

            Assert.Equal(secretToken, await secretProvider.GetAccessTokenAsync(resource, scopes));
            Assert.Equal(certificateToken, await certificateProvider.GetAccessTokenAsync(
                tenant, resource, scopes, requireNonSecretCredential: true));
            Assert.Equal(certificateToken, await certificateProvider.GetAccessTokenAsync(
                tenant, resource, scopes, requireNonSecretCredential: true));
            Assert.Equal(new[] { "client_secret", "client_assertion" }, requests);
        }

        [Theory]
        [InlineData("appidacr")]
        [InlineData("azpacr")]
        public async Task TenantAccessToken_NonSecretRequirementRejectsSecretTokenAfterRefresh(string claim)
        {
            string token = "e30." + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
                $"{{\"{claim}\":\"1\"}}")) + ".signature";
            int requests = 0;
            var factory = new TestHttpClientFactory(_ =>
            {
                requests++;
                return Task.CompletedTask;
            }, echoRequestedScopes: true, accessTokenFactory: () => token);
            using var certificate = CreateSelfSignedCertificate("refreshed-secret-token");
            var services = CreateTenantTokenServices(factory);
            services.Setup(value => value.GetService(typeof(ICertificateProvider)))
                .Returns(Mock.Of<ICertificateProvider>(provider => provider.GetCertificate() == certificate));
            var provider = new MsalAuth(services.Object, new ConnectionSettings
            {
                AuthType = AuthTypes.Certificate, ClientId = Guid.NewGuid().ToString(),
                TenantId = "11111111-1111-1111-1111-111111111111"
            });

            await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetAccessTokenAsync(
                "11111111-1111-1111-1111-111111111111", "https://contoso.sharepoint.com",
                ["https://contoso.sharepoint.com/.default"], requireNonSecretCredential: true));

            Assert.Equal(2, requests);
        }

        [Fact]
        public void Constructor_ShouldInstantiateCorrectly()
        {
            var msal = new MsalAuth(_service.Object, _configuration.GetSection(SettingsSection));

            Assert.NotNull(msal);
        }

        [Fact]
        public void Constructor_ShouldThrowOnNullServiceProvider()
        {
            Assert.Throws<ArgumentNullException>(() => new MsalAuth(null, _configuration.GetSection(SettingsSection)));
        }

        [Fact]
        public void Constructor_ShouldThrowOnNullConfiguration()
        {
            Assert.Throws<ArgumentNullException>(() => new MsalAuth(_service.Object, (IConfigurationSection) null));
        }

        [Fact]
        public async Task GetAccessTokenAsync_ShouldThrowOnMalformedUri()
        {
            var msalAuth = new MsalAuth(_service.Object, _configuration.GetSection(SettingsSection));

            await Assert.ThrowsAsync<ArgumentException>(() => msalAuth.GetAccessTokenAsync(null, _scopes, false));
        }

        [Fact]
        public async Task GetAccessTokenAsync_ShouldThrowOnNullScopesForClientCredentials()
        {
            var options = new Mock<IOptions<MsalAuthConfigurationOptions>>();

            var returnedOptions = new MsalAuthConfigurationOptions
            {
                MSALEnabledLogPII = false
            };
            options.Setup(x => x.Value).Returns(returnedOptions).Verifiable(Times.Exactly(2));

            var logger = new Mock<ILogger<MsalAuth>>();

            var service = new Mock<IServiceProvider>();
            service.Setup(x => x.GetService(typeof(IOptions<MsalAuthConfigurationOptions>)))
                .Returns(options.Object)
                .Verifiable(Times.Exactly(2));
            service.Setup(x => x.GetService(typeof(ILogger<MsalAuth>)))
                .Returns(logger.Object)
                .Verifiable(Times.Once);

            var msalAuth = new MsalAuth(service.Object, _configuration.GetSection(SettingsSection));

            await Assert.ThrowsAsync<ArgumentException>(() => msalAuth.GetAccessTokenAsync(ResourceUrl, null, false));
            Mock.Verify(options, service);
        }

        [Fact]
        public async Task GetAccessTokenAsync_ShouldReturnTokenFromCache()
        {
            var token = "valid_token";
            var authResult = new AuthenticationResult(token, false, null, DateTimeOffset.UtcNow.AddMinutes(5), DateTimeOffset.UtcNow.AddMinutes(5), null, null, null, null, Guid.NewGuid());
            var authResults = new ExecuteAuthenticationResults { MsalAuthResult = authResult };
            var cacheList = new ConcurrentDictionary<Uri, ExecuteAuthenticationResults>();
            cacheList.TryAdd(new Uri(ResourceUrl), authResults);

            var msalAuth = new MsalAuth(_service.Object, _configuration.GetSection(SettingsSection));

            // Use reflection to set the private _cacheList property
            var cacheListField = typeof(MsalAuth).GetField("_cacheList", BindingFlags.NonPublic | BindingFlags.Instance);
            cacheListField.SetValue(msalAuth, cacheList);

            var result = await msalAuth.GetAccessTokenAsync(ResourceUrl, _scopes);

            Assert.Equal(token, result);
        }

        [Fact]
        public async Task GetAccessTokenAsync_ShouldRefreshTokenWhenExpired()
        {
            var expiredToken = "expired_token";
            var newToken = "token";
            var expiredAuthResult = new AuthenticationResult(expiredToken, false, null, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(-5), null, null, null, null, Guid.NewGuid());
            var newAuthResult = new AuthenticationResult(newToken, false, null, DateTimeOffset.UtcNow.AddMinutes(5), DateTimeOffset.UtcNow.AddMinutes(5), null, null, null, null, Guid.NewGuid());
            var expiredAuthResults = new ExecuteAuthenticationResults { MsalAuthResult = expiredAuthResult };
            var cacheList = new ConcurrentDictionary<Uri, ExecuteAuthenticationResults>();
            cacheList.TryAdd(new Uri(ResourceUrl), expiredAuthResults);

            var options = new Mock<IOptions<MsalAuthConfigurationOptions>>();

            var returnedOptions = new MsalAuthConfigurationOptions
            {
                MSALEnabledLogPII = false
            };
            options.Setup(x => x.Value).Returns(returnedOptions).Verifiable(Times.Exactly(2));

            var logger = new Mock<ILogger<MsalAuth>>();

            var service = new Mock<IServiceProvider>();
            service.Setup(x => x.GetService(typeof(IOptions<MsalAuthConfigurationOptions>)))
                .Returns(options.Object)
                .Verifiable(Times.Exactly(2));
            service.Setup(x => x.GetService(typeof(ILogger<MsalAuth>)))
                .Returns(logger.Object)
                .Verifiable(Times.Once);
            service.Setup(sp => sp.GetService(typeof(IHttpClientFactory)))
                .Returns(new TestHttpClientFactory())
                .Verifiable(Times.AtLeast(1));

            var msalAuth = new MsalAuth(service.Object, _configuration.GetSection(SettingsSection));
            
            // Use reflection to set the private _cacheList property
            var cacheListField = typeof(MsalAuth).GetField("_cacheList", BindingFlags.NonPublic | BindingFlags.Instance);
            cacheListField.SetValue(msalAuth, cacheList);

            var result = await msalAuth.GetAccessTokenAsync(ResourceUrl, _scopes);

            Assert.Equal(newToken, result);
            Mock.Verify(options, service);
        }

        [Fact]
        public async Task GetAccessTokenAsync_ShouldReturnTokenForClientCredentials()
        {
            var token = "token";

            var options = new Mock<IOptions<MsalAuthConfigurationOptions>>();

            var returnedOptions = new MsalAuthConfigurationOptions
            {
                MSALEnabledLogPII = false
            };
            options.Setup(x => x.Value).Returns(returnedOptions).Verifiable(Times.Exactly(2));

            var logger = new Mock<ILogger<MsalAuth>>();

            var service = new Mock<IServiceProvider>();
            service.Setup(x => x.GetService(typeof(IOptions<MsalAuthConfigurationOptions>)))
                .Returns(options.Object)
                .Verifiable(Times.Exactly(2));
            service.Setup(x => x.GetService(typeof(ILogger<MsalAuth>)))
                .Returns(logger.Object)
                .Verifiable(Times.Once);
            service.Setup(sp => sp.GetService(typeof(IHttpClientFactory)))
                .Returns(new TestHttpClientFactory())
                .Verifiable(Times.Once);

            var msalAuth = new MsalAuth(service.Object, _configuration.GetSection(SettingsSection));

            var result = await msalAuth.GetAccessTokenAsync(ResourceUrl, _scopes, true);

            Assert.Equal(token, result);
            Mock.Verify(options, service);
        }

        [Fact]
        public async Task GetAccessTokenAsync_ShouldReturnTokenForCertificate()
        {
            var token = "token";

            var configSettings = new Dictionary<string, string> {
                { "Connections:ServiceConnection:Settings:AuthType", "Certificate" },
                { "Connections:ServiceConnection:Settings:ClientId", "test-id" },
                { "Connections:ServiceConnection:Settings:AuthorityEndpoint", "https://botframework/test.com" },
                { "Connections:ServiceConnection:Settings:CertThumbprint", "thumbprint" },
                { "Connections:ServiceConnection:Settings:Scopes:scope1", "{instance}" }
            };

            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(configSettings)
                .Build();

            var options = new Mock<IOptions<MsalAuthConfigurationOptions>>();

            var returnedOptions = new MsalAuthConfigurationOptions
            {
                MSALEnabledLogPII = false
            };
            options.Setup(x => x.Value).Returns(returnedOptions).Verifiable(Times.Exactly(2));

            var logger = new Mock<ILogger<MsalAuth>>();

            var certificate = new Mock<ICertificateProvider>();
            certificate.Setup(x => x.GetCertificate())
                .Returns(CreateSelfSignedCertificate("test"))
                .Verifiable(Times.Once);

            var service = new Mock<IServiceProvider>();
            service.Setup(x => x.GetService(typeof(IOptions<MsalAuthConfigurationOptions>)))
                .Returns(options.Object)
                .Verifiable(Times.Exactly(2));
            service.Setup(x => x.GetService(typeof(ILogger<MsalAuth>)))
                .Returns(logger.Object)
                .Verifiable(Times.Once);
            service.Setup(sp => sp.GetService(typeof(IHttpClientFactory)))
                .Returns(new TestHttpClientFactory())
                .Verifiable(Times.Exactly(2));
            service.Setup(sp => sp.GetService(typeof(ICertificateProvider)))
                .Returns(certificate.Object)
                .Verifiable(Times.Once);

            var msalAuth = new MsalAuth(service.Object, configuration.GetSection(SettingsSection));

            var result = await msalAuth.GetAccessTokenAsync(ResourceUrl, [], true);

            Assert.Equal(token, result);
            Mock.Verify(options, service, certificate);
        }

        [Fact]
        public void MSALProvider_ClientSecretShouldReturnConfidentialClient()
        {
            Dictionary<string, string> configSettings = new Dictionary<string, string> {
                { "Connections:ServiceConnection:Settings:AuthType", "ClientSecret" },
                { "Connections:ServiceConnection:Settings:ClientId", "test-id" },
                { "Connections:ServiceConnection:Settings:ClientSecret", "test-secret" },
                { "Connections:ServiceConnection:Settings:TenantId", "test-tenant" },
            };
            string settingsSection = "Connections:ServiceConnection:Settings";

            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(configSettings)
                .Build();

            var options = new Mock<IOptions<MsalAuthConfigurationOptions>>();

            var returnedOptions = new MsalAuthConfigurationOptions
            {
                MSALEnabledLogPII = false
            };
            options.Setup(x => x.Value).Returns(returnedOptions).Verifiable(Times.Exactly(2));

            var logger = new Mock<ILogger<MsalAuth>>();

            var service = new Mock<IServiceProvider>();
            service.Setup(x => x.GetService(typeof(IOptions<MsalAuthConfigurationOptions>)))
                .Returns(options.Object)
                .Verifiable(Times.Exactly(2));
            service.Setup(x => x.GetService(typeof(ILogger<MsalAuth>)))
                .Returns(logger.Object)
                .Verifiable(Times.Once);

            var msal = new MsalAuth(service.Object, configuration.GetSection(settingsSection));

            var msalProvider = msal as IMSALProvider;
            Assert.NotNull(msalProvider);
            Assert.IsAssignableFrom<IConfidentialClientApplication>(msalProvider.CreateClientApplication());
        }

        [Fact]
        public void MSALProvider_UserManagedIdentityShouldReturnManagedIdentityApplication()
        {
            Dictionary<string, string> configSettings = new Dictionary<string, string> {
                { "Connections:ServiceConnection:Settings:AuthType", "UserManagedIdentity" },
                { "Connections:ServiceConnection:Settings:ClientId", "test-id" },
                { "Connections:ServiceConnection:Settings:TenantId", "test-tenant" },
            };
            string settingsSection = "Connections:ServiceConnection:Settings";

            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(configSettings)
                .Build();

            var options = new Mock<IOptions<MsalAuthConfigurationOptions>>();

            var returnedOptions = new MsalAuthConfigurationOptions
            {
                MSALEnabledLogPII = false
            };
            options.Setup(x => x.Value).Returns(returnedOptions).Verifiable(Times.Exactly(2));

            var logger = new Mock<ILogger<MsalAuth>>();

            var service = new Mock<IServiceProvider>();
            service.Setup(x => x.GetService(typeof(IOptions<MsalAuthConfigurationOptions>)))
                .Returns(options.Object)
                .Verifiable(Times.Exactly(2));
            service.Setup(x => x.GetService(typeof(ILogger<MsalAuth>)))
                .Returns(logger.Object)
                .Verifiable(Times.Once);

            var msal = new MsalAuth(service.Object, configuration.GetSection(settingsSection));

            var msalProvider = msal as IMSALProvider;
            Assert.NotNull(msalProvider);
            Assert.IsAssignableFrom<IManagedIdentityApplication>(msalProvider.CreateClientApplication());
        }

        [Fact]
        public void MSALProvider_SystemManagedIdentityShouldReturnManagedIdentityApplication()
        {
            Dictionary<string, string> configSettings = new Dictionary<string, string> {
                { "Connections:ServiceConnection:Settings:AuthType", "SystemManagedIdentity" },
            };
            string settingsSection = "Connections:ServiceConnection:Settings";

            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(configSettings)
                .Build();

            var options = new Mock<IOptions<MsalAuthConfigurationOptions>>();
            var returnedOptions = new MsalAuthConfigurationOptions { MSALEnabledLogPII = false };
            options.Setup(x => x.Value).Returns(returnedOptions);

            var logger = new Mock<ILogger<MsalAuth>>();

            var service = new Mock<IServiceProvider>();
            service.Setup(x => x.GetService(typeof(IOptions<MsalAuthConfigurationOptions>)))
                .Returns(options.Object);
            service.Setup(x => x.GetService(typeof(ILogger<MsalAuth>)))
                .Returns(logger.Object);
            service.Setup(sp => sp.GetService(typeof(IHttpClientFactory)))
                .Returns(new TestHttpClientFactory());

            var msal = new MsalAuth(service.Object, configuration.GetSection(settingsSection));

            var msalProvider = msal as IMSALProvider;
            Assert.NotNull(msalProvider);
            Assert.IsAssignableFrom<IManagedIdentityApplication>(msalProvider.CreateClientApplication());
        }

        [Fact]
        public void MSALProvider_FederatedCredentialsShouldReturnConfidentialClient()
        {
            Dictionary<string, string> configSettings = new Dictionary<string, string> {
                { "Connections:ServiceConnection:Settings:AuthType", "FederatedCredentials" },
                { "Connections:ServiceConnection:Settings:ClientId", "test-client-id" },
                { "Connections:ServiceConnection:Settings:FederatedClientId", "federated-client-id" },
                { "Connections:ServiceConnection:Settings:TenantId", "test-tenant" },
            };
            string settingsSection = "Connections:ServiceConnection:Settings";

            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(configSettings)
                .Build();

            var options = new Mock<IOptions<MsalAuthConfigurationOptions>>();
            var returnedOptions = new MsalAuthConfigurationOptions { MSALEnabledLogPII = false };
            options.Setup(x => x.Value).Returns(returnedOptions);

            var logger = new Mock<ILogger<MsalAuth>>();

            var service = new Mock<IServiceProvider>();
            service.Setup(x => x.GetService(typeof(IOptions<MsalAuthConfigurationOptions>)))
                .Returns(options.Object);
            service.Setup(x => x.GetService(typeof(ILogger<MsalAuth>)))
                .Returns(logger.Object);
            service.Setup(sp => sp.GetService(typeof(IHttpClientFactory)))
                .Returns(new TestHttpClientFactory());

            var msal = new MsalAuth(service.Object, configuration.GetSection(settingsSection));

            var msalProvider = msal as IMSALProvider;
            Assert.NotNull(msalProvider);
            Assert.IsAssignableFrom<IConfidentialClientApplication>(msalProvider.CreateClientApplication());
        }

        [Fact]
        public void MSALProvider_WorkloadIdentityShouldReturnConfidentialClient()
        {
            var tokenFilePath = System.IO.Path.Combine(AppContext.BaseDirectory, $"workload-token-{Guid.NewGuid():N}.txt");
            try
            {
                System.IO.File.WriteAllText(tokenFilePath, "fake-token-content");

                Dictionary<string, string> configSettings = new Dictionary<string, string> {
                    { "Connections:ServiceConnection:Settings:AuthType", "WorkloadIdentity" },
                    { "Connections:ServiceConnection:Settings:ClientId", "test-client-id" },
                    { "Connections:ServiceConnection:Settings:TenantId", "test-tenant" },
                    { "Connections:ServiceConnection:Settings:FederatedTokenFile", tokenFilePath },
                };
                string settingsSection = "Connections:ServiceConnection:Settings";

                IConfiguration configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(configSettings)
                    .Build();

                var options = new Mock<IOptions<MsalAuthConfigurationOptions>>();
                var returnedOptions = new MsalAuthConfigurationOptions { MSALEnabledLogPII = false };
                options.Setup(x => x.Value).Returns(returnedOptions);

                var logger = new Mock<ILogger<MsalAuth>>();

                var service = new Mock<IServiceProvider>();
                service.Setup(x => x.GetService(typeof(IOptions<MsalAuthConfigurationOptions>)))
                    .Returns(options.Object);
                service.Setup(x => x.GetService(typeof(ILogger<MsalAuth>)))
                    .Returns(logger.Object);
                service.Setup(sp => sp.GetService(typeof(IHttpClientFactory)))
                    .Returns(new TestHttpClientFactory());

                var msal = new MsalAuth(service.Object, configuration.GetSection(settingsSection));

                var msalProvider = msal as IMSALProvider;
                Assert.NotNull(msalProvider);
                Assert.IsAssignableFrom<IConfidentialClientApplication>(msalProvider.CreateClientApplication());
            }
            finally
            {
                if (System.IO.File.Exists(tokenFilePath))
                {
                    System.IO.File.Delete(tokenFilePath);
                }
            }
        }

        [Fact]
        public void GetTokenCredential_ReturnsTokenCredentialInstance()
        {
            var msal = new MsalAuth(_service.Object, _configuration.GetSection(SettingsSection));

            var credential = msal.GetTokenCredential();

            Assert.NotNull(credential);
            Assert.IsAssignableFrom<TokenCredential>(credential);
        }

        [Fact]
        public async Task MSALProvider_Agentic_CommonReplacement()
        {
            Dictionary<string, string> configSettings = new Dictionary<string, string> {
                { "Connections:ServiceConnection:Settings:AuthType", "ClientSecret" },
                { "Connections:ServiceConnection:Settings:ClientId", "test-id-1" },
                { "Connections:ServiceConnection:Settings:ClientSecret", "test-secret" },
                { "Connections:ServiceConnection:Settings:AuthorityEndpoint", "https://login.microsoftonline.com/common" },
            };
            string settingsSection = "Connections:ServiceConnection:Settings";

            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(configSettings)
                .Build();

            var options = new Mock<IOptions<MsalAuthConfigurationOptions>>();

            var returnedOptions = new MsalAuthConfigurationOptions
            {
                MSALEnabledLogPII = false
            };
            options.Setup(x => x.Value).Returns(returnedOptions);

            var logger = new Mock<ILogger<MsalAuth>>();

            var service = new Mock<IServiceProvider>();
            service.Setup(x => x.GetService(typeof(IOptions<MsalAuthConfigurationOptions>)))
                .Returns(options.Object);
            service.Setup(x => x.GetService(typeof(ILogger<MsalAuth>)))
                .Returns(logger.Object)
                .Verifiable(Times.Once);
            service.Setup(sp => sp.GetService(typeof(IHttpClientFactory)))
                .Returns(new TestHttpClientFactory((httpRequest) =>
                {
                    string uri;
                    if (httpRequest.RequestUri.ToString().Contains("/common/discovery"))
                    {
                        uri = httpRequest.RequestUri.Query;
                    }
                    else
                    {
                        uri = httpRequest.RequestUri.ToString();
                    }

                    Assert.DoesNotContain("common", uri);
                    Assert.Contains("new-tenant", uri);
                }));

            var msal = new MsalAuth(service.Object, configuration.GetSection(settingsSection));
            await msal.GetAgenticUserTokenAsync("new-tenant", "aai", "upn", ["scope-1"]);
            Mock.Verify(options, service);
        }

        [Fact]
        public async Task MSALProvider_Agentic_GuidTenantIdReplacement()
        {
            const string guidTenantId = "12345678-1234-1234-1234-123456789abc";
            
            Dictionary<string, string> configSettings = new Dictionary<string, string> {
                { "Connections:ServiceConnection:Settings:AuthType", "ClientSecret" },
                { "Connections:ServiceConnection:Settings:ClientId", "test-id-guid" },
                { "Connections:ServiceConnection:Settings:ClientSecret", "test-secret" },
                { "Connections:ServiceConnection:Settings:AuthorityEndpoint", $"https://login.microsoftonline.com/{guidTenantId}" },
            };
            string settingsSection = "Connections:ServiceConnection:Settings";

            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(configSettings)
                .Build();

            var options = new Mock<IOptions<MsalAuthConfigurationOptions>>();

            var returnedOptions = new MsalAuthConfigurationOptions
            {
                MSALEnabledLogPII = false
            };
            options.Setup(x => x.Value).Returns(returnedOptions).Verifiable(Times.Exactly(6));

            var logger = new Mock<ILogger<MsalAuth>>();

            var service = new Mock<IServiceProvider>();
            service.Setup(x => x.GetService(typeof(IOptions<MsalAuthConfigurationOptions>)))
                .Returns(options.Object)
                .Verifiable(Times.Exactly(6));
            service.Setup(x => x.GetService(typeof(ILogger<MsalAuth>)))
                .Returns(logger.Object)
                .Verifiable(Times.Once);
            service.Setup(sp => sp.GetService(typeof(IHttpClientFactory)))
                .Returns(new TestHttpClientFactory((httpRequest) =>
                {
                    string uri;
                    if (httpRequest.RequestUri.ToString().Contains($"/{guidTenantId}/discovery"))
                    {
                        uri = httpRequest.RequestUri.Query;
                    }
                    else
                    {
                        uri = httpRequest.RequestUri.ToString();
                    }

                    Assert.DoesNotContain(guidTenantId, uri);
                    Assert.Contains("new-tenant", uri);
                }))
                .Verifiable(Times.Exactly(5));

            var msal = new MsalAuth(service.Object, configuration.GetSection(settingsSection));
            await msal.GetAgenticUserTokenAsync("new-tenant", "aai-guid", "upn-guid", ["scope-guid"]);
            Mock.Verify(options, service);
        }

        [Fact]
        public async Task MSALProvider_Agentic_CommonReplacementSkipped()
        {
            Dictionary<string, string> configSettings = new Dictionary<string, string> {
                { "Connections:ServiceConnection:Settings:AuthType", "ClientSecret" },
                { "Connections:ServiceConnection:Settings:ClientId", "test-id-2" },
                { "Connections:ServiceConnection:Settings:ClientSecret", "test-secret" },
                { "Connections:ServiceConnection:Settings:AuthorityEndpoint", "https://login.microsoftonline.com/common" },
            };
            string settingsSection = "Connections:ServiceConnection:Settings";

            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(configSettings)
                .Build();

            var options = new Mock<IOptions<MsalAuthConfigurationOptions>>();

            var returnedOptions = new MsalAuthConfigurationOptions
            {
                MSALEnabledLogPII = false
            };
            options.Setup(x => x.Value).Returns(returnedOptions).Verifiable(Times.Exactly(6));

            var logger = new Mock<ILogger<MsalAuth>>();

            var service = new Mock<IServiceProvider>();
            service.Setup(x => x.GetService(typeof(IOptions<MsalAuthConfigurationOptions>)))
                .Returns(options.Object)
                .Verifiable(Times.Exactly(6));
            service.Setup(x => x.GetService(typeof(ILogger<MsalAuth>)))
                .Returns(logger.Object)
                .Verifiable(Times.Once);
            service.Setup(sp => sp.GetService(typeof(IHttpClientFactory)))
                .Returns(new TestHttpClientFactory((httpRequest) =>
                {
                    string uri;
                    if (httpRequest.RequestUri.ToString().Contains("/common/discovery"))
                    {
                        uri = httpRequest.RequestUri.Query;
                    }
                    else
                    {
                        uri = httpRequest.RequestUri.ToString();
                    }

                    Assert.Contains("common", uri);
                }))
                .Verifiable(Times.AtLeast(4));

            var msal = new MsalAuth(service.Object, configuration.GetSection(settingsSection));

            // if tenantId not specified, authority is unchanged.
            await msal.GetAgenticUserTokenAsync(null, "aai-2", "upn-2", ["scope-2"]);

            Mock.Verify(options, service);
        }

        [Fact]
        public async Task MSALProvider_Agentic_InstanceToken_UsesProvidedScopes()
        {
            const string customScope = "api://custom-resource/.default";
            const string agentAppInstanceId = "aai-custom";
            var instanceTokenRequestScopeTcs = new TaskCompletionSource<string>();
            const string settingsSection = "Connections:ServiceConnection:Settings";
            Dictionary<string, string> configSettings = new()
            {
                { "Connections:ServiceConnection:Settings:AuthType", "ClientSecret" },
                { "Connections:ServiceConnection:Settings:ClientId", "test-id-custom" },
                { "Connections:ServiceConnection:Settings:ClientSecret", "test-secret-custom" },
                { "Connections:ServiceConnection:Settings:AuthorityEndpoint", "https://custom-authority.example.com/common" },
            };
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(configSettings)
                .Build();

            var options = new Mock<IOptions<MsalAuthConfigurationOptions>>();
            options.Setup(x => x.Value).Returns(new MsalAuthConfigurationOptions { MSALEnabledLogPII = false });

            var logger = new Mock<ILogger<MsalAuth>>();

            var service = new Mock<IServiceProvider>();
            service.Setup(x => x.GetService(typeof(IOptions<MsalAuthConfigurationOptions>))).Returns(options.Object);
            service.Setup(x => x.GetService(typeof(ILogger<MsalAuth>))).Returns(logger.Object);
            service.Setup(sp => sp.GetService(typeof(IHttpClientFactory)))
                .Returns(new TestHttpClientFactory(async (httpRequest) =>
                {
                    if (httpRequest.RequestUri.ToString().Contains("/oauth2/v2.0/token"))
                    {
                        var formValues = await ParseFormBodyAsync(httpRequest);
                        if (formValues.TryGetValue("client_id", out var clientId) && clientId == agentAppInstanceId)
                        {
                            formValues.TryGetValue("scope", out var scope);
                            instanceTokenRequestScopeTcs.TrySetResult(scope);
                        }
                    }
                }));

            var msal = new MsalAuth(service.Object, configuration.GetSection(settingsSection));
            await msal.GetAgenticInstanceTokenAsync("tenant-custom", agentAppInstanceId, [customScope]);
            var completedTask = await Task.WhenAny(instanceTokenRequestScopeTcs.Task, Task.Delay(TimeSpan.FromSeconds(2)));
            Assert.Same(instanceTokenRequestScopeTcs.Task, completedTask);
            var instanceTokenRequestScope = await instanceTokenRequestScopeTcs.Task;
            Assert.Equal(customScope, instanceTokenRequestScope);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task MSALProvider_Agentic_InstanceToken_UsesDefaultScopeWhenScopesAreNullOrEmpty(bool useNullScopes)
        {
            const string defaultScope = "api://AzureAdTokenExchange/.default";
            const string agentAppInstanceId = "aai-default";
            var instanceTokenRequestScopeTcs = new TaskCompletionSource<string>();
            const string settingsSection = "Connections:ServiceConnection:Settings";
            Dictionary<string, string> configSettings = new()
            {
                { "Connections:ServiceConnection:Settings:AuthType", "ClientSecret" },
                { "Connections:ServiceConnection:Settings:ClientId", "test-id-default" },
                { "Connections:ServiceConnection:Settings:ClientSecret", "test-secret-default" },
                { "Connections:ServiceConnection:Settings:AuthorityEndpoint", "https://default-authority.example.com/common" },
            };
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(configSettings)
                .Build();

            var options = new Mock<IOptions<MsalAuthConfigurationOptions>>();
            options.Setup(x => x.Value).Returns(new MsalAuthConfigurationOptions { MSALEnabledLogPII = false });

            var logger = new Mock<ILogger<MsalAuth>>();

            var service = new Mock<IServiceProvider>();
            service.Setup(x => x.GetService(typeof(IOptions<MsalAuthConfigurationOptions>))).Returns(options.Object);
            service.Setup(x => x.GetService(typeof(ILogger<MsalAuth>))).Returns(logger.Object);
            service.Setup(sp => sp.GetService(typeof(IHttpClientFactory)))
                .Returns(new TestHttpClientFactory(async (httpRequest) =>
                {
                    if (httpRequest.RequestUri.ToString().Contains("/oauth2/v2.0/token"))
                    {
                        var formValues = await ParseFormBodyAsync(httpRequest);
                        if (formValues.TryGetValue("client_id", out var clientId) && clientId == agentAppInstanceId)
                        {
                            formValues.TryGetValue("scope", out var scope);
                            instanceTokenRequestScopeTcs.TrySetResult(scope);
                        }
                    }
                }));

            IList<string> scopes = useNullScopes ? null : [];
            var msal = new MsalAuth(service.Object, configuration.GetSection(settingsSection));
            await msal.GetAgenticInstanceTokenAsync("tenant-default", agentAppInstanceId, scopes);
            var completedTask = await Task.WhenAny(instanceTokenRequestScopeTcs.Task, Task.Delay(TimeSpan.FromSeconds(2)));
            Assert.Same(instanceTokenRequestScopeTcs.Task, completedTask);
            var instanceTokenRequestScope = await instanceTokenRequestScopeTcs.Task;
            Assert.Equal(defaultScope, instanceTokenRequestScope);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GetAgenticUserTokenAsync_ShouldIsolateUsers(bool useFreshProvider)
        {
            var instanceId = Guid.NewGuid().ToString();
            var configuration = CreateAgenticCacheTestConfiguration();
            var service = CreateAgenticCacheTestService();
            var provider = new MsalAuth(service, configuration.GetSection(SettingsSection));
            IList<string> scopes = ["api://private-profile/.default"];

            Assert.Equal("alice-token", await provider.GetAgenticUserTokenAsync("test-tenant", instanceId, "alice", scopes));
            if (useFreshProvider)
            {
                provider = new MsalAuth(service, configuration.GetSection(SettingsSection));
            }

            Assert.Equal("bob-token", await provider.GetAgenticUserTokenAsync("test-tenant", instanceId, "bob", scopes));
            Assert.Equal("alice-token", await provider.GetAgenticUserTokenAsync("test-tenant", instanceId, "alice", scopes));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GetAgenticUserTokenAsync_ShouldIsolateInstanceTokens(bool acquireInstanceTokenFirst)
        {
            var instanceId = Guid.NewGuid().ToString();
            var configuration = CreateAgenticCacheTestConfiguration();
            var provider = new MsalAuth(CreateAgenticCacheTestService(), configuration.GetSection(SettingsSection));
            IList<string> scopes = ["api://private-profile/.default"];

            if (acquireInstanceTokenFirst)
            {
                Assert.Equal("application-token", await provider.GetAgenticInstanceTokenAsync("test-tenant", instanceId, scopes));
            }

            Assert.Equal("alice-token", await provider.GetAgenticUserTokenAsync("test-tenant", instanceId, "alice", scopes));
            Assert.Equal("application-token", await provider.GetAgenticInstanceTokenAsync("test-tenant", instanceId, scopes));
        }

        private static IConfiguration CreateAgenticCacheTestConfiguration()
        {
            return new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            {
                { $"{SettingsSection}:AuthType", "ClientSecret" },
                { $"{SettingsSection}:ClientId", Guid.NewGuid().ToString() },
                { $"{SettingsSection}:ClientSecret", "test-secret" },
                { $"{SettingsSection}:AuthorityEndpoint", "https://agentic-cache.example.com/common" },
            }).Build();
        }

        private static IServiceProvider CreateAgenticCacheTestService()
        {
            var options = new Mock<IOptions<MsalAuthConfigurationOptions>>();
            options.Setup(x => x.Value).Returns(new MsalAuthConfigurationOptions());
            var service = new Mock<IServiceProvider>();
            service.Setup(x => x.GetService(typeof(IOptions<MsalAuthConfigurationOptions>))).Returns(options.Object);
            service.Setup(x => x.GetService(typeof(ILogger<MsalAuth>))).Returns(Mock.Of<ILogger<MsalAuth>>());
            service.Setup(x => x.GetService(typeof(IHttpClientFactory))).Returns(new AgenticTokenHttpClientFactory());
            return service.Object;
        }

        private class AgenticTokenHttpClientFactory : IHttpClientFactory
        {
            public HttpClient CreateClient(string name)
            {
                var client = new Mock<HttpClient>();
                client.Setup(x => x.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()))
                    .Returns<HttpRequestMessage, CancellationToken>(async (request, cancellationToken) =>
                    {
                        var token = "application-token";
                        var scope = "create";
                        if (request.Method == HttpMethod.Post)
                        {
                            var form = await ParseFormBodyAsync(request);
                            scope = form["scope"];
                            if (form.TryGetValue("grant_type", out var grantType) && grantType == "user_fic")
                            {
                                Assert.Equal("application-token", form["user_federated_identity_credential"]);
                                token = form["user_id"] + "-token";
                            }
                        }

                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(ProtocolJsonSerializer.ToJson(new
                            {
                                access_token = token,
                                token_type = "Bearer",
                                expires_in = 3600,
                                scope
                            }))
                        };
                    });
                return client.Object;
            }
        }

        private static X509Certificate2 CreateSelfSignedCertificate(string subjectName)
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest($"CN={subjectName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

            var certificate = request.CreateSelfSigned(DateTimeOffset.Now, DateTimeOffset.Now.AddYears(1));

            return certificate;
        }

        private static async Task<Dictionary<string, string>> ParseFormBodyAsync(HttpRequestMessage request)
        {
            var requestBody = await request.Content.ReadAsStringAsync();
            var formValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var keyValuePair in requestBody.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var valueParts = keyValuePair.Split(new[] { '=' }, 2);
                var key = Uri.UnescapeDataString(valueParts[0].Replace("+", " "));
                var value = valueParts.Length > 1 ? Uri.UnescapeDataString(valueParts[1].Replace("+", " ")) : string.Empty;
                formValues[key] = value;
            }

            return formValues;
        }

        private class TestHttpClientFactory : IHttpClientFactory
        {
            private readonly Func<HttpRequestMessage, Task> _assertFunc;
            private readonly bool _echoRequestedScopes;
            private readonly Func<string> _accessTokenFactory;

            public TestHttpClientFactory(Action<HttpRequestMessage> assertFunc = null)
            {
                _assertFunc = assertFunc != null
                    ? (httpRequest) =>
                    {
                        assertFunc(httpRequest);
                        return Task.CompletedTask;
                    }
                    : null;
            }

            public TestHttpClientFactory(
                Func<HttpRequestMessage, Task> assertFunc, bool echoRequestedScopes = false, Func<string> accessTokenFactory = null)
            {
                _assertFunc = assertFunc;
                _echoRequestedScopes = echoRequestedScopes;
                _accessTokenFactory = accessTokenFactory;
            }

            public HttpClient CreateClient(string name)
            {
                var response = new
                {
                    Access_token = "token",
                    Token_type = "Bearer",
                    Expires_in = 3600,
                    Scope = "create"
                };
                var httpResponse = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ProtocolJsonSerializer.ToJson(response))
                };

                var client = new Mock<HttpClient>();
                client
                    .Setup(x => x.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()))
                    .Returns<HttpRequestMessage, CancellationToken>(async (httpRequest, ct) =>
                    {
                        if (_assertFunc != null)
                        {
                            await _assertFunc(httpRequest);
                        }
                        if (_echoRequestedScopes)
                        {
                            var form = await ParseFormBodyAsync(httpRequest);
                            httpResponse.Content = new StringContent(ProtocolJsonSerializer.ToJson(new
                            {
                                access_token = _accessTokenFactory?.Invoke() ?? "token",
                                token_type = "Bearer", expires_in = 3600, scope = form["scope"]
                            }));
                        }

                        return httpResponse;
                    });
                return client.Object;
            }
        }
    }
}
