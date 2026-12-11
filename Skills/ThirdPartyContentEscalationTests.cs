// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Truth table of the one rule behind the "ask before changing anything once outside content was read" escalation:
/// only a call that would run unasked (Reversible, Irreversible) is held, only when the turn is known to have read
/// third-party text, and a turn whose state was not tracked (null) keeps the risk-class decision alone. The exemptions are
/// explicit: whole skills without an action parameter (fetch, mark as read, move, restore) and the (skill, action) pairs of
/// the pending-notes skill; any other action value, delete_email and every other mutating skill are held. A guard test
/// reads the action constants of the pending-notes skill and the seeded action list and fails when a new action has not
/// been decided here. Every exempt name must be a real, mutating skill of the seeded catalogue.
/// </summary>

using System.Reflection;
using System.Text.Json;
using Klacks.Api.Application.Skills.Meta;
using Klacks.Api.Domain.Constants;
using Klacks.Api.Domain.Enums;
using Klacks.Api.Domain.Services.Assistant;
using Klacks.UnitTest.Infrastructure.Skills;
using Klacks.UnitTest.TestHelpers;

namespace Klacks.UnitTest.Skills;

[TestFixture]
public class ThirdPartyContentEscalationTests
{
    private const string AnyMutatingSkill = "update_work";
    private const string ActionParameter = "action";

    private static readonly Dictionary<string, object> NoParameters = new();

    private static Dictionary<string, object> Action(object value) => new() { [ActionParameter] = value };

    [TestCase(SkillRiskClass.Reversible, true, true)]
    [TestCase(SkillRiskClass.Irreversible, true, true)]
    [TestCase(SkillRiskClass.ReadOnly, true, false)]
    [TestCase(SkillRiskClass.FillEmptyOnly, true, false)]
    [TestCase(SkillRiskClass.ScenarioGated, true, false)]
    [TestCase(SkillRiskClass.Sensitive, true, false)]
    public void ShouldHold_WhenTheTurnReadThirdPartyContent_HoldsOnlyTheRiskClassesThatWouldRunUnasked(
        SkillRiskClass riskClass, bool seen, bool expected)
    {
        ThirdPartyContentEscalation.ShouldHold(AnyMutatingSkill, NoParameters, riskClass, seen).ShouldBe(expected);
    }

    [TestCase(SkillRiskClass.Reversible)]
    [TestCase(SkillRiskClass.Irreversible)]
    public void ShouldHold_WhenNothingWasRead_NeverHolds(SkillRiskClass riskClass)
    {
        ThirdPartyContentEscalation.ShouldHold(AnyMutatingSkill, NoParameters, riskClass, false).ShouldBeFalse();
    }

    [TestCase(SkillRiskClass.Reversible)]
    [TestCase(SkillRiskClass.Irreversible)]
    public void ShouldHold_WhenTheTurnIsNotTracked_KeepsTheRiskClassDecisionAlone(SkillRiskClass riskClass)
    {
        ThirdPartyContentEscalation.ShouldHold(AnyMutatingSkill, NoParameters, riskClass, null).ShouldBeFalse();
    }

    [TestCase(SkillRiskClass.Reversible)]
    [TestCase(SkillRiskClass.Irreversible)]
    public void ShouldHold_ForAnExemptWholeSkill_NeverHolds(SkillRiskClass riskClass)
    {
        foreach (var skill in ThirdPartyContentEscalation.ExemptWholeSkillNames)
        {
            ThirdPartyContentEscalation.ShouldHold(skill, NoParameters, riskClass, true)
                .ShouldBeFalse($"'{skill}' is exempt from the hold");
        }
    }

    [Test]
    public void ShouldHold_ForTheExemptNamesInAnyCase_NeverHolds()
    {
        ThirdPartyContentEscalation.ShouldHold("MARK_EMAIL_READ", NoParameters, SkillRiskClass.Irreversible, true).ShouldBeFalse();
        ThirdPartyContentEscalation.ShouldHold("Manage_Pending_Notes", Action("mark_delivered"), SkillRiskClass.Irreversible, true)
            .ShouldBeFalse();
    }

    [TestCase("delete_email", SkillRiskClass.Reversible)]
    [TestCase("update_work", SkillRiskClass.Irreversible)]
    [TestCase("add_client_note", SkillRiskClass.Irreversible)]
    [TestCase("send_email", SkillRiskClass.Irreversible)]
    [TestCase(null, SkillRiskClass.Irreversible)]
    [TestCase("", SkillRiskClass.Irreversible)]
    public void ShouldHold_ForAnyOtherMutatingSkill_StillHolds(string? skill, SkillRiskClass riskClass)
    {
        ThirdPartyContentEscalation.ShouldHold(skill, NoParameters, riskClass, true).ShouldBeTrue();
    }

    [TestCase("read")]
    [TestCase("READ")]
    [TestCase(" mark_delivered ")]
    [TestCase("mark_delivered")]
    [TestCase("")]
    [TestCase("   ")]
    public void APendingNotesCallWithADecidedAction_IsNeverHeld(string action)
    {
        ThirdPartyContentEscalation.ShouldHold(SkillNames.ManagePendingNotes, Action(action), SkillRiskClass.Irreversible, true)
            .ShouldBeFalse();
    }

    [Test]
    public void APendingNotesCallWithoutAnActionOrWithoutParameters_ReadsLikeTheSkillDoes_AndIsNeverHeld()
    {
        ThirdPartyContentEscalation.ShouldHold(SkillNames.ManagePendingNotes, NoParameters, SkillRiskClass.Irreversible, true)
            .ShouldBeFalse();
        ThirdPartyContentEscalation.ShouldHold(SkillNames.ManagePendingNotes, null, SkillRiskClass.Irreversible, true)
            .ShouldBeFalse();
    }

    [Test]
    public void APendingNotesActionFromAJsonElement_IsReadLikeAString()
    {
        var delivered = Action(JsonSerializer.SerializeToElement("mark_delivered"));
        var unknown = Action(JsonSerializer.SerializeToElement("purge"));

        ThirdPartyContentEscalation.ShouldHold(SkillNames.ManagePendingNotes, delivered, SkillRiskClass.Irreversible, true)
            .ShouldBeFalse();
        ThirdPartyContentEscalation.ShouldHold(SkillNames.ManagePendingNotes, unknown, SkillRiskClass.Irreversible, true)
            .ShouldBeTrue();
    }

    [TestCase("purge")]
    [TestCase("delete")]
    [TestCase("mark_all_delivered")]
    [TestCase("readx")]
    public void APendingNotesCallWithAnUndecidedAction_IsHeld(string action)
    {
        ThirdPartyContentEscalation.ShouldHold(SkillNames.ManagePendingNotes, Action(action), SkillRiskClass.Irreversible, true)
            .ShouldBeTrue();
    }

    [Test]
    public void TheExemptions_AreExactlyTheOnesTheOwnerDecided()
    {
        ThirdPartyContentEscalation.ExemptWholeSkillNames.OrderBy(name => name, StringComparer.Ordinal).ShouldBe(
            new[]
            {
                SkillNames.FetchNewEmails,
                SkillNames.MarkEmailRead,
                SkillNames.MoveEmailToFolder,
                SkillNames.RestoreEmail
            }.OrderBy(name => name, StringComparer.Ordinal));
        ThirdPartyContentEscalation.ExemptWholeSkillNames.ShouldNotContain("delete_email");

        ThirdPartyContentEscalation.ExemptActionsBySkill.Keys.ShouldBe(new[] { SkillNames.ManagePendingNotes });
        ThirdPartyContentEscalation.ExemptActionsBySkill[SkillNames.ManagePendingNotes].OrderBy(a => a, StringComparer.Ordinal)
            .ShouldBe(new[] { ReadOnlySkillActions.AbsentAction, PendingNotesActions.MarkDelivered, PendingNotesActions.Read }
                .OrderBy(a => a, StringComparer.Ordinal));
    }

    [Test]
    public void EveryActionOfThePendingNotesSkill_HasBeenDecidedHere()
    {
        var actions = typeof(PendingNotesActions)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral)
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToList();

        actions.ShouldNotBeEmpty();
        var exempt = ThirdPartyContentEscalation.ExemptActionsBySkill[SkillNames.ManagePendingNotes];
        foreach (var action in actions)
        {
            exempt.ShouldContain(
                action,
                $"'{action}' is a new action of {SkillNames.ManagePendingNotes}: decide whether it may run after outside content " +
                "was read, add it to ThirdPartyContentEscalation.ExemptActions when it may, and say so in this test when it must not");
        }
    }

    [Test]
    public void TheSeededActionListOfThePendingNotesSkill_IsExactlyTheDecidedActions()
    {
        var seeded = SeededParameter(SkillNames.ManagePendingNotes, ActionParameter)!.Value.GetProperty("enumValues")
            .EnumerateArray().Select(value => value.GetString()!).OrderBy(a => a, StringComparer.Ordinal).ToList();

        seeded.ShouldBe(new[] { PendingNotesActions.MarkDelivered, PendingNotesActions.Read }.OrderBy(a => a, StringComparer.Ordinal));
    }

    [Test]
    public void TheWholeSkillExemptions_HaveNoActionParameter_SoNoDestructiveActionHidesBehindThem()
    {
        foreach (var name in ThirdPartyContentEscalation.ExemptWholeSkillNames)
        {
            SeededParameter(name, ActionParameter).ShouldBeNull($"'{name}' is exempt as a whole skill but takes an action parameter");
        }
    }

    [Test]
    public void EveryExemptName_IsARealSkillOfTheSeededCatalogue_ThatRunsUnaskedAtTheDefaultLevel()
    {
        var catalogue = SkillSeedCatalog.EnabledSkills().ToDictionary(skill => skill.Name, StringComparer.OrdinalIgnoreCase);
        var classifier = new SkillRiskClassifier();

        foreach (var name in ExemptNames())
        {
            catalogue.ContainsKey(name).ShouldBeTrue($"'{name}' is exempt but no longer exists in the seeded skill catalogue");
            new[] { SkillRiskClass.Reversible, SkillRiskClass.Irreversible }.ShouldContain(
                classifier.Classify(SkillSeedCatalog.ToDescriptor(catalogue[name])),
                $"'{name}' would not be held anyway; remove it from the exemption list");
        }
    }

    [Test]
    public void EveryExemptName_IsOnTheThirdPartyTier_SoTheExemptionHasSomethingToExempt()
    {
        foreach (var name in ExemptNames())
        {
            UntrustedSkillOutputs.IsThirdPartyAuthored(name).ShouldBeTrue($"'{name}' is exempt but not a third-party skill");
        }
    }

    private static IEnumerable<string> ExemptNames() =>
        ThirdPartyContentEscalation.ExemptWholeSkillNames.Concat(ThirdPartyContentEscalation.ExemptActionsBySkill.Keys);

    private static JsonElement? SeededParameter(string skillName, string parameterName)
    {
        var path = RepositoryRootLocator.RequireFile(
            ["Klacks.Api", "Application", "Skills", "Definitions", "skill-seeds.json"]);
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var skill = document.RootElement.GetProperty("skills").EnumerateArray()
            .Single(element => string.Equals(element.GetProperty("name").GetString(), skillName, StringComparison.OrdinalIgnoreCase));
        foreach (var parameter in skill.GetProperty("parameters").EnumerateArray())
        {
            if (string.Equals(parameter.GetProperty("name").GetString(), parameterName, StringComparison.OrdinalIgnoreCase))
            {
                return parameter.Clone();
            }
        }

        return null;
    }
}
