// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// The third-party tier of UntrustedSkillOutputs is the only part of the registry that makes the autonomy gate ask: it
/// is matched case-insensitively and leaves the internal free-text tier (client notes, schedule notes, macros) out,
/// because those reads precede almost every legitimate edit and would turn the default autonomy level into a question
/// on every write. The banner list is built as the union of both tiers, so a third-party skill is always framed
/// untrusted too.
/// </summary>

using Klacks.Api.Domain.Constants;

namespace Klacks.UnitTest.Skills;

[TestFixture]
public class UntrustedSkillOutputsThirdPartyTierTests
{
    [Test]
    public void EveryThirdPartySkill_IsFramedUntrustedToo()
    {
        foreach (var name in UntrustedSkillOutputs.ThirdParty)
        {
            UntrustedSkillOutputs.Contains(name).ShouldBeTrue($"'{name}' escalates but would carry no banner");
        }
    }

    [TestCase("web_search")]
    [TestCase("read_email")]
    [TestCase("fetch_new_emails")]
    [TestCase("list_emails")]
    [TestCase("read_messages")]
    [TestCase("get_email_analysis")]
    [TestCase("get_erp_import_status")]
    [TestCase("READ_EMAIL")]
    public void ASkillThatReturnsTextWrittenOutsideTheInstallation_IsThirdPartyAuthored(string skill)
    {
        UntrustedSkillOutputs.IsThirdPartyAuthored(skill).ShouldBeTrue();
    }

    [TestCase("get_client_details")]
    [TestCase("list_macros")]
    [TestCase("list_schedule_notes")]
    [TestCase("get_shift_details")]
    [TestCase("list_clients")]
    [TestCase("update_work")]
    [TestCase("")]
    [TestCase(null)]
    public void AnInternalFreeTextReadOrAnUnlistedSkill_IsNotThirdPartyAuthored(string? skill)
    {
        UntrustedSkillOutputs.IsThirdPartyAuthored(skill).ShouldBeFalse();
    }
}
