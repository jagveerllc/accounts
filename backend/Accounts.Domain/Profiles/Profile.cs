using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;

namespace Accounts.Domain.Profiles;

/// <summary>
/// What everyone may know about a person, a Team or an agent, the same in every app (saas-design.md 12.19). It has the ID
/// of the person's Personal workspace, the Team or the agent. The handle is the workspace's address
/// (<see cref="Workspace.Slug"/>) or the agent's (<see cref="WorkspaceAgent.Handle"/>), and public only once it is in
/// <see cref="TakenHandle"/>. Until then nothing here is public.
/// </summary>
public sealed class Profile
{
    public const int NameMaxLength = 80;
    public const int BioMaxLength = 500;
    public const int MaxLinks = 4;
    public const int LinkMaxLength = 200;

    private Profile()
    {
    }

    public string Id { get; private set; } = string.Empty;

    /// <summary>The workspace whose Owners and Admins edit it. For a person and a Team that is <see cref="Id"/>.</summary>
    public string WorkspaceId { get; private set; } = string.Empty;

    /// <summary>
    /// The name a person chose to show, or null. It is never taken from sign-in. A Team's name is the workspace's and an
    /// agent's its own, so theirs is null here until the agent is removed (<see cref="Outlive"/>).
    /// </summary>
    public string? Name { get; private set; }

    /// <summary>Plain text.</summary>
    public string? Bio { get; private set; }

    public IReadOnlyList<string> Links { get; private set; } = [];

    /// <summary>The <see cref="ProfilePicture"/>, or null.</summary>
    public string? PictureId { get; private set; }

    public static Profile Of(Workspace workspace) => new() { Id = workspace.Id, WorkspaceId = workspace.Id };

    public static Profile Of(WorkspaceAgent agent) => new() { Id = agent.Id, WorkspaceId = agent.WorkspaceId };

    public void Describe(string? name, string? bio, IReadOnlyList<string>? links)
    {
        Name = string.IsNullOrWhiteSpace(name) ? null : ShownName.Valid(name, NameMaxLength);
        Bio = Paragraphs(bio);
        Links = Valid(links ?? []);
    }

    /// <summary>
    /// The agent is removed from its Team, and what it published stays. This and its handles are what is left to say who it was,
    /// until the Team is deleted. Nobody can edit it any more.
    /// </summary>
    public void Outlive(WorkspaceAgent agent) => Name = agent.Name;

    /// <summary>Gives the profile this picture. The caller deletes the one before.</summary>
    public void Show(ProfilePicture? picture) => PictureId = picture?.Id;

    private static string? Paragraphs(string? bio)
    {
        var text = (bio ?? "").ReplaceLineEndings("\n").Trim();
        if (text.Length > BioMaxLength || text.Any(c => char.IsControl(c) && c != '\n'))
            throw DomainException.Invalid("invalid-bio", $"A bio is up to {BioMaxLength} characters.");
        return text.Length == 0 ? null : text;
    }

    private static List<string> Valid(IReadOnlyList<string> links)
    {
        var valid = links.Select(l => (l ?? "").Trim()).Where(l => l.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (valid.Count > MaxLinks || valid.Any(l => l.Length > LinkMaxLength || !IsWebAddress(l)))
            throw DomainException.Invalid("invalid-link", $"Links are up to {MaxLinks} addresses that start with https://.");
        return valid;
    }

    private static bool IsWebAddress(string link) =>
        !link.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) && Uri.TryCreate(link, UriKind.Absolute, out var url) &&
        url.Scheme == Uri.UriSchemeHttps && url.UserInfo.Length == 0 && url.Host.Contains('.');
}

/// <summary>
/// A small square picture. The browser cuts and re-encodes what the person chose, and the server never decodes it: it checks
/// the header, the size and the dimensions. A new picture has a new ID, so an address with the ID never changes.
/// </summary>
public sealed class ProfilePicture
{
    public const int Side = 256;
    public const int MaxBytes = 60 * 1024;
    public const string Type = "image/jpeg";

    private ProfilePicture()
    {
    }

    public string Id { get; private set; } = string.Empty;

    public string ProfileId { get; private set; } = string.Empty;

    public byte[] Data { get; private set; } = [];

    public static ProfilePicture Create(string profileId, byte[] data, DateTime now)
    {
        if (data.Length > MaxBytes || StripMetadata(data) is not { } picture)
            throw DomainException.Invalid("invalid-picture", $"A picture is a JPEG of {Side} by {Side} pixels and at most {MaxBytes / 1024} KB.");
        return new ProfilePicture { Id = Ids.New(Ids.Picture, now), ProfileId = profileId, Data = picture };
    }

    /// <summary>
    /// Copy the frame, tables and compressed scans, never application segments (including EXIF) or comments.
    /// Walk past stuffed FF bytes and restart markers inside scans. Progressive images can have several scans.
    /// </summary>
    private static byte[]? StripMetadata(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
            return null;
        using var result = new MemoryStream(data.Length);
        result.Write(data[..2]);
        var frame = false;
        var scanned = false;
        var at = 2;
        while (at < data.Length)
        {
            var start = at;
            if (data[at++] != 0xFF) return null;
            while (at < data.Length && data[at] == 0xFF) at++;
            if (at >= data.Length) return null;
            var marker = data[at++];
            if (marker == 0xD9)
            {
                if (!scanned || at != data.Length) return null;
                result.Write(data[start..at]);
                return result.ToArray();
            }
            if (marker is 0 or 1 or (>= 0xD0 and <= 0xD8) || at + 2 > data.Length) return null;
            var length = (data[at] << 8) | data[at + 1];
            if (length < 2 || length > data.Length - at) return null;
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                if (frame || length < 8 || ((data[at + 3] << 8) | data[at + 4]) != Side ||
                    ((data[at + 5] << 8) | data[at + 6]) != Side) return null;
                frame = true;
            }
            at += length;
            if (marker is (>= 0xE0 and <= 0xEF) or 0xFE) continue;
            if (marker == 0xDA)
            {
                if (!frame) return null;
                scanned = true;
                while (at < data.Length)
                {
                    if (data[at] != 0xFF) at++;
                    else if (at + 1 < data.Length && data[at + 1] is 0 or (>= 0xD0 and <= 0xD7)) at += 2;
                    else break;
                }
            }
            result.Write(data[start..at]);
        }
        return null;
    }
}
