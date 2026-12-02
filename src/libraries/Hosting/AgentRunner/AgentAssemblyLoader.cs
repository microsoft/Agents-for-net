// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Azure.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Identity.Client;

namespace Microsoft.Agents.Hosting.AgentRunner;

internal sealed class AgentAssemblyLoader : IDisposable
{
    private static readonly string[] SharedAssemblyPrefixes =
        ["Microsoft.Agents", "Microsoft.AspNetCore", "Microsoft.Extensions",
         "Microsoft.IdentityModel", "System.IdentityModel.Tokens.Jwt"];
    private static readonly string[] SharedContractAssemblyNames =
        [typeof(TokenCredential).Assembly.GetName().Name!,
         typeof(JsonSerializer).Assembly.GetName().Name!,
         typeof(IApplicationBase).Assembly.GetName().Name!];
    private readonly AgentAssemblyLoadContext _loadContext;

    private AgentAssemblyLoader(string assemblyPath)
    {
        _loadContext = new AgentAssemblyLoadContext(assemblyPath);
        AssemblyLoadContext.Default.Resolving += ResolveFromDefault;
    }

    internal static AgentAssemblyLoader LoadAndRegister(WebApplicationBuilder builder, string agentAssemblyPath)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentAssemblyPath);

        if (!File.Exists(agentAssemblyPath))
        {
            throw new FileNotFoundException($"Agent assembly not found: {agentAssemblyPath}", agentAssemblyPath);
        }

        var path = Path.GetFullPath(agentAssemblyPath);
        var loader = new AgentAssemblyLoader(path);
        try
        {
            var assembly = loader._loadContext.LoadFromAssemblyPath(path);
            var programType = assembly.GetType("Program")
                ?? throw new InvalidOperationException(
                    $"Assembly '{agentAssemblyPath}' does not define a global-namespace 'Program' type.");
            var registerServices = programType.GetMethod(
                "RegisterServices", BindingFlags.Static | BindingFlags.Public, null,
                [typeof(WebApplicationBuilder)], null);
            if (registerServices is null || registerServices.ReturnType != typeof(void) ||
                registerServices.ContainsGenericParameters)
            {
                throw new InvalidOperationException(
                    $"Type 'Program' in assembly '{agentAssemblyPath}' must define public static void RegisterServices(WebApplicationBuilder).");
            }

            registerServices.Invoke(null, [builder]);
            return loader;
        }
        catch
        {
            loader.Dispose();
            throw;
        }
    }

    public void Dispose() => AssemblyLoadContext.Default.Resolving -= ResolveFromDefault;

    private Assembly? ResolveFromDefault(AssemblyLoadContext context, AssemblyName assemblyName) =>
        Array.IndexOf(SharedContractAssemblyNames, assemblyName.Name) >= 0
            ? null
            : _loadContext.LoadDependency(assemblyName);

    private sealed class AgentAssemblyLoadContext(string assemblyPath) : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver = new(assemblyPath);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (Array.IndexOf(SharedContractAssemblyNames, assemblyName.Name) >= 0)
            {
                try
                {
                    var assembly = Default.LoadFromAssemblyName(assemblyName);
                    if (assemblyName.Version is { } requiredVersion &&
                        assembly.GetName().Version is { } availableVersion && availableVersion < requiredVersion)
                    {
                        throw new FileLoadException($"The runner provides '{assembly.FullName}'.", assemblyName.FullName);
                    }

                    return assembly;
                }
                catch (Exception exception) when (exception is FileNotFoundException or FileLoadException)
                {
                    throw new FileLoadException(
                        $"Agent shared contract dependency '{assemblyName}' must be supplied by the runner. " +
                        "Publish the agent with dependencies compatible with the runner's SDK release.",
                        assemblyName.FullName, exception);
                }
            }

            foreach (var prefix in SharedAssemblyPrefixes)
            {
                if (assemblyName.Name == prefix ||
                    assemblyName.Name?.StartsWith(prefix + ".", StringComparison.Ordinal) == true)
                {
                    try
                    {
                        return Default.LoadFromAssemblyName(assemblyName);
                    }
                    catch (FileNotFoundException)
                    {
                        // Customer bundles may carry SDK extensions absent from the runner.
                        break;
                    }
                }
            }

            return LoadDependency(assemblyName);
        }

        internal Assembly? LoadDependency(AssemblyName assemblyName)
        {
            var path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path is null ? null : LoadFromAssemblyPath(path);
        }

        protected override nint LoadUnmanagedDll(string unmanagedDllName)
        {
            var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return path is null ? nint.Zero : LoadUnmanagedDllFromPath(path);
        }
    }
}
