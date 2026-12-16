using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ClashTray.Core;

internal static class WindowsPathSecurity
{
    public static void ProtectRuntimeDirectory(string path, string? managedUserSid = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        SecurityIdentifier currentUser = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Unable to resolve the current Windows user SID.");
        SecurityIdentifier administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        SecurityIdentifier localSystem = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        DirectorySecurity security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        AddFullControlRule(security, currentUser);
        AddFullControlRule(security, administrators);
        AddFullControlRule(security, localSystem);
        if (!string.IsNullOrWhiteSpace(managedUserSid))
        {
            // The service runs as LocalSystem; the installed desktop user must keep
            // access to the shared runtime directory it writes candidate configs to.
            SecurityIdentifier managedUser = new SecurityIdentifier(managedUserSid);
            if (!managedUser.Equals(currentUser)) { AddFullControlRule(security, managedUser); }
        }

        new DirectoryInfo(path).SetAccessControl(security);
    }

    public static void TryProtectRuntimeDirectory(string path, string? managedUserSid = null)
    {
        try
        {
            ProtectRuntimeDirectory(path, managedUserSid);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
            or SecurityException
            or PrivilegeNotHeldException
            or IOException)
        {
            // The desktop user may not own the service-created runtime directory or
            // hold WRITE_DAC for it. Startup keeps working against the existing ACL
            // instead of crashing in the App constructor (issue #8).
        }
    }

    public static void ProtectRuntimeFile(string path)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(path))
        {
            return;
        }

        SecurityIdentifier currentUser = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Unable to resolve the current Windows user SID.");
        SecurityIdentifier administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        SecurityIdentifier localSystem = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        FileSecurity security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        AddFullControlRule(security, currentUser);
        AddFullControlRule(security, administrators);
        AddFullControlRule(security, localSystem);
        new FileInfo(path).SetAccessControl(security);
    }

    public static void ProtectManagedCoreDirectory(string path, string? managedUserSid = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        SecurityIdentifier user = ResolveUser(managedUserSid);
        SecurityIdentifier administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        SecurityIdentifier localSystem = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        DirectorySecurity security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        AddFullControlRule(security, administrators);
        AddFullControlRule(security, localSystem);
        AddReadExecuteRule(security, user);
        new DirectoryInfo(path).SetAccessControl(security);
    }

    public static void ProtectManagedCoreFile(string path, string? managedUserSid = null)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(path))
        {
            return;
        }

        SecurityIdentifier user = ResolveUser(managedUserSid);
        SecurityIdentifier administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        SecurityIdentifier localSystem = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        FileSecurity security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        AddFullControlRule(security, administrators);
        AddFullControlRule(security, localSystem);
        AddReadExecuteRule(security, user);
        new FileInfo(path).SetAccessControl(security);
    }

    public static void ProtectServiceLogDirectory(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        SecurityIdentifier administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        SecurityIdentifier localSystem = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        SecurityIdentifier users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        DirectorySecurity security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        AddFullControlRule(security, administrators);
        AddFullControlRule(security, localSystem);
        AddReadExecuteRule(security, users);
        new DirectoryInfo(path).SetAccessControl(security);
    }

    private static SecurityIdentifier ResolveUser(string? userSid)
    {
        if (!string.IsNullOrWhiteSpace(userSid))
        {
            return new SecurityIdentifier(userSid);
        }

        return WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Unable to resolve the current Windows user SID.");
    }

    private static void AddFullControlRule(FileSystemSecurity security, SecurityIdentifier sid)
    {
        InheritanceFlags inheritance = security is DirectorySecurity
            ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit
            : InheritanceFlags.None;
        security.AddAccessRule(new FileSystemAccessRule(
            sid,
            FileSystemRights.FullControl,
            inheritance,
            PropagationFlags.None,
            AccessControlType.Allow));
    }

    private static void AddReadExecuteRule(FileSystemSecurity security, SecurityIdentifier sid)
    {
        InheritanceFlags inheritance = security is DirectorySecurity
            ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit
            : InheritanceFlags.None;
        security.AddAccessRule(new FileSystemAccessRule(
            sid,
            FileSystemRights.ReadAndExecute,
            inheritance,
            PropagationFlags.None,
            AccessControlType.Allow));
    }
}
