// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Pins the trigger characters of CsvFormulaGuard: a value starting with =, +, -, @, tab, carriage return or line
/// feed gets a leading single quote; every other value, a trigger that is not the first character, and an empty
/// value come back unchanged.
/// </summary>

using Klacks.Api.Infrastructure.Services.Exports;

namespace Klacks.UnitTest.Infrastructure.Services.Exports;

[TestFixture]
public class CsvFormulaGuardTests
{
    private const string GuardPrefix = "'";

    [TestCase("=1+1")]
    [TestCase("+41 79 000 00 00")]
    [TestCase("-2+3")]
    [TestCase("@SUM(A1)")]
    [TestCase("\t=1+1")]
    [TestCase("\r=1+1")]
    [TestCase("\n=1+1")]
    public void ValueStartingWithATrigger_IsPrefixed(string value)
    {
        CsvFormulaGuard.Neutralize(value).ShouldBe(GuardPrefix + value);
    }

    [TestCase("")]
    [TestCase("Mari Tamm")]
    [TestCase("1+1=2")]
    [TestCase("a@b.example")]
    [TestCase(" =1+1")]
    [TestCase("'=1+1")]
    public void OtherValue_ComesBackUnchanged(string value)
    {
        CsvFormulaGuard.Neutralize(value).ShouldBe(value);
    }
}
