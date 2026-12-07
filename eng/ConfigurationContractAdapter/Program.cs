// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Microsoft.Agents.ConfigurationContractAdapter;

// Limit route probes in this standalone process without changing SDK regex behavior.
AppDomain.CurrentDomain.SetData("REGEX_DEFAULT_MATCH_TIMEOUT", TimeSpan.FromSeconds(2));

CheckResult result;
if (args.Length is not (1 or 3 or 4))
{
    result = CheckResult.Fail("invalid_arguments", "/");
}
else
{
    try
    {
        using var fixture = File.OpenRead(args[0]);
        var probe = args.Length < 3 ? null : new RouteProbe(args[1], args[2], args.Length == 4 ? args[3] : null);
        result = ConfigurationFixture.Check(fixture, probe);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
    {
        result = CheckResult.Fail("unreadable_fixture", "/");
    }
    catch (Exception)
    {
        // An unexpected provider or configuration failure can contain supplied values.
        result = CheckResult.Fail("adapter_failed", "/");
    }
}

Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
return result.Valid ? 0 : 1;
