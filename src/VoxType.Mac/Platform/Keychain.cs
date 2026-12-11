using System.Runtime.InteropServices;
using System.Text;
using VoxType.Core;
using VoxType.Core.Diagnostics;
using VoxType.Core.Settings;

namespace VoxType.Mac.Platform;

/// <summary>
/// The Gemini key in the login Keychain, as a generic password ("Dhun", account "gemini-api-key"), so it's encrypted at rest
/// like the Windows app's DPAPI key. Should the Keychain refuse, the key falls back to a file only this user can read.
/// macOS may ask once per new build whether Dhun may read it ("Always Allow" ends that), so the key is read once per run.
/// </summary>
internal sealed partial class Keychain : IKeyVault
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string InKeychain = "keychain:v1";
    private const string InFile = "file:v1";
    private const int ItemNotFound = -25300; // errSecItemNotFound
    private static readonly byte[] Service = Encoding.UTF8.GetBytes(Product.Name);

    // The item saved under the former name: read once, saved under the new one, then deleted.
    private static readonly byte[] FormerService = Encoding.UTF8.GetBytes(Product.FormerName);

    private readonly byte[] _account;
    private string? _cached;

    /// <param name="account">Another account than the key's, for the self-test.</param>
    public Keychain(string account = "gemini-api-key") => _account = Encoding.UTF8.GetBytes(account);

    private string FilePath => Path.Combine(Product.RoamingRoot, Product.DataFolder, Encoding.UTF8.GetString(_account));

    public string Save(string apiKey)
    {
        _cached = apiKey;
        try
        {
            Store(apiKey);
            DeleteFile();
            return InKeychain;
        }
        catch (Exception ex)
        {
            Log.Error("The Keychain wouldn't keep the key; it's in a file only you can read instead", ex);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, apiKey);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return InFile;
        }
    }

    public string? Read(string saved)
    {
        if (_cached is not null) return _cached;
        try
        {
            _cached = saved switch
            {
                InKeychain => Find(),
                InFile => File.Exists(FilePath) ? File.ReadAllText(FilePath).Trim() : null,
                _ => null,
            };
        }
        catch (Exception ex)
        {
            Log.Error("The key couldn't be read", ex);
        }
        return _cached;
    }

    public void Delete()
    {
        _cached = null;
        DeleteFile();
        try
        {
            if (FindItem(withData: false, out var item, out _, out _) == 0)
            {
                SecKeychainItemDelete(item);
                CFRelease(item);
            }
        }
        catch (Exception ex)
        {
            Log.Error("The key couldn't be removed from the Keychain", ex);
        }
    }

    private void DeleteFile()
    {
        if (File.Exists(FilePath)) File.Delete(FilePath);
    }

    private unsafe void Store(string apiKey)
    {
        var secret = Encoding.UTF8.GetBytes(apiKey);
        int status;
        if (FindItem(withData: false, out var item, out _, out _) == 0)
        {
            fixed (byte* data = secret) status = SecKeychainItemModifyAttributesAndData(item, IntPtr.Zero, (uint)secret.Length, (IntPtr)data);
            CFRelease(item);
        }
        else
        {
            fixed (byte* service = Service)
            fixed (byte* account = _account)
            fixed (byte* data = secret)
                status = SecKeychainAddGenericPassword(IntPtr.Zero, (uint)Service.Length, (IntPtr)service, (uint)_account.Length, (IntPtr)account,
                    (uint)secret.Length, (IntPtr)data, IntPtr.Zero);
        }
        if (status != 0) throw new InvalidOperationException($"Keychain error {status}");
    }

    private string? Find() => Find(Service) ?? MoveFromFormerName();

    private string? Find(byte[] service)
    {
        var status = FindItem(service, withData: true, out var item, out var length, out var data);
        if (status == ItemNotFound) return null;
        if (status != 0) throw new InvalidOperationException($"Keychain error {status}");
        try
        {
            return Marshal.PtrToStringUTF8(data, (int)length);
        }
        finally
        {
            SecKeychainItemFreeContent(IntPtr.Zero, data);
            CFRelease(item);
        }
    }

    // A key saved before the rename: macOS may ask once whether this app may read the old item.
    private string? MoveFromFormerName()
    {
        if (Find(FormerService) is not { } key) return null;
        try
        {
            Store(key);
        }
        catch (Exception ex)
        {
            Log.Error($"The key from {Product.FormerName} couldn't be saved under the new name; it stays where it was", ex);
            return key;
        }
        if (FindItem(FormerService, withData: false, out var item, out _, out _) == 0)
        {
            SecKeychainItemDelete(item);
            CFRelease(item);
        }
        Log.Info($"the key moved over from {Product.FormerName}'s Keychain item");
        return key;
    }

    // On success the caller releases the item, and frees the data when it asked for it. Asking only for the item doesn't
    // read the secret, so it doesn't need the user's permission.
    private int FindItem(bool withData, out IntPtr item, out uint length, out IntPtr data) =>
        FindItem(Service, withData, out item, out length, out data);

    private unsafe int FindItem(byte[] serviceName, bool withData, out IntPtr item, out uint length, out IntPtr data)
    {
        fixed (byte* service = serviceName)
        fixed (byte* account = _account)
        {
            uint size = 0;
            IntPtr secret = IntPtr.Zero, found;
            var status = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)serviceName.Length, (IntPtr)service, (uint)_account.Length, (IntPtr)account,
                withData ? &size : null, withData ? &secret : null, &found);
            item = status == 0 ? found : IntPtr.Zero;
            length = status == 0 ? size : 0;
            data = status == 0 ? secret : IntPtr.Zero;
            return status;
        }
    }

    [LibraryImport(Security)]
    private static unsafe partial int SecKeychainFindGenericPassword(IntPtr keychainOrArray, uint serviceNameLength, IntPtr serviceName,
        uint accountNameLength, IntPtr accountName, uint* passwordLength, IntPtr* passwordData, IntPtr* itemRef);

    [LibraryImport(Security)]
    private static partial int SecKeychainAddGenericPassword(IntPtr keychain, uint serviceNameLength, IntPtr serviceName,
        uint accountNameLength, IntPtr accountName, uint passwordLength, IntPtr passwordData, IntPtr itemRef);

    [LibraryImport(Security)]
    private static partial int SecKeychainItemModifyAttributesAndData(IntPtr itemRef, IntPtr attrList, uint length, IntPtr data);

    [LibraryImport(Security)]
    private static partial int SecKeychainItemFreeContent(IntPtr attrList, IntPtr data);

    [LibraryImport(Security)]
    private static partial int SecKeychainItemDelete(IntPtr itemRef);

    [LibraryImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static partial void CFRelease(IntPtr cf);
}
