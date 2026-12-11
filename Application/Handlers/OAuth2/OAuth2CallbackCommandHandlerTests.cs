// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Pins who gets a Klacks session from an OAuth2/OIDC callback: only an existing local account with the same e-mail
/// address that is neither deactivated nor locked out, and only when the provider does not report the address as
/// unverified. A missing email_verified claim is accepted (Synology SSO and other OAuth2-only providers send none),
/// except for the seeded admin, which is signed in only with a verified address and never while the setup gate
/// refuses its sign-in for this request (own admin not created yet, request not from the machine itself).
/// Every refusal carries the same message, so the answer does not tell which condition failed, and issues no session.
/// </summary>

using Klacks.Api.Application.Commands.OAuth2;
using Klacks.Api.Application.DTOs.OAuth2;
using Klacks.Api.Application.DTOs.Registrations;
using Klacks.Api.Application.Exceptions;
using Klacks.Api.Application.Handlers.OAuth2;
using Klacks.Api.Domain.Constants;
using Klacks.Api.Domain.Models.Authentification;
using Klacks.Api.Domain.Services.Accounts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Klacks.UnitTest.Application.Handlers.OAuth2;

[TestFixture]
public class OAuth2CallbackCommandHandlerTests
{
    private const string Code = "authorization-code";
    private const string RedirectUri = "https://klacks.example/oauth2/callback";
    private const string ProviderAccessToken = "provider-access-token";
    private const string Email = "mari.tamm@example.com";
    private const string SessionToken = "klacks-session-token";
    private const string RefusalMessage = "This identity is not permitted to sign in.";

    private static readonly Guid ProviderId = Guid.NewGuid();
    private static readonly string State = $"{ProviderId}_nonce";

    private IIdentityProviderRepository _providerRepository = null!;
    private IOAuth2Service _oauth2Service = null!;
    private IOAuth2StateStore _stateStore = null!;
    private IAccountAuthenticationService _authService = null!;
    private UserManager<AppUser> _userManager = null!;
    private IUserManagementService _userManagementService = null!;
    private IAdminSetupGateService _gateService = null!;
    private IdentityProvider _provider = null!;
    private AppUser _account = null!;
    private OAuth2CallbackCommandHandler _sut = null!;

    [SetUp]
    public void SetUp()
    {
        _providerRepository = Substitute.For<IIdentityProviderRepository>();
        _oauth2Service = Substitute.For<IOAuth2Service>();
        _stateStore = Substitute.For<IOAuth2StateStore>();
        _authService = Substitute.For<IAccountAuthenticationService>();
        _userManager = Substitute.For<UserManager<AppUser>>(
            Substitute.For<IUserStore<AppUser>>(), null, null, null, null, null, null, null, null);
        _userManagementService = Substitute.For<IUserManagementService>();
        _gateService = Substitute.For<IAdminSetupGateService>();

        var environment = Substitute.For<IWebHostEnvironment>();
        environment.EnvironmentName.Returns(Environments.Production);

        _provider = new IdentityProvider { Id = ProviderId, Name = "Company SSO" };
        _account = new AppUser { Id = Guid.NewGuid().ToString(), Email = Email, UserName = "mtamm" };

        _stateStore.ValidateAndConsumeAsync(State, CancellationToken.None).Returns(true);
        _providerRepository.Get(ProviderId).Returns(_provider);
        _oauth2Service.ExchangeCodeForTokenAsync(_provider, Code, RedirectUri)
            .Returns(new OAuth2TokenResponse { AccessToken = ProviderAccessToken });
        _userManager.FindByEmailAsync(Email).Returns(_account);
        _userManagementService.IsAccountBlockedAsync(_account).Returns(false);
        _authService.GenerateAuthenticationAsync(_account).Returns(new AuthenticatedResult
        {
            Success = true,
            Token = SessionToken,
            Id = _account.Id,
            Permissions = [],
        });

        _sut = new OAuth2CallbackCommandHandler(
            _providerRepository,
            _oauth2Service,
            _stateStore,
            _authService,
            _userManager,
            Substitute.For<IUsernameGeneratorService>(),
            _userManagementService,
            _gateService,
            NullLogger<OAuth2CallbackCommandHandler>.Instance,
            environment);
    }

    [TearDown]
    public void TearDown() => _userManager.Dispose();

    private void ProviderReports(bool? emailVerified, string? email = Email) =>
        _oauth2Service.GetUserInfoAsync(_provider, ProviderAccessToken)
            .Returns(new OAuth2UserInfo { Id = "subject-1", Email = email, EmailVerified = emailVerified });

    private Task<TokenResource> Callback(bool isLocalRequest = false) =>
        _sut.Handle(
            new OAuth2CallbackCommand(
                new OAuth2CallbackRequest { Code = Code, State = State, RedirectUri = RedirectUri }, isLocalRequest),
            CancellationToken.None);

    private async Task AssertNoSessionIssued() =>
        await _authService.DidNotReceiveWithAnyArgs().GenerateAuthenticationAsync(default!);

    [TestCase(null)]
    [TestCase(true)]
    public async Task ActiveAccount_WithVerifiedOrUnreportedEmail_GetsASession(bool? emailVerified)
    {
        ProviderReports(emailVerified);

        var result = await Callback();

        result.Success.ShouldBeTrue();
        result.Token.ShouldBe(SessionToken);
        await _authService.Received(1).GenerateAuthenticationAsync(_account);
    }

    [Test]
    public async Task BlockedAccount_IsRefusedWithoutASession()
    {
        ProviderReports(emailVerified: true);
        _userManagementService.IsAccountBlockedAsync(_account).Returns(true);

        var ex = await Should.ThrowAsync<UnauthorizedException>(async () => await Callback());

        ex.Message.ShouldBe(RefusalMessage);
        await AssertNoSessionIssued();
    }

    [Test]
    public async Task BlockedAccount_WithoutEmailVerifiedClaim_IsRefusedAsWell()
    {
        ProviderReports(emailVerified: null);
        _userManagementService.IsAccountBlockedAsync(_account).Returns(true);

        await Should.ThrowAsync<UnauthorizedException>(async () => await Callback());

        await AssertNoSessionIssued();
    }

    [Test]
    public async Task UnverifiedEmail_IsRefusedBeforeAnyAccountIsLookedUp()
    {
        ProviderReports(emailVerified: false);

        var ex = await Should.ThrowAsync<UnauthorizedException>(async () => await Callback());

        ex.Message.ShouldBe(RefusalMessage);
        await _userManager.DidNotReceiveWithAnyArgs().FindByEmailAsync(default!);
        await AssertNoSessionIssued();
    }

    [Test]
    public async Task SeedAdmin_WithoutEmailVerifiedClaim_IsRefusedWithoutASession()
    {
        _account.Id = SystemAccounts.SeedAdminUserId;
        ProviderReports(emailVerified: null);

        var ex = await Should.ThrowAsync<UnauthorizedException>(async () => await Callback());

        ex.Message.ShouldBe(RefusalMessage);
        await AssertNoSessionIssued();
    }

    [TestCase(true)]
    [TestCase(null)]
    public async Task SeedAdmin_WhileItsSignInIsRefused_GetsNoSessionWhateverTheProviderReports(bool? emailVerified)
    {
        _account.Id = SystemAccounts.SeedAdminUserId;
        _gateService.IsSeedAdminSignInRefusedAsync(Email, false).Returns(true);
        ProviderReports(emailVerified);

        var ex = await Should.ThrowAsync<UnauthorizedException>(async () => await Callback());

        ex.Message.ShouldBe(RefusalMessage);
        await AssertNoSessionIssued();
    }

    [Test]
    public async Task SeedAdmin_FromTheMachineItself_IsAskedAsLocalAndGetsASession()
    {
        _account.Id = SystemAccounts.SeedAdminUserId;
        _gateService.IsSeedAdminSignInRefusedAsync(Email, false).Returns(true);
        ProviderReports(emailVerified: true);

        var result = await Callback(isLocalRequest: true);

        result.Success.ShouldBeTrue();
        await _gateService.Received(1).IsSeedAdminSignInRefusedAsync(Email, true);
        await _gateService.DidNotReceive().IsSeedAdminSignInRefusedAsync(Email, false);
    }

    [Test]
    public async Task SeedAdmin_WithVerifiedEmail_GetsASession()
    {
        _account.Id = SystemAccounts.SeedAdminUserId;
        ProviderReports(emailVerified: true);

        var result = await Callback();

        result.Success.ShouldBeTrue();
        await _authService.Received(1).GenerateAuthenticationAsync(_account);
    }

    [Test]
    public async Task UnknownAccount_GetsTheSameAnswerAsABlockedOne()
    {
        const string unknownEmail = "nobody@example.com";
        ProviderReports(emailVerified: true, email: unknownEmail);
        _userManager.FindByEmailAsync(unknownEmail).Returns((AppUser?)null);

        var ex = await Should.ThrowAsync<UnauthorizedException>(async () => await Callback());

        ex.Message.ShouldBe(RefusalMessage);
        await AssertNoSessionIssued();
    }

    [Test]
    public async Task MissingEmail_IsRefused()
    {
        ProviderReports(emailVerified: true, email: null);

        var ex = await Should.ThrowAsync<UnauthorizedException>(async () => await Callback());

        ex.Message.ShouldBe(RefusalMessage);
        await AssertNoSessionIssued();
    }
}
