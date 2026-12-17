using System.IO.Pipes;
using System.Security.Principal;

namespace BrimDeck.Native;

// Whether the pipe a client has just connected to belongs to this user. A pipe's name can be worked out, so another account
// could create it first and pose as BrimDeck, or as a program BrimDeck asks; such a pipe is refused before anything is
// written to it.
//
// PipeOptions.CurrentUserOnly is not used for this. On Windows it compares the pipe's owner with the token's default owner
// (WindowsIdentity.Owner), not with the user. For a member of Administrators running with full rights, which the built-in
// Administrator account always does, that default owner is the Administrators group, so a pipe that names the user as its
// owner, as BrimDeck's notice pipe does, was refused there (#556).
//
// Linked into brim.exe and BrimDeck.Notify.exe as well as built into BrimDeck.
internal static class PipeOwner
{
    public static bool IsMine(PipeStream pipe)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        return Accepts(owner, identity.User, identity.Owner);
    }

    // The user itself, or the token's default owner, which is all CurrentUserOnly took: a program run with the same token
    // as this one, and not setting an owner of its own, names that default owner on its pipe.
    public static bool Accepts(SecurityIdentifier? owner, SecurityIdentifier? user, SecurityIdentifier? tokenOwner)
        => owner is not null && (owner == user || owner == tokenOwner);
}
