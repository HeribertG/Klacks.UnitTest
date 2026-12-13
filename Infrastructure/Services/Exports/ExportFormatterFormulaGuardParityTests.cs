// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Parity guard against spreadsheet formula injection (CWE-1236) in the export formatters. Every class in Klacks.Api
/// that implements IExportFormatter, IPayrollExportFormatter or IClientPeriodExportFormatter must be classified here:
/// either it writes user-entered text (names, descriptions) into a delimited text file and therefore has to call
/// CsvFormulaGuard.Neutralize, or it is listed as exempt with the reason. A new formatter that is not classified fails
/// the test, and so does an entry whose formatter no longer exists.
///
/// The "must call the guard" half is a source scan of the formatter's own file: it proves the call exists, not that
/// every free-text field passes through it. ExportFormatterFormulaInjectionResultTests sends trigger text through
/// the real Format of every guarded formatter and the per-formatter tests pin the fields.
/// Not covered: formatters in plugin assemblies, and report builders that implement none of the three interfaces.
/// </summary>

using Klacks.Api.Domain.Interfaces.Exports;
using Klacks.Api.Infrastructure.Services.Exports;
using Klacks.UnitTest.TestHelpers;

namespace Klacks.UnitTest.Infrastructure.Services.Exports;

[TestFixture]
public class ExportFormatterFormulaGuardParityTests
{
    private const string GuardCall = "CsvFormulaGuard.Neutralize(";
    private const string SourceFileExtension = ".cs";
    private const string XmlReason = "XML: values are element or attribute text, never evaluated as a formula";
    private const string JsonReason = "JSON: values are string tokens, never evaluated as a formula";
    private const string XlsxReason = "XLSX through ClosedXML: a string value becomes a text cell (pinned in the Logo and Temeljnica formatter tests)";
    private const string TimeSheetReason = "tab-separated time sheet without user-entered text: date, hour values and a fixed Notes value (content pinned by BananaChExportFormatterTests)";
    private const string NoFreeTextReason = "delimited text without user-entered text: personnel number, date, quantity and wage type codes from the export settings";

    private static readonly string[] FormatterDirectorySegments = ["Infrastructure", "Services", "Exports"];

    internal static readonly IReadOnlySet<string> GuardedFormatters = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(BmdExportFormatter),
        nameof(BrightpayIeUkDailyExportFormatter),
        nameof(BrightpayIeUkExportFormatter),
        nameof(ClientPeriodCsvExportFormatter),
        nameof(CsvExportFormatter),
        nameof(DatevExportFormatter),
        nameof(KlaraChExportFormatter),
        nameof(MeritPalkEeExportFormatter),
        nameof(OmegaSkExportFormatter),
        nameof(ZohoBooksAeExportFormatter),
    };

    private static readonly IReadOnlyDictionary<string, string> ExemptFormatters = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [nameof(AbaConnectChExportFormatter)] = XmlReason,
        [nameof(ClientPeriodXmlExportFormatter)] = XmlReason,
        [nameof(PaxmlSeExportFormatter)] = XmlReason,
        [nameof(PohodaCzExportFormatter)] = XmlReason,
        [nameof(XmlExportFormatter)] = XmlReason,
        [nameof(ClientPeriodJsonExportFormatter)] = JsonReason,
        [nameof(JsonExportFormatter)] = JsonReason,
        [nameof(GenericXlsxPayrollExportFormatter)] = XlsxReason,
        [nameof(LogoBordroTrExportFormatter)] = XlsxReason,
        [nameof(TemeljnicaHrSiExportFormatter)] = XlsxReason,
        [nameof(WinmentorRoExportFormatter)] = XlsxReason,
        [nameof(BananaChExportFormatter)] = TimeSheetReason,
        [nameof(DatevLugBewegungsdatenFormatter)] = NoFreeTextReason,
        [nameof(GenericDelimitedPayrollExportFormatter)] = NoFreeTextReason,
        [nameof(MoveinIlExportFormatter)] = "fixed-length record file for an accounting import; a prefix would shift the 22-character text field",
        [nameof(Sie4bSeExportFormatter)] = "SIE 4B tagged text with quoted strings, read by accounting software and not laid out as a table",
    };

    private static List<Type> FormatterTypes() =>
        typeof(CsvExportFormatter).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false }
                && (typeof(IExportFormatter).IsAssignableFrom(type)
                    || typeof(IPayrollExportFormatter).IsAssignableFrom(type)
                    || typeof(IClientPeriodExportFormatter).IsAssignableFrom(type)))
            .ToList();

    [Test]
    public void EveryExportFormatter_IsClassifiedExactlyOnce()
    {
        var formatterNames = FormatterTypes().Select(type => type.Name).ToList();
        var classified = GuardedFormatters.Concat(ExemptFormatters.Keys).ToList();

        formatterNames.Except(classified).ShouldBeEmpty(
            "a new export formatter must either call CsvFormulaGuard.Neutralize on its free-text fields (GuardedFormatters) " +
            "or be listed in ExemptFormatters with the reason.");
        classified.Except(formatterNames).ShouldBeEmpty("a classified formatter no longer exists; remove its entry.");
        GuardedFormatters.Intersect(ExemptFormatters.Keys).ShouldBeEmpty();
    }

    [Test]
    public void EveryGuardedFormatter_CallsTheFormulaGuard()
    {
        var directory = Path.Combine(RepositoryRootLocator.ApiProject, Path.Combine(FormatterDirectorySegments));

        foreach (var name in GuardedFormatters)
        {
            var source = CSharpSourceBlanker.BlankCommentsAndStrings(
                File.ReadAllText(Path.Combine(directory, name + SourceFileExtension)));

            source.ShouldContain(GuardCall, Case.Sensitive, $"{name} writes free text into a delimited file without CsvFormulaGuard.");
        }
    }

    [Test]
    public void ExemptFormatters_DoNotCallTheGuardSilently()
    {
        var directory = Path.Combine(RepositoryRootLocator.ApiProject, Path.Combine(FormatterDirectorySegments));

        foreach (var name in ExemptFormatters.Keys)
        {
            var source = CSharpSourceBlanker.BlankCommentsAndStrings(
                File.ReadAllText(Path.Combine(directory, name + SourceFileExtension)));

            source.ShouldNotContain(GuardCall, Case.Sensitive, $"{name} calls CsvFormulaGuard; move it to GuardedFormatters.");
        }
    }
}
