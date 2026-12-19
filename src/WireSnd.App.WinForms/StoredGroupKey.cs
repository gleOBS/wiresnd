using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace WireSnd.App.WinForms
{
    /// <summary>Keep the original protected value across unrelated saves, even if this account cannot read it.</summary>
    sealed class StoredGroupKey
    {
        public string Encoded { get; private set; } = "";
        public string Value { get; private set; } = "";
        public bool Unreadable { get; private set; }

        public void LoadSettings(IEnumerable<string> lines, Func<string, string> unprotect)
        {
            // An empty duplicate must not silently remove an existing key. Old files
            // without any protected value still represent an explicitly open group.
            string encoded = "";
            foreach (string line in lines)
            {
                int eq = line.IndexOf('=');
                if (eq < 0 || !line.Substring(0, eq).Trim().Equals("GroupKeyDpapi", StringComparison.OrdinalIgnoreCase)) continue;
                string value = line.Substring(eq + 1).Trim();
                if (value.Length != 0) encoded = value;
            }
            Load(encoded, unprotect);
        }

        public void Load(string encoded, Func<string, string> unprotect)
        {
            Encoded = encoded;
            Value = "";
            Unreadable = encoded.Length != 0;
            if (!Unreadable) return;
            try
            {
                var value = unprotect(encoded);
                if (string.IsNullOrWhiteSpace(value)) return;
                Value = value;
                Unreadable = false;
            }
            catch (Exception ex) when (ex is CryptographicException || ex is FormatException) { }
        }

        public bool TryChange(string value, bool confirmReset, Func<string, string> protect, Func<string, bool> save)
        {
            string encoded = "";
            if (value.Length > 0)
            {
                try { encoded = protect(value); }
                catch (CryptographicException) { return false; }
                if (string.IsNullOrEmpty(encoded)) return false;
            }
            else if (Unreadable && !confirmReset) return false;

            if (!save(encoded)) return false;
            Value = value;
            Encoded = encoded;
            Unreadable = false;
            return true;
        }
    }
}
