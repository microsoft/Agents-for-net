// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using A2A;
using A2A.AspNetCore;
using A2AProtocolAgentCard = A2A.AgentCard;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Builder.App.UserAuth;
using Microsoft.Agents.Builder.Adapters;
using Microsoft.Agents.Builder.State;
using Microsoft.Agents.Core;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Core.Serialization;
using Microsoft.Agents.Core.Validation;
using Microsoft.Agents.Extensions.A2A;
using Microsoft.Agents.Extensions.A2A.AgentCard;
using Microsoft.Agents.Extensions.A2A.Authorization;
using Microsoft.Agents.Extensions.A2A.Errors;
using Microsoft.Agents.Extensions.A2A.ProtocolExtensions;
using Microsoft.Agents.Extensions.A2A.ProtocolExtensions.InTaskAuthorization;
using Microsoft.Agents.Hosting.AspNetCore;
using Microsoft.Agents.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Agents.Extensions.A2A.Pipeline;

/// <summary>
/// Implements A2A request processing for the extension's registered endpoints.
/// </summary>
/// <remarks>
/// The extension creates this adapter through its service registration. It is not a consumer
/// customization or replacement point.
/// </remarks>
[ChannelAdapter(Channels.A2A)]
internal class A2AAdapter : ChannelAdapter, IAsyncDisposable
{
    private readonly ITaskStore _taskStore;
    private readonly A2AServer _server;
    private readonly bool _supportsPushNotifications;
    private readonly ChannelEventNotifier _a2aNotifier;
    private static readonly ConcurrentDictionary<string, AgentRequestContext> _a2aAgentContext = new();
    private static readonly AsyncLocal<AgentRequestContext> _currentAgentContext = new();
    private static readonly AsyncLocal<A2AAdapter> _currentAdapter = new();
    private static readonly AsyncLocal<StrongBox<ITurnContext>> _currentTurn = new();
    private static readonly string _assemblyVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0";
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<A2AServer> _a2aServerLogger;
    private readonly string _agentCardLastModified = DateTimeOffset.UtcNow.ToString("R", CultureInfo.InvariantCulture);
    private readonly string _agentCardCacheControl;
    private readonly IConfiguration _configuration;
    private readonly Uri _grpcUrl;
    private readonly IStorage _ownershipStorage;
    private readonly IDataProtectionProvider _protectionProvider;

    /// <summary>
    /// Initializes an adapter with an in-memory A2A task store.
    /// </summary>
    /// <param name="storage">The storage provider for task ownership records.</param>
    /// <param name="loggerFactory">The factory used to create adapter loggers.</param>
    /// <param name="a2aNotifier">The optional notifier for A2A channel events.</param>
    /// <param name="options">The optional A2A adapter options.</param>
    /// <param name="configuration">The optional configuration used to compose Agent Cards.</param>
    public A2AAdapter(
        IStorage storage,
        ILoggerFactory loggerFactory,
        ChannelEventNotifier a2aNotifier = null,
        A2AAdapterOptions options = null,
        IConfiguration configuration = null)
        : this(new InMemoryTaskStore(), loggerFactory, a2aNotifier, options, configuration, ownershipStorage: storage)
    {
    }

    /// <summary>
    /// Initializes an adapter with the specified A2A task store.
    /// </summary>
    /// <param name="taskStore">The store used to persist A2A tasks.</param>
    /// <param name="loggerFactory">The factory used to create adapter loggers.</param>
    /// <param name="a2aNotifier">The optional notifier for A2A channel events.</param>
    /// <param name="options">The optional A2A adapter options.</param>
    /// <param name="configuration">The optional configuration used to compose Agent Cards.</param>
    /// <param name="server">The shared server used for task execution and push delivery.</param>
    /// <param name="ownershipStorage">The shared storage for task ownership records.</param>
    /// <param name="protectionProvider">Protects caller-bound list continuation tokens.</param>
    /// <exception cref="ArgumentNullException"><paramref name="taskStore"/> is <see langword="null"/>.</exception>
    public A2AAdapter(
        ITaskStore taskStore,
        ILoggerFactory loggerFactory,
        ChannelEventNotifier a2aNotifier = null,
        A2AAdapterOptions options = null,
        IConfiguration configuration = null,
        A2AServer server = null,
        IStorage ownershipStorage = null,
        IDataProtectionProvider protectionProvider = null)
        : base(loggerFactory.CreateLogger<A2AAdapter>())
    {
        AssertionHelpers.ThrowIfNull(taskStore, nameof(taskStore));

        var adapterOptions = options
            ?? configuration?.GetSection(nameof(A2AAdapterOptions)).Get<A2AAdapterOptions>()
            ?? new A2AAdapterOptions();
        if (adapterOptions.AgentCardCacheMaxAge < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                adapterOptions.AgentCardCacheMaxAge,
                "Agent Card cache max-age cannot be negative.");
        }

        if (adapterOptions.GrpcUrl is { } grpcUrl
            && (!grpcUrl.IsAbsoluteUri
                || (grpcUrl.Scheme != Uri.UriSchemeHttp && grpcUrl.Scheme != Uri.UriSchemeHttps)
                || grpcUrl.AbsolutePath != "/"
                || !string.IsNullOrEmpty(grpcUrl.UserInfo)
                || !string.IsNullOrEmpty(grpcUrl.Query)
                || !string.IsNullOrEmpty(grpcUrl.Fragment)))
        {
            throw new ArgumentException(
                "The gRPC address must be an absolute HTTP or HTTPS root URL without credentials, a path prefix, query, or fragment.",
                nameof(options));
        }

        _loggerFactory = loggerFactory;
        _taskStore = taskStore;
        _ownershipStorage = ownershipStorage ?? new MemoryStorage();
        _protectionProvider = protectionProvider ?? new EphemeralDataProtectionProvider();
        _a2aNotifier = a2aNotifier ?? new ChannelEventNotifier();
        _a2aServerLogger = loggerFactory.CreateLogger<A2AServer>();
        _agentCardCacheControl = $"public, max-age={(long)Math.Ceiling(adapterOptions.AgentCardCacheMaxAge.TotalSeconds)}";
        _configuration = configuration;
        _grpcUrl = adapterOptions.GrpcUrl;
        _supportsPushNotifications = server != null;
        _server = server ?? new A2AServerWithoutExtendedAgentCard(
            new AgentHandlerProxy(), _taskStore, _a2aNotifier, _a2aServerLogger,
            new A2AServerOptions { TaskAuthorizationFactory = _ => CurrentTaskAuthorization });

        OnTurnError = (turnContext, exception) =>
        {
            if (exception is OperationCanceledException)
            {
                return Task.FromException(exception);
            }

            Logger.LogError(exception, "A2AAdapter.OnTurnError: An error occurred during turn processing.");
            throw new A2AException($"A2AAdapter.OnTurnError: An error occurred during turn processing: {exception.Message}", exception);
        };
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => _server.DisposeAsync();

    /// <inheritdoc/>
    public Task ProcessAsync(HttpRequest httpRequest, HttpResponse httpResponse, IAgent agent, CancellationToken cancellationToken = default)
    {
        // Default to JsonRpc
        return ProcessJsonRpcAsync(httpRequest, httpResponse, agent, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<IResult> ProcessJsonRpcAsync(HttpRequest httpRequest, HttpResponse httpResponse, IAgent agent, CancellationToken cancellationToken = default)
    {
        var scope = BeginRequest(httpRequest.HttpContext, agent);
        try
        {
            var result = await global::A2A.AspNetCore.A2AJsonRpcProcessor.ProcessRequestAsync(
                RequestHandlerProxy,
                httpRequest,
                A2AServiceExtensions.Dispatch.Registry,
                A2AServiceExtensions.Dispatch.JsonRpcBindings,
                cancellationToken).ConfigureAwait(false);
            return new RequestScopedResult(result, scope);
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task ProcessAgentCardAsync(HttpRequest httpRequest, HttpResponse httpResponse, IAgent agent, string pathPrefix, CancellationToken cancellationToken = default)
    {
        var agentCard = new A2AProtocolAgentCard()
        {
            Name = nameof(A2AAdapter),
            Description = "Agents SDK A2A",
            Version = _assemblyVersion,
            SecuritySchemes = new Dictionary<string, SecurityScheme>
                    {
                        {
                            "jwt",
                            new SecurityScheme()
                            {
                                HttpAuthSecurityScheme = new HttpAuthSecurityScheme() { Scheme = "bearer"}
                            }
                        }
                    },
            DefaultInputModes = ["application/json"],
            DefaultOutputModes = ["application/json"],
            Skills = [],
            Capabilities = new AgentCapabilities()
            {
                ExtendedAgentCard = false,
                Streaming = true,
                PushNotifications = _supportsPushNotifications,
            },
            SupportedInterfaces = [],
        };

        var agentAttribute = agent.GetType().GetCustomAttribute<AgentAttribute>();
        if (agentAttribute != null)
        {
            if (!string.IsNullOrEmpty(agentAttribute.Name))
            {
                agentCard.Name = agentAttribute.Name;
            }
            if (!string.IsNullOrEmpty(agentAttribute.Description))
            {
                agentCard.Description = agentAttribute.Description;
            }
            if (!string.IsNullOrEmpty(agentAttribute.Version))
            {
                agentCard.Version = agentAttribute.Version;
            }
        }

        var agentInterfaces = agent.GetType().GetCustomAttributes<AgentInterfaceAttribute>();
        if (agentInterfaces == null || !agentInterfaces.Any())
        {
            agentCard.SupportedInterfaces.Add(new AgentInterface()
            {
                ProtocolBinding = A2AAgentTransportProtocol.JsonRpc,
                Url = $"{httpRequest.Scheme}://{httpRequest.Host.Value}{pathPrefix}/",
                ProtocolVersion = "1.0"
            });
        }
        else
        {
            foreach (var agentInterface in agentInterfaces)
            {
                if (agentInterface.Protocol == A2AAgentTransportProtocol.HttpJson || agentInterface.Protocol == A2AAgentTransportProtocol.JsonRpc)
                {
                    agentCard.SupportedInterfaces.Add(new AgentInterface()
                    {
                        ProtocolBinding = agentInterface.Protocol,
                        Url = $"{httpRequest.Scheme}://{httpRequest.Host.Value}{agentInterface.Path}/",
                        ProtocolVersion = "1.0"
                    });
                }
                else if (agentInterface.Protocol == A2AAgentTransportProtocol.Grpc)
                {
                    agentCard.SupportedInterfaces.Add(new AgentInterface
                    {
                        ProtocolBinding = A2AAgentTransportProtocol.Grpc,
                        Url = _grpcUrl?.AbsoluteUri ?? $"{httpRequest.Scheme}://{httpRequest.Host.Value}/",
                        ProtocolVersion = "1.0",
                    });
                }
            }
        }

        agentCard = await new A2AAgentCardComposer(_configuration)
            .ComposeAsync(agentCard, agent, A2AServiceExtensions.Dispatch.InTaskAuthorization.Extension)
            .ConfigureAwait(false);

        var json = ProtocolJsonSerializer.ToJson(agentCard);

        if (Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDebug("AgentCard: {AgentCard}", json);
        }

        var jsonBytes = Encoding.UTF8.GetBytes(json);

        httpResponse.ContentType = "application/json";
        httpResponse.Headers.CacheControl = _agentCardCacheControl;
        httpResponse.Headers.ETag = $"\"{Convert.ToHexString(SHA256.HashData(jsonBytes))}\"";
        httpResponse.Headers.LastModified = _agentCardLastModified;
        await httpResponse.Body.WriteAsync(jsonBytes, cancellationToken).ConfigureAwait(false);
        await httpResponse.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    #region Agent Turn Processing
    internal IDisposable BeginRequest(
        HttpContext httpContext,
        IAgent agent)
    {
        var agentContext = CreateAgentRequestContext(httpContext.Request, agent);
        var previousContext = _currentAgentContext.Value;
        var previousAdapter = _currentAdapter.Value;
        _currentAgentContext.Value = agentContext;
        _currentAdapter.Value = this;
        return new RequestContextScope(agentContext, previousContext, previousAdapter);
    }

    private AgentRequestContext CreateAgentRequestContext(HttpRequest httpRequest, IAgent agent)
    {
        var agentContext = new AgentRequestContext(httpRequest, this, agent, Logger);
        return _a2aAgentContext.GetOrAdd(agentContext.RequestId, agentContext);
    }

    private A2AServer CurrentRequestHandler => _server;

    internal static ITaskAuthorization CurrentTaskAuthorization =>
        _currentAgentContext.Value?.TaskAuthorization
        ?? throw new InvalidOperationException("An A2A request context is not active.");

    internal ITaskAuthorization CreateTaskAuthorization(ClaimsIdentity identity, IAgent agent) =>
        new A2ATaskAuthorization(_ownershipStorage, _protectionProvider,
            A2ACallerIdentity.GetId(identity), $"{agent.GetType().Assembly.GetName().Name}:{agent.GetType().FullName}");

    internal sealed class AgentHandlerProxy : IAgentHandler
    {
        public AgentHandlerProxy() { }

        private static AgentRequestContext Current => _currentAgentContext.Value
            ?? throw new InvalidOperationException("An A2A request context is not active.");

        public Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
            => Current.ExecuteAsync(context, eventQueue, cancellationToken);

        public Task CancelAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
            => Current.CancelAsync(context, eventQueue, cancellationToken);
    }

    internal static IA2ARequestHandler RequestHandlerProxy { get; } = new CurrentRequestHandlerProxy();

    private sealed class RequestContextScope(
        AgentRequestContext context,
        AgentRequestContext? previousContext,
        A2AAdapter? previousAdapter) : IDisposable
    {
        public void Activate()
        {
            _currentAgentContext.Value = context;
            _currentAdapter.Value = context.Adapter;
        }

        public void Dispose()
        {
            _currentAgentContext.Value = previousContext;
            _currentAdapter.Value = previousAdapter;
            RemoveAgentContext(context);
        }
    }

    private sealed class CurrentRequestHandlerProxy : IA2ARequestHandler
    {
        private static A2AServer Current =>
            _currentAdapter.Value?.CurrentRequestHandler
                ?? throw new InvalidOperationException("An A2A request context is not active.");

        public Task<SendMessageResponse> SendMessageAsync(
            SendMessageRequest request,
            A2ARequestContext? requestContext,
            CancellationToken cancellationToken = default) =>
            Current.SendMessageAsync(request, requestContext, cancellationToken);

        public IAsyncEnumerable<StreamResponse> SendStreamingMessageAsync(
            SendMessageRequest request,
            A2ARequestContext? requestContext,
            CancellationToken cancellationToken = default)
        {
            var agentContext = _currentAgentContext.Value
                ?? throw new InvalidOperationException("An A2A request context is not active.");
            return SendStreamingMessageWithRequestContextAsync(
                Current, agentContext, request, requestContext, cancellationToken);
        }

        private static async IAsyncEnumerable<StreamResponse> SendStreamingMessageWithRequestContextAsync(
            A2AServer server,
            AgentRequestContext agentContext,
            SendMessageRequest request,
            A2ARequestContext? requestContext,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            // Streaming can start after the endpoint's ambient request scope has exited.
            var previousContext = _currentAgentContext.Value;
            _currentAgentContext.Value = agentContext;
            try
            {
                await foreach (var response in server.SendStreamingMessageAsync(
                    request, requestContext, cancellationToken).ConfigureAwait(false))
                {
                    yield return response;
                }
            }
            finally
            {
                _currentAgentContext.Value = previousContext;
            }
        }

        public Task<AgentTask> GetTaskAsync(GetTaskRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default) =>
            Current.GetTaskAsync(request, requestContext, cancellationToken);

        public Task<ListTasksResponse> ListTasksAsync(ListTasksRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default) =>
            Current.ListTasksAsync(request, requestContext, cancellationToken);

        public Task<AgentTask> CancelTaskAsync(
            CancelTaskRequest request,
            A2ARequestContext? requestContext,
            CancellationToken cancellationToken = default) =>
            Current.CancelTaskAsync(request, requestContext, cancellationToken);

        public IAsyncEnumerable<StreamResponse> SubscribeToTaskAsync(SubscribeToTaskRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default) =>
            Current.SubscribeToTaskAsync(request, requestContext, cancellationToken);

        public Task<TaskPushNotificationConfig> CreateTaskPushNotificationConfigAsync(TaskPushNotificationConfig config, A2ARequestContext? requestContext, CancellationToken cancellationToken = default) =>
            Current.CreateTaskPushNotificationConfigAsync(config, requestContext, cancellationToken);

        public Task<TaskPushNotificationConfig> GetTaskPushNotificationConfigAsync(GetTaskPushNotificationConfigRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default) =>
            Current.GetTaskPushNotificationConfigAsync(request, requestContext, cancellationToken);

        public Task<ListTaskPushNotificationConfigsResponse> ListTaskPushNotificationConfigsAsync(ListTaskPushNotificationConfigsRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default) =>
            Current.ListTaskPushNotificationConfigsAsync(request, requestContext, cancellationToken);

        public Task DeleteTaskPushNotificationConfigAsync(DeleteTaskPushNotificationConfigRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default) =>
            Current.DeleteTaskPushNotificationConfigAsync(request, requestContext, cancellationToken);

        public Task<A2AProtocolAgentCard> GetExtendedAgentCardAsync(GetExtendedAgentCardRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default) =>
            Current.GetExtendedAgentCardAsync(request, requestContext, cancellationToken);
    }

    internal sealed class RequestScopedResult(IResult result, IDisposable scope) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            using (scope)
            {
                (scope as RequestContextScope)?.Activate();
                await result.ExecuteAsync(httpContext).ConfigureAwait(false);
            }
        }
    }

    private sealed class A2AServerWithoutExtendedAgentCard(
        IAgentHandler handler,
        ITaskStore taskStore,
        ChannelEventNotifier notifier,
        ILogger<A2AServer> logger,
        A2AServerOptions options)
        : A2AServer(handler, taskStore, notifier, logger, options)
    {
        public override Task<A2AProtocolAgentCard> GetExtendedAgentCardAsync(
            GetExtendedAgentCardRequest request,
            A2ARequestContext? requestContext,
            CancellationToken cancellationToken = default)
        {
            throw new A2AException("Extended agent cards are not supported.", A2AErrorCode.UnsupportedOperation);
        }
    }

    internal async Task ExecuteAgentTurnAsync(AgentRequestContext agentContext, RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        var activity = A2AActivity.ActivityFromMessage(agentContext.RequestId, context.TaskId, context.Message);
        if (activity != null)
        {
            activity.From.Id = A2AUserIdentity.GetUserId(agentContext.Authentication?.Identity);
        }
        if (activity == null || !activity.Validate(ValidationContext.Receiver))
        {
            Logger.LogError("Invalid Activity for RequestId={RequestId}, TaskId={TaskId}", agentContext.RequestId, context.TaskId);
            throw new A2AException($"Invalid Activity for RequestId={agentContext.RequestId}", A2AErrorCode.InternalError);
        }

        using var loggerScope = Logger.BeginScope(new Dictionary<string, object>
        {
            ["AgentType"] = agentContext.Agent.GetType().Name,
            ["RequestId"] = agentContext.RequestId,
            ["ConversationId"] = activity.Conversation?.Id,
            ["TaskId"] = context.TaskId
        });

        if (Logger.IsEnabled(LogLevel.Debug))
        {
            Log.LogRequest(Logger, context.TaskId, ProtocolJsonSerializer.ToJson(activity));
        }

        _ = await ProcessActivityWithA2AAuthenticationAsync(
            agentContext.Identity,
            agentContext.Authentication,
            activity,
            agentContext.Agent.OnTurnAsync,
            context,
            eventQueue,
            agentContext.InTaskAuthorization,
            agentContext,
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task ExecuteAgentCancelTaskAsync(string requestId, ClaimsIdentity identity, A2ARequestAuthentication authentication, IAgent agent, RequestContext context, CancellationToken cancellationToken)
    {
        using var loggerScope = Logger.BeginScope(new Dictionary<string, object>
        {
            ["AgentType"] = agent.GetType().Name,
            ["RequestId"] = requestId,
            ["TaskId"] = context.TaskId
        });

        var eoc = new Activity()
        {
            Type = ActivityTypes.EndOfConversation,
            Code = EndOfConversationCodes.UserCancelled,
            ChannelId = Channels.A2A,
            Conversation = new ConversationAccount() { Id = context.TaskId },
            Recipient = new ChannelAccount { Id = "assistant", Role = RoleTypes.Agent },
            From = new ChannelAccount
            {
                Id = A2AUserIdentity.GetUserId(authentication?.Identity),
                Role = RoleTypes.User
            }
        };

        _ = await ProcessActivityWithA2AAuthenticationAsync(
            identity,
            authentication,
            eoc,
            agent.OnTurnAsync,
            context,
            null,
            null,
            null,
            cancellationToken).ConfigureAwait(false);
    }
    #endregion

    #region ChannelAdapter
    /// <inheritdoc/>
    public override Task<InvokeResponse> ProcessActivityAsync(ClaimsIdentity claimsIdentity, IActivity activity, AgentCallbackHandler callback, CancellationToken cancellationToken)
    {
        if (_a2aAgentContext.TryGetValue(activity.RequestId, out var agentContext))
        {
            return ProcessActivityWithA2AAuthenticationAsync(
                claimsIdentity,
                agentContext.Authentication,
                activity,
                callback,
                agentContext.CurrentContext,
                agentContext.EventQueue,
                agentContext.InTaskAuthorization,
                agentContext,
                cancellationToken);
        }

        return ProcessActivityWithA2AAsync(claimsIdentity, activity, callback, null, null, cancellationToken);
    }

    /// <inheritdoc/>
    public override async Task ProcessProactiveAsync(
        ClaimsIdentity claimsIdentity,
        IActivity continuationActivity,
        string audience,
        AgentCallbackHandler callback,
        CancellationToken cancellationToken)
    {
        AssertionHelpers.ThrowIfNull(continuationActivity, nameof(continuationActivity));
        AssertionHelpers.ThrowIfNull(callback, nameof(callback));
        ValidateConversation(claimsIdentity, continuationActivity.GetConversationReference());

        var currentTurn = _currentTurn.Value?.Value;
        if (currentTurn?.Adapter == this
            && currentTurn.Services.Get<RequestContext>() is { } currentContext
            && currentContext.TaskId == continuationActivity.Conversation?.Id)
        {
            await ProcessActivityWithA2AAuthenticationAsync(
                claimsIdentity,
                currentTurn.Services.Get<A2ARequestAuthentication>(),
                continuationActivity,
                callback,
                currentContext,
                currentTurn.Services.Get<AgentEventQueue>(),
                currentTurn.Services.Get<InTaskAuthorizationContext>(),
                _currentAgentContext.Value,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        await _server.ContinueTaskAsync(
            continuationActivity.Conversation.Id,
            async (continuation, ct) =>
            {
                await ProcessActivityWithA2AAuthenticationAsync(
                    claimsIdentity, null, continuationActivity, callback,
                    continuation.RequestContext, continuation.EventQueue, null, null, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Processes an activity while attaching A2A request services to its turn context.
    /// </summary>
    /// <remarks>
    /// The request context and event queue are attached only for this turn, making
    /// <see cref="A2AClient"/> available to A2A route handlers during same-turn processing.
    /// </remarks>
    /// <param name="claimsIdentity">The identity associated with the incoming activity.</param>
    /// <param name="activity">The activity to process.</param>
    /// <param name="callback">The callback that invokes the agent pipeline.</param>
    /// <param name="a2aContext">The A2A request context to attach to the turn.</param>
    /// <param name="a2aEventQueue">The A2A event queue to attach to the turn.</param>
    /// <param name="cancellationToken">A token used to cancel processing.</param>
    /// <returns>A task that resolves to the invoke response after the agent pipeline completes.</returns>
    public Task<InvokeResponse> ProcessActivityWithA2AAsync(ClaimsIdentity claimsIdentity, IActivity activity, AgentCallbackHandler callback, RequestContext a2aContext, AgentEventQueue a2aEventQueue, CancellationToken cancellationToken)
    {
        return ProcessActivityWithA2AAuthenticationAsync(claimsIdentity, null, activity, callback, a2aContext, a2aEventQueue, null, null, cancellationToken);
    }

    private async Task<InvokeResponse> ProcessActivityWithA2AAuthenticationAsync(
        ClaimsIdentity claimsIdentity,
        A2ARequestAuthentication authentication,
        IActivity activity,
        AgentCallbackHandler callback,
        RequestContext a2aContext,
        AgentEventQueue a2aEventQueue,
        InTaskAuthorizationContext inTaskAuthorization,
        AgentRequestContext agentRequestContext,
        CancellationToken cancellationToken)
    {
        using var context = new TurnContext(this, activity, claimsIdentity);
        context.Services.Set<ITaskStore>(_taskStore);
        if (authentication != null)
        {
            context.Services.Set(authentication);
        }
        if (a2aContext != null)
        {
            context.Services.Set(a2aContext);
            context.Services.Set<IUserAuthorizationStateKeyProvider>(
                new A2AUserAuthorizationStateKeyProvider(a2aContext.TaskId));
            context.Services.Set<IAgentStateLoadPolicy>(A2AStateLoadPolicy.Instance);
        }
        if (a2aEventQueue != null)
        {
            context.Services.Set(a2aEventQueue);
        }
        if (inTaskAuthorization != null)
        {
            context.Services.Set(inTaskAuthorization);
        }
        context.Services.Set(new A2AClient(context));

        var previousContext = _currentAgentContext.Value;
        var previousTurn = _currentTurn.Value;
        var activeTurn = new StrongBox<ITurnContext>(context);
        _currentAgentContext.Value = agentRequestContext;
        _currentTurn.Value = activeTurn;
        try
        {
            await RunPipelineAsync(context, callback, cancellationToken).ConfigureAwait(false);
            return null;
        }
        finally
        {
            // Invalidate the turn in inherited execution contexts before its services are disposed.
            activeTurn.Value = null;
            _currentAgentContext.Value = previousContext;
            _currentTurn.Value = previousTurn;
        }
    }

    private sealed class A2AUserAuthorizationStateKeyProvider(string taskId) : IUserAuthorizationStateKeyProvider
    {
        public string GetKey(ITurnContext turnContext)
        {
            var channelId = turnContext.Activity.ChannelId?.Channel
                ?? throw new InvalidOperationException("invalid activity-missing ChannelId");
            return $"oauth/{channelId}/{taskId}/userAuthorizationState";
        }
    }

    private sealed class A2AStateLoadPolicy : IAgentStateLoadPolicy
    {
        public static readonly A2AStateLoadPolicy Instance = new();

        public bool ShouldLoad(ITurnContext turnContext, IAgentState agentState)
        {
            return agentState.Name != UserState.ScopeName
                || !string.IsNullOrEmpty(turnContext.Activity.From?.Id);
        }
    }

    private static void RemoveAgentContext(AgentRequestContext context)
    {
        foreach (var entry in _a2aAgentContext.Where(entry => ReferenceEquals(entry.Value, context)).ToList())
        {
            _a2aAgentContext.TryRemove(entry.Key, out _);
        }
    }

    internal static async ValueTask<AgentTask> AuthResponseAsync(
        A2ACustomOperationContext operationContext,
        AuthResponseRequest request,
        CancellationToken cancellationToken)
    {
        _ = operationContext.GetRequiredFeature<HttpContext>();
        var extensionActivation = operationContext.ExtensionActivation
            ?? throw new InvalidOperationException("An A2A extension activation context is not available.");
        var agentContext = _currentAgentContext.Value
            ?? throw new InvalidOperationException("An A2A request context is not active.");
        SetInTaskAuthorization(agentContext, request);
        return await agentContext.Adapter.ResumeTaskAsync(
            agentContext,
            request,
            extensionActivation,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<AgentTask> ResumeTaskAsync(
        AgentRequestContext agentContext,
        AuthResponseRequest request,
        A2ARequestContext extensionActivation,
        CancellationToken cancellationToken)
    {
        await agentContext.TaskAuthorization.AuthorizeAsync(
            request.TaskId, A2ATaskOperation.Continue, cancellationToken).ConfigureAwait(false);
        var task = await _taskStore.GetTaskAsync(request.TaskId, cancellationToken).ConfigureAwait(false)
            ?? throw new A2AException($"Task '{request.TaskId}' was not found.", A2AErrorCode.TaskNotFound);
        if (task.Status?.State != TaskState.AuthRequired
            || !string.Equals(task.ContextId, request.ContextId, StringComparison.Ordinal))
        {
            throw new A2AException(
                "The auth-response request does not match an authorization-required task.",
                A2AErrorCode.InvalidParams);
        }

        var message = CreateAuthResponseMessage(request).Message;
        var requestContext = new RequestContext
        {
            Message = message,
            Task = task,
            TaskId = task.Id,
            ContextId = task.ContextId,
            ClientProvidedContextId = true,
            StreamingResponse = false,
            ExtensionActivation = extensionActivation,
            TaskAuthorization = agentContext.TaskAuthorization,
        };
        var eventQueue = new AgentEventQueue();
        var activity = A2AActivity.ActivityFromMessage(agentContext.RequestId, task.Id, message);
        activity.Type = ActivityTypes.Event;
        activity.Name = InTaskAuthorizationExtension.AuthResponseEventName;
        var execution = ExecuteAndCompleteAsync(
            agentContext,
            requestContext,
            eventQueue,
            activity,
            cancellationToken);
        var producedEvent = false;

        try
        {
            await foreach (var response in eventQueue.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                producedEvent = true;
                task = TaskProjection.Apply(task, response);
            }
        }
        finally
        {
            await execution.ConfigureAwait(false);
        }

        if (!producedEvent)
        {
            throw new A2AException("Agent handler did not produce any response events.", A2AErrorCode.InvalidAgentResponse);
        }
        if (task.Status.State == TaskState.Working)
        {
            task.Status.State = TaskState.Completed;
            task.Status.Timestamp = DateTimeOffset.UtcNow;
        }

        await _taskStore.SaveTaskAsync(task.Id, task, cancellationToken).ConfigureAwait(false);
        return task;
    }

    private static async Task ExecuteAndCompleteAsync(
        AgentRequestContext agentContext,
        RequestContext requestContext,
        AgentEventQueue eventQueue,
        IActivity activity,
        CancellationToken cancellationToken)
    {
        try
        {
            await agentContext.ExecuteActivityAsync(requestContext, eventQueue, activity, cancellationToken).ConfigureAwait(false);
            eventQueue.Complete();
        }
        catch (Exception ex)
        {
            eventQueue.Complete(ex);
            throw;
        }
    }

    private static void SetInTaskAuthorization(
        AgentRequestContext context,
        AuthResponseRequest authResponseRequest)
    {
        if (string.IsNullOrWhiteSpace(authResponseRequest.TaskId)
            || string.IsNullOrWhiteSpace(authResponseRequest.ContextId)
            || string.IsNullOrWhiteSpace(authResponseRequest.AuthorizationRequestId))
        {
            throw new A2AException(
                "auth-response requires taskId, contextId, and authorizationRequestId.",
                A2AErrorCode.InvalidParams);
        }

        context.InTaskAuthorization = new InTaskAuthorizationContext
        {
            TaskId = authResponseRequest.TaskId,
            ContextId = authResponseRequest.ContextId,
            AuthorizationRequestId = authResponseRequest.AuthorizationRequestId,
            DelegatedAccessToken = GetInTaskAccessToken(context.HttpRequest),
        };
    }

    private static SendMessageRequest CreateAuthResponseMessage(AuthResponseRequest request)
    {
        return new SendMessageRequest
        {
            Message = new Message
            {
                Role = Role.User,
                TaskId = request.TaskId,
                ContextId = request.ContextId,
                Extensions = [InTaskAuthorizationExtension.Uri],
                Parts = [new Part { Data = JsonSerializer.SerializeToElement(new { authResponse = true }) }],
            },
        };
    }

    private static string GetInTaskAccessToken(HttpRequest request)
    {
        var values = request.Headers[InTaskAuthorizationExtension.TokenHeader];
        if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]))
        {
            throw new A2AException(
                $"{InTaskAuthorizationExtension.TokenHeader} must contain one access token.",
                A2AErrorCode.InvalidRequest);
        }

        return values[0];
    }

    /// <inheritdoc/>
    public override Task<ResourceResponse[]> SendActivitiesAsync(ITurnContext turnContext, IActivity[] activities, CancellationToken cancellationToken)
    {
        if (turnContext.Services.Get<RequestContext>() == null || turnContext.Services.Get<AgentEventQueue>() == null)
        {
            throw Core.Errors.ExceptionHelper.GenerateException<InvalidOperationException>(
                ErrorHelper.AgentRequestContextMissing, null, turnContext.Activity.RequestId);
        }
        return AgentRequestContext.SendActivitiesAsync(turnContext, activities, Logger, cancellationToken);
    }

    /// <inheritdoc/>
    public override Task CreateConversationAsync(string agentAppId, string channelId, string serviceUrl, string audience, ConversationParameters conversationParameters, AgentCallbackHandler callback, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("A2A proactive messaging can only continue an existing task.");

    /// <inheritdoc/>
    public override Task<ConversationReference> CreateConversationAsync(ClaimsIdentity identity, string channelId, string serviceUrl, string audience, ConversationParameters parameters, AgentCallbackHandler callback, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("A2A proactive messaging can only continue an existing task.");

    /// <inheritdoc/>
    public override Task<ResourceResponse> UpdateActivityAsync(ITurnContext turnContext, IActivity activity, CancellationToken cancellationToken)
        => throw new NotSupportedException("A2A does not support updating an activity.");

    /// <inheritdoc/>
    public override Task DeleteActivityAsync(ITurnContext turnContext, ConversationReference reference, CancellationToken cancellationToken)
        => throw new NotSupportedException("A2A does not support deleting an activity.");
    #endregion
}

class AgentRequestContext : IAgentHandler
{
    public string RequestId { get; }
    public A2AAdapter Adapter { get; }
    public IAgent Agent { get; }
    public ClaimsIdentity Identity { get; }
    public A2ARequestAuthentication Authentication { get; }
    public AgentEventQueue EventQueue { get; private set; }
    public ILogger Logger { get; }
    public HttpRequest HttpRequest { get; }
    public InTaskAuthorizationContext InTaskAuthorization { get; set; }
    public RequestContext CurrentContext { get; private set; }
    public ITaskAuthorization TaskAuthorization { get; }

    public AgentRequestContext(HttpRequest httpRequest, A2AAdapter adapter, IAgent agent, ILogger logger)
    {
        Adapter = adapter;
        HttpRequest = httpRequest;
        Agent = agent;
        Authentication = A2ARequestAuthentication.Create(httpRequest);
        Identity = Authentication.Identity;
        TaskAuthorization = adapter.CreateTaskAuthorization(Identity, agent);
        RequestId = httpRequest.HttpContext.TraceIdentifier ?? Guid.NewGuid().ToString();
        Logger = logger;
    }

    public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        EventQueue = eventQueue;
        CurrentContext = context;

        if (!context.IsContinuation)
        {
            var taskUpdater = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
            await taskUpdater.SubmitAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        await Adapter.ExecuteAgentTurnAsync(this, context, eventQueue, cancellationToken);
    }

    public async Task ExecuteActivityAsync(
        RequestContext context,
        AgentEventQueue eventQueue,
        IActivity activity,
        CancellationToken cancellationToken)
    {
        EventQueue = eventQueue;
        CurrentContext = context;
        await Adapter.ProcessActivityAsync(Identity, activity, Agent.OnTurnAsync, cancellationToken).ConfigureAwait(false);
    }

    public async Task CancelAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        var updater = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
        await updater.CancelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await Adapter.ExecuteAgentCancelTaskAsync(RequestId, Identity, Authentication, Agent, context, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ResourceResponse[]> SendActivitiesAsync(ITurnContext turnContext, IActivity[] activities, ILogger logger, CancellationToken cancellationToken)
    {
        foreach (var activity in activities)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                Log.LogResponse(logger, turnContext.Activity.Conversation.Id, ProtocolJsonSerializer.ToJson(activity));
            }

            var entity = activity.GetStreamingEntity();
            if (entity != null)
            {
                await OnStreamingResponse(turnContext, activity, entity, cancellationToken).ConfigureAwait(false);
            }
            else if (activity.IsType(ActivityTypes.Message))
            {
                await OnMessageResponse(turnContext, activity, cancellationToken).ConfigureAwait(false);
            }
            else if (activity.IsType(ActivityTypes.EndOfConversation))
            {
                await OnEndOfConversationResponse(turnContext, activity, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                logger.LogDebug("A2AResponseHandler.OnResponse: Unhandled Activity Type: {ActivityType}", activity.Type);
            }
        }

        return [];
    }

    private static RequestContext GetResponseContext(ITurnContext turnContext)
        => turnContext.Services.Get<RequestContext>()
            ?? throw new InvalidOperationException("The A2A request context is unavailable.");

    private static async Task OnMessageResponse(ITurnContext turnContext, IActivity activity, CancellationToken cancellationToken = default)
    {
        var incomingMessage = GetResponseContext(turnContext);
        var eventQueue = turnContext.Services.Get<AgentEventQueue>();
        var state = activity.GetA2ATaskState();
        var response = A2AActivity.MessageFromActivity(incomingMessage.ContextId, incomingMessage.TaskId, activity);

        await eventQueue.EnqueueStatusUpdateAsync(new TaskStatusUpdateEvent
        {
            TaskId = incomingMessage.TaskId,
            ContextId = incomingMessage.ContextId,
            Status = new()
            {
                State = state,
                Timestamp = DateTimeOffset.UtcNow,
                Message = response,
            },
        }, cancellationToken);
    }

    private static async Task OnStreamingResponse(ITurnContext turnContext, IActivity activity, StreamInfo entity, CancellationToken cancellationToken = default)
    {
        var incomingMessage = GetResponseContext(turnContext);
        var eventQueue = turnContext.Services.Get<AgentEventQueue>();
        var isInformative = entity.StreamType == StreamTypes.Informative;

        if (isInformative)
        {
            // Informative is a Status update with a Message
            await eventQueue.EnqueueStatusUpdateAsync(new TaskStatusUpdateEvent
            {
                TaskId = incomingMessage.TaskId,
                ContextId = incomingMessage.ContextId,
                Status = new()
                {
                    State = TaskState.Working,
                    Timestamp = DateTimeOffset.UtcNow,
                    Message = A2AActivity.MessageFromActivity(incomingMessage.ContextId, incomingMessage.TaskId, activity),
                },
            }, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // This is using entity.StreamId for the artifactId.
            var artifact = A2AActivity.CreateArtifact(activity, artifactId: entity.StreamId);

            await eventQueue.EnqueueArtifactUpdateAsync(new TaskArtifactUpdateEvent
            {
                TaskId = incomingMessage.TaskId,
                ContextId = incomingMessage.ContextId,
                Artifact = artifact,
                Append = false,
                LastChunk = true,
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task OnEndOfConversationResponse(ITurnContext turnContext, IActivity activity, CancellationToken cancellationToken = default)
    {
        var incomingMessage = GetResponseContext(turnContext);
        var eventQueue = turnContext.Services.Get<AgentEventQueue>();

        // Set optional EOC Value as an Artifact.
        if (activity.Value != null)
        {
            var artifact = A2AActivity.CreateArtifactFromObject(
                activity.Value,
                name: "Result",
                description: "Task completion result",
                mediaType: "application/json");

            await eventQueue.EnqueueArtifactUpdateAsync(new TaskArtifactUpdateEvent
            {
                TaskId = incomingMessage.TaskId,
                ContextId = incomingMessage.ContextId,
                Artifact = artifact,
                Append = false,
                LastChunk = true,
            }, cancellationToken).ConfigureAwait(false);
        }

        // Upate status to terminal.  Status event sent in ResponseEnd
        TaskState taskState = activity.Code switch
        {
            EndOfConversationCodes.Error => TaskState.Failed,
            EndOfConversationCodes.UserCancelled => TaskState.Canceled,
            _ => TaskState.Completed,
        };

        // ResponseEnd sends status
        IActivity statusMessage = null;
        if (activity.HasA2AMessageContent())
        {
            // Clone to avoid altering input Activity
            statusMessage = ProtocolJsonSerializer.CloneTo<IActivity>(activity);

            // Value was set as Artifact on Task
            statusMessage.Value = null;
        }
        var response = A2AActivity.MessageFromActivity(incomingMessage.ContextId, incomingMessage.TaskId, statusMessage);

        await eventQueue.EnqueueStatusUpdateAsync(new TaskStatusUpdateEvent
        {
            TaskId = incomingMessage.TaskId,
            ContextId = incomingMessage.ContextId,
            Status = new()
            {
                State = taskState,
                Timestamp = DateTimeOffset.UtcNow,
                Message = response,
            },
        }, cancellationToken).ConfigureAwait(false);
    }
}

static partial class Log
{
    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Debug,
        Message = "A2A turn with requestId '{RequestId}', and Activity: {Activity}")]
    public static partial void LogRequest(ILogger logger, string requestId, string activity);

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Debug,
        Message = "A2A Response with requestId '{RequestId}', and Activity: {Activity}")]
    public static partial void LogResponse(ILogger logger, string requestId, string activity);
}
