// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Pins the exact number match against the KLARA employee list: 12 never matches 112 or 120, the chosen field decides,
/// two hits are ambiguous, no hit is not found, only ACTIVE employees can be sent and a person without a positive Klacks
/// number matches nobody.
/// </summary>

using Klacks.Api.Application.DTOs.Exports.Klara;
using Klacks.Api.Application.Services.Exports.Klara;

namespace Klacks.UnitTest.Application.Services.Exports.Klara;

[TestFixture]
public class KlaraEmployeeMatcherTests
{
    private static KlaraEmployee Employee(long id, string? number, string? personnel = null, string? status = "ACTIVE") =>
        new(id, "F", "L", number, personnel, status);

    [Test]
    public void ExactNumber_Matches_SubstringsDoNot()
    {
        var list = new[] { Employee(1, "112"), Employee(2, "120"), Employee(3, "12"), Employee(4, " 12"), Employee(5, "012") };

        var match = KlaraEmployeeMatcher.Match(list, KlaraEmployeeNumberField.EmployeeNumber, 12);

        match.BlockReason.ShouldBe(KlaraLineBlockReason.None);
        match.Employee!.Id.ShouldBe(3);
    }

    [Test]
    public void NoExactNumber_IsNotFound()
    {
        var match = KlaraEmployeeMatcher.Match(
            new[] { Employee(1, "112"), Employee(2, "E-12") }, KlaraEmployeeNumberField.EmployeeNumber, 12);

        match.BlockReason.ShouldBe(KlaraLineBlockReason.EmployeeNotFound);
        match.Employee.ShouldBeNull();
    }

    [Test]
    public void TwoHits_AreAmbiguous()
    {
        var match = KlaraEmployeeMatcher.Match(
            new[] { Employee(1, "12"), Employee(2, "12") }, KlaraEmployeeNumberField.EmployeeNumber, 12);

        match.BlockReason.ShouldBe(KlaraLineBlockReason.EmployeeAmbiguous);
        match.Employee.ShouldBeNull();
    }

    [Test]
    public void TheChosenField_Decides()
    {
        var list = new[] { Employee(1, "12", personnel: "99"), Employee(2, "99", personnel: "12") };

        KlaraEmployeeMatcher.Match(list, KlaraEmployeeNumberField.PersonnelNumber, 12).Employee!.Id.ShouldBe(2);
        KlaraEmployeeMatcher.Match(list, KlaraEmployeeNumberField.EmployeeNumber, 12).Employee!.Id.ShouldBe(1);
    }

    [TestCase("INACTIVE")]
    [TestCase("DRAFT")]
    [TestCase(null)]
    public void NotActive_IsBlocked(string? status)
    {
        var match = KlaraEmployeeMatcher.Match(
            new[] { Employee(1, "12", status: status) }, KlaraEmployeeNumberField.EmployeeNumber, 12);

        match.BlockReason.ShouldBe(KlaraLineBlockReason.EmployeeNotActive);
    }

    [TestCase(0)]
    [TestCase(-1)]
    public void APersonWithoutNumber_MatchesNobody(int idNumber)
    {
        var match = KlaraEmployeeMatcher.Match(
            new[] { Employee(1, idNumber.ToString()) }, KlaraEmployeeNumberField.EmployeeNumber, idNumber);

        match.BlockReason.ShouldBe(KlaraLineBlockReason.EmployeeNotFound);
    }
}
