// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.CopilotStudio.Client.Discovery;
using System;
using System.Collections.Generic;

namespace Microsoft.Agents.CopilotStudio.Client.Tests
{
    public class ConversationIdUriTests
    {
        private const string Host = "111111111111111111111111111111.11.environment.api.powerplatform.com";
        private const string DirectRoot = "https://example.invalid/bot";

        public static IEnumerable<object[]> ConversationIds()
        {
            var ids = new[]
            {
                new[] { "conversation-123", "conversation-123" },
                new[] { "../../../other-endpoint", "..%2F..%2F..%2Fother-endpoint" },
                new[] { @"..\..\other-endpoint", "..%5C..%5Cother-endpoint" },
                new[] { "%2e%2e/%2e%2e/other-endpoint", "%252e%252e%2F%252e%252e%2Fother-endpoint" },
                new[] { "%2Fother-endpoint", "%252Fother-endpoint" },
                new[] { "conversation/a ?#%", "conversation%2Fa%20%3F%23%25" },
                new[] { "\u00e9", "%C3%A9" },
                new[] { "conversation.", "conversation." }
            };
            foreach (var route in new[] { "published", "prebuilt", "direct", "orchestrated", "orchestrated-direct", "subscribe", "subscribe-direct" })
            {
                foreach (var id in ids)
                {
                    yield return new object[] { route, id[0], id[1] };
                }
            }
        }

        [Theory]
        [MemberData(nameof(ConversationIds))]
        public void ConnectionUrlsKeepConversationIdInOnePathSegment(string route, string conversationId, string escapedId)
        {
            var uri = ConnectionUri(route, conversationId);
            var root = route switch
            {
                "prebuilt" => "https://" + Host + "/copilotstudio/prebuilt/authenticated/bots/test/conversations/",
                "direct" or "subscribe-direct" or "orchestrated-direct" => DirectRoot + "/conversations/",
                "orchestrated" => "https://" + Host + "/powervirtualagents/orchestrated/test/conversations/",
                _ => "https://" + Host + "/copilotstudio/dataverse-backed/authenticated/bots/test/conversations/"
            };
            var suffix = route.StartsWith("subscribe", StringComparison.Ordinal) ? "/subscribe" : string.Empty;
            Assert.Equal(root + escapedId + suffix + "?api-version=2022-03-01-preview", uri.AbsoluteUri);
        }

        [Theory]
        [InlineData(".")]
        [InlineData("..")]
        public void ConnectionUrlsRejectDotSegmentConversationIds(string conversationId)
        {
            foreach (var route in new[] { "published", "prebuilt", "direct", "orchestrated", "orchestrated-direct", "subscribe", "subscribe-direct" })
            {
                var exception = Assert.Throws<ArgumentException>(() => ConnectionUri(route, conversationId));
                Assert.Equal("conversationId", exception.ParamName);
            }
        }

        [Theory]
        [InlineData(".")]
        [InlineData("..")]
        public void DiscoveredUrlsRejectDotSegmentConversationIds(string conversationId)
        {
            var endpoints = new ConversationEndpointDiscovery.ConversationEndpoints
            {
                ExecuteTurn = DirectRoot + "/conversations/{conversationId}?api-version=test",
                Subscribe = DirectRoot + "/conversations/{conversationId}/subscribe?api-version=test"
            };
            foreach (var operation in new[] { "executeTurn", "subscribe" })
            {
                var exception = Assert.Throws<ArgumentException>(() => endpoints.GetUri(operation, conversationId));
                Assert.Equal("conversationId", exception.ParamName);
            }
        }

        private static Uri ConnectionUri(string route, string conversationId)
        {
            var settings = new ConnectionSettings
            {
                EnvironmentId = "11111111-1111-1111-1111-111111111111",
                SchemaName = "test",
                CdsBotId = "test",
                CopilotAgentType = route == "prebuilt" ? AgentType.Prebuilt : AgentType.Published
            };
            if (route == "direct" || route.EndsWith("-direct", StringComparison.Ordinal))
            {
                settings.DirectConnectUrl = DirectRoot + "/conversations?api-version=old";
            }
            return route.StartsWith("orchestrated", StringComparison.Ordinal)
                ? PowerPlatformEnvironment.GetOrchestratedConnectionUrl(settings, conversationId)
                : PowerPlatformEnvironment.GetCopilotStudioConnectionUrl(settings, conversationId,
                    createSubscribeLink: route.StartsWith("subscribe", StringComparison.Ordinal));
        }
    }
}
