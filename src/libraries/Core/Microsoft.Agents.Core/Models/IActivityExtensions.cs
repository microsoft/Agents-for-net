// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Serialization;
using System;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.Agents.Core.Serialization;

namespace Microsoft.Agents.Core.Models
{
    /// <summary>
    /// Public Extensions for <see cref="Microsoft.Agents.Core.Models.IActivity"/>. type
    /// </summary>
    public static class IActivityExtensions
    {
        private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> BinaryAttachmentCopyOptions = new();

        /// <summary>
        /// Converts an <see cref="Microsoft.Agents.Core.Models.IActivity"/> to a JSON string.
        /// </summary>
        /// <param name="activity">Activity to convert to Json Payload</param>
        /// <returns>JSON String</returns>
        public static string ToJson(this IActivity activity)
        {
            return JsonSerializer.Serialize(activity, ProtocolJsonSerializer.SerializationOptions);
        }

        /// <summary>
        /// Clone the activity to a new instance of activity. 
        /// </summary>
        /// <param name="activity"></param>
        /// <returns></returns>
        public static IActivity Clone(this IActivity activity)
        {
            return ProtocolJsonSerializer.CloneTo<IActivity>(activity);
        }

        /// <summary>
        /// Copies an activity without JSON-round-tripping binary attachment content.
        /// </summary>
        /// <param name="activity">The activity to copy.</param>
        /// <returns>A copy with independent byte arrays. Stream content is shared without being read or disposed.</returns>
        /// <remarks>
        /// Other activity data is copied using the protocol serializer. Stream ownership remains with the caller;
        /// consumers of the copy must not dispose shared streams or change their position without restoring it.
        /// </remarks>
        public static IActivity ClonePreservingBinaryAttachments(this IActivity activity)
        {
            AssertionHelpers.ThrowIfNull(activity, nameof(activity));
            var sourceOptions = ProtocolJsonSerializer.SerializationOptions;
            var options = BinaryAttachmentCopyOptions.GetValue(sourceOptions, static original =>
            {
                var copyOptions = new JsonSerializerOptions(original);
                copyOptions.Converters.Insert(0, new BinaryAttachmentCopyConverter(original));
                return copyOptions;
            });
            var copy = JsonSerializer.Deserialize<IActivity>(JsonSerializer.Serialize(activity, options), sourceOptions);
            if (activity.Attachments != null)
            {
                for (var i = 0; i < activity.Attachments.Count; i++)
                {
                    var content = activity.Attachments[i]?.Content;
                    if (content is byte[] bytes)
                    {
                        copy.Attachments[i].Content = bytes.Clone();
                    }
                    else if (content is Stream)
                    {
                        copy.Attachments[i].Content = content;
                    }
                }
            }

            return copy;
        }

        private sealed class BinaryAttachmentCopyConverter : JsonConverter<Attachment>
        {
            private readonly JsonSerializerOptions _sourceOptions;

            public BinaryAttachmentCopyConverter(JsonSerializerOptions sourceOptions)
            {
                _sourceOptions = sourceOptions;
            }

            public override Attachment Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
                => JsonSerializer.Deserialize<Attachment>(ref reader, _sourceOptions);

            public override void Write(Utf8JsonWriter writer, Attachment value, JsonSerializerOptions options)
            {
                // Never serialize or consume binary content. Restore it on the cloned attachment afterwards.
                if (value.Content is byte[] || value.Content is Stream)
                {
                    value = new Attachment(value.ContentType, value.ContentUrl, name: value.Name, thumbnailUrl: value.ThumbnailUrl)
                    {
                        Properties = value.Properties
                    };
                }

                JsonSerializer.Serialize(writer, value, _sourceOptions);
            }
        }

        /// <summary>
        /// Gets the channel data for this activity as a strongly-typed object.
        /// </summary>
        /// <typeparam name="T">The type of the object to return.</typeparam>
        /// <returns>The strongly-typed object; or the type's default value, if the ChannelData is null.</returns>
        public static T GetChannelData<T>(this IActivity activity)
        {
            if (activity.ChannelData == null)
            {
                return default;
            }

            if (activity.ChannelData.GetType() == typeof(T))
            {
                return (T)activity.ChannelData;
            }

            return ((JsonElement)activity.ChannelData).Deserialize<T>(ProtocolJsonSerializer.SerializationOptions);
        }

        /// <summary>
        /// Gets the channel data for this activity as a strongly-typed object.
        /// A return value indicates whether the operation succeeded.
        /// </summary>
        /// <typeparam name="T">The type of the object to return.</typeparam>
        /// <param name="instance">When this method returns, contains the strongly-typed object if the operation succeeded,
        /// or the type's default value if the operation failed.</param>
        /// <param name="activity"></param>
        /// <returns>
        /// <c>true</c> if the operation succeeded; otherwise, <c>false</c>.
        /// </returns>
        /// <seealso cref="Microsoft.Agents.Core.Models.IActivityExtensions.GetChannelData{T}(Microsoft.Agents.Core.Models.IActivity)"/>
        public static bool TryGetChannelData<T>(this IActivity activity, out T instance)
        {
            instance = default;

            try
            {
                if (activity.ChannelData == null)
                {
                    return false;
                }

                instance = activity.GetChannelData<T>();
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
