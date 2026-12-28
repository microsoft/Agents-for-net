// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Core.Serialization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Xunit;

namespace Microsoft.Agents.Model.Tests
{
    public class ObjectSerializationTests
    {
        [Theory]
        [InlineData("requestId")]
        [InlineData("RequestId")]
        [InlineData("REQUESTID")]
        public void ActivityDeserialization_IgnoresInternalRequestIds(string propertyName)
        {
            var json = $"{{\"type\":\"message\",\"{propertyName}\":\"caller-controlled\",\"relatesTo\":{{\"{propertyName}\":\"caller-controlled\",\"activityId\":\"original\"}}}}";

            var activity = ProtocolJsonSerializer.ToObject<Activity>(json);

            Assert.Null(activity.RequestId);
            Assert.Null(activity.RelatesTo.RequestId);
            Assert.Equal("original", activity.RelatesTo.ActivityId);
        }

        [Theory]
        [InlineData("\"caller-controlled\"")]
        [InlineData("null")]
        [InlineData("123")]
        [InlineData("true")]
        [InlineData("{\"nested\":[{\"text\":\"not-a-message\"}]}")]
        [InlineData("[{\"nested\":{\"text\":\"not-a-message\"}}]")]
        public void ActivityDeserialization_SkipsEntireIgnoredValue(string ignoredValue)
        {
            var json = $"{{\"requestId\":{ignoredValue},\"type\":\"message\",\"text\":\"after-ignored-value\",\"custom\":\"preserved\"}}";

            var activity = ProtocolJsonSerializer.ToObject<Activity>(json);

            Assert.Null(activity.RequestId);
            Assert.Equal("message", activity.Type);
            Assert.Equal("after-ignored-value", activity.Text);
            Assert.Equal("preserved", activity.Properties["custom"].GetString());
            Assert.DoesNotContain("requestId", activity.Properties.Keys);
        }

        [Fact]
        public void TypingSerialization_DoesNotDiscloseInternalRequestId()
        {
            var incoming = new Activity(ActivityTypes.Message)
            {
                Id = "incoming",
                RequestId = "internal-queue-id",
                Conversation = new ConversationAccount { Id = "conversation" }
            };
            var reference = incoming.GetConversationReference();
            var typing = new Activity(ActivityTypes.Typing) { RelatesTo = reference };

            using var json = JsonDocument.Parse(ProtocolJsonSerializer.ToJson(typing));
            var relatesTo = json.RootElement.GetProperty("relatesTo");

            Assert.Equal("internal-queue-id", reference.RequestId);
            Assert.Equal("incoming", relatesTo.GetProperty("activityId").GetString());
            Assert.False(relatesTo.TryGetProperty("requestId", out _));
            Assert.DoesNotContain("internal-queue-id", json.RootElement.GetRawText());
        }

        [Theory]
        [InlineData("10")]
        [InlineData("{not-json")]
        [InlineData("[not-json")]
        public void ActivityValueStringSerialize(string value)
        {
            var outActivity = new Activity
            {
                Type = ActivityTypes.Message,
                Value = value
            };

            var inActivity = RoundTrip(outActivity);

            Assert.NotNull(inActivity);
            Assert.IsType<string>(inActivity.Value);
            Assert.Equal(outActivity.Value, inActivity.Value);
        }

        [Theory]
        [InlineData("<p>hi</p>")]
        [InlineData("aGVsbG8=")]
        [InlineData("hi")]
        [InlineData("")]
        [InlineData(" \t\r\n")]
        [InlineData(" \t\r\n<p>hi</p>")]
        public void PlainObjectStringsRoundTripWithoutJsonExceptions(string value)
        {
            var outActivity = new Activity
            {
                Type = ActivityTypes.Message,
                Value = value,
                Attachments = [new Attachment { Content = value }]
            };
            _ = ProtocolJsonSerializer.SerializationOptions;
            var exceptions = new List<JsonException>();
            var threadId = Environment.CurrentManagedThreadId;
            EventHandler<FirstChanceExceptionEventArgs> onException = (_, args) =>
            {
                if (Environment.CurrentManagedThreadId == threadId && args.Exception is JsonException exception)
                {
                    exceptions.Add(exception);
                }
            };

            AppDomain.CurrentDomain.FirstChanceException += onException;
            try
            {
                var inActivity = RoundTrip(outActivity);

                Assert.Equal(value, Assert.IsType<string>(inActivity.Value));
                Assert.Equal(value, Assert.IsType<string>(Assert.Single(inActivity.Attachments).Content));
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= onException;
            }

            Assert.Empty(exceptions);
        }

        [Theory]
        [InlineData(" \t\r\n{\"type\":\"AdaptiveCard\"}", "{\"type\":\"AdaptiveCard\"}", JsonValueKind.Object)]
        [InlineData(" \t\r\n[1,2]", "[1,2]", JsonValueKind.String)]
        public void JsonContainerStringsPreserveUnpacking(string value, string expectedJson, JsonValueKind wireKind)
        {
            var outActivity = new Activity
            {
                Type = ActivityTypes.Message,
                Value = value,
                Attachments = [new Attachment { Content = value }]
            };

            var json = ProtocolJsonSerializer.ToJson(outActivity);
            using var document = JsonDocument.Parse(json);
            Assert.Equal(wireKind, document.RootElement.GetProperty("value").ValueKind);
            Assert.Equal(wireKind, document.RootElement.GetProperty("attachments")[0].GetProperty("content").ValueKind);

            var inActivity = ProtocolJsonSerializer.ToObject<Activity>(json);
            Assert.Equal(expectedJson, Assert.IsType<JsonElement>(inActivity.Value).GetRawText());
            Assert.Equal(expectedJson, Assert.IsType<JsonElement>(Assert.Single(inActivity.Attachments).Content).GetRawText());
        }

        [Fact]
        public void ActivityValueNumberSerialize()
        {
            var outActivity = new Activity
            {
                Type = ActivityTypes.Message,
                Value = 10
            };

            var inActivity = RoundTrip(outActivity);

            Assert.NotNull(inActivity);
            Assert.IsType<int>(inActivity.Value);
            Assert.Equal(outActivity.Value, inActivity.Value);
        }

        [Fact]
        public void ActivityValueBooleanSerialize()
        {
            var outActivity = new Activity
            {
                Type = ActivityTypes.Message,
                Value = true
            };

            var inActivity = RoundTrip(outActivity);

            Assert.NotNull(inActivity);
            Assert.IsType<bool>(inActivity.Value);
            Assert.Equal(outActivity.Value, inActivity.Value);
        }

        [Fact]
        public void ActivityValueObjectSerialize()
        {
            var outActivity = new Activity
            {
                Type = ActivityTypes.Message,
                Value = new { key1 = "1", key2 = 1 }
            };

            var inActivity = RoundTrip(outActivity);

            Assert.IsType<JsonElement>(inActivity.Value);
            var expected = outActivity.Value.ToJsonElements();
            var actual = inActivity.Value.ToJsonElements();
            Assert.Equal(2, actual.Count);
            Assert.Equal(JsonValueKind.String, actual["key1"].ValueKind);
            Assert.Equal("1", actual["key1"].GetString());
            Assert.Equal(JsonValueKind.Number, actual["key2"].ValueKind);
            Assert.Equal(1, actual["key2"].GetInt32());
        }


        [Fact]
        public void ChannelDataSerializationStringTest()
        {
            // Activity.ChannelData has special semantics.
            //
            // This test: String data comes back as a string

            var outActivity = new Activity
            {
                Type = ActivityTypes.Message,
                Text = "test",
                ChannelData = "testData"
            };

            var inActivity = RoundTrip(outActivity);

            Assert.IsType<string>(inActivity.ChannelData);
            Assert.Equal(outActivity.ChannelData, inActivity.ChannelData);
        }

        [Fact]
        public void ChannelDataSerializationStringJsonTest()
        {
            // Activity.ChannelData has special semantics.
            //
            // This test: String JSON data comes back as a JsonElement

            var outActivity = new Activity
            {
                Type = ActivityTypes.Message,
                Text = "test",
                ChannelData = "{\"stringProperty\":\"stringValue\",\"numberProperty\":10}"
            };

            var inActivity = RoundTrip(outActivity);

            Assert.IsType<JsonElement>(inActivity.ChannelData);
            Assert.Equal(outActivity.ChannelData, inActivity.ChannelData.ToString());
        }

        [Fact]
        public void ChannelDataSerializationNumberTest()
        {
            // Activity.ChannelData has special semantics.
            //
            // This test: int data comes back as an int

            var outActivity = new Activity
            {
                Type = ActivityTypes.Message,
                Text = "test",
                ChannelData = 1
            };

            var inActivity = RoundTrip(outActivity);

            Assert.IsType<int>(inActivity.ChannelData);
            Assert.Equal(outActivity.ChannelData, inActivity.ChannelData);
        }

        [Fact]
        public void ChannelDataSerializationBooleanTest()
        {
            // Activity.ChannelData has special semantics.
            //
            // This test: Boolean data comes back as a boolean

            var outActivity = new Activity
            {
                Type = ActivityTypes.Message,
                Text = "test",
                ChannelData = true
            };

            var inActivity = RoundTrip(outActivity);

            Assert.IsType<bool>(inActivity.ChannelData);
            Assert.Equal(outActivity.ChannelData, inActivity.ChannelData);
        }

        [Fact]
        public void ChannelDataSerializationObjectTest()
        {
            // Activity.ChannelData has special semantics.
            //
            // This test: Object data comes back as a JsonElement

            var outActivity = new Activity
            {
                Type = ActivityTypes.Message,
                Text = "test",
                ChannelData = new { key1 = "1", key2 = 1 }
            };

            var inActivity = RoundTrip(outActivity);

            Assert.IsType<JsonElement>(inActivity.ChannelData);
            var expected = outActivity.ChannelData.ToJsonElements();
            var actual = inActivity.ChannelData.ToJsonElements();
            Assert.Equal(2, actual.Count);
            Assert.Equal(JsonValueKind.String, actual["key1"].ValueKind);
            Assert.Equal("1", actual["key1"].GetString());
            Assert.Equal(JsonValueKind.Number, actual["key2"].ValueKind);
            Assert.Equal(1, actual["key2"].GetInt32());
        }

        [Fact]
        public void ChannelDataSerializationArrayTest()
        {
            // Activity.ChannelData has special semantics.
            //
            // This test: Array data comes back as a JsonElement

            var outActivity = new Activity
            {
                Type = ActivityTypes.Message,
                Text = "test",
                ChannelData = new[] { "test1", "test2" }
            };

            var inActivity = RoundTrip(outActivity);

            Assert.IsType<JsonElement>(inActivity.ChannelData);
            var actualArray = (JsonElement)inActivity.ChannelData;
            Assert.Equal(JsonValueKind.Array, actualArray.ValueKind);
            int count = 0;
            var elements = new List<string>();
            foreach (var element in actualArray.EnumerateArray())
            {
                elements.Add(element.GetString());
                count++;
            }

            Assert.Equal(2, count);
            Assert.Equal("test1", elements[0]);
            Assert.Equal("test2", elements[1]);
        }

        [Fact]
        public void CardActionValueStringSerialize()
        {
            var suggestedActions = new SuggestedActions();
            suggestedActions.Actions.Add(new CardAction()
            {
                Type = ActionTypes.ImBack,
                Title = "title",
                Value = "10"
            });

            var outActivity = new Activity
            {
                Type = ActivityTypes.Message,
                Text = "test",
                SuggestedActions = suggestedActions
            };

            var inActivity = RoundTrip(outActivity);

            Assert.NotNull(inActivity);
            Assert.IsType<string>(inActivity.SuggestedActions.Actions[0].Value);
            Assert.Equal(outActivity.SuggestedActions.Actions[0].Value, inActivity.SuggestedActions.Actions[0].Value);
        }

        [Fact]
        public void CardActionValueNumberSerialize()
        {
            var suggestedActions = new SuggestedActions();
            suggestedActions.Actions.Add(new CardAction()
            {
                Type = ActionTypes.ImBack,
                Title = "title",
                Value = 10
            });

            var outActivity = new Activity
            {
                Type = ActivityTypes.Message,
                Text = "test",
                SuggestedActions = suggestedActions
            };

            var inActivity = RoundTrip(outActivity);

            Assert.NotNull(inActivity);
            Assert.IsType<int>(inActivity.SuggestedActions.Actions[0].Value);
            Assert.Equal(outActivity.SuggestedActions.Actions[0].Value, inActivity.SuggestedActions.Actions[0].Value);
        }

        [Fact]
        public void CardActionValueBooleanSerialize()
        {
            var suggestedActions = new SuggestedActions();
            suggestedActions.Actions.Add(new CardAction()
            {
                Type = ActionTypes.ImBack,
                Title = "title",
                Value = true
            });

            var outActivity = new Activity
            {
                Type = ActivityTypes.Message,
                Text = "test",
                SuggestedActions = suggestedActions
            };

            var inActivity = RoundTrip(outActivity);

            Assert.NotNull(inActivity);
            Assert.IsType<bool>(inActivity.SuggestedActions.Actions[0].Value);
            Assert.Equal(outActivity.SuggestedActions.Actions[0].Value, inActivity.SuggestedActions.Actions[0].Value);
        }

        [Fact]
        public void CardActionValueObjectSerialize()
        {
            var suggestedActions = new SuggestedActions();
            suggestedActions.Actions.Add(new CardAction()
            {
                Type = ActionTypes.ImBack,
                Title = "title",
                Value = new { key1 = "1", key2 = 1 }
            });

            var outActivity = new Activity
            {
                Type = ActivityTypes.Message,
                Text = "test",
                SuggestedActions = suggestedActions
            };

            var inActivity = RoundTrip(outActivity);

            Assert.IsType<JsonElement>(inActivity.SuggestedActions.Actions[0].Value);
            var expected = outActivity.SuggestedActions.Actions[0].Value.ToJsonElements();
            var actual = inActivity.SuggestedActions.Actions[0].Value.ToJsonElements();
            Assert.Equal(2, actual.Count);
            Assert.Equal(JsonValueKind.String, actual["key1"].ValueKind);
            Assert.Equal("1", actual["key1"].GetString());
            Assert.Equal(JsonValueKind.Number, actual["key2"].ValueKind);
            Assert.Equal(1, actual["key2"].GetInt32());
        }

        [Fact]
        public void ComplexActivitySerializationTest()
        {
            var text = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "Resources", "ComplexActivityPayload.json"));

            var activity = ProtocolJsonSerializer.ToObject<Activity>(text);
            AssertPropertyValues(activity);

            var json = ProtocolJsonSerializer.ToJson(activity);
            var activity2 = ProtocolJsonSerializer.ToObject<Activity>(json);

            AssertPropertyValues(activity2);
        }

        [Theory]
        [InlineData("cps_event")]
        [InlineData("cps_greeting")]
        [InlineData("cps_suggestedactions")]
        [InlineData("cps_typing")]
        public void ValidateActivitySerializer(string baseFileName)
        {
            var sourceActivity = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "Resources", $"{baseFileName}_in.json"));
            var targetActivity = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "Resources", $"{baseFileName}_out.json"));
            var outData = JsonSerializer.Deserialize<object>(targetActivity);
            var resultingText = JsonSerializer.Serialize(outData);

            var activity = ProtocolJsonSerializer.ToObject<Activity>(sourceActivity); // Read in the activity from the wire example.

            // convert to Json for Outbound leg
            var outboundJson = activity.ToJson();

            // Compare the outbound JSON to the expected JSON
            Assert.Equal(resultingText, outboundJson);
        }

        [Fact]
        public void ActivityWithDerivedEntitySerializationTest()
        {
            var jsonIn = "{\"membersAdded\":[],\"membersRemoved\":[],\"reactionsAdded\":[],\"reactionsRemoved\":[],\"attachments\":[],\"entities\":[{\"@type\":\"Message\",\"@context\":\"https://schema.org\",\"@id\":\"\",\"additionalType\":[\"AIGeneratedContent\"],\"citation\":[],\"type\":\"https://schema.org/Message\"}],\"listenFor\":[],\"textHighlights\":[]}";

            var activity = ProtocolJsonSerializer.ToObject<Activity>(jsonIn);
            var jsonOut = ProtocolJsonSerializer.ToJson(activity);

            Assert.Equal(jsonIn, jsonOut);
        }



        [Fact]
        public void WithDerivedActivitySerializationTest()
        {
            List<Activity> activities = [new DerivedActivity
            {
                Secret = "secret",
                Public = "public"
            }];
            var jsonOut = ProtocolJsonSerializer.ToJson(activities);
            var expected = "[{\"@public\":\"public\",\"membersAdded\":[],\"membersRemoved\":[],\"reactionsAdded\":[],\"reactionsRemoved\":[],\"attachments\":[],\"entities\":[],\"listenFor\":[],\"textHighlights\":[]}]";
            
            Assert.Equal(expected, jsonOut);
        }

        [Fact]
        public void SerializeDeserializeIsThreadSafeUnderConcurrency()
        {
            var text = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "Resources", "ComplexActivityPayload.json"));

            var activity = ProtocolJsonSerializer.ToObject<Activity>(text);

            var json = ProtocolJsonSerializer.ToJson(activity);

            const int threadCount = 50;
            var results = new Activity[threadCount];

            Parallel.For(0, threadCount, i =>
            {
                results[i] = RoundTrip(activity);
            });

            foreach (var result in results)
            {
                Assert.NotNull(result);
                AssertPropertyValues(result);
            }
        }

        [Fact]
        public void DuplicateNameActivitySerializationShouldThrow()
        {
            // This should throw an exception because the property name 'id' is duplicated.
            var activityJson = new DuplicateNameActivity
            {
                Id = "12345",
                MyId = "67890"
            };
            // Expect an InvalidOperationException from System.Text.Json (Note: The ConnectorConverter is not used here because the compile-time type is 'object').
            Assert.Throws<InvalidOperationException>(() => ProtocolJsonSerializer.ToJson(activityJson));
            // Expect an InvalidOperationException from ConnectorConverter.
            Assert.Throws<InvalidOperationException>(() => JsonSerializer.Serialize<Activity>(activityJson, ProtocolJsonSerializer.SerializationOptions));
        }


#if SKIP_EMPTY_LISTS
        [Fact]
        public void EmptyListDoesntSerialzie()
        {
            var activity = new Activity()
            {
                MembersAdded = [],
                MembersRemoved = [],
                ReactionsAdded = [],
                ReactionsRemoved = [],
                Attachments = [],
                Entities = [],
                ListenFor = [],
                TextHighlights = [],
                SuggestedActions = new SuggestedActions()
            };

            // We'll add a single item to SuggestedActions.To.  It should serialize but
            // not the other Actions List.
            activity.SuggestedActions.To.Add("test");

            var json = ProtocolJsonSerializer.ToJson(activity);
            var expected = "{\"suggestedActions\":{\"to\":[\"test\"]}}";
            Assert.Equal(expected, json);
        }
#endif

        private Activity RoundTrip(Activity outActivity)
        {
            var json = ProtocolJsonSerializer.ToJson(outActivity);
            return ProtocolJsonSerializer.ToObject<Activity>(json);
        }

        private void AssertPropertyValues(Activity activity)
        {
            activity = activity ?? throw new ArgumentNullException(nameof(activity));
            AssertPropertyValue("cci_content_version", "1286428", activity);
            AssertPropertyValue("cci_tenant_id", "9f6be790-4a16-4dd6-9850-44a0d2649aef", activity);
            AssertPropertyValue("cci_bot_id", "215797fa-5550-4f12-a967-c15437884964", activity);
            AssertPropertyValue("cci_user_token", "secret", activity);

            // Validate lists
            Assert.NotEmpty(activity.MembersAdded);
            Assert.NotEmpty(activity.MembersRemoved);    
            Assert.NotEmpty(activity.ReactionsAdded);
            Assert.NotEmpty(activity.ReactionsRemoved);

            Assert.NotNull(activity.Attachments);
            Assert.NotNull(activity.ListenFor);
            Assert.NotNull(activity.TextHighlights);

            Assert.NotEmpty(activity.Entities);
            Assert.NotNull(activity.GetProductInfoEntity());
            Assert.Equal("directline:subchannel", activity.ChannelId);

            // validate .value, .channeldata and the activity additional properties are present
            Assert.NotNull(activity.Value);
            var valueTestObject = ProtocolJsonSerializer.ToObject<TestObjectClass>(activity.Value);
            valueTestObject = valueTestObject ?? throw new Exception(nameof(valueTestObject));
            AssertTestObjectValues(valueTestObject);

            var channelData = activity.ChannelData;
            Assert.NotNull(channelData);
            var channelDataTestObject = ProtocolJsonSerializer.ToObject<TestObjectClass>(channelData.ToJsonElements()["testChannelDataObject"]);
            channelDataTestObject = channelDataTestObject ?? throw new Exception(nameof(channelDataTestObject));
            AssertTestObjectValues(channelDataTestObject);

            var property = activity.Properties["testActivityObject"];
            var activityTestObject = ProtocolJsonSerializer.ToObject<TestObjectClass>(property);
            activityTestObject = activityTestObject ?? throw new Exception(nameof(activityTestObject));
            AssertTestObjectValues(activityTestObject);
        }

        private void AssertTestObjectValues(TestObjectClass testObject)
        {
            Assert.Equal("level one", testObject.ObjectName);
            Assert.NotNull(testObject.TestObject);
            Assert.Equal("level two", testObject.TestObject?.ObjectName);
        }

        private void AssertPropertyValue(string propertyName, string expectedValue, Activity activity)
        {
            var actualValue = activity.Properties[propertyName].GetString();
            Assert.Equal(expectedValue, actualValue);
        }

        private class TestObjectClass
        {
            public string ObjectName { get; set; }

            public TestObjectClass TestObject { get; set; }
        }

        private class DerivedActivity : Activity
        {
            [JsonIgnore]
            public string Secret { get; set; }

            [JsonPropertyName("@public")]
            public string Public { get; set; }
        }

        private class DuplicateNameActivity : Activity
        {

            [JsonPropertyName("id")]
            public string MyId { get; set; }
        }
    }
}   