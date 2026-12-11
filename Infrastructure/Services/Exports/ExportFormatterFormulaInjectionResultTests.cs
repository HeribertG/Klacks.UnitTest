// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Result test against spreadsheet formula injection (CWE-1236): for every formatter that
/// ExportFormatterFormulaGuardParityTests classifies as guarded, text starting with a formula trigger (=, +, -, @) is
/// put into the user-entered fields and sent through the real Format. No field of the output that carries the text
/// may start with a trigger, the text must appear in the output at all, and at least one field must show it with the
/// guard prefix, so a driver that no longer reaches a free-text field fails instead of passing empty-handed.
///
/// Where the text goes: names, descriptions, information and reference fields for the order and client formatters;
/// first, last and full name plus the wage types for Klara; the wage-type descriptions for the two BrightPay
/// formatters (the only text they write). Merit Palk gets the text in the employee name only: its import-code column
/// must match the code configured in Merit Palk and is deliberately written without the prefix, so its wage type is a
/// code here.
/// Not covered: tab, carriage return and line feed as triggers (CsvFormulaGuardTests pins them on the guard itself;
/// most formatters strip them before the guard), and fields a formatter fills from numbers or dates.
/// </summary>

using System.Text;
using System.Text.Json;
using Klacks.Api.Domain.Enums;
using Klacks.Api.Domain.Models.Exports;
using Klacks.Api.Domain.Models.Exports.Payroll;
using Klacks.Api.Infrastructure.Services.Exports;

namespace Klacks.UnitTest.Infrastructure.Services.Exports;

[TestFixture]
public class ExportFormatterFormulaInjectionResultTests
{
    private const string Marker = "KLXMARK";
    private const string FormulaTriggers = "=+-@";
    private const string GuardPrefix = "'";
    private const char FieldQuote = '"';
    private const char Semicolon = ';';
    private const char Comma = ',';
    private const char Tab = '\t';
    private const string CodeWageType = "TUNNID";
    private const string Utf8EncodingName = "utf-8";
    private const decimal WorkedHours = 8m;
    private const decimal ChangeHours = 1m;
    private const decimal BreakHours = 0.5m;
    private const decimal AbsenceDays = 1m;
    private const decimal ExpenseAmount = 12.5m;
    private const int EmployeeNumber = 7;
    private const int CustomerNumber = 1001;

    private static readonly string[] Payloads = ["=cmd|" + Marker, "+" + Marker, "-" + Marker, "@" + Marker];
    private static readonly DateOnly WorkDate = new(2026, 3, 2);
    private static readonly TimeOnly ShiftStart = new(8, 0);
    private static readonly TimeOnly ShiftEnd = new(16, 0);
    private static readonly Guid AbsenceId = Guid.Parse("7d2f3c7e-5b0a-4f52-9f43-0c1f5b1d2a01");

    private static readonly IReadOnlyDictionary<string, (char Delimiter, Func<string, byte[]> Format)> Drivers =
        new Dictionary<string, (char Delimiter, Func<string, byte[]> Format)>(StringComparer.Ordinal)
        {
            [nameof(BananaChExportFormatter)] = (Tab, text => new BananaChExportFormatter().Format(OrderData(text), new ExportOptions())),
            [nameof(BmdExportFormatter)] = (Semicolon, text => new BmdExportFormatter().Format(OrderData(text), new ExportOptions())),
            [nameof(CsvExportFormatter)] = (Semicolon, text => new CsvExportFormatter().Format(OrderData(text), new ExportOptions())),
            [nameof(DatevExportFormatter)] = (Semicolon, text => new DatevExportFormatter().Format(OrderData(text), new ExportOptions())),
            [nameof(OmegaSkExportFormatter)] = (Tab, text => new OmegaSkExportFormatter().Format(OrderData(text), new ExportOptions())),
            [nameof(ZohoBooksAeExportFormatter)] = (Comma, text => new ZohoBooksAeExportFormatter().Format(OrderData(text), new ExportOptions())),
            [nameof(ClientPeriodCsvExportFormatter)] = (Semicolon, text => new ClientPeriodCsvExportFormatter().Format(ClientData(text), new ExportOptions())),
            [nameof(KlaraChExportFormatter)] = (Semicolon, text => new KlaraChExportFormatter().Format(PayrollData(text), FreeTextWageTypes(text)).Content),
            [nameof(MeritPalkEeExportFormatter)] = (Semicolon, text => new MeritPalkEeExportFormatter().Format(PayrollData(text), CodeWageTypes()).Content),
            [nameof(BrightpayIeUkExportFormatter)] = (Comma, text => new BrightpayIeUkExportFormatter().Format(PayrollData(text), FreeTextWageTypes(text)).Content),
            [nameof(BrightpayIeUkDailyExportFormatter)] = (Comma, text => new BrightpayIeUkDailyExportFormatter().Format(PayrollData(text), FreeTextWageTypes(text)).Content),
        };

    private static IEnumerable<TestCaseData> FormatterPayloadCases() =>
        from formatterName in Drivers.Keys.OrderBy(name => name, StringComparer.Ordinal)
        from payload in Payloads
        select new TestCaseData(formatterName, payload);

    [OneTimeSetUp]
    public void RegisterCodePages()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [Test]
    public void EveryGuardedFormatter_HasADriver()
    {
        Drivers.Keys.ShouldBe(ExportFormatterFormulaGuardParityTests.GuardedFormatters, ignoreOrder: true);
    }

    [TestCaseSource(nameof(FormatterPayloadCases))]
    public void TriggerText_NeverStartsAFieldOfTheOutput(string formatterName, string payload)
    {
        var (delimiter, format) = Drivers[formatterName];

        var fields = FieldsCarryingTheMarker(Decode(format(payload)), delimiter);

        fields.ShouldNotBeEmpty($"{formatterName} wrote the injected text nowhere: the driver no longer reaches a free-text field.");
        fields.Where(StartsWithTrigger).ShouldBeEmpty($"{formatterName} wrote a field that a spreadsheet evaluates as a formula.");
        fields.ShouldContain(
            field => Unquoted(field).StartsWith(GuardPrefix + payload, StringComparison.Ordinal),
            $"{formatterName} wrote the injected text nowhere at the start of a field, so the guard was not exercised.");
    }

    private static string Unquoted(string field) => field.TrimStart(FieldQuote);

    private static bool StartsWithTrigger(string field)
    {
        var text = Unquoted(field);
        return text.Length > 0 && FormulaTriggers.Contains(text[0]);
    }

    private static string Decode(byte[] content)
    {
        var preamble = Encoding.UTF8.GetPreamble();
        var body = content.Take(preamble.Length).SequenceEqual(preamble) ? content[preamble.Length..] : content;
        return Encoding.Latin1.GetString(body);
    }

    private static List<string> FieldsCarryingTheMarker(string text, char delimiter)
    {
        char[] fieldEnds = [delimiter, '\n', '\r'];
        var fields = new List<string>();
        var index = text.IndexOf(Marker, StringComparison.Ordinal);

        while (index >= 0)
        {
            var start = text.LastIndexOfAny(fieldEnds, index) + 1;
            var end = text.IndexOfAny(fieldEnds, index);
            fields.Add(end < 0 ? text[start..] : text[start..end]);
            index = text.IndexOf(Marker, index + Marker.Length, StringComparison.Ordinal);
        }

        return fields;
    }

    private static OrderExportData OrderData(string text) => new()
    {
        StartDate = WorkDate,
        EndDate = WorkDate,
        Orders =
        [
            new OrderGroup
            {
                OrderName = text,
                OrderAbbreviation = text,
                SourceSystemId = text,
                ExternalOrderReference = text,
                CustomerNumber = CustomerNumber,
                CustomerName = text,
                CustomerExternalReference = text,
                WorkEntries =
                [
                    new WorkExportEntry
                    {
                        EmployeeName = text,
                        EmployeeIdNumber = EmployeeNumber,
                        WorkDate = WorkDate,
                        StartTime = ShiftStart,
                        EndTime = ShiftEnd,
                        WorkTime = WorkedHours,
                        Information = text,
                        Changes = [Change(text)],
                        Breaks = [Break(text)],
                    },
                ],
            },
        ],
    };

    private static ClientPeriodExportData ClientData(string text) => new()
    {
        StartDate = WorkDate,
        EndDate = WorkDate,
        Clients =
        [
            new ClientPeriodGroup
            {
                ClientName = text,
                ClientIdNumber = EmployeeNumber,
                WorkEntries =
                [
                    new ClientWorkExportEntry
                    {
                        WorkDate = WorkDate,
                        StartTime = ShiftStart,
                        EndTime = ShiftEnd,
                        WorkTime = WorkedHours,
                        Information = text,
                        Changes = [Change(text)],
                        Expenses = [new ExpensesExportEntry { Amount = ExpenseAmount, Description = text }],
                        Breaks = [Break(text)],
                    },
                ],
                Absences = [Break(text)],
            },
        ],
    };

    private static WorkChangeExportEntry Change(string text) => new()
    {
        Type = WorkChangeType.CorrectionEnd,
        ChangeTime = ChangeHours,
        StartTime = ShiftEnd,
        EndTime = ShiftEnd,
        Description = text,
        ReplaceEmployeeName = text,
    };

    private static BreakExportEntry Break(string text) => new()
    {
        AbsenceName = text,
        BreakDate = WorkDate,
        StartTime = ShiftStart,
        EndTime = ShiftStart,
        BreakTime = BreakHours,
    };

    private static PayrollExportData PayrollData(string text) => new()
    {
        StartDate = WorkDate,
        EndDate = WorkDate,
        Employees =
        [
            new PayrollEmployee
            {
                IdNumber = EmployeeNumber,
                FullName = text,
                FirstName = text,
                LastName = text,
                Entries =
                [
                    new PayrollDayEntry { Date = WorkDate, Kind = PayrollEntryKind.WorkHours, Quantity = WorkedHours, Unit = PayrollQuantityUnit.Hours },
                    new PayrollDayEntry { Date = WorkDate, Kind = PayrollEntryKind.Absence, Quantity = AbsenceDays, Unit = PayrollQuantityUnit.Days, AbsenceId = AbsenceId },
                ],
            },
        ],
    };

    private static PayrollExportGroupConfig FreeTextWageTypes(string text) => new()
    {
        Encoding = Utf8EncodingName,
        BaseWageType = text,
        SurchargeWageType = text,
        AbsenceMappingJson = JsonSerializer.Serialize(new Dictionary<string, PayrollAbsenceMapping>
        {
            [AbsenceId.ToString()] = new() { WageType = text },
        }),
    };

    private static PayrollExportGroupConfig CodeWageTypes() => new()
    {
        Encoding = Utf8EncodingName,
        BaseWageType = CodeWageType,
    };
}
