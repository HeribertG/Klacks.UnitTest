// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Pins the setup-code comparison of the anonymous first start: dashes, whitespace and case do not matter, a missing
/// stored code or a missing input never matches, any other difference does not match. A stored code with fewer than
/// ten characters after normalisation counts as not configured and matches nothing, not even itself; ten are enough.
/// IsTooShort and IsTooLong name the codes the start-up report warns about.
/// </summary>

using Klacks.Api.Domain.Helpers;

namespace Klacks.UnitTest.Domain.Helpers;

[TestFixture]
public class FirstStartSetupCodeTests
{
    private const string StoredCode = "ABCD-EFGH-JK23";
    private const int MinimumLength = 10;

    [TestCase("ABCD-EFGH-JK23")]
    [TestCase("abcd-efgh-jk23")]
    [TestCase(" ABCDEFGHJK23 ")]
    [TestCase("ABCD EFGH JK23")]
    public void Matches_TheStoredCodeInAnyNotation(string supplied)
    {
        FirstStartSetupCode.Matches(StoredCode, supplied).ShouldBeTrue();
    }

    [TestCase("ABCD-EFGH-JK24")]
    [TestCase("ABCD-EFGH-JK2")]
    [TestCase("ABCD-EFGH-JK233")]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase(null)]
    public void DoesNotMatch_AnyOtherInput(string? supplied)
    {
        FirstStartSetupCode.Matches(StoredCode, supplied).ShouldBeFalse();
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" - ")]
    public void NoStoredCode_IsNotConfiguredAndMatchesNothing(string? stored)
    {
        FirstStartSetupCode.IsConfigured(stored).ShouldBeFalse();
        FirstStartSetupCode.IsTooShort(stored).ShouldBeFalse();
        FirstStartSetupCode.IsTooLong(stored).ShouldBeFalse();
        FirstStartSetupCode.Matches(stored, stored).ShouldBeFalse();
        FirstStartSetupCode.Matches(stored, string.Empty).ShouldBeFalse();
    }

    [TestCase("A")]
    [TestCase("ABCDEFGHJ")]
    [TestCase("ABCD-EFGH-J")]
    [TestCase("a b c d e f g h j")]
    [TestCase("---- ABCD-1234 ----")]
    public void StoredCodeBelowTheMinimum_IsNotConfiguredAndMatchesNothing(string stored)
    {
        FirstStartSetupCode.IsConfigured(stored).ShouldBeFalse();
        FirstStartSetupCode.IsTooShort(stored).ShouldBeTrue();
        FirstStartSetupCode.Matches(stored, stored).ShouldBeFalse();
    }

    [TestCase("ABCDEFGHJK")]
    [TestCase("abcd-efgh-jk")]
    public void StoredCodeOfExactlyTheMinimum_IsConfiguredAndMatchesItself(string stored)
    {
        FirstStartSetupCode.MinNormalizedLength.ShouldBe(MinimumLength);
        FirstStartSetupCode.IsConfigured(stored).ShouldBeTrue();
        FirstStartSetupCode.IsTooShort(stored).ShouldBeFalse();
        FirstStartSetupCode.Matches(stored, stored).ShouldBeTrue();
    }

    [Test]
    public void StoredCode_IsTooLongOnlyBeyondTheInputCap()
    {
        var atTheCap = new string('A', FirstStartSetupCode.MaxSuppliedLength);

        FirstStartSetupCode.IsTooLong(atTheCap).ShouldBeFalse();
        FirstStartSetupCode.IsTooLong(atTheCap + "A").ShouldBeTrue();
        FirstStartSetupCode.IsTooLong(StoredCode).ShouldBeFalse();
    }

    [Test]
    public void OverlongInput_NeverMatches()
    {
        var overlong = StoredCode + new string(' ', FirstStartSetupCode.MaxSuppliedLength);

        FirstStartSetupCode.Matches(StoredCode, overlong).ShouldBeFalse();
    }

    [Test]
    public void StoredCode_IsConfigured()
    {
        FirstStartSetupCode.IsConfigured(StoredCode).ShouldBeTrue();
        FirstStartSetupCode.IsTooShort(StoredCode).ShouldBeFalse();
    }
}
