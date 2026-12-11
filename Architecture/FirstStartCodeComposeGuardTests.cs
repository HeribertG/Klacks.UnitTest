// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Guard for the compose stacks: klacks-api must receive the setup code (Setup:FirstStartCode) from
/// KLACKS_SETUP_CODE in both the customer on-prem stack and the server stack. Behind the reverse proxy no request
/// counts as coming from the machine itself, and a fresh installation refuses the seeded admin for every other
/// request, so a stack that cannot pass the code could never be claimed.
/// Also keeps the texts an operator reads in step with the rule: wherever they quote the length limits of the code,
/// the numbers are those of FirstStartSetupCode, and the code the installers generate lies within them.
/// Not covered: whether the operator actually sets KLACKS_SETUP_CODE (install.sh/install.ps1 generate it for the
/// on-prem bundle; the server stack and the plain Compose bundle leave it to the operator); limits quoted in a
/// wording other than "at least N and at most M characters" or "accepts N to M characters". The Klacks.Marketplace
/// case is inconclusive where Services/RegionArtifactService.cs is not checked out (the sparse checkout of the
/// GitHub workflows fetches only Resources/).
/// </summary>

using System.Globalization;
using System.Text.RegularExpressions;
using Klacks.Api.Application.Constants;
using Klacks.Api.Domain.Helpers;
using Klacks.UnitTest.TestHelpers;

namespace Klacks.UnitTest.Architecture;

[TestFixture]
public class FirstStartCodeComposeGuardTests
{
    private const string YamlCommentMarker = "#";
    private const string ConfigurationSectionSeparator = ":";
    private const string EnvironmentSectionSeparator = "__";
    private const string SetupCodeEnvironmentValue = "${KLACKS_SETUP_CODE:-}";
    private const char LineCommentMarker = '#';
    private const char Space = ' ';
    private const char SampleCodeCharacter = 'A';
    private const string CodeGroupSeparator = "-";
    private const string MinimumGroup = "min";
    private const string MaximumGroup = "max";
    private const string LengthGroup = "length";
    private const string PowerShellCodeGroupPattern = @"\$code\.Substring\(\d+, (?<length>\d+)\)";
    private const string BashCodeGroupPattern = @"\$\{raw:\d+:(?<length>\d+)\}";

    private static readonly Regex QuotedLimits = new(
        @"(?:at least|accepts) (?<min>\d+) (?:and at most|to) (?<max>\d+) characters", RegexOptions.CultureInvariant);

    private static readonly Regex DocumentedGeneratedLength = new(
        @"Setup code \((?<length>\d+) characters", RegexOptions.CultureInvariant);

    private static readonly Regex WhitespaceRun = new(@"\s+", RegexOptions.CultureInvariant);

    private static readonly string[] OnPremComposeSegments = ["deploy", "onprem", "docker-compose.yml"];
    private static readonly string[] ServerComposeSegments = ["deploy", "docker-compose-server.yml"];
    private static readonly string[] OnPremReadmeSegments = ["deploy", "onprem", "README.md"];
    private static readonly string[] PowerShellInstallerSegments = ["deploy", "onprem", "install.ps1"];
    private static readonly string[] BashInstallerSegments = ["deploy", "onprem", "install.sh"];
    private static readonly string[] AccountCreationKnowledgeSegments =
        ["Infrastructure", "Persistence", "Seed", "KlacksyKnowledge", "64-user-account-creation.md"];
    private static readonly string[] MarketplaceComposeTextSegments =
        ["Klacks.Marketplace", "Services", "RegionArtifactService.cs"];

    private static IEnumerable<TestCaseData> ComposeFiles()
    {
        yield return new TestCaseData((object)OnPremComposeSegments).SetArgDisplayNames("onprem");
        yield return new TestCaseData((object)ServerComposeSegments).SetArgDisplayNames("server");
    }

    [TestCaseSource(nameof(ComposeFiles))]
    public void KlacksApi_MustReceiveTheSetupCode(string[] composeSegments)
    {
        var variable = DeploymentConstants.FirstStartCodeConfigKey.Replace(
            ConfigurationSectionSeparator, EnvironmentSectionSeparator, StringComparison.Ordinal);
        var path = Path.Combine(RepositoryRootLocator.ApiProject, Path.Combine(composeSegments));
        var activeLines = File.ReadAllLines(path)
            .Select(line => line.Split(YamlCommentMarker, 2)[0].Trim())
            .ToList();

        activeLines.ShouldContain($"- {variable}={SetupCodeEnvironmentValue}");
    }

    private static IEnumerable<TestCaseData> TextsQuotingTheLimits()
    {
        yield return new TestCaseData((object)OnPremReadmeSegments).SetArgDisplayNames("onprem README");
        yield return new TestCaseData((object)OnPremComposeSegments).SetArgDisplayNames("onprem compose");
        yield return new TestCaseData((object)ServerComposeSegments).SetArgDisplayNames("server compose");
        yield return new TestCaseData((object)PowerShellInstallerSegments).SetArgDisplayNames("install.ps1");
        yield return new TestCaseData((object)BashInstallerSegments).SetArgDisplayNames("install.sh");
        yield return new TestCaseData((object)AccountCreationKnowledgeSegments).SetArgDisplayNames("knowledge 64");
    }

    private static IEnumerable<TestCaseData> Installers()
    {
        yield return new TestCaseData(PowerShellInstallerSegments, PowerShellCodeGroupPattern).SetArgDisplayNames("install.ps1");
        yield return new TestCaseData(BashInstallerSegments, BashCodeGroupPattern).SetArgDisplayNames("install.sh");
    }

    [TestCaseSource(nameof(TextsQuotingTheLimits))]
    public void TextQuotingTheLimitsOfTheCode_MustCarryTheNumbersOfTheRule(string[] textSegments)
    {
        var path = Path.Combine(RepositoryRootLocator.ApiProject, Path.Combine(textSegments));

        AssertQuotedLimitsMatchTheRule(path);
    }

    [Test]
    public void MarketplaceComposeTexts_MustCarryTheNumbersOfTheRule()
    {
        var composeTexts = RepositoryRootLocator.FindFile(MarketplaceComposeTextSegments);
        if (composeTexts == null)
        {
            Assert.Inconclusive(RepositoryRootLocator.NotFoundMessage(MarketplaceComposeTextSegments));
            return;
        }

        AssertQuotedLimitsMatchTheRule(composeTexts);
    }

    [TestCaseSource(nameof(Installers))]
    public void Installer_MustGenerateACodeWithinTheLimits(string[] installerSegments, string codeGroupPattern)
    {
        var script = File.ReadAllText(Path.Combine(RepositoryRootLocator.ApiProject, Path.Combine(installerSegments)));
        var groupLengths = Regex.Matches(script, codeGroupPattern, RegexOptions.CultureInvariant)
            .Select(match => ReadNumber(match, LengthGroup))
            .ToList();

        groupLengths.ShouldNotBeEmpty("The installer no longer builds the setup code from the groups this guard reads.");
        var generatedCode = string.Join(
            CodeGroupSeparator, groupLengths.Select(length => new string(SampleCodeCharacter, length)));
        var countedLength = groupLengths.Sum();

        countedLength.ShouldBeGreaterThanOrEqualTo(FirstStartSetupCode.MinNormalizedLength);
        generatedCode.Length.ShouldBeLessThanOrEqualTo(FirstStartSetupCode.MaxSuppliedLength);
        FirstStartSetupCode.IsConfigured(generatedCode).ShouldBeTrue();
        FirstStartSetupCode.IsTooLong(generatedCode).ShouldBeFalse();
        FirstStartSetupCode.Matches(generatedCode, generatedCode).ShouldBeTrue();

        var documented = DocumentedGeneratedLength.Match(script);
        documented.Success.ShouldBeTrue("The installer no longer states the length of the code it generates.");
        ReadNumber(documented, LengthGroup).ShouldBe(countedLength);
    }

    private static void AssertQuotedLimitsMatchTheRule(string path)
    {
        var quoted = QuotedLimits.Matches(ReadAsRunningText(path)).ToList();

        quoted.ShouldNotBeEmpty($"{path} no longer quotes the length limits of the setup code in the wording this guard reads.");
        foreach (var match in quoted)
        {
            var quote = $"{path}: \"{match.Value}\"";
            ReadNumber(match, MinimumGroup).ShouldBe(FirstStartSetupCode.MinNormalizedLength, quote);
            ReadNumber(match, MaximumGroup).ShouldBe(FirstStartSetupCode.MaxSuppliedLength, quote);
        }
    }

    private static int ReadNumber(Match match, string group) =>
        int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);

    private static string ReadAsRunningText(string path)
    {
        var lines = File.ReadAllLines(path).Select(line => line.Trim().TrimStart(LineCommentMarker));
        return WhitespaceRun.Replace(string.Join(Space, lines), Space.ToString());
    }
}
