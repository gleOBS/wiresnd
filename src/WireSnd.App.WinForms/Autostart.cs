using System;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WireSnd.App.WinForms
{
    /// <summary>"Start with Windows": a value under HKCU\...\Run that launches this exe straight into the tray.</summary>
    static class Autostart
    {
        public const string MinimizedArg = "--minimized";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "WireSnd";

        static string Command => "\"" + Application.ExecutablePath + "\" " + MinimizedArg;

        /// <summary>True when the value is there. If it points elsewhere (the exe was moved), it is rewritten for this exe.</summary>
        public static bool IsEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (key == null) return false;
                    var value = key.GetValue(ValueName) as string;
                    if (value == null) return false;
                    if (!string.Equals(value, Command, StringComparison.OrdinalIgnoreCase))
                        key.SetValue(ValueName, Command, RegistryValueKind.String);
                    return true;
                }
            }
            catch (Exception) { return false; }
        }

        /// <summary>Returns false when the registry refused the change.</summary>
        public static bool Set(bool enabled)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (enabled) key.SetValue(ValueName, Command, RegistryValueKind.String);
                    else key.DeleteValue(ValueName, false);
                }
                return true;
            }
            catch (Exception) { return false; }
        }
    }
}
