using System.Net;
using Accounts.Tests.TestSupport;
using FluentAssertions;

namespace Accounts.Tests.Api;

public class IndependenceTests
{
    [Fact]
    public async Task Independence_requires_known_distinct_people_and_one_owner()
    {
        await using var factory = new AccountsApiFactory();
        var viewer = new TestUser(factory, "Viewer");
        var owner = new TestUser(factory, "Owner");
        await viewer.MeAsync();
        await owner.MeAsync();
        using var unregistered = factory.ClientFor(TestTokens.Service("unknown-service"));
        var denied = await unregistered.PostJsonAsync("/v1/workspaces/independence",
            new { subject = viewer.Sub, ownerSubject = owner.Sub }, HttpStatusCode.Forbidden);
        denied.Code().Should().Be("unknown-client");
        using var app = factory.ClientFor(TestTokens.Service("caxadia-service"));
        async Task<bool> Check(string subject, string? ownerSubject, string? workspaceId = null) =>
            (await app.PostJsonAsync("/v1/workspaces/independence",
                new { subject, ownerSubject, workspaceId }, HttpStatusCode.OK)).GetProperty("independent").GetBoolean();
        (await Check(viewer.Sub, owner.Sub)).Should().BeTrue();
        (await Check(viewer.Sub, viewer.Sub)).Should().BeFalse();
        (await Check(viewer.Sub, "unknown")).Should().BeFalse();
        (await Check("unknown", owner.Sub)).Should().BeFalse();
        (await Check(viewer.Sub, owner.Sub, "extra")).Should().BeFalse();
        (await Check(viewer.Sub, null, "missing")).Should().BeFalse();
    }
}
