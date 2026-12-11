// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Completeness guard for the third-party tier of UntrustedSkillOutputs, the tier that makes the autonomy gate ask before
/// a later change of the same chat turn. UntrustedSkillOutputsCompletenessGuardTests finds skills that project free text,
/// but cannot tell WHO wrote the text; this guard finds skills whose C# class reads a third-party data source (received
/// e-mails and their queries, inbound analyses, pending notes, the web search provider) and demands that each one is
/// either in the third-party tier or justified in the allowlist below. It reuses the skill-to-source resolution of that
/// guard (SkillImplementationAttribute, then the class name to its file) and its comment and string stripping. A false
/// alarm costs one allowlist line; a silently unclassified skill would leave the tier without the escalation.
///
/// What it does NOT see: plugin skills implemented in other assemblies (read_messages, diagnose_messaging_setup are
/// listed by hand), and a skill that reaches a third-party source only through a type this marker pattern does not name.
/// </summary>

using System.Text.RegularExpressions;
using Klacks.Api.Domain.Constants;
using Klacks.UnitTest.Infrastructure.Skills;

namespace Klacks.UnitTest.Architecture;

[TestFixture]
public class UntrustedSkillOutputsThirdPartyTierGuardTests
{
    private const int MinimumResolvedSkills = 100;

    private static readonly Regex ThirdPartySource = new(
        @"(?<![A-Za-z0-9_])(?:I?ReceivedEmail\w*|I?Email(?:Query|Folder)\w*|IInbound\w*Repository|IPendingUserNote\w*|IWebSearch\w*|\w*Email\w*(?:Query|Command)|\w*Messenger\w*(?:Query|Command|Repository))(?![A-Za-z0-9_])",
        RegexOptions.Compiled);

    private static readonly Lazy<ScanResult> Scan = new(ScanSkills);

    private static readonly IReadOnlyDictionary<string, string> NotThirdPartyAuthored =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["get_email_group_tree"] = "Returns the folder and group tree with mail counts and IMAP folder names only; owner decision 2026-12-11: not escalating, a folder name is configured by the mailbox owner.",
            ["list_email_folders"] = "Returns the configured IMAP folder names only; owner decision 2026-12-11: not escalating.",
            ["stash_pending_note"] = "Only writes a note for a user and returns a fixed confirmation; it reads no stored text.",
            ["close_clarification"] = "Closes an open follow-up question of the installation's own dialog and returns fixed sentences plus the employee's name; it reads no text of the sender.",
            ["create_email_folder"] = "Manages the mailbox folder tree; folder names are configured by the mailbox owner (same decision as list_email_folders), the result carries no mail text.",
            ["delete_email_folder"] = "Manages the mailbox folder tree; folder names are configured by the mailbox owner (same decision as list_email_folders), the result carries no mail text."
        };

    [Test]
    public void EverySkillReadingAThirdPartySource_IsOnTheThirdPartyTierOrJustified()
    {
        var hits = Scan.Value.HitsBySkill;
        Scan.Value.ResolvedSkills.ShouldBeGreaterThan(
            MinimumResolvedSkills,
            "Too few skill implementations were resolved to source files; a green result would prove nothing.");

        var unclassified = hits
            .Where(entry => !UntrustedSkillOutputs.IsThirdPartyAuthored(entry.Key) && !NotThirdPartyAuthored.ContainsKey(entry.Key))
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => $"{entry.Key} ({string.Join(", ", entry.Value)})")
            .ToList();

        unclassified.ShouldBeEmpty(
            "These skills read a third-party data source but are neither on the third-party tier of UntrustedSkillOutputs "
            + "nor in the NotThirdPartyAuthored allowlist. If the text they return or act on is written outside the "
            + "installation, add the skill to the third-party tier; otherwise justify it in the allowlist: "
            + string.Join("; ", unclassified));
    }

    [Test]
    public void TheAllowlist_HasReasons_AndStillMatches()
    {
        var problems = new List<string>();

        foreach (var (skill, reason) in NotThirdPartyAuthored)
        {
            if (string.IsNullOrWhiteSpace(reason))
            {
                problems.Add($"{skill}: no reason");
            }

            if (UntrustedSkillOutputs.IsThirdPartyAuthored(skill))
            {
                problems.Add($"{skill}: already on the third-party tier, remove it from the allowlist");
            }

            if (!Scan.Value.HitsBySkill.ContainsKey(skill))
            {
                problems.Add($"{skill}: no longer reads a third-party source or is no longer a seeded skill");
            }
        }

        problems.ShouldBeEmpty(string.Join("; ", problems));
    }

    [TestCase("read_email")]
    [TestCase("delete_email")]
    [TestCase("list_emails")]
    [TestCase("web_search")]
    [TestCase("manage_pending_notes")]
    [TestCase("get_email_analysis")]
    public void TheScan_StillSeesTheKnownThirdPartyReaders(string skill)
    {
        Scan.Value.HitsBySkill.ShouldContainKey(skill);
    }

    [TestCase("private readonly IReceivedEmailRepository _mails;", true)]
    [TestCase("await _mediator.Send(new GetReceivedEmailQuery(id));", true)]
    [TestCase("private readonly IPendingUserNoteRepository _notes;", true)]
    [TestCase("private readonly IWebSearchProviderFactory _factory;", true)]
    [TestCase("private readonly IInboundAnalysisRepository _analyses;", true)]
    [TestCase("// IReceivedEmailRepository only in a comment", false)]
    [TestCase("var s = \"IReceivedEmailRepository\";", false)]
    [TestCase("user.Email = email;", false)]
    [TestCase("private readonly IClientRepository _clients;", false)]
    public void TheMarkerScan_ReadsTypeNames_AndSkipsCommentsAndStrings(string source, bool expectedHit)
    {
        FindSources(source).Any().ShouldBe(expectedHit);
    }

    private static ScanResult ScanSkills()
    {
        var implementationTypes = UntrustedSkillOutputsCompletenessGuardTests.LoadImplementationTypes();
        var sourceFiles = UntrustedSkillOutputsCompletenessGuardTests.LoadSourceFilesByClassName();
        var hits = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var resolved = 0;

        foreach (var skill in SkillSeedCatalog.EnabledSkills())
        {
            if (!implementationTypes.TryGetValue(skill.Name, out var type)
                || !sourceFiles.TryGetValue(type.Name, out var file))
            {
                continue;
            }

            resolved++;
            var sources = FindSources(File.ReadAllText(file));
            if (sources.Count > 0)
            {
                hits[skill.Name] = sources;
            }
        }

        return new ScanResult(hits, resolved);
    }

    private static List<string> FindSources(string source) =>
        ThirdPartySource.Matches(UntrustedSkillOutputsCompletenessGuardTests.StripCommentsAndStrings(source))
            .Select(match => match.Value)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

    private sealed record ScanResult(IReadOnlyDictionary<string, List<string>> HitsBySkill, int ResolvedSkills);
}
