// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Pins the way out for an installation on which the seeded admin already signed in (rehashed password) but no own
/// admin exists: with a configured setup code the anonymous first start stays available from outside, so the operator
/// can still create the own admin with the code. The real AdminSetupGateService is wired into the real status and
/// completion handlers; only the user store, the transaction and the role lock are substitutes.
/// Covered: right code creates the own admin, deactivates the seeded admin and leaves gate and first start closed;
/// wrong or missing code gets the uniform conflict and writes nothing; without a configured code nothing is reachable
/// from outside; a second administrator closes the path; a fresh installation behaves as before; the status reports
/// the code form and that the installation is in use, so the app keeps the sign-in page as entry page. Also pinned:
/// with a configured code a request straight from the machine itself needs the code too, and without a configured
/// code the first start stays closed for it once the password changed (the office PC installation configures no
/// code). Completion removes the refresh tokens and personal access tokens of the seeded admin.
/// </summary>

using Klacks.Api.Application.Commands.Accounts;
using Klacks.Api.Application.Constants;
using Klacks.Api.Application.DTOs.Registrations;
using Klacks.Api.Application.DTOs.Setup;
using Klacks.Api.Application.Exceptions;
using Klacks.Api.Application.Handlers.Accounts;
using Klacks.Api.Application.Mappers;
using Klacks.Api.Application.Queries.Accounts;
using Klacks.Api.Application.Services.Authentication;
using Klacks.Api.Domain.Constants;
using Klacks.Api.Domain.Models.Authentification;
using Klacks.Api.Domain.Services.Accounts;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Klacks.UnitTest.Services.Authentication;

[TestFixture]
public class FirstStartWithSetupCodeAfterSeedSignInTests
{
    private const string ConfiguredCode = "ABCD-EFGH-JK23";
    private const string TypedCode = "abcd efgh jk23";
    private const string WrongCode = "ABCD-EFGH-JK24";
    private const string ShortCode = "QWRT-5678";
    private const string RehashedPasswordHash = "AQAAAAIAAYagAAAAEOtherHashAfterChangeOrRehash==";
    private const string NewAdminPassword = "Password1!";
    private const string GeneratedUserName = "oowner";
    private const string SeedEmail = "admin@test.com";
    private const int SeedAdminOnly = 1;
    private const int SeedAdminAndOneMore = 2;

    private static readonly DateTime DeactivationTime = new(2026, 12, 11, 8, 0, 0, DateTimeKind.Utc);

    private IUserManagementService _userManagement = null!;
    private IHostEnvironment _environment = null!;
    private IRefreshTokenService _refreshTokenService = null!;
    private IPersonalAccessTokenRepository _personalAccessTokenRepository = null!;
    private Dictionary<string, string?> _configuration = null!;
    private AppUser _seed = null!;

    [SetUp]
    public void SetUp()
    {
        _environment = Substitute.For<IHostEnvironment>();
        _environment.EnvironmentName.Returns(Environments.Production);
        _configuration = new Dictionary<string, string?>();
        _refreshTokenService = Substitute.For<IRefreshTokenService>();
        _personalAccessTokenRepository = Substitute.For<IPersonalAccessTokenRepository>();
        _seed = new AppUser { Id = SystemAccounts.SeedAdminUserId, PasswordHash = RehashedPasswordHash };

        _userManagement = Substitute.For<IUserManagementService>();
        _userManagement.FindUserByIdNoTrackingAsync(SystemAccounts.SeedAdminUserId).Returns(_seed);
        _userManagement.FindUserByIdAsync(SystemAccounts.SeedAdminUserId).Returns(_seed);
        _userManagement.FindUserByEmailAsync(SeedEmail).Returns(_seed);
        _userManagement.GetUserRolesAsync(_seed).Returns(new List<string> { Roles.Admin });
        _userManagement.CountActiveAdministratorsAsync().Returns(SeedAdminOnly);
        _userManagement.RegisterUserAsync(Arg.Any<AppUser>(), Arg.Any<string>())
            .Returns((true, (IdentityResult?)IdentityResult.Success));
        _userManagement.ChangeUserRoleAsync(Arg.Any<string>(), Roles.Admin, true)
            .Returns((true, string.Empty));
        _userManagement.DeactivateUserAsync(Guid.Parse(SystemAccounts.SeedAdminUserId), Arg.Any<string>())
            .Returns(_ =>
            {
                _seed.DeactivatedAt = DeactivationTime;
                return (true, string.Empty);
            });
    }

    private AdminSetupGateService CreateGate() =>
        new(_userManagement, new ConfigurationBuilder().AddInMemoryCollection(_configuration).Build(), _environment);

    private CompleteOwnAdminSetupCommandHandler CreateCompletion(AdminSetupGateService gate)
    {
        var unitOfWork = Substitute.For<IUnitOfWork>();
        unitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<Task<bool>>>())
            .Returns(ci => ci.ArgAt<Func<Task<bool>>>(0)());
        var usernameGenerator = Substitute.For<IUsernameGeneratorService>();
        usernameGenerator.GenerateUniqueUsernameAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(GeneratedUserName);

        return new CompleteOwnAdminSetupCommandHandler(
            gate,
            _userManagement,
            Substitute.For<IAdministratorRoleLock>(),
            usernameGenerator,
            new AuthMapper(),
            unitOfWork,
            _refreshTokenService,
            _personalAccessTokenRepository,
            Substitute.For<Microsoft.Extensions.Logging.ILogger<CompleteOwnAdminSetupCommandHandler>>());
    }

    private static CompleteOwnAdminSetupCommand FirstStart(string? typedCode, bool isLocalRequest = false) =>
        new(
            new RegistrationResource
            {
                Email = "office-owner@example.com",
                FirstName = "Office",
                LastName = "Owner",
                Password = NewAdminPassword,
            },
            IsFirstStart: true,
            IsLocalRequest: isLocalRequest,
            SetupCode: typedCode);

    private static Task<SetupStatusResource> FirstStartStatus(AdminSetupGateService gate, bool isLocalRequest = false) =>
        new GetSetupStatusQueryHandler(gate, Options.Create(new IdentityOptions())).Handle(
            new GetSetupStatusQuery(IsFirstStart: true, IsLocalRequest: isLocalRequest), CancellationToken.None);

    private async Task AssertRefusedWithoutWriting(AdminSetupGateService gate, string? typedCode, bool isLocalRequest = false)
    {
        var conflict = await Should.ThrowAsync<ConflictException>(
            async () => await CreateCompletion(gate).Handle(FirstStart(typedCode, isLocalRequest), CancellationToken.None));

        conflict.Message.ShouldBe(AdminSetupMessages.FirstStartUnavailable);
        await _userManagement.DidNotReceive().RegisterUserAsync(Arg.Any<AppUser>(), Arg.Any<string>());
        await _userManagement.DidNotReceive().DeactivateUserAsync(Arg.Any<Guid>(), Arg.Any<string>());
        await _refreshTokenService.DidNotReceive().RemoveAllUserRefreshTokensAsync(Arg.Any<string>());
        _seed.DeactivatedAt.ShouldBeNull();
    }

    [Test]
    public async Task RightCode_AfterTheSeedAdminSignedIn_CreatesTheOwnAdminAndClosesGateAndFirstStart()
    {
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = ConfiguredCode;
        var gate = CreateGate();
        (await gate.IsGateActiveAsync()).ShouldBeTrue();

        var completed = await CreateCompletion(gate).Handle(FirstStart(TypedCode), CancellationToken.None);

        completed.ShouldBeTrue();
        await _userManagement.Received(1).RegisterUserAsync(Arg.Any<AppUser>(), NewAdminPassword);
        await _userManagement.Received(1).ChangeUserRoleAsync(Arg.Any<string>(), Roles.Admin, true);
        await _userManagement.Received(1).DeactivateUserAsync(Guid.Parse(SystemAccounts.SeedAdminUserId), Arg.Any<string>());
        await _refreshTokenService.Received(1).RemoveAllUserRefreshTokensAsync(SystemAccounts.SeedAdminUserId);
        await _personalAccessTokenRepository.Received(1).RevokeAllByUserAsync(
            SystemAccounts.SeedAdminUserId, Arg.Any<CancellationToken>());
        (await gate.IsGateActiveAsync()).ShouldBeFalse();
        (await gate.IsFirstStartSetupOpenAsync()).ShouldBeFalse();
        (await FirstStartStatus(gate)).RequiresOwnAdmin.ShouldBeFalse();
        await AssertSecondAttemptIsRefused(gate);
    }

    private async Task AssertSecondAttemptIsRefused(AdminSetupGateService gate)
    {
        var conflict = await Should.ThrowAsync<ConflictException>(
            async () => await CreateCompletion(gate).Handle(FirstStart(TypedCode), CancellationToken.None));

        conflict.Message.ShouldBe(AdminSetupMessages.FirstStartUnavailable);
        await _userManagement.Received(1).RegisterUserAsync(Arg.Any<AppUser>(), Arg.Any<string>());
    }

    [TestCase(WrongCode)]
    [TestCase("")]
    [TestCase(null)]
    public async Task WrongOrMissingCode_AfterTheSeedAdminSignedIn_IsRefusedWithoutWriting(string? typedCode)
    {
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = ConfiguredCode;

        await AssertRefusedWithoutWriting(CreateGate(), typedCode);
    }

    [Test]
    public async Task Status_AfterTheSeedAdminSignedIn_WithAConfiguredCode_ReportsTheCodeForm()
    {
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = ConfiguredCode;

        var status = await FirstStartStatus(CreateGate());

        status.RequiresOwnAdmin.ShouldBeTrue();
        status.RequiresSetupCode.ShouldBeTrue();
        status.InstallationInUse.ShouldBeTrue();
        status.PasswordPolicy.ShouldNotBeNull();
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" ")]
    [TestCase("-")]
    public async Task WithoutAConfiguredCode_AfterTheSeedAdminSignedIn_NothingIsReachableFromOutside(string? configuredCode)
    {
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = configuredCode;
        var gate = CreateGate();

        var status = await FirstStartStatus(gate);

        status.RequiresOwnAdmin.ShouldBeFalse();
        status.RequiresSetupCode.ShouldBeFalse();
        status.PasswordPolicy.ShouldBeNull();
        await AssertRefusedWithoutWriting(gate, TypedCode);
    }

    [Test]
    public async Task SecondAdministrator_ClosesTheCodePath()
    {
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = ConfiguredCode;
        _userManagement.CountActiveAdministratorsAsync().Returns(SeedAdminAndOneMore);
        var gate = CreateGate();

        (await FirstStartStatus(gate)).RequiresOwnAdmin.ShouldBeFalse();
        await AssertRefusedWithoutWriting(gate, TypedCode);
        (await gate.IsSeedAdminSignInRefusedAsync(SeedEmail, isLocalRequest: false)).ShouldBeTrue();
    }

    [Test]
    public async Task FreshInstallation_WithTheRightCode_IsClaimedAsBefore()
    {
        _seed.PasswordHash = SystemAccounts.SeedAdminInitialPasswordHash;
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = ConfiguredCode;
        var gate = CreateGate();

        var status = await FirstStartStatus(gate);
        var completed = await CreateCompletion(gate).Handle(FirstStart(TypedCode), CancellationToken.None);

        status.RequiresOwnAdmin.ShouldBeTrue();
        status.RequiresSetupCode.ShouldBeTrue();
        status.InstallationInUse.ShouldBeFalse();
        completed.ShouldBeTrue();
        _seed.DeactivatedAt.ShouldBe(DeactivationTime);
    }

    [Test]
    public async Task FreshInstallation_WithoutAConfiguredCode_IsNotReachableFromOutsideAsBefore()
    {
        _seed.PasswordHash = SystemAccounts.SeedAdminInitialPasswordHash;
        var gate = CreateGate();

        (await FirstStartStatus(gate)).RequiresOwnAdmin.ShouldBeFalse();
        await AssertRefusedWithoutWriting(gate, TypedCode);
    }

    [Test]
    public async Task LocalRequest_WithoutAConfiguredCode_AfterTheSeedAdminSignedIn_StaysClosedAsBefore()
    {
        var gate = CreateGate();

        (await FirstStartStatus(gate, isLocalRequest: true)).RequiresOwnAdmin.ShouldBeFalse();
        await AssertRefusedWithoutWriting(gate, typedCode: null, isLocalRequest: true);
    }

    [TestCase(null)]
    [TestCase(WrongCode)]
    public async Task LocalRequest_WithAConfiguredCode_AfterTheSeedAdminSignedIn_NeedsTheCodeToo(string? typedCode)
    {
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = ConfiguredCode;
        var gate = CreateGate();

        var status = await FirstStartStatus(gate, isLocalRequest: true);

        status.RequiresOwnAdmin.ShouldBeTrue();
        status.RequiresSetupCode.ShouldBeTrue();
        await AssertRefusedWithoutWriting(gate, typedCode, isLocalRequest: true);
    }

    [Test]
    public async Task LocalRequest_WithAConfiguredCode_AndTheRightCode_CreatesTheOwnAdmin()
    {
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = ConfiguredCode;

        var completed = await CreateCompletion(CreateGate())
            .Handle(FirstStart(TypedCode, isLocalRequest: true), CancellationToken.None);

        completed.ShouldBeTrue();
        _seed.DeactivatedAt.ShouldBe(DeactivationTime);
    }

    [Test]
    public async Task LocalRequest_OnAFreshInstallationWithoutAConfiguredCode_NeedsNoCodeAsBefore()
    {
        _seed.PasswordHash = SystemAccounts.SeedAdminInitialPasswordHash;
        var gate = CreateGate();

        var status = await FirstStartStatus(gate, isLocalRequest: true);
        var completed = await CreateCompletion(gate)
            .Handle(FirstStart(typedCode: null, isLocalRequest: true), CancellationToken.None);

        status.RequiresOwnAdmin.ShouldBeTrue();
        status.RequiresSetupCode.ShouldBeFalse();
        status.InstallationInUse.ShouldBeFalse();
        completed.ShouldBeTrue();
    }

    [Test]
    public async Task CodeBelowTheMinimumLength_AfterTheSeedAdminSignedIn_CountsAsNotConfigured()
    {
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = ShortCode;
        var gate = CreateGate();

        (await FirstStartStatus(gate)).RequiresOwnAdmin.ShouldBeFalse();
        await AssertRefusedWithoutWriting(gate, ShortCode);
    }
}
