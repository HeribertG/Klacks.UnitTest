// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Pins the KLARA lines: one per person, calendar month and code; quantities summed and rounded once to two decimals;
/// worked hours, surcharges and absences to their targets; unmapped sources, unit mismatches and non-positive sums are
/// blocked; the content hash changes with the quantity.
/// </summary>

using Klacks.Api.Application.DTOs.Exports.Klara;
using Klacks.Api.Application.Services.Exports.Klara;
using Klacks.Api.Domain.Models.Exports.Payroll;
using static Klacks.UnitTest.Application.Services.Exports.Klara.KlaraTestKit;

namespace Klacks.UnitTest.Application.Services.Exports.Klara;

[TestFixture]
public class KlaraLineBuilderTests
{
    [Test]
    public void Entries_AreSummedPerMonthAndCode()
    {
        var person = Person(12, "Anna",
            Hours(new DateOnly(2027, 1, 4), 8m),
            Hours(new DateOnly(2027, 1, 5), 8.125m),
            Hours(new DateOnly(2027, 2, 1), 4m),
            Surcharge(new DateOnly(2027, 1, 5), 1.5m),
            AbsenceDays(new DateOnly(2027, 1, 6), 1m));

        var lines = KlaraLineBuilder.Build([person], Mapping());

        lines.Count.ShouldBe(4);
        lines.ShouldAllBe(l => l.BlockReason == KlaraLineBlockReason.None);
        var januaryBase = lines.Single(l => l.Month == January && l.KlaraCode == BaseCode);
        januaryBase.Quantity.ShouldBe(16.13m);
        januaryBase.Unit.ShouldBe(PayrollQuantityUnit.Hours);
        lines.Single(l => l.Month == new DateOnly(2027, 2, 1)).Quantity.ShouldBe(4m);
        lines.Single(l => l.KlaraCode == SurchargeCode).Quantity.ShouldBe(1.5m);
        var absence = lines.Single(l => l.KlaraCode == AbsenceCode);
        absence.Unit.ShouldBe(PayrollQuantityUnit.Days);
        absence.Sources.ShouldBe("absence:" + AbsenceId);
    }

    [Test]
    public void AnUnmappedSource_IsABlockedLine()
    {
        var mapping = Mapping();
        mapping.SurchargeHours = null;

        var lines = KlaraLineBuilder.Build([Person(12, "Anna", Surcharge(January, 2m))], mapping);

        var line = lines.Single();
        line.BlockReason.ShouldBe(KlaraLineBlockReason.UnmappedWageType);
        line.KlaraCode.ShouldBeEmpty();
    }

    [Test]
    public void AnotherUnitThanDeclared_BlocksTheLine()
    {
        var dayBasedWork = new PayrollDayEntry
        {
            Date = January,
            Kind = PayrollEntryKind.WorkHours,
            Quantity = 1m,
            Unit = PayrollQuantityUnit.Days,
        };

        var lines = KlaraLineBuilder.Build([Person(12, "Anna", Hours(January, 8m), dayBasedWork)], Mapping());

        lines.Single().BlockReason.ShouldBe(KlaraLineBlockReason.UnitMismatch);
    }

    [Test]
    public void ANonPositiveSum_IsBlocked()
    {
        var lines = KlaraLineBuilder.Build([Person(12, "Anna", Hours(January, 2m), Hours(January, -2m))], Mapping());

        lines.Single().BlockReason.ShouldBe(KlaraLineBlockReason.QuantityNotPositive);
    }

    [Test]
    public void TheContentHash_FollowsTheQuantity()
    {
        var first = KlaraLineBuilder.Build([Person(12, "Anna", Hours(January, 8m))], Mapping()).Single();
        var same = KlaraLineBuilder.ComputeContentHash(first.ClientId, January, BaseCode, PayrollQuantityUnit.Hours, 8m);
        var other = KlaraLineBuilder.ComputeContentHash(first.ClientId, January, BaseCode, PayrollQuantityUnit.Hours, 8.5m);

        first.ContentHash.ShouldBe(same);
        other.ShouldNotBe(same);
    }

    [Test]
    public void TwoSourcesOnOneCode_AreOneLine()
    {
        var mapping = Mapping();
        mapping.SurchargeHours = new KlaraWageTypeTargetDto { Code = BaseCode, Unit = PayrollQuantityUnit.Hours };

        var lines = KlaraLineBuilder.Build([Person(12, "Anna", Hours(January, 8m), Surcharge(January, 1m))], mapping);

        var line = lines.Single();
        line.Quantity.ShouldBe(9m);
        line.Sources.ShouldBe("base,surcharge");
    }
}
