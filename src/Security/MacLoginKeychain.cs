using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Nexus.Service.Security;

/// <summary>
/// One generic-password item in the user's login Keychain, through
/// Security.framework. The service runs as a per-user LaunchAgent, so the
/// login Keychain is the one in reach. The item keeps the default access
/// list, which names the creating app by its designated requirement: a build
/// reads it without a prompt only while that requirement is the same. An
/// update signed with the same identity keeps it; a build signed with another
/// certificate, or ad hoc, does not, even from the same developer.
///
/// Keychain prompts are switched off around every call: a build the item was
/// not made for is refused at once instead of the service blocking on a dialog.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class MacLoginKeychain : IMacKeyStore
{
    public const string DefaultService = "com.hellonexus.panel.service";
    public const string DefaultAccount = "account-token-key";

    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Utf8 = 0x08000100;
    private const int ErrSecItemNotFound = -25300;

    // What a read answers, with prompts off, for an item made under another code signature.
    private const int ErrSecAuthFailed = -25293;

    // The prompt switch is process-wide, so calls that flip it must not overlap.
    private static readonly object Gate = new();

    private readonly string _service;
    private readonly string _account;
    private int _lastLoggedStatus;

    public MacLoginKeychain()
        : this(DefaultService, DefaultAccount)
    {
    }

    internal MacLoginKeychain(string service, string account)
    {
        _service = service;
        _account = account;
    }

    public MacKeyRead Read(out byte[]? key)
    {
        key = null;
        try
        {
            lock (Gate)
            {
                using var quiet = new PromptsOff();
                var symbols = Symbols.Load();
                var service = NewString(_service);
                var account = NewString(_account);
                var query = NewDictionary(
                    (symbols.Class, symbols.GenericPassword),
                    (symbols.AttrService, service),
                    (symbols.AttrAccount, account),
                    (symbols.ReturnData, symbols.True),
                    (symbols.MatchLimit, symbols.MatchLimitOne));
                try
                {
                    var status = SecItemCopyMatching(query, out var data);
                    if (status == ErrSecItemNotFound)
                    {
                        return MacKeyRead.Missing;
                    }
                    if (status != 0 || data == IntPtr.Zero)
                    {
                        LogOnce("read", status);
                        return status == ErrSecAuthFailed ? MacKeyRead.Refused : MacKeyRead.Unavailable;
                    }
                    try
                    {
                        key = new byte[(int)CFDataGetLength(data)];
                        Marshal.Copy(CFDataGetBytePtr(data), key, 0, key.Length);
                    }
                    finally
                    {
                        CFRelease(data);
                    }
                    return MacKeyRead.Found;
                }
                finally
                {
                    CFRelease(query);
                    CFRelease(account);
                    CFRelease(service);
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            Console.Error.WriteLine($"[keychain] not usable in this session: {ex.Message}");
            return MacKeyRead.Unavailable;
        }
    }

    public bool Create(byte[] key)
    {
        try
        {
            lock (Gate)
            {
                using var quiet = new PromptsOff();
                var symbols = Symbols.Load();
                var service = NewString(_service);
                var account = NewString(_account);
                var label = NewString("Nexus account token key");
                var data = CFDataCreate(IntPtr.Zero, key, key.Length);
                var attributes = NewDictionary(
                    (symbols.Class, symbols.GenericPassword),
                    (symbols.AttrService, service),
                    (symbols.AttrAccount, account),
                    (symbols.AttrLabel, label),
                    (symbols.ValueData, data));
                try
                {
                    var status = SecItemAdd(attributes, IntPtr.Zero);
                    if (status != 0)
                    {
                        LogOnce("create", status);
                    }
                    return status == 0;
                }
                finally
                {
                    CFRelease(attributes);
                    CFRelease(data);
                    CFRelease(label);
                    CFRelease(account);
                    CFRelease(service);
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            Console.Error.WriteLine($"[keychain] not usable in this session: {ex.Message}");
            return false;
        }
    }

    /// <summary>Removes the item. Test cleanup only: the service never deletes its key.</summary>
    internal bool Delete()
    {
        lock (Gate)
        {
            using var quiet = new PromptsOff();
            var symbols = Symbols.Load();
            var service = NewString(_service);
            var account = NewString(_account);
            var query = NewDictionary(
                (symbols.Class, symbols.GenericPassword),
                (symbols.AttrService, service),
                (symbols.AttrAccount, account));
            try
            {
                return SecItemDelete(query) == 0;
            }
            finally
            {
                CFRelease(query);
                CFRelease(account);
                CFRelease(service);
            }
        }
    }

    private void LogOnce(string what, int status)
    {
        if (_lastLoggedStatus == status)
        {
            return;
        }
        _lastLoggedStatus = status;
        Console.Error.WriteLine($"[keychain] {what} of the account token key failed (OSStatus {status})");
    }

    private static IntPtr NewString(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var cf = CFStringCreateWithBytes(IntPtr.Zero, bytes, bytes.Length, Utf8, 0);
        return cf != IntPtr.Zero ? cf : throw new InvalidOperationException("CFString allocation failed.");
    }

    private static IntPtr NewDictionary(params (IntPtr Key, IntPtr Value)[] entries)
    {
        var keys = new IntPtr[entries.Length];
        var values = new IntPtr[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            (keys[i], values[i]) = entries[i];
        }
        var symbols = Symbols.Load();
        var dict = CFDictionaryCreate(IntPtr.Zero, keys, values, entries.Length, symbols.DictionaryKeyCallBacks, symbols.DictionaryValueCallBacks);
        return dict != IntPtr.Zero ? dict : throw new InvalidOperationException("CFDictionary allocation failed.");
    }

    /// <summary>Turns Keychain prompts off for the calling scope and puts the previous setting back.</summary>
    private readonly struct PromptsOff : IDisposable
    {
        private readonly byte _previous;

        public PromptsOff()
        {
            _previous = SecKeychainGetUserInteractionAllowed(out var allowed) == 0 ? allowed : (byte)1;
            _ = SecKeychainSetUserInteractionAllowed(0);
        }

        public void Dispose() => _ = SecKeychainSetUserInteractionAllowed(_previous);
    }

    /// <summary>The framework's exported constants, resolved once.</summary>
    private sealed class Symbols
    {
        private static Symbols? _loaded;

        public IntPtr Class, GenericPassword, AttrService, AttrAccount, AttrLabel, ValueData, ReturnData, MatchLimit, MatchLimitOne;
        public IntPtr True, DictionaryKeyCallBacks, DictionaryValueCallBacks;

        public static Symbols Load()
        {
            if (_loaded is not null)
            {
                return _loaded;
            }
            var security = NativeLibrary.Load(Security);
            var cf = NativeLibrary.Load(CoreFoundation);
            return _loaded = new Symbols
            {
                Class = Value(security, "kSecClass"),
                GenericPassword = Value(security, "kSecClassGenericPassword"),
                AttrService = Value(security, "kSecAttrService"),
                AttrAccount = Value(security, "kSecAttrAccount"),
                AttrLabel = Value(security, "kSecAttrLabel"),
                ValueData = Value(security, "kSecValueData"),
                ReturnData = Value(security, "kSecReturnData"),
                MatchLimit = Value(security, "kSecMatchLimit"),
                MatchLimitOne = Value(security, "kSecMatchLimitOne"),
                True = Value(cf, "kCFBooleanTrue"),
                // These two are structs, passed by address.
                DictionaryKeyCallBacks = NativeLibrary.GetExport(cf, "kCFTypeDictionaryKeyCallBacks"),
                DictionaryValueCallBacks = NativeLibrary.GetExport(cf, "kCFTypeDictionaryValueCallBacks"),
            };
        }

        // An exported CFTypeRef constant is a pointer variable: the export is its address.
        private static IntPtr Value(IntPtr library, string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(library, name));
    }

    [DllImport(Security)]
    private static extern int SecItemCopyMatching(IntPtr query, out IntPtr result);

    [DllImport(Security)]
    private static extern int SecItemAdd(IntPtr attributes, IntPtr result);

    [DllImport(Security)]
    private static extern int SecItemDelete(IntPtr query);

    [DllImport(Security)]
    private static extern int SecKeychainGetUserInteractionAllowed(out byte state);

    [DllImport(Security)]
    private static extern int SecKeychainSetUserInteractionAllowed(byte state);

    [DllImport(CoreFoundation)]
    private static extern IntPtr CFStringCreateWithBytes(IntPtr allocator, byte[] bytes, nint length, uint encoding, byte isExternalRepresentation);

    [DllImport(CoreFoundation)]
    private static extern IntPtr CFDataCreate(IntPtr allocator, byte[] bytes, nint length);

    [DllImport(CoreFoundation)]
    private static extern nint CFDataGetLength(IntPtr data);

    [DllImport(CoreFoundation)]
    private static extern IntPtr CFDataGetBytePtr(IntPtr data);

    [DllImport(CoreFoundation)]
    private static extern IntPtr CFDictionaryCreate(IntPtr allocator, IntPtr[] keys, IntPtr[] values, nint count, IntPtr keyCallBacks, IntPtr valueCallBacks);

    [DllImport(CoreFoundation)]
    private static extern void CFRelease(IntPtr cf);
}
