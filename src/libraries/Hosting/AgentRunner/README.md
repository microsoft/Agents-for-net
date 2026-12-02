# Microsoft.Agents.Hosting.AgentRunner

## About

Provides the `agent-runner` .NET tool for hosting existing Microsoft 365 Agents SDK
applications on managed container platforms. Invokes shared
`Program.RegisterServices(WebApplicationBuilder)` registration instead of the application's
normal entry point, allowing the runner to own the HTTP pipeline, Production environment,
and authentication policy. Requires the .NET 10 ASP.NET Core runtime.

Exposes an authenticated `/api/messages` endpoint on the loopback address and requested
port, overriding conflicting Kestrel listeners. Loads optional `appsettings.json` followed
by `appsettings.Production.json`, with environment variables taking precedence.

Resolves published agent dependencies, including configuration-loaded connection and
user-authorization providers, for the host lifetime. Shares `Microsoft.Agents.*`,
`Microsoft.AspNetCore.*`, `Microsoft.Extensions.*`, `Microsoft.IdentityModel.*`,
`System.IdentityModel.Tokens.Jwt`, `Azure.Core`, `System.Text.Json`, and
`Microsoft.Identity.Client` contracts with the host. Agent dependencies must be compatible
with the runner's SDK release. Dependency isolation is not a security sandbox; customer
code executes with host privileges.

## Resources

- [Microsoft 365 Agents SDK documentation](https://learn.microsoft.com/microsoft-365/agents-sdk/)
- [Releases](https://github.com/microsoft/Agents-for-net/releases)
