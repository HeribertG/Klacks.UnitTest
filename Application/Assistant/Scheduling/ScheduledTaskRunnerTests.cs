// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Unit tests for ScheduledTaskRunner: it fires due tasks, skips stale ones, runs skills under the
/// owner's identity with the autonomy gate bypassed, always stashes a durable pending note and only
/// acknowledges it after a successful live send, and records the outcome; a lost claim does nothing. Skill actions the unattended policy refuses disable
/// the task instead of running, while reminders never consult the policy at all. The refusals that do
/// NOT disable are the ones whose cause the owner can fix from the outside - a missing irreversible
/// opt-in and a too-low autonomy level: they pause the task, leaving the owner's IsEnabled intent and
/// the schedule intact. Since the policy states cause and remedy only, the runner is also what appends
/// the sentence naming the follow-up it applied, so a paused task cannot read like a disabled one.
/// </summary>

using Klacks.Api.Application.Services.Assistant.Scheduling;
using Klacks.Api.Domain.Constants;
using Klacks.Api.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Klacks.UnitTest.Application.Assistant.Scheduling;

[TestFixture]
public class ScheduledTaskRunnerTests
{
    private IScheduledTaskRepository _repository = null!;
    private ISkillExecutor _skillExecutor = null!;
    private IAssistantNotificationService _notification = null!;
    private IPendingUserNoteRepository _pendingNotes = null!;
    private IAgentRepository _agentRepository = null!;
    private IUnattendedSkillPolicy _unattendedPolicy = null!;
    private IAgentAutonomyPreferenceRepository _autonomyRepository = null!;
    private IInternalTokenIssuer _tokenIssuer = null!;
    private ScheduledTaskRunner _runner = null!;
    private List<PendingUserNote> _stashedNotes = null!;

    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid AgentGuid = Guid.NewGuid();

    private const string IrreversibleRefusal =
        "Skill 'update_client' is classified as irreversible and does not run unattended unless this " +
        "task explicitly opts in.";

    private const string AutonomyRefusal =
        "Skill 'update_client' is classified as Irreversible and needs autonomy level Autonomous or " +
        "higher to run unattended even with the opt-in, but the owner is at Assisted.";

    private const string PauseFollowUpFragment = "paused, not disabled";
    private const string DisableFollowUpFragment = "was disabled and its schedule dropped";

    [SetUp]
    public void SetUp()
    {
        _repository = Substitute.For<IScheduledTaskRepository>();
        _skillExecutor = Substitute.For<ISkillExecutor>();
        _notification = Substitute.For<IAssistantNotificationService>();
        _pendingNotes = Substitute.For<IPendingUserNoteRepository>();
        _agentRepository = Substitute.For<IAgentRepository>();
        _unattendedPolicy = Substitute.For<IUnattendedSkillPolicy>();
        _autonomyRepository = Substitute.For<IAgentAutonomyPreferenceRepository>();
        _tokenIssuer = Substitute.For<IInternalTokenIssuer>();

        _stashedNotes = new List<PendingUserNote>();
        _pendingNotes.When(r => r.AddAsync(Arg.Any<PendingUserNote>(), Arg.Any<CancellationToken>()))
            .Do(ci => _stashedNotes.Add(ci.ArgAt<PendingUserNote>(0)));

        _repository.TryClaimAsync(Arg.Any<Guid>(), Arg.Any<DateTime?>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _agentRepository.GetDefaultAgentAsync(Arg.Any<CancellationToken>())
            .Returns(new Agent { Id = AgentGuid });
        _unattendedPolicy.Decide(Arg.Any<UnattendedSkillRequest>())
            .Returns(UnattendedSkillDecision.Allow());
        _tokenIssuer.IssueForOwnerAsync(Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(InternalTokenResult.Issued(new BearerToken("owner-jwt"), new[] { Roles.Authorised }));

        _runner = new ScheduledTaskRunner(
            _repository,
            _skillExecutor,
            _notification,
            _pendingNotes,
            _agentRepository,
            _unattendedPolicy,
            _autonomyRepository,
            _tokenIssuer,
            Substitute.For<ILogger<ScheduledTaskRunner>>());
    }

    private ScheduledTask Reminder(DateTime nextRunUtc) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Weekly coverage",
        CronExpression = "0 8 * * 1",
        TimeZoneId = "Europe/Zurich",
        ActionType = ScheduledTaskActionTypes.Reminder,
        MessageText = "Check next week's coverage",
        OwnerUserId = Owner,
        OwnerUserName = "alice",
        IsEnabled = true,
        NextRunUtc = nextRunUtc
    };

    private ScheduledTask SkillTask(string skillName)
    {
        var task = Reminder(DateTime.UtcNow.AddMinutes(-1));
        task.ActionType = ScheduledTaskActionTypes.Skill;
        task.SkillName = skillName;
        task.MessageText = null;
        return task;
    }

    private void Due(params ScheduledTask[] tasks) =>
        _repository.GetDueAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(tasks.ToList());

    [Test]
    public async Task RunDueAsync_FiresReminder_DeliversLive_AndRecordsOk()
    {
        var task = Reminder(DateTime.UtcNow.AddMinutes(-1));
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);

        await _runner.RunDueAsync();

        await _notification.Received(1).SendProactiveMessageAsync(
            Owner.ToString(), Arg.Is<string>(m => m.Contains("Check next week's coverage")));
        await _repository.Received(1).UpdateAsync(
            Arg.Is<ScheduledTask>(t => t.LastStatus == ScheduledTaskRunStatus.Ok && t.RunCount == 1 && t.NextRunUtc != null),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RunDueAsync_OfflineOwner_StashesPendingNote()
    {
        var task = Reminder(DateTime.UtcNow.AddMinutes(-1));
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(false);

        await _runner.RunDueAsync();

        await _notification.DidNotReceive().SendProactiveMessageAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>());
        await _pendingNotes.Received(1).AddAsync(
            Arg.Is<PendingUserNote>(n => n.UserId == Owner && n.Content.Contains("Check next week's coverage")),
            Arg.Any<CancellationToken>());
        await _pendingNotes.DidNotReceive().MarkDeliveredAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RunDueAsync_OwnerReportedConnected_ButLiveSendFails_KeepsTheNotePending()
    {
        var task = Reminder(DateTime.UtcNow.AddMinutes(-1));
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);
        _notification.SendProactiveMessageAsync(Owner.ToString(), Arg.Any<string>())
            .Returns<Task>(_ => throw new InvalidOperationException("stale presence, no live connection"));

        await _runner.RunDueAsync();

        _stashedNotes.Count.ShouldBe(1);
        _stashedNotes[0].UserId.ShouldBe(Owner);
        _stashedNotes[0].Content.ShouldContain("Check next week's coverage");
        await _pendingNotes.DidNotReceive().MarkDeliveredAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RunDueAsync_ConnectedOwner_HasExactlyThatStashedNoteAcknowledged()
    {
        var task = Reminder(DateTime.UtcNow.AddMinutes(-1));
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);

        await _runner.RunDueAsync();

        var note = _stashedNotes.Single(n => n.UserId == Owner);
        note.Id.ShouldNotBe(Guid.Empty);
        await _pendingNotes.Received(1).MarkDeliveredAsync(
            AgentGuid,
            Owner,
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 1 && ids.Contains(note.Id)),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RunDueAsync_StaleOccurrence_SkippedWithoutDelivery()
    {
        var task = Reminder(DateTime.UtcNow.AddHours(-1));
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);

        await _runner.RunDueAsync();

        await _notification.DidNotReceive().SendProactiveMessageAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>());
        await _repository.Received(1).UpdateAsync(
            Arg.Is<ScheduledTask>(t => t.LastStatus == ScheduledTaskRunStatus.Skipped && t.RunCount == 0),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RunDueAsync_SkillAction_RunsUnderOwnerWithGateBypassed()
    {
        var task = Reminder(DateTime.UtcNow.AddMinutes(-1));
        task.ActionType = ScheduledTaskActionTypes.Skill;
        task.SkillName = "get_user_context";
        task.MessageText = null;
        task.OwnerPermissionsCsv = "CanViewClients,CanEditClients";
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);
        _skillExecutor.ExecuteAsync(Arg.Any<SkillInvocation>(), Arg.Any<SkillExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(SkillResult.SuccessResult(null, "Report ready"));

        await _runner.RunDueAsync();

        await _skillExecutor.Received(1).ExecuteAsync(
            Arg.Is<SkillInvocation>(i => i.SkillName == "get_user_context"),
            Arg.Is<SkillExecutionContext>(c =>
                c.BypassAutonomyGate &&
                c.UserId == Owner &&
                c.AccessToken!.Value == "owner-jwt" &&
                c.UserPermissions.Contains("CanViewClients")),
            Arg.Any<CancellationToken>());
        await _notification.Received(1).SendProactiveMessageAsync(
            Owner.ToString(), Arg.Is<string>(m => m.Contains("Report ready")));
    }

    // A scheduled skill runs without an HTTP request. Until 2026-10-01 visibility checks therefore saw no user
    // and treated the run as an unrestricted system job, although a group-restricted owner had scheduled it.
    [Test]
    public async Task RunDueAsync_SkillAction_RunsWithTheOwnerAsAmbientExecutionPrincipal()
    {
        var task = Reminder(DateTime.UtcNow.AddMinutes(-1));
        task.ActionType = ScheduledTaskActionTypes.Skill;
        task.SkillName = "get_user_context";
        task.MessageText = null;
        Due(task);
        string? principalDuringRun = null;
        _skillExecutor.ExecuteAsync(Arg.Any<SkillInvocation>(), Arg.Any<SkillExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                principalDuringRun = Klacks.Api.Domain.Common.ExecutionPrincipal.CurrentUserId;
                return SkillResult.SuccessResult(null, "done");
            });

        await _runner.RunDueAsync();

        principalDuringRun.ShouldBe(Owner.ToString());
        Klacks.Api.Domain.Common.ExecutionPrincipal.CurrentUserId.ShouldBeNull();
    }

    [Test]
    public async Task RunDueAsync_SkillAction_RightsComeFromCurrentRoles_NotTheFrozenCsv()
    {
        var task = Reminder(DateTime.UtcNow.AddMinutes(-1));
        task.ActionType = ScheduledTaskActionTypes.Skill;
        task.SkillName = "get_user_context";
        task.MessageText = null;
        // The frozen CSV still claims admin rights; the owner has since been downgraded to User.
        task.OwnerPermissionsCsv = "Admin,CanDeleteClients";
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);
        _tokenIssuer.IssueForOwnerAsync(Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(InternalTokenResult.Issued(new BearerToken("owner-jwt"), new[] { Roles.User }));
        _skillExecutor.ExecuteAsync(Arg.Any<SkillInvocation>(), Arg.Any<SkillExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(SkillResult.SuccessResult(null, "done"));

        await _runner.RunDueAsync();

        await _skillExecutor.Received(1).ExecuteAsync(
            Arg.Any<SkillInvocation>(),
            Arg.Is<SkillExecutionContext>(c =>
                !c.UserPermissions.Contains(Roles.Admin) &&
                !c.UserPermissions.Contains(Permissions.CanDeleteClients) &&
                c.UserPermissions.Contains(Permissions.CanViewClients)),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RunDueAsync_TaskAuthoredOverMcp_CapsTokenAtAuthorisedAndCarriesAccessMode()
    {
        var task = SkillTask("get_user_context");
        task.ExternalAgentAccessMode = PersonalAccessTokenAccessMode.Write;
        Due(task);
        _skillExecutor.ExecuteAsync(Arg.Any<SkillInvocation>(), Arg.Any<SkillExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(SkillResult.SuccessResult(null, "done"));

        await _runner.RunDueAsync();

        await _tokenIssuer.Received(1).IssueForOwnerAsync(Owner, Roles.Authorised, Arg.Any<CancellationToken>());
        await _skillExecutor.Received(1).ExecuteAsync(
            Arg.Any<SkillInvocation>(),
            Arg.Is<SkillExecutionContext>(c => c.ExternalAgentAccessMode == PersonalAccessTokenAccessMode.Write),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RunDueAsync_TaskAuthoredInChat_MintsWithoutCeilingAndWithoutAccessMode()
    {
        var task = SkillTask("get_user_context");
        Due(task);
        _skillExecutor.ExecuteAsync(Arg.Any<SkillInvocation>(), Arg.Any<SkillExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(SkillResult.SuccessResult(null, "done"));

        await _runner.RunDueAsync();

        await _tokenIssuer.Received(1).IssueForOwnerAsync(Owner, null, Arg.Any<CancellationToken>());
        await _skillExecutor.Received(1).ExecuteAsync(
            Arg.Any<SkillInvocation>(),
            Arg.Is<SkillExecutionContext>(c => c.ExternalAgentAccessMode == null),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RunDueAsync_NoTokenForOwner_ReportsTheReasonAndKeepsTheTaskEnabled()
    {
        var task = Reminder(DateTime.UtcNow.AddMinutes(-1));
        task.ActionType = ScheduledTaskActionTypes.Skill;
        task.SkillName = "get_user_context";
        task.MessageText = null;
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);
        _tokenIssuer.IssueForOwnerAsync(Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(InternalTokenResult.Refused("the owner account is locked out"));

        await _runner.RunDueAsync();

        await _skillExecutor.DidNotReceive().ExecuteAsync(
            Arg.Any<SkillInvocation>(), Arg.Any<SkillExecutionContext>(), Arg.Any<CancellationToken>());
        await _repository.Received(1).UpdateAsync(
            Arg.Is<ScheduledTask>(t =>
                t.LastStatus == ScheduledTaskRunStatus.Error &&
                t.IsEnabled &&
                t.NextRunUtc != null),
            Arg.Any<CancellationToken>());
        await _notification.Received(1).SendProactiveMessageAsync(
            Owner.ToString(), Arg.Is<string>(m => m.Contains("locked out")));
    }

    [Test]
    public async Task RunDueAsync_Reminder_NeedsNoToken()
    {
        var task = Reminder(DateTime.UtcNow.AddMinutes(-1));
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);

        await _runner.RunDueAsync();

        await _tokenIssuer.DidNotReceive().IssueForOwnerAsync(
            Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RunDueAsync_LostClaim_DoesNothing()
    {
        var task = Reminder(DateTime.UtcNow.AddMinutes(-1));
        Due(task);
        _repository.TryClaimAsync(Arg.Any<Guid>(), Arg.Any<DateTime?>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(false);

        await _runner.RunDueAsync();

        await _notification.DidNotReceive().SendProactiveMessageAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>());
        await _repository.DidNotReceive().UpdateAsync(Arg.Any<ScheduledTask>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RunDueAsync_SkillAction_RefusedByPolicy_DisablesTaskWithoutRunningTheSkill()
    {
        var task = Reminder(DateTime.UtcNow.AddMinutes(-1));
        task.ActionType = ScheduledTaskActionTypes.Skill;
        task.SkillName = "delete_client";
        task.MessageText = null;
        task.OwnerPermissionsCsv = null;
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);
        _unattendedPolicy.Decide(Arg.Any<UnattendedSkillRequest>())
            .Returns(UnattendedSkillDecision.Deny(
                "Owner permissions were never frozen.", UnattendedDenyReason.NoPermissions));

        await _runner.RunDueAsync();

        await _skillExecutor.DidNotReceive().ExecuteAsync(
            Arg.Any<SkillInvocation>(), Arg.Any<SkillExecutionContext>(), Arg.Any<CancellationToken>());
        await _repository.Received(1).UpdateAsync(
            Arg.Is<ScheduledTask>(t =>
                t.LastStatus == ScheduledTaskRunStatus.Error &&
                !t.IsEnabled &&
                t.NextRunUtc == null),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RunDueAsync_SkillAction_RefusedByPolicy_TellsTheOwnerWhy()
    {
        var task = Reminder(DateTime.UtcNow.AddMinutes(-1));
        task.ActionType = ScheduledTaskActionTypes.Skill;
        task.SkillName = "delete_client";
        task.MessageText = null;
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);
        _unattendedPolicy.Decide(Arg.Any<UnattendedSkillRequest>())
            .Returns(UnattendedSkillDecision.Deny(
                "Skill 'delete_client' is now classified as sensitive.", UnattendedDenyReason.SensitiveSkill));

        await _runner.RunDueAsync();

        await _notification.Received(1).SendProactiveMessageAsync(
            Owner.ToString(), Arg.Is<string>(m => m.Contains("classified as sensitive")));
    }

    [Test]
    public async Task RunDueAsync_Reminder_WithoutFrozenPermissions_StillFires()
    {
        var task = Reminder(DateTime.UtcNow.AddMinutes(-1));
        task.OwnerPermissionsCsv = null;
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);

        await _runner.RunDueAsync();

        _unattendedPolicy.DidNotReceive().Decide(Arg.Any<UnattendedSkillRequest>());
        await _repository.Received(1).UpdateAsync(
            Arg.Is<ScheduledTask>(t => t.LastStatus == ScheduledTaskRunStatus.Ok && t.IsEnabled),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RunDueAsync_MaxRunsReached_DisablesTask()
    {
        var task = Reminder(DateTime.UtcNow.AddMinutes(-1));
        task.MaxRuns = 1;
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);

        await _runner.RunDueAsync();

        await _repository.Received(1).UpdateAsync(
            Arg.Is<ScheduledTask>(t => !t.IsEnabled && t.NextRunUtc == null && t.RunCount == 1),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RunDueAsync_SkillAction_RefusedForAMissingIrreversibleOptIn_PausesInsteadOfDisabling()
    {
        var task = SkillTask("update_client");
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);
        _unattendedPolicy.Decide(Arg.Any<UnattendedSkillRequest>())
            .Returns(UnattendedSkillDecision.Deny(
                IrreversibleRefusal, UnattendedDenyReason.IrreversibleWithoutOptIn));

        await _runner.RunDueAsync();

        await _skillExecutor.DidNotReceive().ExecuteAsync(
            Arg.Any<SkillInvocation>(), Arg.Any<SkillExecutionContext>(), Arg.Any<CancellationToken>());
        await _repository.Received(1).UpdateAsync(
            Arg.Is<ScheduledTask>(t =>
                t.IsPaused &&
                t.PausedReason!.Contains(IrreversibleRefusal) &&
                t.PausedReason!.Contains(PauseFollowUpFragment) &&
                t.IsEnabled &&
                t.NextRunUtc != null &&
                t.RunCount == 0 &&
                t.LastStatus == ScheduledTaskRunStatus.Error),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RunDueAsync_SkillAction_RefusedForATooLowAutonomyLevel_PausesInsteadOfDestroyingTheTask()
    {
        var task = SkillTask("update_client");
        task.AllowIrreversibleUnattended = true;
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);
        _unattendedPolicy.Decide(Arg.Any<UnattendedSkillRequest>())
            .Returns(UnattendedSkillDecision.Deny(
                AutonomyRefusal, UnattendedDenyReason.AutonomyLevelTooLow));

        await _runner.RunDueAsync();

        await _skillExecutor.DidNotReceive().ExecuteAsync(
            Arg.Any<SkillInvocation>(), Arg.Any<SkillExecutionContext>(), Arg.Any<CancellationToken>());
        await _repository.Received(1).UpdateAsync(
            Arg.Is<ScheduledTask>(t =>
                t.IsPaused &&
                t.IsEnabled &&
                t.NextRunUtc != null &&
                t.PausedReason!.Contains(AutonomyRefusal)),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RunDueAsync_SkillAction_PausedTask_TellsTheOwnerHowToResumeIt()
    {
        var task = SkillTask("update_client");
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);
        _unattendedPolicy.Decide(Arg.Any<UnattendedSkillRequest>())
            .Returns(UnattendedSkillDecision.Deny(
                IrreversibleRefusal, UnattendedDenyReason.IrreversibleWithoutOptIn));

        await _runner.RunDueAsync();

        await _notification.Received(1).SendProactiveMessageAsync(
            Owner.ToString(),
            Arg.Is<string>(m =>
                m.Contains(IrreversibleRefusal) &&
                m.Contains(PauseFollowUpFragment) &&
                m.Contains("same name")));
    }

    [Test]
    public async Task RunDueAsync_SkillAction_DisabledTask_SaysSoInsteadOfPromisingAResume()
    {
        var task = SkillTask("delete_client");
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);
        _unattendedPolicy.Decide(Arg.Any<UnattendedSkillRequest>())
            .Returns(UnattendedSkillDecision.Deny(
                "Skill 'delete_client' is now classified as sensitive.", UnattendedDenyReason.SensitiveSkill));

        await _runner.RunDueAsync();

        await _notification.Received(1).SendProactiveMessageAsync(
            Owner.ToString(),
            Arg.Is<string>(m =>
                m.Contains(DisableFollowUpFragment) &&
                !m.Contains(PauseFollowUpFragment)));
    }

    [Test]
    public async Task RunDueAsync_SkillAction_RefusedForAMissingIrreversibleOptIn_StashesADurableNoteForTheOwner()
    {
        var task = SkillTask("update_client");
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(false);
        _unattendedPolicy.Decide(Arg.Any<UnattendedSkillRequest>())
            .Returns(UnattendedSkillDecision.Deny(
                IrreversibleRefusal, UnattendedDenyReason.IrreversibleWithoutOptIn));

        await _runner.RunDueAsync();

        await _pendingNotes.Received(1).AddAsync(
            Arg.Is<PendingUserNote>(n => n.UserId == Owner && n.Content.Contains(IrreversibleRefusal)),
            Arg.Any<CancellationToken>());
    }

    // The stored PausedReason is capped at 500 characters and the resume instruction sits at its TAIL,
    // which is exactly the half an owner reads back later through list_recurring_tasks. This pins that
    // the longest refusal the policy can actually produce still fits, so a future wording change that
    // pushes it over the cap fails here instead of silently swallowing the advice.
    [Test]
    public async Task RunDueAsync_LongestRefusal_KeepsTheResumeAdviceInsideTheStoredReason()
    {
        var task = SkillTask("bundle_nearby_time_range_shifts_into_container");
        task.AllowIrreversibleUnattended = true;
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);
        _unattendedPolicy.Decide(Arg.Any<UnattendedSkillRequest>())
            .Returns(UnattendedSkillDecision.Deny(
                "Skill 'bundle_nearby_time_range_shifts_into_container' is classified as Irreversible and " +
                "needs autonomy level Autonomous or higher to run unattended even with the opt-in, but the " +
                "owner is at FullyAutonomous. Raise the autonomy level to Autonomous or higher.",
                UnattendedDenyReason.AutonomyLevelTooLow));

        await _runner.RunDueAsync();

        await _repository.Received(1).UpdateAsync(
            Arg.Is<ScheduledTask>(t => t.IsPaused && t.PausedReason!.Contains("same name")),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RunDueAsync_SkillAction_RefusedAsSensitive_StillDisablesAndNeverPauses()
    {
        var task = SkillTask("delete_client");
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);
        _unattendedPolicy.Decide(Arg.Any<UnattendedSkillRequest>())
            .Returns(UnattendedSkillDecision.Deny(
                "Skill 'delete_client' is now classified as sensitive.", UnattendedDenyReason.SensitiveSkill));

        await _runner.RunDueAsync();

        await _repository.Received(1).UpdateAsync(
            Arg.Is<ScheduledTask>(t => !t.IsEnabled && !t.IsPaused && t.PausedReason == null && t.NextRunUtc == null),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RunDueAsync_SkillAction_AsksThePolicyWithTheOwnersLevelTheScheduledKindAndTheTasksOptIn()
    {
        var task = SkillTask("update_client");
        task.AllowIrreversibleUnattended = true;
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);
        _autonomyRepository.GetAsync(Owner.ToString(), Arg.Any<CancellationToken>())
            .Returns(new AgentAutonomyPreferenceRow { UserId = Owner.ToString(), Level = AutonomyLevel.FullyAutonomous });
        _skillExecutor.ExecuteAsync(Arg.Any<SkillInvocation>(), Arg.Any<SkillExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(SkillResult.SuccessResult(null, "done"));

        await _runner.RunDueAsync();

        _unattendedPolicy.Received(1).Decide(Arg.Is<UnattendedSkillRequest>(r =>
            r.SkillName == "update_client" &&
            r.AutonomyLevel == AutonomyLevel.FullyAutonomous &&
            r.ExecutionKind == UnattendedExecutionKind.ScheduledTask &&
            r.AllowIrreversibleUnattended));
    }

    [Test]
    public async Task RunDueAsync_SkillAction_HandsTheTaskParametersToTheUnattendedPolicy()
    {
        var task = SkillTask("add_personal_memory");
        task.ParametersJson = "{\"isPinned\":true}";
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);
        _skillExecutor.ExecuteAsync(Arg.Any<SkillInvocation>(), Arg.Any<SkillExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(SkillResult.SuccessResult(null, "done"));

        await _runner.RunDueAsync();

        _unattendedPolicy.Received(1).Decide(Arg.Is<UnattendedSkillRequest>(r =>
            r.SkillName == "add_personal_memory" && r.Parameters != null && r.Parameters.ContainsKey("isPinned")));
    }

    [Test]
    public async Task RunDueAsync_SkillAction_WithoutAnAutonomyRow_FallsBackToTheSystemDefaultLevel()
    {
        var task = SkillTask("update_client");
        Due(task);
        _notification.IsUserConnectedAsync(Owner.ToString()).Returns(true);
        _skillExecutor.ExecuteAsync(Arg.Any<SkillInvocation>(), Arg.Any<SkillExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(SkillResult.SuccessResult(null, "done"));

        await _runner.RunDueAsync();

        _unattendedPolicy.Received(1).Decide(
            Arg.Is<UnattendedSkillRequest>(r => r.AutonomyLevel == AutonomyDefaults.DefaultLevel));
    }
}
