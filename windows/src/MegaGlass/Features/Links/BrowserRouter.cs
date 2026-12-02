// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using MegaGlass.Engine;
using MegaGlass.Features.Settings;
using Microsoft.Win32;

namespace MegaGlass.Features.Links;

/// A browser that can open the links that MegaGlass passes on. `ProgId`: its web-link handler.
public sealed record InstalledBrowser(string Name, string ProgId, string Command)
{
    public override string ToString() => Name;
}

/// Optional "default browser" mode, like magnet links for a torrent app: MEGA and protector
/// links from other apps come to MegaGlass; every other link goes on to the real browser at
/// once. MegaGlass registers as a browser for this user (no administrator rights); you choose
/// it in Settings > Apps > Default apps.
public static unsafe partial class BrowserRouter
{
    /// The handler of http and https links (Software\Classes\MegaGlassURL).
    public const string ProgId = "MegaGlassURL";
    /// The name in StartMenuInternet and RegisteredApplications.
    public const string AppName = "MegaGlass";

    private const string ClientKey = @"Software\Clients\StartMenuInternet\" + AppName;
    private const string CapabilitiesKey = ClientKey + @"\Capabilities";
    private const string ClassKey = @"Software\Classes\" + ProgId;

    private static string OwnExe => Environment.ProcessPath ?? "";

    /// Registers MegaGlass as a browser that you can choose in Default apps. Writes only the
    /// values that changed (the app can move to another folder). Cheap; call it off the UI thread.
    public static void Register()
    {
        string exe = OwnExe;
        if (exe.Length == 0) return;
        string icon = $"{exe},0";
        string open = $"\"{exe}\"";
        bool changed = false;
        try
        {
            changed |= Set(ClientKey, null, AppName);
            changed |= Set(ClientKey + @"\DefaultIcon", null, icon);
            changed |= Set(ClientKey + @"\shell\open\command", null, open);
            changed |= Set(CapabilitiesKey, "ApplicationName", AppName);
            changed |= Set(CapabilitiesKey, "ApplicationDescription",
                           "Opens MEGA links in MegaGlass and passes every other link on to your web browser.");
            changed |= Set(CapabilitiesKey, "ApplicationIcon", icon);
            changed |= Set(CapabilitiesKey + @"\StartMenu", "StartMenuInternet", AppName);
            changed |= Set(CapabilitiesKey + @"\URLAssociations", "http", ProgId);
            changed |= Set(CapabilitiesKey + @"\URLAssociations", "https", ProgId);
            changed |= Set(@"Software\RegisteredApplications", AppName, CapabilitiesKey);
            changed |= Set(ClassKey, null, "MegaGlass URL");
            changed |= Set(ClassKey, "FriendlyTypeName", "MegaGlass URL");
            changed |= Set(ClassKey, "URL Protocol", "");
            changed |= Set(ClassKey + @"\Application", "ApplicationName", AppName);
            changed |= Set(ClassKey + @"\Application", "ApplicationIcon", icon);
            changed |= Set(ClassKey + @"\DefaultIcon", null, icon);
            changed |= Set(ClassKey + @"\shell\open\command", null, $"\"{exe}\" \"%1\"");
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            Debug.WriteLine($"Browser registration: {error}");
            return;
        }
        // Default apps reads the new registration at once.
        if (changed) SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0, 0, 0);
    }

    private static bool Set(string key, string? name, string value)
    {
        using var entry = Registry.CurrentUser.CreateSubKey(key, writable: true);
        if (entry.GetValue(name) is string current && current == value) return false;
        entry.SetValue(name ?? "", value, RegistryValueKind.String);
        return true;
    }

    /// The handler of https links that Windows uses now (a ProgId), or null.
    public static string? DefaultHandler()
    {
        // The shell knows every place where the choice can be (UserChoice and its successors).
        Span<char> buffer = stackalloc char[512];
        uint length = (uint)buffer.Length;
        fixed (char* output = buffer)
        {
            if (AssocQueryStringW(0x1000 /* ASSOCF_IS_PROTOCOL */, 20 /* ASSOCSTR_PROGID */, "https", null, output, ref length) == 0)
            {
                string value = new string(output).Trim();
                if (value.Length > 0) return value;
            }
        }
        try
        {
            using var choice = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            return choice?.GetValue("ProgId") as string is { Length: > 0 } progId ? progId : null;
        }
        catch (Exception error) when (error is IOException or System.Security.SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool IsDefaultBrowser => string.Equals(DefaultHandler(), ProgId, StringComparison.OrdinalIgnoreCase);

    /// Keeps the default browser while it is another app, for the time MegaGlass takes its place.
    public static void RememberDefault(AppSettings settings)
    {
        if (DefaultHandler() is { } handler && IsForwardTarget(handler) && handler != settings.PreviousBrowser)
            settings.PreviousBrowser = handler;
    }

    /// Installed browsers other than MegaGlass (Software\Clients\StartMenuInternet of this user
    /// and of the PC), by name.
    public static List<InstalledBrowser> Browsers()
    {
        var found = new Dictionary<string, InstalledBrowser>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hive, view) in Places)
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var clients = root.OpenSubKey(@"Software\Clients\StartMenuInternet");
                if (clients is null) continue;
                foreach (string name in clients.GetSubKeyNames())
                {
                    if (name.Equals(AppName, StringComparison.OrdinalIgnoreCase)) continue;
                    using var client = clients.OpenSubKey(name);
                    if (client is null || Read(client) is not { } browser || found.ContainsKey(browser.ProgId)) continue;
                    found[browser.ProgId] = browser;
                }
            }
            catch (Exception error) when (error is IOException or System.Security.SecurityException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"Browsers: {error}");
            }
        }
        return [.. found.Values.OrderBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// 64-bit and 32-bit browsers of the PC have their own registry views.
    private static readonly (RegistryHive, RegistryView)[] Places =
    [
        (RegistryHive.CurrentUser, RegistryView.Default),
        (RegistryHive.LocalMachine, RegistryView.Registry64),
        (RegistryHive.LocalMachine, RegistryView.Registry32),
    ];

    private static InstalledBrowser? Read(RegistryKey client)
    {
        using var associations = client.OpenSubKey(@"Capabilities\URLAssociations");
        string? progId = associations?.GetValue("https") as string ?? associations?.GetValue("http") as string;
        if (string.IsNullOrWhiteSpace(progId) || progId.Equals(ProgId, StringComparison.OrdinalIgnoreCase)) return null;
        string? command = CommandOf(progId);
        if (command is null)
        {
            // The handler has no command: the browser's own command, with the address after it.
            using var open = client.OpenSubKey(@"shell\open\command");
            command = open?.GetValue(null) as string;
        }
        if (string.IsNullOrWhiteSpace(command) || IsOwnCommand(command)) return null;
        using var capabilities = client.OpenSubKey("Capabilities");
        string name = Resolve(capabilities?.GetValue("ApplicationName") as string)
                      ?? Resolve(client.GetValue(null) as string)
                      ?? Path.GetFileName(client.Name);
        return new InstalledBrowser(name, progId, command);
    }

    /// The open command of a ProgId (Software\Classes of this user, then of the PC).
    private static string? CommandOf(string progId)
    {
        try
        {
            using var command = Registry.ClassesRoot.OpenSubKey($@"{progId}\shell\open\command");
            return command?.GetValue(null) is string value && value.Trim().Length > 0 ? value : null;
        }
        catch (Exception error) when (error is IOException or System.Security.SecurityException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// "@file,-id" names come from a resource of the browser.
    private static string? Resolve(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!value.StartsWith('@')) return value;
        Span<char> buffer = stackalloc char[260];
        fixed (char* output = buffer)
        {
            if (SHLoadIndirectString(value, output, (uint)buffer.Length, 0) == 0)
            {
                string name = new string(output);
                return name.Length > 0 ? name : null;
            }
        }
        return null;
    }

    /// A ProgId that opens web links and is not MegaGlass: its command starts another program.
    public static bool IsForwardTarget(string progId)
        => progId.Length > 0 && IsForwardTarget(progId, CommandOf(progId), OwnExe);

    /// `command`: the open command of the ProgId; `ownExe`: the program of MegaGlass.
    public static bool IsForwardTarget(string progId, string? command, string ownExe)
    {
        if (progId.Length == 0 || progId.Equals(ProgId, StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrWhiteSpace(command) || Program(command) is not { Length: > 0 } program) return false;
        return ownExe.Length == 0 || !SamePath(program, ownExe);
    }

    private static bool IsOwnCommand(string command) => Program(command) is { } program && SamePath(program, OwnExe);

    private static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// The browser that gets non-MEGA links: the saved choice, else the default browser before
    /// MegaGlass, else the current default browser, else Microsoft Edge, else the first browser.
    /// Never MegaGlass itself.
    public static InstalledBrowser? Target(AppSettings settings) => Target(settings.ForwardBrowser, settings.PreviousBrowser);

    /// `saved`: the browser chosen in Settings; `previous`: the default browser before MegaGlass (ProgIds).
    public static InstalledBrowser? Target(string saved, string previous)
    {
        var browsers = Browsers();
        foreach (string? candidate in new[] { saved, previous, DefaultHandler(), "MSEdgeHTM" })
        {
            if (string.IsNullOrEmpty(candidate) || !IsForwardTarget(candidate)) continue;
            return browsers.FirstOrDefault(b => b.ProgId.Equals(candidate, StringComparison.OrdinalIgnoreCase))
                   ?? new InstalledBrowser(candidate, candidate, CommandOf(candidate)!);
        }
        return browsers.FirstOrDefault();
    }

    /// Opens the addresses in the browser of `Target`, each as one argument of its command: the
    /// shell does not read the address. `onFailure`: no browser, or it did not start (called
    /// once, not on the UI thread): the link must not vanish with no sign.
    public static void Forward(IReadOnlyList<Uri> urls, AppSettings settings, Action? onFailure = null)
    {
        if (urls.Count == 0) return;
        string saved = settings.ForwardBrowser, previous = settings.PreviousBrowser;
        Task.Run(() =>
        {
            var browser = Target(saved, previous);
            if (browser is null)
            {
                Debug.WriteLine("Forward: no browser");
                onFailure?.Invoke();
                return;
            }
            bool failed = false;
            foreach (var url in urls) failed |= !Launch(browser.Command, url);
            if (failed) onFailure?.Invoke();
        }).Forget();
    }

    private static bool Launch(string command, Uri url)
    {
        if (Split(command, Address(url)) is not { } start) return false;
        try
        {
            var info = new ProcessStartInfo(start.Program) { UseShellExecute = false };
            foreach (string argument in start.Arguments) info.ArgumentList.Add(argument);
            if (Path.GetDirectoryName(start.Program) is { Length: > 0 } folder) info.WorkingDirectory = folder;
            Process.Start(info)?.Dispose();
            return true;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Debug.WriteLine($"Forward: {error}");
            return false;
        }
    }

    /// The address with the characters that could end an argument escaped: it stays one argument.
    internal static string Address(Uri url)
    {
        string address = url.OriginalString.Trim();
        if (address.Length == 0) address = url.AbsoluteUri;
        var result = new StringBuilder(address.Length);
        foreach (char c in address)
        {
            // Percent-encoded as UTF-8, as browsers read addresses.
            if (c == '"' || char.IsWhiteSpace(c) || char.IsControl(c)) result.Append(Uri.EscapeDataString(c.ToString()));
            else result.Append(c);
        }
        return result.ToString();
    }

    /// The program of an open command ("C:\Browser\browser.exe" --flag "%1").
    internal static string? Program(string command) => Parse(command)?.Program;

    /// The program and the rest of an open command. A program path without quotes ends at ".exe"
    /// (it can have spaces), else at the first space.
    private static (string Program, string Arguments)? Parse(string command)
    {
        string text = Environment.ExpandEnvironmentVariables(command).Trim();
        if (text.Length == 0) return null;
        if (text[0] == '"')
        {
            int end = text.IndexOf('"', 1);
            return end > 1 ? (text[1..end], text[(end + 1)..]) : null;
        }
        int exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        int space = text.IndexOf(' ');
        int cut = exe > 0 ? exe + 4 : space < 0 ? text.Length : space;
        return (text[..cut], text[cut..]);
    }

    /// The program and the arguments of an open command, with the address in place of %1 (or
    /// after the other arguments when the command has no %1).
    internal static (string Program, List<string> Arguments)? Split(string command, string address)
    {
        if (Parse(command) is not { } parsed) return null;
        var (program, rest) = parsed;
        var arguments = new List<string>();
        bool placed = false;
        foreach (string part in Tokens(rest))
        {
            if (part is "%1" or "%l" or "%L")
            {
                arguments.Add(address);
                placed = true;
            }
            else if (part == "%*")
            {
                // No more arguments.
            }
            else
            {
                arguments.Add(part);
            }
        }
        if (!placed) arguments.Add(address);
        return (program, arguments);
    }

    /// The parts of a command line, without their quotes.
    private static IEnumerable<string> Tokens(string text)
    {
        var current = new StringBuilder();
        bool quoted = false, any = false;
        foreach (char c in text)
        {
            if (c == '"')
            {
                quoted = !quoted;
                any = true;
                continue;
            }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (any || current.Length > 0) yield return current.ToString();
                current.Clear();
                any = false;
                continue;
            }
            current.Append(c);
        }
        if (any || current.Length > 0) yield return current.ToString();
    }

    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int AssocQueryStringW(uint flags, int kind, string association, string? extra, char* output, ref uint length);

    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int SHLoadIndirectString(string source, char* output, uint length, nint reserved);

    [LibraryImport("shell32.dll")]
    private static partial void SHChangeNotify(int eventId, uint flags, nint item1, nint item2);
}
