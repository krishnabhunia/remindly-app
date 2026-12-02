using System.Diagnostics;
using Microsoft.Win32;
using Remindly.Core;
using Remindly.Core.Updates;

namespace Remindly.App.Services;

/// <summary>Installed (by Setup) or portable, the exe's location, and the Windows start-up entry.</summary>
public static class InstallInfo
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "Remindly";

    public static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, UpdateLogic.PortableExeName);
    public static string ExeDirectory => Path.GetDirectoryName(ExePath) ?? AppContext.BaseDirectory;

    /// <summary>The folder Setup recorded (HKCU for a per-user install, HKLM for all users), or null.</summary>
    public static string? InstalledDir()
    {
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var k = root.OpenSubKey(@"Software\Remindly");
                if (k?.GetValue("InstallDir") is string s && !string.IsNullOrWhiteSpace(s)) return s;
            }
            catch { /* ignore */ }
        }
        return null;
    }

    /// <summary>True when this exe runs from the folder Setup installed → updates go through the new Setup.</summary>
    public static bool IsInstalledMode()
    {
        var dir = InstalledDir();
        if (dir == null) return false;
        static string Norm(string s) => s.Trim().Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
        return Norm(dir) == Norm(ExeDirectory);
    }

    public static string ModeLabel => IsInstalledMode() ? "Installed" : "Portable";

    /// <summary>Info → This build: "installer, per-user" (Setup's default), "installer, all users" or "portable".</summary>
    public static string InstalledAs
    {
        get
        {
            if (!IsInstalledMode()) return "portable";
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(@"Software\Remindly");
                static string Norm(string s) => s.Trim().Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
                if (k?.GetValue("InstallDir") is string dir && Norm(dir) == Norm(ExeDirectory)) return "installer, per-user";
            }
            catch { /* ignore */ }
            return "installer, all users";
        }
    }

    public static bool StartsWithWindows()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(RunValue) is string;
        }
        catch { return false; }
    }

    public static void SetStartWithWindows(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey, true);
            // One entry for every profile: --autostart starts each profile marked "Start with Windows", hidden in the tray.
            if (on) k.SetValue(RunValue, $"\"{ExePath}\" --autostart");
            else if (k.GetValue(RunValue) != null) k.DeleteValue(RunValue, false);
        }
        catch (Exception ex) { Log.Warn("Start-with-Windows change failed: " + ex.Message); }
    }

    // ---- desktop shortcut per profile ----

    private static string ShortcutPath(string profileName)
    {
        var safe = new string(profileName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? ' ' : c).ToArray()).Trim();
        if (safe.Length == 0) safe = "profile";
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), $"Remindly - {safe}.lnk");
    }

    /// <summary>Puts "Remindly - &lt;name&gt;" on the desktop; it starts that profile. Returns the file. Throws when Windows refuses.</summary>
    public static string CreateProfileShortcut(Profile profile)
    {
        var path = ShortcutPath(profile.Name);
        var shellType = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("Windows Script Host is not available on this PC.");
        object? shell = null, link = null;
        try
        {
            shell = Activator.CreateInstance(shellType) ?? throw new InvalidOperationException("Windows Script Host did not start.");
            link = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { path })
                ?? throw new InvalidOperationException("The shortcut could not be created.");
            var t = link.GetType();
            void Set(string name, object value) => t.InvokeMember(name, System.Reflection.BindingFlags.SetProperty, null, link, new[] { value });
            Set("TargetPath", ExePath);
            Set("Arguments", Profiles.StartArguments(profile.Id));
            Set("WorkingDirectory", ExeDirectory);
            Set("IconLocation", ExePath + ",0");
            Set("Description", $"Remindly — {profile.Name}");
            t.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, link, null);
            return path;
        }
        finally
        {
            try { if (link != null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(link); } catch { }
            try { if (shell != null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); } catch { }
        }
    }

    /// <summary>A removed profile's shortcut would only say "no such profile": take it off the desktop if it is there.</summary>
    public static void DeleteProfileShortcut(string profileName)
    {
        try { var path = ShortcutPath(profileName); if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) { Log.Warn("Could not delete the desktop shortcut of a removed profile: " + ex.Message); }
    }

    public static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn($"Could not open {url}: {ex.Message}"); }
    }
}
