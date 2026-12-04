// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Unit tests for the Abacus AbaConnect "LOHN FlatPreEntry" CH formatter: XML envelope structure,
/// one numbered Transaction per PreEntry, field population (no Factor), exact PreEntry output, PayrollType validation (1-8 digits), surcharge gating and
/// skip accounting for unmapped base wages, surcharges and absences.
/// </summary>

using System.Text;
using System.Xml.Linq;
using System.Xml.XPath;
using Klacks.Api.Application.Constants;
using Klacks.Api.Domain.Enums;
using Klacks.Api.Domain.Models.Exports.Payroll;
using Klacks.Api.Infrastructure.Services.Exports;
using Shouldly;

namespace Klacks.UnitTest.Infrastructure.Services.Exports;

[TestFixture]
public class AbaConnectChExportFormatterTests
{
    private const string PreEntryXPath = "Task/Transaction/PreEntry";

    private AbaConnectChExportFormatter _formatter = null!;

    [SetUp]
    public void Setup()
    {
        _formatter = new AbaConnectChExportFormatter();
    }

    private static PayrollExportGroupConfig Config(
        string baseWageType = "1000",
        string surchargeWageType = "",
        string absenceMappingJson = "{}")
    {
        return new PayrollExportGroupConfig
        {
            TargetSystem = PayrollExportConstants.FormatKeyAbaconnectCh,
            BaseWageType = baseWageType,
            SurchargeWageType = surchargeWageType,
            AbsenceMappingJson = absenceMappingJson,
        };
    }

    private static PayrollExportData DataWith(params PayrollDayEntry[] entries)
    {
        return new PayrollExportData
        {
            StartDate = new DateOnly(2026, 1, 1),
            EndDate = new DateOnly(2026, 1, 31),
            Employees =
            [
                new PayrollEmployee
                {
                    ClientId = Guid.NewGuid(),
                    IdNumber = 42,
                    FullName = "Muster, Max",
                    Entries = entries.ToList(),
                },
            ],
        };
    }

    private static XDocument Parse(byte[] content)
    {
        return XDocument.Parse(Encoding.UTF8.GetString(content));
    }

    [Test]
    public void Format_ExposesFormatKeyContentTypeAndExtension()
    {
        _formatter.FormatKey.ShouldBe(PayrollExportConstants.FormatKeyAbaconnectCh);
        _formatter.ContentType.ShouldBe(PayrollExportConstants.ContentTypeXml);
        _formatter.FileExtension.ShouldBe(PayrollExportConstants.FileExtensionXml);
    }

    [Test]
    public void Format_WorkHours_ProducesEnvelopeWithTaskCountAndParameterBlock()
    {
        var data = DataWith(new PayrollDayEntry
        {
            Date = new DateOnly(2026, 1, 15),
            Kind = PayrollEntryKind.WorkHours,
            Quantity = 8.5m,
        });

        var result = _formatter.Format(data, Config());
        var xml = Parse(result.Content);

        xml.Root!.Name.LocalName.ShouldBe("AbaConnectContainer");
        xml.Root.Element("TaskCount")!.Value.ShouldBe("1");

        var parameter = xml.Root.Element("Task")!.Element("Parameter")!;
        parameter.Element("Application")!.Value.ShouldBe("LOHN");
        parameter.Element("Id")!.Value.ShouldBe("FlatPreEntry");
        parameter.Element("MapId")!.Value.ShouldBe("AbaDefault");
        parameter.Element("Version")!.Value.ShouldBe("2020.00");
    }

    [Test]
    public void Format_WorkHours_PopulatesEmployeeNumberPeriodDatePayrollTypeAndAmount_WithoutFactor()
    {
        var data = DataWith(new PayrollDayEntry
        {
            Date = new DateOnly(2026, 1, 15),
            Kind = PayrollEntryKind.WorkHours,
            Quantity = 8.5m,
        });

        var result = _formatter.Format(data, Config(baseWageType: "1000"));
        var xml = Parse(result.Content);
        var preEntry = xml.Root!.XPathSelectElement(PreEntryXPath);

        preEntry.ShouldNotBeNull();
        preEntry!.Attribute("mode")!.Value.ShouldBe("SAVE");
        preEntry.Element("EmployeeNumber")!.Value.ShouldBe("42");
        preEntry.Element("PeriodDate")!.Value.ShouldBe("2026-01-15");
        preEntry.Element("PeriodNumber")!.Value.ShouldBe("01");
        preEntry.Element("PayrollType")!.Value.ShouldBe("1000");
        preEntry.Element("Amount")!.Value.ShouldBe("8.500000");
        preEntry.Element("Factor").ShouldBeNull();

        result.RecordCount.ShouldBe(1);
        result.SkippedAbsenceCount.ShouldBe(0);
    }

    [Test]
    public void Format_Surcharge_IsOmittedWhenNoSurchargeWageTypeConfigured()
    {
        var data = DataWith(new PayrollDayEntry
        {
            Date = new DateOnly(2026, 1, 15),
            Kind = PayrollEntryKind.Surcharge,
            Quantity = 2m,
        });

        var result = _formatter.Format(data, Config(surchargeWageType: string.Empty));
        var xml = Parse(result.Content);

        result.RecordCount.ShouldBe(0);
        xml.Root!.XPathSelectElements(PreEntryXPath).ShouldBeEmpty();
    }

    [Test]
    public void Format_Surcharge_IsEmittedWithSurchargeWageTypeWhenConfigured()
    {
        var data = DataWith(new PayrollDayEntry
        {
            Date = new DateOnly(2026, 1, 15),
            Kind = PayrollEntryKind.Surcharge,
            Quantity = 2m,
        });

        var result = _formatter.Format(data, Config(surchargeWageType: "1500"));
        var xml = Parse(result.Content);
        var preEntry = xml.Root!.XPathSelectElement(PreEntryXPath);

        result.RecordCount.ShouldBe(1);
        preEntry!.Element("PayrollType")!.Value.ShouldBe("1500");
        preEntry.Element("Amount")!.Value.ShouldBe("2.000000");
    }

    [Test]
    public void Format_MappedAbsence_UsesConfiguredWageType()
    {
        var absenceId = Guid.NewGuid();
        var mapping = $"{{\"{absenceId}\":{{\"ausfallschluessel\":\"01\",\"wageType\":\"2000\"}}}}";

        var data = DataWith(new PayrollDayEntry
        {
            Date = new DateOnly(2026, 1, 20),
            Kind = PayrollEntryKind.Absence,
            Quantity = 8m,
            AbsenceId = absenceId,
        });

        var result = _formatter.Format(data, Config(absenceMappingJson: mapping));
        var xml = Parse(result.Content);
        var preEntry = xml.Root!.XPathSelectElement(PreEntryXPath);

        result.RecordCount.ShouldBe(1);
        result.SkippedAbsenceCount.ShouldBe(0);
        preEntry!.Element("PayrollType")!.Value.ShouldBe("2000");
        preEntry.Element("Amount")!.Value.ShouldBe("8.000000");
    }

    [Test]
    public void Format_UnmappedAbsence_IsSkippedAndCounted()
    {
        var data = DataWith(new PayrollDayEntry
        {
            Date = new DateOnly(2026, 1, 20),
            Kind = PayrollEntryKind.Absence,
            Quantity = 8m,
            AbsenceId = Guid.NewGuid(),
        });

        var result = _formatter.Format(data, Config(absenceMappingJson: "{}"));
        var xml = Parse(result.Content);

        result.RecordCount.ShouldBe(0);
        result.SkippedAbsenceCount.ShouldBe(1);
        xml.Root!.XPathSelectElements(PreEntryXPath).ShouldBeEmpty();
    }

    [Test]
    public void Format_WorkHours_DerivesPeriodNumberFromEntryMonth()
    {
        var data = DataWith(new PayrollDayEntry
        {
            Date = new DateOnly(2026, 11, 3),
            Kind = PayrollEntryKind.WorkHours,
            Quantity = 8m,
        });

        var result = _formatter.Format(data, Config());
        var xml = Parse(result.Content);
        var preEntry = xml.Root!.XPathSelectElement(PreEntryXPath);

        preEntry!.Element("PeriodNumber")!.Value.ShouldBe("11");
    }

    [Test]
    public void Format_MultipleEntries_ProducesOneTaskWithOneNumberedTransactionPerPreEntry()
    {
        var data = DataWith(
            new PayrollDayEntry
            {
                Date = new DateOnly(2026, 1, 15),
                Kind = PayrollEntryKind.WorkHours,
                Quantity = 8m,
            },
            new PayrollDayEntry
            {
                Date = new DateOnly(2026, 1, 16),
                Kind = PayrollEntryKind.WorkHours,
                Quantity = 7m,
            });

        var result = _formatter.Format(data, Config());
        var xml = Parse(result.Content);

        xml.Root!.Elements("Task").Count().ShouldBe(1);
        var transactions = xml.Root!.Element("Task")!.Elements("Transaction").ToList();

        transactions.Select(t => t.Attribute("id")!.Value).ShouldBe(new[] { "1", "2" });
        transactions.ShouldAllBe(t => t.Elements().Count() == 1 && t.Elements("PreEntry").Count() == 1);
        transactions.Select(t => t.Element("PreEntry")!.Element("PeriodDate")!.Value).ShouldBe(new[] { "2026-01-15", "2026-01-16" });
        result.RecordCount.ShouldBe(2);
    }

    [Test]
    public void Format_SkippedEntryBetweenWrittenOnes_LeavesNoGapInTransactionIds()
    {
        var data = DataWith(
            new PayrollDayEntry
            {
                Date = new DateOnly(2026, 1, 15),
                Kind = PayrollEntryKind.WorkHours,
                Quantity = 8m,
            },
            new PayrollDayEntry
            {
                Date = new DateOnly(2026, 1, 16),
                Kind = PayrollEntryKind.Surcharge,
                Quantity = 2m,
            },
            new PayrollDayEntry
            {
                Date = new DateOnly(2026, 1, 17),
                Kind = PayrollEntryKind.WorkHours,
                Quantity = 7m,
            });

        var result = _formatter.Format(data, Config(surchargeWageType: string.Empty));
        var transactions = Parse(result.Content).Root!.Element("Task")!.Elements("Transaction").ToList();

        transactions.Select(t => t.Attribute("id")!.Value).ShouldBe(new[] { "1", "2" });
        transactions.Select(t => t.Element("PreEntry")!.Element("PeriodDate")!.Value).ShouldBe(new[] { "2026-01-15", "2026-01-17" });
        result.RecordCount.ShouldBe(2);
        result.SkippedUnmappedSurchargeCount.ShouldBe(1);
    }

    [Test]
    public void Format_NoWrittenEntry_ProducesTaskWithoutTransaction()
    {
        var data = DataWith(new PayrollDayEntry
        {
            Date = new DateOnly(2026, 1, 15),
            Kind = PayrollEntryKind.Surcharge,
            Quantity = 2m,
        });

        var result = _formatter.Format(data, Config(surchargeWageType: string.Empty));
        var task = Parse(result.Content).Root!.Element("Task")!;

        task.Element("Parameter").ShouldNotBeNull();
        task.Elements("Transaction").ShouldBeEmpty();
    }

    [Test]
    public void Format_WorkHours_WritesExactPreEntryWithoutFactor()
    {
        var data = DataWith(new PayrollDayEntry
        {
            Date = new DateOnly(2026, 1, 15),
            Kind = PayrollEntryKind.WorkHours,
            Quantity = 8.5m,
        });

        var text = Encoding.UTF8.GetString(_formatter.Format(data, Config(baseWageType: "1000")).Content);

        text.ShouldContain(
            "    <Transaction id=\"1\">\r\n"
            + "      <PreEntry mode=\"SAVE\">\r\n"
            + "        <EmployeeNumber>42</EmployeeNumber>\r\n"
            + "        <PeriodDate>2026-01-15</PeriodDate>\r\n"
            + "        <PeriodNumber>01</PeriodNumber>\r\n"
            + "        <PayrollType>1000</PayrollType>\r\n"
            + "        <Amount>8.500000</Amount>\r\n"
            + "      </PreEntry>\r\n"
            + "    </Transaction>\r\n");
        text.ShouldNotContain("Factor");
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("LOHN")]
    [TestCase("10.5")]
    [TestCase("-1000")]
    [TestCase("123456789")]
    public void Format_WorkHoursWithEmptyOrNonNumericBaseWageType_IsSkippedAndCounted(string baseWageType)
    {
        var data = DataWith(new PayrollDayEntry
        {
            Date = new DateOnly(2026, 1, 15),
            Kind = PayrollEntryKind.WorkHours,
            Quantity = 8m,
        });

        var result = _formatter.Format(data, Config(baseWageType: baseWageType));

        Parse(result.Content).Root!.XPathSelectElements(PreEntryXPath).ShouldBeEmpty();
        result.RecordCount.ShouldBe(0);
        result.EmittedEntryCount.ShouldBe(0);
        result.SkippedUnmappedBaseWageCount.ShouldBe(1);
    }

    [TestCase("1")]
    [TestCase("12345678")]
    [TestCase(" 1000 ")]
    public void Format_PayrollTypeOfOneToEightDigits_IsWrittenTrimmed(string baseWageType)
    {
        var data = DataWith(new PayrollDayEntry
        {
            Date = new DateOnly(2026, 1, 15),
            Kind = PayrollEntryKind.WorkHours,
            Quantity = 8m,
        });

        var result = _formatter.Format(data, Config(baseWageType: baseWageType));
        var preEntry = Parse(result.Content).Root!.XPathSelectElement(PreEntryXPath);

        preEntry!.Element("PayrollType")!.Value.ShouldBe(baseWageType.Trim());
        result.RecordCount.ShouldBe(1);
    }

    [Test]
    public void Format_SurchargeWithNonNumericSurchargeWageType_IsSkippedAndCounted()
    {
        var data = DataWith(new PayrollDayEntry
        {
            Date = new DateOnly(2026, 1, 15),
            Kind = PayrollEntryKind.Surcharge,
            Quantity = 2m,
        });

        var result = _formatter.Format(data, Config(surchargeWageType: "ZUSCHLAG"));

        result.RecordCount.ShouldBe(0);
        result.SkippedUnmappedSurchargeCount.ShouldBe(1);
    }

    [TestCase("")]
    [TestCase(" ")]
    [TestCase("K01")]
    public void Format_AbsenceMappedToEmptyOrNonNumericWageType_IsSkippedAndCounted(string wageType)
    {
        var absenceId = Guid.NewGuid();
        var mapping = $"{{\"{absenceId}\":{{\"WageType\":\"{wageType}\",\"Ausfallschluessel\":\"K\"}}}}";
        var data = DataWith(new PayrollDayEntry
        {
            Date = new DateOnly(2026, 1, 20),
            Kind = PayrollEntryKind.Absence,
            Quantity = 8m,
            AbsenceId = absenceId,
        });

        var result = _formatter.Format(data, Config(absenceMappingJson: mapping));

        Parse(result.Content).Root!.XPathSelectElements(PreEntryXPath).ShouldBeEmpty();
        result.RecordCount.ShouldBe(0);
        result.SkippedAbsenceCount.ShouldBe(1);
    }
}
