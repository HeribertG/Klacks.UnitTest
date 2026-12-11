// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// A memory write that pins is a standing instruction channel (the entry is rendered into every later prompt), so the REAL
/// gate with the REAL classifier holds it for confirmation at every level, including Autonomous and FullyAutonomous, while
/// an unpinned write keeps running as the assistant's own bookkeeping. The pin is judged by PinnedMemoryWriteRule, the same
/// rule the skills store it with, also for values that arrive as JsonElement, and fails closed for a company-wide write
/// whose category pins by default. update_ai_memory can rewrite an already pinned row, so it is held as a whole.
/// </summary>

using System.Text.Json;
using Klacks.Api.Application.Services.Assistant.Autonomy;
using Klacks.Api.Application.Skills.Meta;
using Klacks.Api.Domain.Constants;
using Klacks.Api.Domain.Enums;
using Klacks.Api.Domain.Interfaces.Assistant;
using Klacks.Api.Domain.Models.Assistant;
using Klacks.UnitTest.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Klacks.UnitTest.Skills;

[TestFixture]
public class AutonomyGatePinnedMemoryTests
{
    private const string PersonalMemorySkill = "add_personal_memory";
    private const string CompanyMemorySkill = "add_ai_memory";
    private const string UpdateCompanyMemorySkill = "update_ai_memory";

    private IAgentAutonomyPreferenceRepository _preferences = null!;
    private AutonomyGateService _gate = null!;
    private Guid _userId;

    [SetUp]
    public void SetUp()
    {
        _userId = Guid.NewGuid();
        _preferences = Substitute.For<IAgentAutonomyPreferenceRepository>();
        var scope = new TurnConfirmationScope();
        _gate = new AutonomyGateService(
            _preferences,
            new SkillRiskClassifier(),
            PendingStoreTestFactory.CreateConfirmationStore(),
            scope,
            new ConfirmationRedemptionGuard(scope),
            Array.Empty<ISkillConfirmationPreviewProvider>(),
            NullLogger<AutonomyGateService>.Instance);
        SetLevel(AutonomyLevel.Autonomous);
    }

    private void SetLevel(AutonomyLevel level)
    {
        _preferences.GetAsync(_userId.ToString(), Arg.Any<CancellationToken>())
            .Returns(new AgentAutonomyPreferenceRow { UserId = _userId.ToString(), Level = level });
    }

    private static SkillDescriptor Descriptor(string name) => new(name, "test", SkillCategory.Crud, [], [], [], null);

    private SkillExecutionContext Context() => new()
    {
        UserId = _userId,
        TenantId = Guid.NewGuid(),
        UserName = "tester",
        UserPermissions = new List<string>(),
        ThirdPartyContentSeenInTurn = false
    };

    private static JsonElement Json(string literal) => JsonSerializer.Deserialize<JsonElement>(literal);

    private static Dictionary<string, object> Memory(params (string Key, object Value)[] extra)
    {
        var parameters = new Dictionary<string, object> { ["key"] = "k", ["content"] = "c" };
        foreach (var (key, value) in extra)
        {
            parameters[key] = value;
        }

        return parameters;
    }

    [TestCase(AutonomyLevel.Propose)]
    [TestCase(AutonomyLevel.Assisted)]
    [TestCase(AutonomyLevel.Autonomous)]
    [TestCase(AutonomyLevel.FullyAutonomous)]
    public async Task APinningPersonalMemoryWrite_IsHeldAtEveryLevel(AutonomyLevel level)
    {
        SetLevel(level);

        var held = await _gate.CheckAsync(Descriptor(PersonalMemorySkill), Context(), Memory(("isPinned", true)));

        held.ShouldNotBeNull();
        held.Type.ShouldBe(SkillResultType.Confirmation);
    }

    [Test]
    public async Task APinFlagArrivingAsJsonElement_IsHeldToo()
    {
        var held = await _gate.CheckAsync(Descriptor(PersonalMemorySkill), Context(), Memory(("isPinned", Json("true"))));

        held.ShouldNotBeNull();
        held.Type.ShouldBe(SkillResultType.Confirmation);
    }

    [Test]
    public async Task APinFlagArrivingAsText_IsHeldToo()
    {
        var held = await _gate.CheckAsync(Descriptor(PersonalMemorySkill), Context(), Memory(("isPinned", "true")));

        held.ShouldNotBeNull();
    }

    [TestCase(false)]
    [TestCase(null)]
    public async Task AnUnpinnedPersonalMemoryWrite_RunsAsBefore_AtAutonomous(bool? pinned)
    {
        var parameters = pinned.HasValue ? Memory(("isPinned", pinned.Value)) : Memory();

        var result = await _gate.CheckAsync(Descriptor(PersonalMemorySkill), Context(), parameters);

        result.ShouldBeNull();
    }

    [Test]
    public async Task ACompanyMemoryWrite_WhoseCategoryPinsByDefault_IsHeld()
    {
        var held = await _gate.CheckAsync(Descriptor(CompanyMemorySkill), Context(), Memory());

        held.ShouldNotBeNull();
        held.Type.ShouldBe(SkillResultType.Confirmation);
    }

    [Test]
    public async Task ACompanyMemoryWrite_InAnInvariantCategory_IsHeld_AlsoWithoutAPinFlag()
    {
        var held = await _gate.CheckAsync(
            Descriptor(CompanyMemorySkill), Context(), Memory(("category", MemoryCategories.Fact)));

        held.ShouldNotBeNull();
    }

    [Test]
    public async Task ACompanyMemoryWrite_ExplicitlyUnpinned_RunsAsBefore()
    {
        var result = await _gate.CheckAsync(
            Descriptor(CompanyMemorySkill), Context(), Memory(("isPinned", false), ("category", MemoryCategories.Fact)));

        result.ShouldBeNull();
    }

    [Test]
    public async Task ACompanyMemoryWrite_ExplicitlyPinned_InAPersonalCategory_IsHeld()
    {
        var held = await _gate.CheckAsync(
            Descriptor(CompanyMemorySkill), Context(), Memory(("isPinned", true), ("category", MemoryCategories.UserInfo)));

        held.ShouldNotBeNull();
    }

    [TestCase(AutonomyLevel.Autonomous)]
    [TestCase(AutonomyLevel.FullyAutonomous)]
    public async Task UpdatingACompanyMemory_IsHeldAtEveryLevel_BecauseItCanRewriteAPinnedRow(AutonomyLevel level)
    {
        SetLevel(level);

        var held = await _gate.CheckAsync(Descriptor(UpdateCompanyMemorySkill), Context(), Memory(("id", Guid.NewGuid().ToString())));

        held.ShouldNotBeNull();
        held.Type.ShouldBe(SkillResultType.Confirmation);
    }

    [Test]
    public async Task ThePinningWrite_IsHeldWithItsParametersUnchanged_SoTheConfirmedReplayStoresExactlyThat()
    {
        var parameters = Memory(("isPinned", true), ("content", "always address me formally"));

        var held = await _gate.CheckAsync(Descriptor(PersonalMemorySkill), Context(), parameters);

        held.ShouldNotBeNull();
        parameters["content"].ShouldBe("always address me formally");
    }
}
