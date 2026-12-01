// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Claims;
using System.Text.Encodings.Web;
using Klacks.Api.Application.Interfaces.OAuth;
using Klacks.Api.Domain.Constants;
using Klacks.Api.Domain.Models.Authentification;
using Klacks.Api.Domain.Security;
using Klacks.Api.Infrastructure.Authentication;
using Klacks.UnitTest.TestHelpers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Klacks.UnitTest.Authentification;

[TestFixture]
public class PatAuthenticationHandlerTests
{
    private const string InvalidTokenMessage = "Invalid or expired personal access token.";
    private const string BearerPrefix = "Bearer ";
    private const string ForeignJwtHeader = "Bearer eyJhbGciOiJIUzI1NiJ9.payload.signature";
    private const string BasicAuthHeader = "Basic dXNlcjpwYXNz";
    private const string TestUserId = "7e6f0a44-1111-2222-3333-444455556666";
    private const string TestUserName = "jane.doe";
    private const string TestUserEmail = "jane.doe@example.com";
    private const string TestFirstName = "Jane";
    private const string TestLastName = "Doe";
    private const string TestTokenName = "ci-token";
    private const string AdminRole = "Admin";
    private const string PlannerRoleName = "Planner";

    private IPersonalAccessTokenRepository _repository = null!;
    private UserManager<AppUser> _userManager = null!;

    [SetUp]
    public void SetUp()
    {
        _repository = Substitute.For<IPersonalAccessTokenRepository>();
        _userManager = CreateUserManager();
    }

    [TearDown]
    public void TearDown()
    {
        _userManager.Dispose();
    }

    [Test]
    public async Task AuthenticateAsync_WithoutAuthorizationHeader_ReturnsNoResult()
    {
        var result = await AuthenticateAsync(null);

        result.None.ShouldBeTrue();
    }

    [Test]
    public async Task AuthenticateAsync_BearerTokenWithoutPatPrefix_ReturnsNoResult()
    {
        var result = await AuthenticateAsync(ForeignJwtHeader);

        result.None.ShouldBeTrue();
        await _repository.DidNotReceive().GetByHashAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AuthenticateAsync_NonBearerScheme_ReturnsNoResult()
    {
        var result = await AuthenticateAsync(BasicAuthHeader);

        result.None.ShouldBeTrue();
    }

    [Test]
    public async Task AuthenticateAsync_UnknownPatToken_Fails()
    {
        var (plaintext, _, _) = PatTokenGenerator.Generate();

        var result = await AuthenticateAsync(BearerPrefix + plaintext);

        result.Succeeded.ShouldBeFalse();
        result.None.ShouldBeFalse();
        result.Failure.ShouldNotBeNull();
        result.Failure!.Message.ShouldBe(InvalidTokenMessage);
    }

    [Test]
    public async Task AuthenticateAsync_ExpiredPatToken_Fails()
    {
        var (plaintext, _) = SetupStoredToken(DateTime.UtcNow.AddMinutes(-5), null);
        SetupUser();

        var result = await AuthenticateAsync(BearerPrefix + plaintext);

        result.Succeeded.ShouldBeFalse();
        result.Failure.ShouldNotBeNull();
        result.Failure!.Message.ShouldBe(InvalidTokenMessage);
    }

    [Test]
    public async Task AuthenticateAsync_UserNotFound_Fails()
    {
        var (plaintext, _) = SetupStoredToken(DateTime.UtcNow.AddDays(1), null);

        var result = await AuthenticateAsync(BearerPrefix + plaintext);

        result.Succeeded.ShouldBeFalse();
        result.Failure.ShouldNotBeNull();
        result.Failure!.Message.ShouldBe(InvalidTokenMessage);
    }

    [Test]
    public async Task AuthenticateAsync_ValidPatToken_SucceedsWithJwtMirroredClaims()
    {
        var (plaintext, _) = SetupStoredToken(DateTime.UtcNow.AddDays(1), null);
        var user = SetupUser();

        var result = await AuthenticateAsync(BearerPrefix + plaintext);

        result.Succeeded.ShouldBeTrue();
        var principal = result.Ticket!.Principal;
        principal.FindFirst(ClaimTypes.NameIdentifier)!.Value.ShouldBe(user.Id);
        principal.FindFirst(ClaimTypes.Email)!.Value.ShouldBe(TestUserEmail);
        principal.FindFirst(ClaimTypes.Name)!.Value.ShouldBe(TestUserName);
        principal.FindFirst(ClaimTypes.GivenName)!.Value.ShouldBe(TestFirstName);
        principal.FindFirst(ClaimTypes.Surname)!.Value.ShouldBe(TestLastName);
        principal.IsInRole(AdminRole).ShouldBeTrue();
        result.Ticket.AuthenticationScheme.ShouldBe(PatConstants.SchemeName);
    }

    [TestCase(PersonalAccessTokenAccessMode.Read)]
    [TestCase(PersonalAccessTokenAccessMode.Write)]
    public async Task AuthenticateAsync_ValidPatToken_CarriesTokenIdAndAccessModeClaims(PersonalAccessTokenAccessMode accessMode)
    {
        var (plaintext, token) = SetupStoredToken(DateTime.UtcNow.AddDays(1), null);
        token.AccessMode = accessMode;
        SetupUser();

        var result = await AuthenticateAsync(BearerPrefix + plaintext);

        result.Succeeded.ShouldBeTrue();
        var principal = result.Ticket!.Principal;
        principal.FindFirst(PatConstants.TokenIdClaimType)!.Value.ShouldBe(token.Id.ToString());
        principal.FindFirst(PatConstants.AccessModeClaimType)!.Value.ShouldBe(accessMode.ToString());
    }

    [Test]
    public async Task AuthenticateAsync_TokenWithoutExpiry_Succeeds()
    {
        var (plaintext, _) = SetupStoredToken(null, null);
        SetupUser();

        var result = await AuthenticateAsync(BearerPrefix + plaintext);

        result.Succeeded.ShouldBeTrue();
    }

    [Test]
    public async Task AuthenticateAsync_DeactivatedOwner_Fails()
    {
        var (plaintext, _) = SetupStoredToken(DateTime.UtcNow.AddDays(1), null);
        var user = SetupUser();
        user.DeactivatedAt = DateTime.UtcNow.AddHours(-1);

        var result = await AuthenticateAsync(BearerPrefix + plaintext);

        // Without this the deactivation is toothless for exactly the person it targets: they cannot
        // sign in any more, but their personal access tokens keep working indefinitely.
        result.Succeeded.ShouldBeFalse();
        result.None.ShouldBeFalse();
        result.Failure.ShouldNotBeNull();
        result.Failure!.Message.ShouldBe(InvalidTokenMessage);
    }

    [Test]
    public async Task AuthenticateAsync_DeactivatedOwner_DoesNotTouchLastUsed()
    {
        var (plaintext, _) = SetupStoredToken(DateTime.UtcNow.AddDays(1), null);
        var user = SetupUser();
        user.DeactivatedAt = DateTime.UtcNow;

        await AuthenticateAsync(BearerPrefix + plaintext);

        await _repository.DidNotReceive().UpdateLastUsedAsync(Arg.Any<Guid>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AuthenticateAsync_LockedOutOwner_Fails()
    {
        var (plaintext, _) = SetupStoredToken(DateTime.UtcNow.AddDays(1), null);
        var user = SetupUser();
        _userManager.IsLockedOutAsync(user).Returns(true);

        var result = await AuthenticateAsync(BearerPrefix + plaintext);

        result.Succeeded.ShouldBeFalse();
        result.Failure.ShouldNotBeNull();
        result.Failure!.Message.ShouldBe(InvalidTokenMessage);
    }

    [Test]
    public async Task AuthenticateAsync_ActiveOwner_IsNotAffectedByTheStateCheck()
    {
        var (plaintext, _) = SetupStoredToken(DateTime.UtcNow.AddDays(1), null);
        var user = SetupUser();
        user.DeactivatedAt = null;
        _userManager.IsLockedOutAsync(user).Returns(false);

        var result = await AuthenticateAsync(BearerPrefix + plaintext);

        result.Succeeded.ShouldBeTrue();
    }

    [Test]
    public async Task AuthenticateAsync_NeverUsedToken_UpdatesLastUsed()
    {
        var (plaintext, token) = SetupStoredToken(DateTime.UtcNow.AddDays(1), null);
        SetupUser();

        await AuthenticateAsync(BearerPrefix + plaintext);

        await _repository.Received(1).UpdateLastUsedAsync(token.Id, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AuthenticateAsync_RecentlyUsedToken_SkipsLastUsedUpdate()
    {
        var recentlyUsed = DateTime.UtcNow - (PatConstants.LastUsedUpdateInterval / 2);
        var (plaintext, _) = SetupStoredToken(DateTime.UtcNow.AddDays(1), recentlyUsed);
        SetupUser();

        await AuthenticateAsync(BearerPrefix + plaintext);

        await _repository.DidNotReceive().UpdateLastUsedAsync(Arg.Any<Guid>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AuthenticateAsync_StaleLastUsedToken_UpdatesLastUsed()
    {
        var staleUsed = DateTime.UtcNow - PatConstants.LastUsedUpdateInterval - TimeSpan.FromMinutes(1);
        var (plaintext, token) = SetupStoredToken(DateTime.UtcNow.AddDays(1), staleUsed);
        SetupUser();

        await AuthenticateAsync(BearerPrefix + plaintext);

        await _repository.Received(1).UpdateLastUsedAsync(token.Id, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AuthenticateAsync_OwnerWithoutTokenPermission_Fails()
    {
        var (plaintext, _) = SetupStoredToken(DateTime.UtcNow.AddDays(1), null);
        SetupUser(PlannerRoleName);

        var result = await AuthenticateAsync(BearerPrefix + plaintext);

        result.Succeeded.ShouldBeFalse();
        result.Failure!.Message.ShouldBe(InvalidTokenMessage);
        await _repository.DidNotReceive().UpdateLastUsedAsync(Arg.Any<Guid>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AuthenticateAsync_SupervisorOwner_FailsBecauseTokensAreAdminOnly()
    {
        var (plaintext, _) = SetupStoredToken(DateTime.UtcNow.AddDays(1), null);
        SetupUser(Roles.Authorised);

        var result = await AuthenticateAsync(BearerPrefix + plaintext);

        result.Succeeded.ShouldBeFalse();
        result.Failure!.Message.ShouldBe(InvalidTokenMessage);
        await _repository.DidNotReceive().UpdateLastUsedAsync(Arg.Any<Guid>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AuthenticateAsync_AdminOwner_Succeeds()
    {
        var (plaintext, _) = SetupStoredToken(DateTime.UtcNow.AddDays(1), null);
        SetupUser(Roles.Admin);

        var result = await AuthenticateAsync(BearerPrefix + plaintext);

        result.Succeeded.ShouldBeTrue();
    }

    [Test]
    public async Task AuthenticateAsync_OwnerWithoutAnyRole_FailsBecauseThePlannerHasNoTokenRight()
    {
        var (plaintext, _) = SetupStoredToken(DateTime.UtcNow.AddDays(1), null);
        SetupUserWithoutRoles();

        var result = await AuthenticateAsync(BearerPrefix + plaintext);

        result.Succeeded.ShouldBeFalse();
        result.None.ShouldBeFalse();
        result.Failure!.Message.ShouldBe(InvalidTokenMessage);
        await _repository.DidNotReceive().UpdateLastUsedAsync(Arg.Any<Guid>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AuthenticateAsync_OwnerDemotedAfterTheTokenWorked_IsRefusedUntilPromotedBackToAdmin()
    {
        var (plaintext, _) = SetupStoredToken(DateTime.UtcNow.AddDays(1), null);
        var user = SetupUser(Roles.Admin);

        var whileAdmin = await AuthenticateAsync(BearerPrefix + plaintext);
        _userManager.GetRolesAsync(user).Returns(new List<string> { Roles.Authorised });
        var afterDemotion = await AuthenticateAsync(BearerPrefix + plaintext);
        _userManager.GetRolesAsync(user).Returns(new List<string> { Roles.Admin });
        var afterPromotion = await AuthenticateAsync(BearerPrefix + plaintext);

        whileAdmin.Succeeded.ShouldBeTrue();
        afterDemotion.Succeeded.ShouldBeFalse();
        afterDemotion.Failure!.Message.ShouldBe(InvalidTokenMessage);
        afterPromotion.Succeeded.ShouldBeTrue();
        afterPromotion.Ticket!.Principal.IsInRole(Roles.Admin).ShouldBeTrue();
    }

    [Test]
    public async Task AuthenticateAsync_OAuthIssuedTokenOfSupervisorWhileModeTrusted_FailsForTheMissingRight()
    {
        var (plaintext, token) = SetupStoredToken(DateTime.UtcNow.AddDays(1), null);
        token.IsOAuthIssued = true;
        SetupUser(Roles.Authorised);
        var policy = OAuthTrustTestPolicy.WithSetting(SettingKeys.OAuthConnectionsMode, OAuthConnectionModes.Trusted);

        var result = await AuthenticateAsync(BearerPrefix + plaintext, policy);

        result.Succeeded.ShouldBeFalse();
        result.Failure!.Message.ShouldBe(InvalidTokenMessage);
        await _repository.DidNotReceive().UpdateLastUsedAsync(Arg.Any<Guid>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AuthenticateAsync_OAuthIssuedTokenWhileModeOff_Fails()
    {
        var (plaintext, token) = SetupStoredToken(DateTime.UtcNow.AddDays(1), null);
        token.IsOAuthIssued = true;
        SetupUser(Roles.Admin);
        var policy = OAuthTrustTestPolicy.WithSetting(SettingKeys.OAuthConnectionsMode, "off");

        var result = await AuthenticateAsync(BearerPrefix + plaintext, policy);

        result.Succeeded.ShouldBeFalse();
        result.Failure!.Message.ShouldBe(InvalidTokenMessage);
        await _repository.DidNotReceive().UpdateLastUsedAsync(Arg.Any<Guid>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AuthenticateAsync_OAuthIssuedTokenWhileModeTrusted_Succeeds()
    {
        var (plaintext, token) = SetupStoredToken(DateTime.UtcNow.AddDays(1), null);
        token.IsOAuthIssued = true;
        SetupUser(Roles.Admin);

        var result = await AuthenticateAsync(BearerPrefix + plaintext);

        result.Succeeded.ShouldBeTrue();
    }

    [Test]
    public async Task AuthenticateAsync_ManualTokenWhileModeOff_StillSucceeds()
    {
        var (plaintext, _) = SetupStoredToken(DateTime.UtcNow.AddDays(1), null);
        SetupUser(Roles.Admin);
        var policy = OAuthTrustTestPolicy.WithSetting(SettingKeys.OAuthConnectionsMode, "off");

        var result = await AuthenticateAsync(BearerPrefix + plaintext, policy);

        result.Succeeded.ShouldBeTrue();
    }

    private async Task<AuthenticateResult> AuthenticateAsync(string? authorizationHeader, IOAuthRedirectTrustPolicy? oauthPolicy = null)
    {
        var optionsMonitor = Substitute.For<IOptionsMonitor<AuthenticationSchemeOptions>>();
        optionsMonitor.Get(Arg.Any<string>()).Returns(new AuthenticationSchemeOptions());

        var handler = new PatAuthenticationHandler(
            optionsMonitor,
            NullLoggerFactory.Instance,
            UrlEncoder.Default,
            _repository,
            _userManager,
            oauthPolicy ?? OAuthTrustTestPolicy.Create());

        var context = new DefaultHttpContext();
        if (authorizationHeader != null)
        {
            context.Request.Headers.Authorization = authorizationHeader;
        }

        var scheme = new AuthenticationScheme(PatConstants.SchemeName, PatConstants.SchemeName, typeof(PatAuthenticationHandler));
        await handler.InitializeAsync(scheme, context);

        return await handler.AuthenticateAsync();
    }

    private (string Plaintext, PersonalAccessToken Token) SetupStoredToken(DateTime? expiresAt, DateTime? lastUsedAt)
    {
        var (plaintext, tokenHash, tokenPrefix) = PatTokenGenerator.Generate();
        var token = new PersonalAccessToken
        {
            Id = Guid.NewGuid(),
            UserId = TestUserId,
            Name = TestTokenName,
            TokenHash = tokenHash,
            TokenPrefix = tokenPrefix,
            ExpiresAt = expiresAt,
            LastUsedAt = lastUsedAt
        };

        _repository.GetByHashAsync(tokenHash, Arg.Any<CancellationToken>()).Returns(token);

        return (plaintext, token);
    }

    private AppUser SetupUser(params string[] roles)
    {
        var user = new AppUser
        {
            Id = TestUserId,
            UserName = TestUserName,
            Email = TestUserEmail,
            FirstName = TestFirstName,
            LastName = TestLastName
        };

        _userManager.FindByIdAsync(TestUserId).Returns(user);
        _userManager.GetRolesAsync(user).Returns(roles.Length == 0 ? new List<string> { AdminRole } : roles.ToList());

        return user;
    }

    private AppUser SetupUserWithoutRoles()
    {
        var user = SetupUser();
        _userManager.GetRolesAsync(user).Returns(new List<string>());

        return user;
    }

    private static UserManager<AppUser> CreateUserManager()
    {
        var userStore = Substitute.For<IUserStore<AppUser>>();
        var identityOptions = Substitute.For<IOptions<IdentityOptions>>();
        var passwordHasher = Substitute.For<IPasswordHasher<AppUser>>();
        var userValidators = new List<IUserValidator<AppUser>>();
        var passwordValidators = new List<IPasswordValidator<AppUser>>();
        var keyNormalizer = Substitute.For<ILookupNormalizer>();
        var errorDescriber = Substitute.For<IdentityErrorDescriber>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        var logger = Substitute.For<ILogger<UserManager<AppUser>>>();

        return Substitute.For<UserManager<AppUser>>(
            userStore, identityOptions, passwordHasher, userValidators, passwordValidators,
            keyNormalizer, errorDescriber, serviceProvider, logger);
    }
}
