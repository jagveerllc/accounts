using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;

namespace Accounts.Tests.TestSupport;

/// <summary>
/// The examples of what the apps and Accounts say to each other. They come with the shared packages, whose tests read them
/// too: a request of the apps is written as in the example, and an answer of ours has everything that the example has.
/// </summary>
public static class ContractExamples
{
    /// <summary>One exchange for each call of the apps: its request, its status and its answer.</summary>
    public static readonly JsonElement Calls = Read("accounts-service-v1.json");

    /// <summary>The <c>workspaces</c> claim.</summary>
    public static readonly JsonElement Workspaces = Read("workspaces-v1.json");

    /// <summary>Sends the request of an example and compares the answer with it.</summary>
    /// <param name="values">What stands for a value of the example here.</param>
    public static async Task<JsonElement> ExchangeAsync(this HttpClient app, string name, IEnumerable<(string Example, string Here)> values)
    {
        string Here(string text) => values.Aggregate(text, (all, value) => all.Replace(value.Example, value.Here));
        var example = Calls.GetProperty(name);
        var (method, url) = Here(example.Str("request")).Split(' ') is [var first, var second] ? (first, second) : throw new FormatException();
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (example.TryGetProperty("body", out var body))
            request.Content = new StringContent(Here(body.GetRawText()), Encoding.UTF8, "application/json");
        var answer = await ApiExtensions.ReadAsync(await app.SendAsync(request), (HttpStatusCode)example.GetProperty("status").GetInt32());
        if (example.TryGetProperty("answer", out var expected))
            answer.ShouldHaveAllOf(JsonDocument.Parse(Here(expected.GetRawText())).RootElement);
        else
            answer.ValueKind.Should().Be(JsonValueKind.Undefined, name + " has no answer");
        return answer;
    }

    /// <summary>Every member of the example with the same kind of value. Of a list, one item like each of the example's.</summary>
    public static void ShouldHaveAllOf(this JsonElement answer, JsonElement example) =>
        Has(answer, example).Should().BeTrue($"the apps read what this example has:\n{example}\nand this is the answer:\n{answer}\n");

    private static bool Has(JsonElement answer, JsonElement example) => example.ValueKind switch
    {
        JsonValueKind.Object => answer.ValueKind == JsonValueKind.Object && example.EnumerateObject().All(member =>
            answer.TryGetProperty(member.Name, out var value) && member.Name switch
            {
                // The catalog names the limits.
                "limits" => value.EnumerateObject().All(limit => limit.Value.ValueKind == JsonValueKind.Number),
                // The apps compare these with words of their own.
                "kind" or "status" => value.GetString() == member.Value.GetString(),
                _ => Has(value, member.Value)
            }),
        JsonValueKind.Array => answer.ValueKind == JsonValueKind.Array &&
            example.EnumerateArray().All(item => answer.EnumerateArray().Any(found => Has(found, item))),
        JsonValueKind.String => answer.ValueKind == JsonValueKind.String &&
            answer.TryGetDateTimeOffset(out _) == example.TryGetDateTimeOffset(out _),
        JsonValueKind.True or JsonValueKind.False => answer.ValueKind is JsonValueKind.True or JsonValueKind.False,
        _ => answer.ValueKind == example.ValueKind
    };

    private static JsonElement Read(string file) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Contracts", file))).RootElement;
}
