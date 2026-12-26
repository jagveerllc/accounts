namespace Accounts.Tests.TestSupport;

/// <summary>
/// A test against <c>stripe/stripe-mock</c>, never the real Stripe. Skipped unless <c>ACCOUNTS_TEST_STRIPE_MOCK</c>
/// holds its URL, for example <c>http://localhost:12111</c> (CI runs it as a service).
/// </summary>
public sealed class StripeMockFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "ACCOUNTS_TEST_STRIPE_MOCK";

    public StripeMockFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Url))
            Skip = $"Set {EnvironmentVariable} to a stripe-mock URL to run this test.";
        else if (Uri.TryCreate(Url, UriKind.Absolute, out var uri) && uri.Host.EndsWith("stripe.com", StringComparison.OrdinalIgnoreCase))
            Skip = "Tests never call Stripe itself.";
    }

    public static string? Url => Environment.GetEnvironmentVariable(EnvironmentVariable);
}
