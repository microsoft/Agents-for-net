# Configuration contract adapter

This internal .NET tool is a first slice of [#1026](https://github.com/microsoft/Agents-for-net/issues/1026).
It exercises connection and route configuration using the ASP.NET Core JSON configuration provider,
`ConfigurationConnections`, and the default MSAL provider. It does not acquire tokens, load
fixture-supplied providers, or change SDK defaults, public APIs, or CI.

Use reviewed, synthetic fixture documents from a local checkout of the [central contract](https://github.com/microsoft/Agents/tree/main/schema).
Validate the document against the central schema separately. A schema-valid fixture may still
fail SDK validation, for example if a route points to an undefined connection or the default MSAL
provider requires fields omitted from the fixture. The adapter does not validate unrelated
configuration sections or define the future shared adapter protocol.

```text
dotnet build eng/ConfigurationContractAdapter
dotnet run --no-build --project eng/ConfigurationContractAdapter -- <fixture.json>
dotnet run --no-build --project eng/ConfigurationContractAdapter -- <fixture.json> <service-url> <expected-connection> [<audience>]
dotnet test src/tests/Microsoft.Agents.ConfigurationContractAdapter.Tests
```

The optional probe checks which SDK connection is selected for the supplied service URL and
audience. The tool writes one JSON result with a boolean `valid`, a diagnostic `code`, and a
fixed `path`. It exits with 0 on success and 1 on failure. Paths may contain a literal `*`;
they never include fixture keys, values, exception text, or file names.
