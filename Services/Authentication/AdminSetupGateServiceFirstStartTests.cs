// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Pins when the anonymous first start may claim an installation: only outside Development and the Playground, while
/// the seeded admin is active, holds the Admin role, is the only active administrator, and either still has its
/// seeded password hash or a setup code is configured (the code keeps the first start open after the seeded admin
/// signed in; a code below the minimum length counts as not configured). With a configured code every first-start
/// request needs it, also one from the machine itself. Every other state answers false. Also pins who may sign in with the seeded admin while it is
/// active (the gate): only a request straight from the machine itself, with or without a configured setup code and
/// also after the seeded admin has signed in once (rehashed password), so the public default
/// password cannot be used over the network. Once the seeded admin is deactivated the sign-in is no longer refused
/// here and takes the ordinary path.
/// </summary>

using Klacks.Api.Application.Constants;
using Klacks.Api.Application.Services.Authentication;
using Klacks.Api.Domain.Constants;
using Klacks.Api.Domain.Models.Authentification;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Klacks.UnitTest.Services.Authentication;

[TestFixture]
public class AdminSetupGateServiceFirstStartTests
{
    private const int SeedAdminOnly = 1;
    private const string PublicDefaultPassword = "P@ssw0rt1";
    private const string SeedEmail = "admin@test.com";
    private const int SeedAdminAndOneMore = 2;
    private const string RehashedPasswordHash = "AQAAAAIAAYagAAAAEOtherHashAfterChangeOrRehash==";
    private const string ConfiguredSetupCode = "ABCD-EFGH-JK23";
    private const string ShortSetupCode = "QWRT-5678";

    private IUserManagementService _userManagement = null!;
    private IHostEnvironment _environment = null!;
    private Dictionary<string, string?> _configuration = null!;

    [SetUp]
    public void SetUp()
    {
        _userManagement = Substitute.For<IUserManagementService>();
        _environment = Substitute.For<IHostEnvironment>();
        _environment.EnvironmentName.Returns(Environments.Production);
        _configuration = new Dictionary<string, string?>();
    }

    private AdminSetupGateService CreateSut() =>
        new(_userManagement, new ConfigurationBuilder().AddInMemoryCollection(_configuration).Build(), _environment);

    private AppUser SeedAdmin(string? passwordHash = SystemAccounts.SeedAdminInitialPasswordHash, DateTime? deactivatedAt = null)
    {
        var seed = new AppUser
        {
            Id = SystemAccounts.SeedAdminUserId,
            PasswordHash = passwordHash,
            DeactivatedAt = deactivatedAt,
        };
        _userManagement.FindUserByIdNoTrackingAsync(SystemAccounts.SeedAdminUserId).Returns(seed);
        _userManagement.FindUserByIdAsync(SystemAccounts.SeedAdminUserId).Returns(seed);
        _userManagement.GetUserRolesAsync(seed).Returns(new List<string> { Roles.Admin });
        _userManagement.CountActiveAdministratorsAsync().Returns(SeedAdminOnly);
        return seed;
    }

    [Test]
    public void SeededHash_BelongsToThePublicDefaultPasswordAndIsRehashedOnTheFirstSignIn()
    {
        var result = new PasswordHasher<AppUser>().VerifyHashedPassword(
            new AppUser(), SystemAccounts.SeedAdminInitialPasswordHash, PublicDefaultPassword);

        result.ShouldBe(PasswordVerificationResult.SuccessRehashNeeded);
    }

    [TestCase(true, null, true)]
    [TestCase(false, null, false)]
    [TestCase(false, "", false)]
    [TestCase(false, "ABCD-EFGH-JK23", true)]
    [TestCase(false, ShortSetupCode, false)]
    public void FirstStart_IsReachableLocallyOrWithAConfiguredCode(bool isLocalRequest, string? configuredCode, bool expected)
    {
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = configuredCode;

        CreateSut().IsFirstStartReachable(isLocalRequest).ShouldBe(expected);
    }

    [TestCase(true, null, null, true)]
    [TestCase(false, null, "ABCD-EFGH-JK23", false)]
    [TestCase(false, "ABCD-EFGH-JK23", null, false)]
    [TestCase(false, "ABCD-EFGH-JK23", "abcd efgh jk23", true)]
    [TestCase(false, "ABCD-EFGH-JK23", "ABCD-EFGH-JK24", false)]
    [TestCase(true, "ABCD-EFGH-JK23", null, false)]
    [TestCase(true, "ABCD-EFGH-JK23", "ABCD-EFGH-JK24", false)]
    [TestCase(true, "ABCD-EFGH-JK23", "abcd efgh jk23", true)]
    [TestCase(true, ShortSetupCode, null, true)]
    [TestCase(false, ShortSetupCode, ShortSetupCode, false)]
    public void SetupCode_IsNeededRemotelyAndWheneverOneIsConfigured(bool isLocalRequest, string? configuredCode, string? typedCode, bool expected)
    {
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = configuredCode;

        CreateSut().IsFirstStartCodeAccepted(isLocalRequest, typedCode).ShouldBe(expected);
    }

    [TestCase(true, null, false)]
    [TestCase(true, "", false)]
    [TestCase(true, ShortSetupCode, false)]
    [TestCase(true, "ABCD-EFGH-JK23", true)]
    [TestCase(false, null, true)]
    [TestCase(false, "ABCD-EFGH-JK23", true)]
    public void SetupCode_IsRequiredRemotelyAndWheneverOneIsConfigured(bool isLocalRequest, string? configuredCode, bool expected)
    {
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = configuredCode;

        CreateSut().IsFirstStartCodeRequired(isLocalRequest).ShouldBe(expected);
    }

    [Test]
    public async Task InstallationInUse_IsFalseWhileTheSeedAdminHasItsSeededPassword()
    {
        SeedAdmin();

        (await CreateSut().IsInstallationInUseAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task InstallationInUse_IsTrueOnceTheSeedPasswordWasChangedOrRehashed()
    {
        SeedAdmin(passwordHash: RehashedPasswordHash);

        (await CreateSut().IsInstallationInUseAsync()).ShouldBeTrue();
    }

    [Test]
    public async Task InstallationInUse_IsFalseWithoutASeedAdmin()
    {
        _userManagement.FindUserByIdNoTrackingAsync(SystemAccounts.SeedAdminUserId).Returns((AppUser?)null);

        (await CreateSut().IsInstallationInUseAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task SeedSignIn_RemoteWithConfiguredCodeWhileOpen_IsRefused()
    {
        var seed = SeedAdmin();
        _userManagement.FindUserByEmailAsync(SeedEmail).Returns(seed);
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = "ABCD-EFGH-JK23";

        (await CreateSut().IsSeedAdminSignInRefusedAsync(SeedEmail, isLocalRequest: false)).ShouldBeTrue();
    }

    [TestCase(null)]
    [TestCase("")]
    public async Task SeedSignIn_RemoteWithoutConfiguredCodeWhileOpen_IsRefusedAsWell(string? configuredCode)
    {
        var seed = SeedAdmin();
        _userManagement.FindUserByEmailAsync(SeedEmail).Returns(seed);
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = configuredCode;

        (await CreateSut().IsSeedAdminSignInRefusedAsync(SeedEmail, isLocalRequest: false)).ShouldBeTrue();
    }

    [TestCase(null)]
    [TestCase("ABCD-EFGH-JK23")]
    public async Task SeedSignIn_FromTheMachineItself_IsNotRefused(string? configuredCode)
    {
        var seed = SeedAdmin();
        _userManagement.FindUserByEmailAsync(SeedEmail).Returns(seed);
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = configuredCode;

        (await CreateSut().IsSeedAdminSignInRefusedAsync(SeedEmail, isLocalRequest: true)).ShouldBeFalse();
    }

    [Test]
    public async Task SeedSignIn_RemoteOnThePlayground_IsNotRefusedAndReadsNoAccount()
    {
        var seed = SeedAdmin();
        _userManagement.FindUserByEmailAsync(SeedEmail).Returns(seed);
        _configuration[DeploymentConstants.IsPlaygroundConfigKey] = "true";

        (await CreateSut().IsSeedAdminSignInRefusedAsync(SeedEmail, isLocalRequest: false)).ShouldBeFalse();
        await _userManagement.DidNotReceive().FindUserByEmailAsync(Arg.Any<string>());
    }

    [Test]
    public async Task SeedSignIn_RemoteInDevelopment_IsNotRefusedAndReadsNoAccount()
    {
        var seed = SeedAdmin();
        _userManagement.FindUserByEmailAsync(SeedEmail).Returns(seed);
        _environment.EnvironmentName.Returns(Environments.Development);

        (await CreateSut().IsSeedAdminSignInRefusedAsync(SeedEmail, isLocalRequest: false)).ShouldBeFalse();
        await _userManagement.DidNotReceive().FindUserByEmailAsync(Arg.Any<string>());
    }

    [TestCase(null)]
    [TestCase("ABCD-EFGH-JK23")]
    public async Task SeedSignIn_RemoteAfterALocalSignInRehashedThePassword_IsStillRefused(string? configuredCode)
    {
        var seed = SeedAdmin(passwordHash: RehashedPasswordHash);
        _userManagement.FindUserByEmailAsync(SeedEmail).Returns(seed);
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = configuredCode;

        (await CreateSut().IsSeedAdminSignInRefusedAsync(SeedEmail, isLocalRequest: false)).ShouldBeTrue();
    }

    [Test]
    public async Task SeedSignIn_FromTheMachineItselfAfterTheRehash_IsNotRefused()
    {
        var seed = SeedAdmin(passwordHash: RehashedPasswordHash);
        _userManagement.FindUserByEmailAsync(SeedEmail).Returns(seed);

        (await CreateSut().IsSeedAdminSignInRefusedAsync(SeedEmail, isLocalRequest: true)).ShouldBeFalse();
    }

    [Test]
    public async Task SeedSignIn_RemoteWhileASecondAdministratorExistsButTheSeedIsActive_IsRefused()
    {
        var seed = SeedAdmin(passwordHash: RehashedPasswordHash);
        _userManagement.FindUserByEmailAsync(SeedEmail).Returns(seed);
        _userManagement.CountActiveAdministratorsAsync().Returns(SeedAdminAndOneMore);

        (await CreateSut().IsSeedAdminSignInRefusedAsync(SeedEmail, isLocalRequest: false)).ShouldBeTrue();
    }

    [Test]
    public async Task SeedSignIn_RemoteOnceTheOwnAdminExistsAndTheSeedIsDeactivated_IsNotRefusedHere()
    {
        var seed = SeedAdmin(passwordHash: RehashedPasswordHash, deactivatedAt: new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        _userManagement.FindUserByEmailAsync(SeedEmail).Returns(seed);
        _userManagement.CountActiveAdministratorsAsync().Returns(SeedAdminOnly);

        (await CreateSut().IsSeedAdminSignInRefusedAsync(SeedEmail, isLocalRequest: false)).ShouldBeFalse();
    }

    [Test]
    public async Task OtherAccountSignIn_RemoteWithoutCode_IsNotRefused()
    {
        SeedAdmin();
        _userManagement.FindUserByEmailAsync("owner@example.com").Returns(new AppUser { Id = Guid.NewGuid().ToString() });

        (await CreateSut().IsSeedAdminSignInRefusedAsync("owner@example.com", isLocalRequest: false)).ShouldBeFalse();
    }

    [Test]
    public async Task OtherAccountSignIn_IsNeverRefused()
    {
        SeedAdmin();
        _userManagement.FindUserByEmailAsync("owner@example.com").Returns(new AppUser { Id = Guid.NewGuid().ToString() });
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = "ABCD-EFGH-JK23";

        (await CreateSut().IsSeedAdminSignInRefusedAsync("owner@example.com", isLocalRequest: false)).ShouldBeFalse();
    }

    [Test]
    public async Task FreshInstallation_IsOpen()
    {
        SeedAdmin();

        (await CreateSut().IsFirstStartSetupOpenAsync()).ShouldBeTrue();
    }

    [Test]
    public async Task Playground_IsClosedWithoutReadingTheDatabase()
    {
        SeedAdmin();
        _configuration[DeploymentConstants.IsPlaygroundConfigKey] = "true";

        (await CreateSut().IsFirstStartSetupOpenAsync()).ShouldBeFalse();
        await _userManagement.DidNotReceive().FindUserByIdNoTrackingAsync(Arg.Any<string>());
    }

    [Test]
    public async Task Development_IsClosed()
    {
        SeedAdmin();
        _environment.EnvironmentName.Returns(Environments.Development);

        (await CreateSut().IsFirstStartSetupOpenAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task SeedAdminMissing_IsClosed()
    {
        _userManagement.FindUserByIdNoTrackingAsync(SystemAccounts.SeedAdminUserId).Returns((AppUser?)null);

        (await CreateSut().IsFirstStartSetupOpenAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task SeedAdminDeactivated_IsClosed()
    {
        SeedAdmin(deactivatedAt: DateTime.UtcNow);

        (await CreateSut().IsFirstStartSetupOpenAsync()).ShouldBeFalse();
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" ")]
    [TestCase("-")]
    [TestCase(ShortSetupCode)]
    public async Task SeedPasswordChangedOrRehashedBySignIn_WithoutAConfiguredSetupCode_IsClosed(string? configuredCode)
    {
        SeedAdmin(passwordHash: RehashedPasswordHash);
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = configuredCode;

        (await CreateSut().IsFirstStartSetupOpenAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task SeedPasswordChangedOrRehashedBySignIn_WithAConfiguredSetupCode_StaysOpen()
    {
        SeedAdmin(passwordHash: RehashedPasswordHash);
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = ConfiguredSetupCode;

        (await CreateSut().IsFirstStartSetupOpenAsync()).ShouldBeTrue();
    }

    [Test]
    public async Task SetupCodeAndChangedPassword_ButAnotherActiveAdministrator_IsClosed()
    {
        SeedAdmin(passwordHash: RehashedPasswordHash);
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = ConfiguredSetupCode;
        _userManagement.CountActiveAdministratorsAsync().Returns(SeedAdminAndOneMore);

        (await CreateSut().IsFirstStartSetupOpenAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task SetupCodeAndChangedPassword_ButSeedAdminDeactivated_IsClosed()
    {
        SeedAdmin(passwordHash: RehashedPasswordHash, deactivatedAt: new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = ConfiguredSetupCode;

        (await CreateSut().IsFirstStartSetupOpenAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task SetupCodeAndChangedPassword_ButSeedAdminWithoutAdminRole_IsClosed()
    {
        var seed = SeedAdmin(passwordHash: RehashedPasswordHash);
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = ConfiguredSetupCode;
        _userManagement.GetUserRolesAsync(seed).Returns(new List<string>());

        (await CreateSut().IsFirstStartSetupOpenAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task SetupCodeAndChangedPassword_OnThePlayground_IsClosed()
    {
        SeedAdmin(passwordHash: RehashedPasswordHash);
        _configuration[DeploymentConstants.FirstStartCodeConfigKey] = ConfiguredSetupCode;
        _configuration[DeploymentConstants.IsPlaygroundConfigKey] = "true";

        (await CreateSut().IsFirstStartSetupOpenAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task SeedAdminWithoutAdminRole_IsClosed()
    {
        var seed = SeedAdmin();
        _userManagement.GetUserRolesAsync(seed).Returns(new List<string>());

        (await CreateSut().IsFirstStartSetupOpenAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task AnotherActiveAdministratorExists_IsClosed()
    {
        SeedAdmin();
        _userManagement.CountActiveAdministratorsAsync().Returns(SeedAdminAndOneMore);

        (await CreateSut().IsFirstStartSetupOpenAsync()).ShouldBeFalse();
    }
}
