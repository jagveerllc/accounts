using System.Security.Cryptography;
using System.Text;
using Accounts.Application.Common;
using FluentAssertions;

namespace Accounts.Tests.Domain;

public class PrivacyHashTests
{
    [Fact]
    public void Rotation_preserves_every_lookup_but_only_new_purpose_specific_keys_are_written()
    {
        var first = new string('a', 32);
        var second = new string('b', 32);
        var client = new string('c', 32);
        var transition = new PrivacyHashes(client, null, []);
        var old = new PrivacyHashes(client, first, []);
        var current = new PrivacyHashes(client, second, [first]);
        const string email = "ada@example.com";
        current.Invitation(email)[0].Should().NotBe(current.Usage(email)[0]).And.NotBe(old.Invitation(email)[0]);
        current.Invitation(email).Should().Contain(old.Invitation(email)[0]).And.Contain(transition.Invitation(email)[0]);
        current.Usage(email).Should().Contain(old.Usage(email)[0]);
        current.Handle("ada")[0].Should().Be("v1-VL8jGpNS5-8RRXPI0Hst1a2K1Q54Nod4BKQn4w5PU8o");
        current.Handle("ada").Should().Contain(old.Handle("ada")[0]).And.Contain(
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("handle:ada"))));
    }
}
