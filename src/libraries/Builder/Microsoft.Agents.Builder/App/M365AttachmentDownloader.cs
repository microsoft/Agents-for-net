// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Authentication;
using Microsoft.Agents.Builder.Errors;
using Microsoft.Agents.Builder.Properties;
using Microsoft.Agents.Builder.State;
using Microsoft.Agents.Connector;
using Microsoft.Agents.Core;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Core.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Agents.Builder.App
{
    /// <summary>
    /// Downloads attachments from M365/Teams using the configured token provider.
    /// </summary>
    /// <remarks>
    /// Agentic-user files use Graph, even when <c>content.downloadUrl</c> is present.
    /// Other HTTPS download URLs are supported in personal conversations and use a tenant-specific
    /// SharePoint app-only token for the bot or agentic app instance.
    /// Traditional bot tokens require a non-secret credential.
    /// Anonymous fallback is allowed only when token acquisition fails and the URL contains a <c>tempauth</c> query parameter.
    /// Invalid URLs and unsuccessful HTTP responses are skipped without falling back to another URL or identity.
    /// Teams inline images use the current turn's connector credential and do not require an AgentExtension.
    /// </remarks>
    public partial class M365AttachmentDownloader : IInputFileDownloader
    {
        private const string FileDownloadInfoContentType = "application/vnd.microsoft.teams.file.download.info";
        private readonly M365AttachmentDownloaderOptions _options;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IConnections _connections;
        private readonly AttachmentDownloadHttpClient? _validatedHttpClient;
        private readonly AttachmentDownloadHttpClient _redirectHttpClient;
        private readonly ILogger<M365AttachmentDownloader> _logger;

        /// <summary>
        /// Creates the M365AttachmentDownloader
        /// </summary>
        /// <param name="options">The options</param>
        /// <param name="connections"></param>
        /// <param name="httpClientFactory"></param>
        /// <param name="hostValidator">Optional shared allowed-hosts validator. When enabled, every download and redirect URL is validated before a request is made.</param>
        /// <exception cref="System.ArgumentException"></exception>
        public M365AttachmentDownloader(IConnections connections, IHttpClientFactory httpClientFactory, M365AttachmentDownloaderOptions options = null, IOutboundHostValidator hostValidator = null)
            : this(connections, httpClientFactory, options, hostValidator, new DnsHostAddressResolver(), validatedHttpClient: null)
        {
        }

        /// <summary>
        /// Creates an attachment downloader with diagnostic logging.
        /// </summary>
        /// <param name="connections">The configured connections.</param>
        /// <param name="httpClientFactory">The HTTP client factory.</param>
        /// <param name="options">The download options.</param>
        /// <param name="hostValidator">Optional shared allowed-hosts validator.</param>
        /// <param name="logger">The diagnostic logger.</param>
        public M365AttachmentDownloader(
            IConnections connections, IHttpClientFactory httpClientFactory, M365AttachmentDownloaderOptions options,
            IOutboundHostValidator hostValidator, ILogger<M365AttachmentDownloader> logger)
            : this(connections, httpClientFactory, options, hostValidator, new DnsHostAddressResolver(), validatedHttpClient: null, logger)
        {
        }

        internal M365AttachmentDownloader(
            IConnections connections,
            IHttpClientFactory httpClientFactory,
            M365AttachmentDownloaderOptions options,
            IOutboundHostValidator hostValidator,
            IHostAddressResolver hostAddressResolver,
            HttpClient validatedHttpClient,
            ILogger<M365AttachmentDownloader> logger = null)
        {
            AssertionHelpers.ThrowIfNull(connections, nameof(connections));
            AssertionHelpers.ThrowIfNull(httpClientFactory, nameof(httpClientFactory));

            _options = options ?? new();
            _connections = connections;
            _httpClientFactory = httpClientFactory;
            _logger = logger ?? NullLogger<M365AttachmentDownloader>.Instance;
            _redirectHttpClient = validatedHttpClient == null
                ? new AttachmentDownloadHttpClient(hostValidator, hostAddressResolver)
                : new AttachmentDownloadHttpClient(hostValidator, hostAddressResolver, validatedHttpClient);
            _validatedHttpClient = hostValidator?.Enabled == true ? _redirectHttpClient : null;
        }

        /// <inheritdoc />
        public async Task<IList<InputFile>> DownloadFilesAsync(ITurnContext turnContext, ITurnState turnState, CancellationToken cancellationToken)
        {
            if (turnContext.Activity.ChannelId != Channels.Msteams && turnContext.Activity.ChannelId != Channels.M365Copilot)
            {
                return [];
            }

            // Filter out HTML attachments
            IEnumerable<Attachment>? attachments = turnContext.Activity.Attachments?.Where(
                a => a?.ContentType != null && !a.ContentType.StartsWith(ContentTypes.Html, StringComparison.OrdinalIgnoreCase));
            if (attachments == null || !attachments.Any())
            {
                return [];
            }

            Task<string>? accessTokenTask = null;
            Task<string>? graphAccessTokenTask = null;
            Task<string> GetDefaultAccessTokenAsync() => _options.UseAnonymous
                ? Task.FromResult<string>(null)
                : accessTokenTask ??= GetAccessTokenAsync(turnContext);
            Task<string> GetGraphAccessTokenAsync(Uri graphUri) =>
                graphAccessTokenTask ??= GetAgenticGraphTokenAsync(turnContext, graphUri, cancellationToken);
            List<InputFile> files = [];

            foreach (Attachment attachment in attachments)
            {
                InputFile? file = await DownloadAttachmentAsync(
                    turnContext, attachment, GetDefaultAccessTokenAsync, GetGraphAccessTokenAsync, cancellationToken).ConfigureAwait(false);
                if (file != null)
                {
                    files.Add(file);
                }
            }

            return files;
        }

        private async Task<InputFile?> DownloadAttachmentAsync(
            ITurnContext turnContext, Attachment attachment, Func<Task<string>> getAccessToken,
            Func<Uri, Task<string>> getGraphAccessToken, CancellationToken cancellationToken)
        {
            bool hasDownloadUrl = TryGetDownloadUrl(attachment, out string downloadUrl, out JsonElement metadata);
            if (!hasDownloadUrl && turnContext.Activity.ChannelId == Channels.Msteams
                && M365InlineImage.GetAttachmentId(attachment, out var imageUri) is string imageId)
            {
                return await DownloadInlineImageAsync(
                    turnContext, attachment, imageUri, imageId, cancellationToken).ConfigureAwait(false);
            }

            if ((hasDownloadUrl && GetFileActor(turnContext.Activity.Recipient) == FileActor.AgenticUser)
                || (!hasDownloadUrl && string.Equals(attachment.ContentType, FileDownloadInfoContentType, StringComparison.OrdinalIgnoreCase)))
            {
                return await DownloadSharedFileAsync(
                    turnContext, attachment, metadata, getGraphAccessToken, cancellationToken).ConfigureAwait(false);
            }

            Uri downloadUri = null;
            if (hasDownloadUrl)
            {
                return await DownloadFileUrlAsync(
                    turnContext, attachment, downloadUrl, metadata, cancellationToken).ConfigureAwait(false);
            }
            else if (attachment.ContentUrl != null &&
                (attachment.ContentUrl.StartsWith("https://") || attachment.ContentUrl.StartsWith("http://localhost")))
            {
                downloadUri = new Uri(attachment.ContentUrl);
            }

            string accessToken = downloadUri != null
                ? await getAccessToken().ConfigureAwait(false)
                : null;
            AuthenticationHeaderValue authorization = string.IsNullOrEmpty(accessToken)
                ? null
                : new AuthenticationHeaderValue("Bearer", accessToken);
            return await DownloadFileAsync(
                attachment, downloadUri, authorization, requireHttps: false, retainAuthorizationOnSameOriginRedirects: false,
                cancellationToken).ConfigureAwait(false);
        }

        private async Task<InputFile?> DownloadFileUrlAsync(
            ITurnContext turnContext, Attachment attachment, string downloadUrl,
            JsonElement metadata, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string scope = turnContext.Activity.Conversation?.ConversationType ?? "personal";
            if (scope != "personal")
            {
                LogUnsupportedFileScope(scope);
                return null;
            }

            if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                || !await _redirectHttpClient.IsAllowedAsync(uri, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            var recipient = turnContext.Activity.Recipient;
            FileActor actor = GetFileActor(recipient);
            bool agenticInstance = actor == FileActor.AgenticAppInstance;
            string token = null;
            string tokenFailure = actor == FileActor.Bot
                ? Resources.FileSharePointNoCredential : Resources.FileSharePointAgenticNoCredential;
            try
            {
                if (_options.UseAnonymous || AgentClaims.AllowAnonymous(turnContext.Identity))
                {
                    throw new InvalidOperationException("No authenticated bot identity is available.");
                }

                if (actor == FileActor.UnknownAgentic
                    || (agenticInstance && string.IsNullOrWhiteSpace(recipient.AgenticAppId)))
                {
                    throw new InvalidOperationException("The agentic app instance identity is incomplete.");
                }

                IAccessTokenProvider provider;
                if (!string.IsNullOrEmpty(_options.TokenProviderName))
                {
                    if (!_connections.TryGetConnection(_options.TokenProviderName, out provider))
                    {
                        throw new InvalidOperationException("The selected file connection is unavailable.");
                    }
                }
                else
                {
                    provider = agenticInstance ? GetAgenticFileTokenProvider(turnContext)
                        : _connections.GetTokenProvider(turnContext.Identity, turnContext.Activity);
                }

                string botId = AgentClaims.GetIncomingAudienceClaim(turnContext.Identity);
                var tenantProvider = provider as ITenantAccessTokenProvider;
                var agenticProvider = provider as IAgenticTokenProvider;
                if ((agenticInstance ? agenticProvider == null : tenantProvider == null) || string.IsNullOrWhiteSpace(botId)
                    || (!agenticInstance && !string.Equals(provider.ConnectionSettings?.ClientId, botId, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException("The selected file connection does not support the authenticated identity's file token flow.");
                }

                tokenFailure = Resources.FileSharePointUnexpectedActivity;
                string tenantId = GetStringProperty(metadata, "tenantId");
                if (string.IsNullOrWhiteSpace(tenantId) && agenticInstance)
                {
                    tenantId = turnContext.Activity.GetAgenticTenantId();
                }
                if (string.IsNullOrWhiteSpace(tenantId))
                {
                    var channelData = ProtocolJsonSerializer.ToObject<JsonElement>(turnContext.Activity.ChannelData);
                    if (channelData.ValueKind == JsonValueKind.Object && channelData.TryGetProperty("tenant", out var tenant))
                    {
                        tenantId = GetStringProperty(tenant, "id");
                    }
                }
                if (string.IsNullOrWhiteSpace(tenantId))
                {
                    throw new InvalidOperationException("The file and activity have no tenant ID.");
                }

                tokenFailure = agenticInstance ? Resources.FileSharePointAgenticCredentialFailed : Resources.FileSharePointCredentialFailed;
                string resource = $"https://{uri.Host}";
                token = agenticInstance
                    ? await agenticProvider.GetAgenticInstanceTokenAsync(
                        tenantId, recipient.AgenticAppId, [$"{resource}/.default"], cancellationToken).ConfigureAwait(false)
                    : await tenantProvider.GetAccessTokenAsync(
                        tenantId, resource, [$"{resource}/.default"], requireNonSecretCredential: true,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(token))
                {
                    throw new InvalidOperationException("The file token provider returned no token.");
                }
                bool? sharePointToken = IsSharePointToken(token);
                if (sharePointToken != true)
                {
                    if (sharePointToken == false)
                    {
                        tokenFailure = Resources.FileSharePointUnexpectedAudience;
                    }
                    throw new InvalidOperationException("The file token is unreadable or was not issued for SharePoint.");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                token = null;
                LogFileFailure(ErrorHelper.FileSharePointTokenException, nameof(ErrorHelper.FileSharePointTokenException), tokenFailure);
                if (!HasTemporaryAuthorization(uri))
                {
                    return null;
                }
            }

            return await DownloadFileAsync(
                attachment, uri, token == null ? null : new AuthenticationHeaderValue("Bearer", token),
                requireHttps: true, retainAuthorizationOnSameOriginRedirects: true, cancellationToken, DownloadKind.BotFile).ConfigureAwait(false);
        }

        private static string GetStringProperty(JsonElement value, string name)
            => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property)
                ? property.ValueKind switch
                {
                    JsonValueKind.String => property.GetString(),
                    JsonValueKind.Null => null,
                    _ => throw new JsonException("Tenant metadata must be a string.")
                }
                : null;

        private static bool HasTemporaryAuthorization(Uri uri)
            => uri.Query.TrimStart('?').Split('&')
                .Any(parameter => string.Equals(
                    Uri.UnescapeDataString(parameter.Split('=')[0]), "tempauth", StringComparison.OrdinalIgnoreCase));

        private static bool? IsSharePointToken(string token)
        {
            string[] segments = token.Split('.');
            if (segments.Length < 2)
            {
                return null;
            }

            try
            {
                string payload = segments[1].Replace('-', '+').Replace('_', '/');
                payload = payload.PadRight(payload.Length + ((4 - payload.Length % 4) % 4), '=');
                using var document = JsonDocument.Parse(Convert.FromBase64String(payload));
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty("aud", out var audienceClaim)
                    || audienceClaim.ValueKind != JsonValueKind.String)
                {
                    return null;
                }

                string audience = audienceClaim.GetString();
                const string sharePointAppId = "00000003-0000-0ff1-ce00-000000000000";
                string appIdAudience = audience.StartsWith("api://", StringComparison.OrdinalIgnoreCase)
                    ? audience.Substring(6) : audience;
                if (appIdAudience.StartsWith(sharePointAppId, StringComparison.OrdinalIgnoreCase)
                    && (appIdAudience.Length == sharePointAppId.Length || appIdAudience[sharePointAppId.Length] == '/'))
                {
                    return true;
                }

                if (!Uri.TryCreate(audience, UriKind.Absolute, out var resource)
                    || (resource.Scheme != Uri.UriSchemeHttps && resource.Scheme != Uri.UriSchemeHttp))
                {
                    return false;
                }

                string host = resource.Host.Length > 0 && resource.Host[resource.Host.Length - 1] == '.'
                    ? resource.Host.Substring(0, resource.Host.Length - 1) : resource.Host;
                return host.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase)
                    || host.EndsWith(".sharepoint.us", StringComparison.OrdinalIgnoreCase)
                    || host.EndsWith(".sharepoint-mil.us", StringComparison.OrdinalIgnoreCase)
                    || host.EndsWith(".sharepoint.cn", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception exception) when (exception is FormatException or JsonException or ArgumentException or InvalidOperationException)
            {
                return null;
            }
        }

        private enum FileActor { Bot, AgenticUser, AgenticAppInstance, UnknownAgentic }

        private static FileActor GetFileActor(ChannelAccount recipient)
        {
            if (!string.IsNullOrEmpty(recipient?.AgenticUserId)
                || string.Equals(recipient?.Role, RoleTypes.AgenticUser, StringComparison.OrdinalIgnoreCase))
            {
                return FileActor.AgenticUser;
            }
            if (!string.IsNullOrEmpty(recipient?.AgenticAppId)
                || string.Equals(recipient?.Role, RoleTypes.AgenticIdentity, StringComparison.OrdinalIgnoreCase))
            {
                return FileActor.AgenticAppInstance;
            }
            if (recipient != null && (recipient.AgenticAppId != null || recipient.AgenticUserId != null
                || recipient.Properties?.Keys.Any(key => string.Equals(key, "agenticAppBlueprintId", StringComparison.OrdinalIgnoreCase)) == true))
            {
                return FileActor.UnknownAgentic;
            }
            return FileActor.Bot;
        }

        private async Task<InputFile?> DownloadInlineImageAsync(
            ITurnContext turnContext, Attachment attachment, Uri uri, string id, CancellationToken cancellationToken)
        {
            if (!M365InlineImage.IsUnderServiceUrl(uri, turnContext.Activity.ServiceUrl))
            {
                _logger.LogWarning("Inline image {AttachmentId} skipped because its URL is not under the inbound HTTPS service URL.", id);
                return null;
            }

            var state = turnContext.Services.Get<InlineImageState>();
            if (state == null)
            {
                state = new InlineImageState(M365InlineImage.ReadHints(turnContext.Activity.Attachments, _logger));
                turnContext.Services.Set(state);
            }

            if (!_options.UseAnonymous && state.Authorization == null)
            {
                if (turnContext.Services.Get<IConnectorClient>() is not IRestTransport transport)
                {
                    _logger.LogWarning("Inline image {AttachmentId} skipped because no connector REST transport is available.", id);
                    return null;
                }

                cancellationToken.ThrowIfCancellationRequested();
                using var client = await transport.GetHttpClientAsync().ConfigureAwait(false);
                var authorization = client.DefaultRequestHeaders.Authorization;
                if (!string.Equals(authorization?.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrEmpty(authorization.Parameter))
                {
                    _logger.LogWarning("Inline image {AttachmentId} skipped because the connector transport has no bearer credential.", id);
                    return null;
                }

                state.Authorization = authorization;
            }

            var file = await DownloadFileAsync(
                attachment, uri, _options.UseAnonymous ? null : state.Authorization,
                requireHttps: true, retainAuthorizationOnSameOriginRedirects: true, cancellationToken,
                GetFileActor(turnContext.Activity.Recipient) == FileActor.AgenticUser
                    ? DownloadKind.AgenticInlineImage : DownloadKind.InlineImage).ConfigureAwait(false);
            if (file != null)
            {
                M365InlineImage.SetDownloadedMetadata(file, attachment, id, state.Hints);
            }

            return file;
        }

        private async Task<InputFile?> DownloadSharedFileAsync(
            ITurnContext turnContext, Attachment attachment, JsonElement metadata,
            Func<Uri, Task<string>> getGraphAccessToken, CancellationToken cancellationToken)
        {
            string scope = turnContext.Activity.Conversation?.ConversationType ?? "personal";
            if (scope != "personal" && scope != "groupChat" && scope != "channel")
            {
                LogUnsupportedFileScope(scope);
                return null;
            }

            if (_options.UseAnonymous || AgentClaims.AllowAnonymous(turnContext.Identity)
                || metadata.ValueKind != JsonValueKind.Object
                || string.IsNullOrWhiteSpace(attachment.Name)
                || GetFileActor(turnContext.Activity.Recipient) != FileActor.AgenticUser
                || string.IsNullOrWhiteSpace(turnContext.Activity.GetAgenticTenantId())
                || string.IsNullOrWhiteSpace(turnContext.Activity.Recipient.AgenticAppId)
                || string.IsNullOrWhiteSpace(turnContext.Activity.Recipient.AgenticUserId))
            {
                LogFileFailure(ErrorHelper.FileCredentialException, nameof(ErrorHelper.FileCredentialException),
                    Resources.FileGraphUnexpectedActivity);
                return null;
            }

            if (!Uri.TryCreate(attachment.ContentUrl, UriKind.Absolute, out var sharingUri)
                || sharingUri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(sharingUri.UserInfo)
                || !Uri.TryCreate(_options.GraphBaseUrl, UriKind.Absolute, out var graphBaseUri)
                || graphBaseUri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(graphBaseUri.UserInfo)
                || !string.IsNullOrEmpty(graphBaseUri.Query) || !string.IsNullOrEmpty(graphBaseUri.Fragment))
            {
                LogFileFailure(ErrorHelper.FileCredentialException, nameof(ErrorHelper.FileCredentialException),
                    Resources.FileGraphUnexpectedActivity);
                return null;
            }

            string sharingToken = "u!" + Convert.ToBase64String(Encoding.UTF8.GetBytes(attachment.ContentUrl))
                .TrimEnd('=').Replace('/', '_').Replace('+', '-');
            var graphUri = new Uri($"{graphBaseUri.AbsoluteUri.TrimEnd('/')}/shares/{sharingToken}/driveItem/content");
            string token = await getGraphAccessToken(graphUri).ConfigureAwait(false);
            if (string.IsNullOrEmpty(token))
            {
                return null;
            }

            var downloadAttachment = new Attachment
            {
                Name = attachment.Name,
                ContentUrl = attachment.ContentUrl,
                ContentType = "application/octet-stream"
            };
            return await DownloadFileAsync(
                downloadAttachment, graphUri, new AuthenticationHeaderValue("Bearer", token),
                requireHttps: true, retainAuthorizationOnSameOriginRedirects: true, cancellationToken, DownloadKind.Graph).ConfigureAwait(false);
        }

        private void LogUnsupportedFileScope(string scope)
        {
            string diagnosticScope = scope.Length > 0 && scope.Length <= 64
                && scope.All(character => char.IsLetterOrDigit(character) || character == '_' || character == '-')
                    ? scope : "unknown";
            LogFileFailure(ErrorHelper.FileScopeNotSupportedException, nameof(ErrorHelper.FileScopeNotSupportedException),
                diagnosticScope);
        }

        private async Task<string> GetAgenticGraphTokenAsync(ITurnContext turnContext, Uri graphUri, CancellationToken cancellationToken)
        {
            try
            {
                if (GetAgenticFileTokenProvider(turnContext) is not IAgenticTokenProvider provider)
                {
                    LogFileFailure(ErrorHelper.FileCredentialException, nameof(ErrorHelper.FileCredentialException),
                        Resources.FileGraphNoCredential);
                    return null;
                }

                string token = await provider.GetAgenticUserTokenAsync(
                    turnContext.Activity.GetAgenticTenantId(),
                    turnContext.Activity.Recipient.AgenticAppId,
                    turnContext.Activity.Recipient.AgenticUserId,
                    [$"{graphUri.GetLeftPart(UriPartial.Authority)}/.default"],
                    cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrEmpty(token) || HasNoFilePermissions(token))
                {
                    LogFileFailure(ErrorHelper.FileCredentialException, nameof(ErrorHelper.FileCredentialException),
                        Resources.FileGraphNoPermissions);
                    return null;
                }

                return token;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                LogFileFailure(ErrorHelper.FileCredentialException, nameof(ErrorHelper.FileCredentialException),
                    Resources.FileGraphNoPermissions);
                return null;
            }
        }

        private static bool HasNoFilePermissions(string token)
        {
            // This is a diagnostic preflight, not token validation; opaque tokens are left for Graph to authorize.
            try
            {
                string[] segments = token.Split('.');
                if (segments.Length < 2 || string.IsNullOrEmpty(segments[1]))
                {
                    return false;
                }

                string payload = segments[1].Replace('-', '+').Replace('_', '/');
                payload = payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=');
                using var document = JsonDocument.Parse(Convert.FromBase64String(payload));
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                List<string> permissions = [];
                if (document.RootElement.TryGetProperty("scp", out var scopes) && scopes.ValueKind == JsonValueKind.String)
                {
                    permissions.AddRange(scopes.GetString().Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
                }
                if (document.RootElement.TryGetProperty("roles", out var roles) && roles.ValueKind == JsonValueKind.Array)
                {
                    permissions.AddRange(roles.EnumerateArray()
                        .Where(role => role.ValueKind == JsonValueKind.String).Select(role => role.GetString()));
                }

                return !permissions.Any(permission => permission.StartsWith("Files.", StringComparison.OrdinalIgnoreCase)
                    || permission.StartsWith("Sites.", StringComparison.OrdinalIgnoreCase));
            }
            catch (FormatException)
            {
                return false;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private Task<string> GetAccessTokenAsync(ITurnContext turnContext)
        {
            return GetTokenProvider(turnContext).GetAccessTokenAsync(turnContext.Identity.GetOutgoingAudience(), _options.Scopes);
        }

        private IAccessTokenProvider GetTokenProvider(ITurnContext turnContext)
        {
            IAccessTokenProvider accessTokenProvider;
            if (string.IsNullOrEmpty(_options.TokenProviderName) ||
                !_connections.TryGetConnection(_options.TokenProviderName, out accessTokenProvider))
            {
                accessTokenProvider = _connections.GetTokenProvider(turnContext.Identity, turnContext.Activity);
            }

            return accessTokenProvider;
        }

        private IAccessTokenProvider GetAgenticFileTokenProvider(ITurnContext turnContext)
        {
            var provider = GetTokenProvider(turnContext);
            // Connection routing already handles role-based agentic turns; file IDs also identify omitted-role turns.
            if (string.IsNullOrEmpty(_options.TokenProviderName) && !turnContext.Activity.IsAgenticRequest()
                && !string.IsNullOrEmpty(provider?.ConnectionSettings?.AlternateBlueprintConnectionName))
            {
                return _connections.GetConnection(provider.ConnectionSettings.AlternateBlueprintConnectionName);
            }
            return provider;
        }

        private static bool TryGetDownloadUrl(Attachment attachment, out string downloadUrl, out JsonElement content)
        {
            downloadUrl = null;
            content = default;
            try
            {
                content = ProtocolJsonSerializer.ToObject<JsonElement>(attachment.Content);
            }
            catch (JsonException) when (attachment.Content is string)
            {
                return false;
            }

            if (content.ValueKind != JsonValueKind.Object || !content.TryGetProperty("downloadUrl", out JsonElement value))
            {
                return false;
            }

            downloadUrl = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            return true;
        }

        private async Task<InputFile?> DownloadFileAsync(
            Attachment attachment, Uri downloadUri, AuthenticationHeaderValue authorization, bool requireHttps,
            bool retainAuthorizationOnSameOriginRedirects, CancellationToken cancellationToken, DownloadKind kind = DownloadKind.Generic)
        {
            string? name = attachment.Name;

            if (downloadUri != null)
            {
                HttpResponseMessage response;
                if (_validatedHttpClient != null || requireHttps || retainAuthorizationOnSameOriginRedirects)
                {
                    response = await _redirectHttpClient.SendAsync(
                        downloadUri,
                        request => request.Headers.Authorization = authorization,
                        requireHttps,
                        retainAuthorizationOnSameOriginRedirects,
                        cancellationToken).ConfigureAwait(false);
                    if (response == null)
                    {
                        _logger.LogWarning("Attachment download skipped because URL validation refused the request.");
                        return null;
                    }
                }
                else
                {
                    using var httpClient = _httpClientFactory.CreateClient(nameof(M365AttachmentDownloader));
                    httpClient.DefaultRequestHeaders.Authorization = null;
                    using HttpRequestMessage request = new(HttpMethod.Get, downloadUri);
                    request.Headers.Authorization = authorization;
                    response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                }

                using (response)
                {
                    // Failed to download file
                    if (!response.IsSuccessStatusCode)
                    {
                        LogDownloadFailure(response, downloadUri, authorization != null, kind);
                        return null;
                    }

                    // Convert to a buffer
#if NET8_0_OR_GREATER
                    byte[] content = await response.Content.ReadAsByteArrayAsync(cancellationToken);
#else
                    byte[] content = await response.Content.ReadAsByteArrayAsync();
#endif

                    string contentType = response.Content.Headers.ContentType?.MediaType
                        ?? (string.Equals(attachment.ContentType, FileDownloadInfoContentType, StringComparison.OrdinalIgnoreCase)
                            ? null : attachment.ContentType)
                        ?? "application/octet-stream";

                    return new InputFile(new BinaryData(content), contentType)
                    {
                        ContentUrl = attachment.ContentUrl,
                        Filename = name
                    };
                }
            }

            else
            {
                return new InputFile(new BinaryData(attachment.Content), attachment.ContentType)
                {
                    ContentUrl = attachment.ContentUrl,
                    Filename = name
                };
            }
        }

        private sealed class InlineImageState(Dictionary<string, string> hints)
        {
            public Dictionary<string, string> Hints { get; } = hints;
            public AuthenticationHeaderValue? Authorization { get; set; }
        }
    }

    /// <summary>
    /// The M365AttachmentDownloader options
    /// </summary>
    public class M365AttachmentDownloaderOptions
    {
        /// <summary>
        /// Gets or sets the connection name. Bot file downloads require the bot's own client ID and
        /// <see cref="Microsoft.Agents.Authentication.ITenantAccessTokenProvider"/> with a non-secret credential.
        /// Agentic file downloads use <see cref="Microsoft.Agents.Authentication.IAgenticTokenProvider"/>.
        /// </summary>
        public string TokenProviderName { get; set; }

        /// <summary>
        /// Gets or sets whether to omit credentials. A <c>downloadUrl</c> still requires a <c>tempauth</c>
        /// query parameter for anonymous fallback; this option does not allow unsigned anonymous bot file downloads.
        /// </summary>
        public bool UseAnonymous { get; set; } = false;
        public IList<string> Scopes { get; set; } = null;

        /// <summary>
        /// Gets or sets the HTTPS Graph API base URL, including its API version, used to resolve agentic-user shared files.
        /// Defaults to <c>https://graph.microsoft.com/v1.0</c>. The requested scope is the Graph origin followed by <c>/.default</c>.
        /// </summary>
        public string GraphBaseUrl { get; set; } = "https://graph.microsoft.com/v1.0";
    }
}
