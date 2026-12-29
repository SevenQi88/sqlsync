using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace SqlSync.Web.Services;

// Finds a user or group by name in Active Directory, or on this server when it is a local one.
public static class WindowsAccountLookup
{
    // From the Windows SID_NAME_USE list. An alias is a domain local or computer local group.
    private const int User = 1, Group = 2, Alias = 4;

    public static (string Name, string Sid, bool IsGroup) Find(string name)
    {
        byte[] sid = Array.Empty<byte>();
        int sidLength = 0, domainLength = 0;
        // The first call only returns the sizes needed.
        LookupAccountName(null, name, sid, ref sidLength, new StringBuilder(), ref domainLength, out _);
        if (sidLength == 0)
            throw new InvalidOperationException($"Windows could not find '{name}': {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");

        sid = new byte[sidLength];
        if (!LookupAccountName(null, name, sid, ref sidLength, new StringBuilder(domainLength), ref domainLength, out var kind))
            throw new InvalidOperationException($"Windows could not find '{name}': {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");

        var id = new SecurityIdentifier(sid, 0);
        // Built-in accounts and groups such as Users exist on every computer and can include everyone.
        if (kind is not (User or Group or Alias) || id.AccountDomainSid == null)
            throw new InvalidOperationException($"'{name}' is a built-in Windows name. Enter an Active Directory user or group.");

        return (id.Translate(typeof(NTAccount)).Value, id.Value, kind != User);
    }

    [DllImport("advapi32.dll", EntryPoint = "LookupAccountNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupAccountName(string? system, string account, byte[] sid, ref int sidLength,
        StringBuilder domain, ref int domainLength, out int kind);
}
