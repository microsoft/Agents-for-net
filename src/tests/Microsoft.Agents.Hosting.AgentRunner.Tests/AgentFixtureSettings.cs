// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;

namespace Microsoft.Agents.Hosting.AgentRunner.Tests;

internal sealed class AgentFixtureSettings : IDisposable
{
    private readonly Dictionary<string, byte[]?> _settings = [];

    internal AgentFixtureSettings()
    {
        DirectoryPath = Path.GetDirectoryName(AgentAssemblyLoaderTests.FixturePath)!;
        foreach (var name in new[] { "appsettings.json", "appsettings.Production.json" })
        {
            var path = Path.Combine(DirectoryPath, name);
            _settings[path] = File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
    }

    internal string DirectoryPath { get; }

    internal string AssemblyPath => Path.Combine(DirectoryPath, "Agent.dll");

    public void Dispose()
    {
        foreach (var (path, contents) in _settings)
        {
            if (contents is null)
            {
                File.Delete(path);
            }
            else
            {
                File.WriteAllBytes(path, contents);
            }
        }
    }
}
