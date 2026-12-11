// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Pins what OAuth2ErrorBodySummary lets into a log line from a provider's error answer: only the fields error and
/// error_description, without line breaks and cut to the maximum length; every other field stays out, and a body that
/// is not a JSON object or has neither field as text is reduced to its length.
/// </summary>

using Klacks.Api.Infrastructure.Services.Identity;

namespace Klacks.UnitTest.Infrastructure.Services.Identity;

[TestFixture]
public class OAuth2ErrorBodySummaryTests
{
    private const string SecretValue = "eyJhbGciOiJIUzI1NiJ9.secret-token";

    [Test]
    public void ErrorDocument_YieldsOnlyErrorAndDescription()
    {
        var body = $$"""{"error":"invalid_grant","error_description":"Code expired","access_token":"{{SecretValue}}","email":"mari.tamm@example.com"}""";

        var summary = OAuth2ErrorBodySummary.Describe(body);

        summary.ShouldBe("error=invalid_grant, error_description=Code expired");
        summary.ShouldNotContain(SecretValue);
        summary.ShouldNotContain("mari.tamm");
    }

    [Test]
    public void ErrorWithoutDescription_YieldsTheErrorAndAnEmptyDescription()
    {
        OAuth2ErrorBodySummary.Describe("""{"error":"invalid_client"}""")
            .ShouldBe("error=invalid_client, error_description=");
    }

    [Test]
    public void LineBreaksInAField_AreRemoved()
    {
        var summary = OAuth2ErrorBodySummary.Describe("""{"error":"invalid\r\n[FORGED] line","error_description":"a\nb"}""");

        summary.ShouldBe("error=invalid[FORGED] line, error_description=ab");
    }

    [Test]
    public void LongField_IsCutToTheMaximumLength()
    {
        var longText = new string('x', OAuth2ErrorBodySummary.MaxLoggedFieldLength + 50);

        var summary = OAuth2ErrorBodySummary.Describe($$"""{"error":"{{longText}}"}""");

        summary.ShouldBe($"error={new string('x', OAuth2ErrorBodySummary.MaxLoggedFieldLength)}, error_description=");
    }

    [TestCase("<html><body>Bad gateway for mari.tamm@example.com</body></html>")]
    [TestCase("""["error","invalid_grant"]""")]
    [TestCase("""{"error":{"code":401,"message":"token mari.tamm@example.com rejected"}}""")]
    [TestCase("""{"message":"token rejected","user":"mari.tamm@example.com"}""")]
    [TestCase("""{"error":"invalid_grant" """)]
    public void BodyWithoutTextErrorFields_YieldsOnlyItsLength(string body)
    {
        OAuth2ErrorBodySummary.Describe(body).ShouldBe($"no error fields, body length {body.Length}");
    }

    [TestCase(null)]
    [TestCase("")]
    public void MissingBody_YieldsLengthZero(string? body)
    {
        OAuth2ErrorBodySummary.Describe(body).ShouldBe("no error fields, body length 0");
    }
}
