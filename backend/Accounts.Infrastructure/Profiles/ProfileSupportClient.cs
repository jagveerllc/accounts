using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Accounts.Application.ClaimSync;
using Accounts.Application.Profiles;
using Accounts.Domain.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure.Profiles;

public sealed class ProfileSupportClient(IHttpClientFactory clients, IOptions<ProfileSupportOptions> settings) : IProfileSupport
{
    public const string Name = "profile-support";
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, AllowDuplicateProperties = false,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        NumberHandling = JsonNumberHandling.Strict, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private sealed record Ticket(Guid Id);
    private sealed record Receipt(Guid Epoch, long Acknowledged);

    public async Task<Guid> ReportAsync(ProfileNotice notice, CancellationToken ct)
    {
        var ticket = await SendAsync<Ticket>("reports", notice, ct);
        return ticket.Id == Guid.Empty ? throw new ProfileSupportUnavailable() : ticket.Id;
    }

    public Task<VisibilityPage> ReadAsync(Guid? epoch, long after, CancellationToken ct) =>
        SendAsync<VisibilityPage>($"decisions?after={after}" + (epoch.HasValue ? $"&epoch={epoch:D}" : ""), null, ct);

    public async Task AcknowledgeAsync(Guid epoch, long position, CancellationToken ct)
    {
        var receipt = await SendAsync<Receipt>("acknowledge", new { epoch, position }, ct);
        if (receipt.Epoch != epoch || receipt.Acknowledged < position) throw new ProfileSupportUnavailable();
    }

    private async Task<T> SendAsync<T>(string path, object? payload, CancellationToken ct) where T : class
    {
        var options = settings.Value;
        if (!options.Enabled) throw new ProfileSupportUnavailable();
        using var client = clients.CreateClient(Name);
        using var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post,
            options.Origin.TrimEnd('/') + "/internal/support/v1/" + options.InstanceId + "/" + path);
        request.Headers.Add("X-Instance-Key", options.ServiceKey);
        if (payload != null) request.Content = JsonContent.Create(payload, options: Wire);
        try
        {
            using var response = await client.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests && path == "reports")
                throw DomainException.TooMany("too-many-reports", "The reporting limit was reached.");
            if (response.StatusCode != HttpStatusCode.OK) throw new ProfileSupportUnavailable();
            return await response.Content.ReadFromJsonAsync<T>(Wire, ct) ?? throw new ProfileSupportUnavailable();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new ProfileSupportUnavailable();
        }
    }
}

public sealed class ProfileRestrictionWorker(IServiceScopeFactory scopes, ILogger<ProfileRestrictionWorker> logger)
    : LeasedWorker(scopes, logger)
{
    protected override string LeaseName => "profile-restrictions";
    protected override TimeSpan Interval => TimeSpan.FromSeconds(10);
    protected override Task<bool> RunOnceAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        services.GetRequiredService<ProfileRestrictionProcessor>().RunAsync(cancellationToken);
}
