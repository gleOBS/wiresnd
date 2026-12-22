using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

/// <summary>Turns the mouse wheel over a scrolling page of the running window: no field may change, and the page must
/// stay where the wheel left it. Messages are posted, because the program looks at the wheel in its message loop.</summary>
public static class Wheel
{
    [StructLayout(LayoutKind.Sequential)] struct Info { public int Size, Mask, Min, Max; public uint Page; public int Pos, Track; }
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int L, T, R, B; }
    delegate bool Each(IntPtr h, IntPtr p);
    [DllImport("user32.dll")] static extern bool GetScrollInfo(IntPtr h, int bar, ref Info info);
    [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr h);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr h, Each each, IntPtr p);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Rect r);
    [DllImport("user32.dll")] static extern bool MoveWindow(IntPtr h, int x, int y, int w, int height, bool repaint);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, StringBuilder l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);

    static Info Scroll(IntPtr h)
    {
        var i = new Info { Size = 28, Mask = 0x17 };
        GetScrollInfo(h, 1, ref i);
        return i;
    }

    static void Turn(IntPtr h, int delta, int times)
    {
        for (int i = 0; i < times; i++) PostMessage(h, 0x20A, (IntPtr)(delta << 16), IntPtr.Zero);
        Thread.Sleep(400);
    }

    /// <summary>Numbers, lists and sliders with their values.</summary>
    static Dictionary<IntPtr, string> Fields(IntPtr page)
    {
        var found = new Dictionary<IntPtr, string>();
        EnumChildWindows(page, (h, p) =>
        {
            if (!IsWindowVisible(h) || !IsWindowEnabled(h)) return true;
            var name = new StringBuilder(128);
            GetClassName(h, name, 128);
            string c = name.ToString().ToUpperInvariant();
            if (c.Contains("COMBOBOX")) found[h] = "list " + SendMessage(h, 0x147, IntPtr.Zero, IntPtr.Zero);
            else if (c.Contains("TRACKBAR")) found[h] = "slider " + SendMessage(h, 0x400, IntPtr.Zero, IntPtr.Zero);
            else if (c.Contains("EDIT"))
            {
                var text = new StringBuilder(64);
                SendMessage(h, 0xD, (IntPtr)64, text);
                double number;
                if (double.TryParse(text.ToString().Replace(',', '.'), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out number)) found[h] = "number " + text;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>What is wrong, or null. <paramref name="focused"/> is a control of the page that was just clicked.</summary>
    public static string Check(IntPtr window, IntPtr focused)
    {
        IntPtr page = GetParent(focused);
        while (page != IntPtr.Zero && Scroll(page).Max - (int)Scroll(page).Page < 50) page = GetParent(page);
        if (page == IntPtr.Zero) return "no scrolling page";
        Turn(page, 120, 40);
        if (Scroll(page).Pos != 0) return "the wheel does not reach the top";
        var before = Fields(page);
        if (before.Count == 0) return "no fields on the page";
        foreach (var field in before.Keys)
        {
            Turn(page, 120, 40);
            Turn(field, -120, 1);
            if (Scroll(page).Pos == 0) return "the wheel over a field does not scroll: " + before[field];
        }
        var after = Fields(page);
        foreach (var field in before)
            if (!after.ContainsKey(field.Key) || after[field.Key] != field.Value)
                return "the wheel changed a field: " + field.Value + " -> " + (after.ContainsKey(field.Key) ? after[field.Key] : "gone");
        Turn(page, 120, 40);
        Rect r;
        GetWindowRect(window, out r);
        MoveWindow(window, r.L, r.T, r.R - r.L, r.B - r.T - 20, true);   // any layout used to bring the focused control back
        Thread.Sleep(500);
        int pos = Scroll(page).Pos;
        MoveWindow(window, r.L, r.T, r.R - r.L, r.B - r.T, true);
        return pos == 0 ? null : "the page jumped to " + pos + " after a layout";
    }
}
