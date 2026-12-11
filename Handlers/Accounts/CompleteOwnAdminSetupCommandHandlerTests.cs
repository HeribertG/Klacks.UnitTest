// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

using Klacks.Api.Application.Commands.Accounts;
using Klacks.Api.Application.DTOs.Registrations;
using Klacks.Api.Application.Exceptions;
using Klacks.Api.Application.Handlers.Accounts;
using Klacks.Api.Application.Mappers;
using Klacks.Api.Domain.Constants;
using Klacks.Api.Domain.Exceptions;
using Klacks.Api.Domain.Models.Authentification;
using Klacks.Api.Domain.Services.Accounts;
using Klacks.Api.Infrastructure.Mediator;
using Klacks.UnitTest.TestHelpers;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;

namespace Klacks.UnitTest.Handlers.Accounts;

[TestFixture]
public class CompleteOwnAdminSetupCommandHandlerTests
{
    private const string GeneratedUserName = "nadmin";
    private const string ClientUserName = "client-chosen-name";

    private IAdminSetupGateService _gateService = null!;
    private IUserManagementService _userManagementService = null!;
    private IAdministratorRoleLock _administratorRoleLock = null!;
    private IUsernameGeneratorService _usernameGeneratorService = null!;
    private IUnitOfWork _unitOfWork = null!;
    private IRefreshTokenService _refreshTokenService = null!;
    private IPersonalAccessTokenRepository _personalAccessTokenRepository = null!;
    private RecordingLogger<CompleteOwnAdminSetupCommandHandler> _logger = null!;
    private CompleteOwnAdminSetupCommandHandler _sut = null!;
    private bool _inTransaction;
    private bool _transactionDelegateFailed;

    [SetUp]
    public void SetUp()
    {
        _gateService = Substitute.For<IAdminSetupGateService>();
        _userManagementService = Substitute.For<IUserManagementService>();
        _administratorRoleLock = Substitute.For<IAdministratorRoleLock>();
        _usernameGeneratorService = Substitute.For<IUsernameGeneratorService>();
        _unitOfWork = Substitute.For<IUnitOfWork>();
        _refreshTokenService = Substitute.For<IRefreshTokenService>();
        _personalAccessTokenRepository = Substitute.For<IPersonalAccessTokenRepository>();
        _logger = new RecordingLogger<CompleteOwnAdminSetupCommandHandler>();
        _inTransaction = false;
        _transactionDelegateFailed = false;
        _unitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<Task<bool>>>())
            .Returns(ci => RunAsTransactionAsync(ci.ArgAt<Func<Task<bool>>>(0)));
        _refreshTokenService
            .When(service => service.RemoveAllUserRefreshTokensAsync(Arg.Any<string>()))
            .Do(_ => _inTransaction.ShouldBeTrue(RevocationOutsideTheTransaction));
        _personalAccessTokenRepository
            .When(repository => repository.RevokeAllByUserAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(_ => _inTransaction.ShouldBeTrue(RevocationOutsideTheTransaction));
        _usernameGeneratorService.GenerateUniqueUsernameAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(GeneratedUserName);

        _sut = new CompleteOwnAdminSetupCommandHandler(
            _gateService,
            _userManagementService,
            _administratorRoleLock,
            _usernameGeneratorService,
            new AuthMapper(),
            _unitOfWork,
            _refreshTokenService,
            _personalAccessTokenRepository,
            _logger);
    }

    private const string RevocationOutsideTheTransaction =
        "The tokens of the seed admin must be removed inside the transaction that deactivates it.";

    /// <summary>
    /// Stands in for IUnitOfWork.ExecuteInTransactionAsync: marks the time the delegate runs and notes a failure that
    /// leaves the delegate, which is what makes the real unit of work roll back.
    /// </summary>
    private async Task<bool> RunAsTransactionAsync(Func<Task<bool>> operation)
    {
        _inTransaction = true;
        try
        {
            return await operation();
        }
        catch
        {
            _transactionDelegateFailed = true;
            throw;
        }
        finally
        {
            _inTransaction = false;
        }
    }

    private const string TypedSetupCode = "ABCD-EFGH-JK23";
    private const string RemoteAddress = "203.0.113.7";
    private const string ForgedLogLine = "\r\nforged line";

    private static CompleteOwnAdminSetupCommand Cmd(
        string email = "new-admin@example.com", string firstName = "New", bool isFirstStart = false,
        string? remoteAddress = null) =>
        new(new RegistrationResource
        {
            Email = email,
            FirstName = firstName,
            LastName = "Admin",
            Password = "Password1!",
            UserName = ClientUserName,
        }, isFirstStart, IsLocalRequest: false, SetupCode: TypedSetupCode, RemoteAddress: remoteAddress);

    private void SetupCodeAccepted()
    {
        _gateService.IsFirstStartCodeAccepted(false, TypedSetupCode).Returns(true);
    }

    private void GateActive()
    {
        _gateService.IsExemptAsync().Returns(false);
        _gateService.IsGateActiveAsync().Returns(true);
    }

    private void AllStepsSucceed()
    {
        _userManagementService.RegisterUserAsync(Arg.Any<AppUser>(), Arg.Any<string>())
            .Returns((true, (IdentityResult?)IdentityResult.Success));
        _userManagementService.ChangeUserRoleAsync(Arg.Any<string>(), Roles.Admin, true)
            .Returns((true, string.Empty));
        _userManagementService.DeactivateUserAsync(Arg.Any<Guid>(), Arg.Any<string>())
            .Returns((true, string.Empty));
    }

    [Test]
    public async Task Handle_ExemptEnvironment_ThrowsWithEnvironmentMessage()
    {
        _gateService.IsExemptAsync().Returns(true);

        var ex = await Should.ThrowAsync<ConflictException>(
            async () => await _sut.Handle(Cmd(), CancellationToken.None));

        ex.Message.ShouldBe(AdminSetupMessages.NotRequiredInEnvironment);
        await _gateService.DidNotReceive().IsGateActiveAsync();
        await _userManagementService.DidNotReceive().RegisterUserAsync(Arg.Any<AppUser>(), Arg.Any<string>());
    }

    [Test]
    public async Task Handle_NotExemptButGateInactive_ThrowsAlreadyCompleted()
    {
        _gateService.IsExemptAsync().Returns(false);
        _gateService.IsGateActiveAsync().Returns(false);

        var ex = await Should.ThrowAsync<ConflictException>(
            async () => await _sut.Handle(Cmd(), CancellationToken.None));

        ex.Message.ShouldBe(AdminSetupMessages.AlreadyCompleted);
        await _userManagementService.DidNotReceive().RegisterUserAsync(Arg.Any<AppUser>(), Arg.Any<string>());
    }

    [Test]
    public async Task Handle_FirstStartWhileOpen_ChecksUnderTheLockAndReplacesTheSeedAdmin()
    {
        SetupCodeAccepted();
        _gateService.IsFirstStartSetupOpenAsync().Returns(true);
        AllStepsSucceed();
        using var cts = new CancellationTokenSource();

        var result = await _sut.Handle(Cmd(isFirstStart: true), cts.Token);

        result.ShouldBeTrue();
        Received.InOrder(() =>
        {
            _gateService.IsFirstStartCodeAccepted(false, TypedSetupCode);
            _gateService.IsFirstStartSetupOpenAsync();
            _unitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<Task<bool>>>());
            _administratorRoleLock.AcquireAsync(cts.Token);
            _gateService.IsFirstStartSetupOpenAsync();
            _userManagementService.RegisterUserAsync(Arg.Any<AppUser>(), "Password1!");
            _userManagementService.ChangeUserRoleAsync(Arg.Any<string>(), Roles.Admin, true);
            _userManagementService.DeactivateUserAsync(Guid.Parse(SystemAccounts.SeedAdminUserId), Arg.Any<string>());
            _refreshTokenService.RemoveAllUserRefreshTokensAsync(SystemAccounts.SeedAdminUserId);
            _personalAccessTokenRepository.RevokeAllByUserAsync(SystemAccounts.SeedAdminUserId, cts.Token);
        });
        await _gateService.DidNotReceive().IsGateActiveAsync();
    }

    [Test]
    public async Task Handle_FirstStartWhenClosed_AnswersTheUniformConflictWithoutWriting()
    {
        SetupCodeAccepted();
        _gateService.IsFirstStartSetupOpenAsync().Returns(false);
        _gateService.IsExemptAsync().Returns(true);
        _gateService.IsGateActiveAsync().Returns(true);

        var ex = await Should.ThrowAsync<ConflictException>(
            async () => await _sut.Handle(Cmd(isFirstStart: true), CancellationToken.None));

        ex.Message.ShouldBe(AdminSetupMessages.FirstStartUnavailable);
        await _administratorRoleLock.DidNotReceive().AcquireAsync(Arg.Any<CancellationToken>());
        await _userManagementService.DidNotReceive().RegisterUserAsync(Arg.Any<AppUser>(), Arg.Any<string>());
        await _userManagementService.DidNotReceive().DeactivateUserAsync(Arg.Any<Guid>(), Arg.Any<string>());
        _logger.Entries.ShouldNotContain(entry => entry.Level == LogLevel.Warning);
    }

    [Test]
    public async Task Handle_FirstStartWithARejectedSetupCode_LogsAWarningWithTheRemoteAddressAndNeverTheTypedCode()
    {
        _gateService.IsFirstStartCodeAccepted(false, TypedSetupCode).Returns(false);

        await Should.ThrowAsync<ConflictException>(async () => await _sut.Handle(
            Cmd(isFirstStart: true, remoteAddress: RemoteAddress + ForgedLogLine), CancellationToken.None));

        var warning = _logger.Entries.Single(entry => entry.Level == LogLevel.Warning);
        warning.Message.ShouldContain(RemoteAddress);
        warning.Message.ShouldNotContain(TypedSetupCode);
        warning.Message.Contains('\r').ShouldBeFalse();
        warning.Message.Contains('\n').ShouldBeFalse();
    }

    [Test]
    public async Task Handle_FirstStartClosedWhileWaitingForTheLock_AnswersTheUniformConflictWithoutWriting()
    {
        SetupCodeAccepted();
        _gateService.IsFirstStartSetupOpenAsync().Returns(true, false);

        var ex = await Should.ThrowAsync<ConflictException>(
            async () => await _sut.Handle(Cmd(isFirstStart: true), CancellationToken.None));

        ex.Message.ShouldBe(AdminSetupMessages.FirstStartUnavailable);
        await _administratorRoleLock.Received(1).AcquireAsync(Arg.Any<CancellationToken>());
        await _userManagementService.DidNotReceive().RegisterUserAsync(Arg.Any<AppUser>(), Arg.Any<string>());
    }

    [Test]
    public async Task Handle_TwoFirstStartsInARow_OnlyTheFirstCreatesAnAdmin()
    {
        SetupCodeAccepted();
        _gateService.IsFirstStartSetupOpenAsync().Returns(true, true, false);
        AllStepsSucceed();

        (await _sut.Handle(Cmd(isFirstStart: true), CancellationToken.None)).ShouldBeTrue();
        await Should.ThrowAsync<ConflictException>(
            async () => await _sut.Handle(Cmd(email: "second@example.com", isFirstStart: true), CancellationToken.None));

        await _userManagementService.Received(1).RegisterUserAsync(Arg.Any<AppUser>(), Arg.Any<string>());
        await _administratorRoleLock.Received(1).AcquireAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Handle_FirstStartWithARejectedSetupCode_AnswersTheSameConflictWithoutReadingTheGate()
    {
        _gateService.IsFirstStartCodeAccepted(false, TypedSetupCode).Returns(false);
        _gateService.IsFirstStartSetupOpenAsync().Returns(true);

        var ex = await Should.ThrowAsync<ConflictException>(
            async () => await _sut.Handle(Cmd(isFirstStart: true), CancellationToken.None));

        ex.Message.ShouldBe(AdminSetupMessages.FirstStartUnavailable);
        await _gateService.DidNotReceive().IsFirstStartSetupOpenAsync();
        await _administratorRoleLock.DidNotReceive().AcquireAsync(Arg.Any<CancellationToken>());
        await _userManagementService.DidNotReceive().RegisterUserAsync(Arg.Any<AppUser>(), Arg.Any<string>());
    }

    [Test]
    public async Task Handle_SeededAdminPath_NeverAsksForASetupCode()
    {
        GateActive();
        AllStepsSucceed();

        (await _sut.Handle(Cmd(), CancellationToken.None)).ShouldBeTrue();

        _gateService.DidNotReceive().IsFirstStartCodeAccepted(Arg.Any<bool>(), Arg.Any<string?>());
    }

    [Test]
    public async Task Handle_GateActive_RegistersNewAdminAndDeactivatesSeedAdmin()
    {
        GateActive();
        AllStepsSucceed();

        var result = await _sut.Handle(Cmd(), CancellationToken.None);

        result.ShouldBeTrue();
        await _userManagementService.Received(1).RegisterUserAsync(Arg.Any<AppUser>(), "Password1!");
        await _userManagementService.Received(1).DeactivateUserAsync(
            Guid.Parse(SystemAccounts.SeedAdminUserId), Arg.Any<string>());
        await _refreshTokenService.Received(1).RemoveAllUserRefreshTokensAsync(SystemAccounts.SeedAdminUserId);
        await _personalAccessTokenRepository.Received(1).RevokeAllByUserAsync(
            SystemAccounts.SeedAdminUserId, Arg.Any<CancellationToken>());
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Handle_ARevocationFails_TheFailureLeavesTheTransactionDelegate(bool refreshTokensFail)
    {
        GateActive();
        AllStepsSucceed();
        var failure = new InvalidOperationException("revocation failed");
        if (refreshTokensFail)
        {
            _refreshTokenService.RemoveAllUserRefreshTokensAsync(Arg.Any<string>())
                .Returns(Task.FromException(failure));
        }
        else
        {
            _personalAccessTokenRepository.RevokeAllByUserAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<int>(failure));
        }

        var thrown = await Should.ThrowAsync<InvalidOperationException>(
            async () => await _sut.Handle(Cmd(), CancellationToken.None));

        thrown.ShouldBeSameAs(failure);
        _transactionDelegateFailed.ShouldBeTrue();
    }

    [Test]
    public async Task Handle_GateActive_TakesTheAdministratorLockFirstInsideTheTransaction()
    {
        GateActive();
        AllStepsSucceed();
        using var cts = new CancellationTokenSource();

        await _sut.Handle(Cmd(), cts.Token);

        Received.InOrder(() =>
        {
            _unitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<Task<bool>>>());
            _administratorRoleLock.AcquireAsync(cts.Token);
            _gateService.IsExemptAsync();
            _gateService.IsGateActiveAsync();
            _userManagementService.ChangeUserRoleAsync(Arg.Any<string>(), Roles.Admin, true);
            _userManagementService.DeactivateUserAsync(Arg.Any<Guid>(), Arg.Any<string>());
        });
    }

    [Test]
    public async Task Handle_TheLockCannotBeTaken_TheSeedAdminIsNotDeactivated()
    {
        GateActive();
        AllStepsSucceed();
        _administratorRoleLock.AcquireAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("lock unavailable")));

        await Should.ThrowAsync<InvalidOperationException>(() => _sut.Handle(Cmd(), CancellationToken.None));

        await _userManagementService.DidNotReceive().DeactivateUserAsync(Arg.Any<Guid>(), Arg.Any<string>());
    }

    [Test]
    public async Task Handle_GateActive_UsesTheGeneratedUserNameAndIgnoresTheClientOne()
    {
        GateActive();
        AllStepsSucceed();

        await _sut.Handle(Cmd(), CancellationToken.None);

        await _usernameGeneratorService.Received(1).GenerateUniqueUsernameAsync("New", "Admin");
        await _userManagementService.Received(1).RegisterUserAsync(
            Arg.Is<AppUser>(user => user.UserName == GeneratedUserName), Arg.Any<string>());
    }

    [Test]
    public async Task Handle_EmailWithSurroundingWhitespace_RegistersTheTrimmedAddress()
    {
        GateActive();
        AllStepsSucceed();

        await _sut.Handle(Cmd(email: "  new-admin@example.com "), CancellationToken.None);

        await _userManagementService.Received(1).RegisterUserAsync(
            Arg.Is<AppUser>(user => user.Email == "new-admin@example.com"), Arg.Any<string>());
    }

    [TestCase("not-an-address")]
    [TestCase("Name <new-admin@example.com>")]
    [TestCase("")]
    public async Task Handle_InvalidEmail_RejectsWithInvalidEmailReasonBeforeRegistering(string email)
    {
        GateActive();

        var ex = await Should.ThrowAsync<AccountRegistrationRejectedException>(
            async () => await _sut.Handle(Cmd(email: email), CancellationToken.None));

        ex.Reasons.ShouldBe([AccountRegistrationErrorCodes.InvalidEmail]);
        await _userManagementService.DidNotReceive().RegisterUserAsync(Arg.Any<AppUser>(), Arg.Any<string>());
    }

    [Test]
    public async Task Handle_MissingFirstName_RejectsAsInvalidRequest()
    {
        GateActive();

        var ex = await Should.ThrowAsync<InvalidRequestException>(
            async () => await _sut.Handle(Cmd(firstName: "  "), CancellationToken.None));

        ex.ShouldNotBeOfType<AccountRegistrationRejectedException>();
        await _userManagementService.DidNotReceive().RegisterUserAsync(Arg.Any<AppUser>(), Arg.Any<string>());
    }

    [Test]
    public async Task Handle_IdentityRejectsThePassword_RejectsWithIdentityCodesAndDoesNotDeactivate()
    {
        GateActive();
        var describer = new IdentityErrorDescriber();
        _userManagementService.RegisterUserAsync(Arg.Any<AppUser>(), Arg.Any<string>())
            .Returns((false, (IdentityResult?)IdentityResult.Failed(
                describer.PasswordTooShort(PasswordPolicyDefaults.RequiredLength),
                describer.PasswordRequiresDigit())));

        var ex = await Should.ThrowAsync<AccountRegistrationRejectedException>(
            async () => await _sut.Handle(Cmd(), CancellationToken.None));

        ex.Reasons.ShouldBe([AccountRegistrationErrorCodes.PasswordTooShort, AccountRegistrationErrorCodes.PasswordRequiresDigit]);
        await _userManagementService.DidNotReceive().ChangeUserRoleAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>());
        await _userManagementService.DidNotReceive().DeactivateUserAsync(Arg.Any<Guid>(), Arg.Any<string>());
    }

    [TestCase(AccountRegistrationErrorCodes.DuplicateEmail)]
    [TestCase(AccountRegistrationErrorCodes.InvalidUserName)]
    public async Task Handle_RegistrationRefused_PassesTheReasonThrough(string code)
    {
        GateActive();
        _userManagementService.RegisterUserAsync(Arg.Any<AppUser>(), Arg.Any<string>())
            .Returns((false, (IdentityResult?)IdentityResult.Failed(new IdentityError { Code = code, Description = code })));

        var ex = await Should.ThrowAsync<AccountRegistrationRejectedException>(
            async () => await _sut.Handle(Cmd(), CancellationToken.None));

        ex.Reasons.ShouldBe([code]);
    }

    [Test]
    public async Task Handle_RegistrationRefusedWithoutResult_RejectsWithTheGenericMessage()
    {
        GateActive();
        _userManagementService.RegisterUserAsync(Arg.Any<AppUser>(), Arg.Any<string>())
            .Returns((false, (IdentityResult?)null));

        var ex = await Should.ThrowAsync<AccountRegistrationRejectedException>(
            async () => await _sut.Handle(Cmd(), CancellationToken.None));

        ex.Reasons.ShouldBeEmpty();
        ex.Message.ShouldBe(AccountRegistrationMessages.Rejected);
    }

    [Test]
    public async Task Handle_MissingLastName_RejectsAsInvalidRequest()
    {
        GateActive();
        var command = new CompleteOwnAdminSetupCommand(new RegistrationResource
        {
            Email = "new-admin@example.com",
            FirstName = "New",
            LastName = string.Empty,
            Password = "Password1!",
        });

        var ex = await Should.ThrowAsync<InvalidRequestException>(
            async () => await _sut.Handle(command, CancellationToken.None));

        ex.Message.ShouldBe(AccountRegistrationMessages.LastNameRequired);
    }

    [Test]
    public async Task Handle_MissingRegistration_RejectsAsInvalidRequest()
    {
        GateActive();

        var ex = await Should.ThrowAsync<InvalidRequestException>(
            async () => await _sut.Handle(new CompleteOwnAdminSetupCommand(null!), CancellationToken.None));

        ex.Message.ShouldBe(AccountRegistrationMessages.RegistrationRequired);
    }

    [Test]
    public async Task Handle_RoleCannotBeGranted_FailsAsServerErrorNotAsConflict()
    {
        GateActive();
        AllStepsSucceed();
        _userManagementService.ChangeUserRoleAsync(Arg.Any<string>(), Roles.Admin, true)
            .Returns((false, "role store unavailable"));

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            async () => await _sut.Handle(Cmd(), CancellationToken.None));

        ex.Message.ShouldBe(AdminSetupMessages.AdminRoleNotGranted);
        await _userManagementService.DidNotReceive().DeactivateUserAsync(Arg.Any<Guid>(), Arg.Any<string>());
    }

    [Test]
    public async Task Handle_SeedAdminCannotBeDeactivated_FailsAsServerErrorNotAsConflict()
    {
        GateActive();
        AllStepsSucceed();
        _userManagementService.DeactivateUserAsync(Arg.Any<Guid>(), Arg.Any<string>())
            .Returns((false, "update failed"));

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            async () => await _sut.Handle(Cmd(), CancellationToken.None));

        ex.Message.ShouldBe(AdminSetupMessages.SeedAdminNotDeactivated);
        await _refreshTokenService.DidNotReceive().RemoveAllUserRefreshTokensAsync(Arg.Any<string>());
        await _personalAccessTokenRepository.DidNotReceive().RevokeAllByUserAsync(
            Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
