namespace Accounts.Domain.Workspaces;

/// <summary>What deleting a member's account does to a workspace (<see cref="Workspace.EffectOfDeletingAccount"/>).</summary>
public enum AccountDeletionEffect
{
    /// <summary>The account's Personal workspace, or a Team with no other person: deleted with the account.</summary>
    Delete,

    /// <summary>A Team with other people where the account isn't the only Owner: the account leaves it.</summary>
    Leave,

    /// <summary>A Team with other people where the account is the only Owner: the deletion waits until it isn't.</summary>
    SoleOwner
}
