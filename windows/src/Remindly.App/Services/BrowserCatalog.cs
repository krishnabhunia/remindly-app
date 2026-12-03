using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using Remindly.Core;
using Remindly.Core.Sync;

namespace Remindly.App.Services;

/// <summary>
/// The browsers Windows has registered on this PC, the profile's remembered choice, and starting a browser with
/// the Google sign-in link (approved design remindly-2.24.0.D1). The rules live in Core (<see cref="SignInBrowsers"/>);
/// this class only reads the registry, starts programs and uses the clipboard.
/// </summary>
public static class BrowserCatalog
{
    private const string Clients = @"SOFTWARE\Clients\StartMenuInternet";

    /// <summary>
    /// Registered browsers: HKCU, HKLM and the 32-bit view of HKLM. If the registry cannot be read the list is empty,
    /// and the window still offers "Other program…" and "Copy sign-in link".
    /// </summary>
    public static List<SignInBrowser> Registered()
    {
        var found = new List<(string Name, string? Command)>();
        foreach (var (root, path) in new[]
                 {
                     (Registry.CurrentUser, Clients),
                     (Registry.LocalMachine, Clients),
                     (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Clients\StartMenuInternet"),
                 })
        {
            try
            {
                using var key = root.OpenSubKey(path);
                if (key == null) continue;
                foreach (var sub in key.GetSubKeyNames())
                {
                    try
                    {
                        using var b = key.OpenSubKey(sub);
                        using var cmd = b?.OpenSubKey(@"shell\open\command");
                        found.Add(((b?.GetValue(null) as string) ?? sub, cmd?.GetValue(null) as string));
                    }
                    catch (Exception ex) { Log.Error($"Sign-in browsers: the registry entry {sub} could not be read", ex); }
                }
            }
            catch (Exception ex) { Log.Error($"Sign-in browsers: {root.Name}\\{path} could not be read", ex); }
        }
        return SignInBrowsers.Arrange(found, DefaultCommand());
    }

    /// <summary>The command Windows uses for https links (the user's default browser), or null.</summary>
    private static string? DefaultCommand()
    {
        try
        {
            using var choice = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            var progId = choice?.GetValue("ProgId") as string;
            if (string.IsNullOrWhiteSpace(progId)) return null;
            using var cmd = Registry.ClassesRoot.OpenSubKey(progId + @"\shell\open\command");
            return cmd?.GetValue(null) as string;
        }
        catch (Exception ex) { Log.Error("Sign-in browsers: the Windows default browser could not be read", ex); return null; }
    }

    /// <summary>
    /// Starts <paramref name="browser"/> with the link. False when it cannot be started; the reason is logged with
    /// the browser's name and program, never with the link.
    /// </summary>
    public static bool Open(SignInBrowser browser, string url)
    {
        try
        {
            if (!File.Exists(browser.ExePath))
            {
                Log.Error($"Sign-in browser {browser.Name} could not be opened: {browser.ExePath} does not exist");
                return false;
            }
            var start = SignInBrowsers.StartFor(browser, url);
            var info = new ProcessStartInfo(start.FileName) { UseShellExecute = false };
            foreach (var a in start.Arguments) info.ArgumentList.Add(a);
            using var p = Process.Start(info);
            return p != null;
        }
        catch (Exception ex)
        {
            Log.Error($"Sign-in browser {browser.Name} could not be opened ({browser.ExePath})", ex);
            return false;
        }
    }

    /// <summary>A program picked with "Other program…": its product name if it has one, else its file name.</summary>
    public static SignInBrowser FromProgram(string exePath)
    {
        string name;
        try
        {
            var v = FileVersionInfo.GetVersionInfo(exePath);
            name = string.IsNullOrWhiteSpace(v.ProductName) ? SignInBrowsers.FileName(exePath) : v.ProductName.Trim();
        }
        catch (Exception ex)
        {
            Log.Error("Sign-in browser: the name of the chosen program could not be read", ex);
            name = SignInBrowsers.FileName(exePath);
        }
        return new SignInBrowser(name, exePath);
    }

    /// <summary>"Other program…": an .exe picked by the user, or null when the dialog is cancelled.</summary>
    public static SignInBrowser? PickProgram(Window? owner)
    {
        var d = new OpenFileDialog
        {
            Title = "Choose the browser program",
            Filter = "Programs (*.exe)|*.exe",
            CheckFileExists = true,
        };
        try { d.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles); } catch { /* the dialog picks its own */ }
        return d.ShowDialog(owner) == true ? FromProgram(d.FileName) : null;
    }

    /// <summary>The browser remembered for this profile, or null for "ask every time".</summary>
    public static SignInBrowser? Remembered()
    {
        var s = AppState.Current.Settings;
        return string.IsNullOrWhiteSpace(s.SignInBrowserPath)
            ? null
            : new SignInBrowser(SignInBrowsers.ChoiceLabel(s.SignInBrowserPath, s.SignInBrowserName), s.SignInBrowserPath!);
    }

    /// <summary>Remembers <paramref name="browser"/> for this profile; null = ask every time.</summary>
    public static void Remember(SignInBrowser? browser)
    {
        try
        {
            AppState.Current.UpdateSettingsQuiet(s => s with
            {
                SignInBrowserPath = browser?.ExePath,
                SignInBrowserName = browser?.Name,
            });
            Log.Info("Sign-in browser for this profile: " + (browser?.Name ?? "ask every time"));
        }
        catch (Exception ex) { Log.Error("The sign-in browser choice could not be saved", ex); }
    }

    /// <summary>Copies the link. Clipboard can be held by another program for a moment, so it is tried three times.</summary>
    public static bool Copy(string url)
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try { Clipboard.SetText(url); return true; }
            catch (Exception ex)
            {
                if (attempt == 3) { Log.Error("The sign-in link could not be copied: the clipboard is busy", ex); return false; }
                Thread.Sleep(80);
            }
        }
        return false;
    }
}
