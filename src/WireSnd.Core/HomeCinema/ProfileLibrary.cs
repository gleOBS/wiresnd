using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>Named snapshots are independent of the working profile. Names never contain paths.</summary>
    public sealed class ProfileLibrary
    {
        readonly string directory;
        const string Prefix = "room-";
        public ProfileLibrary(string directory) => this.directory = directory;

        public static bool Valid(string name) =>
            !string.IsNullOrWhiteSpace(name) && name.Length <= 64 && name == name.Trim() &&
            !name.EndsWith(".", StringComparison.Ordinal) &&
            !name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c));

        string FileFor(string name)
        {
            if (!Valid(name)) throw new ArgumentException("Invalid profile name", nameof(name));
            return Path.Combine(directory, Prefix + name + ".json");
        }

        public IEnumerable<string> Names() => !Directory.Exists(directory) ? Array.Empty<string>() :
            Directory.GetFiles(directory, Prefix + "*.json")
                .Select(x => Path.GetFileNameWithoutExtension(x).Substring(Prefix.Length))
                .Where(Valid).OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase).ToArray();

        public bool Exists(string name) => Valid(name) && File.Exists(FileFor(name));
        public ProfileImport Read(string name) => ProfileJson.Read(File.ReadAllText(FileFor(name)));

        public void Write(string name, HomeCinemaProfile profile, bool replace)
        {
            string path = FileFor(name);
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            string json = ProfileJson.Write(profile);
            if (ProfileJson.Read(json).Profile == null) throw new ArgumentException("Invalid profile data", nameof(profile));
            Directory.CreateDirectory(directory);
            string temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(temp, json);
                if (replace && File.Exists(path)) File.Replace(temp, path, path + ".bak");
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
