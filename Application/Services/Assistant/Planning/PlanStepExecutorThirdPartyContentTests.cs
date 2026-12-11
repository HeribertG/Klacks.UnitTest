// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// An unattended plan has no chat gate, so its step gate carries the two rules the chat gate adds: once an earlier step of
/// the plan read text written by a third party outside the installation (judged by the skill name, by the step result's own
/// mark, and for run_analysis by name; also on a resumed run, from the steps before the one it resumes at), every later step
/// that would run unasked pauses for approval; and a memory write that pins, or whose pin flag or category is still a
/// "$prev." placeholder, always pauses. A plan drafted by the real create_plan skill in a chat turn that had already read
/// third-party text is stamped with that origin and then starts every run tainted, so its first changing step pauses too,
/// the housekeeping exemptions still apply, and a plan drafted in a clean turn runs as before. ISkillExecutor and the
/// repositories are mocked, the step gate, create_plan and the plan chat service are the real ones.
/// </summary>

using System.Text.Json;
using Klacks.Api.Application.Interfaces.Assistant;
using Klacks.Api.Application.Services.Assistant.Autonomy;
using Klacks.Api.Application.Services.Assistant.Planning;
using Klacks.Api.Application.Skills;
using Klacks.Api.Domain.Constants;
using Klacks.Api.Domain.Enums;
using Klacks.Api.Domain.Interfaces.Assistant;
using Klacks.Api.Domain.Models.Assistant;
using Klacks.UnitTest.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Klacks.UnitTest.Application.Services.Assistant.Planning;

[TestFixture]
public class PlanStepExecutorThirdPartyContentTests
{
    private const string ThirdPartyReadSkill = "read_email";
    private const string InternalReadSkill = "get_client_details";
    private const string WriteSkill = "skill_a";
    private const string SecondWriteSkill = "skill_b";
    private const string PersonalMemorySkill = "add_personal_memory";
    private const string CompanyMemorySkill = "add_ai_memory";

    private static readonly string[] ReadOnlyNamePrefixes = ["get_", "list_", "check_", "read_", "search_"];

    private IAgentPlanRepository _planRepository = null!;
    private ISkillExecutor _skillExecutor = null!;
    private PlanStepExecutor _sut = null!;

    [SetUp]
    public void SetUp()
    {
        _planRepository = Substitute.For<IAgentPlanRepository>();
        _skillExecutor = Substitute.For<ISkillExecutor>();
        var skillRegistry = Substitute.For<ISkillRegistry>();
        var riskClassifier = Substitute.For<ISkillRiskClassifier>();
        var autonomyRepository = Substitute.For<IAgentAutonomyPreferenceRepository>();
        skillRegistry.GetSkillByName(Arg.Any<string>()).Returns(call => Descriptor(call.Arg<string>()));
        riskClassifier.Classify(Arg.Any<SkillDescriptor>())
            .Returns(call => ReadOnlyNamePrefixes.Any(prefix => call.Arg<SkillDescriptor>().Name.StartsWith(prefix, StringComparison.Ordinal))
                ? SkillRiskClass.ReadOnly
                : SkillRiskClass.Reversible);
        autonomyRepository.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((AgentAutonomyPreferenceRow?)null);
        var goalCandidates = Substitute.For<IGoalCandidateRepository>();
        goalCandidates.GetByPlanIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((GoalCandidate?)null);
        var tokenIssuer = Substitute.For<IInternalTokenIssuer>();
        tokenIssuer.IssueForOwnerAsync(Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(InternalTokenResult.Issued(new BearerToken("owner-jwt"), new[] { Roles.Authorised }));
        var previewCatalog = Substitute.For<IConfirmationPreviewCatalog>();
        previewCatalog.HasPreview(Arg.Any<string>()).Returns(false);
        _skillExecutor.ExecuteAsync(Arg.Any<SkillInvocation>(), Arg.Any<SkillExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(SkillResult.SuccessResult(new { id = "ok" }));

        _sut = new PlanStepExecutor(
            _planRepository,
            _skillExecutor,
            skillRegistry,
            riskClassifier,
            autonomyRepository,
            Substitute.For<IAssistantNotificationService>(),
            Substitute.For<ILLMBackgroundTaskService>(),
            Substitute.For<IAgentTriggerService>(),
            goalCandidates,
            tokenIssuer,
            previewCatalog,
            NullLogger<PlanStepExecutor>.Instance);
    }

    private static SkillDescriptor Descriptor(string name) => new(
        name, "desc", SkillCategory.Crud, Array.Empty<SkillParameter>(), Array.Empty<string>(), Array.Empty<LLMCapability>(), null);

    private static SkillExecutionContext Context() => new()
    {
        UserId = Guid.NewGuid(),
        TenantId = Guid.NewGuid(),
        UserName = "test-user",
        UserPermissions = new List<string> { "Admin" }
    };

    private AgentPlan Plan(params PlanStep[] steps)
    {
        var plan = new AgentPlan
        {
            Id = Guid.NewGuid(),
            AgentId = Guid.NewGuid(),
            UserId = "user-1",
            Goal = "test goal",
            StepsJson = JsonSerializer.Serialize(steps.ToList()),
            Status = PlanStatus.Drafting,
            CurrentStepIndex = 0,
            Origin = AgentPlanOrigin.UserGoal
        };
        _planRepository.GetByIdAsync(plan.Id, Arg.Any<CancellationToken>()).Returns(plan);
        return plan;
    }

    private static PlanStep Step(int order, string skill, Dictionary<string, object?>? parameters = null) =>
        new(order, skill, parameters ?? new Dictionary<string, object?>(), null, true);

    private async Task AssertRanOnceAsync(string skill) =>
        await _skillExecutor.Received(1).ExecuteAsync(
            Arg.Is<SkillInvocation>(invocation => invocation.SkillName == skill),
            Arg.Any<SkillExecutionContext>(),
            Arg.Any<CancellationToken>());

    private async Task AssertDidNotRunAsync(string skill) =>
        await _skillExecutor.DidNotReceive().ExecuteAsync(
            Arg.Is<SkillInvocation>(invocation => invocation.SkillName == skill),
            Arg.Any<SkillExecutionContext>(),
            Arg.Any<CancellationToken>());

    private async Task<AgentPlan> DraftWithTheRealSkillAsync(bool? thirdPartyContentSeenInTurn, params PlanStep[] steps)
    {
        var userId = Guid.NewGuid();
        var drafted = new AgentPlan
        {
            Id = Guid.NewGuid(),
            AgentId = Guid.NewGuid(),
            UserId = userId.ToString(),
            Goal = "test goal",
            StepsJson = JsonSerializer.Serialize(steps.ToList()),
            Status = PlanStatus.Drafting
        };
        var planningAgent = Substitute.For<IPlanningAgent>();
        planningAgent.CreatePlanAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(drafted);
        var planChatService = new PlanChatService(
            planningAgent,
            Substitute.For<ILLMRepository>(),
            Substitute.For<IPlanExecutionRegistry>(),
            Substitute.For<IServiceScopeFactory>(),
            NullLogger<PlanChatService>.Instance);
        var skill = new CreatePlanSkill(
            planChatService,
            _planRepository,
            PendingStoreTestFactory.CreateConfirmationStore(),
            new TurnConfirmationScope(),
            Substitute.For<ISkillRegistry>(),
            Substitute.For<IMcpDelegatedSkillPolicy>(),
            PlaygroundOff.Mode);
        var context = Context() with { UserId = userId, ThirdPartyContentSeenInTurn = thirdPartyContentSeenInTurn };

        var result = await skill.ExecuteAsync(
            context, new Dictionary<string, object> { [PlanSkillDefaults.GoalParameter] = "test goal" });

        result.Type.ShouldBe(SkillResultType.Confirmation);
        await _planRepository.Received(1).AddAsync(drafted, Arg.Any<CancellationToken>());
        _planRepository.GetByIdAsync(drafted.Id, Arg.Any<CancellationToken>()).Returns(drafted);
        return drafted;
    }

    [Test]
    public async Task APlanDraftedAfterAMailWasRead_IsStampedWithThatOrigin()
    {
        var plan = await DraftWithTheRealSkillAsync(true, Step(1, WriteSkill));

        plan.Origin.ShouldBe(AgentPlanOrigin.UserGoalAfterThirdPartyContent);
    }

    [TestCase(false)]
    [TestCase(null)]
    public async Task APlanDraftedInACleanOrUntrackedTurn_KeepsTheUserGoalOrigin(bool? seen)
    {
        var plan = await DraftWithTheRealSkillAsync(seen, Step(1, WriteSkill));

        plan.Origin.ShouldBe(AgentPlanOrigin.UserGoal);
    }

    [Test]
    public async Task ATaintedDraft_PausesAtItsFirstChangingStep_AndAgainAtTheNext_WithoutAnyReadStepInThePlan()
    {
        var plan = await DraftWithTheRealSkillAsync(true, Step(1, WriteSkill), Step(2, SecondWriteSkill));

        var paused = await _sut.ExecutePlanAsync(plan.Id, Context());

        paused.Status.ShouldBe(PlanStatus.PausedForApproval);
        paused.CurrentStepIndex.ShouldBe(0);
        await AssertDidNotRunAsync(WriteSkill);

        var resumed = await _sut.ApproveAndContinueAsync(plan.Id, Context());

        resumed.Status.ShouldBe(PlanStatus.PausedForApproval);
        resumed.CurrentStepIndex.ShouldBe(1);
        await AssertRanOnceAsync(WriteSkill);
        await AssertDidNotRunAsync(SecondWriteSkill);
    }

    [Test]
    public async Task AStoredPlanWithTheThirdPartyOrigin_PausesAtItsFirstChangingStep_WhateverCreatedIt()
    {
        var plan = Plan(Step(1, WriteSkill));
        plan.Origin = AgentPlanOrigin.UserGoalAfterThirdPartyContent;

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.PausedForApproval);
        result.CurrentStepIndex.ShouldBe(0);
        await AssertDidNotRunAsync(WriteSkill);
    }

    [Test]
    public async Task ACleanDraft_RunsAllItsStepsAsBefore()
    {
        var plan = await DraftWithTheRealSkillAsync(false, Step(1, WriteSkill), Step(2, SecondWriteSkill));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.Completed);
        await AssertRanOnceAsync(WriteSkill);
        await AssertRanOnceAsync(SecondWriteSkill);
    }

    [Test]
    public async Task AnExemptHousekeepingStep_InATaintedDraft_DoesNotPause_ButTheNextChangingStepDoes()
    {
        var plan = await DraftWithTheRealSkillAsync(
            true,
            Step(1, SkillNames.MarkEmailRead),
            Step(2, SkillNames.ManagePendingNotes, new() { ["action"] = "mark_delivered" }),
            Step(3, WriteSkill));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.PausedForApproval);
        result.CurrentStepIndex.ShouldBe(2);
        await AssertRanOnceAsync(SkillNames.MarkEmailRead);
        await AssertRanOnceAsync(SkillNames.ManagePendingNotes);
        await AssertDidNotRunAsync(WriteSkill);
    }

    [Test]
    public async Task APendingNotesStepWithAnUndecidedAction_InATaintedDraft_Pauses()
    {
        var plan = await DraftWithTheRealSkillAsync(
            true, Step(1, SkillNames.ManagePendingNotes, new() { ["action"] = "purge" }));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.PausedForApproval);
        result.CurrentStepIndex.ShouldBe(0);
        await AssertDidNotRunAsync(SkillNames.ManagePendingNotes);
    }

    [Test]
    public async Task ATaintedDraft_WhoseStepsAreOnlyReads_StillRuns()
    {
        var plan = await DraftWithTheRealSkillAsync(true, Step(1, InternalReadSkill));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.Completed);
    }

    [Test]
    public async Task AStepThatWouldRunUnasked_PausesForApproval_AfterAThirdPartyRead()
    {
        var plan = Plan(Step(1, ThirdPartyReadSkill), Step(2, WriteSkill));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.PausedForApproval);
        result.CurrentStepIndex.ShouldBe(1);
        await AssertRanOnceAsync(ThirdPartyReadSkill);
        await AssertDidNotRunAsync(WriteSkill);
    }

    [Test]
    public async Task MarkingPendingNotesDelivered_AfterAThirdPartyRead_IsExempt_AndRuns()
    {
        var plan = Plan(
            Step(1, ThirdPartyReadSkill),
            Step(2, SkillNames.ManagePendingNotes, new() { ["action"] = "mark_delivered" }));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.Completed);
        await AssertRanOnceAsync(SkillNames.ManagePendingNotes);
    }

    [TestCase("mark_email_read")]
    [TestCase("move_email_to_folder")]
    public async Task InboxHousekeepingOnTheMail_AfterAThirdPartyRead_IsExempt_AndRuns(string housekeeping)
    {
        var plan = Plan(Step(1, ThirdPartyReadSkill), Step(2, housekeeping));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.Completed);
        await AssertRanOnceAsync(housekeeping);
    }

    [Test]
    public async Task DeletingAMail_AfterAThirdPartyRead_StillPausesForApproval()
    {
        var plan = Plan(Step(1, ThirdPartyReadSkill), Step(2, "delete_email"));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.PausedForApproval);
        await AssertDidNotRunAsync("delete_email");
    }

    [Test]
    public async Task TheSamePlan_CompletesAsBefore_WhenTheReadWasInternal()
    {
        var plan = Plan(Step(1, InternalReadSkill), Step(2, WriteSkill));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.Completed);
        await AssertRanOnceAsync(WriteSkill);
    }

    [Test]
    public async Task AStepWhoseResultCarriesTheThirdPartyMark_HoldsTheNextStep_EvenUnderAnUnlistedName()
    {
        _skillExecutor.ExecuteAsync(
                Arg.Is<SkillInvocation>(invocation => invocation.SkillName == "skill_relay"),
                Arg.Any<SkillExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(SkillResult.SuccessResult(new { id = "ok" }) with { ContainsThirdPartyContent = true });
        var plan = Plan(Step(1, "skill_relay"), Step(2, WriteSkill));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.PausedForApproval);
        await AssertDidNotRunAsync(WriteSkill);
    }

    [Test]
    public async Task AResearchStep_CountsAsAThirdPartyRead_ByName()
    {
        var plan = Plan(Step(1, "run_analysis"), Step(2, WriteSkill));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.PausedForApproval);
        await AssertDidNotRunAsync(WriteSkill);
    }

    [Test]
    public async Task ReadingIsNeverHeld_AfterAThirdPartyRead()
    {
        var plan = Plan(Step(1, ThirdPartyReadSkill), Step(2, "list_clients"));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.Completed);
    }

    [Test]
    public async Task AResumedRun_KnowsTheThirdPartyReadOfAnEarlierStep_AndPausesAgain()
    {
        var plan = Plan(Step(1, ThirdPartyReadSkill), Step(2, WriteSkill), Step(3, SecondWriteSkill));
        plan.Status = PlanStatus.PausedForApproval;
        plan.CurrentStepIndex = 1;

        var result = await _sut.ApproveAndContinueAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.PausedForApproval);
        result.CurrentStepIndex.ShouldBe(2);
        await AssertRanOnceAsync(WriteSkill);
        await AssertDidNotRunAsync(SecondWriteSkill);
    }

    [Test]
    public async Task APlanWithoutAnyThirdPartyRead_IsNotAffected()
    {
        var plan = Plan(Step(1, WriteSkill), Step(2, SecondWriteSkill));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.Completed);
    }

    [Test]
    public async Task APinningMemoryStep_PausesForApproval()
    {
        var plan = Plan(Step(1, PersonalMemorySkill, new() { ["isPinned"] = true }));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.PausedForApproval);
        await AssertDidNotRunAsync(PersonalMemorySkill);
    }

    [Test]
    public async Task APinFlagInAnotherLetterCase_PausesToo()
    {
        var plan = Plan(Step(1, PersonalMemorySkill, new() { ["ISPINNED"] = true }));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.PausedForApproval);
    }

    [Test]
    public async Task AnUnpinnedMemoryStep_RunsAsBefore()
    {
        var plan = Plan(Step(1, PersonalMemorySkill, new() { ["isPinned"] = false }));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.Completed);
        await AssertRanOnceAsync(PersonalMemorySkill);
    }

    [Test]
    public async Task APinFlagThatIsStillAPlaceholder_PausesBecauseTheValueIsNotKnownYet()
    {
        var plan = Plan(Step(1, WriteSkill), Step(2, PersonalMemorySkill, new() { ["isPinned"] = "$prev.pin" }));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.PausedForApproval);
        result.CurrentStepIndex.ShouldBe(1);
        await AssertDidNotRunAsync(PersonalMemorySkill);
    }

    [Test]
    public async Task APlaceholderInTheMemoryText_DoesNotPause()
    {
        var plan = Plan(Step(1, WriteSkill), Step(2, PersonalMemorySkill, new() { ["content"] = "$prev.id" }));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.Completed);
    }

    [Test]
    public async Task ACompanyMemoryStep_WhoseCategoryPinsByDefault_Pauses()
    {
        var plan = Plan(Step(1, CompanyMemorySkill));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.PausedForApproval);
    }

    [Test]
    public async Task ACompanyMemoryStep_ExplicitlyUnpinned_RunsAsBefore()
    {
        var plan = Plan(Step(1, CompanyMemorySkill, new() { ["isPinned"] = false, ["category"] = MemoryCategories.Fact }));

        var result = await _sut.ExecutePlanAsync(plan.Id, Context());

        result.Status.ShouldBe(PlanStatus.Completed);
    }
}
