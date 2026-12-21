using System;
using System.Collections.Generic;

namespace WireSnd.App.WinForms
{
    /// <summary>What a device combo box must hold for the devices that are there now.</summary>
    static class DeviceList
    {
        /// <summary>
        /// The "default device" entry (no id, no text), then the devices; a selected device that is not there now stays at
        /// the end as a placeholder.
        /// </summary>
        public static List<(string Id, string Text)> Items(
            IEnumerable<(string Id, string Text)> devices, string selectedId, string missingText)
        {
            var items = new List<(string Id, string Text)> { (null, null) };
            bool found = string.IsNullOrEmpty(selectedId);
            foreach (var d in devices)
            {
                items.Add(d);
                found |= d.Id == selectedId;
            }
            if (!found) items.Add((selectedId, missingText));
            return items;
        }
    }
}
