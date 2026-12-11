// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Builder.Errors;
using Microsoft.Agents.Builder.State;
using Microsoft.Agents.Core;
using Microsoft.Agents.Core.Errors;
using Microsoft.Agents.Core.Models;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Agents.Builder
{
    /// <summary>
    /// This class enables sending chunked text in a series of "intermediate" messages, on an interval.  This
    /// gives the UX of a streamed message. When complete, a final message (ActivityType.Message) is sent with 
    /// the full message and optional Attachments.
    /// 
    /// The expected sequence of calls is:
    /// 
    /// `QueueInformativeUpdateAsync()`, `QueueTextChunk()`, `QueueTextChunk()`, ..., `EndStreamAsync()`.
    ///
    ///  Once `EndStreamAsync()` is called, the stream is considered ended and no further updates can be sent.
    /// </summary>
    /// <remarks>
    /// Only Teams and WebChat support streaming messages.  However, channels that do not support
    /// streaming messages will only receive the final message when <see cref="Microsoft.Agents.Builder.StreamingResponse.EndStreamAsync(System.Threading.CancellationToken)"/> is called.
    /// </remarks>
    /// <remarks>
    /// This class support throttling via the <see cref="Microsoft.Agents.Builder.StreamingResponse.Interval"/> property.  Teams and Azure Channels require
    /// some throttling since services like OpenAI produce streams that exceed allowed Channel message limits.
    /// Teams defaults to 1000ms per intermediate message, and WebChat 500ms.  Reducing the Interval could result
    /// in message delivery failures.
    /// </remarks>
    internal partial class StreamingResponse : IStreamingResponse
    {
        public static readonly int DefaultEndStreamTimeout = (int)TimeSpan.FromMinutes(2).TotalMilliseconds;

        private const string ContentStreamNotAllowed = "ContentStreamNotAllowed";
        private const string TeamsStreamTimedOut = "Content stream finished due to exceeded streaming time.";
        // Teams failed to accept streaming messages. 
        private const string BadArgument = "BadArgument";
        private const string TeamsStreamNotAllowed = "streaming api is not enabled";

        private readonly TurnContext _context;
        private int _nextSequence = 1;
        private bool _ended = false;
        private Timer _timer;
        private Timer _processingTimer;
        private ResponseSequence _streamLifetime = new();
        private bool _messageUpdated = false;
        private bool _isTeamsChannel;
        private bool _canceled;
        private bool _userCanceled;
        private bool _streamTimedOut = false;
        private string _lastInformationalMessageSent = string.Empty;
        private DateTime? _streamStartTime;
        private TimeSpan _streamElapsedTime;
        private DateTime? _lastPassTime;
        private ChannelId _channelId;


        // Queue for outgoing activities
        private readonly List<Func<IActivity>> _queue = [];
        private readonly AutoResetEvent _queueEmpty = new(false);

        /// <summary>
        /// Set IActivity that will be (optionally) used for the final streaming message.
        /// </summary>
        public IActivity FinalMessage
        {
            get => _finalMessage;
            set
            {
                lock (this)
                {
                    if (_streamLifetime.Discarding)
                    {
                        throw new InvalidOperationException("The response sequence is being discarded.");
                    }
                    if (_streamLifetime.InformativeOnlyEnding)
                    {
                        throw Core.Errors.ExceptionHelper.GenerateException<InvalidOperationException>(ErrorHelper.StreamingResponseEnded, null);
                    }
                    _finalMessage = value;
                    _streamLifetime.HasAnswerContent |= value != null;
                }
            }
        }
        private IActivity _finalMessage;

        /// <summary>
        /// Gets the stream ID of the current response.
        /// Assigned after the initial update is sent.
        /// </summary>
        public string StreamId { get; private set; }

        /// <summary>
        /// The buffered message.
        /// </summary>
        public string Message { get; private set; } = "";

        /// <summary>
        /// Gets or sets a value indicating whether the feedback loop functionality is enabled.
        /// </summary>
        /// <remarks>This currently only works for Teams channels.</remarks>
        public bool FeedbackLoopEnabled { get; set; } = false;

        /// <summary>
        /// Gets or sets the type of feedback loop used in the system.
        /// </summary>
        /// <remarks>The default value is "default". This property influences how feedback is processed
        /// and utilized within the application. Teams also supports "custom".</remarks>
        public string FeedbackLoopType { get; set; } = "default";

        /// <summary>
        /// Sets the "Generated by AI" label in Teams.
        /// Defaults to false.
        /// </summary>
        public bool? EnableGeneratedByAILabel { get; set; } = false;

        /// <summary>
        /// The citations for the response.
        /// </summary>
        public List<ClientCitation>? Citations { get; set; } = [];

        /// <summary>
        /// The sensitivity label for the response.
        /// </summary>
        public SensitivityUsageInfo? SensitivityLabel { get; set; }

        /// <summary>
        /// Attachments to be included in the final message.  This is only used for the final message, and not for intermediate messages.
        /// </summary>
        public List<Attachment>? Attachments { get; set; } = [];

        /// <summary>
        /// The interval in milliseconds at which intermediate messages are sent.
        /// </summary>
        /// <remarks>
        /// Teams default: 1000
        /// WebChat default: 500
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">Thrown when set to a negative value.</exception>
        public int Interval
        {
            get => _interval;
            set
            {
                if (value < 0)
                    throw new ArgumentOutOfRangeException(nameof(value), value, "Interval must be greater than or equal to 0.");
                _interval = value;
            }
        }

        private int _interval;

        /// <inheritdoc/>
        public int EndStreamTimeout { get; set; } = DefaultEndStreamTimeout;

        /// <summary>
        /// The initial delay in milliseconds before the first intermediate message is sent.
        /// Defaults to 250. Set to a small value in tests.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">Thrown when set to a negative value.</exception>
        public int InitialDelay
        {
            get => _initialDelay;
            set
            {
                if (value < 0)
                    throw new ArgumentOutOfRangeException(nameof(value), value, "InitialDelay must be greater than or equal to 0.");
                _initialDelay = value;
            }
        }

        private int _initialDelay = 250;

        /// <summary>
        /// Indicate if the current channel supports intermediate messages.
        /// </summary>
        /// <remarks>
        /// Channels that don't support intermediate messages will buffer
        /// text, and send a normal final message when EndStreamAsync is called.
        /// </remarks>
        public bool IsStreamingChannel { get; private set; }

        /// <summary>
        /// Gets the number of updates sent for the stream.
        /// </summary>
        /// <returns>Number of updates sent so far.</returns>
        public int UpdatesSent() => _nextSequence - 1;


        // BizChat / teams Streaming timeout and pinging properties 

        /// <inheritdoc/>
        public string StreamingTakingTooLongMessage { get; set; } = "The response is taking longer than expected. Please wait while we continue to generate the response.";

        // Bizchat default timeout mitigation support
        private TimeSpan M365StreamingTimeout = new TimeSpan(0, 0, 1, 45); // 1 minute, 45 seconds default for M365 streaming timeout.  If the interval is greater than this, we will use this value instead.
        private static readonly TimeSpan BizChatWorkingNoticeInterval = new TimeSpan(0, 0, 0, 35); // BizChat requires an update within ~45 seconds, otherwise it will timeout.


        /// <summary>
        /// Creates a new instance of the <see cref="Microsoft.Agents.Builder.StreamingResponse"/> class.
        /// </summary>
        /// <param name="turnContext">Context for the current turn of conversation with the user.</param>
        public StreamingResponse(TurnContext turnContext)
        {
            AssertionHelpers.ThrowIfNull(turnContext, nameof(turnContext));

            _context = turnContext;
            SetDefaults(turnContext);
        }

        /// <inheritdoc/>
        public void AddAttachment(Attachment attachment)
        {
            AssertionHelpers.ThrowIfNull(attachment, nameof(attachment));
            lock (this)
            {
                if (_streamLifetime.Discarding)
                {
                    throw new InvalidOperationException("The response sequence is being discarded.");
                }
                if (_streamLifetime.InformativeOnlyEnding)
                {
                    throw Core.Errors.ExceptionHelper.GenerateException<InvalidOperationException>(ErrorHelper.StreamingResponseEnded, null);
                }
                _streamLifetime.HasAnswerContent = true;
                Attachments ??= [];
                Attachments.Add(attachment);
            }
        }

        /// <inheritdoc/>
        public void AddCitation(Citation citation, int citationPosition)
        {
            Citations ??= [];
            Citations.Add(new ClientCitation()
            {
                Position = citationPosition,
                Appearance = new ClientCitationAppearance()
                {
                    Name = citation.Title ?? $"Document #{citationPosition}",
                    Abstract = CitationUtils.Snippet(citation.Content, 480),
                    Url = citation.Url
                }
            });
        }

        /// <inheritdoc/>
        public void AddCitations(IList<Citation> citations)
        {
            if (citations.Count > 0)
            {
                Citations ??= [];

                int currPos = Citations.Count;

                foreach (Citation citation in citations)
                {
                    Citations.Add(new ClientCitation()
                    {
                        Position = currPos + 1,
                        Appearance = new ClientCitationAppearance()
                        {
                            Name = citation.Title ?? $"Document #{currPos + 1}",
                            Abstract = CitationUtils.Snippet(citation.Content, 480),
                            Url = citation.Url
                        }
                    });
                    currPos++;
                }
            }
        }

        /// <inheritdoc/>
        public void AddCitation(ClientCitation citation)
        {
            Citations ??= [];
            Citations.Add(citation);
        }

        /// <inheritdoc/>
        public void AddCitations(IList<ClientCitation> citations)
        {
            if (citations.Count > 0)
            {
                Citations ??= [];
                Citations.AddRange(citations);
            }
        }

        /// <inheritdoc/>
        public Task QueueInformativeUpdateAsync(string text, CancellationToken cancellationToken = default)
            => QueueInformativeUpdateAsync(text, null, cancellationToken);

        private async Task QueueInformativeUpdateAsync(string text, Timer timer, CancellationToken cancellationToken)
        {
            Func<IActivity> queueFunc;
            ResponseSequence sequence;
            lock (this)
            {
                sequence = _streamLifetime;
                if (timer != null && !ReferenceEquals(timer, _timer))
                {
                    return;
                }
                if (_channelId == Channels.M365Copilot)
                {
                    // BizChat needs an update before its inactivity timeout.
                    _lastInformationalMessageSent = text;
                    _lastPassTime = DateTime.UtcNow;
                }
                if (!IsStreamingChannel)
                {
                    return;
                }
                if (_ended)
                {
                    throw Core.Errors.ExceptionHelper.GenerateException<InvalidOperationException>(ErrorHelper.StreamingResponseEnded, null);
                }

                queueFunc = () =>
                {
                    return new Activity
                    {
                        Type = ActivityTypes.Typing,
                        Text = text,
                        Entities = [new StreamInfo()
                            {
                                StreamType = StreamTypes.Informative,
                                StreamSequence = _nextSequence++,
                            }]
                    };
                };

                if (IsStreamStarted())
                {
                    QueueActivity(queueFunc);
                    return;
                }
            }

            // if we got this far, the stream has been started so just send directly and start.
            await SendActivityAsync(queueFunc(), cancellationToken).ConfigureAwait(false);
            lock (this)
            {
                if (ReferenceEquals(sequence, _streamLifetime) && !sequence.Discarding)
                {
                    StartStream();
                }
            }
        }

        /// <inheritdoc/>
        public void QueueTextChunk(string text)
        {
            if (string.IsNullOrEmpty(text) || _canceled)
            {
                return;
            }

            lock (this)
            {
                // Setup the stream start here if this is the first event. 
                _streamStartTime ??= DateTime.UtcNow;

                if (_ended)
                {
                    throw Core.Errors.ExceptionHelper.GenerateException<InvalidOperationException>(ErrorHelper.StreamingResponseEnded, null);
                }

                // buffer all chunks
                _streamLifetime.HasAnswerContent = true;
                Message += text;

                // If there are citations, modify the content so that the sources are numbers instead of [doc1], [doc2], etc.
                Message = CitationUtils.FormatCitationsResponse(Message);

                _messageUpdated = true;

                // Start stream if needed.  The InitialDelay allows for a quicker stream (better UX) if Informative hadn't been sent
                // and we're just now starting the stream.  It uses Interval after the first stream message.
                StartStream(InitialDelay);
            }
        }

        /// <inheritdoc/>
        public Task<StreamingResponseResult> EndStreamAsync(CancellationToken cancellationToken = default)
            => EndSequenceAsync(cancellationToken);

        private async Task<StreamingResponseResult> EndStreamCoreAsync(CancellationToken cancellationToken)
        {
            ResponseSequence sequence;
            lock (this)
            {
                sequence = _streamLifetime;
            }
            if (sequence.Finalizer != null)
            {
                return await EndWithFinalizerAsync(sequence, cancellationToken).ConfigureAwait(false);
            }

            if (!IsStreamingChannel)
            {
                lock (this)
                {
                    if (_ended)
                    {
                        return StreamingResponseResult.AlreadyEnded;
                    }

                    _ended = true;
                }

                // Timer isn't running for non-streaming channels.  Just send the Message buffer as a message.
                if (UpdatesSent() > 0 || FinalMessage != null || !string.IsNullOrWhiteSpace(Message))
                {
                    if (_streamTimedOut)
                    {
                        await UpdateActivityAsync(CreateFinalMessage(), cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await _context.SendActivityAsync(CreateFinalMessage(), cancellationToken).ConfigureAwait(false);
                    }
                }

                return StreamingResponseResult.Success;
            }
            else
            {
                object streamLifetime;
                lock (this)
                {
                    if (_ended)
                    {
                        return StreamingResponseResult.AlreadyEnded;
                    }

                    _ended = true;
                    streamLifetime = _streamLifetime;

                    if (_canceled)
                    {
                        return _userCanceled ? StreamingResponseResult.UserCancelled : StreamingResponseResult.Error;
                    }

                    if (!IsStreamStarted())
                    {
                        return StreamingResponseResult.NotStarted;
                    }
                }

                StreamingResponseResult result = StreamingResponseResult.Success;

                // Wait for queue items to be sent per Interval
                try
                {
                    if (!_queueEmpty.WaitOne(EndStreamTimeout))
                    {
                        result = StreamingResponseResult.Timeout;
                    }

                    if (_canceled)
                    {
                        return _userCanceled ? StreamingResponseResult.UserCancelled : StreamingResponseResult.Error;
                    }
                }
                catch (AbandonedMutexException)
                {
                    StopStream();
                }

                IActivity finalActivity;
                lock (this)
                {
                    if (!ReferenceEquals(streamLifetime, _streamLifetime))
                    {
                        return StreamingResponseResult.AlreadyEnded;
                    }
                    finalActivity = UpdatesSent() > 0 || FinalMessage != null ? CreateFinalMessage() : null;
                }

                if (finalActivity != null)
                {
                    if (_streamTimedOut)
                    {
                        await UpdateActivityAsync(finalActivity, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await SendActivityAsync(finalActivity, null, streamLifetime, cancellationToken).ConfigureAwait(false);
                        if (_streamTimedOut && _canceled)
                        {
                            return StreamingResponseResult.Error;
                        }
                    }
                }

                return result;
            }
        }

        /// <inheritdoc/>
        public async Task<bool> SendStreamTimedOutNotification(string message, CancellationToken cancellationToken = default)
        {
            if (_ended)
            {
                return false;
            }
            await SendActivityAsync(CreateStreamStoppedMessage(message), cancellationToken).ConfigureAwait(false);
            IsStreamingChannel = false; // Disabled Streaming for this channel / Switch to Async Mode.
            StopStream(); // stop the stream timers
            return true;
        }

        private IActivity CreateFinalMessage()
        {
            _streamLifetime.HasAnswerContent = true;
            var activity = FinalMessage ?? new Activity();

            activity.Type = ActivityTypes.Message;
            activity.Entities ??= [];
            if (FinalMessage == null)
            {
                activity.Text = !string.IsNullOrEmpty(Message) ? Message : "No text was streamed";   // Teams won't allow Activity.Text changes or empty text
            }

            // make sure the supplied Activity doesn't have a streamInfo already.
            var existingStreamInfos = activity.Entities.Where(e => string.Equals(EntityTypes.StreamInfo, e.Type, StringComparison.OrdinalIgnoreCase)).ToList();
            if (existingStreamInfos.Count != 0)
            {
                foreach (var existing in existingStreamInfos)
                {
                    activity.Entities.Remove(existing);
                }
            }

            if (IsStreamingChannel)
            {
                // Only append this if the channel supports streaming.
                activity.Entities.Add(new StreamInfo() { StreamType = StreamTypes.Final, StreamResult = (string.IsNullOrEmpty(Message) ? StreamResults.Error : StreamResults.Success) });
            }

            if (_streamTimedOut && !string.IsNullOrEmpty(StreamId))
            {
                activity.Id = StreamId;
            }

            if (FeedbackLoopEnabled && _isTeamsChannel)
            {
                activity.ChannelData = ObjectPath.Merge(activity.ChannelData, new
                {
                    feedbackLoop = new
                    {
                        type = FeedbackLoopType ?? "default"
                    }
                });
            }

            List<ClientCitation>? currCitations = CitationUtils.GetUsedCitations(Message, Citations);
            if (EnableGeneratedByAILabel == true || currCitations != null || SensitivityLabel != null)
            {
                var entity = activity.Entities.OfType<AIEntity>().FirstOrDefault();
                if (entity == null)
                {
                    entity = new AIEntity { Citation = currCitations };
                    activity.Entities.Add(entity);
                }
                else if (currCitations != null)
                {
                    entity.Citation = currCitations;
                }

                if (SensitivityLabel != null)
                {
                    entity.UsageInfo = SensitivityLabel;
                }

                if (EnableGeneratedByAILabel == true)
                {
                    entity.AdditionalType ??= [];
                    if (!entity.AdditionalType.Contains(AIEntity.AdditionalTypeAIGeneratedContent))
                    {
                        entity.AdditionalType = [.. entity.AdditionalType, AIEntity.AdditionalTypeAIGeneratedContent];
                    }
                }
            }

            // Add Attachments if there are any
            if (Attachments != null && Attachments.Count > 0)
            {
                if (activity.Attachments == null)
                {
                    activity.Attachments = Attachments;
                }
                else if (!ReferenceEquals(activity.Attachments, Attachments))
                {
                    foreach (var attachment in Attachments)

                    {
                        activity.Attachments.Add(attachment);
                    }
                }
            }
            return activity;
        }

        /// <summary>
        /// Used as part of stopping a stream due to timeout while streaming content continues in non-stream mode.
        /// </summary>
        /// <param name="messageText"></param>
        /// <returns></returns>
        private Activity CreateStreamStoppedMessage(string messageText)
        {
            var activity = new Activity();
            activity.Type = ActivityTypes.Message;
            activity.Entities ??= [];
            activity.Text = !string.IsNullOrEmpty(messageText) ? messageText : "No text was streamed";   // Teams won't allow Activity.Text changes or empty text

            if (IsStreamingChannel)
            {
                // Only append this if the channel supports streaming.
                activity.Entities.Add(new StreamInfo() { StreamType = StreamTypes.Final, StreamResult = (string.IsNullOrEmpty(Message) ? StreamResults.Error : StreamResults.Success) });
            }

            return activity;
        }

        /// <summary>
        /// Used as part of stopping a stream due to timeout while streaming content continues in non-stream mode.
        /// </summary>
        /// <param name="messageText"></param>
        /// <param name="addStreamFinal">if true, finalizes the stream properly.</param>
        /// <returns></returns>
        private Activity CreateStreamTimedOutMessage(bool addStreamFinal = false)
        {
            var activity = new Activity();
            activity.Type = ActivityTypes.Message;
            activity.Entities ??= [];

            bool _ShouldShowWorkingMessage = true;
            if (_ShouldShowWorkingMessage)
            {
                activity.Text = !string.IsNullOrEmpty(Message) ? ($"{Message} {Environment.NewLine}{Environment.NewLine} {StreamingTakingTooLongMessage} {Environment.NewLine}") : StreamingTakingTooLongMessage;
            }
            else
            {
                activity.Text = !string.IsNullOrEmpty(Message) ? Message : StreamingTakingTooLongMessage;   // Teams won't allow Activity.Text changes or empty text
            }


            if (_streamTimedOut && !string.IsNullOrEmpty(StreamId))
            {
                activity.Id = StreamId;
            }

            if (IsStreamingChannel)
            {
                if (addStreamFinal)
                {
                    // Only append this if the channel supports streaming.
                    activity.Entities.Add(new StreamInfo()
                    {
                        // StreamSequence = _nextSequence++,
                        StreamType = StreamTypes.Final,
                        StreamId = StreamId,
                        StreamResult = (string.IsNullOrEmpty(Message) ? StreamResults.Error : StreamResults.Success)
                    });
                    activity.Id = StreamId;
                }
                else
                {
                    if (_channelId == Channels.M365Copilot)
                    {
                        // Only append this if the channel supports streaming.
                        activity.Type = ActivityTypes.Typing;
                        var sequence = _nextSequence++;
                        activity.Entities.Add(new StreamInfo()
                        {
                            StreamType = StreamTypes.Streaming,
                            StreamSequence = sequence,
                        });
                    }
                }
            }

            return activity;
        }


        /// <Inheritdoc/>
        public async Task ResetAsync(CancellationToken cancellationToken = default)
        {
            if (IsStreamStarted() || HasPendingFinalization)
            {
                await EndStreamAsync(cancellationToken).ConfigureAwait(false);
            }

            Task informativeEnding;
            lock (this)
            {
                informativeEnding = _streamLifetime.InformativeEndingCompleted?.Task;
            }
            if (informativeEnding != null)
            {
                await informativeEnding.WaitAsync(Timeout.InfiniteTimeSpan, TimeProvider.System, cancellationToken).ConfigureAwait(false);
            }

            lock (this)
            {
                if (_streamLifetime.Discarding)
                {
                    throw new InvalidOperationException("The response sequence is being discarded.");
                }
                ResetSequence();
            }
        }


        /// <summary>
        /// Send current data or a holding message while the stream is still running.
        /// </summary>
        /// <param name="timer">The originating <see cref="System.Threading.Timer"/>, or <c>null</c> for a direct send.</param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private async Task SendStreamTimeOutCheckpoint(Timer timer, CancellationToken cancellationToken)
        {
            IActivity activity;
            lock (this)
            {
                if (!_streamTimedOut || (timer != null && !ReferenceEquals(timer, _timer)))
                {
                    return;
                }
                activity = CreateStreamTimedOutMessage();
            }
            await UpdateActivityAsync(activity, cancellationToken).ConfigureAwait(false);
        }


        /// <summary>
        /// Queue an activity to be sent to the client.
        /// </summary>
        /// <param name="factory"></param>
        private void QueueActivity(Func<IActivity> factory)
        {
            if (factory != null)
            {
                _queue.Add(factory);
                _queueEmpty.Reset();
            }
        }

        /// <summary>
        /// Queue the next chunk of text to be sent to the client.
        /// </summary>
        private void QueueNextChunkActivity()
        {
            if (!_messageUpdated)
            {
                return;
            }
            _messageUpdated = false;

            // Send typing activity
            var activity = new Activity
            {
                Type = ActivityTypes.Typing,
                Text = Message,
                Entities = []
            };

            // Queue a chunk of text to be sent. The Activity (including Text = Message)
            // is created here to snapshot the current state. The factory below runs later
            // to attach streaming metadata (sequence, entities) to this snapshot at send time.
            QueueActivity(() =>
            {
                var sequence = _nextSequence++;

                activity.Entities.Add(new StreamInfo()
                {
                    StreamType = StreamTypes.Streaming,
                    StreamSequence = sequence,
                });

                if (Citations != null && Citations.Count > 0)
                {
                    // If there are citations, filter out the citations unused in content.
                    List<ClientCitation>? currCitations = CitationUtils.GetUsedCitations(Message, Citations);
                    AIEntity entity = new();
                    if (currCitations != null && currCitations.Count > 0)
                    {
                        entity.Citation = currCitations;
                    }

                    activity.Entities.Add(entity);
                }

                return activity;
            });
        }

        private void SetDefaults(TurnContext turnContext)
        {
            _channelId = turnContext.Activity.ChannelId; // Need to capture the channel ID for use in the streaming logic, as the TurnContext may not be available when sending streaming activities.
            _isTeamsChannel = Channels.Msteams == turnContext.Activity.ChannelId?.Channel;

            if (string.Equals(DeliveryModes.ExpectReplies, turnContext.Activity.DeliveryMode, StringComparison.OrdinalIgnoreCase))
            {
                // No point in streaming for ExpectReplies.  Treat as non-streaming channel.
                IsStreamingChannel = false;
            }
            else if (_isTeamsChannel)
            {
                // Teams MUST use the Activity.Id returned from the first Informative message for
                // subsequent intermediate messages.  Do not set StreamId here.

                Interval = 1000;
                IsStreamingChannel = true;
            }
            else if (Channels.Webchat == turnContext.Activity.ChannelId?.Channel || Channels.Directline == turnContext.Activity.ChannelId?.Channel)
            {
                Interval = 500;
                IsStreamingChannel = true;

                // WebChat will use whatever StreamId is created.
                StreamId = Guid.NewGuid().ToString();
            }
            else if (string.Equals(DeliveryModes.Stream, turnContext.Activity.DeliveryMode, StringComparison.OrdinalIgnoreCase))
            {
                // Support streaming for DeliveryMode.Stream
                IsStreamingChannel = true;
                Interval = 100;
                StreamId = Guid.NewGuid().ToString();
            }
            else
            {
                IsStreamingChannel = false;
            }
        }

        public bool IsStreamStarted()
        {
            lock (this)
            {
                return _timer != null;
            }
        }

        private void StartStream(int interval = 0)
        {
            lock (this)
            {
                if (_timer == null && IsStreamingChannel && !_ended && !_canceled)
                {
                    // Arm only after assigning the timer; its identity fences callbacks across ResetAsync.
                    Timer timer = null;
                    timer = new Timer(_ => SendIntermediateMessage(timer), null, Timeout.Infinite, Timeout.Infinite);
                    _timer = timer;
                    timer.Change(interval == 0 ? Interval : interval, Timeout.Infinite);
                }
            }
        }

        private void StopStream()
        {
            lock (this)
            {
                var timer = _timer;
                _timer = null;
                timer?.Dispose();
            }
        }

        /// <summary>
        /// Timer callback that drives the streaming of buffered activities to the client.
        /// </summary>
        /// <remarks>
        /// This method is invoked on each timer tick while a stream is active. On every pass it:
        /// <list type="number">
        /// <item><description>Ignores stopped timers and callbacks from a previous stream, and prevents overlapping callbacks for the active timer.</description></item>
        /// <item><description>Updates <see cref="Microsoft.Agents.Builder.StreamingResponse._streamElapsedTime"/> based on the time since the stream started.</description></item>
        /// <item><description>For the M365 Copilot (BizChat) channel, evaluates two conditions:
        ///     <list type="bullet">
        ///     <item><description><b>Timeout:</b> if the total elapsed time is at or beyond <see cref="Microsoft.Agents.Builder.StreamingResponse.M365StreamingTimeout"/>, the stream is considered timed out. Depending on whether any text has been sent, either a timeout message or a space plus terminating block is sent, the timer is stopped, and streaming is disabled so the channel falls back to async (non-streaming) delivery.</description></item>
        ///     <item><description><b>Working notice:</b> if more than <see cref="Microsoft.Agents.Builder.StreamingResponse.BizChatWorkingNoticeInterval"/> (~45 seconds) has elapsed since the last pass and the queue is empty, an informative "working" update is queued to keep the BizChat stream alive.</description></item>
        ///     </list>
        /// </description></item>
        /// <item><description>Dequeues and sends the next buffered activity (if any). If the queue is empty and the stream has ended, it signals completion and stops the timer; otherwise it shortens the interval to pick up the next chunk sooner.</description></item>
        /// </list>
        /// Because the timer runs on a background thread, exceptions are handled within <see cref="Microsoft.Agents.Builder.StreamingResponse.SendActivityAsync(Microsoft.Agents.Core.Models.IActivity, System.Threading.Timer, System.Object, System.Threading.CancellationToken)"/> rather than propagated, and awaits are performed outside of any <c>lock</c>.
        /// </remarks>
        /// <param name="state">The <see cref="System.Threading.Timer"/> that scheduled this callback.</param>
        private async void SendIntermediateMessage(object state)
        {
            var timer = state as Timer;
            object streamLifetime;
            lock (this)
            {
                if (timer == null || !ReferenceEquals(timer, _timer) ||
                    ReferenceEquals(timer, _processingTimer) || !_streamStartTime.HasValue)
                {
                    return;
                }
                _processingTimer = timer;
                streamLifetime = _streamLifetime;
            }
            int? nextInterval = null;
            try
            {
                IActivity activity = null;
                bool bizChatTimeout = false;
                bool sendBizChatWorkingNotice = false;
                List<IActivity> timedOutActivitiesForBizChat = null;
                lock (this)
                {
                    if (!ReferenceEquals(timer, _timer))
                    {
                        return;
                    }
                    _streamElapsedTime = DateTime.UtcNow - _streamStartTime.Value;
                    if (_channelId == Channels.M365Copilot)
                    {
                        bizChatTimeout = _streamElapsedTime >= M365StreamingTimeout;
                        var timeSinceLastPass = DateTime.UtcNow - (_lastPassTime ?? _streamStartTime.Value);
                        sendBizChatWorkingNotice = timeSinceLastPass > BizChatWorkingNoticeInterval && _queue.Count == 0;
                        if (bizChatTimeout)
                        {
                            _streamTimedOut = false;
                            timedOutActivitiesForBizChat = string.IsNullOrEmpty(Message)
                                ? [CreateStreamTimedOutMessage(true)]
                                : [CreateStreamTimedOutMessage(), CreateStreamTimedOutMessage(true)];
                        }
                    }
                }

                if (bizChatTimeout)
                {
                    foreach (var activityToSend in timedOutActivitiesForBizChat)
                    {
                        await SendActivityAsync(activityToSend, timer, streamLifetime, CancellationToken.None).ConfigureAwait(false);
                    }

                    lock (this)
                    {
                        // A failed notification can stop this timer without replacing the stream.
                        if (!ReferenceEquals(streamLifetime, _streamLifetime))
                        {
                            return;
                        }
                        StopStream();
                        _canceled = false;
                        IsStreamingChannel = false;
                        _queueEmpty.Set();
                    }
                    return;
                }

                if (sendBizChatWorkingNotice)
                {
                    // Send a 'working' informational notice to BizChat to keep the stream alive.
                    string informationalToSend = string.IsNullOrWhiteSpace(_lastInformationalMessageSent) ? StreamingTakingTooLongMessage : _lastInformationalMessageSent;
                    System.Diagnostics.Debug.WriteLine($"BizChat No Activity Alert triggered at {_streamElapsedTime.ToString()} sending informational message: {informationalToSend}");

                    await QueueInformativeUpdateAsync(informationalToSend, timer, CancellationToken.None).ConfigureAwait(false);
                }

                lock (this)
                {
                    if (!ReferenceEquals(timer, _timer))
                    {
                        return;
                    }
                    QueueNextChunkActivity();

                    if (_queue.Count > 0)
                    {
                        activity = _queue[0]();
                        _queue.RemoveAt(0);

                        // Limit to one interval at a time. They can overlap if the SendActivityAsync takes
                        // longer than the Interval. MSAL can take longer than the interval in some cases,
                        // which case out of sequence messages.
                        timer.Change(Timeout.Infinite, Timeout.Infinite);
                    }
                    else if (_ended)
                    {
                        StopStream();
                        _queueEmpty.Set();
                        return;
                    }
                    else
                    {
                        // Nothing is in the queue, and not ending, so chances are
                        // the chunking is slow.  We can speed up the interval to
                        // pick up the next chunk faster.
                        nextInterval = 200;
                        return;
                    }
                }

                // Looks a bit odd, but can't call await inside a lock.
                await SendActivityAsync(activity, timer, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                lock (this)
                {
                    if (ReferenceEquals(timer, _processingTimer))
                    {
                        _processingTimer = null;
                    }
                    if (ReferenceEquals(timer, _timer))
                    {
                        timer.Change(nextInterval ?? Interval, Timeout.Infinite);
                    }
                }
            }
        }

        private Task SendActivityAsync(IActivity activity, CancellationToken cancellationToken)
            => SendActivityAsync(activity, null, null, cancellationToken);

        private Task SendActivityAsync(IActivity activity, Timer timer, CancellationToken cancellationToken)
            => SendActivityAsync(activity, timer, null, cancellationToken);

        // Ordinary intermediate sends belong to an active timer. Deliberate final/timeout sequences
        // may outlive that timer, but must still belong to their original response lifetime.
        private bool IsCurrentSend(Timer timer, object streamLifetime) =>
            !_streamLifetime.Discarding && !_streamLifetime.InformativeOnlyEnding && (streamLifetime != null
                ? ReferenceEquals(streamLifetime, _streamLifetime)
                : timer == null || ReferenceEquals(timer, _timer));

        private async Task SendActivityAsync(
            IActivity activity, Timer timer, object streamLifetime, CancellationToken cancellationToken)
        {
            if (activity != null)
            {
                ResponseSequence sequence;
                lock (this)
                {
                    if (!IsCurrentSend(timer, streamLifetime))
                    {
                        return;
                    }
                    sequence = _streamLifetime;
                    if (timer == null)
                    {
                        // Capture direct-send ownership across awaits. Do not promote normal timer
                        // sends to a lifetime-only check: late failures after Stop must stay fenced.
                        streamLifetime ??= sequence;
                    }
                    _streamStartTime ??= DateTime.UtcNow;

                    if (!string.IsNullOrEmpty(StreamId))
                    {
                        activity.Id = StreamId;
                        activity.GetStreamingEntity().StreamId = StreamId;
                    }
                }

                if (!BeginOperation(sequence))
                {
                    return;
                }
                try
                {
                    var response = await SendTrackedActivityAsync(activity, sequence, cancellationToken).ConfigureAwait(false);
                    lock (this)
                    {
                        if (!IsCurrentSend(timer, streamLifetime))
                        {
                            return;
                        }
                        if (string.IsNullOrEmpty(StreamId))
                        {
                            StreamId = response?.Id;
                        }
                        // A callback rearms its timer only after clearing its in-flight guard.
                        if (timer == null && _timer != null && !ReferenceEquals(_timer, _processingTimer))
                        {
                            _timer.Change(Interval, Timeout.Infinite);
                        }
                    }
                }
                catch (Exception ex)
                {
                    // We are not rethrowing from here since this is likely being called
                    // from the Timer thread and will crash the app.  A more elegant 
                    // solution would be to get it back to the calling thread.

                    bool CanceledStream = true; // logging flag and general cancellation handler
                    bool streamTimedOut = false;
                    bool updateFinalMessage = false;
                    bool userCanceled = false;
                    bool disableStreaming = false;
                    if (ex is ErrorResponseException errorResponse)
                    {
                        if (ContentStreamNotAllowed.Equals(errorResponse?.Body?.Error?.Code, StringComparison.OrdinalIgnoreCase) &&
                            errorResponse?.Body?.Error?.Message != null &&
                            errorResponse.Body.Error.Message.Equals(TeamsStreamTimedOut, StringComparison.OrdinalIgnoreCase))
                        {
                            _context?.Adapter?.Logger?.LogWarning("Service exceeded allowed streaming time. {errorResponse?.Body?.Error?.Code} - {errorResponse?.Body?.Error?.Message}", errorResponse?.Body?.Error?.Code, errorResponse?.Body?.Error?.Message);
                            System.Diagnostics.Trace.WriteLine($"Service exceeded allowed streaming time. {errorResponse?.Body?.Error?.Code} - {errorResponse?.Body?.Error?.Message}");

                            streamTimedOut = true;
                            disableStreaming = true;
                            CanceledStream = false;
                        }
                        else if (!_isTeamsChannel &&
                            ContentStreamNotAllowed.Equals(errorResponse?.Body?.Error?.Code, StringComparison.OrdinalIgnoreCase))
                        {
                            _context?.Adapter?.Logger?.LogWarning("User canceled stream on the client side. {errorResponse?.Body?.Error?.Code} - {errorResponse?.Body?.Error?.Message}", errorResponse?.Body?.Error?.Code, errorResponse?.Body?.Error?.Message);
                            System.Diagnostics.Trace.WriteLine($"User canceled stream on the client side. {errorResponse?.Body?.Error?.Code} - {errorResponse?.Body?.Error?.Message}");
                            userCanceled = true;
                        }
                        // Stream not allowed?
#pragma warning disable CA1862 // Use the 'StringComparison' method overloads to perform case-insensitive string comparisons - this is to support older .NET versions
                        else if (BadArgument.Equals(errorResponse?.Body?.Error?.Code, StringComparison.OrdinalIgnoreCase) &&
                            errorResponse?.Body?.Error?.Message.ToLower().Contains(TeamsStreamNotAllowed) == true)
                        {
                            _context?.Adapter?.Logger?.LogWarning("Interaction Context does not support StreamingResponse, StreamingResponse has been disabled for this turn");
                            System.Diagnostics.Trace.WriteLine("Interaction Context does not support StreamingResponse, StreamingResponse has been disabled for this turn");

                            disableStreaming = true;
                            CanceledStream = false;
                        }
#pragma warning restore CA1862 // Use the 'StringComparison' method overloads to perform case-insensitive string comparisons
                        else
                        {
                            var errorMessage = errorResponse?.Body?.Error?.Message ?? "None";

                            _context?.Adapter?.Logger?.LogWarning(
                                "Exception during StreamingResponse: {ExceptionMessage} - {ErrorMessage}",
                                ex.Message,
                                errorMessage);

                            System.Diagnostics.Trace.WriteLine($"Exception during StreamingResponse: {ex.Message} - {errorMessage}");
                        }

                        if (userCanceled)
                        {
                            _context?.Adapter?.Logger?.LogWarning("User canceled stream on the client side.");
                            System.Diagnostics.Trace.WriteLine("User canceled stream on the client side.");
                        }
                    }

                    lock (this)
                    {
                        if (!IsCurrentSend(timer, streamLifetime))
                        {
                            if (sequence.InformativeOnlyEnding && CanceledStream)
                            {
                                sequence.Failure ??= userCanceled
                                    ? new OperationCanceledException("The response was cancelled.", ex)
                                    : ex;
                            }
                            return;
                        }
                        _streamTimedOut |= streamTimedOut;
                        _userCanceled |= userCanceled;
                        if (CanceledStream)
                        {
                            sequence.Failure ??= ex;
                        }
                        if (disableStreaming)
                        {
                            IsStreamingChannel = false;
                        }
                        if (streamTimedOut && activity.GetStreamingEntity() is StreamInfo streamInfo &&
                            streamInfo.StreamType == StreamTypes.Final)
                        {
                            activity.Entities.Remove(streamInfo);
                            activity.Id = StreamId;
                            updateFinalMessage = true;
                        }
                    }
                    if (streamTimedOut)
                    {
                        if (updateFinalMessage)
                        {
                            CanceledStream = await UpdateActivityAsync(activity, cancellationToken).ConfigureAwait(false) == null;
                        }
                        else
                        {
                            await SendStreamTimeOutCheckpoint(timer, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    lock (this)
                    {
                        if (!IsCurrentSend(timer, streamLifetime))
                        {
                            return;
                        }
                        StopStream();
                        _canceled = CanceledStream;
                        _queueEmpty.Set();
                    }
                }
                finally
                {
                    EndOperation(sequence);
                }
            }
        }

        /// <summary>
        /// Updates an existing activity on the client, typically used to replace an in-progress
        /// streaming message with the final (or a timed-out) message.
        /// </summary>
        /// <remarks>
        /// If <paramref name="activity"/> is <c>null</c>, no update is performed and <c>null</c> is returned.
        /// Any exception thrown while updating is caught and logged (with additional detail extracted for
        /// <see cref="Microsoft.Agents.Core.Errors.ErrorResponseException"/>) rather than propagated, so a failed update does not crash the
        /// caller — commonly invoked from the streaming/timer path. On failure, <c>null</c> is returned.
        /// </remarks>
        /// <param name="activity">The activity to send as an update. If <c>null</c>, the call is a no-op.</param>
        /// <param name="cancellationToken">A token used to cancel the update operation.</param>
        /// <returns>
        /// The <see cref="Microsoft.Agents.Core.Models.ResourceResponse"/> returned by the underlying update, or <c>null</c> if
        /// <paramref name="activity"/> was <c>null</c> or the update failed.
        /// </returns>
        private async Task<ResourceResponse> UpdateActivityAsync(IActivity activity, CancellationToken cancellationToken = default)
        {
            if (activity != null)
            {
                var sequence = _streamLifetime;
                if (!BeginOperation(sequence))
                {
                    return null;
                }
                try
                {
                    var response = await _context.UpdateActivityAsync(activity, cancellationToken).ConfigureAwait(false);
                    return response;
                }
                catch (Exception ex)
                {
                    if (ex is ErrorResponseException errorResponse)
                    {
                        var errorMessage = errorResponse?.Body?.Error?.Message ?? "None";
                        _context?.Adapter?.Logger?.LogWarning(
                            "Exception during StreamingResponse UpdateActivity: {ExceptionMessage} - {ErrorMessage}",
                            ex.Message,
                            errorMessage);
                        System.Diagnostics.Trace.WriteLine($"Exception during StreamingResponse UpdateActivity: {ex.Message} - {errorMessage}");
                    }
                    else
                    {
                        _context?.Adapter?.Logger?.LogWarning(
                            "Exception during StreamingResponse UpdateActivity: {ExceptionMessage}",
                            ex.Message);
                        System.Diagnostics.Trace.WriteLine($"Exception during StreamingResponse UpdateActivity: {ex.Message}");
                    }
                }
                finally
                {
                    EndOperation(sequence);
                }
            }
            return null;

        }
    }
}
