using WireSnd.Core.HomeCinema;

namespace WireSnd.App.WinForms
{
    // Native list navigation may change SelectedIndex before Enter or Escape.
    // Keep the map, meters and trim edits bound to the last committed channel.
    internal sealed class CinemaChannelChoice
    {
        public int Index { get; private set; } = -1;
        public bool Both { get; private set; }

        public void Restore(SpeakerSelection map, SpeakerPosition previous, int otherChannel)
        {
            int index = previous == null ? (map.Positions.Count == 0 ? -1 : 0) :
                map.Find(previous.DeviceKey, previous.Channel);
            // The same primary channel can belong to a different pair after setup.
            bool both = otherChannel >= 0 && map.Pair(index) is (int left, int right) &&
                map.Positions[index == left ? right : left].Channel == otherChannel;
            Select(index, both);
        }

        public bool Select(int index, bool both, bool preview = false)
        {
            if (preview || Index == index && Both == both) return false;
            Index = index;
            Both = both;
            return true;
        }
    }

    // The UI timer consumes the latest result after the native popup has closed.
    // No posted callbacks or references to disposable wizard controls survive a page change.
    internal sealed class CinemaRefresh
    {
        string pending;
        public int Revision { get; private set; }

        public void Reset()
        {
            Revision++;
            pending = null;
        }

        public void Publish(int revision, string text)
        {
            if (revision == Revision) pending = text;
        }

        public string Take(bool choosing)
        {
            if (choosing) return null;
            string result = pending;
            pending = null;
            return result;
        }

        // A retry for a lost device runs in the background: the controls stay as they are while waiting.
        public static bool Busy(bool starting, bool waiting) => starting && !waiting;

        // Reserve the scrollbar gutter on both sides of the AutoScroll threshold.
        public static int AvailableWidth(int client, bool scrolling, int scrollbar) =>
            scrolling ? client : client - scrollbar;
    }
}
