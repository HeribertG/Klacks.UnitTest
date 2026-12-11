// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// Pins how the user-info document of an OAuth2/OIDC provider is read: the standard claims with their alternative
/// names, and email_verified as a JSON boolean or as text. A missing or null claim stays null (the provider said
/// nothing), every other value that is not "true" counts as not verified.
/// </summary>

using System.Text.Json;
using Klacks.Api.Infrastructure.Services.Identity;

namespace Klacks.UnitTest.Infrastructure.Services.Identity;

[TestFixture]
public class OAuth2UserInfoParserTests
{
    private static OAuth2UserInfo Parse(string json) =>
        OAuth2UserInfoParser.Parse(JsonSerializer.Deserialize<JsonElement>(json));

    [TestCase("true", true)]
    [TestCase("false", false)]
    [TestCase("\"true\"", true)]
    [TestCase("\"TRUE\"", true)]
    [TestCase("\"false\"", false)]
    [TestCase("\"False\"", false)]
    [TestCase("\"yes\"", false)]
    [TestCase("\"\"", false)]
    [TestCase("0", false)]
    [TestCase("1", false)]
    [TestCase("{}", false)]
    public void EmailVerified_PresentClaim_IsReadAsBooleanOrText(string claimJson, bool expected)
    {
        var info = Parse($$"""{"sub":"s-1","email":"mari@example.com","email_verified":{{claimJson}}}""");

        info.EmailVerified.ShouldBe(expected);
    }

    [TestCase("""{"sub":"s-1","email":"mari@example.com"}""")]
    [TestCase("""{"sub":"s-1","email":"mari@example.com","email_verified":null}""")]
    public void EmailVerified_MissingOrNullClaim_StaysUnknown(string json)
    {
        Parse(json).EmailVerified.ShouldBeNull();
    }

    [Test]
    public void StandardClaims_AreMapped()
    {
        var info = Parse(
            """{"sub":"s-1","email":"mari@example.com","name":"Mari Tamm","given_name":"Mari","family_name":"Tamm","picture":"https://idp.example/p.png"}""");

        info.Id.ShouldBe("s-1");
        info.Email.ShouldBe("mari@example.com");
        info.Name.ShouldBe("Mari Tamm");
        info.GivenName.ShouldBe("Mari");
        info.FamilyName.ShouldBe("Tamm");
        info.Picture.ShouldBe("https://idp.example/p.png");
    }

    [Test]
    public void AlternativeClaimNames_AreMapped()
    {
        var info = Parse(
            """{"id":"42","email":"mari@example.com","first_name":"Mari","last_name":"Tamm","avatar_url":"https://idp.example/a.png"}""");

        info.Id.ShouldBe("42");
        info.GivenName.ShouldBe("Mari");
        info.FamilyName.ShouldBe("Tamm");
        info.Picture.ShouldBe("https://idp.example/a.png");
    }

    [Test]
    public void NonStringClaims_AreIgnored()
    {
        var info = Parse("""{"sub":7,"email":["mari@example.com"],"name":null}""");

        info.Id.ShouldBeNull();
        info.Email.ShouldBeNull();
        info.Name.ShouldBeNull();
    }

    [Test]
    public void DocumentThatIsNoObject_YieldsNoIdentity()
    {
        var info = Parse("""["mari@example.com"]""");

        info.Email.ShouldBeNull();
        info.EmailVerified.ShouldBeNull();
    }
}
