// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Microsoft.Agents.ConfigurationContractAdapter;

internal sealed record RouteProbe(string ServiceUrl, string ExpectedConnection, string? Audience = null);
