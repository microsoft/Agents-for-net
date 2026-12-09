// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Extensions.A2A.Authorization;
using System.Collections.Generic;
using System.Security.Claims;

namespace Microsoft.Agents.Extensions.A2A.Tests;

public class A2ACallerIdentityTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("user")]
    [InlineData("app")]
    public void SubjectlessDelegatedIdentity_CannotAcquireAnOwnerKey(string identityType)
    {
        var claims = new List<Claim>
        {
            new("iss", "issuer"), new("tid", "tenant"), new("azp", "application"), new("scp", "read"),
        };
        if (identityType != null)
        {
            claims.Add(new("idtyp", identityType));
        }
        Assert.Null(A2ACallerIdentity.GetId(new ClaimsIdentity(claims, "Bearer")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("user")]
    public void SubjectlessIdentity_WithoutExplicitAppType_FailsClosed(string identityType)
    {
        var claims = new List<Claim> { new("azp", "application"), new("iss", "issuer"), new("tid", "tenant") };
        if (identityType != null)
        {
            claims.Add(new("idtyp", identityType));
        }
        Assert.Null(A2ACallerIdentity.GetId(new ClaimsIdentity(claims, "Bearer")));
    }

    [Fact]
    public void ExplicitAppOnlyIdentity_CanUseApplicationAsSubject()
    {
        var identity = new ClaimsIdentity([
            new Claim("azp", "application"), new Claim("iss", "issuer"),
            new Claim("tid", "tenant"), new Claim("idtyp", "app")], "Bearer");
        Assert.NotNull(A2ACallerIdentity.GetId(identity));
    }
}
