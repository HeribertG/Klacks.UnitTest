// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Unit tests for the Banana Accounting Plus Time Sheet formatter: payroll family key, ZIP packaging with one
/// tab-separated file per employee and calendar year named from IdNumber and year, exact NameXml header line, one line
/// per date with per-column sums, h:mm notation (rounding, sums above 24 hours, negative sums), absence column mapping
/// (case-insensitive, unmapped and unknown values counted), day-based entries counted as unsupported unit, no wage
/// type required, UTF-8 without BOM, LF line endings, culture independence, no personal text and empty input.
/// </summary>
using System.Globalization;
using System.IO.Compression;
using System.Text;
using Klacks.Api.Application.Constants;
using Klacks.Api.Domain.Enums;
using Klacks.Api.Domain.Interfaces.Exports;
using Klacks.Api.Domain.Models.Exports.Payroll;
using Klacks.Api.Infrastructure.Services.Exports;
using Shouldly;

namespace Klacks.UnitTest.Infrastructure.Services.Exports;

[TestFixture]
public class BananaChExportFormatterTests
{
    private const string Header =
        "Date\tTimeWork1\tTimeSurchargeManual\tTimeAbsenceSick\tTimeAbsenceHoliday\tTimeAbsenceService\tTimeAbsenceOther\tNotes";

    private static readonly Guid SickId = Guid.Parse("b1000000-0000-4000-8000-000000000001");
    private static readonly Guid HolidayId = Guid.Parse("b1000000-0000-4000-8000-000000000002");
    private static readonly Guid ServiceId = Guid.Parse("b1000000-0000-4000-8000-000000000003");
    private static readonly Guid OtherId = Guid.Parse("b1000000-0000-4000-8000-000000000004");
    private static readonly Guid UnknownValueId = Guid.Parse("b1000000-0000-4000-8000-000000000005");
    private static readonly Guid UnmappedId = Guid.Parse("b1000000-0000-4000-8000-000000000006");

    private BananaChExportFormatter _formatter = null!;

    [SetUp]
    public void Setup()
    {
        _formatter = new BananaChExportFormatter();
    }

    [Test]
    public void IsPayrollFormatter_WithBananaKey_AndZipOutput()
    {
        IPayrollExportFormatter formatter = _formatter;

        formatter.FormatKey.ShouldBe(PayrollExportConstants.FormatKeyBananaCh);
        formatter.FormatKey.ShouldBe("banana-ch");
        formatter.ContentType.ShouldBe("application/zip");
        formatter.FileExtension.ShouldBe(".zip");
    }

    [Test]
    public void Format_WritesExactHeader_AndOneLinePerDate_WithSums()
    {
        var data = DataWith(
            42,
            Work(2026, 1, 15, 6m),
            Work(2026, 1, 15, 2.5m),
            Surcharge(2026, 1, 15, 0.5m),
            Surcharge(2026, 1, 15, 0.25m),
            Absence(2026, 1, 16, 8.4m, SickId));

        var result = _formatter.Format(data, Config(Mapping()));
        var files = ReadZip(result.Content);

        files.Keys.ShouldBe(["banana-timesheet-42-2026.txt"]);
        files["banana-timesheet-42-2026.txt"].ShouldBe(
            Header + "\n" +
            "2026-01-15\t8:30\t0:45\t\t\t\t\tKlacks\n" +
            "2026-01-16\t\t\t8:24\t\t\t\tKlacks\n");
        result.RecordCount.ShouldBe(2);
        result.EmittedEntryCount.ShouldBe(5);
        result.TotalSkippedCount.ShouldBe(0);
    }

    [Test]
    public void Format_SortsDates_RegardlessOfEntryOrder()
    {
        var data = DataWith(7, Work(2026, 3, 2, 1m), Work(2026, 3, 1, 2m));

        var lines = ReadZip(_formatter.Format(data, Config()).Content)["banana-timesheet-7-2026.txt"].Split('\n');

        lines[1].ShouldStartWith("2026-03-01\t2:00");
        lines[2].ShouldStartWith("2026-03-02\t1:00");
    }

    [TestCase(8.5, "8:30")]
    [TestCase(0.75, "0:45")]
    [TestCase(0, "0:00")]
    [TestCase(25.25, "25:15")]
    [TestCase(1.0083, "1:00")]
    [TestCase(1.00833333, "1:00")]
    [TestCase(1.0084, "1:01")]
    [TestCase(0.991666666, "0:59")]
    [TestCase(0.9999, "1:00")]
    [TestCase(-0.5, "-0:30")]
    [TestCase(-1.75, "-1:45")]
    public void FormatTime_UsesHoursAndMinutes_RoundedHalfAwayFromZero(decimal hours, string expected)
    {
        BananaChExportFormatter.FormatTime(hours).ShouldBe(expected);
    }

    [Test]
    public void FormatTime_RoundsAnExactHalfMinute_AwayFromZero()
    {
        BananaChExportFormatter.FormatTime(0.075m).ShouldBe("0:05");
        BananaChExportFormatter.FormatTime(-0.075m).ShouldBe("-0:05");
    }

    [Test]
    public void Format_SumsBeforeRounding_AndAllowsMoreThan24Hours()
    {
        var data = DataWith(5, Work(2026, 2, 1, 12.5m), Work(2026, 2, 1, 12.75m), Work(2026, 2, 2, 0.008m), Work(2026, 2, 2, 0.008m));

        var lines = ReadZip(_formatter.Format(data, Config()).Content)["banana-timesheet-5-2026.txt"].Split('\n');

        lines[1].ShouldStartWith("2026-02-01\t25:15\t");
        lines[2].ShouldStartWith("2026-02-02\t0:01\t");
    }

    [Test]
    public void Format_SplitsAnEmployee_PerCalendarYear()
    {
        var data = DataWith(9, Work(2025, 12, 31, 8m), Work(2026, 1, 1, 4m));

        var result = _formatter.Format(data, Config());
        var files = ReadZip(result.Content);

        files.Keys.ShouldBe(["banana-timesheet-9-2025.txt", "banana-timesheet-9-2026.txt"], ignoreOrder: true);
        files["banana-timesheet-9-2025.txt"].ShouldBe(Header + "\n2025-12-31\t8:00\t\t\t\t\t\tKlacks\n");
        files["banana-timesheet-9-2026.txt"].ShouldBe(Header + "\n2026-01-01\t4:00\t\t\t\t\t\tKlacks\n");
        result.RecordCount.ShouldBe(2);
    }

    [Test]
    public void Format_WritesOneFilePerEmployee_NamedOnlyFromIdNumberAndYear()
    {
        var first = Employee(11, "=Muster, Max", Work(2026, 1, 5, 8m));
        var second = Employee(12, "Öhlund, Björn", Work(2026, 1, 5, 6m));

        var result = _formatter.Format(new PayrollExportData { Employees = [first, second] }, Config());
        var files = ReadZip(result.Content);

        files.Keys.ShouldBe(["banana-timesheet-11-2026.txt", "banana-timesheet-12-2026.txt"], ignoreOrder: true);
        files.Values.ShouldAllBe(content => !content.Contains("Muster") && !content.Contains("Öhlund"));
    }

    [Test]
    public void Format_DuplicateIdNumber_GetsASuffixedEntryName()
    {
        var first = Employee(0, "A", Work(2026, 1, 5, 8m));
        var second = Employee(0, "B", Work(2026, 1, 5, 6m));

        var files = ReadZip(_formatter.Format(new PayrollExportData { Employees = [first, second] }, Config()).Content);

        files.Keys.ShouldBe(["banana-timesheet-0-2026.txt", "banana-timesheet-0_2-2026.txt"], ignoreOrder: true);
    }

    [Test]
    public void Format_MapsAbsences_ToTheFourColumns_CaseInsensitive()
    {
        var data = DataWith(
            3,
            Absence(2026, 4, 1, 1m, SickId),
            Absence(2026, 4, 1, 2m, HolidayId),
            Absence(2026, 4, 1, 3m, ServiceId),
            Absence(2026, 4, 1, 4m, OtherId));

        var result = _formatter.Format(data, Config(Mapping()));

        ReadZip(result.Content)["banana-timesheet-3-2026.txt"]
            .ShouldBe(Header + "\n2026-04-01\t\t\t1:00\t2:00\t3:00\t4:00\tKlacks\n");
        result.EmittedEntryCount.ShouldBe(4);
        result.SkippedAbsenceCount.ShouldBe(0);
    }

    [Test]
    public void Format_UnmappedUnknownAndIdlessAbsences_AreCounted_NotWritten()
    {
        var data = DataWith(
            3,
            Work(2026, 4, 2, 8m),
            Absence(2026, 4, 1, 1m, UnmappedId),
            Absence(2026, 4, 1, 1m, UnknownValueId),
            Absence(2026, 4, 1, 1m, null));

        var result = _formatter.Format(data, Config(Mapping()));

        ReadZip(result.Content)["banana-timesheet-3-2026.txt"].ShouldBe(Header + "\n2026-04-02\t8:00\t\t\t\t\t\tKlacks\n");
        result.SkippedAbsenceCount.ShouldBe(3);
        result.EmittedEntryCount.ShouldBe(1);
        result.RecordCount.ShouldBe(1);
    }

    [Test]
    public void Format_InvalidAbsenceMapping_IsReported()
    {
        var result = _formatter.Format(DataWith(3, Absence(2026, 4, 1, 1m, SickId)), Config("{ not json"));

        result.AbsenceMappingInvalid.ShouldBeTrue();
        result.SkippedAbsenceCount.ShouldBe(1);
    }

    [Test]
    public void Format_DayBasedEntries_AreCountedAsUnsupportedUnit()
    {
        var data = DataWith(
            3,
            Work(2026, 4, 1, 8m),
            Entry(2026, 4, 2, PayrollEntryKind.Absence, 1m, PayrollQuantityUnit.Days, SickId),
            Entry(2026, 4, 2, PayrollEntryKind.WorkHours, 1m, PayrollQuantityUnit.Days, null),
            Entry(2026, 4, 2, PayrollEntryKind.Surcharge, 1m, PayrollQuantityUnit.Days, null));

        var result = _formatter.Format(data, Config(Mapping()));

        ReadZip(result.Content)["banana-timesheet-3-2026.txt"].ShouldBe(Header + "\n2026-04-01\t8:00\t\t\t\t\t\tKlacks\n");
        result.SkippedUnsupportedUnitCount.ShouldBe(3);
        result.EmittedEntryCount.ShouldBe(1);
    }

    [Test]
    public void Format_UnknownKind_IsCounted()
    {
        var result = _formatter.Format(
            DataWith(3, Entry(2026, 4, 1, (PayrollEntryKind)99, 1m, PayrollQuantityUnit.Hours, null)),
            Config());

        result.SkippedUnsupportedKindCount.ShouldBe(1);
        ReadZip(result.Content).ShouldBeEmpty();
    }

    [Test]
    public void Format_NeedsNoWageTypes_ForWorkAndSurcharge()
    {
        var config = new PayrollExportGroupConfig
        {
            TargetSystem = PayrollExportConstants.FormatKeyBananaCh,
            BaseWageType = string.Empty,
            SurchargeWageType = string.Empty,
            AbsenceMappingJson = "{}",
        };

        var result = _formatter.Format(DataWith(3, Work(2026, 4, 1, 8m), Surcharge(2026, 4, 1, 1m)), config);

        result.EmittedEntryCount.ShouldBe(2);
        result.SkippedUnmappedBaseWageCount.ShouldBe(0);
        result.SkippedUnmappedSurchargeCount.ShouldBe(0);
        ReadZip(result.Content)["banana-timesheet-3-2026.txt"].ShouldBe(Header + "\n2026-04-01\t8:00\t1:00\t\t\t\t\tKlacks\n");
    }

    [Test]
    public void Format_WritesUtf8WithoutBom_AndLfLineEndings()
    {
        var bytes = ReadZipBytes(_formatter.Format(DataWith(3, Work(2026, 4, 1, 8m)), Config()).Content)
            .Single().Value;

        bytes.Take(3).SequenceEqual(Encoding.UTF8.GetPreamble()).ShouldBeFalse();
        bytes[0].ShouldBe((byte)'D');
        Encoding.UTF8.GetString(bytes).ShouldNotContain("\r");
    }

    [TestCase("de-CH")]
    [TestCase("tr-TR")]
    [TestCase("ar-SA")]
    public void Format_IsCultureIndependent(string cultureName)
    {
        var previous = CultureInfo.CurrentCulture;
        var previousUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(cultureName);
            CultureInfo.CurrentUICulture = new CultureInfo(cultureName);

            var files = ReadZip(_formatter.Format(DataWith(1234, Work(2026, 4, 1, 8.5m), Absence(2026, 4, 1, 1.25m, SickId)), Config("{\"" + SickId + "\":{\"WageType\":\"SICK\"}}")).Content);

            files.Keys.ShouldBe(["banana-timesheet-1234-2026.txt"]);
            files["banana-timesheet-1234-2026.txt"].ShouldBe(Header + "\n2026-04-01\t8:30\t\t1:15\t\t\t\tKlacks\n");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            CultureInfo.CurrentUICulture = previousUi;
        }
    }

    [Test]
    public void Format_EmptyInput_ReturnsNoContent()
    {
        var result = _formatter.Format(new PayrollExportData(), Config());

        result.Content.ShouldBeEmpty();
        result.RecordCount.ShouldBe(0);
        result.EmittedEntryCount.ShouldBe(0);
    }

    [Test]
    public void Format_EmployeeWithOnlySkippedEntries_GetsNoFile()
    {
        var result = _formatter.Format(DataWith(3, Absence(2026, 4, 1, 1m, UnmappedId)), Config(Mapping()));

        ReadZip(result.Content).ShouldBeEmpty();
        result.RecordCount.ShouldBe(0);
    }

    [Test]
    public void Format_DataLines_ContainOnlyDatesTimesAndTheFixedNotesValue()
    {
        var data = new PayrollExportData
        {
            Employees =
            [
                Employee(21, "=HYPERLINK(\"x\"), @Max", Work(2026, 2, 1, 7.75m), Surcharge(2026, 2, 1, 1m),
                    Absence(2026, 2, 2, 8m, SickId), Absence(2026, 2, 3, 8m, HolidayId),
                    Absence(2026, 2, 4, 4m, ServiceId), Absence(2026, 2, 5, 2.5m, OtherId), Work(2026, 2, 6, -1.5m)),
            ],
        };

        var content = ReadZip(_formatter.Format(data, Config(Mapping())).Content)["banana-timesheet-21-2026.txt"];
        var lines = content.TrimEnd('\n').Split('\n');

        lines[0].ShouldBe(Header);
        lines.Length.ShouldBe(7);
        lines.Skip(1).ShouldAllBe(line =>
            System.Text.RegularExpressions.Regex.IsMatch(line, @"^\d{4}-\d{2}-\d{2}(\t(-?\d+:\d{2})?){6}\tKlacks$"));
    }

    private static PayrollExportGroupConfig Config(string absenceMappingJson = "{}") => new()
    {
        TargetSystem = PayrollExportConstants.FormatKeyBananaCh,
        AbsenceMappingJson = absenceMappingJson,
    };

    private static string Mapping() =>
        "{" +
        $"\"{SickId}\":{{\"WageType\":\"sick\"}}," +
        $"\"{HolidayId}\":{{\"WageType\":\"Holiday\"}}," +
        $"\"{ServiceId}\":{{\"WageType\":\"SERVICE\"}}," +
        $"\"{OtherId}\":{{\"WageType\":\" Other \"}}," +
        $"\"{UnknownValueId}\":{{\"WageType\":\"2000\"}}" +
        "}";

    private static PayrollExportData DataWith(int idNumber, params PayrollDayEntry[] entries) =>
        new() { Employees = [Employee(idNumber, "Muster, Max", entries)] };

    private static PayrollEmployee Employee(int idNumber, string fullName, params PayrollDayEntry[] entries) => new()
    {
        ClientId = Guid.NewGuid(),
        IdNumber = idNumber,
        FullName = fullName,
        LastName = fullName,
        Entries = entries.ToList(),
    };

    private static PayrollDayEntry Work(int year, int month, int day, decimal hours) =>
        Entry(year, month, day, PayrollEntryKind.WorkHours, hours, PayrollQuantityUnit.Hours, null);

    private static PayrollDayEntry Surcharge(int year, int month, int day, decimal hours) =>
        Entry(year, month, day, PayrollEntryKind.Surcharge, hours, PayrollQuantityUnit.Hours, null);

    private static PayrollDayEntry Absence(int year, int month, int day, decimal hours, Guid? absenceId) =>
        Entry(year, month, day, PayrollEntryKind.Absence, hours, PayrollQuantityUnit.Hours, absenceId);

    private static PayrollDayEntry Entry(
        int year, int month, int day, PayrollEntryKind kind, decimal quantity, PayrollQuantityUnit unit, Guid? absenceId) => new()
    {
        Date = new DateOnly(year, month, day),
        Kind = kind,
        Quantity = quantity,
        Unit = unit,
        AbsenceId = absenceId,
    };

    private static Dictionary<string, string> ReadZip(byte[] content) =>
        ReadZipBytes(content).ToDictionary(e => e.Key, e => Encoding.UTF8.GetString(e.Value));

    private static Dictionary<string, byte[]> ReadZipBytes(byte[] content)
    {
        using var archive = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read);
        var result = new Dictionary<string, byte[]>();
        foreach (var entry in archive.Entries)
        {
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            result[entry.FullName] = buffer.ToArray();
        }

        return result;
    }
}
