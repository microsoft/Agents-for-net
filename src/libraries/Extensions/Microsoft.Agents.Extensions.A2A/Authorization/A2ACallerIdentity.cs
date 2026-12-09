// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.Agents.Extensions.A2A.Authorization;

internal static class A2ACallerIdentity
{
    internal static string GetId(ClaimsIdentity identity)
    {
        if (identity?.IsAuthenticated != true)
        {
            return null;
        }

        var subject = identity.FindFirst("oid")
            ?? identity.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")
            ?? identity.FindFirst("sub")
            ?? identity.FindFirst(ClaimTypes.NameIdentifier);
        var application = identity.FindFirst("azp") ?? identity.FindFirst("appid");
        var delegated = identity.HasClaim(claim =>
            claim.Type is "scp" or "scope" or "http://schemas.microsoft.com/identity/claims/scope"
            || (claim.Type == "idtyp" && string.Equals(claim.Value, "user", StringComparison.OrdinalIgnoreCase)));
        if (subject == null && !delegated
            && identity.HasClaim("idtyp", "app"))
        {
            subject = application;
        }
        if (string.IsNullOrEmpty(subject?.Value))
        {
            return null;
        }

        var issuer = identity.FindFirst("iss")?.Value ?? subject.Issuer;
        var tenant = identity.FindFirst("tid")?.Value
            ?? identity.FindFirst("http://schemas.microsoft.com/identity/claims/tenantid")?.Value;
        var values = new[]
        {
            identity.AuthenticationType, issuer, tenant ?? string.Empty,
            subject.Type is "oid" or "http://schemas.microsoft.com/identity/claims/objectidentifier" ? "object" : "subject",
            subject.Value, application?.Value ?? string.Empty,
        };
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join("|", values.Select(Uri.EscapeDataString)))));
    }
}
