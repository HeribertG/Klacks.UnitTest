// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Guards that every 'klara.' text of the KLARA payroll connector card (settings, dry run, send result, open sends,
/// the "never verified against a real KLARA" banner) that en.json carries exists and is non-empty in all four core
/// catalogues of Klacks.Ui and in every language plugin (owner rule: all 25 languages, no English fallback), and that
/// each translation interpolates exactly the same {{placeholders}} as the English source. Also pins that the source
/// carries a text for every value of the enums the views show by member name (block reason, line outcome, ledger
/// state) and for every machine-readable connector error code. Same structure as the other i18n gates: the Klacks.Ui
/// half reports inconclusive when that repository is not checked out next to Klacks.Api.
/// </summary>

using System.Text.Json;
using System.Text.RegularExpressions;
using Klacks.Api.Application.Constants;
using Klacks.UnitTest.TestHelpers;

namespace Klacks.UnitTest.Architecture;

[TestFixture]
public class KlaraConnectorI18nGateTests
{
    private static readonly string[] CoreLanguages = ["de", "en", "fr", "it"];

    private const string KeyPrefix = "klara.";
    private const string BlockReasonPrefix = "klara.blockReason.";
    private const string OutcomePrefix = "klara.outcome.";
    private const string LedgerStatePrefix = "klara.ledgerState.";
    private const string ErrorPrefix = "klara.error.";
    private const string SourceLanguage = "en";
    private const string UiCatalogueRelativePath = "Klacks.Ui/src/assets/i18n";
    private const string PluginLanguagesRelativePath = "Klacks.Api/Plugins/Languages";
    private const string TranslationsFileName = "translations.json";
    private const string JsonExtension = ".json";
    private const string PlaceholderPattern = @"\{\{\s*([^{}\s]+)\s*\}\}";
    private const int ExpectedPluginCatalogues = 21;

    private static readonly Regex Placeholder = new(PlaceholderPattern, RegexOptions.CultureInvariant);

    [Test]
    public void EnglishSource_CarriesATextForEveryShownEnumValueAndErrorCode()
    {
        var catalogueDirectory = RepositoryRootLocator.FindDirectory(UiCatalogueRelativePath);
        if (catalogueDirectory == null)
        {
            Assert.Inconclusive(RepositoryRootLocator.NotFoundMessage(UiCatalogueRelativePath));
            return;
        }

        var source = SourceTexts(catalogueDirectory);
        var expected = Enum.GetNames<KlaraLineBlockReason>()
            .Where(name => name != nameof(KlaraLineBlockReason.None))
            .Select(name => BlockReasonPrefix + name)
            .Concat(Enum.GetNames<KlaraSendLineOutcome>().Select(name => OutcomePrefix + name))
            .Concat(Enum.GetNames<KlaraLedgerState>().Select(name => LedgerStatePrefix + name))
            .Concat(typeof(KlaraConnectorErrorCodes).GetFields()
                .Select(field => ErrorPrefix + (string)field.GetRawConstantValue()!));

        var missing = expected.Where(key => !source.ContainsKey(key)).ToList();
        missing.ShouldBeEmpty(string.Join(Environment.NewLine, missing));
    }

    [Test]
    public void EveryKlaraText_ExistsInAllFourCoreCatalogues()
    {
        var catalogueDirectory = RepositoryRootLocator.FindDirectory(UiCatalogueRelativePath);
        if (catalogueDirectory == null)
        {
            Assert.Inconclusive(RepositoryRootLocator.NotFoundMessage(UiCatalogueRelativePath));
            return;
        }

        var source = SourceTexts(catalogueDirectory);
        var problems = CoreLanguages
            .SelectMany(language => ProblemsIn(Path.Combine(catalogueDirectory, language + JsonExtension), source))
            .ToList();

        problems.ShouldBeEmpty(string.Join(Environment.NewLine, problems));
    }

    [Test]
    public void EveryKlaraText_ExistsInEveryLanguagePlugin()
    {
        var catalogueDirectory = RepositoryRootLocator.FindDirectory(UiCatalogueRelativePath);
        if (catalogueDirectory == null)
        {
            Assert.Inconclusive(RepositoryRootLocator.NotFoundMessage(UiCatalogueRelativePath));
            return;
        }

        var languagesDirectory = RepositoryRootLocator.FindDirectory(PluginLanguagesRelativePath);
        languagesDirectory.ShouldNotBeNull($"'{PluginLanguagesRelativePath}' is not reachable from this working tree.");
        var catalogues = Directory.GetDirectories(languagesDirectory)
            .Select(directory => Path.Combine(directory, TranslationsFileName))
            .Where(File.Exists)
            .ToList();
        catalogues.Count.ShouldBe(ExpectedPluginCatalogues, "Another number of language plugins ships a translations.json.");

        var source = SourceTexts(catalogueDirectory);
        var problems = catalogues.SelectMany(path => ProblemsIn(path, source)).ToList();
        problems.ShouldBeEmpty(string.Join(Environment.NewLine, problems));
    }

    private static IReadOnlyDictionary<string, string> SourceTexts(string catalogueDirectory)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(catalogueDirectory, SourceLanguage + JsonExtension)));
        var texts = document.RootElement.EnumerateObject()
            .Where(property => property.Name.StartsWith(KeyPrefix, StringComparison.Ordinal))
            .ToDictionary(property => property.Name, property => property.Value.GetString() ?? string.Empty, StringComparer.Ordinal);
        texts.ShouldNotBeEmpty();
        return texts;
    }

    private static IEnumerable<string> ProblemsIn(string path, IReadOnlyDictionary<string, string> source)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var (key, english) in source)
        {
            if (!document.RootElement.TryGetProperty(key, out var element)
                || string.IsNullOrWhiteSpace(element.GetString()))
            {
                yield return $"{path}: '{key}' is missing or empty";
                continue;
            }

            var expected = PlaceholdersOf(english);
            var actual = PlaceholdersOf(element.GetString()!);
            if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
            {
                yield return $"{path}: '{key}' has placeholders [{string.Join(", ", actual)}] but en.json has [{string.Join(", ", expected)}]";
            }
        }
    }

    private static List<string> PlaceholdersOf(string text) =>
        Placeholder.Matches(text)
            .Select(match => match.Groups[1].Value)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
}
