using System;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using WireSnd.Core.HomeCinema;
using WireSnd.Core.Localization;

namespace WireSnd.App.WinForms
{
    sealed partial class HomeCinemaPage
    {
        readonly ProfileLibrary library = new ProfileLibrary(Path.Combine(Path.GetDirectoryName(ProfilePath), "profiles"));
        readonly ComboBox named = new ComboBox { MaxLength = 64, Width = 220, DropDownStyle = ComboBoxStyle.DropDown };
        readonly Button storeNamed = new Button { AutoSize = true }, recallNamed = new Button { AutoSize = true };
        readonly Label namedLabel = new Label { AutoSize = true };

        void LibraryTexts()
        {
            namedLabel.Text = named.AccessibleName = L.T("hc.profiles");
            storeNamed.Text = L.T("hc.remember");
            recallNamed.Text = L.T("hc.recall");
            storeNamed.Enabled = profile.Hardware.Devices.Count > 0 && calibration == null;
            recallNamed.Enabled = calibration == null;
        }

        void InitLibrary()
        {
            advanced.Controls.Add(Row(namedLabel, named, storeNamed, recallNamed));
            named.DropDown += (s, e) =>
            {
                try
                {
                    var names = library.Names().ToArray();
                    if (named.Items.Cast<string>().SequenceEqual(names)) return;
                    string value = named.Text;
                    named.Items.Clear();
                    named.Items.AddRange(names);
                    named.Text = value;
                }
                catch (Exception) { Status(L.T("hc.libraryError")); }
            };
            storeNamed.Click += (s, e) =>
            {
                string name = named.Text.Trim();
                if (!ProfileLibrary.Valid(name)) { Status(L.T("hc.invalidName")); return; }
                try
                {
                    bool replace = library.Exists(name);
                    if (replace && MessageBox.Show(this, L.T("hc.overwrite", name), L.T("hc.profiles"),
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                    FlushSave();
                    library.Write(name, profile, replace);
                    Status(L.T("hc.remembered", name));
                }
                catch (Exception) { Status(L.T("hc.libraryError")); }
            };
            recallNamed.Click += (s, e) =>
            {
                try { UseProfile(library.Read(named.Text.Trim())); }
                catch (Exception) { Status(L.T("hc.libraryError")); }
            };
        }
    }
}
