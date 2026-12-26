namespace Accounts.Domain.Common;

/// <summary>What kind of rule a <see cref="DomainException"/> broke. The API maps each kind to an HTTP status.</summary>
public enum DomainErrorKind
{
    /// <summary>The request is invalid (400).</summary>
    Invalid,

    /// <summary>The caller may not do this (403).</summary>
    Forbidden,

    /// <summary>The thing doesn't exist, or the caller can't see it (404).</summary>
    NotFound,

    /// <summary>The request conflicts with the current state (409).</summary>
    Conflict,

    /// <summary>The person has done this too often (429).</summary>
    TooMany
}

/// <summary>
/// A broken business rule. <see cref="Code"/> is a stable, kebab-case identifier that clients can match on
/// (for example <c>last-owner</c>); <see cref="Exception.Message"/> is written for people.
/// </summary>
public class DomainException : Exception
{
    public DomainException(DomainErrorKind kind, string code, string message) : base(message)
    {
        Kind = kind;
        Code = code;
    }

    public DomainErrorKind Kind { get; }

    public string Code { get; }

    public static DomainException Invalid(string code, string message) => new(DomainErrorKind.Invalid, code, message);

    public static DomainException Forbidden(string code, string message) => new(DomainErrorKind.Forbidden, code, message);

    public static DomainException NotFound(string code, string message) => new(DomainErrorKind.NotFound, code, message);

    public static DomainException Conflict(string code, string message) => new(DomainErrorKind.Conflict, code, message);

    public static DomainException TooMany(string code, string message) => new(DomainErrorKind.TooMany, code, message);
}
