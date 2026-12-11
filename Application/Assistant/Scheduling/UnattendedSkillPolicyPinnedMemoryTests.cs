// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// A memory write that pins is never run unattended (it is a standing instruction for every later prompt, and nobody is
/// there to confirm it), judged by the same PinnedMemoryWriteRule as the chat gate: a pinning write and a memory-writing
/// skill whose arguments the caller did not hand over are refused like a sensitive skill, an explicitly unpinned write is
/// judged by its risk class as before, and update_ai_memory is sensitive as a whole. Real classifier, substituted registry.
/// </summary>

using Klacks.Api.Application.Services.Assistant.Scheduling;
using Klacks.Api.Application.Skills.Meta;

namespace Klacks.UnitTest.Application.Assistant.Scheduling;

[TestFixture]
public class UnattendedSkillPolicyPinnedMemoryTests
{
    private static readonly IReadOnlyList<string> OwnerPermissions = new[] { "CanViewClients", "CanEditClients" };

    private ISkillRegistry _registry = null!;
    private UnattendedSkillPolicy _policy = null!;

    [SetUp]
    public void SetUp()
    {
        _registry = Substitute.For<ISkillRegistry>();
        _policy = new UnattendedSkillPolicy(_registry, new SkillRiskClassifier());
    }

    private void Known(string name) =>
        _registry.GetSkillByName(name).Returns(new SkillDescriptor(
            name, "test skill", SkillCategory.Crud, [], [], [], null));

    private static UnattendedSkillRequest Request(string skillName, Dictionary<string, object>? parameters) => new(
        skillName,
        OwnerPermissions,
        AutonomyLevel.FullyAutonomous,
        UnattendedExecutionKind.ScheduledTask,
        AllowIrreversibleUnattended: true,
        parameters);

    [TestCase("add_personal_memory")]
    [TestCase("add_ai_memory")]
    public void APinningMemoryWrite_IsRefusedLikeASensitiveSkill(string skill)
    {
        Known(skill);

        var decision = _policy.Decide(Request(skill, new Dictionary<string, object> { ["isPinned"] = true }));

        decision.Allowed.ShouldBeFalse();
        decision.DenyReason.ShouldBe(UnattendedDenyReason.SensitiveSkill);
    }

    [TestCase("add_personal_memory")]
    [TestCase("add_ai_memory")]
    public void AMemoryWrite_WithoutItsArguments_IsRefused_BecauseThePinCannotBeJudged(string skill)
    {
        Known(skill);

        var decision = _policy.Decide(Request(skill, null));

        decision.Allowed.ShouldBeFalse();
        decision.DenyReason.ShouldBe(UnattendedDenyReason.SensitiveSkill);
    }

    [Test]
    public void ACompanyMemoryWrite_WhoseCategoryPinsByDefault_IsRefused()
    {
        Known("add_ai_memory");

        var decision = _policy.Decide(Request("add_ai_memory", new Dictionary<string, object>()));

        decision.DenyReason.ShouldBe(UnattendedDenyReason.SensitiveSkill);
    }

    [TestCase("add_personal_memory")]
    [TestCase("add_ai_memory")]
    public void AnExplicitlyUnpinnedMemoryWrite_IsJudgedByItsRiskClassAsBefore(string skill)
    {
        Known(skill);

        var decision = _policy.Decide(Request(skill, new Dictionary<string, object> { ["isPinned"] = false }));

        decision.Allowed.ShouldBeTrue(decision.Reason);
    }

    [Test]
    public void UpdatingACompanyMemory_IsRefusedAsSensitive_WhateverTheArguments()
    {
        Known("update_ai_memory");

        var decision = _policy.Decide(Request("update_ai_memory", new Dictionary<string, object> { ["isPinned"] = false }));

        decision.Allowed.ShouldBeFalse();
        decision.DenyReason.ShouldBe(UnattendedDenyReason.SensitiveSkill);
    }

    [Test]
    public void ASkillThatCannotPin_IsNotAffectedByTheMissingArguments()
    {
        Known("update_client");

        var decision = _policy.Decide(Request("update_client", null));

        decision.Allowed.ShouldBeTrue(decision.Reason);
    }
}
