// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Pins the HTTP gate of the KLARA payroll connector: the controller carries [Authorize] with the pinned JWT scheme and
/// the KLARA policy, is blocked on the playground, and no action overrides that with [AllowAnonymous]. The policy is
/// evaluated for a planner (no role), a supervisor and an admin: only the admin holds CanSendPayrollToKlara, so the
/// others get 403 (a failed policy on an authenticated JWT user is a Forbid, never a 401). The API key is held only in
/// the encrypted, server-only settings lists.
/// </summary>

using System.Reflection;
using System.Security.Claims;
using Klacks.Api.Domain.Constants;
using Klacks.Api.Domain.Services.Settings;
using Klacks.Api.Presentation.Controllers.UserBackend.Exports;
using Klacks.Api.Presentation.Extensions;
using Klacks.Api.Presentation.Filters;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.DependencyInjection;
using SettingKeys = Klacks.Api.Application.Constants.Settings;

namespace Klacks.UnitTest.Controllers;

[TestFixture]
public class KlaraConnectorEndpointGuardTests
{
    private const string TestAuthenticationType = "Test";

    [Test]
    public void Controller_RequiresTheKlaraPolicyWithThePinnedJwtScheme_AndIsBlockedOnPlayground()
    {
        var authorize = typeof(KlaraConnectorController).GetCustomAttribute<AuthorizeAttribute>(inherit: false);

        authorize.ShouldNotBeNull();
        authorize.Policy.ShouldBe(AuthorizationPolicies.RequireKlaraPayrollConnector);
        authorize.AuthenticationSchemes.ShouldBe(JwtBearerDefaults.AuthenticationScheme);
        typeof(KlaraConnectorController).GetCustomAttribute<BlockedOnPlaygroundAttribute>().ShouldNotBeNull();
    }

    [Test]
    public void NoAction_IsAnonymous()
    {
        var actions = typeof(KlaraConnectorController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttributes().Any(a => a is HttpMethodAttribute))
            .ToList();

        actions.Count.ShouldBe(9);
        actions.ShouldAllBe(m => m.GetCustomAttribute<AllowAnonymousAttribute>() == null);
    }

    [Test]
    public void ThePermission_IsAdminOnly()
    {
        Permissions.GetPermissionsForRole(Roles.Admin).ShouldContain(Permissions.CanSendPayrollToKlara);
        Permissions.GetPermissionsForRole(Roles.Authorised).ShouldNotContain(Permissions.CanSendPayrollToKlara);
        Permissions.PlannerFloor.ShouldNotContain(Permissions.CanSendPayrollToKlara);
    }

    [TestCase(null, false)]
    [TestCase(Roles.Authorised, false)]
    [TestCase(Roles.Admin, true)]
    public async Task Policy_GrantsOnlyTheAdmin(string? role, bool expected)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddAuthorization(options => options.AddKlacksPolicies())
            .BuildServiceProvider();
        var authorization = services.GetRequiredService<IAuthorizationService>();
        var claims = role == null ? Array.Empty<Claim>() : new[] { new Claim(ClaimTypes.Role, role) };
        var user = new ClaimsPrincipal(new ClaimsIdentity(claims, TestAuthenticationType));

        var result = await authorization.AuthorizeAsync(user, AuthorizationPolicies.RequireKlaraPayrollConnector);

        result.Succeeded.ShouldBe(expected);
    }

    [Test]
    public void TheApiKey_IsEncryptedAndServerOnly()
    {
        var service = new SettingsEncryptionService(
            Substitute.For<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
            Substitute.For<Microsoft.Extensions.Logging.ILogger<SettingsEncryptionService>>());

        service.IsSensitiveSettingType(SettingKeys.KLARA_API_KEY).ShouldBeTrue();
        service.IsServerOnlySettingType(SettingKeys.KLARA_API_KEY).ShouldBeTrue();
    }
}
