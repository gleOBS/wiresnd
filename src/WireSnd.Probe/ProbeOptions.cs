using System;
using System.Collections.Generic;

namespace WireSnd.Probe
{
    internal static class ProbeOptions
    {
        internal static Dictionary<string, string> Parse(string[] args)
        {
            if (args == null || args.Length == 0) return null;
            string command = args[0].ToLowerInvariant();
            if (command != "server" && command != "client" && command != "selftest") return null;
            bool client = command == "client";
            if (client && (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]) || args[1][0] == '-')) return null;

            // Never ignore a misspelled key option: that would start a public server.
            var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = client ? 2 : 1; i < args.Length; i++)
            {
                if (!args[i].StartsWith("--", StringComparison.Ordinal)) return null;
                string name = args[i].Substring(2).ToLowerInvariant();
                if (options.ContainsKey(name)) return null;
                if (name == "unlimited" && !client)
                {
                    options.Add(name, "1");
                    continue;
                }
                if (name != "key" && (command == "server" ||
                    (name != "duration" && name != "rate" && name != "size" && name != "out"))) return null;
                if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                    return null;
                options.Add(name, args[i]);
            }
            return options;
        }
    }
}
