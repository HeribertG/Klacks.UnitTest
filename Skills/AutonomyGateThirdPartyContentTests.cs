// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// The REAL gate with the REAL risk classifier and the real pending store: a call that would run unasked at the user's
/// level is held for confirmation once its turn read third-party content, with a server-issued token and a reason that
/// names the outside content; read-only, scenario-gated and fill-empty-only calls and the confirmed replay are untouched,
/// and a turn whose state is not tracked behaves as before. The two-turn test proves the user's yes still releases the
/// held action: nothing is blocked, only asked.
/// </summary>

using Klacks.Api.Application.Services.Assistant.Autonomy;
using Klacks.Api.Application.Skills;
using Klacks.Api.Application.Skills.Meta;
using Klacks.Api.Domain.Constants;
using Klacks.Api.Domain.Enums;
using Klacks.Api.Domain.Interfaces.Assistant;
using Klacks.Api.Domain.Models.Assistant;
using Klacks.UnitTest.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Klacks.UnitTest.Skills;

[TestFixture]
public class AutonomyGateThirdPartyContentTests
{
    private const string OutsideContentReason = "outside content";

    private IAgentAutonomyPreferenceRepository _preferences = null!;
    private IPendingConfirmationStore _store = null!;
    private ISkillExecutor _skillExecutor = null!;
    private TurnConfirmationScope _turnScope = null!;
    private AutonomyGateService _gate = null!;
    private Guid _userId;

    [SetUp]
    public void SetUp()
    {
        _userId = Guid.NewGuid();
        _preferences = Substitute.For<IAgentAutonomyPreferenceRepository>();
        _store = PendingStoreTestFactory.CreateConfirmationStore();
        _skillExecutor = Substitute.For<ISkillExecutor>();
        _skillExecutor.ExecuteAsync(Arg.Any<SkillInvocation>(), Arg.Any<SkillExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(SkillResult.SuccessResult(null, "executed"));
        _turnScope = new TurnConfirmationScope();
        _gate = NewGate(_turnScope);
        SetLevel(AutonomyLevel.Autonomous);
    }

    private AutonomyGateService NewGate(TurnConfirmationScope scope) => new(
        _preferences,
        new SkillRiskClassifier(),
        _store,
        scope,
        new ConfirmationRedemptionGuard(scope),
        Array.Empty<ISkillConfirmationPreviewProvider>(),
        NullLogger<AutonomyGateService>.Instance);

    private void SetLevel(AutonomyLevel level)
    {
        _preferences.GetAsync(_userId.ToString(), Arg.Any<CancellationToken>())
            .Returns(new AgentAutonomyPreferenceRow { UserId = _userId.ToString(), Level = level });
    }

    private static SkillDescriptor Descriptor(string name, SkillCategory category = SkillCategory.Crud) =>
        new(name, "test", category, [], [], [], null);

    private SkillExecutionContext Context(
        bool? thirdPartyContentSeen,
        bool bypass = false,
        UserConfirmationEvidence evidence = UserConfirmationEvidence.None) => new()
    {
        UserId = _userId,
        TenantId = Guid.NewGuid(),
        UserName = "tester",
        UserPermissions = new List<string>(),
        BypassAutonomyGate = bypass,
        UserConfirmation = evidence,
        ThirdPartyContentSeenInTurn = thirdPartyContentSeen
    };

    private static Dictionary<string, object> Params() => new() { ["id"] = "1" };

    [TestCase("update_work")]
    [TestCase("add_client_note")]
    [TestCase("delete_work")]
    public async Task ACallThatWouldRunUnasked_IsHeldOnceTheTurnReadThirdPartyContent(string skillName)
    {
        var held = await _gate.CheckAsync(Descriptor(skillName), Context(true), Params());

        held.ShouldNotBeNull();
        held.Type.ShouldBe(SkillResultType.Confirmation);
        held.Message.ShouldContain(OutsideContentReason);
        _turnScope.IssuedTokens.ShouldHaveSingleItem();
    }

    [TestCase("update_work")]
    [TestCase("add_client_note")]
    [TestCase("delete_work")]
    public async Task TheSameCall_RunsAsBefore_WhenNothingWasRead(string skillName)
    {
        var result = await _gate.CheckAsync(Descriptor(skillName), Context(false), Params());

        result.ShouldBeNull();
        _turnScope.IssuedTokens.ShouldBeEmpty();
    }

    [TestCase("update_work")]
    [TestCase("delete_work")]
    public async Task TheSameCall_RunsAsBefore_WhenTheTurnIsNotTracked(string skillName)
    {
        var result = await _gate.CheckAsync(Descriptor(skillName), Context(null), Params());

        result.ShouldBeNull();
    }

    [TestCase("list_clients")]
    [TestCase("get_client_details")]
    [TestCase("read_email")]
    public async Task AReadOnlySkill_StillRuns_AfterThirdPartyContentWasRead(string skillName)
    {
        var result = await _gate.CheckAsync(Descriptor(skillName, SkillCategory.Query), Context(true), Params());

        result.ShouldBeNull();
    }

    [Test]
    public async Task AFillEmptyOnlyWriter_IsNotEscalated()
    {
        var result = await _gate.CheckAsync(Descriptor("geocode_addresses"), Context(true), Params());

        result.ShouldBeNull();
    }

    [Test]
    public async Task AScenarioGatedWrite_IsNotEscalated_BecauseAHumanAcceptsTheScenarioAfterwards()
    {
        var result = await _gate.CheckAsync(Descriptor("start_wizard1"), Context(true), Params());

        result.ShouldBeNull();
    }

    [Test]
    public async Task ASensitiveSkill_IsHeldForItsOwnReason_NotForTheOutsideContent()
    {
        var held = await _gate.CheckAsync(Descriptor("delete_client"), Context(true), Params());

        held.ShouldNotBeNull();
        held.Type.ShouldBe(SkillResultType.Confirmation);
        held.Message.ShouldNotContain(OutsideContentReason);
    }

    [Test]
    public async Task AHoldForTheLevel_KeepsItsOwnReason_WhenNothingWasRead()
    {
        SetLevel(AutonomyLevel.Propose);

        var held = await _gate.CheckAsync(Descriptor("update_work"), Context(false), Params());

        held.ShouldNotBeNull();
        held.Message.ShouldNotContain(OutsideContentReason);
    }

    [Test]
    public async Task TheConfirmedReplay_IsNotHeldAgain()
    {
        var result = await _gate.CheckAsync(Descriptor("update_work"), Context(true, bypass: true), Params());

        result.ShouldBeNull();
    }

    [Test]
    public async Task TheHeldAction_RunsAfterTheUsersYesInTheNextTurn_ExactlyAsHeld()
    {
        var parameters = new Dictionary<string, object> { ["id"] = "7", ["note"] = "ok" };
        var held = await _gate.CheckAsync(Descriptor("add_client_note"), Context(true), parameters);
        held.ShouldNotBeNull();
        var token = (string)held.Metadata![SkillResultMetadataKeys.ConfirmationToken];

        var nextTurnScope = new TurnConfirmationScope();
        var confirm = new ConfirmPendingActionSkill(_store, _skillExecutor, new ConfirmationRedemptionGuard(nextTurnScope));
        var redeemed = await confirm.ExecuteAsync(
            Context(false, evidence: UserConfirmationEvidence.ExplicitConfirmationReply),
            new Dictionary<string, object> { [AutonomyDefaults.ConfirmationTokenParameter] = token });

        redeemed.Success.ShouldBeTrue();
        await _skillExecutor.Received(1).ExecuteAsync(
            Arg.Is<SkillInvocation>(invocation => invocation.SkillName == "add_client_note"
                && invocation.Parameters["id"].ToString() == "7"),
            Arg.Is<SkillExecutionContext>(context => context.BypassAutonomyGate),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task TheDirectTokenPath_IsNotHeldAgain_WhenTheUserSaidYesInATurnThatReadOutsideContent()
    {
        var held = await _gate.CheckAsync(Descriptor("update_work"), Context(true), Params());
        held.ShouldNotBeNull();
        var token = (string)held.Metadata![SkillResultMetadataKeys.ConfirmationToken];
        var parameters = Params();
        parameters[AutonomyDefaults.ConfirmationTokenParameter] = token;

        var nextTurn = NewGate(new TurnConfirmationScope());
        var result = await nextTurn.CheckAsync(
            Descriptor("update_work"),
            Context(true, evidence: UserConfirmationEvidence.ExplicitConfirmationReply),
            parameters);

        result.ShouldBeNull();
    }
}
