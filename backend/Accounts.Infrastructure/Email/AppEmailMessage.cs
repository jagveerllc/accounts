using System.Net;
using System.Text;
using Accounts.Application.Email;
using Accounts.Domain.Accounts;

namespace Accounts.Infrastructure.Email;

/// <summary>
/// The email around what an app wrote (<see cref="AppEmail"/>), as text and as HTML. Everything the app sent is plain
/// text and is escaped. No images, scripts or remote content.
/// </summary>
public static class AppEmailMessage
{
    public static string Text(AppEmail email)
    {
        var (content, text) = (email.Content, new StringBuilder());
        if (!string.IsNullOrWhiteSpace(content.Intro))
            text.Append(content.Intro.Trim()).Append("\n\n");
        foreach (var item in content.Items ?? [])
        {
            text.Append(item.Title).Append('\n');
            if (!string.IsNullOrWhiteSpace(item.Text))
                text.Append(item.Text.Trim()).Append('\n');
            if (item.Url is { } url)
                text.Append(url).Append('\n');
            text.Append('\n');
        }
        if (content.Action is { } action)
            text.Append(action.Label).Append(":\n").Append(action.Url).Append("\n\n");
        text.Append(Why(email)).Append('\n');
        if (email.PreferencesUrl is { } preferences)
            text.Append("Choose which emails you get: ").Append(preferences).Append('\n');
        if (email.UnsubscribeUrl is { } unsubscribe)
            text.Append(TurnOff(email)).Append(": ").Append(unsubscribe).Append('\n');
        return text.ToString();
    }

    public static string Html(AppEmail email, string sender, string? footer)
    {
        var (content, html) = (email.Content, new StringBuilder());
        html.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>").Append(Encode(content.Subject))
            .Append("</title></head><body style=\"margin:0;padding:24px;font:16px/1.5 system-ui,-apple-system,'Segoe UI',sans-serif\">")
            .Append("<div style=\"max-width:560px;margin:0 auto\">")
            .Append("<p style=\"margin:0 0 16px;font-weight:600\">").Append(Encode(sender)).Append("</p>")
            .Append("<h1 style=\"margin:0 0 16px;font-size:20px;line-height:1.3\">").Append(Encode(content.Subject)).Append("</h1>");
        if (!string.IsNullOrWhiteSpace(content.Intro))
            html.Append("<p style=\"margin:0 0 16px\">").Append(Lines(content.Intro)).Append("</p>");
        foreach (var item in content.Items ?? [])
        {
            html.Append("<p style=\"margin:0 0 16px\"><strong>")
                .Append(item.Url is { } url ? Link(url, item.Title) : Encode(item.Title)).Append("</strong>");
            if (!string.IsNullOrWhiteSpace(item.Text))
                html.Append("<br>").Append(Lines(item.Text));
            html.Append("</p>");
        }
        if (content.Action is { } action)
            html.Append("<p style=\"margin:24px 0;font-weight:600\">").Append(Link(action.Url, action.Label)).Append("</p>");
        html.Append("<hr style=\"margin:24px 0 16px;border:0;border-top:1px solid #ccc\"><p style=\"margin:0;font-size:13px\">")
            .Append(Why(email));
        if (email.PreferencesUrl is { } preferences)
            html.Append("<br>").Append(Link(preferences, "Choose which emails you get"));
        if (email.UnsubscribeUrl is { } unsubscribe)
            html.Append("<br>").Append(Link(unsubscribe, TurnOff(email)));
        if (!string.IsNullOrWhiteSpace(footer))
            html.Append("<br><br>").Append(Encode(footer));
        return html.Append("</p></div></body></html>").ToString();
    }

    private static string Why(AppEmail email) => email.Kind switch
    {
        NotificationKind.AppDigest => "You get this email because you asked for summaries.",
        NotificationKind.AppActivity => "You get this email because messages about you are on.",
        NotificationKind.AppInvitation => "You get this email because someone entered your address to share something with you.",
        _ => "You get this email because it is about your content or account. It can't be turned off."
    };

    private static string TurnOff(AppEmail email) => email.Kind switch
    {
        NotificationKind.AppDigest => "Turn off summaries from every app",
        NotificationKind.AppInvitation => InvitationMessage.TurnOff,
        _ => "Turn off messages about you from every app"
    };

    private static string Link(string url, string text) => $"<a href=\"{Encode(url)}\">{Encode(text)}</a>";

    private static string Lines(string text) => Encode(text.Trim()).Replace("\r\n", "\n").Replace("\n", "<br>");

    private static string Encode(string text) => WebUtility.HtmlEncode(text);
}
