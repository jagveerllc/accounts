using Accounts.Domain.Workspaces;
using FluentAssertions;

namespace Accounts.Tests.Domain;

public class EmailDomainTests
{
    [Theory]
    [InlineData("acme.com", "acme.com")]
    [InlineData(" Acme.COM ", "acme.com")]
    [InlineData("@acme.com", "acme.com")]
    [InlineData("acme.com.", "acme.com")]
    [InlineData("eu.acme.co.uk", "eu.acme.co.uk")]
    [InlineData("my-company.io", "my-company.io")]
    [InlineData("xn--bcher-kva.de", "xn--bcher-kva.de")]
    [InlineData("acme", null)]
    [InlineData("", null)]
    [InlineData("acme..com", null)]
    [InlineData("-acme.com", null)]
    [InlineData("acme-.com", null)]
    [InlineData("ac me.com", null)]
    [InlineData("acme.com/x", null)]
    [InlineData("bob@acme.com", null)]
    [InlineData("bücher.de", null)]
    [InlineData("10.0.0.1", null)]
    public void Normalize(string input, string? expected) => EmailDomains.Normalize(input).Should().Be(expected);

    [Fact]
    public void Normalize_RefusesOverlongNames()
    {
        EmailDomains.Normalize(new string('a', 64) + ".com").Should().BeNull("a label is at most 63 characters");
        EmailDomains.Normalize(string.Join('.', Enumerable.Repeat(new string('a', 63), 4)) + ".com").Should().BeNull();
    }

    [Theory]
    [InlineData("ada@Acme.com", "acme.com")]
    [InlineData("\"odd@name\"@acme.com", "acme.com")]
    [InlineData("ada", null)]
    [InlineData("@acme.com", null)]
    [InlineData("", null)]
    public void Of(string email, string? expected) => EmailDomains.Of(email).Should().Be(expected);

    [Theory]
    [InlineData("gmail.com", true)]
    [InlineData("googlemail.com", true)]
    [InlineData("outlook.com", true)]
    [InlineData("hotmail.fr", true)]
    [InlineData("yahoo.co.uk", true)]
    [InlineData("outlook.com.au", true)]
    [InlineData("live.co.za", true)]
    [InlineData("icloud.com", true)]
    [InlineData("proton.me", true)]
    [InlineData("mailinator.com", true)]
    [InlineData("acme.com", false)]
    [InlineData("live.example.com", false)]
    [InlineData("gmailer.com", false)]
    [InlineData("mail.acme.com", false)]
    public void PublicProviders(string domain, bool expected) => EmailDomains.IsPublicProvider(domain).Should().Be(expected);
}
