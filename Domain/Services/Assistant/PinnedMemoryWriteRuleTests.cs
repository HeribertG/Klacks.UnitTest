// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// PinnedMemoryWriteRule is the one place that decides "this memory write pins": the pure rule (explicit flag wins, the
/// company-wide default follows the category, garbage never pins) and the parity with the two skills that store the pin,
/// so the gate and the stored row cannot drift apart.
/// </summary>

using System.Text.Json;
using Klacks.Api.Application.Skills;
using Klacks.Api.Domain.Constants;
using Klacks.Api.Domain.Services.Assistant;

namespace Klacks.UnitTest.Domain.Services.Assistant;

[TestFixture]
public class PinnedMemoryWriteRuleTests
{
    private static JsonElement Json(string literal) => JsonSerializer.Deserialize<JsonElement>(literal);

    private static SkillExecutionContext Ctx() => new()
    {
        UserId = Guid.NewGuid(),
        TenantId = Guid.NewGuid(),
        UserName = "tester",
        UserPermissions = new List<string> { "Admin" }
    };

    [Test]
    public void ResolvePersonalPin_DefaultsToUnpinned()
    {
        PinnedMemoryWriteRule.ResolvePersonalPin(new Dictionary<string, object>()).ShouldBeFalse();
    }

    [Test]
    public void ResolvePersonalPin_FollowsTheExplicitFlag_InEveryShapeItArrivesIn()
    {
        PinnedMemoryWriteRule.ResolvePersonalPin(new() { ["isPinned"] = true }).ShouldBeTrue();
        PinnedMemoryWriteRule.ResolvePersonalPin(new() { ["isPinned"] = Json("true") }).ShouldBeTrue();
        PinnedMemoryWriteRule.ResolvePersonalPin(new() { ["isPinned"] = "true" }).ShouldBeTrue();
        PinnedMemoryWriteRule.ResolvePersonalPin(new() { ["isPinned"] = false }).ShouldBeFalse();
        PinnedMemoryWriteRule.ResolvePersonalPin(new() { ["isPinned"] = Json("false") }).ShouldBeFalse();
    }

    [Test]
    public void ResolveCompanyPin_WithoutAFlag_FollowsTheCategory()
    {
        PinnedMemoryWriteRule.ResolveCompanyPin(new()).ShouldBeTrue("the default category is a company invariant");
        PinnedMemoryWriteRule.ResolveCompanyPin(new() { ["category"] = MemoryCategories.Fact }).ShouldBeTrue();
        PinnedMemoryWriteRule.ResolveCompanyPin(new() { ["category"] = MemoryCategories.UserInfo }).ShouldBeFalse();
    }

    [Test]
    public void ResolveCompanyPin_TheExplicitFlagWinsOverTheCategory()
    {
        PinnedMemoryWriteRule.ResolveCompanyPin(new() { ["category"] = MemoryCategories.Fact, ["isPinned"] = false })
            .ShouldBeFalse();
        PinnedMemoryWriteRule.ResolveCompanyPin(new() { ["category"] = MemoryCategories.UserInfo, ["isPinned"] = true })
            .ShouldBeTrue();
    }

    [TestCase("add_personal_memory")]
    [TestCase("ADD_PERSONAL_MEMORY")]
    [TestCase("add_ai_memory")]
    public void CanWritePin_NamesTheTwoCreatingSkills(string skillName)
    {
        PinnedMemoryWriteRule.CanWritePin(skillName).ShouldBeTrue();
    }

    [TestCase("update_ai_memory")]
    [TestCase("get_ai_memories")]
    [TestCase(null)]
    public void CanWritePin_IsFalseForEverySkillElse(string? skillName)
    {
        PinnedMemoryWriteRule.CanWritePin(skillName).ShouldBeFalse();
    }

    [Test]
    public void WritesPin_IsFalseForAnotherSkill_EvenWithAPinFlag()
    {
        PinnedMemoryWriteRule.WritesPin("update_client", new() { ["isPinned"] = true }).ShouldBeFalse();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AddPersonalMemorySkill_StoresExactlyWhatTheRuleSays(bool pinned)
    {
        AgentMemory? stored = null;
        var memoryRepo = Substitute.For<IAgentMemoryRepository>();
        memoryRepo.AddAsync(Arg.Do<AgentMemory>(m => stored = m), Arg.Any<CancellationToken>());
        var agentRepo = Substitute.For<IAgentRepository>();
        agentRepo.GetDefaultAgentAsync(Arg.Any<CancellationToken>()).Returns(new Agent { Id = Guid.NewGuid() });
        var embedding = Substitute.For<IEmbeddingService>();
        embedding.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new float[] { 0.1f });
        var skill = new AddPersonalMemorySkill(memoryRepo, agentRepo, embedding);
        var parameters = new Dictionary<string, object> { ["key"] = "k", ["content"] = "c", ["isPinned"] = Json(pinned ? "true" : "false") };

        await skill.ExecuteAsync(Ctx(), parameters);

        stored.ShouldNotBeNull();
        stored!.IsPinned.ShouldBe(PinnedMemoryWriteRule.WritesPin("add_personal_memory", parameters));
        stored.IsPinned.ShouldBe(pinned);
    }

    [TestCase(MemoryCategories.LearnedFact, null)]
    [TestCase(MemoryCategories.Fact, null)]
    [TestCase(MemoryCategories.UserInfo, null)]
    [TestCase(MemoryCategories.Fact, false)]
    [TestCase(MemoryCategories.UserInfo, true)]
    public async Task AddAiMemorySkill_StoresExactlyWhatTheRuleSays(string category, bool? pinned)
    {
        AgentMemory? stored = null;
        var memoryRepo = Substitute.For<IAgentMemoryRepository>();
        memoryRepo.AddAsync(Arg.Do<AgentMemory>(m => stored = m), Arg.Any<CancellationToken>());
        var agentRepo = Substitute.For<IAgentRepository>();
        agentRepo.GetDefaultAgentAsync(Arg.Any<CancellationToken>()).Returns(new Agent { Id = Guid.NewGuid() });
        var embedding = Substitute.For<IEmbeddingService>();
        embedding.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new float[] { 0.1f });
        var skill = new AddAiMemorySkill(memoryRepo, agentRepo, embedding);
        var parameters = new Dictionary<string, object> { ["key"] = "k", ["content"] = "c", ["category"] = category };
        if (pinned.HasValue)
        {
            parameters["isPinned"] = pinned.Value;
        }

        await skill.ExecuteAsync(Ctx(), parameters);

        stored.ShouldNotBeNull();
        stored!.IsPinned.ShouldBe(PinnedMemoryWriteRule.WritesPin("add_ai_memory", parameters));
    }
}
