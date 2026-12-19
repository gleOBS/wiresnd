using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace WireSnd.App.WinForms
{
    /// <summary>Keep the original protected value across unrelated saves, even if this account cannot read it.</summary>
    sealed class StoredGroupKey
    {
        public IReadOnlyList<string> EncodedValues { get; private set; } = new[] { "" };
        public string Value { get; private set; } = "";
        public bool Unreadable { get; private set; }

        public void LoadSettings(IEnumerable<string> lines, Func<string, string> unprotect)
        {
            // An empty duplicate must not silently remove an existing key. Old files
            // without any protected value still represent an explicitly open group.
            var values = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string line in lines)
            {
                int eq = line.IndexOf('=');
                if (eq < 0 || !line.Substring(0, eq).Trim().Equals("GroupKeyDpapi", StringComparison.OrdinalIgnoreCase)) continue;
                string value = line.Substring(eq + 1).Trim();
                if (value.Length != 0 && seen.Add(value)) values.Add(value);
            }
            if (values.Count == 0) values.Add("");
            LoadValues(values, unprotect);
        }

        public void Load(string encoded, Func<string, string> unprotect) => LoadValues(new[] { encoded }, unprotect);

        void LoadValues(IReadOnlyList<string> values, Func<string, string> unprotect)
        {
            // Preserve all conflicting protected copies on unrelated saves. Only an explicit
            // replacement or confirmed reset may resolve an ambiguous group.
            EncodedValues = values;
            Value = "";
            Unreadable = values[0].Length != 0;
            if (!Unreadable) return;
            try
            {
                var value = unprotect(values[0]);
                if (string.IsNullOrWhiteSpace(value)) return;
                for (int i = 1; i < values.Count; i++)
                    if (!string.Equals(value, unprotect(values[i]), StringComparison.Ordinal)) return;
                Value = value;
                EncodedValues = new[] { values[0] };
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
            EncodedValues = new[] { encoded };
            Unreadable = false;
            return true;
        }
    }
}
