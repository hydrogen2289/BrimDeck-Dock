using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using BrimDeck.Native;

// Which pipes brim.exe, BrimDeck.Notify.exe and BrimDeck take as their user's (PipeOwner). The rule is checked for a token
// with full Administrators rights, whose default owner is the Administrators group (#556); that token cannot be had here,
// so the pipes made below only cover the token this check runs with.
internal static class PipeOwnerChecks
{
    public static void Run(Action<string, bool> check)
    {
        var user = new SecurityIdentifier("S-1-5-21-1000-2000-3000-1001");
        var other = new SecurityIdentifier("S-1-5-21-1000-2000-3000-1002");
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

        check("pipe owner: a pipe owned by the user is taken when the token's default owner is Administrators",
            PipeOwner.Accepts(user, user, administrators));
        check("pipe owner: a pipe owned by Administrators is taken when that is the token's default owner",
            PipeOwner.Accepts(administrators, user, administrators));
        check("pipe owner: a pipe owned by the user is taken when the user is the token's default owner",
            PipeOwner.Accepts(user, user, user));
        check("pipe owner: a pipe owned by Administrators is refused when the user is the token's default owner",
            !PipeOwner.Accepts(administrators, user, user));
        check("pipe owner: a pipe owned by another user is refused",
            !PipeOwner.Accepts(other, user, administrators) && !PipeOwner.Accepts(other, user, user));
        check("pipe owner: a pipe without an owner is refused", !PipeOwner.Accepts(null, user, user));

        using var identity = WindowsIdentity.GetCurrent();
        // As BrimDeck's notice pipe sets it (NoticePipeServer.BuildSecurity): the user named as the owner.
        var named = new PipeSecurity();
        named.SetOwner(identity.User!);
        named.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance | PipeAccessRights.Synchronize, AccessControlType.Allow));
        check("pipe owner: a pipe that names this user as its owner is taken", Connects(named));
        check("pipe owner: a pipe made with this token's default security is taken", Connects(null));
    }

    private static bool Connects(PipeSecurity? security)
    {
        string name = "BrimDeck.PipeOwnerCheck." + Guid.NewGuid().ToString("N");
        using var server = security is null
            ? new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous)
            : NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
        var accepted = server.WaitForConnectionAsync();
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.None);
        client.Connect(2000);
        accepted.Wait(2000);
        return PipeOwner.IsMine(client);
    }
}
