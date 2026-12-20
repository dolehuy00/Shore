using System.Security.AccessControl;
using System.Security.Principal;

namespace Shore.Server;

/// <summary>The server's data folder: under %ProgramData%, which every user may read, so made private when created.</summary>
internal static class ServerFolder
{
    public static string Default => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Shore", "Server");

    /// <summary>
    /// Creates <paramref name="path"/> for the account the server runs as, administrators and SYSTEM only. An existing
    /// folder is left as it is.
    /// </summary>
    public static void CreatePrivate(string path)
    {
        if (Directory.Exists(path))
        {
            return;
        }

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (IdentityReference who in (IdentityReference[])
                 [
                     WindowsIdentity.GetCurrent().User!,
                     new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                     new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                 ])
        {
            security.AddAccessRule(new FileSystemAccessRule(
                who, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                AccessControlType.Allow));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        security.CreateDirectory(path);
    }
}
