// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Microsoft.Agents.ConfigurationContractAdapter;

internal sealed record CheckResult(bool Valid, string Code, string Path)
{
    internal static CheckResult Success { get; } = new(true, "ok", "/");

    internal static CheckResult Fail(string code, string path) => new(false, code, path);
}
