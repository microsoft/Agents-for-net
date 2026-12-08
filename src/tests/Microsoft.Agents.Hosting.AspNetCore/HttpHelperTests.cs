// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.Agents.Core.Models;
using Microsoft.AspNetCore.Http;

namespace Microsoft.Agents.Hosting.AspNetCore.Tests
{
    public class HttpHelperTests
    {
        [Fact]
        public void GetClaimsIdentity_DoesNotTrustBearerClaimsWithoutAuthentication()
        {
            var context = new DefaultHttpContext();
            var token = new JwtSecurityToken(claims: [new Claim("aud", "attacker-selected-app")]);
            context.Request.Headers.Authorization = $"Bearer {new JwtSecurityTokenHandler().WriteToken(token)}";

            var identity = HttpHelper.GetClaimsIdentity(context.Request);

            Assert.False(identity.IsAuthenticated);
            Assert.Empty(identity.Claims);
        }

        [Fact]
        public void GetClaimsIdentity_DoesNotParseMalformedBearerToken()
        {
            var context = new DefaultHttpContext();
            context.Request.Headers.Authorization = "Bearer not-a-token";

            var identity = HttpHelper.GetClaimsIdentity(context.Request);

            Assert.False(identity.IsAuthenticated);
            Assert.Empty(identity.Claims);
        }

        [Fact]
        public async Task WriteResponseAsync_ShouldThrowWithNullResponse()
        {
            var response = new InvokeResponse();

            await Assert.ThrowsAsync<ArgumentNullException>(() => HttpHelper.WriteResponseAsync(null, response));
        }

        [Fact]
        public async Task WriteResponseAsync_ShouldSetStatus200OK()
        {
            var context = new DefaultHttpContext();
            await HttpHelper.WriteResponseAsync(context.Response, null);

            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        }
    }
}
